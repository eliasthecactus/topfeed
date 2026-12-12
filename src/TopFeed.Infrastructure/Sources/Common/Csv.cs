using System.Text;

namespace TopFeed.Infrastructure.Sources.Common;

/// <summary>Minimal RFC 4180 reader (quoted fields, escaped quotes, CRLF/LF). Rows are keyed by header, case-insensitive.</summary>
internal static class Csv
{
    public static async IAsyncEnumerable<IReadOnlyDictionary<string, string>> ReadAsync(
        TextReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        string[]? header = null;
        await foreach (var row in RowsAsync(reader, ct).ConfigureAwait(false))
        {
            if (header is null)
            {
                header = row.Select(h => h.Trim().TrimStart('﻿')).ToArray();
                continue;
            }
            if (row.Count == 1 && row[0].Length == 0) continue;
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Length && i < row.Count; i++) dict[header[i]] = row[i];
            yield return dict;
        }
    }

    private static async IAsyncEnumerable<List<string>> RowsAsync(TextReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var any = false;
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                any = true;
                if (inQuotes)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                    else if (c == '"') inQuotes = false;
                    else field.Append(c);
                }
                else if (c == '"' && field.Length == 0) inQuotes = true;
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
                else field.Append(c);
            }
            if (inQuotes) { field.Append('\n'); continue; }
            row.Add(field.ToString());
            field.Clear();
            yield return row;
            row = [];
            any = false;
        }
        if (any || field.Length > 0) { row.Add(field.ToString()); yield return row; }
    }
}
