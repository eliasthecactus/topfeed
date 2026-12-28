using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sources.VCenter;

/// <summary>
/// VMware vCenter via vSphere Automation REST (7.0 U2+). Hosts per cluster and VMs per host are listed with filter
/// queries, which also avoids the 4'000 item limit of the unfiltered VM list.
/// </summary>
public sealed class VCenterAdapter(IHttpClientFactory httpFactory, ILogger<VCenterAdapter> logger) : ISourceAdapter
{
    public IntegrationType Type => IntegrationType.VCenter;
    public IReadOnlyList<SettingDescriptor> Settings => VCenterSettings.Descriptors;

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var s = VCenterSettings.From(config);
        var http = Client(s);
        var integrationId = config.IntegrationIdOrKind();
        var now = DateTimeOffset.UtcNow;
        var warnings = new ConcurrentBag<string>();
        var complete = true;

        await using var api = await VCenterRestClient.LoginAsync(http, s.BaseUri, s.User, s.Password, ct).ConfigureAwait(false);

        var clusters = await api.ListAsync("api/vcenter/cluster", ct).ConfigureAwait(false);
        var hosts = await api.ListAsync("api/vcenter/host", ct).ConfigureAwait(false);
        var hostCluster = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cluster in clusters)
        {
            var id = cluster.Str("cluster");
            if (id is null) continue;
            foreach (var h in await api.ListAsync($"api/vcenter/host?clusters={Uri.EscapeDataString(id)}", ct).ConfigureAwait(false))
            {
                if (h.Str("host") is { } moref) hostCluster[moref] = cluster.Str("name") ?? id;
            }
        }

        IReadOnlyDictionary<string, HostHardware> hardware = new Dictionary<string, HostHardware>();
        if (s.HostHardwareViaSoap)
        {
            try
            {
                var morefs = hosts.Select(h => h.Str("host")).OfType<string>().ToList();
                hardware = await VCenterSoapHardware.FetchAsync(http, s.BaseUri, s.User, s.Password, morefs, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Missing host hardware does not hide records, so the result stays complete.
                warnings.Add("ESXi hardware via SOAP failed: " + SafeError.Describe(ex));
                logger.LogWarning("vCenter {Integration}: SOAP host hardware failed: {Error}", config.Name, SafeError.Describe(ex));
            }
        }

        var records = new ConcurrentBag<SourceRecord>();
        var hostRefs = new List<VCenterHostRef>();
        foreach (var h in hosts)
        {
            var moref = h.Str("host");
            if (moref is null) continue;
            var cluster = hostCluster.GetValueOrDefault(moref);
            records.Add(VCenterMapper.Host(integrationId, h, cluster, hardware.GetValueOrDefault(moref), now));
            hostRefs.Add(new VCenterHostRef(moref, h.Str("name") ?? moref, cluster));
        }

        var vms = new List<(string Vm, VCenterHostRef Host)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in hostRefs)
        {
            foreach (var vm in await api.ListAsync($"api/vcenter/vm?hosts={Uri.EscapeDataString(host.MoRef)}", ct).ConfigureAwait(false))
            {
                var id = vm.Str("vm");
                if (id is null || !seen.Add(id)) continue;
                if (s.ExcludeVmName is { } rx && vm.Str("name") is { } n && TopFeed.Core.Normalization.SafeRegex.IsMatch(rx, n)) continue;
                vms.Add((id, host));
            }
        }

        // Null: switched off. A virtual machine that is not in it could not be read, and its stored notes stay.
        IReadOnlyDictionary<string, string?>? notes = null;
        if (s.IncludeNotes)
        {
            try
            {
                notes = await VCenterSoapHardware.NotesAsync(http, s.BaseUri, s.User, s.Password, vms.Select(v => v.Vm).ToList(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                notes = new Dictionary<string, string?>();
                warnings.Add("The notes of the virtual machines could not be read: " + SafeError.Describe(ex));
                logger.LogWarning("vCenter {Integration}: the notes of the virtual machines could not be read: {Error}", config.Name, SafeError.Describe(ex));
            }
        }

        var networkNames = await NetworkNamesAsync(api, ct).ConfigureAwait(false);
        var failed = 0;
        await Parallel.ForEachAsync(vms, new ParallelOptions { MaxDegreeOfParallelism = s.Parallelism, CancellationToken = ct }, async (item, token) =>
        {
            try
            {
                var record = await FetchVmAsync(api, integrationId, item.Vm, item.Host, networkNames, now, token).ConfigureAwait(false);
                if (record is not null) records.Add(notes is null ? record : VCenterMapper.WithNotes(record, notes.TryGetValue(item.Vm, out var text), text));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                warnings.Add($"VM {item.Vm}: {SafeError.Describe(ex)}");
            }
        }).ConfigureAwait(false);

        if (failed > 0)
        {
            complete = false;
            logger.LogWarning("vCenter {Integration}: {Failed} of {Total} VMs could not be read; result marked incomplete", config.Name, failed, vms.Count);
        }
        logger.LogInformation("vCenter {Integration}: {Hosts} hosts, {Records} records", config.Name, hostRefs.Count, records.Count);
        return new SourceFetchResult(records.ToList(), complete, warnings.ToList());
    }

    private async Task<SourceRecord?> FetchVmAsync(VCenterRestClient api, string integrationId, string vm, VCenterHostRef host,
        IReadOnlyDictionary<string, string> networkNames, DateTimeOffset now, CancellationToken ct)
    {
        var path = $"api/vcenter/vm/{Uri.EscapeDataString(vm)}";
        // 404: VM deleted between list and detail call; it is gone, not a failure.
        var info = await api.GetAsync(path, ct, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (info is null || VCenterMapper.IsTemplate(info.Value)) return null;
        JsonElement? guest = null, fileSystems = null, interfaces = null, routes = null;
        if (string.Equals(info.Value.Str("power_state"), "POWERED_ON", StringComparison.OrdinalIgnoreCase))
        {
            // Without running VMware Tools the endpoint answers 503 (or 404 on some builds).
            guest = await api.GetAsync(path + "/guest/identity", ct, HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound).ConfigureAwait(false);
            if (guest is not null)
            {
                fileSystems = await ExtraAsync("/guest/local-filesystem").ConfigureAwait(false);
                interfaces = await ExtraAsync("/guest/networking/interfaces").ConfigureAwait(false);
                if (interfaces is not null) routes = await ExtraAsync("/guest/networking/routes").ConfigureAwait(false);
            }
        }
        return VCenterMapper.Vm(integrationId, info.Value, guest, fileSystems, host, now, new VCenterGuestNetwork(interfaces, routes), networkNames);

        // Also from VMware Tools, but extras: a VM is not skipped because they cannot be read.
        async Task<JsonElement?> ExtraAsync(string what)
        {
            try { return await api.GetAsync(path + what, ct, HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug("vCenter: {What} of {Vm} could not be read: {Error}", what, vm, SafeError.Describe(ex));
                return null;
            }
        }
    }

    /// <summary>The names of the networks by ID. Empty when they cannot be read: the adapters then come without the name of a distributed port group.</summary>
    private async Task<IReadOnlyDictionary<string, string>> NetworkNamesAsync(VCenterRestClient api, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var n in await api.ListAsync("api/vcenter/network", ct).ConfigureAwait(false))
                if (n.Str("network") is { } id && n.Str("name") is { } name) names[id] = name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("vCenter: the names of the networks could not be read: {Error}", SafeError.Describe(ex));
        }
        return names;
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            var s = VCenterSettings.From(config);
            await using var api = await VCenterRestClient.LoginAsync(Client(s), s.BaseUri, s.User, s.Password, ct).ConfigureAwait(false);
            var hosts = await api.ListAsync("api/vcenter/host", ct).ConfigureAwait(false);
            return new ConnectionTestResult(true, $"Connected, {hosts.Count} ESXi hosts visible.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, "vCenter: " + SafeError.Describe(ex));
        }
    }

    private HttpClient Client(VCenterSettings s) =>
        httpFactory.CreateClient(s.ValidateCertificate ? SourceHttpClients.VCenter : SourceHttpClients.VCenterInsecure);
}
