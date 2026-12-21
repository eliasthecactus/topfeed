using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Syslog;

/// <summary>
/// Sends the messages of the <see cref="SyslogQueue"/> to the syslog server of the settings: over UDP as one datagram
/// each, over TCP and TLS with octet counting (RFC 6587, RFC 5425). A server certificate is checked like every other
/// connection of TopFeed: the system's trust plus the certificate authorities on the Certificates page. When the server
/// cannot be reached, the message is tried again, after 5 seconds and then less and less often up to every minute,
/// while new messages wait in the queue.
/// </summary>
public sealed class SyslogForwarder(SyslogQueue queue, SettingsStore settings, TrustedCaStore? trustedCas, ILogger<SyslogForwarder> log) : BackgroundService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5), LastRetry = TimeSpan.FromMinutes(1);
    private SyslogConfig _config = new();
    private volatile bool _reload = true;
    private Connection? _connection;
    // Cancelled (never disposed: it holds no timer) when the syslog settings change, which ends a wait at once.
    private CancellationTokenSource _wake = new();
    private DateTimeOffset _lastWarning;
    // After the settings could not be read (the database is down): not tried again before this. Reading them logs an
    // error of its own, which the log sink queues, so without a pause every failure would start the next one at once.
    private DateTimeOffset _reloadAfter;
    private TimeSpan _reloadWait = FirstRetry;

    public DateTimeOffset? LastSentAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? LastErrorAt { get; private set; }
    public long Sent { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        settings.Changed += OnSettingChanged;
        try
        {
            // The settings first: a change of them must be told to the server of before, also the first one after a
            // start. Until they are read the queue keeps every message.
            while (!await ReloadAsync(ct)) await WaitAsync(TimeSpan.FromTicks(Math.Max(0, (_reloadAfter - queue.Time.GetUtcNow()).Ticks)), ct);
            SyslogEvent? retry = null;
            var wait = FirstRetry;
            while (!ct.IsCancellationRequested)
            {
                var e = retry ?? await queue.Reader.ReadAsync(ct);
                var again = retry is not null;
                retry = null;
                if (e.IsSyslogChange && !again)
                {
                    // The new settings are stored when the entry is queued. Switching off or moving to another server
                    // is still told to the server of before; the new server gets the entry below like any other. The
                    // settings of before are the old value of the entry: what the forwarder read last may already be the
                    // new ones (read right after a start).
                    var before = Json.TryRead<SyslogConfig>(e.Value("old")) ?? _config;
                    await ReloadAsync(ct);
                    if (SyslogQueue.Wants(before, SyslogKind.Audit) && !(SyslogQueue.Wants(_config, SyslogKind.Audit) && SameServer(before, _config)))
                        await TrySendOnceAsync(before, e, ct);
                }
                else if (_reload && queue.Time.GetUtcNow() >= _reloadAfter) await ReloadAsync(ct);
                var cfg = _config;
                if (!SyslogQueue.Wants(cfg, e.Kind, e.Severity)) continue;
                try
                {
                    await SendAsync(cfg, e, ct);
                    wait = FirstRetry;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await CloseAsync();
                    Failed(cfg, ex);
                    retry = e;
                    await WaitAsync(wait, ct);
                    wait = Next(wait);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            settings.Changed -= OnSettingChanged;
            await CloseAsync();
        }
    }

    /// <summary>
    /// Sends one test message with <paramref name="config"/>, saved or not, over a connection of its own.
    /// Returns null when it was sent (over UDP that does not say it arrived), else why not.
    /// </summary>
    public async Task<string?> TestAsync(SyslogConfig config, string user, CancellationToken ct = default)
    {
        if (config.Check() is { } invalid) return invalid;
        if (config.Host.Trim().Length == 0) return "Enter the syslog server.";
        try
        {
            await using var c = await Connection.OpenAsync(config, trustedCas, ct);
            await c.SendAsync(Format(config, new SyslogEvent(SyslogKind.Test, queue.Time.GetUtcNow(), SyslogSeverity.Notice,
                $"Test message from TopFeed, sent by {user}", [new("user", user)])), ct);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Reason(ex);
        }
    }

    private void OnSettingChanged(string key)
    {
        if (key != SettingKeys.Syslog) return;
        _reload = true;
        _reloadAfter = default;
        // Not disposed: the forwarder may be reading its token right now.
        Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();
    }

    private static TimeSpan Next(TimeSpan wait) => TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, LastRetry.Ticks));

    /// <summary>Waits, or less when the syslog settings change.</summary>
    private async Task WaitAsync(TimeSpan wait, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Volatile.Read(ref _wake).Token);
        try { await Task.Delay(wait, linked.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    /// <returns>False when the settings could not be read; the old ones stay, and the next try waits.</returns>
    private async Task<bool> ReloadAsync(CancellationToken ct)
    {
        _reload = false;
        try
        {
            var cfg = await settings.SyslogAsync(ct);
            // Switched off: the connection is not kept open either.
            if (!cfg.Enabled || cfg.Host != _config.Host || cfg.EffectivePort != _config.EffectivePort || cfg.Protocol != _config.Protocol) await CloseAsync();
            _config = cfg;
            queue.Apply(cfg);
            if (!cfg.Enabled) { LastError = null; LastErrorAt = null; }
            _reloadWait = FirstRetry;
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _reload = true;
            _reloadAfter = queue.Time.GetUtcNow() + _reloadWait;
            _reloadWait = Next(_reloadWait);
            log.LogWarning("The syslog settings could not be read: {Error}", ex.Message);
            return false;
        }
    }

    private async Task SendAsync(SyslogConfig cfg, SyslogEvent e, CancellationToken ct)
    {
        if (_connection is { IsBroken: true }) await CloseAsync();
        _connection ??= await Connection.OpenAsync(cfg, trustedCas, ct);
        await _connection.SendAsync(Format(cfg, e), ct);
        LastSentAt = queue.Time.GetUtcNow();
        Sent++;
        if (LastError is not null)
        {
            log.LogInformation("The syslog server {Host}:{Port} can be reached again.", cfg.Host, cfg.EffectivePort);
            LastError = null;
            LastErrorAt = null;
        }
    }

    /// <summary>One attempt over a connection of its own, for the server of before: a failure is only logged.</summary>
    private async Task TrySendOnceAsync(SyslogConfig cfg, SyslogEvent e, CancellationToken ct)
    {
        try
        {
            await using var c = await Connection.OpenAsync(cfg, trustedCas, ct);
            await c.SendAsync(Format(cfg, e), ct);
            Sent++;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The change of the syslog settings could not be sent to {Host}:{Port}: {Error}", cfg.Host, cfg.EffectivePort, Reason(ex));
        }
    }

    private static bool SameServer(SyslogConfig a, SyslogConfig b) =>
        string.Equals(a.Host.Trim(), b.Host.Trim(), StringComparison.OrdinalIgnoreCase) && a.EffectivePort == b.EffectivePort && a.Protocol == b.Protocol;

    private static byte[] Format(SyslogConfig cfg, SyslogEvent e) =>
        Rfc5424.Format(e, cfg.Facility, cfg.Hostname.Trim() is { Length: > 0 } name ? name : Environment.MachineName, Environment.ProcessId,
            cfg.Protocol == SyslogProtocol.Udp ? Rfc5424.UdpMaxBytes : Rfc5424.StreamMaxBytes);

    private void Failed(SyslogConfig cfg, Exception ex)
    {
        var now = queue.Time.GetUtcNow();
        LastError = Reason(ex);
        LastErrorAt = now;
        // Logged at most every 15 minutes; the syslog page shows the last error. Never sent to syslog itself (see the sink).
        if (now - _lastWarning < TimeSpan.FromMinutes(15)) return;
        _lastWarning = now;
        log.LogWarning("The syslog server {Host}:{Port} ({Protocol}) cannot be reached: {Error}. {Count} message(s) wait.",
            cfg.Host, cfg.EffectivePort, cfg.Protocol, LastError, queue.Count + 1);
    }

    private static string Reason(Exception ex) => ex switch
    {
        AuthenticationException => $"TLS: {ex.Message} Is the certificate of the syslog server trusted (Certificates page)?",
        OperationCanceledException or TimeoutException => "No answer within 10 seconds.",
        SocketException s => $"{s.Message} ({s.SocketErrorCode})",
        _ => ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message,
    };

    private async Task CloseAsync()
    {
        var c = Interlocked.Exchange(ref _connection, null);
        if (c is not null) await c.DisposeAsync();
    }

    /// <summary>One connection to the syslog server.</summary>
    private sealed class Connection : IAsyncDisposable
    {
        private UdpClient? _udp;
        private TcpClient? _tcp;
        private Stream? _stream;

        public static async Task<Connection> OpenAsync(SyslogConfig cfg, TrustedCaStore? trustedCas, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            var host = cfg.Host.Trim();
            var c = new Connection();
            try
            {
                if (cfg.Protocol == SyslogProtocol.Udp)
                {
                    var address = IPAddress.TryParse(host, out var ip) ? ip : (await Dns.GetHostAddressesAsync(host, timeout.Token)).First();
                    c._udp = new UdpClient(address.AddressFamily);
                    c._udp.Connect(address, cfg.EffectivePort);
                    return c;
                }
                c._tcp = new TcpClient();
                await c._tcp.ConnectAsync(host, cfg.EffectivePort, timeout.Token);
                c._stream = c._tcp.GetStream();
                if (cfg.Protocol == SyslogProtocol.Tls)
                {
                    var ssl = new SslStream(c._stream, leaveInnerStreamOpen: false);
                    c._stream = ssl;
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        RemoteCertificateValidationCallback = trustedCas is null ? null : trustedCas.Validate,
                    }, timeout.Token);
                }
                return c;
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
        }

        /// <summary>The server closed the TCP connection: a write would seem to work and the message would be lost.</summary>
        public bool IsBroken
        {
            get
            {
                if (_tcp?.Client is not { } socket) return false;
                try { return !socket.Connected || (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0); }
                catch (Exception) { return true; }
            }
        }

        public async Task SendAsync(byte[] message, CancellationToken ct)
        {
            if (_udp is not null)
            {
                await _udp.SendAsync(message, ct);
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            // Octet counting: the length, a space, the message. One write, so a frame is one TLS record and never half sent.
            var prefix = Encoding.ASCII.GetBytes($"{message.Length} ");
            var frame = new byte[prefix.Length + message.Length];
            prefix.CopyTo(frame, 0);
            message.CopyTo(frame, prefix.Length);
            await _stream!.WriteAsync(frame, timeout.Token);
            await _stream.FlushAsync(timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            if (_stream is not null) { try { await _stream.DisposeAsync(); } catch (Exception) { } }
            _tcp?.Dispose();
            _udp?.Dispose();
        }
    }
}
