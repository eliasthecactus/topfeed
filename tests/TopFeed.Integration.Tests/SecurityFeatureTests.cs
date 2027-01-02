using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Host.Security;
using TopFeed.Sources.Security;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>A small certificate authority for tests.</summary>
internal sealed class TestCa : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);
    public X509Certificate2 Certificate { get; }

    public TestCa(string name = "Test Root CA", int validDays = 5 * 365)
    {
        var req = new CertificateRequest($"CN={name}", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        Certificate = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(validDays));
    }

    public byte[] Pem => Encoding.ASCII.GetBytes(Certificate.ExportCertificatePem());

    /// <summary>Issues a server certificate (with its key) for the given DNS names.</summary>
    public X509Certificate2 IssueServer(params string[] dnsNames) => IssueServer(90, dnsNames);

    public X509Certificate2 IssueServer(int validDays, params string[] dnsNames) => Issue(validDays, null, dnsNames);

    /// <summary>A certificate for a name but only for client authentication (e.g. a user or device certificate).</summary>
    public X509Certificate2 IssueClientOnly(params string[] dnsNames) => Issue(90, "1.3.6.1.5.5.7.3.2", dnsNames);

    private X509Certificate2 Issue(int validDays, string? onlyUsage, string[] dnsNames)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={dnsNames[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in dnsNames) san.AddDnsName(n);
        req.CertificateExtensions.Add(san.Build());
        if (onlyUsage is not null)
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(onlyUsage)], false));
        using var issued = Sign(req, validDays);
        using var withKey = issued.CopyWithPrivateKey(key);
        // Round trip through PKCS#12 so the key is usable for SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Signs a PEM signing request, keeping its subject and extensions.</summary>
    public byte[] SignCsr(string csrPem)
    {
        var req = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        using var issued = Sign(req);
        return Encoding.ASCII.GetBytes(issued.ExportCertificatePem());
    }

    private X509Certificate2 Sign(CertificateRequest req, int validDays = 90) =>
        req.Create(Certificate.SubjectName, X509SignatureGenerator.CreateForRSA(_key, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(validDays), RandomNumberGenerator.GetBytes(12));

    public void Dispose()
    {
        Certificate.Dispose();
        _key.Dispose();
    }
}

/// <summary>Loopback HTTPS endpoint that answers every request with 200.</summary>
internal sealed class TlsTestServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate;
    private readonly Task _loop;
    public int Port { get; }

    public TlsTestServer(X509Certificate2 certificate)
    {
        _certificate = certificate;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                try
                {
                    using var c = client;
                    await using var ssl = new SslStream(c.GetStream());
                    await ssl.AuthenticateAsServerAsync(_certificate);
                    var buffer = new byte[4096];
                    _ = await ssl.ReadAsync(buffer);
                    await ssl.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                }
                catch (Exception)
                {
                    // The client refused the certificate: expected in the negative tests.
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _loop;
        _certificate.Dispose();
    }
}

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class TestEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Production;
    public string ApplicationName { get; set; } = "TopFeed.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

[Collection("pipeline")]
public sealed class TrustedCaTests
{
    [Fact]
    public async Task Uploaded_ca_makes_outbound_tls_trusted_and_host_names_are_still_checked()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa();
        await using var server = new TlsTestServer(ca.IssueServer("localhost"));
        var store = p.Services.GetRequiredService<TrustedCaStore>();
        HttpClient Client() => new(store.CreateHandler()) { Timeout = TimeSpan.FromSeconds(10) };

        // Unknown authority: refused.
        using (var http = Client())
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://localhost:{server.Port}/"));

        var added = await store.AddAsync("Company PKI", ca.Pem, "tester");
        Assert.Single(added);
        Assert.True(added[0].IsRoot);
        Assert.Empty(await store.AddAsync("again", ca.Pem, "tester"));

        using (var http = Client())
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://localhost:{server.Port}/")).StatusCode);

        // The certificate is for "localhost": another name must still fail although the authority is trusted.
        using (var http = Client())
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://127.0.0.1:{server.Port}/"));

        // Right name and trusted authority, but a client certificate: not accepted as a server.
        await using (var clientOnly = new TlsTestServer(ca.IssueClientOnly("localhost")))
        using (var http = Client())
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://localhost:{clientOnly.Port}/"));

        await store.RemoveAsync(added[0].Id, "tester");
        using (var http = Client())
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://localhost:{server.Port}/"));

        var audit = await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "trusted_ca").OrderBy(a => a.Id).Select(a => a.NewValue).ToListAsync());
        Assert.Equal(2, audit.Count);
        Assert.StartsWith("added:", audit[0]);
        Assert.Equal("(removed)", audit[1]);
    }

    [Fact]
    public async Task Private_keys_and_non_certificates_are_rejected()
    {
        await using var p = await Pipeline.CreateAsync();
        var store = p.Services.GetRequiredService<TrustedCaStore>();
        using var key = RSA.Create(2048);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(null, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()), "tester"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(null, "not a certificate"u8.ToArray(), "tester"));
        Assert.Empty(await store.ListAsync());
    }
}

[Collection("pipeline")]
public sealed class LocalAdminTests
{
    private const string Password = "correct horse battery staple";

    private static LocalAdminService Service(Pipeline p, ManualTime time) =>
        new(new DbStateStore(p.DbFactory), new ConfigurationBuilder().Build(), NullLogger<LocalAdminService>.Instance, time);

    [Fact]
    public async Task Admin_can_only_be_created_once_and_only_inside_the_setup_window()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = Service(p, time);
        Assert.False(await admin.ExistsAsync());
        Assert.Equal(TimeSpan.FromMinutes(5), admin.SetupWindow);

        Assert.NotNull(await admin.CreateAsync("admin", "short", "short", null));
        Assert.NotNull(await admin.CreateAsync("admin", Password, Password + "x", null));

        // Window passed: refused, also with a valid password.
        time.Now += TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1));
        Assert.False(admin.SetupWindowOpen);
        Assert.Contains("Restart", await admin.CreateAsync("admin", Password, Password, null));
        Assert.False(await p.QueryAsync(db => db.Settings.AnyAsync(s => s.Key == LocalAdminService.SettingKey)));

        // A restart opens a new window.
        var restarted = Service(p, time);
        Assert.True(restarted.SetupWindowOpen);
        Assert.Null(await restarted.CreateAsync("admin", Password, Password, "10.0.0.9"));
        Assert.True(await restarted.ExistsAsync());
        Assert.Contains("already exists", await restarted.CreateAsync("other", Password, Password, null));

        // The password is stored as a hash only.
        var json = await p.QueryAsync(db => db.Settings.Where(s => s.Key == LocalAdminService.SettingKey).Select(s => s.ValueJson).SingleAsync());
        Assert.DoesNotContain(Password, json);
    }

    [Fact]
    public async Task Admin_can_be_created_from_the_configuration_without_overwriting_a_later_password()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        static IConfiguration Config(params (string Key, string Value)[] v) =>
            new ConfigurationBuilder().AddInMemoryCollection(v.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

        // Too short: nothing is created and the browser setup stays possible.
        var admin = Service(p, time);
        Assert.False(await admin.ProvisionFromConfigurationAsync(Config(("LocalAdmin:Password", "short"))));
        Assert.False(await admin.ExistsAsync());
        Assert.False(await admin.ProvisionFromConfigurationAsync(Config()));

        // From a file (container secret), with a trailing newline and an own user name. Works after the setup window too.
        var file = Path.Combine(Path.GetTempPath(), "topfeed-test-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, Password + "\n");
        try
        {
            time.Now += TimeSpan.FromMinutes(30);
            Assert.True(await admin.ProvisionFromConfigurationAsync(Config(("LocalAdmin:PasswordFile", file), ("LocalAdmin:Username", "operator"))));
        }
        finally { File.Delete(file); }
        Assert.True(await admin.ExistsAsync());
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("operator", Password, null)).Result);
        var json = await p.QueryAsync(db => db.Settings.Where(s => s.Key == LocalAdminService.SettingKey).Select(s => s.ValueJson).SingleAsync());
        Assert.DoesNotContain(Password, json);
        Assert.Contains(await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "local_admin").Select(a => a.NewValue).ToListAsync()),
            v => v!.Contains("from the configuration") && !v.Contains(Password));

        // The next start with another configured password changes nothing.
        const string changed = "changed in the browser 77";
        Assert.Null(await admin.ChangePasswordAsync("operator", Password, changed, changed));
        var restarted = Service(p, time);
        Assert.False(await restarted.ProvisionFromConfigurationAsync(Config(("LocalAdmin:Password", "another configured one 1"))));
        Assert.Equal(SignInResult.Success, (await restarted.VerifyAsync("operator", changed, null)).Result);

        // Reset plus password: the configured one applies.
        await restarted.ResetAsync();
        Assert.True(await restarted.ProvisionFromConfigurationAsync(Config(("LocalAdmin:Password", "another configured one 1"))));
        Assert.Equal(SignInResult.Success, (await restarted.VerifyAsync("admin", "another configured one 1", null)).Result);
    }

    [Fact]
    public async Task Sessions_end_when_the_password_changes_or_the_account_is_reset()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = Service(p, time);
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));
        var (_, state) = await admin.VerifyAsync("admin", Password, null);
        var session = state!.Stamp;
        Assert.True(await admin.IsSessionValidAsync(session));
        Assert.False(await admin.IsSessionValidAsync(null));
        Assert.False(await admin.IsSessionValidAsync("forged"));

        const string next = "another long passphrase 42";
        Assert.Null(await admin.ChangePasswordAsync("admin", Password, next, next));
        Assert.False(await admin.IsSessionValidAsync(session));
        var (_, changed) = await admin.VerifyAsync("admin", next, null);
        var newSession = changed!.Stamp;
        Assert.True(await admin.IsSessionValidAsync(newSession));

        // Another instance sees the reset within the cache time.
        await Service(p, time).ResetAsync();
        time.Now += TimeSpan.FromSeconds(31);
        Assert.False(await admin.IsSessionValidAsync(newSession));
    }

    [Fact]
    public async Task Viewers_sign_in_with_the_viewer_role_and_lose_their_session_with_the_account()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = Service(p, time);
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));
        const string first = "a viewer's own passphrase 1", next = "a viewer's own passphrase 2", last = "a viewer's own passphrase 3";

        // The same rules as for the administrator, and no name twice.
        Assert.NotNull(await admin.AddViewerAsync("anna", "short", "short", "admin"));
        Assert.NotNull(await admin.AddViewerAsync("anna", first, next, "admin"));
        Assert.NotNull(await admin.AddViewerAsync("ADMIN", first, first, "admin"));
        Assert.Null(await admin.AddViewerAsync("anna", first, first, "admin"));
        Assert.NotNull(await admin.AddViewerAsync("Anna", first, first, "admin"));
        Assert.Null(await admin.AddViewerAsync("beat", first, first, "admin"));

        var (_, adminAccount) = await admin.VerifyAsync("admin", Password, null);
        Assert.Equal(Roles.Admin, adminAccount!.Role);
        var (result, viewer) = await admin.VerifyAsync("Anna", first, null);
        Assert.Equal((SignInResult.Success, "anna", Roles.Viewer), (result, viewer!.Username, viewer.Role));
        Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("anna", Password, null)).Result);
        Assert.True(await admin.IsSessionValidAsync(viewer.Stamp));

        // Their own change and one by an administrator end the sessions of this account only.
        Assert.NotNull(await admin.ChangePasswordAsync("anna", "wrong", next, next));
        Assert.Null(await admin.ChangePasswordAsync("anna", first, next, next));
        Assert.False(await admin.IsSessionValidAsync(viewer.Stamp));
        var (_, again) = await admin.VerifyAsync("anna", next, null);
        Assert.Null(await admin.SetViewerPasswordAsync("anna", last, last, "admin"));
        Assert.False(await admin.IsSessionValidAsync(again!.Stamp));
        var (_, reset) = await admin.VerifyAsync("anna", last, null);
        Assert.True(await admin.IsSessionValidAsync(adminAccount.Stamp));

        Assert.Null(await admin.RemoveViewerAsync("anna", "admin"));
        Assert.NotNull(await admin.RemoveViewerAsync("anna", "admin"));
        Assert.False(await admin.IsSessionValidAsync(reset!.Stamp));
        Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("anna", last, null)).Result);
        Assert.Equal("beat", Assert.Single(await admin.ViewersAsync()).Username);
        Assert.Equal("admin", (await admin.AdministratorAsync())?.Username);

        // Neither the stored accounts nor the audit log show a password.
        var stored = await p.QueryAsync(db => db.Settings.Where(s => s.Key == LocalAdminService.ViewersKey).Select(s => s.ValueJson).SingleAsync());
        Assert.DoesNotContain(first, stored);
        var audit = await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "local_viewer").Select(a => a.Key + ": " + a.NewValue).ToListAsync());
        Assert.Equal(5, audit.Count);
        Assert.DoesNotContain(audit, a => a.Contains("passphrase"));
    }

    [Fact]
    public async Task A_new_administrator_cannot_take_the_name_of_a_viewer_and_viewers_need_local_sign_in()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = Service(p, time);
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));
        Assert.Null(await admin.AddViewerAsync("anna", Password, Password, "admin"));
        var (_, viewer) = await admin.VerifyAsync("anna", Password, null);
        await admin.ResetAsync();
        Assert.Contains("viewer", await admin.CreateAsync("Anna", Password, Password, null));
        Assert.False(await admin.ExistsAsync());

        var entraOnly = new LocalAdminService(new DbStateStore(p.DbFactory), new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["LocalAdmin:Enabled"] = "false" }).Build(), NullLogger<LocalAdminService>.Instance, time);
        Assert.False(await entraOnly.IsSessionValidAsync(viewer!.Stamp));
        Assert.NotNull(await entraOnly.AddViewerAsync("beat", Password, Password, "admin"));
    }

    [Fact]
    public async Task Lockout_is_per_client_address()
    {
        await using var p = await Pipeline.CreateAsync();
        var admin = Service(p, new ManualTime(DateTimeOffset.UtcNow));
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));
        for (var i = 0; i < 5; i++) await admin.VerifyAsync("admin", "wrong password " + i, "203.0.113.9");
        Assert.Equal(SignInResult.LockedOut, (await admin.VerifyAsync("admin", Password, "203.0.113.9")).Result);
        // The real administrator, elsewhere, is not locked out by a stranger.
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("admin", Password, "10.0.0.20")).Result);
    }

    [Fact]
    public async Task Sign_in_locks_after_repeated_failures_and_password_can_be_changed()
    {
        await using var p = await Pipeline.CreateAsync();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var admin = Service(p, time);
        Assert.Null(await admin.CreateAsync("admin", Password, Password, null));

        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("Admin", Password, null)).Result);
        Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("admin", "wrong password 1", null)).Result);
        Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("nobody", Password, null)).Result);
        for (var i = 0; i < 2; i++) Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("admin", "wrong password 2", null)).Result);
        Assert.Equal(SignInResult.LockedOut, (await admin.VerifyAsync("admin", "wrong password 3", null)).Result);
        // Locked: even the right password is refused until the lock ends.
        Assert.Equal(SignInResult.LockedOut, (await admin.VerifyAsync("admin", Password, null)).Result);
        time.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("admin", Password, null)).Result);

        const string next = "another long passphrase 42";
        Assert.NotNull(await admin.ChangePasswordAsync("admin", "not the current one", next, next));
        Assert.Null(await admin.ChangePasswordAsync("admin", Password, next, next));
        Assert.Equal(SignInResult.Failed, (await admin.VerifyAsync("admin", Password, null)).Result);
        Assert.Equal(SignInResult.Success, (await admin.VerifyAsync("admin", next, null)).Result);

        await admin.ResetAsync();
        Assert.False(await p.QueryAsync(db => db.Settings.AnyAsync(s => s.Key == LocalAdminService.SettingKey)));
    }
}

[Collection("pipeline")]
public sealed class ServerCertificateTests
{
    private static ServerCertificateService Service(Pipeline p, params (string Key, string Value)[] settings) =>
        new(new DbStateStore(p.DbFactory), p.Services.GetRequiredService<SecretProtector>(),
            new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build(),
            new TestEnvironment(), NullLogger<ServerCertificateService>.Instance);

    [Fact]
    public async Task Self_signed_certificate_is_created_kept_and_renewed_before_it_expires()
    {
        await using var p = await Pipeline.CreateAsync();
        var service = Service(p, ("Tls:Hostnames", "topfeed.example.ch, 10.1.2.3"));
        Assert.True(service.Enabled);
        await service.EnsureAsync();
        var first = service.Info!;
        Assert.True(first.IsSelfSigned);
        Assert.Contains("topfeed.example.ch", first.Names);
        Assert.Contains("10.1.2.3", first.Names);
        Assert.Contains("localhost", first.Names);
        Assert.InRange(first.DaysLeft, 390, 397);

        // A restart keeps it.
        var again = Service(p);
        await again.EnsureAsync();
        Assert.Equal(first.Sha256, again.Info!.Sha256);

        // Stored key material is encrypted.
        var json = await p.QueryAsync(db => db.Settings.Where(s => s.Key == ServerCertificateService.SettingKey).Select(s => s.ValueJson).SingleAsync());
        Assert.DoesNotContain("PRIVATE KEY", json);

        // 20 days before expiry: replaced by a fresh one.
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=old", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var old = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-377), DateTimeOffset.UtcNow.AddDays(20));
        var protector = p.Services.GetRequiredService<SecretProtector>();
        await p.QueryAsync(async db =>
        {
            var s = await db.Settings.SingleAsync(x => x.Key == ServerCertificateService.SettingKey);
            s.ValueJson = Json.Write(new ServerCertificateState { PfxProtected = protector.Protect(Convert.ToBase64String(old.Export(X509ContentType.Pkcs12))), Hostnames = ["kept.example.ch"] });
            return await db.SaveChangesAsync();
        });
        var renewing = Service(p);
        await renewing.EnsureAsync();
        Assert.True(renewing.Info!.DaysLeft > 390);
        Assert.Contains("kept.example.ch", renewing.Info.Names);
    }

    [Fact]
    public async Task The_self_signed_certificate_keeps_its_key_until_an_admin_asks_for_a_new_one()
    {
        await using var p = await Pipeline.CreateAsync();
        static string Key(ServerCertificateService service) => ServerCertificateService.KeySha256(service.Context.TargetCertificate);

        // An installation from before the key was stored on its own, with a certificate that is due for renewal.
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=old", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var old = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-377), DateTimeOffset.UtcNow.AddDays(20));
        var protector = p.Services.GetRequiredService<SecretProtector>();
        await p.QueryAsync(async db =>
        {
            await db.Settings.Where(x => x.Key == ServerCertificateService.SettingKey).ExecuteDeleteAsync();
            db.Settings.Add(new() { Key = ServerCertificateService.SettingKey, ValueJson = Json.Write(new ServerCertificateState { PfxProtected = protector.Protect(Convert.ToBase64String(old.Export(X509ContentType.Pkcs12))) }) });
            return await db.SaveChangesAsync();
        });
        var service = Service(p);
        await service.EnsureAsync();
        Assert.True(service.Info!.DaysLeft > 390);
        Assert.Equal(ServerCertificateService.KeySha256(old), Key(service));

        // Other names, and an uploaded certificate in between, do not change it either.
        await service.UseSelfSignedAsync(["other.example.ch"], "tester");
        Assert.Equal(ServerCertificateService.KeySha256(old), Key(service));
        using var ca = new TestCa();
        using (var server = ca.IssueServer("topfeed.example.ch"))
            await service.InstallAsync(server.Export(X509ContentType.Pkcs12), null, null, "tester");
        Assert.NotEqual(ServerCertificateService.KeySha256(old), Key(service));
        await service.UseSelfSignedAsync([], "tester");
        Assert.Equal(ServerCertificateService.KeySha256(old), Key(service));

        await service.UseSelfSignedAsync([], "tester", newKey: true);
        Assert.NotEqual(ServerCertificateService.KeySha256(old), Key(service));
    }

    [Fact]
    public async Task Signing_request_round_trip_installs_the_issued_certificate()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa();
        var service = Service(p);
        await service.EnsureAsync();

        var csr = await service.CreateCsrAsync(new CsrRequest("topfeed.example.ch", ["topfeed", "10.0.0.5"], "Example AG", null, "Bern", null, "ch"), "tester");
        Assert.StartsWith("-----BEGIN CERTIFICATE REQUEST-----", csr);
        Assert.NotNull(await service.PendingCsrAsync());

        // A certificate for another key does not fit the request.
        using var other = ca.IssueServer("other.example.ch");
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(Encoding.ASCII.GetBytes(other.ExportCertificatePem()), null, null, "tester"));
        Assert.Contains("signing request", mismatch.Message);
        Assert.True(service.Info!.IsSelfSigned);

        // Issued certificate plus the CA in one file, no key: the key of the request is used.
        var issued = ca.SignCsr(csr).Concat(ca.Pem).ToArray();
        await service.InstallAsync(issued, null, null, "tester");
        var info = service.Info!;
        Assert.False(info.IsSelfSigned);
        Assert.Contains("CN=topfeed.example.ch", info.Subject);
        Assert.Contains("CN=Test Root CA", info.Issuer);
        Assert.Contains("10.0.0.5", info.Names);
        Assert.Null(await service.PendingCsrAsync());

        // It is really presented, with a usable private key.
        using var leaf = service.Context.TargetCertificate;
        Assert.True(leaf.HasPrivateKey);

        // Uploaded certificates are not replaced automatically, and survive a restart.
        var restarted = Service(p);
        await restarted.EnsureAsync();
        Assert.Equal(info.Sha256, restarted.Info!.Sha256);

        await restarted.UseSelfSignedAsync(["back.example.ch"], "tester");
        Assert.True(restarted.Info!.IsSelfSigned);
        Assert.Contains("back.example.ch", restarted.Info.Names);
    }

    [Fact]
    public async Task Pkcs12_and_pem_with_key_uploads_are_checked()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa();
        var service = Service(p);
        await service.EnsureAsync();

        using var server = ca.IssueServer("pfx.example.ch");
        var pfx = server.Export(X509ContentType.Pkcs12, "secret");
        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(pfx, null, "nope", "tester"));
        Assert.Contains("password", wrong.Message);
        await service.InstallAsync(pfx, null, "secret", "tester");
        Assert.Contains("CN=pfx.example.ch", service.Info!.Subject);

        // PEM certificate with a separate key file; a key that does not belong to it is refused.
        using var second = ca.IssueServer("pem.example.ch");
        var certPem = Encoding.ASCII.GetBytes(second.ExportCertificatePem());
        using var foreign = RSA.Create(2048);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(certPem, Encoding.ASCII.GetBytes(foreign.ExportPkcs8PrivateKeyPem()), null, "tester"));
        using var key = second.GetRSAPrivateKey()!;
        await service.InstallAsync(certPem, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()), null, "tester");
        Assert.Contains("CN=pem.example.ch", service.Info!.Subject);

        // Without any key and without a pending request there is nothing to pair the certificate with.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallAsync(certPem, null, null, "tester"));

        var audit = await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "server_certificate").Select(a => a.NewValue!).ToListAsync());
        Assert.DoesNotContain(audit, a => a.Contains("PRIVATE KEY"));
        Assert.Equal(3, audit.Count);
    }
}

[Collection("pipeline")]
public sealed class CertificateExpiryAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Rules_cover_uploaded_server_certificates_and_trusted_cas_only()
    {
        StoredServerCertificate Server(string source, double days) =>
            new() { Source = source, Subject = "CN=topfeed.example.ch", Fingerprint = "AB:CD:EF:01", NotAfter = Now.AddDays(days) };
        TrustedCa Ca(string name, double days) => new() { Name = name, Subject = $"CN={name}", Thumbprint = name.ToUpperInvariant(), NotAfter = Now.AddDays(days) };

        Assert.Empty(CertificateAlerts.Evaluate(null, [], Now));
        Assert.Empty(CertificateAlerts.Evaluate(Server("self-signed", 3), [], Now));
        Assert.Empty(CertificateAlerts.Evaluate(Server("uploaded", 31), [Ca("fresh", 400)], Now));

        var soon = Assert.Single(CertificateAlerts.Evaluate(Server("uploaded", 12.5), [], Now));
        Assert.Equal(Core.Alerts.AlertType.CertificateExpiry, soon.Type);
        Assert.Equal("cert:server:ABCDEF01:soon", soon.DedupKey);
        Assert.Contains("12 days", soon.Title);
        Assert.Contains("22.12.2026", soon.Details);

        // Expired: another key, so the expiry is reported again.
        var expired = Assert.Single(CertificateAlerts.Evaluate(Server("uploaded", -1), [], Now));
        Assert.Equal("cert:server:ABCDEF01:expired", expired.DedupKey);
        Assert.Contains("has expired", expired.Title);

        var cas = CertificateAlerts.Evaluate(null, [Ca("old", -2), Ca("ending", 5), Ca("fresh", 90)], Now).ToList();
        Assert.Equal(["cert:ca:OLD:expired", "cert:ca:ENDING:soon"], cas.Select(c => c.DedupKey));
    }

    [Fact]
    public async Task Expiring_uploaded_certificates_are_mailed_once_and_resolve_after_the_renewal()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        using var ca = new TestCa("Short Lived CA", validDays: 9);
        var certificates = new ServerCertificateService(new DbStateStore(p.DbFactory), p.Services.GetRequiredService<SecretProtector>(),
            new ConfigurationBuilder().Build(), new TestEnvironment(), NullLogger<ServerCertificateService>.Instance);
        await certificates.EnsureAsync();

        // Self-signed: no alert.
        await p.RunAsync();
        Assert.Empty(await Alerts(p));

        using (var server = ca.IssueServer(12, "topfeed.example.ch"))
            await certificates.InstallAsync(server.Export(X509ContentType.Pkcs12), null, null, "tester");
        Assert.Single(await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Short Lived CA", ca.Pem, "tester"));

        await p.RunAsync();
        var open = await Alerts(p);
        Assert.Equal(2, open.Count);
        Assert.All(open, a => Assert.False(a.Baseline));
        var mails = p.Email.Sent.Where(m => m.Subject.Contains("expires in")).ToList();
        Assert.Equal(2, mails.Count);
        Assert.All(mails, m => Assert.Equal(["it-admins@example.ch"], m.Recipients));

        // No repeat on the next run.
        await p.RunAsync();
        Assert.Equal(2, p.Email.Sent.Count(m => m.Subject.Contains("expires in")));

        // Renewed certificate and removed CA: the alerts resolve.
        using var longLived = new TestCa();
        using (var renewed = longLived.IssueServer(200, "topfeed.example.ch"))
            await certificates.InstallAsync(renewed.Export(X509ContentType.Pkcs12), null, null, "tester");
        var store = p.Services.GetRequiredService<TrustedCaStore>();
        foreach (var item in await store.ListAsync()) await store.RemoveAsync(item.Id, "tester");
        await p.RunAsync();
        Assert.Empty(await Alerts(p));
    }

    private static Task<List<Infrastructure.Persistence.AlertEntity>> Alerts(Pipeline p) =>
        p.QueryAsync(db => db.Alerts.Where(a => a.Type == nameof(Core.Alerts.AlertType.CertificateExpiry) && a.Status == "open").ToListAsync());
}

[Collection("pipeline")]
public sealed class FailedRunTests
{
    /// <summary>A TOPdesk client whose every call fails like an expired application password.</summary>
    private class FailingTopdesk : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            throw new Infrastructure.Topdesk.TopdeskApiException(System.Net.HttpStatusCode.Unauthorized, "GET", "/tas/api/assetmgmt/assets", null);
    }

    [Fact]
    public async Task Topdesk_failures_are_counted_and_alerts_are_still_sent()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        p.TopdeskOverride = System.Reflection.DispatchProxy.Create<Infrastructure.Topdesk.ITopdeskClient, FailingTopdesk>();

        // An uploaded HTTPS certificate that expires soon: its alert must not depend on TOPdesk.
        using var ca = new TestCa();
        var certificates = new ServerCertificateService(new DbStateStore(p.DbFactory), p.Services.GetRequiredService<SecretProtector>(),
            new ConfigurationBuilder().Build(), new TestEnvironment(), NullLogger<ServerCertificateService>.Instance);
        await certificates.EnsureAsync();
        using (var server = ca.IssueServer(10, "topfeed.example.ch"))
            await certificates.InstallAsync(server.Export(X509ContentType.Pkcs12), null, null, "tester");

        for (var i = 0; i < 3; i++)
            Assert.Equal("failed", (await p.Orchestrator.RunAsync("manual")).Status);

        var topdesk = await p.QueryAsync(db => db.Integrations.SingleAsync(x => x.Id == "topdesk"));
        Assert.Equal(3, topdesk.ConsecutiveFailures);
        Assert.Contains("401", topdesk.LastError);
        var open = await p.QueryAsync(db => db.Alerts.Where(a => a.Status == "open").Select(a => a.Type).ToListAsync());
        Assert.Contains(nameof(Core.Alerts.AlertType.SyncFailure), open);
        Assert.Contains(nameof(Core.Alerts.AlertType.CertificateExpiry), open);
        Assert.Contains(p.Email.Sent, m => m.Subject.Contains("expires in"));
        Assert.Contains(p.Email.Sent, m => m.Subject.Contains("sync_failure") && m.TextBody.Contains("Integration topdesk failing"));
    }
}

public sealed class AgentOneLinerTests
{
    [Fact]
    public void Unix_one_liner_keeps_the_enrollment_key_off_the_command_line()
    {
        var scripts = new TopFeed.Host.Agent.AgentScripts(new ConfigurationBuilder().Build());
        var (_, unix) = TopFeed.Web.Agents.AgentCommands.OneLiners("https://topfeed.example.ch", "tf_secret_key", insecure: false);
        Assert.Equal("(echo \"TOPFEED_ENROLLMENT_KEY='tf_secret_key'\"; curl -fsSL https://topfeed.example.ch/agent/unix) | sudo bash -s -- --install --server https://topfeed.example.ch", unix);
        Assert.DoesNotContain("--enrollment-key", unix);

        var (_, insecure) = TopFeed.Web.Agents.AgentCommands.OneLiners("https://topfeed.example.ch", null, insecure: true);
        Assert.Equal("curl -fsSLk https://topfeed.example.ch/agent/unix | sudo bash -s -- --install --server https://topfeed.example.ch --insecure", insecure);
    }

    [Fact]
    public void Windows_one_liner_skips_the_check_with_a_compiled_callback_not_a_script_block()
    {
        var scripts = new TopFeed.Host.Agent.AgentScripts(new ConfigurationBuilder().Build());
        var (windows, _) = TopFeed.Web.Agents.AgentCommands.OneLiners("https://topfeed.example.ch", null, insecure: true);
        // A script block runs on .NET's thread without a runspace in Windows PowerShell 5.1 and closes the connection.
        Assert.DoesNotContain("{ $true }", windows);
        Assert.Contains("[Net.ServicePointManager]::ServerCertificateValidationCallback = [TopFeedTrustAll]::Callback", windows);
        Assert.Contains("-bor 3072", windows);
        // The same type as in the agent script, so the script finds it and does not define it a second time.
        using var stream = typeof(TopFeed.Host.Agent.AgentScripts).Assembly.GetManifestResourceStream("TopFeed.Agent.topfeed-agent.ps1")!;
        var agent = new StreamReader(stream).ReadToEnd();
        Assert.Contains("public static class TopFeedTrustAll", agent);
        Assert.Contains("if (-not ('TopFeedTrustAll' -as [type]))", agent);
    }

    [Fact]
    public void One_liners_name_the_chosen_address_so_a_reverse_proxy_works()
    {
        var scripts = new TopFeed.Host.Agent.AgentScripts(new ConfigurationBuilder().Build());
        var (windows, unix) = TopFeed.Web.Agents.AgentCommands.OneLiners("https://proxy.example.ch", null);
        Assert.Equal("$env:TOPFEED_SERVER='https://proxy.example.ch'; [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://proxy.example.ch/agent/windows | iex", windows);
        Assert.EndsWith("--install --server https://proxy.example.ch", unix);
    }
}
