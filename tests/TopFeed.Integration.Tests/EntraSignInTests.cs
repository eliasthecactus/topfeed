using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using TopFeed.Host.Jobs;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.Common;
using TopFeed.Sources.Intune;
using TopFeed.Sources.SignIn;
using TopFeed.Sources.Security;

namespace TopFeed.Integration.Tests;

/// <summary>
/// Sign-in with Entra ID through the whole application. A web server on this computer stands in for Microsoft: its
/// metadata, keys and signed ID tokens have the form Entra ID gives them. Its certificate comes from an authority only
/// TopFeed's list of trusted authorities knows, as behind a proxy that inspects TLS.
/// </summary>
[Collection("pipeline")]
public sealed class EntraSignInTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string Client = "99999999-aaaa-bbbb-cccc-000000000000";

    /// <summary>The parts of login.microsoftonline.com that TopFeed asks.</summary>
    private sealed class EntraStandIn : IAsyncDisposable
    {
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly RsaSecurityKey _key;
        private readonly WebApplication _app;
        public string Root { get; }

        private EntraStandIn(WebApplication app)
        {
            _app = app;
            _key = new RsaSecurityKey(_rsa) { KeyId = "test-key" };
            Root = app.Urls.First().Replace("127.0.0.1", "localhost") + "/";
        }

        public static async Task<EntraStandIn> StartAsync(TestCa ca)
        {
            var b = WebApplication.CreateSlimBuilder();
            b.Logging.ClearProviders();
            b.WebHost.UseKestrelHttpsConfiguration();
            b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(ca.IssueServer("localhost"))));
            var app = b.Build();
            EntraStandIn? me = null;
            app.MapGet("/{tenant}/v2.0/.well-known/openid-configuration", (string tenant) => Results.Json(new Dictionary<string, object>
            {
                ["issuer"] = $"{me!.Root}{(Guid.TryParse(tenant, out _) ? tenant : "{tenantid}")}/v2.0",
                ["authorization_endpoint"] = $"{me.Root}{tenant}/oauth2/v2.0/authorize",
                ["token_endpoint"] = $"{me.Root}{tenant}/oauth2/v2.0/token",
                ["end_session_endpoint"] = $"{me.Root}{tenant}/oauth2/v2.0/logout",
                ["jwks_uri"] = $"{me.Root}{tenant}/discovery/v2.0/keys",
            }));
            app.MapGet("/{tenant}/discovery/v2.0/keys", () =>
            {
                var k = me!._rsa.ExportParameters(false);
                return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = "test-key", n = Base64UrlEncoder.Encode(k.Modulus), e = Base64UrlEncoder.Encode(k.Exponent) } } });
            });
            await app.StartAsync();
            return me = new EntraStandIn(app);
        }

        public string IdToken(string user, string? role, string nonce, string tenant = Tenant, string? issuer = null, string? oid = null, string[]? groups = null)
        {
            var claims = new Dictionary<string, object>
            {
                ["ver"] = "2.0", ["tid"] = tenant, ["oid"] = oid ?? Guid.NewGuid().ToString(), ["sub"] = "sub-" + user, ["name"] = "Test " + user,
                ["preferred_username"] = user + "@example.ch", ["nonce"] = nonce,
            };
            if (role is not null) claims["roles"] = new[] { role };
            if (groups is not null) claims["groups"] = groups;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer ?? $"{Root}{tenant}/v2.0", Audience = Client, Claims = claims, Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _rsa.Dispose();
        }
    }

    /// <summary>The parts of Microsoft Graph that TopFeed asks: people, groups and who is in which.</summary>
    private sealed class GraphStandIn : HttpMessageHandler, IGraphCredentialFactory
    {
        private sealed class Token : TokenCredential
        {
            public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) => new("graph-token", DateTimeOffset.UtcNow.AddHours(1));
            public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(GetToken(context, ct));
        }

        public Dictionary<string, (string Name, bool Enabled, string[] Groups)> People { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Asked { get; } = [];
        public string? Secret { get; private set; }
        public HttpStatusCode? Fails { get; set; }

        public TokenCredential Create(IntegrationConfig config)
        {
            Secret = config.RequiredSecret("clientSecret");
            return new Token();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            lock (Asked) Asked.Add(path);
            HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
            object User(string id) => new { id, displayName = People[id].Name, userPrincipalName = People[id].Name + "@example.ch", accountEnabled = People[id].Enabled };
            if (Fails is { } status) return Task.FromResult(new HttpResponseMessage(status));
            var id = path.Split('/', '?').ElementAtOrDefault(3) ?? "";
            return Task.FromResult(
                path.StartsWith("/v1.0/users?", StringComparison.Ordinal) ? Json(new { value = People.Keys.Select(User) })
                : path.StartsWith("/v1.0/groups?", StringComparison.Ordinal) ? Json(new { value = new[] { new { id = Team, displayName = "IT Team", description = "Everybody in IT" } } })
                : !People.ContainsKey(id) ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : path.EndsWith("/getMemberGroups", StringComparison.Ordinal) ? Json(new { value = People[id].Groups }) : Json(User(id)));
        }
    }

    private const string Team = "aaaaaaaa-0000-0000-0000-000000000001";

    /// <param name="configured">Entra ID is in the configuration, not only on the page.</param>
    private sealed class Host(string connectionString, string instance, bool configured = true, GraphStandIn? graph = null) : WebApplicationFactory<Program>
    {
        private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("DataProtection:KeyDirectory", _keys);
            builder.UseSetting("AzureAd:Instance", instance);
            if (configured)
            {
                builder.UseSetting("AzureAd:TenantId", Tenant);
                builder.UseSetting("AzureAd:ClientId", Client);
            }
            else builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
            builder.ConfigureTestServices(s =>
            {
                // Sign-in is the subject here: no sync runs meanwhile.
                s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService)));
                if (graph is null) return;
                s.AddSingleton<IGraphCredentialFactory>(graph);
                s.AddHttpClient(SourceHttpClients.Graph).ConfigurePrimaryHttpMessageHandler(() => graph);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Directory.Delete(_keys, recursive: true);
        }

        /// <summary>A browser of its own: keeps cookies, follows no redirects.</summary>
        public HttpClient Browser() => CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
    }

    /// <summary>Starts the sign-in and gives back what TopFeed asked Microsoft for.</summary>
    private static async Task<(Uri Address, string State, string Nonce)> StartAsync(HttpClient browser)
    {
        var start = await browser.GetAsync("/login/microsoft?returnUrl=%2Faccount");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var q = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        return (start.Headers.Location, q["state"]!, q["nonce"]!);
    }

    /// <summary>What the page at Microsoft does at the end: it posts a form to TopFeed.</summary>
    private static Task<HttpResponseMessage> ReturnAsync(HttpClient browser, params (string Key, string Value)[] form) =>
        browser.PostAsync("/signin-oidc", new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Key, f.Value))));

    [Fact]
    public async Task Entra_id_sign_in_roles_failures_and_sign_out()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company proxy CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company proxy", ca.Pem, "test");
        await using var entra = await EntraStandIn.StartAsync(ca);
        string cs;
        await using (var db = await p.DbFactory.CreateDbContextAsync()) cs = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(db.Database)!;
        Assert.False(new NpgsqlConnectionStringBuilder(cs).Pooling);
        await using var host = new Host(cs, entra.Root);

        // A viewer: signed in with the role from the token.
        using (var browser = host.Browser())
        {
            var (address, state, nonce) = await StartAsync(browser);
            var q = HttpUtility.ParseQueryString(address.Query);
            Assert.StartsWith(entra.Root + Tenant, address.ToString(), StringComparison.Ordinal);
            // docs/install/entra-id.md asks for "ID tokens" in the app registration because of this.
            Assert.Equal(("id_token", "form_post", "https://localhost/signin-oidc"), (q["response_type"], q["response_mode"], q["redirect_uri"]));

            var back = await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken("viewer", "TopFeed.Viewer", nonce)));
            Assert.Equal((HttpStatusCode.Redirect, "/account"), (back.StatusCode, back.Headers.Location?.OriginalString));
            var page = await browser.GetAsync("/account");
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("viewer", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("form-action 'self' https:", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync("/api/v1/admin/run", null)).StatusCode);

            // Signing out ends the session here and at Microsoft.
            var bye = await browser.PostAsync("/logout", null);
            Assert.Equal(HttpStatusCode.Redirect, bye.StatusCode);
            Assert.StartsWith($"{entra.Root}{Tenant}/oauth2/v2.0/logout", bye.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.Contains("/login", (await browser.GetAsync("/account")).Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
        }

        // Without a role: a page that says so, and no session.
        using (var browser = host.Browser())
        {
            var (_, state, nonce) = await StartAsync(browser);
            var back = await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken("nobody", null, nonce)));
            Assert.Equal("/access-denied", back.Headers.Location?.OriginalString);
            Assert.Contains("may not use TopFeed", await (await browser.GetAsync("/access-denied")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains("/login", (await browser.GetAsync("/account")).Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
            // Otherwise Microsoft would take the same account again without a question.
            var again = await browser.GetAsync("/login/microsoft?other=1");
            Assert.Equal("select_account", HttpUtility.ParseQueryString(again.Headers.Location!.Query)["prompt"]);
        }

        // A token of another tenant, one with another issuer, a cancelled sign-in and a form without a sign-in before it:
        // a page that says so, no session, and nothing of what was sent on the page.
        foreach (var kind in new[] { "tenant", "issuer", "cancelled", "forged" })
        {
            using var browser = host.Browser();
            var (_, state, nonce) = await StartAsync(browser);
            var back = kind switch
            {
                "tenant" => await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken("admin", "TopFeed.Admin", nonce, "66666666-2222-3333-4444-555555555555"))),
                "issuer" => await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken("admin", "TopFeed.Admin", nonce, issuer: "https://evil.example/v2.0"))),
                "cancelled" => await ReturnAsync(browser, ("state", state), ("error", "access_denied"), ("error_description", "sent-from-outside")),
                _ => await ReturnAsync(browser, ("state", "sent-from-outside"), ("id_token", "x")),
            };
            Assert.Equal((kind, HttpStatusCode.Redirect, "/sign-in-failed"), (kind, back.StatusCode, back.Headers.Location?.OriginalString));
            var page = await browser.GetAsync("/sign-in-failed");
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
            Assert.Contains("Sign-in failed", html, StringComparison.Ordinal);
            Assert.DoesNotContain("sent-from-outside", html, StringComparison.Ordinal);
            Assert.Contains("/login", (await browser.GetAsync("/account")).Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
        }
    }

    private static AllowedPrincipal Allow(string id, SignInRole role, PrincipalKind kind) => new() { Source = SignInSource.EntraId, Kind = kind, Id = id, Name = id, Role = role, AddedAt = DateTimeOffset.UtcNow, AddedBy = "test" };

    [Fact]
    public async Task Entra_id_is_switched_on_and_off_on_the_page_while_the_server_runs()
    {
        await using var p = await Pipeline.CreateAsync();
        using var ca = new TestCa("Company proxy CA");
        await p.Services.GetRequiredService<TrustedCaStore>().AddAsync("Company proxy", ca.Pem, "test");
        await using var entra = await EntraStandIn.StartAsync(ca);
        string cs;
        await using (var db = await p.DbFactory.CreateDbContextAsync()) cs = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(db.Database)!;
        var graph = new GraphStandIn();
        await using var host = new Host(cs, entra.Root, configured: false, graph);
        var service = host.Services.GetRequiredService<SignInService>();
        var (anna, beat) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        async Task<HttpClient> SignInAsync(string user, string oid, string? role = null, string[]? groups = null)
        {
            var browser = host.Browser();
            var (_, state, nonce) = await StartAsync(browser);
            await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken(user, role, nonce, oid: oid, groups: groups)));
            return browser;
        }
        static async Task<HttpStatusCode> OpenAsync(HttpClient browser) => (await browser.GetAsync("/account")).StatusCode;
        static async Task<bool> IsAdminAsync(HttpClient browser) => (await browser.PostAsync("/api/v1/admin/run", null)).StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);

        // Not set up: no link, no way to start it, and forms go nowhere else.
        using (var browser = host.Browser())
        {
            var login = await browser.GetAsync("/login");
            Assert.DoesNotContain("Microsoft", await login.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain("form-action 'self' https:", login.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            Assert.Equal("/login", (await browser.GetAsync("/login/microsoft")).Headers.Location?.OriginalString);
            Assert.NotEqual(HttpStatusCode.Redirect, (await ReturnAsync(browser, ("state", "x"), ("id_token", "x"))).StatusCode);
        }

        // Saved on the page, without a client secret: a person by the object ID, a group from the token.
        var config = new SignInConfig
        {
            EntraId = new EntraSignInConfig { Enabled = true, TenantId = Tenant, ClientId = Client },
            Allowed = [Allow(anna, SignInRole.Admin, PrincipalKind.User), Allow(Team, SignInRole.Viewer, PrincipalKind.Group)],
        };
        await service.SaveAsync(config, null, null, false, "test");
        using (var browser = host.Browser())
            Assert.Contains("""href="/login/microsoft?returnUrl=%2Fdevices">Sign in with Microsoft""", await browser.GetStringAsync("/login?returnUrl=%2Fdevices"), StringComparison.Ordinal);
        using (var a = await SignInAsync("anna", anna.ToUpperInvariant()))
        using (var b = await SignInAsync("beat", beat, groups: [Guid.NewGuid().ToString(), Team]))
        using (var c = await SignInAsync("carla", Guid.NewGuid().ToString(), groups: [Guid.NewGuid().ToString()]))
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Redirect), (await OpenAsync(a), await OpenAsync(b), await OpenAsync(c)));
            Assert.Equal((true, false), (await IsAdminAsync(a), await IsAdminAsync(b)));
            // Out of the list: out at once.
            await service.SaveAsync(config with { Allowed = [config.Allowed[1]] }, null, null, false, "test");
            Assert.Equal((HttpStatusCode.Redirect, HttpStatusCode.OK), (await OpenAsync(a), await OpenAsync(b)));
        }
        Assert.Empty(graph.Asked);

        // With a client secret Graph says who is in which group, and who is disabled: the token does not count for that.
        await service.SaveAsync(config with { Allowed = [config.Allowed[1]] }, null, "the client secret", false, "test");
        graph.People[anna] = ("anna", true, [Team]);
        graph.People[beat] = ("beat", false, [Team]);
        using (var a = await SignInAsync("anna", anna))
        using (var b = await SignInAsync("beat", beat, groups: [Team]))
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Redirect), (await OpenAsync(a), await OpenAsync(b)));
        Assert.Equal("the client secret", graph.Secret);
        var hits = await service.SearchAsync(config, SignInSource.EntraId, null, "o'neil");
        Assert.Contains(graph.Asked, q => q.Contains("startswith(displayName,'o''neil')", StringComparison.Ordinal));
        Assert.Equal([PrincipalKind.User, PrincipalKind.User, PrincipalKind.Group], hits.Select(h => h.Kind));
        Assert.Null(await service.FindAsync(config, SignInSource.EntraId, null, "nobody@example.ch"));
        graph.Fails = HttpStatusCode.Forbidden;
        Assert.Contains("GroupMember.Read.All", (await Assert.ThrowsAsync<DirectoryException>(() => service.TestEntraSecretAsync(config, null))).Message, StringComparison.Ordinal);
        // Graph does not answer: the token and the list have to do.
        using (var a = await SignInAsync("anna", anna, groups: [Team])) Assert.Equal(HttpStatusCode.OK, await OpenAsync(a));
        graph.Fails = null;

        // Roles given in Entra ID itself go on to work. Switched off, all of it ends.
        using (var d = await SignInAsync("anna", anna, role: "TopFeed.Admin"))
        {
            Assert.True(await IsAdminAsync(d));
            await service.SaveAsync(config with { EntraId = config.EntraId with { Enabled = false } }, null, null, false, "test");
            Assert.Equal(HttpStatusCode.Redirect, await OpenAsync(d));
            Assert.Equal("/login", (await d.GetAsync("/login/microsoft")).Headers.Location?.OriginalString);
        }
    }

    [Fact]
    public async Task The_page_takes_over_from_the_configuration_only_when_it_changes_something()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AzureAd:TenantId"] = Tenant, ["AzureAd:ClientId"] = Client }).Build();
        var service = new SignInService(settings, p.Services.GetRequiredService<SecretProtector>(), configuration, p.Services.GetRequiredService<TopFeed.Sources.ActiveDirectory.AdSignIn>(),
            p.Services.GetRequiredService<EntraSignIn>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SignInService>.Instance);
        await service.ReloadAsync();
        Assert.True(service.Microsoft);
        var draft = new SignInConfig { EntraId = service.EntraInConfiguration, Allowed = [Allow(Team, SignInRole.Viewer, PrincipalKind.Group)] };
        await service.SaveAsync(draft, null, null, false, "test");
        Assert.Null((await settings.GetAsync<SignInConfig>(SettingKeys.SignIn)).EntraId);
        Assert.True(service.Microsoft);
        await service.SaveAsync(draft with { EntraId = draft.EntraId with { Enabled = false } }, null, null, false, "test");
        Assert.False(service.Microsoft);
    }
}
