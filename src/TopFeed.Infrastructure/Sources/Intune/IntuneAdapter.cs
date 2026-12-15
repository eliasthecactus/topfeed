using System.Net;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>Microsoft Intune via Graph v1.0: full <c>managedDevices</c> list with paging (no delta exists in v1.0).</summary>
public sealed class IntuneAdapter(IHttpClientFactory httpFactory, IGraphCredentialFactory credentials, ILogger<IntuneAdapter> logger) : ISourceAdapter
{
    public IntegrationType Type => IntegrationType.Intune;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("tenantId", "Tenant ID"),
        new("clientId", "App registration (client) ID"),
        new("certificatePath", "Client certificate file (PFX/PEM)", Required: false, Help: "Preferred over a client secret."),
        new("certificateThumbprint", "Client certificate thumbprint (certificate store)", Required: false),
        new("certificatePassword", "Certificate password", IsSecret: true, Required: false),
        new("clientSecret", "Client secret", IsSecret: true, Required: false),
        new("includeSoftware", "Import discovered apps (reports export AppInvRawData)", Required: false, Placeholder: "false"),
        new("softwareReportTimeoutMinutes", "Report export timeout (minutes)", Required: false, Placeholder: "15"),
        new("includeNotes", "Import device notes as description", Required: false,
            Help: "Notes from the device's properties in Intune. They win over the description in Active Directory. Graph returns them one device at a time, so the sync takes longer (about 50 more calls per 1'000 devices).",
            Options: [new("false", "Off"), new("true", "On")]),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var graph = new GraphClient(httpFactory.CreateClient(SourceHttpClients.Graph), credentials.Create(config));
        var integrationId = config.IntegrationIdOrKind();
        var warnings = new List<string>();

        var (devices, truncated) = await ListDevicesAsync(graph, warnings, MaxPages, ct).ConfigureAwait(false);
        if (truncated)
        {
            warnings.Add($"Stopped after {MaxPages} pages of managedDevices: the device list is not complete.");
            logger.LogWarning("Intune {Integration}: stopped after {Pages} pages; result marked incomplete", config.Name, MaxPages);
        }
        var records = devices.Select(d => IntuneMapper.Map(integrationId, d)).OfType<SourceRecord>().ToList();

        if (config.Flag("includeSoftware", false))
        {
            try
            {
                var timeout = TimeSpan.FromMinutes(config.Int("softwareReportTimeoutMinutes", 15));
                var software = await IntuneSoftwareReport.FetchAsync(graph, timeout, ct).ConfigureAwait(false);
                // Devices absent from the report get no software report at all (not an empty "complete" one).
                records = records.Select(r => software.TryGetValue(r.RecordId, out var items) ? r with { Software = new SoftwareReport(items, IsComplete: true) } : r).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                warnings.Add("Software report failed: " + SafeError.Describe(ex));
                logger.LogWarning("Intune {Integration}: software report failed: {Error}", config.Name, SafeError.Describe(ex));
            }
        }

        if (config.Flag("includeNotes", false))
        {
            // Personal devices are never linked: their notes are not read.
            var ids = records.Where(r => r.Ownership != Ownership.Personal).Select(r => r.RecordId).ToList();
            var notes = await IntuneNotes.FetchAsync(graph, ids, ct).ConfigureAwait(false);
            records = records.Select(r => IntuneMapper.WithNotes(r, notes)).ToList();
            if (notes.Error is not null)
            {
                warnings.Add($"Notes of {notes.Unread.Count} devices could not be read ({notes.Error}); their last known notes are kept.");
                logger.LogWarning("Intune {Integration}: notes of {Count} devices not read: {Error}", config.Name, notes.Unread.Count, notes.Error);
            }
        }

        logger.LogInformation("Intune {Integration}: {Count} managed devices", config.Name, records.Count);
        return new SourceFetchResult(records, !truncated, warnings);
    }

    /// <summary>Pages through <c>@odata.nextLink</c>. Any page failure throws and the page cap is reported, so no partial list is ever returned as complete.</summary>
    /// <summary>Upper bound of pages read in one run (guards against an endless list).</summary>
    internal int MaxPages { get; init; } = 10_000;

    private static async Task<(List<JsonElement> Devices, bool Truncated)> ListDevicesAsync(GraphClient graph, List<string> warnings, int maxPages, CancellationToken ct)
    {
        JsonElement page;
        try
        {
            page = await graph.GetAsync(DevicesUri(IntuneMapper.SelectCore.Concat(IntuneMapper.SelectOptional)), ct).ConfigureAwait(false);
        }
        catch (SourceApiException ex) when (ex.Status == HttpStatusCode.BadRequest)
        {
            // Test each optional property on its own and keep the ones Graph accepts: one unsupported property must not
            // also drop the others (managementState carries the retire and wipe signals).
            var accepted = new List<string>();
            foreach (var property in IntuneMapper.SelectOptional)
            {
                try
                {
                    await graph.GetAsync(new Uri(GraphClient.BaseUri, $"deviceManagement/managedDevices?$select=id,{property}&$top=1"), ct).ConfigureAwait(false);
                    accepted.Add(property);
                }
                catch (SourceApiException probe) when (probe.Status == HttpStatusCode.BadRequest) { }
            }
            var rejected = IntuneMapper.SelectOptional.Except(accepted).ToList();
            if (rejected.Count > 0) warnings.Add($"Graph does not support {string.Join(", ", rejected)}; fetched without {(rejected.Count == 1 ? "it" : "them")}.");
            page = await graph.GetAsync(DevicesUri(IntuneMapper.SelectCore.Concat(accepted)), ct).ConfigureAwait(false);
        }

        var all = new List<JsonElement>();
        var seenLinks = new HashSet<string>(StringComparer.Ordinal);
        for (var pages = 1; ; pages++)
        {
            all.AddRange(page.Array("value"));
            var next = page.Str("@odata.nextLink");
            if (next is null) break;
            // More pages exist but the cap is reached: the caller reports the list as incomplete.
            if (pages >= maxPages) return (all, true);
            if (!seenLinks.Add(next)) throw new SourceApiException("Graph pagination returned a repeating @odata.nextLink.");
            if (!Uri.TryCreate(next, UriKind.Absolute, out var nextUri)
                || nextUri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(nextUri.Host, GraphClient.BaseUri.Host, StringComparison.OrdinalIgnoreCase))
                throw new SourceApiException("Graph @odata.nextLink points outside graph.microsoft.com over HTTPS.");
            page = await graph.GetAsync(nextUri, ct).ConfigureAwait(false);
        }
        return (all, false);
    }

    private static Uri DevicesUri(IEnumerable<string> select) =>
        new(GraphClient.BaseUri, "deviceManagement/managedDevices?$select=" + string.Join(',', select));

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var graph = new GraphClient(httpFactory.CreateClient(SourceHttpClients.Graph), credentials.Create(config));
            await graph.GetAsync(new Uri(GraphClient.BaseUri, "deviceManagement/managedDevices?$select=id&$top=1"), ct).ConfigureAwait(false);
            return new ConnectionTestResult(true, "Connected to Microsoft Graph, managedDevices readable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var msg = ex is Azure.Identity.AuthenticationFailedException ? "authentication failed (check tenant, client ID and credential)" : SafeError.Describe(ex);
            return new ConnectionTestResult(false, "Intune: " + msg);
        }
    }
}
