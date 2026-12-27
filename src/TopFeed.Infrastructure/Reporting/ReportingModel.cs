using System.Globalization;
using System.Text.Json.Serialization;

namespace TopFeed.Infrastructure.Reporting;

/// <summary>Type of a column of the feed. The values are string, long, double, bool, DateTimeOffset and DateOnly.</summary>
public enum ReportType { Text, Whole, Number, Bool, Time, Day }

public sealed record ReportColumn(string Name, ReportType Type, string Description);

/// <summary>Reads the rows in the order of the key, after a given key (null: from the start).</summary>
public delegate IAsyncEnumerable<object?[]> ReportRows(object?[]? afterKey, CancellationToken ct);

/// <summary>
/// One table of the feed for Excel and Power BI. The first <see cref="KeyColumns"/> columns identify a row and are never
/// empty; rows come in their order (text compared byte by byte), so a download can go on after the last row it got.
/// </summary>
public sealed record ReportTable(string Name, string Title, string Description, int KeyColumns, IReadOnlyList<ReportColumn> Columns, ReportRows Rows)
{
    /// <summary>False: all rows in one answer. For tables whose row numbers only mean something within one answer.</summary>
    public bool Paged { get; init; } = true;

    /// <summary>Counts the rows without reading them, for tables of the database.</summary>
    public Func<CancellationToken, Task<int>>? Counter { get; init; }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        if (Counter is not null) return await Counter(ct);
        var n = 0;
        await foreach (var _ in Rows(null, ct)) n++;
        return n;
    }
}

/// <summary>What the feed contains. Stored as the setting "reporting".</summary>
public sealed record ReportingConfig
{
    /// <summary>
    /// The TOPdesk fields and their columns. Once a column is in the feed it keeps its name and type, whatever TOPdesk
    /// answers later: a report breaks when a column disappears or becomes another type.
    /// </summary>
    public List<ReportingField> Fields { get; init; } = [];
    /// <summary>Saved Explore views by name, with the name of their table.</summary>
    public Dictionary<string, string> Views { get; init; } = [];
    /// <summary>Local accounts and remote access from the push agent are in the feed. Off by default: they are sensitive.</summary>
    public bool IncludeAccess { get; init; }
}

/// <param name="Id">Field ID in TOPdesk.</param>
/// <param name="Column">Name of the column.</param>
/// <param name="Type">Null until TOPdesk said what the field is. The column is only published then.</param>
/// <param name="Name">Name of the field in TOPdesk, as last read.</param>
/// <param name="Off">An admin took the field out of the feed.</param>
public sealed record ReportingField(string Id, string Column, ReportType? Type, string Name, bool Off = false)
{
    [JsonIgnore]
    public bool Published => !Off && Type is not null;
}

/// <summary>Turns stored text into the value of a column. What does not fit the type is empty, never an error.</summary>
public static class ReportValue
{
    public static object? Parse(string? text, ReportType type) => string.IsNullOrWhiteSpace(text) ? null : type switch
    {
        ReportType.Text => text,
        ReportType.Whole => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null,
        ReportType.Number => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null,
        ReportType.Bool => text.Trim().ToLowerInvariant() switch { "true" or "yes" or "1" => true, "false" or "no" or "0" => false, _ => null },
        ReportType.Time => Time(text),
        ReportType.Day => DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var day) ? day : null,
        _ => null,
    };

    /// <summary>
    /// A date as TOPdesk or Explore writes it. A time without a zone is UTC in TOPdesk's form ("2026-12-01T08:00:00") and
    /// local in Explore's ("2026-12-01 08:00"). A date without a time is that day here, not the evening before.
    /// </summary>
    public static DateTimeOffset? Time(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            text.Contains('T', StringComparison.OrdinalIgnoreCase) ? DateTimeStyles.AssumeUniversal : DateTimeStyles.AssumeLocal, out var at) ? at.ToLocalTime() : null;
}
