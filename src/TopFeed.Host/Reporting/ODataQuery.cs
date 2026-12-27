using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;
using TopFeed.Infrastructure.Reporting;

namespace TopFeed.Host.Reporting;

/// <summary>A request the feed cannot answer, with the HTTP status for it.</summary>
public sealed class ODataRequestException(int status, string message) : Exception(message)
{
    public int Status => status;
}

/// <summary>
/// The query options of one request for a table. Everything the feed does not support is refused with 501, never ignored:
/// Excel and Power BI then do that step themselves, while an ignored filter would give wrong numbers.
/// </summary>
public sealed class ODataQuery
{
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal) { "$select", "$filter", "$orderby", "$top", "$skip", "$count", "$format", "$skiptoken" };

    private readonly ReportTable _table;
    private readonly Func<object?[], bool>? _filter;
    private readonly List<(Func<object?[], object?> Value, bool Descending)> _order = [];
    private readonly long _skip;
    /// <summary>Rows still to be sent after the previous pages; null: all.</summary>
    private readonly long? _left;
    private readonly object?[]? _afterKey;

    /// <summary>The columns of the answer, by their place in the row.</summary>
    public IReadOnlyList<int> Columns { get; }
    public bool AllColumns { get; }
    public bool Count { get; }

    /// <summary>The place a further page starts: after a key, or with $orderby after a number of rows.</summary>
    private sealed record Token(JsonElement[]? Key, long? Skip, long? Left);

    public ODataQuery(IEdmModel model, ReportTable table, IQueryCollection query)
    {
        _table = table;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in query)
        {
            // Options without "$" are the caller's own and say nothing to the feed.
            if (!key.StartsWith('$')) continue;
            if (!Supported.Contains(key)) throw new ODataRequestException(501, $"The query option {key} is not supported by this feed.");
            if (value.Count != 1) throw new ODataRequestException(400, $"The query option {key} is given more than once.");
            options[key] = value.ToString();
        }
        if (options.TryGetValue("$format", out var format) && !format.StartsWith("json", StringComparison.OrdinalIgnoreCase) && !format.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            throw new ODataRequestException(415, "This feed only answers in JSON.");

        var set = model.EntityContainer.FindEntitySet(table.Name);
        var type = set.EntityType;
        var at = table.Columns.Select((c, i) => (c.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
        var parser = new ODataQueryOptionParser(model, type, set, options.Where(o => o.Key is not ("$format" or "$skiptoken")).ToDictionary());
        try
        {
            if (parser.ParseFilter() is { } filter) _filter = ODataFilter.Compile(filter, at);
            for (var o = parser.ParseOrderBy(); o is not null; o = o.ThenBy)
                _order.Add((ODataFilter.Value(o.Expression, at), o.Direction == OrderByDirection.Descending));
            _skip = parser.ParseSkip() ?? 0;
            _left = parser.ParseTop();
            Count = parser.ParseCount() == true;
            var select = parser.ParseSelectAndExpand();
            AllColumns = select is null || select.AllSelected;
            Columns = AllColumns ? Enumerable.Range(0, table.Columns.Count).ToList()
                : select!.SelectedItems.Select(i => i is PathSelectItem { SelectedPath: { Count: 1 } path } && path.FirstSegment is PropertySegment p
                    ? at[p.Property.Name] : throw new NotSupportedException("Only names of columns are supported in $select.")).Distinct().Order().ToList();
        }
        catch (ODataException ex) { throw new ODataRequestException(400, ex.Message); }
        catch (NotSupportedException ex) { throw new ODataRequestException(501, ex.Message); }

        if (!options.TryGetValue("$skiptoken", out var text)) return;
        var token = Read(text) ?? throw new ODataRequestException(400, "The link to the next page is not valid. Load the table again.");
        _left = token.Left;
        _skip = token.Skip ?? 0;
        if (token.Key is { } key2) _afterKey = Key(key2);
    }

    /// <summary>One page. <c>Next</c> is the token of the page after it, or null on the last one; it is known once all rows were read.</summary>
    public sealed class Page
    {
        public string? Next { get; internal set; }
    }

    /// <summary>The rows of this page. <paramref name="page"/> gets the token of the next one.</summary>
    public async IAsyncEnumerable<object?[]> RowsAsync(int pageSize, Page page, [EnumeratorCancellation] CancellationToken ct)
    {
        var size = _table.Paged ? pageSize : long.MaxValue;
        if (_left is { } left && left < size) size = left;
        if (size <= 0) yield break;
        var skip = _skip;
        long sent = 0;
        object?[]? last = null;
        await foreach (var row in (_order.Count > 0 ? OrderedAsync(ct) : Matching(_afterKey, ct)).ConfigureAwait(false))
        {
            if (skip > 0) { skip--; continue; }
            if (sent == size)
            {
                // One more row than fits: there is a next page, unless $top asked for no more.
                var rest = _left - sent;
                if (rest is null or > 0)
                    page.Next = Write(_order.Count > 0 ? new { skip = _skip + sent, left = rest } : new { key = last!.Take(_table.KeyColumns), left = rest });
                yield break;
            }
            yield return last = row;
            sent++;
        }
    }

    /// <summary>All rows the filter lets through, whatever $top, $skip and the page say.</summary>
    public async Task<long> CountAsync(CancellationToken ct)
    {
        long n = 0;
        await foreach (var _ in Matching(null, ct).ConfigureAwait(false)) n++;
        return n;
    }

    private async IAsyncEnumerable<object?[]> Matching(object?[]? after, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var row in _table.Rows(after, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (_filter is null || _filter(row)) yield return row;
        }
    }

    private async IAsyncEnumerable<object?[]> OrderedAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var rows = new List<object?[]>();
        await foreach (var row in Matching(null, ct).ConfigureAwait(false)) rows.Add(row);
        var comparer = Comparer<object?>.Create(ODataFilter.Compare);
        // Equal rows stay in the order of their key, so the pages fit together.
        IOrderedEnumerable<object?[]>? ordered = null;
        foreach (var (value, descending) in _order)
            ordered = ordered is null ? descending ? rows.OrderByDescending(value, comparer) : rows.OrderBy(value, comparer)
                : descending ? ordered.ThenByDescending(value, comparer) : ordered.ThenBy(value, comparer);
        foreach (var row in ordered!) yield return row;
    }

    private object?[] Key(JsonElement[] parts)
    {
        if (parts.Length != _table.KeyColumns) throw new ODataRequestException(400, "The link to the next page is not valid. Load the table again.");
        return parts.Select((p, i) => ReportValue.Parse(p.ValueKind == JsonValueKind.String ? p.GetString() : p.GetRawText(), _table.Columns[i].Type)
            ?? throw new ODataRequestException(400, "The link to the next page is not valid. Load the table again.")).ToArray();
    }

    private static string Write(object token) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(token)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Token? Read(string text)
    {
        try
        {
            var b64 = text.Replace('-', '+').Replace('_', '/');
            return JsonSerializer.Deserialize<Token>(Encoding.UTF8.GetString(Convert.FromBase64String(b64 + new string('=', (4 - b64.Length % 4) % 4))), JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    /// <summary>Writes a value as OData JSON. Points in time carry the offset of this server, so they read as in TopFeed.</summary>
    public static void WriteValue(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null: json.WriteNullValue(); break;
            case string s: json.WriteStringValue(s); break;
            case long l: json.WriteNumberValue(l); break;
            case double d: json.WriteNumberValue(d); break;
            case bool b: json.WriteBooleanValue(b); break;
            case DateTimeOffset t: json.WriteStringValue(t.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)); break;
            case DateOnly day: json.WriteStringValue(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); break;
            default: throw new InvalidOperationException($"A value of type {value.GetType().Name} has no place in the feed.");
        }
    }
}
