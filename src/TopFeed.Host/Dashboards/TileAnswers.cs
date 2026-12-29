using System.Globalization;
using TopFeed.Core.Model;
using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Explore;

namespace TopFeed.Host.Dashboards;

/// <summary>Turns the answer to a tile's question into what is drawn. Without a database, so it can be tested alone.</summary>
public static class TileAnswers
{
    public const string NotReported = "Not reported";
    public const string OtherName = "Other";
    /// <summary>More than any screen has room for; the tile says how many there are in all.</summary>
    public const int MaxRows = 60;
    private const int MaxLines = 6, Slots = 7, Columns = 5;

    /// <summary>
    /// The same colour for the same state on every tile: what is wanted in the first, what is not in the second.
    /// </summary>
    private static readonly Dictionary<string, int> StateSlots = new(StringComparer.OrdinalIgnoreCase)
    {
        [SecurityFacts.On] = 1, ["yes"] = 1, ["Set"] = 1, ["Compliant"] = 1, ["Active"] = 1, ["2.0"] = 1,
        [SecurityFacts.Off] = 2, ["no"] = 2, ["Not set"] = 2, ["Not compliant"] = 2, ["Inactive"] = 2,
        [SecurityFacts.Suspended] = 4, ["Not compliant, in the grace period"] = 4, ["Certificate"] = 3, ["No source"] = 4,
        [NotReported] = 0, [OtherName] = 0,
    };

    public static TileData Explore(DashboardTile tile, ExploreSnapshot data, ExploreSnapshot all, DateTimeOffset now)
    {
        if (tile.Query is not { } q) return new ProblemData("This tile has no question. Remove it and add it again.");
        // A filter that is left out would show other devices, so a field that is gone is a problem and not a detail.
        if (q.Filters.Select(f => f.Field).Concat(q.GroupBy.Take(2)).FirstOrDefault(f => !data.FieldsByKey.ContainsKey(f)) is { } gone)
            return new ProblemData($"The field \"{(gone.StartsWith(ExploreFields.TopdeskPrefix, StringComparison.OrdinalIgnoreCase) ? gone[ExploreFields.TopdeskPrefix.Length..] : gone)}\" is no longer in TOPdesk or has no value on any asset.");
        string? note = null;
        if (tile.OneProduct)
        {
            if ((tile.Product ?? MostInstalled(data)) is not { } product) return new ProblemData("No software yet.");
            q = q with { Filters = [.. q.Filters, new ExploreFilter(ExploreFields.Product, ExploreOp.Is, [product])] };
            note = product;
        }
        var r = ExploreEngine.Run(data, q, now);
        switch (tile.Kind)
        {
            case DashboardTileKind.Number:
                return new NumberData(Fmt.Number(tile.CountRows ? r.Rows.Count : r.Devices), note);
            case DashboardTileKind.Share when q.GroupBy.Count > 0:
                var part = ExploreEngine.Run(data, q with { Filters = [.. q.Filters, new ExploreFilter(q.GroupBy[0], ExploreOp.Is, tile.Values)] }, now).Devices;
                var missing = r.Totals.FirstOrDefault(g => g.Keys[0] == ExploreEngine.EmptyValue)?.Devices ?? 0;
                return tile.Values.Count == 0 ? new ProblemData("Choose which values count for this share.") : new ShareData(part, r.Devices - missing, missing, note);
            case DashboardTileKind.Bars when q.GroupBy.Count > 0:
                return Bars(r, q, all, note, now);
            case DashboardTileKind.List:
                var columns = r.Columns.Take(Columns).ToList();
                return new ListData(columns.Select(c => c.Name).ToList(), r.Rows.Take(MaxRows).Select(row => new ListRow(row.Cells.Take(Columns).ToList())).ToList(), r.Rows.Count, note);
            default:
                return new ProblemData("This tile needs a field to group by. Open it in Explore and choose one.");
        }
    }

    private static BarsData Bars(ExploreResult r, ExploreQuery q, ExploreSnapshot all, string? note, DateTimeOffset now)
    {
        // Devices without a value come last, whatever their number: they are not an answer.
        var totals = r.Totals.OrderBy(g => g.Keys[0] == ExploreEngine.EmptyValue).ToList();
        if (r.GroupColumns.Count < 2) return new BarsData(totals.Select(g => new Bar(Name(g.Keys[0]), g.Devices, [])).ToList(), [], "devices", note);

        var second = r.GroupColumns[1].Key;
        var names = r.Groups.Select(g => Name(g.Keys[1])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // By how frequent a value is among all devices, not in this result: a filter must not give the others new colours.
        var order = ExploreEngine.Run(all, ExploreQuery.Default with { View = q.View, GroupBy = [second] }, now).Groups.Select(g => Name(g.Keys[0])).ToList();
        var slots = SlotsOf(names, order);
        var legend = names.GroupBy(n => slots[n] == 0 && n != NotReported ? OtherName : n, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BarPart(g.Key, 0, slots[g.First()])).OrderBy(p => p.Slot == 0).ThenBy(p => p.Name == NotReported).ThenBy(p => p.Slot).ToList();
        var bars = totals.Select(t => new Bar(Name(t.Keys[0]), t.Devices, legend.Select(l => l with
        {
            Count = r.Groups.Where(g => string.Equals(g.Keys[0], t.Keys[0], StringComparison.OrdinalIgnoreCase) && (slots[Name(g.Keys[1])] == 0 && Name(g.Keys[1]) != NotReported ? OtherName : Name(g.Keys[1])) is var n && string.Equals(n, l.Name, StringComparison.OrdinalIgnoreCase))
                .Sum(g => g.Devices),
        }).Where(x => x.Count > 0).ToList())).ToList();
        return new BarsData(bars, legend, "devices", note);
    }

    private static string Name(string key) => key == ExploreEngine.EmptyValue ? NotReported : key;

    /// <summary>A colour for each name: the known states have theirs, the others the free ones in the given order, the rest is gray.</summary>
    private static Dictionary<string, int> SlotsOf(IReadOnlyList<string> names, IReadOnlyList<string> order)
    {
        var slots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names) if (StateSlots.TryGetValue(n, out var slot) && (slot == 0 || !slots.ContainsValue(slot))) slots[n] = slot;
        var free = new Queue<int>(Enumerable.Range(1, Slots).Except(slots.Values));
        var rank = order.Select((n, i) => (n, i)).GroupBy(x => x.n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        foreach (var n in names.Where(n => !slots.ContainsKey(n)).OrderBy(n => rank.GetValueOrDefault(n, int.MaxValue)).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList())
            slots[n] = free.TryDequeue(out var s) ? s : 0;
        return slots;
    }

    public static TileData DeviceSources(ExploreSnapshot data)
    {
        var bars = data.Devices.Where(d => !d.Archived).SelectMany(d => d.Sources.DefaultIfEmpty("No source")).GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Bar(g.Key, g.Count(), [])).OrderBy(b => b.Name == "No source").ThenByDescending(b => b.Count).ToList();
        return new BarsData(bars, [], "devices", null);
    }

    /// <summary>The product on the most devices, for the tiles about one product until somebody chooses another.</summary>
    public static string? MostInstalled(ExploreSnapshot data) =>
        data.Devices.Where(d => !d.Archived).SelectMany(d => d.Installs.Select(i => i.Product).Distinct(StringComparer.OrdinalIgnoreCase)).GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Key;

    /// <summary>One line per name; the most frequent on the last day keep their own, the others are added up.</summary>
    public static TileData Lines(IEnumerable<(DateOnly Day, string Name, int Count)> counts, string unit, string? note, bool perWeek)
    {
        var rows = counts.GroupBy(c => (c.Day, c.Name)).Select(g => (g.Key.Day, g.Key.Name, Count: g.Sum(c => c.Count))).ToList();
        if (rows.Count == 0) return new ProblemData("Nothing counted yet. The first numbers come with the next sync run.");
        var days = rows.Select(r => r.Day).Distinct().Order().ToList();
        var last = rows.Where(r => r.Day == days[^1]).ToDictionary(r => r.Name, r => r.Count);
        var names = rows.GroupBy(r => r.Name).OrderByDescending(g => last.GetValueOrDefault(g.Key)).ThenByDescending(g => g.Max(r => r.Count)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Key).ToList();
        var own = names.Where(n => n != NotReported).Take(MaxLines).ToList();
        // The order of the colours must not follow today's ranking, or a line would change its colour overnight.
        var slots = SlotsOf(own, own.OrderBy(n => n, Comparer<string>.Create(ExploreEngine.NaturalCompare)).ToList());
        LineSeries Series(string name, int slot, Func<string, bool> of) =>
            new(name, slot, days.Select(d => rows.Where(r => r.Day == d && of(r.Name)).Sum(r => r.Count)).ToList());
        var series = own.Select(n => Series(n, slots[n], x => x == n)).ToList();
        var rest = names.Except(own).Where(n => n != NotReported).ToList();
        if (rest.Count > 0) series.Add(Series($"{OtherName} ({rest.Count})", 0, rest.Contains));
        if (names.Contains(NotReported)) series.Add(Series(NotReported, 0, x => x == NotReported));
        var since = days.Count == 1 ? $"Counted {(perWeek ? "per week" : "per day")} since {days[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : null;
        return new LineData(days, series, unit, string.Join(". ", new[] { note, since }.Where(t => t is not null)) is { Length: > 0 } text ? text : null);
    }
}
