using TopFeed.Infrastructure.Explore;

namespace TopFeed.Host.Dashboards;

/// <summary>How a tile shows its answer.</summary>
public enum DashboardTileKind
{
    /// <summary>One number.</summary>
    Number,
    /// <summary>How many of the devices that report a value have one of the wanted values, in percent.</summary>
    Share,
    /// <summary>One bar per value, split by a second field when there is one.</summary>
    Bars,
    /// <summary>Numbers over time.</summary>
    Line,
    List,
}

/// <summary>Where a tile gets its answer from.</summary>
public enum DashboardSource
{
    /// <summary>A question to the devices and their software, as on the Explore page.</summary>
    Explore,
    /// <summary>Devices per source that reports them. A device counts for each of its sources.</summary>
    DeviceSources,
    /// <summary>The numbers kept once a day, see TrendRecorder.</summary>
    Trend,
    /// <summary>The versions of one product, once a week.</summary>
    SoftwareTrend,
    Alerts,
    /// <summary>State of the connected systems.</summary>
    Integrations,
    /// <summary>Machines a source reports that have no asset in TOPdesk.</summary>
    NotInTopdesk,
    /// <summary>How much came into the inventory lately, see InventoryNews.</summary>
    News,
    LastSync,
}

/// <summary>A quarter, a third or half of the width. The tiles of a row share what is left.</summary>
public enum DashboardWidth { Small = 3, Medium = 4, Wide = 6 }

/// <summary>One tile. It keeps its own copy of the question, so a saved view can change or go without breaking it.</summary>
public sealed record DashboardTile
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Title { get; init; } = "";
    public DashboardTileKind Kind { get; init; }
    public DashboardSource Source { get; init; }
    public DashboardWidth Width { get; init; } = DashboardWidth.Medium;
    public ExploreQuery? Query { get; init; }
    /// <summary>For a share: the values of the grouped field that count.</summary>
    public List<string> Values { get; init; } = [];
    /// <summary>For a number: count the rows (software versions, installations) and not the devices.</summary>
    public bool CountRows { get; init; }
    /// <summary>For a line: what is counted, one of the measures of TrendRecorder.</summary>
    public string? Measure { get; init; }
    /// <summary>For a line: one line for the sum of all values.</summary>
    public bool Total { get; init; }
    /// <summary>For a line: how many days back.</summary>
    public int Days { get; init; } = 90;
    /// <summary>For the versions of a product. Without one, the product on the most devices.</summary>
    public string? Product { get; init; }
    /// <summary>The tile is about one product: <see cref="Product"/> can be chosen.</summary>
    public bool OneProduct { get; init; }
}

/// <summary>What a dashboard consists of, stored as JSON.</summary>
public sealed record DashboardConfig
{
    /// <summary>Keys of the TOPdesk templates whose devices count. Empty: all.</summary>
    public List<string> Templates { get; init; } = [];
    public List<DashboardTile> Tiles { get; init; } = [];
}

public sealed record Dashboard(Guid Id, string Name, DashboardConfig Config, DateTimeOffset UpdatedAt, string UpdatedBy);

// ---------- What a tile shows, ready to be drawn ----------

/// <param name="Note">A line under the content, for example what is not counted.</param>
public abstract record TileData(string? Note);

/// <summary>The tile cannot be answered any more, and why.</summary>
public sealed record ProblemData(string Text) : TileData((string?)null);

public sealed record NumberData(string Value, string? Note) : TileData(Note);

public sealed record ShareData(int Part, int Of, int NotReported, string? Note) : TileData(Note);

/// <param name="Slot">Colour of the value: 1 to 7, or 0 for gray.</param>
public sealed record BarPart(string Name, int Count, int Slot);

public sealed record Bar(string Name, int Count, IReadOnlyList<BarPart> Parts);

/// <param name="Legend">Empty for bars that are not split.</param>
/// <param name="Unit">What is counted: "devices" or "alerts".</param>
public sealed record BarsData(IReadOnlyList<Bar> Bars, IReadOnlyList<BarPart> Legend, string Unit, string? Note) : TileData(Note);

/// <summary>A line. Its values belong to <see cref="LineData.Days"/>.</summary>
public sealed record LineSeries(string Name, int Slot, IReadOnlyList<int> Values);

public sealed record LineData(IReadOnlyList<DateOnly> Days, IReadOnlyList<LineSeries> Series, string Unit, string? Note) : TileData(Note);

/// <param name="Tone">good, warning, bad or null.</param>
public sealed record ListRow(IReadOnlyList<string> Cells, string? Tone = null);

public sealed record ListData(IReadOnlyList<string> Columns, IReadOnlyList<ListRow> Rows, int Total, string? Note) : TileData(Note);

public sealed record DashboardView(Guid Id, string Name, IReadOnlyList<(DashboardTile Tile, TileData Data)> Tiles, DateTimeOffset? SyncedAt);

/// <summary>The tiles of a dashboard in rows, and how much fits into them on a screen that shows all of it at once.</summary>
public static class DashboardLayout
{
    /// <param name="Low">Only numbers and shares: the row needs little height.</param>
    /// <param name="Lines">How many bars or table rows a tile of this row has room for.</param>
    public sealed record Row(IReadOnlyList<(DashboardTile Tile, TileData Data)> Tiles, bool Low, int Lines);

    // In units of the text size, which /dashboard.css ties to the screen: a full HD, a 4K and a laptop screen are all this high.
    private const double Screen = 55.5, Head = 4.5, LowRow = 10, TileFrame = 6.2, Line = 1.75, SmallestRow = 14;
    public const int Columns = 12;

    /// <summary>Whether everything is on the screen without scrolling.</summary>
    public static bool Fits(IReadOnlyList<DashboardTile> tiles)
    {
        var rows = Pack(tiles, t => t);
        return Head + rows.Sum(r => IsLow(r) ? LowRow : SmallestRow) <= Screen;
    }

    public static List<Row> Rows(DashboardView view)
    {
        var rows = Pack(view.Tiles, t => t.Tile);
        var high = rows.Count(r => !IsLow(r.Select(t => t.Tile)));
        var left = Screen - Head - (rows.Count - high) * LowRow;
        var lines = high == 0 ? 0 : (int)((Math.Max(SmallestRow, left / high) - TileFrame) / Line);
        return rows.Select(r => new Row(r, IsLow(r.Select(t => t.Tile)), lines)).ToList();
    }

    private static bool IsLow(IEnumerable<DashboardTile> tiles) => tiles.All(t => t.Kind is DashboardTileKind.Number or DashboardTileKind.Share);

    /// <summary>In the order of the dashboard: a tile that no longer fits beside the others starts the next row.</summary>
    private static List<List<T>> Pack<T>(IEnumerable<T> tiles, Func<T, DashboardTile> tile)
    {
        var rows = new List<List<T>>();
        var used = Columns;
        foreach (var t in tiles)
        {
            var width = (int)tile(t).Width;
            if (used + width > Columns) { rows.Add([]); used = 0; }
            rows[^1].Add(t);
            used += width;
        }
        return rows;
    }
}
