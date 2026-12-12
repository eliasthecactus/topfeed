using System.Net;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources.ActiveDirectory;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.CrowdStrike;
using TopFeed.Infrastructure.Sources.Intune;
using TopFeed.Infrastructure.Sources.Splashtop;
using TopFeed.Infrastructure.Sources.VCenter;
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
        services.AddHttpClient(SourceHttpClients.VCenter, NoClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetService<TrustedCaStore>()?.CreateHandler(useCookies: false) ?? new SocketsHttpHandler { UseCookies = false })
            .AddStandardResilienceHandler(o => ConfigureVCenter(o));
        services.AddHttpClient(SourceHttpClients.VCenterInsecure, NoClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                // Only used when an administrator explicitly sets validateCertificate=false.
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            })
            .AddStandardResilienceHandler(o => ConfigureVCenter(o));

        // Graph: report ZIP downloads can be large, so attempts get more time than the default 10 s.
        services.AddHttpClient(SourceHttpClients.Graph, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter);
        services.AddHttpClient(SourceHttpClients.CrowdStrike, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureSourceWithRetryAfter);
        services.AddHttpClient(SourceHttpClients.Splashtop, NoClientTimeout).ConfigurePrimaryHttpMessageHandler(TrustedHandler).AddStandardResilienceHandler(ConfigureShortWithRetryAfter);

        services.TryAddSingleton<FalconTokenCache>();
        services.TryAddSingleton<IGraphCredentialFactory, GraphCredentialFactory>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, VCenterAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, IntuneAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, CrowdStrikeAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, ActiveDirectoryAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISourceAdapter, SplashtopAdapter>());
        services.TryAddSingleton<ISourceAdapterFactory, SourceAdapterFactory>();
        return services;
    }

    /// <summary>
    /// Outbound HTTPS that also accepts the CA certificates uploaded in the admin UI. The store is registered by
    /// AddTopFeedInfrastructure; without it (sources used on their own) only the system store counts.
    /// </summary>
    private static HttpMessageHandler TrustedHandler(IServiceProvider sp) => sp.GetService<TrustedCaStore>()?.CreateHandler() ?? new SocketsHttpHandler();

    /// <summary>
    /// The resilience handler owns all timeouts. HttpClient's own 100 s default would fire first and surface as an
    /// OperationCanceledException, which callers treat as "shutting down" instead of as a failed source.
    /// </summary>
    private static void NoClientTimeout(HttpClient c) => c.Timeout = Timeout.InfiniteTimeSpan;

    private static void ConfigureLong(HttpStandardResilienceOptions o)
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(5);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(200);
        // POST is retried too: the sources use POST only for reads (Falcon device details, Graph report jobs).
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
        o.CircuitBreaker.ShouldHandle = args => ValueTask.FromResult(IsTransientExcept503(args.Outcome));
    }

    private static bool IsTransientExcept503(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException or TimeoutRejectedException } => true,
        { Result: { } r } => r.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
                             or HttpStatusCode.RequestTimeout,
        _ => false,
    };
}
