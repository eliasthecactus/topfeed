using System.Globalization;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Matching;

/// <summary>Normalized identifiers and attributes extracted from a <see cref="SourceRecord"/> for matching.</summary>
public sealed record RecordFacts
{
    public required SourceRecord Record { get; init; }
    public string? Serial { get; init; }
    public string? Manufacturer { get; init; }
    public string? Hostname { get; init; }
    public IReadOnlyList<(AnchorType Type, string Value)> Anchors { get; init; } = [];
    public IReadOnlyList<string> CandidateMacs { get; init; } = [];
    /// <summary>
    /// <see cref="CandidateMacs"/> and the addresses with the prefix of a virtualization vendor. Those repeat across
    /// machines, so they count only against an address that a device is known to own (a VM's, from vCenter).
    /// </summary>
    public IReadOnlyList<string> ReportedMacs { get; init; } = [];
    public DeviceAttributes Attributes { get; init; } = new();
    public bool IsMobile { get; init; }
    public bool IsVdiNonPersistent { get; init; }

    /// <summary>
    /// The family a source names ("Windows", "Mac" from CrowdStrike), else the one of the OS name. A number or "Unknown"
    /// names none: a wrong family vetoes a match by name.
    /// </summary>
    public static OsFamily OsFamilyOf(string? familyRaw, string? osName)
    {
        var raw = familyRaw?.Trim();
        if (!string.IsNullOrEmpty(raw) && !raw.All(char.IsAsciiDigit) && Enum.TryParse<OsFamily>(raw, true, out var named)
            && Enum.IsDefined(named) && named != OsFamily.Unknown) return named;
        if (OsNormalizer.Family(raw) is var fromRaw and not (OsFamily.Unknown or OsFamily.Other)) return fromRaw;
        return OsNormalizer.Family(osName ?? raw);
    }

    public static RecordFacts From(SourceRecord r, MatchSettings settings)
    {
        var manufacturer = ManufacturerNormalizer.Normalize(r.Ids.Manufacturer ?? r.Field(FieldKeys.Manufacturer));
        var serial = SerialNormalizer.Normalize(r.Ids.Serial ?? r.Field(FieldKeys.Serial), settings.SerialBlocklist);
        // IMEI counts as serial-class identifier for mobiles when there is no serial.
        serial ??= r.Ids.Imeis.Select(i => SerialNormalizer.Normalize(i, settings.SerialBlocklist)).FirstOrDefault(i => i is not null);

        var anchors = new List<(AnchorType, string)>();
        void AddId(AnchorType t, string? v)
        {
            var n = t == AnchorType.SmbiosUuid ? UuidNormalizer.Normalize(v) : UuidNormalizer.NormalizeId(v);
            if (n is not null && !anchors.Contains((t, n))) anchors.Add((t, n));
        }
        AddId(AnchorType.DirectoryId, r.Ids.EntraDeviceId);
        AddId(AnchorType.DirectoryId, r.Ids.AdObjectGuid);
        AddId(AnchorType.IntuneDeviceId, r.Ids.IntuneDeviceId);
        AddId(AnchorType.FalconAid, r.Ids.FalconAid);
        AddId(AnchorType.SplashtopId, r.Ids.SplashtopId);
        AddId(AnchorType.VCenterInstanceUuid, r.Ids.VCenterVmInstanceUuid);
        AddId(AnchorType.AgentId, r.Ids.AgentId);
        AddId(AnchorType.SmbiosUuid, r.Ids.SmbiosUuid);
        // The record's own ID is an anchor of its source type.
        switch (r.Source)
        {
            case SourceKind.ActiveDirectory: AddId(AnchorType.DirectoryId, r.RecordId); break;
            case SourceKind.Intune: AddId(AnchorType.IntuneDeviceId, r.RecordId); break;
            case SourceKind.CrowdStrike: AddId(AnchorType.FalconAid, r.RecordId); break;
            case SourceKind.SentinelOne: AddId(AnchorType.SentinelOneId, r.RecordId); break;
            case SourceKind.Splashtop: AddId(AnchorType.SplashtopId, r.RecordId); break;
            case SourceKind.VCenter when r.ParentRecordId is not null:
                // VM records: RecordId is the instance UUID. ESXi host records use their MoRef, which is no anchor.
                AddId(AnchorType.VCenterInstanceUuid, r.RecordId);
                break;
            case SourceKind.PushAgent: AddId(AnchorType.AgentId, r.RecordId); break;
        }

        var checkedMacs = r.Adapters.Select(a => (a.Mac, Reject: MacAddressNormalizer.CheckRecordSide(a, r.Source, settings.MacOuiBlocklist))).ToList();
        List<string> Macs(params MacRejectReason[] allowed) =>
            checkedMacs.Where(m => allowed.Contains(m.Reject)).Select(m => MacAddressNormalizer.Normalize(m.Mac)!).Distinct().ToList();
        var macs = Macs(MacRejectReason.None);

        var osName = r.Field(FieldKeys.OsName);
        var osFamilyRaw = r.Field(FieldKeys.OsFamily);
        var osFamily = OsFamilyOf(osFamilyRaw, osName);
        var deviceType = r.Field(FieldKeys.DeviceType)?.ToLowerInvariant();

        // An address counts as "recent" only with a time: without one, two records that never reported a last-seen
        // date would look as if they had the address at the same moment.
        var ips = r.LastSeen is not { } seenAt ? [] : r.Adapters.SelectMany(a => a.IpAddresses ?? []).Append(r.Field(FieldKeys.IpAddress))
            .Concat(r.Field(FieldKeys.PrivateIpAddresses)?.Split(',', StringSplitOptions.TrimEntries) ?? [])
            .Where(ip => !string.IsNullOrWhiteSpace(ip)).Distinct()
            .Select(ip => (ip!, seenAt)).ToList();

        return new RecordFacts
        {
            Record = r,
            Serial = serial,
            Manufacturer = manufacturer,
            Hostname = HostnameNormalizer.Normalize(r.Ids.Hostname ?? r.Field(FieldKeys.Hostname)),
            Anchors = anchors,
            CandidateMacs = macs,
            ReportedMacs = Macs(MacRejectReason.None, MacRejectReason.BlockedOui),
            IsMobile = osFamily is OsFamily.Ios or OsFamily.Android || deviceType is "phone" or "tablet" or "mobile",
            IsVdiNonPersistent = string.Equals(r.Field("vdi"), "nonpersistent", StringComparison.OrdinalIgnoreCase),
            Attributes = new DeviceAttributes
            {
                Manufacturer = manufacturer,
                ModelFamily = settings.ModelNames.Family(manufacturer, r.Field(FieldKeys.Model)),
                ModelNumber = LenovoModels.Number(manufacturer, r.Field(FieldKeys.Model)),
                OsFamily = osFamily,
                OsBuild = OsNormalizer.Build(r.Field(FieldKeys.OsBuild) ?? r.Field(FieldKeys.OsVersion)),
                Domain = r.Field(FieldKeys.Domain)?.ToLowerInvariant(),
                OuPath = r.Field(FieldKeys.OuPath)?.ToLowerInvariant(),
                PrimaryUser = r.Field(FieldKeys.PrimaryUser)?.ToLowerInvariant(),
                LastLoggedOnUser = r.Field(FieldKeys.LastLoggedOnUser)?.ToLowerInvariant(),
                RamMb = ParseLong(r.Field(FieldKeys.RamMb)),
                DiskTotalGb = ParseLong(r.Field(FieldKeys.DiskTotalGb)),
                Cpu = r.Field(FieldKeys.Cpu)?.Trim().ToUpperInvariant(),
                RecentIps = ips,
                Macs = macs,
            },
        };
    }

    private static long? ParseLong(string? s) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}
