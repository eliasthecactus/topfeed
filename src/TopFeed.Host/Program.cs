using System.Threading.RateLimiting;
using TopFeed.Host.Agent;
using TopFeed.Host.Api;
using TopFeed.Host.Card;
using TopFeed.Host.Components;
using TopFeed.Host.Dashboards;
using TopFeed.Host.Jobs;
using TopFeed.Host.Docs;
using TopFeed.Host.Assistants;
using TopFeed.Host.Reporting;
using TopFeed.Host.Security;
using TopFeed.Host.Startup;
using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Sync;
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

builder.Host.UseSerilog((ctx, services, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration).Enrich.FromLogContext().WriteTo.Console()
    .WriteTo.Sink(new SyslogLogSink(services.GetRequiredService<TopFeed.Infrastructure.Syslog.SyslogQueue>())));

var connectionString = builder.Configuration.GetConnectionString("TopFeed")
                       ?? throw new InvalidOperationException("Connection string 'TopFeed' is missing.");

// Secrets at rest: Data Protection key ring (protect with a certificate in production, spec 12). The warnings (key ring
// in the default folder, or not encrypted) are logged after the build, in Production only.
var dataProtectionWarnings = DataProtectionSetup.Configure(builder.Services.AddDataProtection(), builder.Configuration, builder.Environment.ContentRootPath);

builder.Services.AddTopFeedInfrastructure(connectionString);
builder.Services.AddSingleton<ApiKeyService>();
builder.Services.AddSingleton<AgentScripts>();
builder.Services.AddSingleton<TopFeed.Host.Components.Shared.OptionNames>();
builder.Services.AddSingleton<TopFeed.Host.Explore.ExploreService>();
builder.Services.AddSingleton<ReportingService>();
builder.Services.AddAssistants();
builder.Services.AddSingleton<AssetCardService>();
builder.Services.AddSingleton<DashboardService>();
builder.Services.AddSingleton<DashboardLinkService>();
// The feed is text that repeats itself, and a table can have several hundred thousand rows.
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
builder.Services.AddSingleton<AgentRateLimiter>();
builder.Services.AddSingleton<LocalAdminService>();
builder.Services.AddSingleton<ServerCertificateService>();
builder.Services.AddHostedService<ServerCertificateRenewal>();
builder.Services.AddHostedService<SchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TopFeed.Infrastructure.Syslog.SyslogForwarder>());

// Authentication. Production: the local administrator (created during the first-start setup window) signs in with a
// cookie; Entra ID is an optional second way in. Development without Entra ID: every request is an admin.
var entraConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:ClientId"]);
// The local administrator stays on by default, also next to Entra ID (the way back in when Entra ID sign-in or its roles
// are not working). Next to Entra ID the setup page only exists when LocalAdmin__Enabled=true is set
// explicitly (LocalAdminService.SetupOffered); LocalAdmin__Password creates the account either way. Turn it off with
// LocalAdmin__Enabled=false once Entra ID works. LocalAdminService reads the setting through the same method.
var localAdminEnabled = LocalAdminService.IsEnabled(builder.Configuration);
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
    // Entra ID only: pages go straight to Microsoft, but /api must answer 401/403 and never a redirect to the identity
    // provider. Its challenge goes to the cookie scheme, which answers 401 for /api (OnRedirectToLogin below).
    const string entraOnlyChallenge = "TopFeed.EntraOnlyChallenge";
    var auth = builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        // With the local administrator the sign-in page offers both ways; without it, go straight to Entra ID.
        o.DefaultChallengeScheme = localAdminEnabled ? CookieAuthenticationDefaults.AuthenticationScheme : entraOnlyChallenge;
    });
    if (!localAdminEnabled)
        auth.AddPolicyScheme(entraOnlyChallenge, null, o => o.ForwardDefaultSelector = ctx =>
            ctx.Request.Path.StartsWithSegments("/api") ? CookieAuthenticationDefaults.AuthenticationScheme : OpenIdConnectDefaults.AuthenticationScheme);
    if (entraConfigured)
    {
        auth.AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"), OpenIdConnectDefaults.AuthenticationScheme, CookieAuthenticationDefaults.AuthenticationScheme);
        builder.Services.AddControllersWithViews().AddMicrosoftIdentityUI();
    }
    else
    {
        auth.AddCookie();
    }
    var tlsCookieSecure = !builder.Environment.IsDevelopment()
        && (ServerCertificateService.IsEnabled(builder.Configuration, builder.Environment) || builder.Configuration.GetValue("ForwardedHeaders:Enabled", false));
    builder.Services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
    {
        o.Cookie.Name = "topfeed_session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = tlsCookieSecure ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.AccessDeniedPath = "/access-denied";
        if (localAdminEnabled)
        {
            o.LoginPath = "/login";
            o.ReturnUrlParameter = "returnUrl";
        }
        // API endpoints return 401/403 instead of redirecting to HTML sign-in / access-denied pages.
        var prevLoginRedirect = o.Events.OnRedirectToLogin;
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            return prevLoginRedirect(ctx);
        };
        var prevDeniedRedirect = o.Events.OnRedirectToAccessDenied;
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            return prevDeniedRedirect(ctx);
        };
        // Local sessions end when the password changes, the account is reset, or local sign-in is switched off.
        var previous = o.Events.OnValidatePrincipal;
        o.Events.OnValidatePrincipal = async ctx =>
        {
            await previous(ctx);
            if (ctx.Principal is not null) await AccountEndpoints.ValidateLocalSessionAsync(ctx);
        };
    });
    // Open Blazor circuits are checked again every minute with the same rule.
    builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, LocalSessionRevalidator>();
    if (entraConfigured)
    {
        // Entra ID metadata and keys over the same TLS check as all other outbound connections (uploaded CAs, e.g. a
        // TLS-inspecting proxy). Configure runs before the handler builds its backchannel client.
        builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme)
            // The identity provider may answer metadata, key and token requests with a redirect; only this backchannel follows them.
            .Configure<TopFeed.Infrastructure.Security.TrustedCaStore>((o, cas) => o.BackchannelHttpHandler ??= cas.CreateHandler(useCookies: false, allowAutoRedirect: true))
            // Cancelled at Microsoft, a form that is too old, a token that is refused: a page instead of an error 500.
            .PostConfigure<ILogger<Program>>((o, log) => o.Events.OnRemoteFailure = ctx =>
            {
                log.LogWarning(ctx.Failure, "The sign-in with Microsoft failed");
                ctx.Response.Redirect(AccountEndpoints.SignInFailedPath);
                ctx.HandleResponse();
                return Task.CompletedTask;
            });
        // The check of the token's issuer reads the metadata once more, with a client of its own.
        const string issuerClient = "TopFeed.EntraIssuer";
        builder.Services.AddHttpClient(issuerClient).ConfigurePrimaryHttpMessageHandler(sp =>
            sp.GetRequiredService<TopFeed.Infrastructure.Security.TrustedCaStore>().CreateHandler(useCookies: false, allowAutoRedirect: true));
        builder.Services.Configure<AadIssuerValidatorOptions>(o => o.HttpClientName = issuerClient);
    }
}
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Admin, p => p.RequireRole(Roles.Admin))
    .AddPolicy(Policies.Viewer, p => p.RequireRole(Roles.Admin, Roles.Viewer));
builder.Services.AddCascadingAuthenticationState();

// Rate limits. This middleware runs before the agent's credential is checked, so it only limits per client address.
// The limits per agent (spec 8.1: 10 payloads per hour and agent) are counted in the endpoints after authentication
// (AgentRateLimiter): the X-Agent-Id header alone must not open or use up a window.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // A generous limit per client address (devices behind one NAT share it).
    var ingestPerAddress = builder.Configuration.GetValue("Ingest:PerAddressPerHour", 1000);
    // Check-ins come every 10 minutes from every device: 6 per hour and device, so a generous limit per address.
    var checkInPerAddress = builder.Configuration.GetValue("Ingest:CheckInPerAddressPerHour", 20000);
    var extensionPerAddress = builder.Configuration.GetValue("Ingest:ExtensionDownloadsPerAddressPerHour", 20000);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        ctx.Request.Path.StartsWithSegments("/api/v1/ingest")
            ? RateLimitPartition.GetFixedWindowLimiter("ingest:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = ingestPerAddress, Window = TimeSpan.FromHours(1) })
            : ctx.Request.Path.StartsWithSegments("/api/v1/agent/checkin")
                ? RateLimitPartition.GetFixedWindowLimiter("checkin:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = checkInPerAddress, Window = TimeSpan.FromHours(1) })
                : ctx.Request.Path.StartsWithSegments("/api/v1/agent/extensions")
                    ? RateLimitPartition.GetFixedWindowLimiter("extension:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = extensionPerAddress, Window = TimeSpan.FromHours(1) })
                    : RateLimitPartition.GetNoLimiter("other"));
    // Agent script downloads: per client address (protects RSA signing from anonymous floods).
    o.AddPolicy(AgentEndpoints.ScriptRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "script:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Ingest:ScriptDownloadsPerAddressPerMinute", 300), Window = TimeSpan.FromMinutes(1) }));
    // Sign-in and first-start setup: per client address (the account itself is also locked after repeated failures).
    o.AddPolicy(AccountEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(5) }));
    // Feed for Excel and Power BI: a large table is many pages, so generous; it slows down someone who tries keys.
    o.AddPolicy(ReportingEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "reporting:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Reporting:RequestsPerAddressPerMinute", 1200), Window = TimeSpan.FromMinutes(1) }));
    // AI assistants: a question can take a few calls, and a hosted assistant asks for all its users from one address.
    o.AddPolicy(AssistantEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "assistants:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Assistants:RequestsPerAddressPerMinute", 300), Window = TimeSpan.FromMinutes(1) }));
    // Cards inside TOPdesk: one request per asset someone opens. Generous, because a proxy that is not trusted (or a
    // terminal server) puts many people behind one address.
    o.AddPolicy(AssetCardEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "asset-card:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("AssetCard:RequestsPerAddressPerMinute", 600), Window = TimeSpan.FromMinutes(1) }));
    // Dashboards behind a link: a screen asks up to six times a minute, and a proxy that is not trusted puts all of them
    // behind one address.
    o.AddPolicy(DashboardEndpoints.RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        "dashboard:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Dashboards:RequestsPerAddressPerMinute", 300), Window = TimeSpan.FromMinutes(1) }));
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

// Behind a reverse proxy (TLS termination): trust X-Forwarded-For/Proto/Host from the proxies the configuration and the
// Certificates page name (ReverseProxyTrust). The configuration is checked here, so a wrong value stops the start.
builder.Services.AddSingleton<ReverseProxyTrust>();
// Who may open which part of TopFeed, by address (Network access page). Off by default.
builder.Services.AddSingleton<NetworkAccess>();
var forwarded = builder.Configuration.GetSection("ForwardedHeaders");
if (forwarded.GetValue("Enabled", false))
{
    // With both lists empty ASP.NET Core trusts every sender, so any client could fake its IP address and get around
    // the rate limits and the sign-in lockout. Refuse to start instead.
    var proxies = (forwarded.GetSection("KnownProxies").Get<string[]>() ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
    var networks = (forwarded.GetSection("KnownNetworks").Get<string[]>() ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
    if (proxies.Count == 0 && networks.Count == 0)
        throw new InvalidOperationException("ForwardedHeaders:Enabled is true, but no proxy is trusted. Set ForwardedHeaders__KnownNetworks__0 "
                                            + "(CIDR of the proxy network) or ForwardedHeaders__KnownProxies__0 (proxy IP address).");
    foreach (var p in proxies)
        if (!System.Net.IPAddress.TryParse(p.Trim(), out _))
            throw new InvalidOperationException($"ForwardedHeaders:KnownProxies: '{p}' is not an IP address.");
    foreach (var n in networks)
        if (!System.Net.IPNetwork.TryParse(n.Trim(), out _))
            throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks: '{n}' is not a network in CIDR notation (e.g. 172.30.50.0/24).");
}

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddFluentUIComponents();

var app = builder.Build();

if (app.Environment.IsProduction())
    foreach (var warning in dataProtectionWarnings) app.Logger.LogWarning("{Warning}", warning);
app.Services.GetRequiredService<TopFeed.Infrastructure.Sync.IntegrationStore>().FakeAllowed = !app.Environment.IsProduction();
await DatabaseInitializer.InitializeAsync(app.Services, app.Configuration, app.Logger);
await app.Services.GetRequiredService<TopFeed.Infrastructure.Security.TrustedCaStore>().WarmAsync();
if (tlsEnabled) await app.Services.GetRequiredService<ServerCertificateService>().EnsureAsync();
await app.Services.GetRequiredService<ReverseProxyTrust>().ReloadAsync();
var networkAccess = app.Services.GetRequiredService<NetworkAccess>();
try { await networkAccess.ReloadAsync(); }
catch (InvalidOperationException ex)
{
    // Better not to start than to be open to everybody.
    throw new InvalidOperationException("The rules of the Network access page cannot be read. To start without them, set NetworkAccess__Enabled=false; "
                                        + "saving the page again replaces them, and the previous ones are in the audit log.", ex);
}

// Names of the custom fields for the pages; kept current when the Fields page is saved.
{
    var settingsStore = app.Services.GetRequiredService<TopFeed.Infrastructure.Sync.SettingsStore>();
    // One refresh at a time, each reading the stored fields after it got its turn: two saves shortly after each other
    // cannot leave the names of the earlier one in place (the refreshes ran side by side and the last to finish won).
    // Stored fields with the same key twice must not stop the server (the names are for display only): the first
    // one counts, and a failure is logged instead of thrown.
    var customFieldsGate = new SemaphoreSlim(1, 1);
    async Task RefreshCustomFieldsAsync()
    {
        await customFieldsGate.WaitAsync();
        try
        {
            var fields = (await settingsStore.FieldsAsync()).CustomFields
                .Where(f => !string.IsNullOrWhiteSpace(f.Key))
                .GroupBy(f => f.FieldKey, StringComparer.Ordinal).Select(g => g.First()).ToList();
            TopFeed.Host.Components.Shared.Display.SetCustomFields(fields);
        }
        catch (Exception ex) { app.Logger.LogWarning(ex, "Reading the custom fields failed; the pages show the field keys instead of the names"); }
        finally { customFieldsGate.Release(); }
    }
    await RefreshCustomFieldsAsync();
    // The event is raised on the saving page's circuit: never block it (waiting here deadlocked the save).
    settingsStore.Changed += key =>
    {
        if (key != TopFeed.Infrastructure.Sync.SettingKeys.Fields) return;
        _ = Task.Run(RefreshCustomFieldsAsync);
    };
}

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

var proxyTrust = app.Services.GetRequiredService<ReverseProxyTrust>();
app.Use((ctx, next) =>
{
    proxyTrust.Apply(ctx);
    return next(ctx);
});
app.UseSecurityHeaders(entraConfigured);
app.Use(networkAccess.HandleAsync);
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}
// Health checks stay on plain HTTP (container health check, load balancers). The feed and /mcp refuse plain HTTP themselves: after a
// redirect a program would send its key over HTTP again at the next refresh. A dashboard link answers over plain HTTP as if
// it did not exist, and a redirect would say that it does.
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments(ReportingEndpoints.Root)
                   && !ctx.Request.Path.StartsWithSegments(AssistantEndpoints.Path) && !ctx.Request.Path.StartsWithSegments(DashboardEndpoints.Path), b => b.UseHttpsRedirection());
app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(ReportingEndpoints.Root), b => b.UseResponseCompression());
app.UseSerilogRequestLogging();
app.UseRequestDecompression();
app.UseRateLimiter();
// With Entra ID configured the pages are not forced to the setup form: Entra admins can sign in even when nobody
// set up the local administrator in time.
if (firstStartSetup && !entraConfigured) app.UseFirstStartSetup();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Style sheets, scripts and pictures: the card and the dashboards need some of them, and none is a secret.
app.MapStaticAssets().InArea(AccessArea.Web, AccessArea.Card, AccessArea.Dashboards);
app.MapTopFeedApi();
app.MapReportingFeed();
app.MapAssistants();
app.MapAssetCard();
app.MapDashboardLinks();
app.MapAgentScripts();
app.MapDocsImages();
app.MapSender();
if (!devAuth) app.MapAccountEndpoints(entraConfigured);
// Target of UseExceptionHandler: a plain answer without details.
// A request the server could not read (body over the size limit, broken chunking, ...) is the client's error: 4xx.
app.Map("/error", (HttpContext ctx) =>
    ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error is BadHttpRequestException { StatusCode: >= 400 and < 500 } bad
        ? Results.Problem(bad.StatusCode == StatusCodes.Status413PayloadTooLarge ? "The request body is too large." : "The request could not be read.", statusCode: bad.StatusCode)
        : Results.Problem("Something went wrong. The error is in the server log.", statusCode: 500)).AllowAnonymous();
if (entraConfigured) app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null) // part of the policy in SecurityHeaders
    .RequireAuthorization(Policies.Viewer);

app.Run();

public partial class Program;
