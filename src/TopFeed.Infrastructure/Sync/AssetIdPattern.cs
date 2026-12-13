using System.Text.RegularExpressions;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// The Asset-ID (TOPdesk's asset name) of a new asset from a pattern on the TOPdesk mapping page, for example
/// <c>SW-{product} {version}</c> or <c>PC-{serial}</c>. A placeholder is a TopFeed value in braces, any case.
/// </summary>
public static partial class AssetIdPattern
{
    /// <summary>
    /// The pattern with its placeholders filled in, or null when the pattern is empty or a placeholder has no value (then
    /// the default name is used, so "PC-{serial}" never gives "PC-" for every machine without a serial number: the hostname for
    /// hardware, TOPdesk's numbering or "product version" for software).
    /// </summary>
    public static string? Expand(string? pattern, Func<string, string?> value)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;
        var missing = false;
        var result = Placeholder().Replace(pattern.Trim(), m =>
        {
            var v = value(Key(m.Groups[1].Value))?.Trim();
            if (string.IsNullOrEmpty(v)) missing = true;
            return v ?? "";
        });
        result = Spaces().Replace(result, " ").Trim();
        return missing || result.Length == 0 ? null : result;
    }

    /// <summary>The TopFeed field key a placeholder stands for: lower case, and {serial} for the serial number.</summary>
    public static string Key(string placeholder)
    {
        var k = placeholder.Trim().ToLowerInvariant();
        return k is "serial" or "serialnumber" ? Core.Model.FieldKeys.Serial : k;
    }

    /// <summary>The placeholders a pattern uses, as written (for the mapping page).</summary>
    public static IReadOnlyList<string> Placeholders(string? pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? [] : Placeholder().Matches(pattern).Select(m => m.Groups[1].Value.Trim()).ToList();

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Placeholder();
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
