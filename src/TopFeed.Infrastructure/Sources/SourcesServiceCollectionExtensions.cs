using System.Net;
using TopFeed.Infrastructure.Integrations;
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
        services.AddHttpClient(SourceHttpClients.VCenter)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false })
            .AddStandardResilienceHandler(o => ConfigureVCenter(o));
        services.AddHttpClient(SourceHttpClients.VCenterInsecure)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                // Only used when an administrator explicitly sets validateCertificate=false.
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            })
            .AddStandardResilienceHandler(o => ConfigureVCenter(o));

        // Graph: report ZIP downloads can be large, so attempts get more time than the default 10 s.
        services.AddHttpClient(SourceHttpClients.Graph).AddStandardResilienceHandler(o => ConfigureLong(o));
        services.AddHttpClient(SourceHttpClients.CrowdStrike).AddStandardResilienceHandler(o => ConfigureLong(o));
        services.AddHttpClient(SourceHttpClients.Splashtop).AddStandardResilienceHandler();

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

    private static void ConfigureLong(HttpStandardResilienceOptions o)
    {
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(100);
        o.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(5);
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(200);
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
