using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.ActiveDirectory;
using TopFeed.Sources.Security;
using TopFeed.Sources.SignIn;

namespace TopFeed.Integration.Tests;

/// <summary>Sign-in with Active Directory, against <see cref="DirectoryStandIn"/>: through the whole application, and the rules one by one.</summary>
[Collection("pipeline")]
public sealed class DirectorySignInTests
{
    private const string Password = "Correct-Horse-7";

    private static ActiveDirectorySignInConfig Ad(DirectoryStandIn directory) => new()
    {
        Enabled = true, Servers = ["localhost"], Port = directory.Port, BaseDn = DirectoryStandIn.BaseDn, BindDn = DirectoryStandIn.Service,
    };

    private static AllowedPrincipal Allow(DirectoryStandIn.Entry e, SignInRole role, PrincipalKind kind = PrincipalKind.Group) =>
        new() { Source = SignInSource.ActiveDirectory, Kind = kind, Id = e.Sid, Name = e.Dn, Role = role, AddedAt = DateTimeOffset.UtcNow, AddedBy = "test" };

    /// <summary>A browser of its own, with an address of its own: failed attempts are counted per address.</summary>
    private sealed class Visitor : IDisposable
    {
        private static int _next = 10;
        private readonly HttpClient _http;

        public Visitor(AppHost host)
        {
            _http = host.Browser();
            _http.DefaultRequestHeaders.Add(AppHost.AddressHeader, $"10.20.{Interlocked.Increment(ref _next) / 250}.{_next % 250 + 1}");
        }

        public async Task<(HttpStatusCode Status, string Text)> SignInAsync(string name, string password)
        {
            var page = await _http.GetStringAsync("/login?returnUrl=%2Faccount");
            var token = Regex.Match(page, "name=\"(?<n>__RequestVerificationToken)\" value=\"(?<v>[^\"]+)\"");
            var answer = await _http.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [token.Groups["n"].Value] = HttpUtility.HtmlDecode(token.Groups["v"].Value), ["username"] = name, ["password"] = password, ["returnUrl"] = "/account",
            }));
            return (answer.StatusCode, HttpUtility.HtmlDecode(await answer.Content.ReadAsStringAsync()));
        }

        public async Task<string> PageAsync(string path)
        {
            var answer = await _http.GetAsync(path);
            return answer.StatusCode == HttpStatusCode.OK ? HttpUtility.HtmlDecode(await answer.Content.ReadAsStringAsync()) : $"{(int)answer.StatusCode} {answer.Headers.Location?.OriginalString}";
        }

        /// <summary>Something only an administrator may do.</summary>
        public async Task<bool> IsAdminAsync() => (await _http.PostAsync("/api/v1/admin/run", null)).StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
        public void Dispose() => _http.Dispose();
    }

    [Fact]
    public async Task People_of_the_list_sign_in_with_their_windows_password_and_nobody_else()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company", ca.Pem, "test");
        await using var directory = new DirectoryStandIn(ca);
        var anna = directory.AddUser("anna", "Anna Muster", Password);
        var beat = directory.AddUser("beat", "Beat Beispiel", Password);
        var old = directory.AddUser("old", "Otto Alt", Password, upn: false);
        directory.AddUser("admin", "Domain Admin", Password);
        var team = directory.AddGroup("IT Team", anna, old);
        var viewers = directory.AddGroup("TopFeed viewers");
        viewers.Set("member", team.Dn); // Anna is in it through another group.

        await using var host = await AppHost.StartAsync(p);
        var signIn = host.Services.GetRequiredService<SignInService>();
        using (var v = new Visitor(host))
        {
            Assert.DoesNotContain("Windows account", await v.PageAsync("/login"), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Unauthorized, (await v.SignInAsync("anna", Password)).Status);
        }
        Assert.Empty(directory.Binds);

        var config = new SignInConfig { ActiveDirectory = Ad(directory), Allowed = [Allow(viewers, SignInRole.Viewer)] };
        await signIn.SaveAsync(config, DirectoryStandIn.ServicePassword, null, false, "test");

        // Short name, with the domain in front, and as an address: the same person, a viewer.
        foreach (var name in new[] { "anna", @"CORP\anna", "Anna@corp.example.ch" })
        {
            using var v = new Visitor(host);
            Assert.Contains("Windows account", await v.PageAsync("/login"), StringComparison.Ordinal);
            Assert.Equal((name, HttpStatusCode.Redirect), (name, (await v.SignInAsync(name, Password)).Status));
            Assert.Contains("anna@corp.example.ch", await v.PageAsync("/account"), StringComparison.Ordinal);
            Assert.False(await v.IsAdminAsync());
        }
        using (var v = new Visitor(host))
        {
            // Without a user principal name the domain still shows, so nobody looks like a local account.
            Assert.Equal(HttpStatusCode.Redirect, (await v.SignInAsync("old", Password)).Status);
            Assert.Contains("old@corp.example.ch", await v.PageAsync("/account"), StringComparison.Ordinal);
        }

        // Refused, all with the same words; the password only goes to the directory for somebody who may sign in.
        directory.Binds.Clear();
        foreach (var (name, password) in new[] { ("beat", Password), ("nobody", Password), ("*", Password), ("an*", Password), ("anna)(objectClass=*", Password), ("anna", "wrong") })
        {
            using var v = new Visitor(host);
            var (status, text) = await v.SignInAsync(name, password);
            Assert.Equal((name, HttpStatusCode.Unauthorized), (name, status));
            Assert.Contains("is not correct, or your account may not use TopFeed", text, StringComparison.Ordinal);
            Assert.StartsWith("302 ", await v.PageAsync("/account"), StringComparison.Ordinal);
        }
        Assert.Equal([(anna.Dn, "wrong")], directory.Binds.Where(b => b.Name != DirectoryStandIn.Service));
        // A sign-in without a password succeeds in LDAP, as nobody. It must not get that far.
        var checker = new AdSignIn(NullLogger<AdSignIn>.Instance, p.Services.GetRequiredService<TrustedCaStore>());
        var connection = new AdConnection(["localhost"], false, directory.Port, DirectoryStandIn.BaseDn, DirectoryStandIn.Service, DirectoryStandIn.ServicePassword);
        Assert.Equal(PasswordCheck.Unknown, (await checker.CheckAsync(connection, "anna", "", _ => true)).Check);
        Assert.DoesNotContain(directory.Binds, b => b.Password.Length == 0);

        // The password is right, but it has expired: the person is told, and not counted as a stranger.
        anna.Refusal = "532";
        using (var v = new Visitor(host))
            Assert.Contains("Your password has expired", (await v.SignInAsync("anna", Password)).Text, StringComparison.Ordinal);
        anna.Refusal = null;

        // The local administrator: the directory has somebody of that name too, and never hears of either password.
        directory.Binds.Clear();
        var local = host.Services.GetRequiredService<IConfiguration>()["LocalAdmin:Password"]!;
        using (var v = new Visitor(host))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await v.SignInAsync("admin", Password)).Status);
            Assert.Equal(HttpStatusCode.Redirect, (await v.SignInAsync("Admin", local)).Status);
            // Local users are on the page with everybody else who may sign in, not on the page of the own account.
            var page = await v.PageAsync("/sign-in");
            Assert.Contains("Built in, cannot be removed", page, StringComparison.Ordinal);
            Assert.Contains("Add local user", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Add local user", await v.PageAsync("/account"), StringComparison.Ordinal);
            Assert.True(await v.IsAdminAsync());
        }
        Assert.Empty(directory.Binds);

        // Several entries fit: the higher role counts. The session that is open gets it with the next request.
        using var open = new Visitor(host);
        await open.SignInAsync("anna", Password);
        Assert.False(await open.IsAdminAsync());
        await signIn.SaveAsync(config with { Allowed = [.. config.Allowed, Allow(anna, SignInRole.Admin, PrincipalKind.User)] }, null, null, false, "test");
        Assert.True(await open.IsAdminAsync());
        await signIn.SaveAsync(config, null, null, false, "test");
        Assert.False(await open.IsAdminAsync());
        Assert.Contains("anna@", await open.PageAsync("/account"), StringComparison.Ordinal);
        // Nobody in the list any more: the session ends.
        await signIn.SaveAsync(config with { Allowed = [Allow(beat, SignInRole.Viewer, PrincipalKind.User)] }, null, null, false, "test");
        Assert.StartsWith("302 ", await open.PageAsync("/account"), StringComparison.Ordinal);

        // The directory is gone: a clear answer for its people, and the local administrator gets in as always.
        await signIn.SaveAsync(config, null, null, false, "test");
        await directory.DisposeAsync();
        using (var v = new Visitor(host))
        {
            var (status, text) = await v.SignInAsync("anna", Password);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Contains("Active Directory does not answer", text, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Redirect, (await v.SignInAsync("admin", local)).Status);
        }

        // The stored password is encrypted, also in the audit log.
        var written = await p.QueryAsync(db => Task.FromResult(string.Concat(db.ConfigAudit.Where(a => a.Key == SettingKeys.SignIn).Select(a => a.NewValue))));
        Assert.Contains("passwordProtected", written, StringComparison.Ordinal);
        Assert.DoesNotContain(DirectoryStandIn.ServicePassword, written, StringComparison.Ordinal);

        // Switched off: back to the local accounts alone.
        await signIn.SaveAsync(config with { ActiveDirectory = config.ActiveDirectory with { Enabled = false } }, null, null, false, "test");
        using (var v = new Visitor(host)) Assert.DoesNotContain("Windows account", await v.PageAsync("/login"), StringComparison.Ordinal);
    }

    private static SignInService Service(Pipeline p, TimeProvider? time = null, params (string Key, string Value)[] configuration) => new(
        p.Services.GetRequiredService<SettingsStore>(), p.Services.GetRequiredService<SecretProtector>(),
        new ConfigurationBuilder().AddInMemoryCollection(configuration.ToDictionary(c => c.Key, c => (string?)c.Value)).Build(),
        new AdSignIn(NullLogger<AdSignIn>.Instance, p.Services.GetRequiredService<TrustedCaStore>()), p.Services.GetRequiredService<EntraSignIn>(), NullLogger<SignInService>.Instance, time);

    [Fact]
    public async Task A_session_follows_the_directory_and_outlives_a_short_failure_of_it()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company", ca.Pem, "test");
        await using var directory = new DirectoryStandIn(ca);
        var anna = directory.AddUser("anna", "Anna Muster", Password);
        var beat = directory.AddUser("beat", "Beat Beispiel", Password);
        var admins = directory.AddGroup("TopFeed admins", anna, beat);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var service = Service(p, time);
        await service.SaveAsync(new SignInConfig { ActiveDirectory = Ad(directory), Allowed = [Allow(admins, SignInRole.Admin)] }, DirectoryStandIn.ServicePassword, null, false, "test");

        async Task<ExternalSession> SignInAsync(string name) => (await service.SignInAsync(name, Password, default)).Session!;
        var (a, b) = (await SignInAsync("anna"), await SignInAsync("beat"));
        Assert.Equal((Roles.Admin, "anna@corp.example.ch"), (a.Role, a.Login));

        // Many requests, one question, and that only every few minutes.
        var before = directory.Searches;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.CheckAsync(a, default)));
        Assert.Equal(before, directory.Searches);
        time.Now += SignInService.AskAgainAfter;
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.CheckAsync(a, default))), s => Assert.Equal(Roles.Admin, s?.Role));
        Assert.InRange(directory.Searches - before, 1, 3);

        // Out of the group, and disabled: both are out after the next question.
        admins.Set("member", beat.Dn);
        beat.Set("userAccountControl", "514");
        Assert.NotNull(await service.CheckAsync(a, default));
        time.Now += SignInService.AskAgainAfter;
        Assert.Null(await service.CheckAsync(a, default));
        Assert.Null(await service.CheckAsync(b, default));

        // The directory does not answer: sessions go on, but not for ever, and also after TopFeed was restarted.
        admins.Set("member", anna.Dn);
        time.Now += SignInService.AskAgainAfter;
        a = await SignInAsync("anna");
        await directory.DisposeAsync();
        var restarted = Service(p, time);
        await restarted.ReloadAsync();
        foreach (var s in new[] { service, restarted })
        {
            var start = time.Now;
            time.Now += TimeSpan.FromHours(11);
            Assert.Equal(Roles.Admin, (await s.CheckAsync(a, default))?.Role);
            time.Now += TimeSpan.FromHours(2);
            Assert.Null(await s.CheckAsync(a, default));
            time.Now = start;
        }
    }

    [Fact]
    public async Task A_stranger_cannot_lock_accounts_in_the_directory()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company", ca.Pem, "test");
        await using var directory = new DirectoryStandIn(ca);
        var anna = directory.AddUser("anna", "Anna Muster", Password);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var service = Service(p, time);
        await service.SaveAsync(new SignInConfig { ActiveDirectory = Ad(directory), Allowed = [Allow(anna, SignInRole.Viewer, PrincipalKind.User)] }, DirectoryStandIn.ServicePassword, null, false, "test");
        for (var i = 0; i < SignInService.MaxWrongPasswords; i++) Assert.Equal(SignInResult.Failed, (await service.SignInAsync(i % 2 == 0 ? "anna" : "anna@corp.example.ch", "wrong " + i, default)).Result);
        directory.Binds.Clear();
        Assert.Equal(SignInResult.LockedOut, (await service.SignInAsync("anna", Password, default)).Result);
        Assert.DoesNotContain(directory.Binds, b => b.Name == anna.Dn);
        time.Now += TimeSpan.FromMinutes(16);
        Assert.Equal(SignInResult.Success, (await service.SignInAsync("anna", Password, default)).Result);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task People_and_groups_are_found_with_all_their_groups(bool startTls, bool tokenGroups)
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company CA");
        var cas = p.Services.GetRequiredService<TrustedCaStore>();
        await using var directory = new DirectoryStandIn(ca, startTls) { TokenGroups = tokenGroups };
        var anna = directory.AddUser("anna", "Anna Muster (IT)", Password);
        var inner = directory.AddGroup("IT Team", anna);
        var outer = directory.AddGroup("All of IT");
        outer.Set("member", inner.Dn);
        directory.AddGroup("IT newsletter", anna).Set("groupType", "2"); // a distribution group gives no rights
        for (var i = 0; i < 60; i++) directory.AddUser($"many{i}", $"Many {i}", Password);
        var ad = new AdConnection(["localhost"], startTls, directory.Port, DirectoryStandIn.BaseDn, DirectoryStandIn.Service, DirectoryStandIn.ServicePassword);
        var signIn = new AdSignIn(NullLogger<AdSignIn>.Instance, cas);

        // The certificate comes from an authority nobody knows yet.
        Assert.Contains("certificate", (await Assert.ThrowsAsync<DirectoryException>(() => signIn.TestAsync(ad))).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(directory.Binds);
        await cas.AddAsync("Company", ca.Pem, "test");
        Assert.Contains("localhost", await signIn.TestAsync(ad), StringComparison.Ordinal);

        var hits = await signIn.SearchAsync(ad, "it");
        Assert.Equal([(PrincipalKind.User, "Anna Muster (IT)", "anna@corp.example.ch"), (PrincipalKind.Group, "All of IT", "corp.example.ch/Groups"), (PrincipalKind.Group, "IT Team", "corp.example.ch/Groups")],
            hits.Select(h => (h.Kind, h.Name, h.Detail)));
        Assert.Equal(anna.Sid, hits[0].Id);
        Assert.Equal("Anna Muster (IT)", Assert.Single(await signIn.SearchAsync(ad, "muster (it)")).Name);
        Assert.Empty(await signIn.SearchAsync(ad, "*"));
        Assert.Equal(AdSignIn.MaxHits, (await signIn.SearchAsync(ad, "many")).Count);

        var person = await signIn.FindAsync(ad, anna.Sid);
        Assert.Equal(("anna@corp.example.ch", true), (person!.Login, person.Enabled));
        Assert.Superset(new HashSet<string> { inner.Sid, outer.Sid, "S-1-5-21-1000-2000-3000-513" }, person.Groups.ToHashSet());
        Assert.Equal(person.Id, (await signIn.FindByLoginAsync(ad, @"corp\anna"))!.Id);
        Assert.Null(await signIn.FindAsync(ad, "S-1-5-21-1000-2000-3000-9999"));
        anna.Set("accountExpires", DateTimeOffset.UtcNow.AddDays(-1).ToFileTime().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False((await signIn.FindAsync(ad, anna.Sid))!.Enabled);
    }

    [Fact]
    public async Task The_next_domain_controller_answers_when_one_does_not_but_a_wrong_password_is_tried_once()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company", ca.Pem, "test");
        await using var directory = new DirectoryStandIn(ca);
        var anna = directory.AddUser("anna", "Anna Muster", Password);
        var signIn = new AdSignIn(NullLogger<AdSignIn>.Instance, p.Services.GetRequiredService<TrustedCaStore>());
        // 127.0.0.1 is the same server, but its certificate does not say so.
        var ad = new AdConnection(["127.0.0.1", "localhost"], false, directory.Port, DirectoryStandIn.BaseDn, DirectoryStandIn.Service, DirectoryStandIn.ServicePassword);
        Assert.Equal(PasswordCheck.Accepted, (await signIn.CheckAsync(ad, "anna", Password, _ => true)).Check);
        // The test names the one that does not work, instead of being content with the other.
        Assert.Contains("127.0.0.1", (await Assert.ThrowsAsync<DirectoryException>(() => signIn.TestAsync(ad))).Message, StringComparison.Ordinal);

        directory.Binds.Clear();
        var wrong = ad with { Servers = ["localhost", "localhost"], Password = "wrong" };
        await Assert.ThrowsAsync<DirectoryException>(() => signIn.FindAsync(wrong, anna.Sid));
        Assert.Single(directory.Binds);
    }

    [Fact]
    public async Task Settings_that_would_not_work_are_refused()
    {
        var entry = new AllowedPrincipal { Source = SignInSource.ActiveDirectory, Id = "S-1-5-21-1-2-3-1104", Name = "IT" };
        var ad = new ActiveDirectorySignInConfig { Enabled = true, Servers = ["dc1.corp.example.ch"], BaseDn = "DC=corp,DC=example,DC=ch", BindDn = "svc" };
        var entra = new EntraSignInConfig { Enabled = true, TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "99999999-aaaa-bbbb-cccc-000000000000" };
        Assert.Null(SignInService.Check(new SignInConfig { ActiveDirectory = ad, EntraId = entra, Allowed = [entry] }));
        Assert.Null(SignInService.Check(new SignInConfig { EntraId = entra with { TenantId = "example.onmicrosoft.com" } }));
        foreach (var (bad, word) in new (SignInConfig, string)[]
                 {
                     (new() { ActiveDirectory = ad with { Servers = [] } }, "domain controller"),
                     (new() { ActiveDirectory = ad with { Servers = ["ldaps://dc1:636"] } }, "without ldaps://"),
                     (new() { ActiveDirectory = ad with { BaseDn = "corp.example.ch" } }, "search base"),
                     (new() { ActiveDirectory = ad with { BindDn = " " } }, "account"),
                     // Every company could sign in.
                     (new() { EntraId = entra with { TenantId = "common" } }, "tenant"),
                     (new() { EntraId = entra with { TenantId = "organizations" } }, "tenant"),
                     (new() { EntraId = entra with { TenantId = "../evil.example" } }, "tenant"),
                     (new() { EntraId = entra with { ClientId = "TopFeed" } }, "client"),
                     (new() { Allowed = [entry with { Id = "IT" }] }, "no valid ID"),
                     (new() { Allowed = [entry, entry with { Role = SignInRole.Admin }] }, "twice"),
                 })
            Assert.Contains(word, SignInService.Check(bad), StringComparison.Ordinal);

        await using var p = await Pipeline.CreateAsync();
        Assert.Contains("password", (await Assert.ThrowsAsync<InvalidOperationException>(() => Service(p).SaveAsync(new SignInConfig { ActiveDirectory = ad }, null, null, false, "test"))).Message, StringComparison.Ordinal);
        // Without local accounts something else must be left.
        var only = Service(p, null, ("LocalAdmin:Enabled", "false"));
        Assert.Contains("nobody could sign in", (await Assert.ThrowsAsync<InvalidOperationException>(() => only.SaveAsync(new SignInConfig(), null, null, false, "test"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_setup_page_is_not_open_to_the_first_visitor_next_to_another_way_in()
    {
        await using var p = await Pipeline.CreateAsync();
        var service = Service(p);
        LocalAdminService Admin(params (string, string?)[] values) => new(new DbStateStore(p.DbFactory),
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Item1, v => v.Item2)).Build(), NullLogger<LocalAdminService>.Instance, external: service);
        Assert.True(Admin().SetupOffered);
        await service.SaveAsync(new SignInConfig { EntraId = new EntraSignInConfig { Enabled = true, TenantId = Guid.NewGuid().ToString(), ClientId = Guid.NewGuid().ToString() } }, null, null, false, "test");
        Assert.False(Admin().SetupOffered);
        // Asked for by whoever runs the server: the way back to a forgotten password.
        Assert.True(Admin(("LocalAdmin:Reset", "true")).SetupOffered);
        Assert.True(Admin(("LocalAdmin:Enabled", "true")).SetupOffered);
    }
}
