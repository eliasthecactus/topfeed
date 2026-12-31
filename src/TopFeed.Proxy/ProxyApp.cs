using System.Reflection;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.FluentUI.AspNetCore.Components;
using TopFeed.Proxy.Agents;
using TopFeed.Proxy.Components;
using TopFeed.Proxy.Link;
using TopFeed.Proxy.Reading;
using TopFeed.Proxy.Storage;

namespace TopFeed.Proxy;

/// <summary>
/// The integration proxy: runs in a network that TopFeed does not reach, reads integrations there and sends their records to
/// TopFeed. It opens the connection, TopFeed never does.
/// </summary>
public sealed class ProxyApp
{
    private ProxyApp() { }

    public static readonly Product Product = new("TopFeed proxy", "topfeed-proxy");

    public static string Version { get; } = (typeof(ProxyApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var development = builder.Environment.IsDevelopment();
        builder.Logging.ClearProviders().AddSimpleConsole(o => (o.SingleLine, o.TimestampFormat) = (true, "yyyy-MM-dd HH:mm:ss "));
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http.HttpClient", LogLevel.Warning).AddFilter("Polly", LogLevel.Warning);

        var data = builder.Configuration["Data:Directory"] is { Length: > 0 } folder ? folder : Path.Combine(builder.Environment.ContentRootPath, ".data");
        if (string.IsNullOrWhiteSpace(builder.Configuration["DataProtection:KeyDirectory"])) builder.Configuration["DataProtection:KeyDirectory"] = Path.Combine(data, "keys");
        FileStateStore.CreateFolder(data);
        var warnings = DataProtectionSetup.Configure(builder.Services.AddDataProtection(), builder.Configuration, builder.Environment.ContentRootPath, "TopFeed.Proxy", "the data folder");

        builder.Services.AddSingleton(Product);
        builder.Services.AddSingleton(_ => new FileStateStore(data));
        builder.Services.AddSingleton<IStateStore>(sp => sp.GetRequiredService<FileStateStore>());
        builder.Services.AddSingleton<SecretProtector>();
        builder.Services.AddSingleton<TrustedCaStore>();
        builder.Services.AddTopFeedSources();
        builder.Services.AddSingleton<LocalAdminService>();
        builder.Services.AddSingleton<ServerCertificateService>();
        builder.Services.AddHostedService<ServerCertificateRenewal>();
        builder.Services.AddSingleton<ProxyConnection>();
        builder.Services.AddSingleton<TopFeedConnections>();
        builder.Services.AddSingleton<TopFeedClient>();
        builder.Services.AddSingleton<ProxyIntegrations>();
        builder.Services.AddSingleton<AgentForwarder>();
        builder.Services.AddSingleton<ProxyWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ProxyWorker>());

        // Sign-in with a local account, as in TopFeed. In development everybody is an administrator.
        var devAuth = development && builder.Configuration.GetValue("DevAuth:Enabled", true);
        if (devAuth) builder.Services.AddAuthentication(DevAuthHandler.Scheme).AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, DevAuthHandler>(DevAuthHandler.Scheme, null);
        else
        {
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
            var secure = !development && ServerCertificateService.IsEnabled(builder.Configuration, builder.Environment);
            builder.Services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o => LocalSignIn.ConfigureSession(o, "topfeed_proxy_session", secure, localAccounts: true));
            builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, LocalSessionRevalidator>();
        }
        builder.Services.AddAuthorizationBuilder().AddPolicy(Policies.Admin, p => p.RequireRole(Roles.Admin)).AddPolicy(Policies.Viewer, p => p.RequireRole(Roles.Admin, Roles.Viewer));
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AccountEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(5) }));
        });
        var https = builder.ConfigureWeb(maxRequestBody: 10 * 1024 * 1024);
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddFluentUIComponents();

        var app = builder.Build();
        if (app.Environment.IsProduction())
            foreach (var warning in warnings) app.Logger.LogWarning("{Warning}", warning);
        await app.Services.GetRequiredService<TrustedCaStore>().WarmAsync();
        if (https) await app.Services.GetRequiredService<ServerCertificateService>().EnsureAsync();
        await app.Services.GetRequiredService<ProxyConnection>().LoadAsync();
        await app.Services.GetRequiredService<ProxyIntegrations>().LoadAsync();
        if (!devAuth) await app.PrepareAdministratorAsync();

        app.UseSecurityHeaders(entraConfigured: false);
        if (!development)
        {
            app.UseExceptionHandler("/error", createScopeForErrors: true);
            app.UseHsts();
        }
        app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/health"), b => b.UseHttpsRedirection());
        // Before the sign-in: agents have a credential of their own, which TopFeed checks.
        app.Use(app.Services.GetRequiredService<AgentForwarder>().HandleAsync);
        app.UseRateLimiter();
        if (!devAuth) app.UseFirstStartSetup();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapStaticAssets().AllowAnonymous();
        app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" })).AllowAnonymous();
        if (!devAuth) app.MapAccountEndpoints(entraConfigured: false);
        app.Map("/error", () => Results.Problem("Something went wrong. The error is in the log of the proxy.", statusCode: 500)).AllowAnonymous();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null).RequireAuthorization(Policies.Viewer);
        await app.RunAsync();
    }
}
