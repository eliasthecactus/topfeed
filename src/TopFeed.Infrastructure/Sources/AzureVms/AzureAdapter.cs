using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.Intune;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.AzureVms;

/// <summary>Microsoft Azure: virtual machines of the readable subscriptions, through Azure Resource Graph.</summary>
public sealed class AzureAdapter(IHttpClientFactory httpFactory, IGraphCredentialFactory credentials, ILogger<AzureAdapter> logger) : ISourceAdapter
{
    public IntegrationType Type => IntegrationType.Azure;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("tenantId", "Tenant ID"),
        new("clientId", "App registration (client) ID"),
        new("certificatePath", "Client certificate file (PFX/PEM)", Required: false, Help: "Preferred over a client secret."),
        new("certificateThumbprint", "Client certificate thumbprint (certificate store)", Required: false),
        new("certificatePassword", "Certificate password", IsSecret: true, Required: false),
        new("clientSecret", "Client secret", IsSecret: true, Required: false),
        new("subscriptions", "Subscriptions", Required: false, Placeholder: "All the app can read",
            Help: "IDs or names, separated by commas. Listed subscriptions also protect their VMs: when one cannot be read any more, its VMs are kept instead of being taken for deleted."),
        new("excludeTag", "Leave out VMs with this tag", Required: false, Placeholder: "Vendor=Databricks",
            Help: "A tag name, or name=value. For machines that a service creates and deletes by itself."),
        new("includeScaleSets", "Import VMs of scale sets", Required: false,
            Help: "VMs of scale sets with flexible orchestration come and go with the load. Those with uniform orchestration (for example AKS nodes) are never read.",
            Options: [new("false", "Off"), new("true", "On")]),
    ];

    private AzureResourceGraph Client(IntegrationConfig config) =>
        new(new GraphClient(httpFactory.CreateClient(SourceHttpClients.Azure), credentials.Create(config), AzureResourceGraph.Scope, "Azure"));

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var azure = Client(config);
        var warnings = new List<string>();
        var (subscriptions, missing) = Choose(await azure.SubscriptionsAsync(ct).ConfigureAwait(false), config.Setting("subscriptions"));
        if (subscriptions.Count == 0) throw new InvalidOperationException(NoSubscription(missing));
        if (missing.Count > 0) warnings.Add($"Subscriptions not readable: {string.Join(", ", missing)}. Their VMs are kept as they were.");

        var ids = subscriptions.Select(s => s.Id).ToList();
        var (vms, vmsComplete) = await azure.QueryAsync(AzureVmMapper.VmQuery, ids, ct).ConfigureAwait(false);
        var (nics, nicsComplete) = await azure.QueryAsync(AzureVmMapper.NicQuery, ids, ct).ConfigureAwait(false);
        if (!vmsComplete) warnings.Add("Azure Resource Graph cut the list of virtual machines off: it is not complete.");

        if (!nicsComplete) warnings.Add("Azure Resource Graph cut the list of network interfaces off: some VMs have no IP and MAC address.");

        // The disks are an extra: the VMs are read without them, and keep those they had.
        ILookup<string, System.Text.Json.JsonElement>? disksByVm = null;
        try
        {
            var (disks, disksComplete) = await azure.QueryAsync(AzureVmMapper.DiskQuery, ids, ct).ConfigureAwait(false);
            if (disksComplete) disksByVm = disks.ToLookup(d => d.Str("vm") ?? "", StringComparer.OrdinalIgnoreCase);
            else warnings.Add("Azure Resource Graph cut the list of disks off: the drives of the VMs are kept as they were.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            warnings.Add($"The disks could not be read ({SafeError.Describe(ex)}): the drives of the VMs are kept as they were.");
        }

        var names = subscriptions.ToDictionary(s => s.Id, s => s.Name, StringComparer.OrdinalIgnoreCase);
        var nicsByVm = nics.ToLookup(n => n.Str("vm") ?? "", StringComparer.OrdinalIgnoreCase);
        var includeScaleSets = config.Flag("includeScaleSets", false);
        var excludeTag = config.Setting("excludeTag");
        var now = DateTimeOffset.UtcNow;
        var records = vms
            .Where(v => includeScaleSets || v.Str("scaleSet") is null)
            .Where(v => excludeTag is null || !AzureVmMapper.HasTag(v, excludeTag))
            .Select(v => AzureVmMapper.Vm(config.IntegrationIdOrKind(), v, nicsByVm[v.Str("id") ?? "-"].ToList(), disksByVm?[v.Str("id") ?? "-"].ToList(),
                names.GetValueOrDefault(v.Str("subscriptionId") ?? ""), now))
            .OfType<SourceRecord>().ToList();

        logger.LogInformation("Azure {Integration}: {Count} virtual machines in {Subscriptions} subscriptions", config.Name, records.Count, subscriptions.Count);
        return new SourceFetchResult(records, vmsComplete && missing.Count == 0, warnings);
    }

    /// <summary>The subscriptions to read, and the listed ones that the app cannot read.</summary>
    internal static (IReadOnlyList<AzureSubscription> Chosen, IReadOnlyList<string> Missing) Choose(IReadOnlyList<AzureSubscription> readable, string? setting)
    {
        var wanted = (setting ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0) return (readable.DistinctBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList(), []);
        bool Is(AzureSubscription s, string w) => string.Equals(s.Id, w, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Name, w, StringComparison.OrdinalIgnoreCase);
        return (readable.Where(s => wanted.Any(w => Is(s, w))).DistinctBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToList(),
            wanted.Where(w => !readable.Any(s => Is(s, w))).ToList());
    }

    private static string NoSubscription(IReadOnlyList<string> missing) => missing.Count == 0
        ? "The app can read no subscription. Give it the role Reader on the subscriptions or on a management group (a new role can take some minutes)."
        : $"The app can read none of the listed subscriptions ({string.Join(", ", missing)}). Check the names and that it has the role Reader on them.";

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var azure = Client(config);
            var (subscriptions, missing) = Choose(await azure.SubscriptionsAsync(ct).ConfigureAwait(false), config.Setting("subscriptions"));
            if (subscriptions.Count == 0) return new ConnectionTestResult(false, "Azure: signed in. " + NoSubscription(missing));
            var (rows, _) = await azure.QueryAsync("resources | where type =~ 'microsoft.compute/virtualmachines' | summarize vms = count()",
                subscriptions.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);
            var text = $"{subscriptions.Count} subscription{(subscriptions.Count == 1 ? "" : "s")} readable, {rows.Sum(r => r.Long("vms") ?? 0)} virtual machines.";
            return missing.Count == 0
                ? new ConnectionTestResult(true, "Connected to Azure: " + text)
                : new ConnectionTestResult(false, $"Azure: {text} Not readable: {string.Join(", ", missing)}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var msg = ex is global::Azure.Identity.AuthenticationFailedException ? "authentication failed (check tenant, client ID and credential)" : SafeError.Describe(ex);
            return new ConnectionTestResult(false, "Azure: " + msg);
        }
    }
}
