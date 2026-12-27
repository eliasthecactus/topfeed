using System.Net;
using System.Security.Cryptography;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using TopFeed.Host.Jobs;
using TopFeed.Infrastructure.Security;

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

        public string IdToken(string user, string? role, string nonce, string tenant = Tenant, string? issuer = null)
        {
            var claims = new Dictionary<string, object>
            {
                ["ver"] = "2.0", ["tid"] = tenant, ["oid"] = Guid.NewGuid().ToString(), ["sub"] = "sub-" + user, ["name"] = "Test " + user,
                ["preferred_username"] = user + "@example.ch", ["nonce"] = nonce,
            };
            if (role is not null) claims["roles"] = new[] { role };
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

    private sealed class Host(string connectionString, string instance) : WebApplicationFactory<Program>
    {
        private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("DataProtection:KeyDirectory", _keys);
            builder.UseSetting("AzureAd:Instance", instance);
            builder.UseSetting("AzureAd:TenantId", Tenant);
            builder.UseSetting("AzureAd:ClientId", Client);
            // Sign-in is the subject here: no sync runs meanwhile.
            builder.ConfigureTestServices(s => s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService))));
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
        var start = await browser.GetAsync("/MicrosoftIdentity/Account/SignIn");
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
            Assert.Equal((HttpStatusCode.Redirect, "/"), (back.StatusCode, back.Headers.Location?.OriginalString));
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

        // Without a role: signed in, but no page.
        using (var browser = host.Browser())
        {
            var (_, state, nonce) = await StartAsync(browser);
            await ReturnAsync(browser, ("state", state), ("id_token", entra.IdToken("nobody", null, nonce)));
            var page = await browser.GetAsync("/account");
            Assert.Contains("/access-denied", page.Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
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
}
