namespace TopFeed.Infrastructure.Topdesk;

/// <summary>How the rows of a data grid in TOPdesk differ from the ones TopFeed wrote.</summary>
/// <param name="Missing">Rows that are gone.</param>
/// <param name="Changed">Rows that are there with other values.</param>
/// <param name="Extra">Rows that do not belong there.</param>
public readonly record struct GridDifference(int Missing, int Changed, int Extra)
{
    public bool Any => Missing + Changed + Extra > 0;

    public override string ToString()
    {
        var parts = new[] { (Missing, "missing"), (Changed, "changed"), (Extra, "too many") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} {p.Item2}");
        return "the list was changed in TOPdesk: " + string.Join(", ", parts);
    }

    /// <summary>Compares rows whose keys are the columns of the grid already; a row counts as changed when its key columns are the same.</summary>
    internal static GridDifference Of(IReadOnlyList<IReadOnlyDictionary<string, string?>> there, IReadOnlyList<IReadOnlyDictionary<string, string?>> wanted,
        IReadOnlyList<string> keyColumns)
    {
        var left = there.ToList();
        bool Take(IReadOnlyDictionary<string, string?> w, IEnumerable<string> columns)
        {
            var at = left.FindIndex(t => columns.All(c => Norm(t.GetValueOrDefault(c)) == Norm(w.GetValueOrDefault(c))));
            if (at >= 0) left.RemoveAt(at);
            return at >= 0;
        }
        var unmatched = wanted.Where(w => !Take(w, w.Keys)).ToList();
        var changed = keyColumns.Count == 0 ? 0 : unmatched.Count(w => Take(w, keyColumns));
        return new GridDifference(unmatched.Count - changed, changed, left.Count);
    }

    private static string Norm(string? v) => (v ?? "").Trim();
}
