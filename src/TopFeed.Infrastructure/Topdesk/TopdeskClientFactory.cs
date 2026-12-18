using System.Net;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>Creates the TOPdesk client for an integration: the shared in-memory fake when <c>UseFake</c>, otherwise HTTP.</summary>
public sealed class TopdeskClientFactory(IHttpClientFactory httpClientFactory, TopdeskThrottleRegistry throttles, ILoggerFactory? loggerFactory = null)
    : ITopdeskClientFactory
{
    public ITopdeskClient Create(IntegrationConfig config)
    {
        if (config.UseFake) return FakeTopdeskClient.Shared;
        if (config.Type != IntegrationType.Topdesk)
            throw new InvalidOperationException($"Integration '{config.Name}' is not a TOPdesk integration.");
        return new TopdeskClient(
            httpClientFactory.CreateClient(TopdeskClient.HttpClientName),
            config,
            throttles.Get(config),
            (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<TopdeskClient>());
    }

    /// <summary>Settings the admin UI renders for a TOPdesk integration.</summary>
    public static IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("baseUrl", "TOPdesk URL", Placeholder: "https://company.topdesk.net", Help: "Root URL, https only."),
        new("username", "API operator login name", Help: "Dedicated operator without category/branch filters (filters silently hide assets)."),
        new("applicationPassword", "Application password", IsSecret: true, Help: "Expires after one year by default."),
        new("requestsPerSecond", "Requests per second", Required: false, Placeholder: "5"),
        new("maxConcurrency", "Max concurrent requests", Required: false, Placeholder: "4"),
        new("pageSize", "Page size for asset lists", Required: false, Placeholder: "100"),
        new("assetFields", "Field IDs to read (comma-separated)", Required: false, Help: "Default: all non-grid fields of the template."),
        new("archiveReasonId", "Archiving reason ID", Required: false),
    ];
}

public static class TopdeskStatusField
{
    /// <summary>The client setting the status field is handed over in; it is chosen on the TOPdesk mapping page.</summary>
    public const string Setting = "statusFieldId";

    /// <summary>
    /// The integration with the status field of the mapping (empty: TOPdesk's <c>@status</c>). A value stored on the
    /// integration by an earlier version never counts.
    /// </summary>
    public static IntegrationConfig WithStatusField(this IntegrationConfig config, string? fieldId)
    {
        var settings = config.Settings.Where(kv => kv.Key != Setting).ToDictionary(kv => kv.Key, kv => kv.Value);
        if (!string.IsNullOrWhiteSpace(fieldId)) settings[Setting] = fieldId.Trim();
        return config with { Settings = settings };
    }
}

public static class TopdeskServiceCollectionExtensions
{
    /// <summary>
    /// Registers the TOPdesk client factory (named HttpClient with the standard resilience handler), the per-integration
    /// throttles and the notification building blocks (renderer, SMTP sender, TOPdesk incident notifier).
    /// </summary>
    public static IServiceCollection AddTopFeedTopdesk(this IServiceCollection services)
    {
        services.AddHttpClient(TopdeskClient.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(5))
            // No cookies and no redirects: the API needs neither, and a redirect must not take requests elsewhere.
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetService<TrustedCaStore>()?.CreateHandler() ?? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
            .AddStandardResilienceHandler(o =>
            {
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
                o.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(2);
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromMinutes(2);
                // 429 is handled by TopdeskRequestThrottle (so retries also pass the token bucket, and 429 bursts do
                // not trip Polly's circuit breaker). Transient errors are retried only for safe methods: POST create/incident is not idempotent.
                o.Retry.ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests && HttpClientResiliencePredicates.IsTransient(args.Outcome));
                // A 500 to a write says TOPdesk did not take that request (a field it cannot store, say), not that it
                // is down: it must not block the reads and the other writes. A server that is down fails the reads too.
                o.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests && HttpClientResiliencePredicates.IsTransient(args.Outcome)
                    && !(args.Outcome.Result is { StatusCode: HttpStatusCode.InternalServerError } r && r.RequestMessage?.Method != HttpMethod.Get));
                o.Retry.DisableForUnsafeHttpMethods();
            })
            // One circuit breaker per TOPdesk host, should more than one TOPdesk integration exist.
            .SelectPipelineByAuthority();

        services.AddSingleton<TopdeskThrottleRegistry>();
        services.AddSingleton<ITopdeskClientFactory, TopdeskClientFactory>();
        services.AddSingleton<NotificationRenderer>();
        services.AddSingleton<IEmailSender>(sp => new SmtpEmailSender(sp.GetService<ILogger<SmtpEmailSender>>(), null)
        {
            CertificateValidation = sp.GetService<TrustedCaStore>() is { } cas ? cas.Validate : null,
        });
        services.AddSingleton<TopdeskIncidentNotifier>();
        return services;
    }
}
