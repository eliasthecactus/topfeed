using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Matching;

/// <summary>One historical observation of a record's identity, kept for instability detection.</summary>
public sealed record IdentityObservation(DateTimeOffset At, string? Hostname, string? Serial, string? SmbiosUuid);

public static class IdentityChecks
{
    /// <summary>
    /// True when hardware identifiers of a linked record changed since the previous snapshot (spec 5.1):
    /// serial (also to invalid/empty), SMBIOS UUID or manufacturer.
    /// </summary>
    public static bool NeedsRevalidation(SourceRecord? previous, SourceRecord current, MatchSettings settings)
    {
        if (previous is null) return false;
        var a = RecordFacts.From(previous, settings);
        var b = RecordFacts.From(current, settings);
        if (a.Serial != b.Serial) return true;
        if (a.Manufacturer is not null && b.Manufacturer is not null && a.Manufacturer != b.Manufacturer) return true;
        var ua = UuidNormalizer.Normalize(previous.Ids.SmbiosUuid);
        var ub = UuidNormalizer.Normalize(current.Ids.SmbiosUuid);
        if (ua is not null && ub is not null && ua != ub && UuidNormalizer.ByteSwapped(ua) != ub) return true;
        return false;
    }

    /// <summary>
    /// Cloned IDs (golden image, VM template, duplicate Falcon AID): more than <paramref name="maxDistinct"/> distinct
    /// hostnames, serials or SMBIOS UUIDs within <paramref name="window"/> (spec 5.6).
    /// </summary>
    public static bool IsUnstable(IEnumerable<IdentityObservation> history, DateTimeOffset now, TimeSpan? window = null, int maxDistinct = 2)
    {
        var w = window ?? TimeSpan.FromDays(7);
        var recent = history.Where(h => now - h.At <= w).ToList();
        int Distinct(Func<IdentityObservation, string?> f) => recent.Select(f).Where(x => x is not null).Distinct().Count();
        return Distinct(h => HostnameNormalizer.Normalize(h.Hostname)) > maxDistinct
               || Distinct(h => SerialNormalizer.Normalize(h.Serial)) > maxDistinct
               || Distinct(h => UuidNormalizer.Normalize(h.SmbiosUuid)) > maxDistinct;
    }
}
