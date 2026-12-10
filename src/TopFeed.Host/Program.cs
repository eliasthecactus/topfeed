using System.Threading.RateLimiting;
using TopFeed.Host.Agent;
using TopFeed.Host.Api;
using TopFeed.Host.Components;
using TopFeed.Host.Jobs;
using TopFeed.Host.Security;
using TopFeed.Host.Startup;
using TopFeed.Infrastructure;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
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
builder.Services.AddHostedService<SchedulerService>();

// Authentication: Entra ID when configured, otherwise development-only local admin.
var entraConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["AzureAd:ClientId"]);
if (entraConfigured)
{
    builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"));
    builder.Services.AddControllersWithViews().AddMicrosoftIdentityUI();
}
else
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("AzureAd:ClientId must be configured outside the Development environment.");
    builder.Services.AddAuthentication(DevAuthHandler.Scheme)
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, DevAuthHandler>(DevAuthHandler.Scheme, null);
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
    // Anonymous enrolment: per client address.
    o.AddPolicy(Endpoints.EnrollRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Ingest:EnrollPerAddressPerHour", 30), Window = TimeSpan.FromHours(1) }));
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 10 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 10 * 1024 * 1024);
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

if (forwarded.GetValue("Enabled", false)) app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseHttpsRedirection();
app.UseSerilogRequestLogging();
app.UseRequestDecompression();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapTopFeedApi();
app.MapAgentScripts();
if (entraConfigured) app.MapControllers();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization(Policies.Viewer);

app.Run();

public partial class Program;
