using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;

namespace TopFeed.Core.Merging;

public enum MasteringMode { Priority, Freshest }

public sealed record FieldPolicy(IReadOnlyList<SourceKind> Priority, MasteringMode Mode = MasteringMode.Priority)
{
    public int Rank(SourceKind s)
    {
        for (var i = 0; i < Priority.Count; i++)
        {
            if (Priority[i] == s) return i;
        }
        return int.MaxValue; // unlisted sources rank last but still count
    }
}

/// <summary>Mastering configuration (spec 6.2). Editable in the admin UI ("Rules").</summary>
public sealed record MergePolicy
{
    public static readonly IReadOnlyList<SourceKind> DefaultPriority =
        [SourceKind.VCenter, SourceKind.Azure, SourceKind.PushAgent, SourceKind.Intune, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.ActiveDirectory, SourceKind.Splashtop, SourceKind.TenableOt];

    public IReadOnlyList<SourceKind> Default { get; init; } = DefaultPriority;
    public IReadOnlyDictionary<string, FieldPolicy> Fields { get; init; } = DefaultFields();
    public IReadOnlyDictionary<SourceKind, TimeSpan> Timeouts { get; init; } = new Dictionary<SourceKind, TimeSpan>
    {
        [SourceKind.PushAgent] = TimeSpan.FromDays(14),
        [SourceKind.Intune] = TimeSpan.FromDays(14),
        [SourceKind.CrowdStrike] = TimeSpan.FromDays(14),
        [SourceKind.SentinelOne] = TimeSpan.FromDays(14),
        [SourceKind.VCenter] = TimeSpan.FromDays(14),
        [SourceKind.Azure] = TimeSpan.FromDays(14),
        [SourceKind.ActiveDirectory] = TimeSpan.FromDays(45),
        [SourceKind.Splashtop] = TimeSpan.FromDays(30),
        [SourceKind.TenableOt] = TimeSpan.FromDays(14),
    };

    /// <summary>Values treated as null (sentinels) per field, compared case-insensitively. "*" applies to all fields.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Sentinels { get; init; } = new Dictionary<string, IReadOnlySet<string>>
    {
        ["*"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "unknown", "n/a", "none", "null", "to be filled by o.e.m." },
        [FieldKeys.RamMb] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0" },
        [FieldKeys.DiskTotalGb] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0" },
    };

    /// <summary>
    /// DNS suffixes removed from the hostname written to TOPdesk, e.g. ".ext.net"; "*" removes any domain. Matching
    /// compares short names anyway, so this only changes the value TopFeed writes.
    /// </summary>
    public IReadOnlyList<string> HostnameSuffixes { get; init; } = [];

    /// <summary>The hostname as it is written: without a listed DNS suffix. IP addresses stay as they are.</summary>
    public string ShapeHostname(string hostname)
    {
        var h = hostname.Trim().TrimEnd('.');
        if (HostnameSuffixes.Count == 0 || System.Net.IPAddress.TryParse(h, out _)) return h;
        foreach (var raw in HostnameSuffixes)
        {
            var suffix = raw.Trim();
            if (suffix.Length == 0) continue;
            if (suffix == "*")
            {
                var dot = h.IndexOf('.');
                if (dot > 0) return h[..dot];
                continue;
            }
            if (!suffix.StartsWith('.')) suffix = "." + suffix;
            suffix = suffix.TrimEnd('.');
            if (h.Length > suffix.Length && h.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return h[..^suffix.Length];
        }
        return h;
    }

    public FieldPolicy For(string field) => Fields.TryGetValue(field, out var p) ? p : new FieldPolicy(Default);
    public TimeSpan TimeoutFor(SourceKind s) => Timeouts.TryGetValue(s, out var t) ? t : TimeSpan.FromDays(14);

    public bool IsSentinel(string field, string? value)
    {
        if (value is null) return true;
        var v = value.Trim();
        if (Sentinels.TryGetValue("*", out var all) && all.Contains(v)) return true;
        return Sentinels.TryGetValue(field, out var s) && s.Contains(v);
    }

    private static Dictionary<string, FieldPolicy> DefaultFields()
    {
        var vol = MasteringMode.Freshest;
        return new()
        {
            [FieldKeys.Hostname] = new([SourceKind.ActiveDirectory, SourceKind.Intune, SourceKind.PushAgent, SourceKind.VCenter, SourceKind.Azure, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Splashtop, SourceKind.TenableOt]),
            [FieldKeys.Model] = new([SourceKind.PushAgent, SourceKind.VCenter, SourceKind.Azure, SourceKind.Intune, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Splashtop, SourceKind.TenableOt]),
            [FieldKeys.Manufacturer] = new([SourceKind.PushAgent, SourceKind.VCenter, SourceKind.Azure, SourceKind.Intune, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Splashtop, SourceKind.TenableOt]),
            [FieldKeys.PrimaryUser] = new([SourceKind.Intune, SourceKind.PushAgent]),
            [FieldKeys.ComplianceState] = new([SourceKind.Intune]),
            [FieldKeys.Description] = new([SourceKind.Intune, SourceKind.ActiveDirectory]),
            [FieldKeys.ServerType] = new([SourceKind.VCenter, SourceKind.Azure, SourceKind.PushAgent, SourceKind.CrowdStrike]),
            [FieldKeys.ServerRole] = new([SourceKind.VCenter, SourceKind.PushAgent]),
            [FieldKeys.Cluster] = new([SourceKind.VCenter]),
            [FieldKeys.HypervisorHost] = new([SourceKind.VCenter]),
            [FieldKeys.PowerState] = new([SourceKind.VCenter, SourceKind.Azure]),
            [FieldKeys.IpAddress] = new(DefaultPriority, vol),
            [FieldKeys.LastLoggedOnUser] = new([SourceKind.PushAgent, SourceKind.CrowdStrike, SourceKind.Intune, SourceKind.Splashtop], vol),
            [FieldKeys.OsVersion] = new(DefaultPriority, vol),
            [FieldKeys.OsBuild] = new(DefaultPriority, vol),
            [FieldKeys.BitLocker] = new([SourceKind.PushAgent, SourceKind.Intune], vol),
            [FieldKeys.IsEncrypted] = new([SourceKind.Intune, SourceKind.PushAgent], vol),
        };
    }
}

/// <summary>A record that is linked to a device and eligible for mastering.</summary>
public sealed record LinkedRecord(SourceRecord Record, bool IsSuperseded = false, bool IsIdentityUnstable = false, bool IsWeakLink = false);

/// <param name="ByName">The value comes from a record linked by name only (Active Directory). It is written to TOPdesk,
/// but never used as matching evidence, because the name link is what it would confirm.</param>
public sealed record MergedField(string Value, SourceKind Source, string RecordId, DateTimeOffset? SourceUpdatedAt, string Reason, bool ByName = false);

public sealed record MergedDevice(IReadOnlyDictionary<string, MergedField> Fields, DateTimeOffset? LastSeen)
{
    public string? Get(string key) => Fields.TryGetValue(key, out var f) ? f.Value : null;
}

/// <summary>
/// Pure field mastering (spec 6). Relative staleness, outage freeze, null/sentinel protection, priority or freshest mode.
/// </summary>
public sealed class FieldMerger(MergePolicy policy)
{
    public MergedDevice Merge(
        IReadOnlyList<LinkedRecord> records,
        DateTimeOffset now,
        IReadOnlySet<SourceKind>? sourcesInOutage = null,
        IReadOnlyDictionary<string, MergedField>? previous = null)
    {
        sourcesInOutage ??= new HashSet<SourceKind>();
        // Eligible: freshest non-superseded, stable, strong-linked record per source that may master fields.
        var eligible = records
            .Where(r => !r.IsSuperseded && !r.IsIdentityUnstable && !r.IsWeakLink)
            .Where(r => Matching.SourceCapabilities.For(r.Record.Source).MastersFields)
            .GroupBy(r => r.Record.Source)
            .Select(g => g.OrderByDescending(r => r.Record.LastSeen ?? DateTimeOffset.MinValue).First().Record)
            .ToList();

        var freshest = eligible.Select(r => r.LastSeen).Where(x => x is not null).Max();

        // A value can be older than its record: Splashtop sees a computer today, but its inventory is from months ago.
        bool IsStale(SourceRecord r, FieldValue? value)
        {
            if (sourcesInOutage.Contains(r.Source)) return false; // freeze: an outage never makes values stale
            var at = value?.SourceUpdatedAt is { } v && (r.LastSeen is not { } seen || v < seen) ? v : r.LastSeen;
            if (freshest is null || at is null) return false;
            return freshest.Value - at.Value > policy.TimeoutFor(r.Source);
        }

        var result = new Dictionary<string, MergedField>(StringComparer.Ordinal);
        var allKeys = eligible.SelectMany(r => r.Fields.Keys).Distinct(StringComparer.Ordinal);
        foreach (var key in allKeys)
        {
            var fp = policy.For(key);
            var candidates = eligible
                .Select(r => (Record: r, Value: r.Fields.GetValueOrDefault(key)))
                .Where(c => c.Value is not null && !policy.IsSentinel(key, c.Value.Value))
                .ToList();
            if (candidates.Count == 0)
            {
                if (previous is not null && previous.TryGetValue(key, out var prevOnly)) result[key] = prevOnly with { Reason = "kept (no current value)" };
                continue;
            }

            var fresh = candidates.Where(c => !IsStale(c.Record, c.Value)).ToList();
            (SourceRecord Record, FieldValue? Value) winner;
            string reason;
            if (fresh.Count == 0)
            {
                if (previous is not null && previous.TryGetValue(key, out var frozen))
                {
                    result[key] = frozen with { Reason = "frozen (all sources stale)" };
                    continue;
                }
                winner = candidates.OrderBy(c => fp.Rank(c.Record.Source)).First();
                reason = "all sources stale, best priority";
            }
            else if (fp.Mode == MasteringMode.Freshest)
            {
                var newestFirst = fresh
                    .OrderByDescending(c => c.Value!.SourceUpdatedAt ?? c.Record.LastSeen ?? DateTimeOffset.MinValue)
                    .ThenBy(c => fp.Rank(c.Record.Source))
                    .ToList();
                winner = newestFirst[0];
                reason = "freshest";
                // CrowdStrike and others give only the Windows build. Seen last, they say nothing against the patch level
                // another source knows for that build; without this the value would change with whoever reported last.
                if (key is FieldKeys.OsVersion or FieldKeys.OsBuild)
                {
                    var newest = winner.Value!.Value!;
                    var exact = newestFirst.FirstOrDefault(c => OsNormalizer.AddsPatchLevel(newest, c.Value!.Value!));
                    if (exact.Record is not null) (winner, reason) = (exact, "freshest with the patch level");
                }
            }
            else
            {
                winner = fresh.OrderBy(c => fp.Rank(c.Record.Source)).First();
                var bestOverall = candidates.OrderBy(c => fp.Rank(c.Record.Source)).First();
                reason = bestOverall.Record.Source == winner.Record.Source
                    ? "priority"
                    : $"fallback ({bestOverall.Record.Source} stale)";
            }

            var value = Spelled(key, winner.Value!.Value!.Trim());
            if (key == Model.FieldKeys.Hostname)
            {
                var shaped = policy.ShapeHostname(value);
                if (shaped != value) { value = shaped; reason += ", DNS suffix removed"; }
            }
            result[key] = new MergedField(
                value,
                winner.Record.Source,
                winner.Record.RecordId,
                winner.Value.SourceUpdatedAt ?? winner.Record.LastSeen,
                reason);
        }

        // A source linked by name only (Active Directory) fills the fields that no source linked by an identifier has,
        // for example the OU. It never overrides such a source, since a name can be reused by another machine.
        var byName = records
            .Where(r => r.IsWeakLink && !r.IsSuperseded && !r.IsIdentityUnstable)
            .Where(r => Matching.SourceCapabilities.For(r.Record.Source).MastersFields)
            .Where(r => eligible.All(e => e.Source != r.Record.Source))
            .GroupBy(r => r.Record.Source)
            .Select(g => g.OrderByDescending(r => r.Record.LastSeen ?? DateTimeOffset.MinValue).First().Record)
            .ToList();
        // The hostname is what the name link rests on, so it is not taken from there.
        foreach (var key in byName.SelectMany(r => r.Fields.Keys).Distinct(StringComparer.Ordinal)
                     .Where(k => !result.ContainsKey(k) && k != Model.FieldKeys.Hostname))
        {
            var fp = policy.For(key);
            var best = byName
                .Select(r => (Record: r, Value: r.Fields.GetValueOrDefault(key)))
                .Where(c => c.Value?.Value is not null && !policy.IsSentinel(key, c.Value.Value))
                .OrderBy(c => fp.Rank(c.Record.Source))
                .FirstOrDefault();
            if (best.Record is null) continue;
            result[key] = new MergedField(Spelled(key, best.Value!.Value!.Trim()), best.Record.Source, best.Record.RecordId,
                best.Value.SourceUpdatedAt ?? best.Record.LastSeen, "only source (linked by name)", ByName: true);
        }

        if (AllDescriptions(eligible, byName) is { } descriptions) result[FieldKeys.AllDescriptions] = descriptions;

        var lastSeen = records
            .Where(r => !r.IsSuperseded && !r.IsWeakLink && !r.IsIdentityUnstable)
            .Where(r => Matching.SourceCapabilities.For(r.Record.Source).CountsForActivity)
            .Select(r => r.Record.LastSeen).Where(x => x is not null).Max();

        return new MergedDevice(result, lastSeen);
    }

    /// <summary>
    /// The descriptions of all sources one after the other, in the source order of the field, each with the name of its
    /// source: "Active Directory: File server | vCenter: Moved to cluster 2". The same text in two sources is there once.
    /// How long ago a source saw the device does not matter: an administrator wrote the text, and it holds as long as the
    /// source lists the device. Otherwise the text would change, and be written, each time a source falls behind.
    /// </summary>
    private MergedField? AllDescriptions(IReadOnlyList<SourceRecord> eligible, IReadOnlyList<SourceRecord> byName)
    {
        var order = policy.For(FieldKeys.AllDescriptions);
        var texts = eligible.Concat(byName)
            .Select(r => (Record: r, Value: r.Fields.GetValueOrDefault(FieldKeys.Description)))
            .Where(d => !policy.IsSentinel(FieldKeys.Description, d.Value?.Value))
            .OrderBy(d => order.Rank(d.Record.Source)).ThenBy(d => d.Record.Source)
            .GroupBy(d => d.Value!.Value!.Trim(), StringComparer.OrdinalIgnoreCase).ToList();
        if (texts.Count == 0) return null;
        var first = texts[0].First();
        var sources = texts.SelectMany(t => t).Select(d => SourcesGridBuilder.DisplayName(d.Record.Source)).ToList();
        return new MergedField(
            string.Join(" | ", texts.Select(t => $"{string.Join(", ", t.Select(d => SourcesGridBuilder.DisplayName(d.Record.Source)))}: {t.Key}")),
            first.Record.Source, first.Record.RecordId, texts.SelectMany(t => t).Max(d => d.Value!.SourceUpdatedAt ?? d.Record.LastSeen),
            $"put together from {string.Join(", ", sources)}", ByName: texts.SelectMany(t => t).Any(d => byName.Contains(d.Record)));
    }

    /// <summary>
    /// The sources write the same Windows version differently ("10.0.26100.2605", "26100.2605"). It gets one spelling, or
    /// TOPdesk would be written again each time another source reported last.
    /// </summary>
    private static string Spelled(string key, string value) =>
        key is FieldKeys.OsVersion or FieldKeys.OsBuild ? OsNormalizer.WindowsVersion(value) : value;
}
