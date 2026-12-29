namespace TopFeed.Infrastructure.Sources.Common;

/// <summary>Names of the HttpClients registered by <see cref="SourcesServiceCollectionExtensions.AddTopFeedSources"/>.</summary>
public static class SourceHttpClients
{
    public const string VCenter = "sources.vcenter";
    /// <summary>vCenter with certificate validation disabled (only when the integration sets validateCertificate=false).</summary>
    public const string VCenterInsecure = "sources.vcenter.insecure";
    public const string Graph = "sources.graph";
    public const string Azure = "sources.azure";
    public const string CrowdStrike = "sources.crowdstrike";
    public const string Splashtop = "sources.splashtop";
    public const string SentinelOne = "sources.sentinelone";
    public const string TenableOt = "sources.tenableot";
    public const string Lenovo = "sources.lenovo";
}
