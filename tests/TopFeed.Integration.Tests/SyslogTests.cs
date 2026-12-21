using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Serilog.Events;
using Serilog.Parsing;
using TopFeed.Host.Startup;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Syslog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>Audit entries, alerts and errors forwarded to a syslog server (RFC 5424), here a listener on this machine.</summary>
[Collection("pipeline")]
public sealed class SyslogTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 21, 13, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Messages_follow_RFC_5424_and_are_cut_without_breaking_a_character()
    {
        var e = new SyslogEvent(SyslogKind.Audit, At, SyslogSeverity.Notice, "admin changed settings: rules\r\n\tsecond line",
            [new("user", "ad\"min]"), new("old", null), new("new", "a\\b")]);
        Assert.Equal("<133>1 2026-12-21T13:30:00.000000Z topfeed_01 topfeed 42 audit [topfeed@32473 user=\"ad\\\"min\\]\" new=\"a\\\\b\"] admin changed settings: rules second line",
            Encoding.UTF8.GetString(Rfc5424.Format(e, 16, "topfeed 01", 42, Rfc5424.UdpMaxBytes)));
        Assert.StartsWith("<12>1 2026-12-21T13:30:00.000000Z - topfeed 42 log - ",
            Encoding.UTF8.GetString(Rfc5424.Format(new SyslogEvent(SyslogKind.Log, At, SyslogSeverity.Warning, "x", []), 1, "", 42, Rfc5424.UdpMaxBytes)));

        // Long values are cut first, then the text; a character of several bytes is never split.
        var big = new SyslogEvent(SyslogKind.Audit, At, SyslogSeverity.Notice, new string('ä', 5000), [new("old", new string('x', 5000)), new("new", new string('y', 5000))]);
        foreach (var max in new[] { Rfc5424.UdpMaxBytes, Rfc5424.StreamMaxBytes })
        {
            var bytes = Rfc5424.Format(big, 16, "host", 1, max);
            Assert.InRange(bytes.Length, max - 1, max);
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            Assert.Contains("old=\"xxx", text);
            Assert.Contains("...\"] ää", text);
        }
    }

    [Fact]
    public void The_settings_choose_what_is_sent_and_the_log_sink_skips_the_forwarders_own_warnings()
    {
        var on = new SyslogConfig { Enabled = true, Host = "siem.example.ch", SendAlerts = false };
        Assert.True(SyslogQueue.Wants(on, SyslogKind.Audit));
        Assert.False(SyslogQueue.Wants(on, SyslogKind.Alert));
        Assert.True(SyslogQueue.Wants(on, SyslogKind.Log, SyslogSeverity.Critical));
        Assert.False(SyslogQueue.Wants(on, SyslogKind.Log, SyslogSeverity.Warning));
        Assert.True(SyslogQueue.Wants(on with { LogWarnings = true }, SyslogKind.Log, SyslogSeverity.Warning));
        Assert.False(SyslogQueue.Wants(on with { Enabled = false }, SyslogKind.Audit));
        Assert.Equal((514, 6514), (on.EffectivePort, (on with { Protocol = SyslogProtocol.Tls }).EffectivePort));
        Assert.Null(on.Check());
        Assert.NotNull((on with { Host = "" }).Check());
        Assert.NotNull((on with { Host = "udp://siem:514" }).Check());
        Assert.NotNull((on with { Facility = 24 }).Check());

        var queue = new SyslogQueue();
        var sink = new SyslogLogSink(queue);
        LogEvent Event(LogEventLevel level, string category, Exception? ex = null) => new(At, level, ex, new MessageTemplateParser().Parse("Run {Run} failed"),
            [new LogEventProperty("Run", new ScalarValue(7)), new LogEventProperty("SourceContext", new ScalarValue(category))]);
        sink.Emit(Event(LogEventLevel.Information, "TopFeed.Host.Jobs.SchedulerService"));
        sink.Emit(Event(LogEventLevel.Warning, typeof(SyslogForwarder).FullName!));
        sink.Emit(Event(LogEventLevel.Error, "TopFeed.Host.Jobs.SchedulerService", new TimeoutException("TOPdesk did not answer")));
        Assert.True(queue.Reader.TryRead(out var e));
        Assert.Equal((SyslogSeverity.Error, "Run 7 failed: TimeoutException: TOPdesk did not answer"), (e.Severity, e.Text));
        Assert.Equal("TopFeed.Host.Jobs.SchedulerService", e.Data.Single(d => d.Key == "category").Value);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Stored_audit_entries_and_alerts_reach_the_server_over_UDP_and_TCP()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var forwarder = p.Services.GetRequiredService<SyslogForwarder>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var config = new SyslogConfig { Enabled = true, Host = "127.0.0.1", Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port, Hostname = "topfeed-test" };
        await settings.SetAsync(SettingKeys.Syslog, config, "admin");
        await forwarder.StartAsync(default);
        try
        {
            async Task<string> UdpAsync(string marker)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    var text = Encoding.UTF8.GetString((await udp.ReceiveAsync(timeout.Token)).Buffer);
                    if (text.Contains(marker, StringComparison.Ordinal)) return text;
                    Assert.DoesNotContain("NOT-SENT", text);
                }
            }

            // Switching syslog on is the first thing the server hears of.
            Assert.Contains("\\\"enabled\\\":true", await UdpAsync("key=\"syslog\""));
            await settings.SetAsync(SettingKeys.Rules, await settings.RulesAsync() with { }, "alice");
            Assert.Matches(@"^<133>1 \S+Z topfeed-test topfeed \d+ audit \[topfeed@32473 user=""alice"" area=""settings"" key=""rules""", await UdpAsync("user=\"alice\""));

            // An alert as it is raised and resolved. One for the baseline report, and an audit entry rolled back, are not sent.
            var alert = new AlertEntity { Id = Guid.NewGuid(), Type = "Stale", DedupKey = "stale:x", Title = "PC-SYSLOG: not seen for 40 days", Details = "Last seen 40 days ago", FirstRaisedAt = At, LastRaisedAt = At };
            await p.QueryAsync(async db =>
            {
                db.Alerts.Add(new AlertEntity { Id = Guid.NewGuid(), Type = "Stale", DedupKey = "stale:baseline", Title = "NOT-SENT baseline", Baseline = true, FirstRaisedAt = At, LastRaisedAt = At });
                await using var tx = await db.Database.BeginTransactionAsync();
                db.ConfigAudit.Add(new ConfigAuditEntity { At = At, User = "NOT-SENT", Area = "settings", Key = "rolled back" });
                await db.SaveChangesAsync();
                await tx.RollbackAsync();
                db.ChangeTracker.Clear();
                db.Alerts.Add(alert);
                return await db.SaveChangesAsync();
            });
            var raised = await UdpAsync("PC-SYSLOG");
            Assert.StartsWith("<132>1 ", raised);
            Assert.Contains("[topfeed@32473 event=\"raised\" type=\"Stale\" key=\"stale:x\" count=\"1\" details=\"Last seen 40 days ago\"] PC-SYSLOG: not seen for 40 days", raised);
            await p.QueryAsync(db => db.Alerts.Where(a => a.Id == alert.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Title, "PC-SYSLOG: ignored")));
            await p.QueryAsync(async db =>
            {
                var a = await db.Alerts.SingleAsync(x => x.Id == alert.Id);
                a.Status = "resolved";
                return await db.SaveChangesAsync();
            });
            Assert.Contains("event=\"resolved\"", await UdpAsync("Resolved: PC-SYSLOG"));

            // Over TCP each message is framed by its length (octet counting).
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            await settings.SetAsync(SettingKeys.Syslog, config with { Protocol = SyslogProtocol.Tcp, Port = ((IPEndPoint)tcp.LocalEndpoint).Port }, "admin");
            // The move is told to the server of before and to the new one.
            Assert.Contains("\\\"protocol\\\":\\\"Tcp\\\"", await UdpAsync("key=\"syslog\""));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var client = await tcp.AcceptTcpClientAsync(timeout.Token);
            NetworkStream stream = client.GetStream();
            async Task<string> FrameAsync()
            {
                var length = new StringBuilder();
                var one = new byte[1];
                while (await stream.ReadAsync(one, timeout.Token) == 1 && one[0] != ' ') length.Append((char)one[0]);
                var buffer = new byte[int.Parse(length.ToString())];
                await stream.ReadExactlyAsync(buffer, timeout.Token);
                return Encoding.UTF8.GetString(buffer);
            }
            Assert.Contains("key=\"syslog\"", await FrameAsync());
            await settings.SetAsync(SettingKeys.Rules, await settings.RulesAsync() with { }, "bob");
            var frame = await FrameAsync();
            Assert.StartsWith("<133>1 ", frame);
            Assert.Contains("user=\"bob\"", frame);
            // Switching off is still sent, to the server of before.
            await settings.SetAsync(SettingKeys.Syslog, config with { Enabled = false, Protocol = SyslogProtocol.Tcp, Port = ((IPEndPoint)tcp.LocalEndpoint).Port }, "mallory");
            using var last = await tcp.AcceptTcpClientAsync(timeout.Token);
            stream = last.GetStream();
            frame = await FrameAsync();
            Assert.Contains("user=\"mallory\" area=\"settings\" key=\"syslog\"", frame);
            Assert.Contains("\\\"enabled\\\":false", frame);
            Assert.Null(forwarder.LastError);
            Assert.True(forwarder.Sent >= 5);
        }
        finally
        {
            await forwarder.StopAsync(default);
        }
    }

    [Fact]
    public async Task After_a_start_the_first_change_of_the_settings_is_still_told_to_the_server_of_before()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var queue = p.Services.GetRequiredService<SyslogQueue>();
        var forwarder = p.Services.GetRequiredService<SyslogForwarder>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var config = new SyslogConfig { Enabled = true, Host = "127.0.0.1", Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port };
        await settings.SetAsync(SettingKeys.Syslog, config, "admin");
        // As after a restart: the settings are stored, nothing waits in the queue.
        while (queue.Reader.TryRead(out _)) { }
        await forwarder.StartAsync(default);
        try
        {
            await settings.SetAsync(SettingKeys.Syslog, config with { Enabled = false }, "erin");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var text = Encoding.UTF8.GetString((await udp.ReceiveAsync(timeout.Token)).Buffer);
            Assert.Contains("user=\"erin\" area=\"settings\" key=\"syslog\"", text);
            Assert.Contains("\\\"enabled\\\":false", text);
        }
        finally
        {
            await forwarder.StopAsync(default);
        }
    }

    [Fact]
    public async Task The_test_message_goes_out_with_unsaved_settings_and_says_why_it_could_not()
    {
        await using var p = await Pipeline.CreateAsync();
        var forwarder = p.Services.GetRequiredService<SyslogForwarder>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var config = new SyslogConfig { Host = "127.0.0.1", Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port, Facility = 13 };
        Assert.Null(await forwarder.TestAsync(config, "carol"));
        var text = Encoding.UTF8.GetString((await udp.ReceiveAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token)).Buffer);
        Assert.Matches(@"^<109>1 .* topfeed \d+ test \[topfeed@32473 user=""carol""\] Test message from TopFeed, sent by carol$", text);

        // A TCP port nobody listens on.
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.NotNull(await forwarder.TestAsync(config with { Protocol = SyslogProtocol.Tcp, Port = port }, "carol"));
        Assert.Equal("Enter the syslog server.", await forwarder.TestAsync(config with { Host = "" }, "carol"));
    }

    [Fact]
    public async Task Over_TLS_the_certificate_of_the_server_must_be_trusted()
    {
        await using var p = await Pipeline.CreateAsync();
        var forwarder = p.Services.GetRequiredService<SyslogForwarder>();
        // A made-up certificate authority and a certificate for localhost signed by it.
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Syslog Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = serverRequest.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
        // Loaded from PKCS#12, as SslStream on macOS refuses a key that only lives in memory.
        using var server = X509CertificateLoader.LoadPkcs12(issued.CopyWithPrivateKey(serverKey).Export(X509ContentType.Pkcs12, "x"), "x");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = new SyslogConfig { Host = "localhost", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Protocol = SyslogProtocol.Tls };
        async Task<string?> ServeOnceAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var ssl = new SslStream(client.GetStream());
            // With TLS 1.3 the server side may finish the handshake before the client refuses the certificate: then the
            // read fails or ends at once. Either way no message arrives.
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server }, timeout.Token);
                // A whole frame, "length message", as a syslog server reads it: it may come in more than one read.
                var buffer = new byte[8192];
                var total = 0;
                while (true)
                {
                    var read = await ssl.ReadAsync(buffer.AsMemory(total), timeout.Token);
                    if (read == 0) return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total);
                    total += read;
                    var space = Array.IndexOf(buffer, (byte)' ', 0, total);
                    if (space > 0 && int.TryParse(Encoding.ASCII.GetString(buffer, 0, space), out var length) && total >= space + 1 + length)
                        return Encoding.UTF8.GetString(buffer, 0, total);
                }
            }
            catch (Exception) when (!timeout.IsCancellationRequested) { return null; }
        }

        var refused = ServeOnceAsync();
        var error = await forwarder.TestAsync(config, "dave");
        Assert.StartsWith("TLS: ", error);
        Assert.Contains("Certificates page", error);
        Assert.Null(await refused);

        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Syslog Test CA", Encoding.ASCII.GetBytes(ca.ExportCertificatePem()), "admin");
        var served = ServeOnceAsync();
        Assert.Null(await forwarder.TestAsync(config, "dave"));
        Assert.Matches(@"^\d+ <133>1 .* test \[topfeed@32473 user=""dave""\]", await served);
    }
}
