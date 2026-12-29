using System.Globalization;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Reconciliation;

public enum FieldOwnership { RespectManual, TopFeedOwns }

/// <summary>Maps an TopFeed field to a TOPdesk field of a template (field IDs, not display names).</summary>
/// <param name="DropdownOptions">Translations for a dropdown field: TopFeed value → TOPdesk option ID.</param>
public sealed record FieldMapping(string FieldKey, string TopdeskFieldId, FieldOwnership Ownership = FieldOwnership.RespectManual,
    IReadOnlyDictionary<string, string>? DropdownOptions = null)
{
    /// <summary>
    /// The same mapping, with the known options of the TOPdesk field added: a value that is an option ID or the name of an
    /// option resolves to that option. Translations set on the mapping win.
    /// </summary>
    public FieldMapping WithOptions(IEnumerable<(string Id, string Name)>? options)
    {
        var known = options?.ToList() ?? [];
        if (known.Count == 0 && DropdownOptions is null) return this;
        // An option "Microsoft Windows 11 Enterprise" is the one for "Windows 11 Enterprise".
        return this with { DropdownOptions = DropdownValue.Table(DropdownOptions, known, FieldKey == FieldKeys.OsName ? OsNames.Full : null) };
    }
}

/// <summary>Values of TOPdesk dropdown fields: TOPdesk accepts only the ID of one of the field's options.</summary>
public static class DropdownValue
{
    /// <summary>Value (case-insensitive) → option ID, from option IDs, option names and the translations (which win).</summary>
    /// <param name="spelling">
    /// How TopFeed spells the values of the field, when it has one spelling for them: a name written in another way then
    /// stands for that value too, unless an option or translation has exactly this name.
    /// </param>
    public static IReadOnlyDictionary<string, string> Table(IReadOnlyDictionary<string, string>? translations, IEnumerable<(string Id, string Name)> options,
        Func<string, string>? spelling = null)
    {
        var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var known = options.ToList();
        foreach (var (id, name) in known)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            table.TryAdd(id.Trim(), id);
            if (!string.IsNullOrWhiteSpace(name)) table.TryAdd(name.Trim(), id);
        }
        foreach (var (value, id) in translations ?? new Dictionary<string, string>())
            if (!string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(id)) table[value.Trim()] = id.Trim();
        if (spelling is null) return table;
        foreach (var (value, id) in (translations ?? new Dictionary<string, string>()).Concat(known.Select(o => KeyValuePair.Create(o.Name, o.Id))))
            if (!string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(id)) table.TryAdd(spelling(value.Trim()), id.Trim());
        return table;
    }

    /// <summary>
    /// The value to send for <paramref name="value"/>: unchanged for a field without options or translations (a text
    /// field), the option ID for a dropdown field, or null when the dropdown field has no option for it.
    /// </summary>
    public static string? Resolve(string value, IReadOnlyDictionary<string, string>? table)
    {
        if (table is null || table.Count == 0) return value;
        var key = value.Trim();
        if (table.TryGetValue(key, out var id)) return id;
        foreach (var (k, v) in table)
            if (string.Equals(k.Trim(), key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }
}

public sealed record FieldChange(string FieldKey, string TopdeskFieldId, string? CurrentValue, string NewValue, string Reason);

public sealed record ManualChangeConflict(string FieldKey, string TopdeskFieldId, string? TopdeskValue, string? LastPushed, string Desired);

public sealed record TopdeskChangeSet(IReadOnlyList<FieldChange> Changes, IReadOnlyList<ManualChangeConflict> Conflicts, IReadOnlyList<string> Skipped)
{
    public bool IsEmpty => Changes.Count == 0;
}

/// <summary>Desired vs. current vs. last pushed (spec 7.2).</summary>
public static class TopdeskDiff
{
    /// <param name="currentTopdesk">
    /// The fields as TOPdesk returned them. An empty value is an empty field. A field that is missing here was not read,
    /// so nobody knows what is in it, and one TopFeed wrote before is left alone.
    /// </param>
    /// <param name="readDate">How a date of TOPdesk is read. It returns a date field as a timestamp ("2027-05-11T00:00:00.000+0200").</param>
    public static TopdeskChangeSet Compute(
        MergedDevice desired,
        IReadOnlyDictionary<string, string?> currentTopdesk,
        IReadOnlyDictionary<string, string?> lastPushed,
        IEnumerable<FieldMapping> mappings,
        Func<string?, DateOnly?>? readDate = null)
    {
        var changes = new List<FieldChange>();
        var conflicts = new List<ManualChangeConflict>();
        var skipped = new List<string>();
        // One value per TOPdesk field: a mapping saved before the mapping page refused a second value for a field gives
        // the field to its first value, instead of both overwriting each other at every run.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in mappings)
        {
            if (!taken.Add(m.TopdeskFieldId.Trim()))
            {
                skipped.Add($"{m.FieldKey}: TOPdesk field {m.TopdeskFieldId} already gets another value");
                continue;
            }
            if (!desired.Fields.TryGetValue(m.FieldKey, out var mf)) continue;
            var want = DropdownValue.Resolve(mf.Value, m.DropdownOptions);
            if (want is null)
            {
                skipped.Add($"{m.FieldKey}: no dropdown option for '{mf.Value}'");
                continue;
            }
            var read = currentTopdesk.TryGetValue(m.TopdeskFieldId, out var current);
            if (Same(current, want, readDate)) continue;

            lastPushed.TryGetValue(m.TopdeskFieldId, out var pushed);
            // Clearing a field hands it back to TopFeed: there is no value of a person to protect.
            var cleared = read && string.IsNullOrWhiteSpace(current);
            var humanChanged = pushed is not null && !cleared && !Same(current, pushed, readDate);
            if (humanChanged && m.Ownership == FieldOwnership.RespectManual)
            {
                conflicts.Add(new ManualChangeConflict(m.FieldKey, m.TopdeskFieldId, current, pushed, want));
                continue;
            }
            changes.Add(new FieldChange(m.FieldKey, m.TopdeskFieldId, current, want, $"{mf.Source}: {mf.Reason}"));
        }
        return new TopdeskChangeSet(changes, conflicts, skipped);
    }

    /// <summary>
    /// Whether TOPdesk has the value already: ignoring case and spaces at the ends, and for a day whatever time and time
    /// zone TOPdesk adds to it.
    /// </summary>
    public static bool Same(string? topdesk, string? value, Func<string?, DateOnly?>? readDate = null)
    {
        if (string.Equals(topdesk?.Trim(), value?.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return readDate is not null && !string.IsNullOrWhiteSpace(topdesk)
            && DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && readDate(topdesk) == day;
    }
}
