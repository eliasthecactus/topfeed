using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Host.Agent;
using TopFeed.Host.Api;
using TopFeed.Host.Security;
using TopFeed.Sources.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>Fixes from the external code review in the host: sign-in, agent scripts, rate limits, certificates, key ring.</summary>
public sealed class HostHardeningUnitTests
{
    private static IConfiguration Config(params (string Key, string Value)[] v) =>
        new ConfigurationBuilder().AddInMemoryCollection(v.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

    private static HttpRequest Request(string host, string scheme = "https")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = scheme;
        ctx.Request.Host = new HostString(host);
        return ctx.Request;
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/devices?tab=review", "/devices?tab=review")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData("/\t\\evil.example", "/")]
    [InlineData("/\n/evil.example", "/")]
    [InlineData("/a\\b", "/")]
    [InlineData("/a\u0000b", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("", "/")]
    [InlineData(null, "/")]
    public void Return_url_stays_on_the_site(string? url, string expected) =>
        Assert.Equal(expected, AccountEndpoints.SafeReturnUrl(url));

    [Fact]
    public void Local_admin_is_on_by_default_also_next_to_entra_id()
    {
        Assert.True(LocalAdminService.IsEnabled(Config()));
        Assert.True(LocalAdminService.IsEnabled(Config(("AzureAd:ClientId", "11111111-1111-1111-1111-111111111111"))));
        Assert.False(LocalAdminService.IsEnabled(Config(("AzureAd:ClientId", "x"), ("LocalAdmin:Enabled", "false"))));
        Assert.True(LocalAdminService.IsEnabled(Config(("LocalAdmin:Enabled", "true"))));
    }

    [Fact]
    public void Script_address_never_comes_from_an_unknown_host()
    {
        var production = new TestEnvironment();
        var scripts = new AgentScripts(Config(("Tls:Hostnames", "topfeed.example.ch, 10.1.2.3")), production);

        // A made-up Host header gets a script without an address, the same for every such host.
        Assert.Equal("", scripts.ServerFor(Request("evil.example"), []));
        Assert.Equal("", scripts.ServerFor(Request("topfeed.example.ch.evil.example:8443"), []));
        Assert.Equal("", scripts.ServerFor(Request("10.1.2.4"), []));

        // Names the server is configured for keep working without Agent:PublicUrl.
        Assert.Equal("https://topfeed.example.ch", scripts.ServerFor(Request("topfeed.example.ch"), []));
        Assert.Equal("https://TOPFEED.example.ch:8443", scripts.ServerFor(Request("TOPFEED.example.ch:8443"), []));
        Assert.Equal("https://10.1.2.3", scripts.ServerFor(Request("10.1.2.3"), []));
        Assert.Equal("http://localhost:8080", scripts.ServerFor(Request("localhost:8080", "http"), []));
        Assert.Equal("https://[::1]:8443", scripts.ServerFor(Request("[::1]:8443"), []));
        Assert.Equal($"https://{Environment.MachineName}", scripts.ServerFor(Request(Environment.MachineName), []));

        // Addresses from the Agent deployment page: the address itself, and its host under another port.
        string[] addresses = ["https://proxy.example.ch/"];
        Assert.Equal("https://proxy.example.ch", scripts.ServerFor(Request("proxy.example.ch"), addresses));
        Assert.Equal("https://proxy.example.ch:444", scripts.ServerFor(Request("proxy.example.ch:444"), addresses));
        Assert.Equal("", scripts.ServerFor(Request("other.example.ch"), addresses));

        // Agent:PublicUrl pins the address whatever the request says.
        var pinned = new AgentScripts(Config(("Agent:PublicUrl", "https://topfeed.example.ch/")), production);
        Assert.Equal("https://topfeed.example.ch", pinned.ServerFor(Request("evil.example"), []));

        // In Development the address of the request counts.
        var development = new AgentScripts(Config(), new TestEnvironment { EnvironmentName = Environments.Development });
        Assert.Equal("http://devbox.local:5000", development.ServerFor(Request("devbox.local:5000", "http"), []));
    }

    [Fact]
    public void Wildcard_names_cover_one_label()
    {
        var scripts = new AgentScripts(Config(("Tls:Hostnames", "*.example.ch")), new TestEnvironment());
        Assert.True(scripts.IsKnownHost("topfeed.example.ch", []));
        Assert.False(scripts.IsKnownHost("a.b.example.ch", []));
        Assert.False(scripts.IsKnownHost("example.ch", []));
        Assert.False(scripts.IsKnownHost("", []));
    }

    [Fact]
    public void Script_without_an_address_leaves_the_configuration_empty()
    {
        var scripts = new AgentScripts(Config());
        var windows = scripts.Render(AgentPlatform.Windows, "", null);
        var unix = scripts.Render(AgentPlatform.Unix, "", null);
        Assert.DoesNotContain(AgentScripts.ServerPlaceholder, windows);
        Assert.DoesNotContain(AgentScripts.ServerPlaceholder, unix);
        Assert.Contains("$ConfiguredServer = ''", windows);
        Assert.Contains("CONFIGURED_SERVER=''", unix);
        Assert.Throws<ArgumentException>(() => scripts.Render(AgentPlatform.Unix, "https://x'; rm -rf /", null));
    }

    [Theory]
    [InlineData("0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF", false)]
    [InlineData("0123456789abcde", false)]
    [InlineData("0123456789abcdef0", false)]
    [InlineData("0123456789abcdeg", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_key_ids_are_looked_up(string? value, bool expected) => Assert.Equal(expected, AgentEndpoints.LooksLikeKeyId(value));

    [Fact]
    public void Per_agent_limit_counts_each_agent_on_its_own()
    {
        using var limits = new AgentRateLimiter(Config(("Ingest:PerAgentPerHour", "2"), ("Ingest:CheckInsPerAgentPerHour", "3")));
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        Assert.True(limits.TryAcquire(AgentLimit.Ingest, a));
        Assert.True(limits.TryAcquire(AgentLimit.Ingest, a.ToUpperInvariant()));
        Assert.False(limits.TryAcquire(AgentLimit.Ingest, a));
        // Another agent and another kind of request have their own count.
        Assert.True(limits.TryAcquire(AgentLimit.Ingest, b));
        for (var i = 0; i < 3; i++) Assert.True(limits.TryAcquire(AgentLimit.CheckIn, a));
        Assert.False(limits.TryAcquire(AgentLimit.CheckIn, a));
        Assert.True(limits.TryAcquire(AgentLimit.Extension, a));
    }

    [Fact]
    public void Unreadable_request_bodies_are_client_errors()
    {
        static int? Status(Exception ex) => (Endpoints.BodyProblem(ex) as IStatusCodeHttpResult)?.StatusCode;
        Assert.Equal(413, Status(new Endpoints.PayloadTooLargeException()));
        Assert.Equal(413, Status(new BadHttpRequestException("Request body too large.", 413)));
        Assert.Equal(400, Status(new BadHttpRequestException("Unexpected end of request content.")));
        Assert.Equal(400, Status(new System.Text.Json.JsonException("bad")));
        Assert.Equal(400, Status(new InvalidDataException("The archive entry was compressed using an unsupported compression method.")));
        Assert.Null(Endpoints.BodyProblem(new InvalidOperationException("something else")));
    }

    [Fact]
    public void Key_ring_can_be_encrypted_with_a_certificate_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "topfeed-dp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var keys = Path.Combine(dir, "keys");
            var pfx = Path.Combine(dir, "ring.pfx");
            var passwordFile = Path.Combine(dir, "ring.password");
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=TopFeed key ring", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
                File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, "ring-password"));
            }
            File.WriteAllText(passwordFile, "ring-password\n");
            var config = Config(("DataProtection:KeyDirectory", keys), ("DataProtection:CertificatePath", pfx), ("DataProtection:CertificatePasswordFile", passwordFile));

            IDataProtector Protector(IConfiguration c, out IReadOnlyList<string> warnings)
            {
                var services = new ServiceCollection();
                services.AddLogging();
                warnings = DataProtectionSetup.Configure(services.AddDataProtection(), c, dir);
                return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
            }

            var secret = Protector(config, out var none).Protect("integration password");
            Assert.Empty(none);
            // The key file holds the key encrypted, and a second start (new process) reads it with the same certificate.
            var xml = File.ReadAllText(Assert.Single(Directory.GetFiles(keys, "key-*.xml")));
            Assert.Contains("EncryptedData", xml);
            Assert.DoesNotContain("<masterKey", xml);
            Assert.Equal("integration password", Protector(config, out _).Unprotect(secret));

            // Nothing configured: the default folder and the unencrypted key ring are both named.
            Protector(Config(), out var both);
            Assert.Equal(2, both.Count);
            Assert.Contains(both, w => w.Contains("DataProtection:KeyDirectory is not set"));
            Assert.Contains(both, w => w.Contains("not encrypted"));

            // Clear errors instead of a stack trace from the platform.
            var wrongPassword = Config(("DataProtection:KeyDirectory", keys), ("DataProtection:CertificatePath", pfx), ("DataProtection:CertificatePassword", "wrong"));
            Assert.Contains("cannot be opened", Assert.Throws<InvalidOperationException>(() => Protector(wrongPassword, out _)).Message);
            var missing = Config(("DataProtection:KeyDirectory", keys), ("DataProtection:CertificatePath", Path.Combine(dir, "missing.pfx")));
            Assert.Contains("cannot be read", Assert.Throws<InvalidOperationException>(() => Protector(missing, out _)).Message);
            var twice = Config(("DataProtection:CertificatePath", pfx), ("DataProtection:CertificateThumbprint", "AB"));
            Assert.Contains("not both", Assert.Throws<InvalidOperationException>(() => Protector(twice, out _)).Message);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

[Collection("pipeline")]
public sealed class HostHardeningTests
{
    private const string Password = "correct horse battery staple";

    private static IConfiguration Config(params (string Key, string Value)[] v) =>
        new ConfigurationBuilder().AddInMemoryCollection(v.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

    private static ServerCertificateService Certificates(Pipeline p, params (string Key, string Value)[] settings) =>
        new(new DbStateStore(p.DbFactory), p.Services.GetRequiredService<SecretProtector>(), Config(settings), new TestEnvironment(), NullLogger<ServerCertificateService>.Instance);

    [Fact]
    public async Task Local_admin_service_is_enabled_next_to_entra_id_unless_switched_off()
    {
        await using var p = await Pipeline.CreateAsync();
        var entra = ("AzureAd:ClientId", "11111111-1111-1111-1111-111111111111");
        Assert.True(new LocalAdminService(new DbStateStore(p.DbFactory), Config(entra), NullLogger<LocalAdminService>.Instance).Enabled);
        Assert.False(new LocalAdminService(new DbStateStore(p.DbFactory), Config(entra, ("LocalAdmin:Enabled", "false")), NullLogger<LocalAdminService>.Instance).Enabled);
    }

    [Fact]
    public async Task Sign_in_lockout_holds_under_parallel_attempts_from_many_addresses()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = new LocalAdminService(new DbStateStore(p.DbFactory), Config(), NullLogger<LocalAdminService>.Instance, time);
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));

        // Many addresses at once, several attempts each: nothing throws, and every address is counted on its own.
        var addresses = Enumerable.Range(1, 80).Select(i => $"10.9.{i / 250}.{i % 250}").ToList();
        var results = await Task.WhenAll(addresses.SelectMany(a => Enumerable.Range(0, 2).Select(_ => Task.Run(() => admin.VerifyAsync("admin", "wrong password 1", a)))));
        Assert.All(results, r => Assert.Equal(SignInResult.Failed, r.Result));
        Assert.Equal(addresses.Count, admin.TrackedAddresses);

        // Five parallel failures from one address lock exactly that address; the right password does not get through.
        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => admin.VerifyAsync("admin", "wrong password 2", "10.8.0.1"))));
        Assert.Equal(4, parallel.Count(r => r.Result == SignInResult.Failed));
        Assert.Equal(4, parallel.Count(r => r.Result == SignInResult.LockedOut));
        Assert.Equal(SignInResult.LockedOut, (await admin.VerifyAsync("admin", Password, "10.8.0.1")).Result);
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("admin", Password, "10.8.0.2")).Result);

        // After the lock time the address may try again, and ended entries leave the table.
        time.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("admin", Password, "10.8.0.1")).Result);
        Assert.True(admin.TrackedAddresses <= addresses.Count);
    }

    [Fact]
    public async Task Two_instances_creating_the_administrator_together_do_not_fail()
    {
        await using var p = await Pipeline.CreateAsync();
        var config = Config(("LocalAdmin:Password", Password), ("LocalAdmin:Username", "operator"));
        for (var round = 0; round < 5; round++)
        {
            var instances = Enumerable.Range(0, 4).Select(_ => new LocalAdminService(new DbStateStore(p.DbFactory), config, NullLogger<LocalAdminService>.Instance)).ToList();
            var created = await Task.WhenAll(instances.Select(i => Task.Run(() => i.ProvisionFromConfigurationAsync(config))));
            Assert.Equal(1, created.Count(c => c));
            Assert.All(instances, i => Assert.True(i.ExistsAsync().AsTask().Result));
            Assert.Equal(1, await p.QueryAsync(db => db.Settings.CountAsync(s => s.Key == LocalAdminService.SettingKey)));
            Assert.Equal(SignInResult.Success, (await instances[^1].VerifyAsync("operator", Password, null)).Result);
            await instances[0].ResetAsync();
        }
    }

    [Fact]
    public async Task Two_instances_creating_the_server_certificate_together_present_the_same_one()
    {
        await using var p = await Pipeline.CreateAsync();
        for (var round = 0; round < 3; round++)
        {
            var instances = Enumerable.Range(0, 4).Select(_ => Certificates(p)).ToList();
            await Task.WhenAll(instances.Select(i => Task.Run(() => i.EnsureAsync())));
            Assert.Single(instances.Select(i => i.Info!.Sha256).Distinct());
            await p.QueryAsync(db => db.Settings.Where(s => s.Key == ServerCertificateService.SettingKey).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Names_that_cannot_go_into_a_certificate_do_not_stop_the_start()
    {
        await using var p = await Pipeline.CreateAsync();
        var service = Certificates(p, ("Tls:Hostnames", "topfeed.example.ch, not a/host!name, bad name"), ("Agent:PublicUrl", "https://agents.example.ch"));
        await service.EnsureAsync();
        Assert.Contains("topfeed.example.ch", service.Info!.Names);
        Assert.Contains("agents.example.ch", service.Info.Names);
        Assert.Contains("localhost", service.Info.Names);
        Assert.DoesNotContain(service.Info.Names, n => n.Contains('/') || n.Contains('!'));

        // Names an administrator types on the Certificates page are still refused with a message.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UseSelfSignedAsync(["not a/host!name"], "admin"));
    }

    [Fact]
    public async Task Uploading_something_that_is_no_certificate_is_refused_with_a_message()
    {
        await using var p = await Pipeline.CreateAsync();
        var service = Certificates(p);
        await service.EnsureAsync();
        var before = service.Info!.Sha256;
        var garbage = new byte[2048];
        new Random(7).NextBytes(garbage);
        byte[][] files = [garbage, [0x30, 0x82, 0x01, 0x00, 0xFF, 0xFF], "just some text"u8.ToArray(), [0x00]];
        foreach (var file in files)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(file, null, null, "admin"));
            Assert.Contains("no certificate", ex.Message);
        }
        Assert.Equal(before, service.Info.Sha256);
    }

    [Fact]
    public async Task Names_in_the_server_certificate_are_known_hosts_for_the_agent_script()
    {
        await using var p = await Pipeline.CreateAsync();
        var config = Config(("Tls:Hostnames", "topfeed.example.ch"));
        var certificates = new ServerCertificateService(new DbStateStore(p.DbFactory), p.Services.GetRequiredService<SecretProtector>(), config, new TestEnvironment(), NullLogger<ServerCertificateService>.Instance);
        await certificates.UseSelfSignedAsync(["inventory.example.ch"], "admin");
        // The script service only reads the certificate here, not Tls:Hostnames.
        var scripts = new AgentScripts(Config(), new TestEnvironment(), certificates);
        Assert.True(scripts.IsKnownHost("inventory.example.ch", []));
        Assert.True(scripts.IsKnownHost("topfeed.example.ch", []));
        Assert.False(scripts.IsKnownHost("evil.example", []));
    }
}
