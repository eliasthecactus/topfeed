using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using TopFeed.Sources.Security;

namespace TopFeed.Host.Security;

/// <summary>
/// Sign-in with Microsoft (OpenID Connect), with the app registration of <see cref="SignInService.Entra"/>. It can be switched
/// on, off and to another app registration while the server runs.
/// </summary>
public static class EntraSignInSetup
{
    private const string Scheme = OpenIdConnectDefaults.AuthenticationScheme;

    public static AuthenticationBuilder AddEntraSignIn(this AuthenticationBuilder auth)
    {
        auth.Services.AddOptions<OpenIdConnectOptions>(Scheme).Configure<SignInService, TrustedCaStore, IConfiguration, ILoggerFactory>((o, signIn, cas, config, logs) =>
        {
            o.Authority = Authority(config, signIn.Entra.TenantId);
            o.ClientId = signIn.Entra.ClientId;
            o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            // Microsoft sends a signed ID token back through the browser. No secret is needed for that.
            o.ResponseType = OpenIdConnectResponseType.IdToken;
            o.ResponseMode = OpenIdConnectResponseMode.FormPost;
            o.CallbackPath = config["AzureAd:CallbackPath"] is { Length: > 0 } path ? path : "/signin-oidc";
            if (config["AzureAd:SignedOutCallbackPath"] is { Length: > 0 } signedOut) o.SignedOutCallbackPath = signedOut;
            o.MapInboundClaims = false;
            o.TokenValidationParameters.NameClaimType = "preferred_username";
            o.TokenValidationParameters.RoleClaimType = "roles";
            // Metadata and keys over the same TLS check as all other outbound connections (uploaded CAs, e.g. a
            // TLS-inspecting proxy). The identity provider may answer with a redirect; only this backchannel follows them.
            o.BackchannelHttpHandler = cas.CreateHandler(useCookies: false, allowAutoRedirect: true);
            var log = logs.CreateLogger(typeof(EntraSignInSetup));
            o.Events.OnTokenValidated = async ctx =>
            {
                // The session keeps what TopFeed needs, and nothing else of the token.
                if (await signIn.SignInWithMicrosoftAsync(ctx.Principal!, ctx.HttpContext.RequestAborted) is { } session) ctx.Principal = session.ToPrincipal();
                else
                {
                    ctx.Response.Redirect(AccountEndpoints.AccessDeniedPath);
                    ctx.HandleResponse();
                }
            };
            // Cancelled at Microsoft, a form that is too old, a token that is refused: a page instead of an error 500.
            o.Events.OnRemoteFailure = ctx =>
            {
                log.LogWarning(ctx.Failure, "The sign-in with Microsoft failed");
                ctx.Response.Redirect(AccountEndpoints.SignInFailedPath);
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
        });
        return auth.AddOpenIdConnect(Scheme, null, _ => { });
    }

    private static string Authority(IConfiguration config, string tenant) =>
        $"{(config["AzureAd:Instance"] is { Length: > 0 } instance ? instance : "https://login.microsoftonline.com/").TrimEnd('/')}/{Uri.EscapeDataString(tenant)}/v2.0";

    /// <summary>Applies the settings now and after every change. Without Entra ID the scheme does not exist.</summary>
    public static void UseEntraSignIn(this WebApplication app)
    {
        var signIn = app.Services.GetRequiredService<SignInService>();
        var schemes = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        var options = app.Services.GetRequiredService<IOptionsMonitorCache<OpenIdConnectOptions>>();
        var gate = new Lock();
        void Apply()
        {
            lock (gate)
            {
                options.TryRemove(Scheme);
                schemes.RemoveScheme(Scheme);
                if (signIn.Microsoft) schemes.TryAddScheme(new AuthenticationScheme(Scheme, null, typeof(OpenIdConnectHandler)));
            }
        }
        signIn.EntraChanged += Apply;
        Apply();
    }

    /// <summary>Whether Microsoft knows the tenant: reads its public description, as a sign-in does.</summary>
    public static async Task TestAsync(IServiceProvider services, string tenant, CancellationToken ct = default)
    {
        using var http = new HttpClient(services.GetRequiredService<TrustedCaStore>().CreateHandler(useCookies: false, allowAutoRedirect: true)) { Timeout = TimeSpan.FromSeconds(15) };
        HttpResponseMessage answer;
        try { answer = await http.GetAsync(Authority(services.GetRequiredService<IConfiguration>(), tenant) + "/.well-known/openid-configuration", ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"TopFeed cannot reach Microsoft ({(ex as HttpRequestException)?.HttpRequestError.ToString() ?? "no answer in time"}). It needs https://login.microsoftonline.com.", ex);
        }
        using (answer)
            if (!answer.IsSuccessStatusCode)
                throw new InvalidOperationException($"Microsoft does not know the tenant \"{tenant}\" (HTTP {(int)answer.StatusCode}). Check the directory (tenant) ID.");
    }
}
