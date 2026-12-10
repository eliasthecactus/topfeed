using System.Threading.RateLimiting;
using TopFeed.Host.Agent;
using TopFeed.Host.Api;
using TopFeed.Host.Components;
using TopFeed.Host.Jobs;
using TopFeed.Host.Security;
using TopFeed.Host.Startup;
using TopFeed.Infrastructure;
using System.Net.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using Microsoft.FluentUI.AspNetCore.Components;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration).Enrich.FromLogContext().WriteTo.Console());

var connectionString = builder.Configuration.GetConnectionString("TopFeed")
                       ?? throw new InvalidOperationException("Connection string 'TopFeed' is missing.");

// Secrets at rest: Data Protection key ring (protect with a certificate or Key Vault in production, spec 12).
var keyDir = builder.Configuration["DataProtection:KeyDirectory"] ?? Path.Combine(builder.Environment.ContentRootPath, ".keys");
var dp = builder.Services.AddDataProtection().SetApplicationName("TopFeed").PersistKeysToFileSystem(new DirectoryInfo(keyDir));
if (builder.Configuration["DataProtection:CertificateThumbprint"] is { Length: > 0 } thumb) dp.ProtectKeysWithCertificate(thumb);

builder.Services.AddTopFeedInfrastructure(connectionString);
builder.Services.AddSingleton<ApiKeyService>();
builder.Services.AddSingleton<AgentScripts>();
builder.Services.AddSingleton<LocalAdminService>();
builder.Services.AddSingleton<ServerCertificateService>();
builder.Services.AddHostedService<ServerCertificateRenewal>();
builder.Services.AddHostedService<SchedulerService>();

// Authentication. Production: the local administrator (created during the first-start setup window) signs in with a
// cookie; Entra ID is an optional second way in. Development without Entra ID: every request is an admin.
var entraConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:ClientId"]);
var localAdminEnabled = builder.Configuration.GetValue("LocalAdmin:Enabled", true);
var devAuth = builder.Environment.IsDevelopment() && !entraConfigured && builder.Configuration.GetValue("DevAuth:Enabled", true);
if (devAuth)
{
    builder.Services.AddAuthentication(DevAuthHandler.Scheme)
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, DevAuthHandler>(DevAuthHandler.Scheme, null);
}
else
{
    if (!localAdminEnabled && !entraConfigured)
        throw new InvalidOperationException("LocalAdmin:Enabled=false needs Entra ID sign-in (AzureAd:ClientId).");
    var auth = builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        // With the local administrator the sign-in page offers both ways; without it, go straight to Entra ID.
        o.DefaultChallengeScheme = localAdminEnabled ? CookieAuthenticationDefaults.AuthenticationScheme : OpenIdConnectDefaults.AuthenticationScheme;
    });
    if (entraConfigured)
    {
        auth.AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"), OpenIdConnectDefaults.AuthenticationScheme, CookieAuthenticationDefaults.AuthenticationScheme);
        builder.Services.AddControllersWithViews().AddMicrosoftIdentityUI();
    }
    else
    {
        auth.AddCookie();
    }
    builder.Services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
    {
        o.Cookie.Name = "topfeed_session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        if (localAdminEnabled)
        {
            o.LoginPath = "/login";
            o.ReturnUrlParameter = "returnUrl";
        }
    });
}
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Admin, p => p.RequireRole(Roles.Admin))
    .AddPolicy(Policies.Viewer, p => p.RequireRole(Roles.Admin, Roles.Viewer));
builder.Services.AddCascadingAuthenticationState();

// Per-agent rate limit on ingest (spec 8.1): 10 payloads per hour and agent, partitioned by agent header or IP.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(Endpoints.IngestRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Request.Headers["X-Agent-Id"].FirstOrDefault() ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Ingest:PerAgentPerHour", 10), Window = TimeSpan.FromHours(1) }));
    // Sign-in and first-start setup: per client address (the account itself is also locked after repeated failures).
    o.AddPolicy(AccountEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(5) }));
    // Anonymous enrolment: per client address.
    o.AddPolicy(Endpoints.EnrollRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Ingest:EnrollPerAddressPerHour", 30), Window = TimeSpan.FromHours(1) }));
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 10 * 1024 * 1024);
// Built-in HTTPS (default outside Development): Kestrel presents the certificate managed in the admin UI. The plain
// HTTP port stays for health checks and for a TLS-terminating reverse proxy.
var tlsEnabled = ServerCertificateService.IsEnabled(builder.Configuration, builder.Environment);
// The ports come from Tls:HttpPort and Tls:HttpsPort; drop the base image's ASPNETCORE_HTTP_PORTS so Kestrel does not warn.
if (tlsEnabled) builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, string.Empty);
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
    if (!tlsEnabled) return;
    var certificates = k.ApplicationServices.GetRequiredService<ServerCertificateService>();
    k.ListenAnyIP(builder.Configuration.GetValue("Tls:HttpPort", 8080));
    k.ListenAnyIP(builder.Configuration.GetValue("Tls:HttpsPort", 8443), listen => listen.UseHttps(new TlsHandshakeCallbackOptions
    {
        OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = certificates.Context }),
    }));
});
if (builder.Configuration.GetValue<int?>("Tls:PublicPort") is { } publicHttpsPort)
    builder.Services.Configure<Microsoft.AspNetCore.HttpsPolicy.HttpsRedirectionOptions>(o => o.HttpsPort = publicHttpsPort);
// Agents may send gzip; the 10 MB limit applies to the decompressed body.
builder.Services.AddRequestDecompression();

// Behind a reverse proxy (TLS termination): trust X-Forwarded-For/Proto from the configured proxies.
var forwarded = builder.Configuration.GetSection("ForwardedHeaders");
if (forwarded.GetValue("Enabled", false))
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
        foreach (var proxy in forwarded.GetSection("KnownProxies").Get<string[]>() ?? [])
            o.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
        foreach (var net in forwarded.GetSection("KnownNetworks").Get<string[]>() ?? [])
            o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(net));
    });
}

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddFluentUIComponents();

var app = builder.Build();

await DatabaseInitializer.InitializeAsync(app.Services, app.Configuration, app.Logger);
if (tlsEnabled) await app.Services.GetRequiredService<ServerCertificateService>().EnsureAsync();

var localAdmin = app.Services.GetRequiredService<LocalAdminService>();
var firstStartSetup = !devAuth && localAdminEnabled;
if (firstStartSetup)
{
    if (app.Configuration.GetValue("LocalAdmin:Reset", false)) await localAdmin.ResetAsync();
    await localAdmin.ProvisionFromConfigurationAsync(app.Configuration);
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        localAdmin.StartSetupWindow();
        if (!localAdmin.ExistsAsync().AsTask().GetAwaiter().GetResult())
            app.Logger.LogWarning("No administrator yet. Open TopFeed in a browser within {Minutes} minutes (until {Deadline:HH:mm:ss} UTC) and choose the password. After that a restart is needed.",
                localAdmin.SetupWindow.TotalMinutes, localAdmin.SetupDeadline);
    });
}

if (forwarded.GetValue("Enabled", false)) app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}
// Health checks stay on plain HTTP (container health check, load balancers).
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/health"), b => b.UseHttpsRedirection());
app.UseSerilogRequestLogging();
app.UseRequestDecompression();
app.UseRateLimiter();
if (firstStartSetup) app.UseFirstStartSetup();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapTopFeedApi();
app.MapAgentScripts();
if (!devAuth) app.MapAccountEndpoints(entraConfigured);
// Target of UseExceptionHandler: a plain answer without details.
app.Map("/error", () => Results.Problem("Something went wrong. The error is in the server log.", statusCode: 500)).AllowAnonymous();
if (entraConfigured) app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization(Policies.Viewer);

app.Run();

public partial class Program;
