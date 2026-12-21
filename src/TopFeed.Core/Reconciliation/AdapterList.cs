using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Reconciliation;

/// <summary>A network adapter as one record reports it.</summary>
public sealed record ReportedAdapter(NetworkAdapter Adapter, SourceKind Source, DateTimeOffset? LastSeen);

/// <summary>One network adapter of a device with what its sources know about it. <see cref="Sources"/>: the best one first.</summary>
public sealed record MergedAdapter(NetworkAdapter Adapter, IReadOnlyList<SourceKind> Sources);

/// <summary>
/// Puts together what the sources of a device report about its network adapters: one entry per MAC address. Each value
/// comes from one source, the best that has it, and is never mixed: the addresses of two sources can be of different days.
/// </summary>
public static class AdapterList
{
    /// <summary>A record this much older than the newest one of the device only fills what no other source knows.</summary>
    public static readonly TimeSpan Outdated = TimeSpan.FromDays(7);

    /// <summary>MAC address prefixes given to virtual adapters only (VMware, Hyper-V, VirtualBox, KVM and so on).</summary>
    private static bool IsVirtualMac(string mac) => MacAddressNormalizer.DefaultOuiBlocklist.Contains(mac.Replace(":", "")[..6]);

    // A fixed order, so that the values do not jump between two sources with every sync.
    private static int Rank(SourceKind source) => source switch
    {
        SourceKind.PushAgent => 0,
        SourceKind.VCenter => 1,
        SourceKind.Azure => 2,
        SourceKind.CrowdStrike => 3,
        SourceKind.SentinelOne => 4,
        SourceKind.Splashtop => 5,
        SourceKind.Intune => 6,
        SourceKind.TenableOt => 7,
        _ => 8,
    };

    public static IReadOnlyList<MergedAdapter> Merge(IEnumerable<ReportedAdapter> reported)
    {
        var all = reported.Select(r => (Mac: MacAddressNormalizer.Normalize(r.Adapter.Mac), Report: r)).Where(x => x.Mac is not null).ToList();
        var newest = all.Max(x => x.Report.LastSeen);
        return all
            .OrderBy(x => x.Report.LastSeen is { } at && at >= newest - Outdated ? 0 : 1)
            .ThenBy(x => Rank(x.Report.Source)).ThenByDescending(x => x.Report.LastSeen)
            .GroupBy(x => x.Mac!, StringComparer.Ordinal)
            .Select(g =>
            {
                var adapters = g.Select(x => x.Report.Adapter).ToList();
                var kind = adapters.FirstOrDefault(a => a.Type != AdapterType.Unknown)
                           ?? (IsVirtualMac(g.Key) ? new NetworkAdapter(g.Key, AdapterType.Virtual, BusType.Virtual, IsPhysical: false) : adapters[0]);
                return new MergedAdapter(
                    new NetworkAdapter(g.Key, kind.Type, kind.Bus, kind.IsPhysical,
                        adapters.Select(a => a.Description?.Trim()).FirstOrDefault(d => !string.IsNullOrEmpty(d)),
                        List(a => a.IpAddresses), List(a => a.Gateways), List(a => a.DnsServers),
                        adapters.Select(a => a.Dhcp).FirstOrDefault(d => d is not null),
                        adapters.Select(a => a.Network?.Trim()).FirstOrDefault(n => !string.IsNullOrEmpty(n))),
                    g.Select(x => x.Report.Source).Distinct().ToList());

                IReadOnlyList<string>? List(Func<NetworkAdapter, IReadOnlyList<string>?> values) => adapters
                    .Select(a => values(a)?.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                    .FirstOrDefault(v => v is { Count: > 0 });
            })
            // Physical adapters first, then by address.
            .OrderBy(m => m.Adapter.Type == AdapterType.Virtual || m.Adapter.IsPhysical == false ? 1 : 0)
            .ThenBy(m => m.Adapter.Mac, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The adapters with the addresses read before, for a source that could not read them this time (a virtual machine
    /// that is off, say). A value that was read counts.
    /// </summary>
    public static IReadOnlyList<NetworkAdapter> KeepDetails(IReadOnlyList<NetworkAdapter> read, IReadOnlyList<NetworkAdapter> before) =>
        read.Select(a => before.FirstOrDefault(b => MacAddressNormalizer.Normalize(b.Mac) == MacAddressNormalizer.Normalize(a.Mac)) is { } b
            ? a with { IpAddresses = a.IpAddresses ?? b.IpAddresses, Gateways = a.Gateways ?? b.Gateways, DnsServers = a.DnsServers ?? b.DnsServers, Dhcp = a.Dhcp ?? b.Dhcp }
            : a).ToList();
}
