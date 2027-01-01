using System.Text.Json;

namespace TopFeed.Host.Components.Shared;

/// <summary>JSON display helpers for before/after views.</summary>
public static class JsonView
{
    // Shown as text, which the page encodes itself: "&" and "+" need no \u0026 and \u002B.
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public sealed record DiffRow(string Key, string? Before, string? After)
    {
        public bool Changed => !string.Equals(Before, After, StringComparison.Ordinal);
    }

    /// <summary>Key-level diff of two flat JSON objects; null when either side is not an object.</summary>
    public static List<DiffRow>? Diff(string? before, string? after)
    {
        var b = Obj(before);
        var a = Obj(after);
        if (b is null || a is null || (b.Count == 0 && a.Count == 0)) return null;
        return b.Keys.Union(a.Keys).Order(StringComparer.Ordinal).Select(k => new DiffRow(k, b.GetValueOrDefault(k), a.GetValueOrDefault(k))).ToList();
    }

    public static string Pretty(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "(none)";
        try
        {
            using var doc = JsonDocument.Parse(s);
            return JsonSerializer.Serialize(doc.RootElement, Readable);
        }
        catch (JsonException)
        {
            return s;
        }
    }

    private static Dictionary<string, string?>? Obj(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return [];
        try
        {
            using var doc = JsonDocument.Parse(s);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name,
                p => p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Null => null,
                    _ => p.Value.GetRawText(),
                });
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
