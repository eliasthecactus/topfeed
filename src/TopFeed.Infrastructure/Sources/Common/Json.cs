using System.Globalization;
using System.Text.Json;

namespace TopFeed.Infrastructure.Sources.Common;

/// <summary>Null-tolerant accessors for <see cref="JsonElement"/> payloads of external APIs.</summary>
internal static class Json
{
    public static JsonElement? Prop(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static string? Str(this JsonElement e, string name)
    {
        var v = e.Prop(name);
        if (v is null) return null;
        var s = v.Value.ValueKind switch
        {
            // Windows version resources can carry NUL characters, which no database column takes.
            JsonValueKind.String => v.Value.GetString()?.Replace("\0", ""),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.Value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static long? Long(this JsonElement e, string name)
    {
        var v = e.Prop(name);
        if (v is null) return null;
        if (v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetInt64(out var l)) return l;
        return v.Value.ValueKind == JsonValueKind.String && long.TryParse(v.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out l) ? l : null;
    }

    public static bool? Bool(this JsonElement e, string name)
    {
        var v = e.Prop(name);
        return v?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.Value.GetString(), out var b) => b,
            _ => null,
        };
    }

    public static DateTimeOffset? Date(this JsonElement e, string name) => ParseDate(e.Str(name));

    public static DateTimeOffset? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return null;
        // Graph reports "never" as 0001-01-01.
        return d.Year <= 1601 ? null : d;
    }

    public static IEnumerable<JsonElement> Array(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
}
