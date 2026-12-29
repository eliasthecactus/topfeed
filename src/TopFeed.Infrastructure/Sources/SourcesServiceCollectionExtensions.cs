using System.Net;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources.ActiveDirectory;
using TopFeed.Infrastructure.Sources.AzureVms;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.CrowdStrike;
using TopFeed.Infrastructure.Sources.Intune;
using TopFeed.Infrastructure.Sources.SentinelOne;
using TopFeed.Infrastructure.Sources.Splashtop;
using TopFeed.Infrastructure.Sources.TenableOt;
using TopFeed.Infrastructure.Sources.VCenter;
using TopFeed.Infrastructure.Warranties;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Timeout;

namespace TopFeed.Infrastructure.Sources;

public static class SourcesServiceCollectionExtensions
{
    public static IServiceCollection AddTopFeedSources(this IServiceCollection services)
    {
        services.AddLogging();

        // vCenter: no cookie container (SOAP session cookie is handled per call, never shared between instances) and
        // no retry/circuit breaking on 503, which guest/identity returns for every VM without VMware Tools.
        // No client follows redirects: a redirect would carry the session headers (vmware-api-session-id) to the new place.
        // Every pipeline is selected by authority, so each server has its own circuit breaker: one vCenter (or tenant
        // host) that is down does not block the requests to the others that share the named client.
        services.AddHttpClient(SourceHttpClients.VCenter, NoClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(TrustedHandler)
            .AddStandardResilienceHandler(o => ConfigureVCenter(o)).SelectPipelineByAuthority();
        services.AddHttpClient(SourceHttpClients.VCenterInsecure, NoClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                // Only used when an administrator explicitly sets validateCertificate=false.
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            })
            .AddStandardResilienceHandler(o => ConfigureVCenter(o)).SelectPipelineByAuthority();

        // Graph: report ZIP downloads can be large, so attempts get more time than the default 10 s.
        services.AddHttpClient(SourceHttpClients.Graph, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();
        services.AddHttpClient(SourceHttpClients.Azure, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();
        services.AddHttpClient(SourceHttpClients.CrowdStrike, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();
        services.AddHttpClient(SourceHttpClients.Splashtop, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureShortWithRetryAfter).SelectPipelineByAuthority();

        services.AddHttpClient(SourceHttpClients.SentinelOne, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();
        services.AddHttpClient(SourceHttpClients.TenableOt, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();

        // Not a source, but the same rules for its requests (POST is only a read here too).
        services.AddHttpClient(SourceHttpClients.Lenovo, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter).SelectPipelineByAuthority();
        services.TryAddSingleton<LenovoClient>();
        services.TryAddSingleton<WarrantyLookup>();

        services.TryAddSingleton<FalconTokenCache>();
        services.TryAddSingleton<IGraphCredentialFactory, GraphCredentialFactory>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, VCenterAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, IntuneAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, AzureAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, CrowdStrikeAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, ActiveDirectoryAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, SplashtopAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, SentinelOneAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, TenableOtAdapter>());
        services.TryAddSingleton<ISourceAdapterFactory, SourceAdapterFactory>();
        return services;
    }

    /// <summary>
    /// Outbound HTTPS that also accepts the CA certificates uploaded in the admin UI. The store is registered by
    /// AddTopFeedInfrastructure; without it (sources used on their own) only the system store counts.
    /// </summary>
    private static HttpMessageHandler TrustedHandler(IServiceProvider sp) =>
        sp.GetService<TrustedCaStore>()?.CreateHandler() ?? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false };

    /// <summary>
    /// The resilience handler owns the timeouts up to the response headers. HttpClient's own 100 s default would fire
    /// first and surface as an OperationCanceledException, which callers treat as "shutting down" instead of as a
    /// failed source. Reading the body is limited by <see cref="HttpSend.BodyAsync"/> (idle and total time).
    /// </summary>
    private static void NoClientTimeout(HttpClient c) => c.Timeout = Timeout.InfiniteTimeSpan;

    private static void ConfigureLong(HttpStandardResilienceOptions o)
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(5);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(200);
        // POST is retried too: the sources use POST only for reads (Falcon device details, Graph report jobs, Tenable OT queries).
    }

    /// <summary>429 is handled by <see cref="HttpSend.WithRetryAfterAsync"/>; exclude 429 from Polly retry and circuit breaker to prevent double retries.</summary>
    private static void ConfigureSourceWithRetryAfter(HttpStandardResilienceOptions o)
    {
        ConfigureLong(o);
        ExcludeTooManyRequests(o);
    }

    private static void ConfigureShortWithRetryAfter(HttpStandardResilienceOptions o)
    {
        ExcludeTooManyRequests(o);
    }

    private static void ExcludeTooManyRequests(HttpStandardResilienceOptions o)
    {
        o.Retry.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests && HttpClientResiliencePredicates.IsTransient(args.Outcome));
        o.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests && HttpClientResiliencePredicates.IsTransient(args.Outcome));
    }

    private static void ConfigureVCenter(HttpStandardResilienceOptions o)
    {
        ConfigureLong(o);
        o.Retry.ShouldHandle = args => ValueTask.FromResult(IsTransientExcept503(args.Outcome));
        // 429 is retried (the retry honours Retry-After) but is no failure of the server: it must not open the breaker.
        o.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests && IsTransientExcept503(args.Outcome));
    }

    private static bool IsTransientExcept503(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException or TimeoutRejectedException } => true,
        { Result: { } r } => r.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
                             or HttpStatusCode.RequestTimeout,
        _ => false,
    };
}
