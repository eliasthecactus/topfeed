using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TopFeed.Sources.Storage;

/// <summary>How TopFeed writes and reads the values it stores as JSON.</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The value as JSON for a jsonb column. PostgreSQL stores no NUL character there and would refuse everything saved
    /// with it, so NULs are left out: sources pass on file versions and names that contain some.
    /// </summary>
    public static string Write<T>(T value) => WithoutNul(JsonSerializer.Serialize(value, Options));

    private static string WithoutNul(string json) =>
        json.Contains(@"\u0000", StringComparison.Ordinal) ? EscapeRegex.Replace(json, m => m.Value == @"\u0000" ? "" : m.Value) : json;

    // One escape after the other, so that an escaped backslash followed by the text "u0000" is not taken for a NUL.
    private static readonly Regex EscapeRegex = new(@"\\(?:u[0-9a-fA-F]{4}|.)", RegexOptions.CultureInvariant);

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
    public static T? TryRead<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, Options); } catch (JsonException) { return null; }
    }
}
