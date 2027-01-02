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

    /// <summary>
    /// The hostname as it is written: without the longest listed DNS suffix it ends in, so that the order of the list does
    /// not matter (".ext.net" would leave "nb-7.lab" of "nb-7.lab.ext.net"). IP addresses stay as they are.
    /// </summary>
    public string ShapeHostname(string hostname)
    {
        var h = hostname.Trim().TrimEnd('.');
        if (HostnameSuffixes.Count == 0 || System.Net.IPAddress.TryParse(h, out _)) return h;
        var end = h.Length;
        foreach (var raw in HostnameSuffixes)
        {
            var domain = raw.Trim().Trim('.');
            if (domain.Length == 0) continue;
            var at = domain == "*" ? h.IndexOf('.') : h.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase) ? h.Length - domain.Length - 1 : -1;
            if (at > 0 && at < end) end = at;
        }
        return h[..end];
    }

    /// <summary>Names for the model numbers of Lenovo.</summary>
    public ModelNameBook ModelNames { get; init; } = ModelNameBook.Empty;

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
    /// <summary>
    /// Goes up when the same records give other values or another type of device than before, so that every device is
    /// merged again in the first sync after an update. 2: one spelling for operating systems. 3: tablets by their model, and
    /// the family of the operating system from its name. 4: the longest DNS suffix goes from the hostname, not the first.
    /// 5: names for the model numbers of Lenovo. 6: software names that differ only in their spaces are one.
    /// </summary>
    public const int Rules = 6;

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
                if (previous is not null && previous.TryGetValue(key, out var prevOnly)) result[key] = Kept(key, prevOnly, "kept (no current value)");
                continue;
            }

            var fresh = candidates.Where(c => !IsStale(c.Record, c.Value)).ToList();
            (SourceRecord Record, FieldValue? Value) winner;
            string reason;
            if (fresh.Count == 0)
            {
                if (previous is not null && previous.TryGetValue(key, out var frozen))
                {
                    result[key] = Kept(key, frozen, "frozen (all sources stale)");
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
            if (key == FieldKeys.OsName)
            {
                var ordered = fresh.Count == 0 ? candidates.OrderBy(c => fp.Rank(c.Record.Source))
                    : fp.Mode == MasteringMode.Freshest ? fresh.OrderByDescending(c => c.Value!.SourceUpdatedAt ?? c.Record.LastSeen ?? DateTimeOffset.MinValue).ThenBy(c => fp.Rank(c.Record.Source))
                    : fresh.OrderBy(c => fp.Rank(c.Record.Source));
                (winner, value, reason) = OperatingSystem(ordered.Select(c => (c.Record, c.Value)).ToList(), reason);
            }
            if (key == Model.FieldKeys.Hostname)
            {
                var shaped = policy.ShapeHostname(value);
                if (shaped != value) { value = shaped; reason += ", DNS suffix removed"; }
            }
            result[key] = new MergedField(
                value,
                winner.Record.Source,
                winner.Record.RecordId,
                winner.Value!.SourceUpdatedAt ?? winner.Record.LastSeen,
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
            var text = key == FieldKeys.OsName ? OsOf(best.Record).Full : Spelled(key, best.Value!.Value!.Trim());
            result[key] = new MergedField(text, best.Record.Source, best.Record.RecordId,
                best.Value!.SourceUpdatedAt ?? best.Record.LastSeen, "only source (linked by name)", ByName: true);
        }

        CompleteOperatingSystem(result, eligible, byName);
        CompleteModel(result, eligible.Where(r => !IsStale(r, r.Fields.GetValueOrDefault(FieldKeys.Model))).ToList(), previous);
        if (AllDescriptions(eligible, byName) is { } descriptions) result[FieldKeys.AllDescriptions] = descriptions;

        var lastSeen = records
            .Where(r => !r.IsSuperseded && !r.IsWeakLink && !r.IsIdentityUnstable)
            .Where(r => Matching.SourceCapabilities.For(r.Record.Source).CountsForActivity)
            .Select(r => r.Record.LastSeen).Where(x => x is not null).Max();

        return new MergedDevice(result, lastSeen);
    }

    /// <summary>What a record says about its operating system: the name, and the release from its version where the name leaves it open.</summary>
    private static OsLabel OsOf(SourceRecord r) => OsNames.Read(r.Field(FieldKeys.OsName), r.Field(FieldKeys.OsVersion), r.Field(FieldKeys.OsBuild))!;

    /// <summary>
    /// The name of the operating system. The first source that says which release it is counts: Intune just says "Windows",
    /// and VMware Tools "Ubuntu Linux". The type chosen in the settings of a virtual machine counts when nobody else names
    /// a system. An edition the source does not know is taken from the next one that names the same release.
    /// </summary>
    /// <param name="ordered">The records with a name that count, the first one is the one that would win.</param>
    private static ((SourceRecord Record, FieldValue? Value) Winner, string Value, string Reason) OperatingSystem(
        List<(SourceRecord Record, FieldValue? Value)> ordered, string reason)
    {
        var read = ordered.Select(c => (Named: c, Label: OsOf(c.Record))).ToList();
        var best = read.FindIndex(r => r.Label is { IsVague: false, IsSetting: false });
        if (best < 0) best = read.FindIndex(r => !r.Label.IsSetting);
        if (best < 0) best = 0;
        var (winner, label) = read[best];
        if (best > 0) reason = $"names the release, {SourcesGridBuilder.DisplayName(read[0].Named.Record.Source)} does not";
        if (label.Edition is null && read.FirstOrDefault(r => r.Label.Edition is not null && r.Label.IsSameRelease(label)) is { Label: not null } other)
        {
            label = label with { Edition = other.Label.Edition };
            reason += $", edition from {SourcesGridBuilder.DisplayName(other.Named.Record.Source)}";
        }
        return (winner, label.Full, reason);
    }

    /// <summary>What follows from the name and the version of the operating system together.</summary>
    private static void CompleteOperatingSystem(Dictionary<string, MergedField> result, IReadOnlyList<SourceRecord> eligible, IReadOnlyList<SourceRecord> byName)
    {
        if (!result.TryGetValue(FieldKeys.OsName, out var name)) return;
        // Phones and tablets come from Intune, which names no family.
        if (!result.ContainsKey(FieldKeys.OsFamily) && OsNormalizer.FamilyName(name.Value) is { } family)
            result[FieldKeys.OsFamily] = name with { Value = family, Reason = "from the name of the operating system" };
        // Some sources have the version only in the name: "RHEL 9.4".
        if (!result.ContainsKey(FieldKeys.OsVersion) && eligible.Concat(byName).FirstOrDefault(r => r.Source == name.Source && r.RecordId == name.RecordId) is { } own
            && OsNames.Read(own.Field(FieldKeys.OsName))?.Version is { } inName)
            result[FieldKeys.OsVersion] = name with { Value = inName, Reason = "from the name of the operating system" };

        // The version can be from another source than the name, and newer. It says the release when no name does, and tells
        // Windows 11 from 10 when the source of the name was not there since the upgrade.
        var version = result.GetValueOrDefault(FieldKeys.OsVersion);
        var build = version is null ? result.GetValueOrDefault(FieldKeys.OsBuild) : null;
        if (OsNames.Read(name.Value, version?.Value, build?.Value) is not { } label) return;
        if (label.Full != name.Value) name = name with { Value = label.Full, Reason = $"{name.Reason}, release from the version" };
        // Like every other gap, an edition nobody else knows is filled by a source that is linked by name only.
        if (label.Edition is null && byName.Where(r => r.Field(FieldKeys.OsName) is not null).Select(r => (r.Source, Label: OsOf(r))).FirstOrDefault(r => r.Label.Edition is not null && r.Label.IsSameRelease(label)) is { Label: not null } other)
            name = name with { Value = (label with { Edition = other.Label.Edition }).Full, Reason = $"{name.Reason}, edition from {SourcesGridBuilder.DisplayName(other.Source)} (linked by name)" };
        result[FieldKeys.OsName] = name;
        if ((version ?? build) is not { } number) return;
        if (!result.ContainsKey(FieldKeys.OsRelease) && OsNames.WindowsRelease(label, number.Value) is { } release)
            result[FieldKeys.OsRelease] = number with { Value = release, Reason = "from the build" };
    }

    /// <summary>
    /// The model of a Lenovo device: the name in <see cref="FieldKeys.Model"/>, the number in <see cref="FieldKeys.ModelNumber"/>.
    /// A name an admin typed also replaces the one a source reports, so that all devices of a machine type have the same.
    /// </summary>
    /// <param name="current">The records whose model is not outdated.</param>
    private void CompleteModel(Dictionary<string, MergedField> result, IReadOnlyList<SourceRecord> current, IReadOnlyDictionary<string, MergedField>? previous)
    {
        if (!result.TryGetValue(FieldKeys.Model, out var model)) return;
        var manufacturer = result.GetValueOrDefault(FieldKeys.Manufacturer)?.Value ?? current.Select(r => r.Ids.Manufacturer).FirstOrDefault(m => m is not null);
        var order = policy.For(FieldKeys.Model);
        var number = current.Select(r => (Record: r, Number: LenovoModels.Number(manufacturer, r.Field(FieldKeys.Model)))).Where(r => r.Number is not null)
            .OrderByDescending(r => r.Number!.Length).ThenBy(r => order.Rank(r.Record.Source))
            .Select(r => new MergedField(r.Number!, r.Record.Source, r.Record.RecordId, r.Record.Fields[FieldKeys.Model].SourceUpdatedAt ?? r.Record.LastSeen, "reported as the model"))
            .FirstOrDefault();
        if (number is null && LenovoModels.Number(manufacturer, model.Value) is { } own) number = model with { Value = own };
        // No source has it any more: it is still the number of this computer.
        if (number is null && previous?.GetValueOrDefault(FieldKeys.ModelNumber) is { } before && previous.GetValueOrDefault(FieldKeys.Model)?.Value == model.Value
            && previous.GetValueOrDefault(FieldKeys.Serial)?.Value == result.GetValueOrDefault(FieldKeys.Serial)?.Value)
            number = before with { Reason = "kept (no current value)" };
        if (number is null) return;

        result.TryAdd(FieldKeys.ModelNumber, number);
        if (policy.ModelNames.NameOf(number.Value) is not { } name || name == model.Value) return;
        var typed = policy.ModelNames.IsTyped(number.Value);
        if (!typed && LenovoModels.Number(manufacturer, model.Value) is null) return;
        result[FieldKeys.Model] = model with { Value = name, Reason = $"{model.Reason}, {(typed ? "typed name" : "name")} of machine type {LenovoModels.MachineType(number.Value)}" };
    }

    /// <summary>A value from before, for a device whose sources give none now. It gets today's spelling too.</summary>
    private static MergedField Kept(string key, MergedField field, string reason) =>
        field with { Value = key == FieldKeys.OsName ? OsNames.Full(field.Value) : field.Value, Reason = reason };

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
