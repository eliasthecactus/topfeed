using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Matching;

/// <summary>Stable cross-source identity anchors. Entra device ID and AD objectGUID share one namespace (hybrid join).</summary>
public enum AnchorType
{
    DirectoryId,
    IntuneDeviceId,
    FalconAid,
    SplashtopId,
    VCenterInstanceUuid,
    AgentId,
    SmbiosUuid,
    SentinelOneId,
}

/// <summary>Attributes of a device used for hostname corroboration.</summary>
public sealed record DeviceAttributes
{
    public string? Manufacturer { get; init; }
    public string? ModelFamily { get; init; }
    /// <summary>Lenovo's number for the configuration (<see cref="Normalization.LenovoModels"/>). Without a known name it is the <see cref="ModelFamily"/> too.</summary>
    public string? ModelNumber { get; init; }
    public OsFamily OsFamily { get; init; }
    public string? OsBuild { get; init; }
    public string? Domain { get; init; }
    public string? OuPath { get; init; }
    public string? PrimaryUser { get; init; }
    public string? LastLoggedOnUser { get; init; }
    public long? RamMb { get; init; }
    public long? DiskTotalGb { get; init; }
    public string? Cpu { get; init; }
    public IReadOnlyList<(string Ip, DateTimeOffset SeenAt)> RecentIps { get; init; } = [];
    /// <summary>Usable MAC addresses the sources of the device report, also unclassified ones that may not seed the MAC index.</summary>
    public IReadOnlyList<string> Macs { get; init; } = [];
    public bool IsSharedDevice { get; init; }
}

/// <summary>A device as seen by the matcher: TOPdesk asset plus identifiers aggregated from all linked records.</summary>
public sealed record DeviceSnapshot
{
    public required Guid DeviceId { get; init; }
    public string? TopdeskName { get; init; }
    public bool IsActive { get; init; } = true;
    public bool IgnoreDynamicSync { get; init; }
    public DeviceClass Class { get; init; }
    public IReadOnlyList<(string? Manufacturer, string Serial)> Serials { get; init; } = [];
    public IReadOnlyList<(AnchorType Type, string Value)> Anchors { get; init; } = [];
    public IReadOnlyList<string> Hostnames { get; init; } = [];
    public DeviceAttributes Attributes { get; init; } = new();
    /// <summary>Last activity from a strong source (identity anchor, serial or MAC linked).</summary>
    public DateTimeOffset? LastStrongSeen { get; init; }
}

/// <summary>Index entry for a MAC that was seeded by a classifying source (push agent onboard adapter, network interface of a vCenter or Azure VM).</summary>
public sealed record MacIndexEntry(string Mac, IReadOnlySet<Guid> DeviceIds, DateTimeOffset FirstSeen, bool IsShared = false);

/// <summary>Immutable lookup structure built once per matching run.</summary>
public sealed class MatchIndex
{
    private readonly Dictionary<Guid, DeviceSnapshot> _devices = new();
    private readonly Dictionary<string, List<DeviceSnapshot>> _bySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<(AnchorType, string), List<DeviceSnapshot>> _byAnchor = new();
    private readonly Dictionary<string, List<DeviceSnapshot>> _byHostKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MacIndexEntry> _macs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _modelCounts = new(StringComparer.Ordinal);

    public MatchIndex(IEnumerable<DeviceSnapshot> devices, IEnumerable<MacIndexEntry>? macs = null)
    {
        foreach (var d in devices)
        {
            _devices[d.DeviceId] = d;
            foreach (var (_, serial) in d.Serials) Add(_bySerial, serial, d);
            foreach (var (type, value) in d.Anchors)
            {
                if (type == AnchorType.SmbiosUuid)
                {
                    foreach (var v in UuidNormalizer.Variants(value)) Add(_byAnchor, (type, v), d);
                }
                else
                {
                    Add(_byAnchor, (type, value.ToLowerInvariant()), d);
                }
            }
            foreach (var h in d.Hostnames) Add(_byHostKey, HostnameNormalizer.LookupKey(h), d);
            if (d.Attributes.ModelFamily is { } m) _modelCounts[m] = _modelCounts.GetValueOrDefault(m) + 1;
        }
        foreach (var e in macs ?? []) _macs[e.Mac] = e;
    }

    public int DeviceCount => _devices.Count;
    public DeviceSnapshot? Get(Guid id) => _devices.GetValueOrDefault(id);

    public IReadOnlyList<DeviceSnapshot> BySerial(string serial) => _bySerial.GetValueOrDefault(serial) ?? [];

    public IReadOnlyList<DeviceSnapshot> ByAnchor(AnchorType type, string value)
    {
        if (type == AnchorType.SmbiosUuid)
        {
            return UuidNormalizer.Variants(value)
                .SelectMany(v => _byAnchor.GetValueOrDefault((type, v)) ?? [])
                .DistinctBy(d => d.DeviceId).ToList();
        }
        return _byAnchor.GetValueOrDefault((type, value.ToLowerInvariant())) ?? [];
    }

    public IReadOnlyList<DeviceSnapshot> ByHostname(string normalizedHostname) =>
        (_byHostKey.GetValueOrDefault(HostnameNormalizer.LookupKey(normalizedHostname)) ?? [])
            .Where(d => d.Hostnames.Any(h => HostnameNormalizer.AreEquivalent(h, normalizedHostname)))
            .DistinctBy(d => d.DeviceId).ToList();

    public MacIndexEntry? Mac(string normalizedMac) => _macs.GetValueOrDefault(normalizedMac);

    /// <summary>Share of devices with this model family (0..1).</summary>
    public double ModelShare(string modelFamily) =>
        _devices.Count == 0 ? 0 : (double)_modelCounts.GetValueOrDefault(modelFamily) / _devices.Count;

    private static void Add<TKey>(Dictionary<TKey, List<DeviceSnapshot>> dict, TKey key, DeviceSnapshot d) where TKey : notnull
    {
        if (!dict.TryGetValue(key, out var list)) dict[key] = list = [];
        if (!list.Any(x => x.DeviceId == d.DeviceId)) list.Add(d);
    }
}
