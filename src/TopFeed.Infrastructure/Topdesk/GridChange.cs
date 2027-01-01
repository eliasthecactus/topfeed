using System.Text.Encodings.Web;
using System.Text.Json;
using TopFeed.Core.Software;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>
/// What a write did to the rows of a data grid: the rows TOPdesk had before, read for the write, and the ones it has now.
/// The keys are TopFeed's, the values as the columns of the grid take them; a key without a column is left out.
/// </summary>
public sealed record GridChange(IReadOnlyList<IReadOnlyDictionary<string, string?>> Before, IReadOnlyList<IReadOnlyDictionary<string, string?>> After)
{
    /// <summary>What a change keeps of each side.</summary>
    public const int MaxText = 4000;

    /// <summary>The "before" of a list that was not written: planned in dry run, or failed.</summary>
    public const string NotRead = "(not read: TopFeed reads the list in TOPdesk only when it writes it)";

    private const string NoDifference = "(no row differs)";
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The rows that differ, as two JSON objects with the same keys: the name of the row (the product, say) and its values,
    /// null on the side that does not have the row. A changed row has only the values that changed, also when one of them
    /// tells the rows apart in TOPdesk (a product that another source reports now). The last-seen date does not count: it
    /// moves every day. What does not fit is counted in a last entry.
    /// </summary>
    public (string Before, string After) Text(IReadOnlyList<string> rowKey)
    {
        var left = Before.ToList();
        IReadOnlyDictionary<string, string?>? Take(IReadOnlyDictionary<string, string?> row, IReadOnlyCollection<string> keys)
        {
            var at = keys.Count == 0 ? -1 : left.FindIndex(l => keys.All(k => string.Equals(Value(l, k), Value(row, k), StringComparison.OrdinalIgnoreCase)));
            if (at < 0) return null;
            var found = left[at];
            left.RemoveAt(at);
            return found;
        }
        bool Same(IReadOnlyDictionary<string, string?> row)
        {
            var at = left.FindIndex(l => Columns(row).All(k => Value(l, k) == Value(row, k)));
            if (at >= 0) left.RemoveAt(at);
            return at >= 0;
        }

        // First the rows with the same key, then the ones that only have the same name: no row takes the partner of another.
        var differ = After.Where(r => !Same(r)).ToList();
        var partners = differ.Select(now => Take(now, rowKey.Where(k => Value(now, k).Length > 0).ToList())).ToList();
        for (var i = 0; i < differ.Count; i++) partners[i] ??= Take(differ[i], rowKey.Take(1).Where(k => Value(differ[i], k).Length > 0).ToList());
        var rows = new List<(IReadOnlyDictionary<string, string?> Row, string? Before, string? After)>();
        foreach (var (now, partner) in differ.Zip(partners))
        {
            if (partner is not { } was) { rows.Add((now, null, All(now, rowKey))); continue; }
            var changed = Columns(now).Where(k => Value(was, k) != Value(now, k)).ToList();
            rows.Add((now, Values(was, changed), Values(now, changed)));
        }
        rows.AddRange(left.Select(gone => (gone, (string?)All(gone, rowKey), (string?)null)));
        if (rows.Count == 0) return (NoDifference, NoDifference);

        Dictionary<string, string?> before = new(StringComparer.Ordinal), after = new(StringComparer.Ordinal);
        int lengthBefore = 0, lengthAfter = 0;
        var twice = rows.GroupBy(r => Name(r.Row, rowKey, 1), StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            var name = Name(r.Row, rowKey, 1);
            if (twice.Contains(name)) name = Name(r.Row, rowKey, rowKey.Count);   // two sources list the product
            var unique = name;
            for (var n = 2; before.ContainsKey(unique); n++) unique = $"{name} ({n})";
            lengthBefore += Length(unique) + Length(r.Before) + 2;
            lengthAfter += Length(unique) + Length(r.After) + 2;
            if (Math.Max(lengthBefore, lengthAfter) > MaxText - 60)
            {
                before["…"] = after["…"] = $"and {rows.Count - before.Count} more";
                break;
            }
            (before[unique], after[unique]) = (r.Before, r.After);
        }
        return (JsonSerializer.Serialize(before, Readable), JsonSerializer.Serialize(after, Readable));
    }

    /// <summary>All rows as a JSON array, for a list that is not written yet. Whole rows only, so it can still be read; the last entry counts the others.</summary>
    public static string Rows<T>(IReadOnlyList<T> rows)
    {
        var parts = new List<string>();
        var length = 0;
        foreach (var row in rows)
        {
            var text = Json.Write(row);
            length += text.Length + 1;
            if (length > MaxText - 40)
            {
                parts.Add($"\"and {rows.Count - parts.Count} more\"");
                break;
            }
            parts.Add(text);
        }
        return "[" + string.Join(",", parts) + "]";
    }

    private static int Length(string? s) => JsonSerializer.Serialize(s, Readable).Length;

    private static IEnumerable<string> Columns(IReadOnlyDictionary<string, string?> row) => row.Keys.Where(k => !TopdeskClient.SameColumn(k, "last_seen"));

    private static string Value(IReadOnlyDictionary<string, string?> row, string key) =>
        (row.TryGetValue(key, out var v) ? v : row.FirstOrDefault(kv => TopdeskClient.SameColumn(kv.Key, key)).Value)?.Trim() ?? "";

    private static string Name(IReadOnlyDictionary<string, string?> row, IReadOnlyList<string> rowKey, int keys)
    {
        var parts = rowKey.Take(keys).Select(k => Value(row, k)).Where(v => v.Length > 0).ToList();
        return parts.Count > 0 ? string.Join(", ", parts) : row.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "(row without values)";
    }

    /// <summary>The values of a row that came or went, without its name and without "Installed", which goes without saying.</summary>
    private static string All(IReadOnlyDictionary<string, string?> row, IReadOnlyList<string> rowKey)
    {
        var keys = Columns(row).Where(k => Value(row, k) is { Length: > 0 } v && v != InstallStatus.Installed && !(rowKey.Count > 0 && TopdeskClient.SameColumn(k, rowKey[0]))).ToList();
        return keys.Count == 0 ? "in the list" : Values(row, keys);
    }

    private static string Values(IReadOnlyDictionary<string, string?> row, IEnumerable<string> keys) =>
        string.Join(", ", keys.Select(k => $"{k.Replace('_', ' ')}: {(Value(row, k) is { Length: > 0 } v ? v : "(empty)")}"));
}
