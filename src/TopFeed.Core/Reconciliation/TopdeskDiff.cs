using TopFeed.Core.Merging;

namespace TopFeed.Core.Reconciliation;

public enum FieldOwnership { RespectManual, TopFeedOwns }

/// <summary>Maps an TopFeed field to a TOPdesk field of a template (field IDs, not display names).</summary>
public sealed record FieldMapping(string FieldKey, string TopdeskFieldId, FieldOwnership Ownership = FieldOwnership.RespectManual,
    IReadOnlyDictionary<string, string>? DropdownOptions = null);

public sealed record FieldChange(string FieldKey, string TopdeskFieldId, string? CurrentValue, string NewValue, string Reason);

public sealed record ManualChangeConflict(string FieldKey, string TopdeskFieldId, string? TopdeskValue, string? LastPushed, string Desired);

public sealed record TopdeskChangeSet(IReadOnlyList<FieldChange> Changes, IReadOnlyList<ManualChangeConflict> Conflicts, IReadOnlyList<string> Skipped)
{
    public bool IsEmpty => Changes.Count == 0;
}

/// <summary>Desired vs. current vs. last pushed (spec 7.2).</summary>
public static class TopdeskDiff
{
    public static TopdeskChangeSet Compute(
        MergedDevice desired,
        IReadOnlyDictionary<string, string?> currentTopdesk,
        IReadOnlyDictionary<string, string?> lastPushed,
        IEnumerable<FieldMapping> mappings)
    {
        var changes = new List<FieldChange>();
        var conflicts = new List<ManualChangeConflict>();
        var skipped = new List<string>();

        foreach (var m in mappings)
        {
            if (!desired.Fields.TryGetValue(m.FieldKey, out var mf)) continue;
            var want = m.DropdownOptions is null ? mf.Value
                : m.DropdownOptions.TryGetValue(mf.Value, out var opt) ? opt : null;
            if (want is null)
            {
                skipped.Add($"{m.FieldKey}: no dropdown option for '{mf.Value}'");
                continue;
            }
            currentTopdesk.TryGetValue(m.TopdeskFieldId, out var current);
            if (Same(current, want)) continue;

            lastPushed.TryGetValue(m.TopdeskFieldId, out var pushed);
            var humanChanged = pushed is not null && !Same(current, pushed);
            if (humanChanged && m.Ownership == FieldOwnership.RespectManual)
            {
                conflicts.Add(new ManualChangeConflict(m.FieldKey, m.TopdeskFieldId, current, pushed, want));
                continue;
            }
            changes.Add(new FieldChange(m.FieldKey, m.TopdeskFieldId, current, want, $"{mf.Source}: {mf.Reason}"));
        }
        return new TopdeskChangeSet(changes, conflicts, skipped);
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
