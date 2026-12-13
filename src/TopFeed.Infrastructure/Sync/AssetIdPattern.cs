using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// The Asset-ID (TOPdesk's asset name) of a new asset from a pattern on the TOPdesk mapping page. Text outside braces
/// stays as it is; a placeholder in braces is a TopFeed value, cut and changed by what follows its name:
/// <list type="bullet">
/// <item><c>{hostname}</c>: the value. Names are case-insensitive; <c>{serial}</c> is the serial number.</item>
/// <item><c>{product[3]}</c> the first 3 characters, <c>{serial[-6]}</c> the last 6, <c>{hostname[2:5]}</c> the 2nd to
/// the 5th, <c>{hostname[4:]}</c> from the 4th on.</item>
/// <item><c>{model|upper}</c> filters after <c>|</c>, one after another: upper, lower, nospace, alnum, word (the first
/// word), before:X and after:X (the text before or after the first X), replace:X:Y, default:X (when empty).</item>
/// <item><c>{counter}</c> or <c>{counter:5}</c> (at least 5 digits, with leading zeros): the next free number among the
/// Asset-IDs that the rest of the pattern gives (see <see cref="AssetIdNumbering"/>).</item>
/// </list>
/// </summary>
public static partial class AssetIdPattern
{
    public const string Counter = "counter";
    private static readonly string[] Filters = ["upper", "lower", "nospace", "alnum", "word", "before", "after", "replace", "default"];

    /// <summary>One placeholder of a pattern.</summary>
    public sealed record Part(string Raw, string Name, int? Start, int? End, int? Last, IReadOnlyList<(string Name, string[] Args)> Filters, int CounterWidth)
    {
        public bool IsCounter => Name == Counter;
    }

    /// <summary>The placeholders of a pattern, or the reason it cannot be read.</summary>
    public static (IReadOnlyList<Part> Parts, string? Error) Parse(string? pattern)
    {
        var parts = new List<Part>();
        if (string.IsNullOrWhiteSpace(pattern)) return (parts, null);
        if (pattern.Count(c => c == '{') != pattern.Count(c => c == '}')) return (parts, "A brace is not closed.");
        foreach (Match m in Placeholder().Matches(pattern))
        {
            var (part, error) = ParsePart(m.Groups[1].Value);
            if (error is not null) return (parts, $"{{{m.Groups[1].Value}}}: {error}");
            parts.Add(part!);
        }
        if (parts.Count(p => p.IsCounter) > 1) return (parts, "Use {counter} once.");
        return (parts, null);
    }

    private static (Part?, string?) ParsePart(string raw)
    {
        var pieces = raw.Split('|');
        var head = HeadSyntax().Match(pieces[0].Trim());
        if (!head.Success) return (null, "write a value name, optionally followed by [3], [-3] or [2:5].");
        var name = Key(head.Groups["name"].Value);
        int? start = null, end = null, last = null;
        var width = 0;
        if (head.Groups["a"].Success)
        {
            var a = int.Parse(head.Groups["a"].Value, CultureInfo.InvariantCulture);
            if (head.Groups["colon"].Success)
            {
                if (a < 1) return (null, "a range starts at 1, as in [2:5].");
                start = a;
                if (head.Groups["b"].Success)
                {
                    end = int.Parse(head.Groups["b"].Value, CultureInfo.InvariantCulture);
                    if (end < start) return (null, "the end of a range is before its start.");
                }
            }
            else if (a > 0) { start = 1; end = a; }
            else if (a < 0) last = -a;
            else return (null, "[0] gives nothing.");
        }
        if (head.Groups["width"].Success)
        {
            if (name != Counter) return (null, "only {counter} takes a number of digits, as in {counter:5}.");
            width = int.Parse(head.Groups["width"].Value, CultureInfo.InvariantCulture);
            if (width is < 1 or > 12) return (null, "the counter has 1 to 12 digits.");
        }
        if (name == Counter && (start is not null || last is not null || pieces.Length > 1))
            return (null, "the counter takes no range or filter, only a number of digits, as in {counter:5}.");
        var filters = new List<(string, string[])>();
        foreach (var f in pieces.Skip(1))
        {
            var bits = f.Split(':');
            var fname = bits[0].Trim().ToLowerInvariant();
            if (!Filters.Contains(fname)) return (null, $"unknown filter \"{bits[0].Trim()}\". Use {string.Join(", ", Filters)}.");
            var args = bits.Skip(1).ToArray();
            var need = fname switch { "before" or "after" or "default" => 1, "replace" => 2, _ => 0 };
            if (fname == "replace" && args.Length == 1) args = [args[0], ""];
            if (args.Length != need || (need > 0 && fname != "default" && args[0].Length == 0))
                return (null, need == 0 ? $"\"{fname}\" takes no value." : fname == "replace" ? "write replace:X:Y." : $"write {fname}:X.");
            filters.Add((fname, args));
        }
        return (new Part(raw, name, start, end, last, filters, width), null);
    }

    /// <summary>The TopFeed field key a placeholder stands for: lower case, and {serial} for the serial number.</summary>
    public static string Key(string placeholder)
    {
        var k = placeholder.Trim().ToLowerInvariant();
        return k is "serial" or "serialnumber" ? Core.Model.FieldKeys.Serial : k;
    }

    /// <summary>The value of one placeholder: cut, then the filters in order. Empty when the value is missing.</summary>
    public static string Apply(Part part, string? value)
    {
        var v = (value ?? "").Trim();
        if (part.Last is { } last) v = v.Length <= last ? v : v[^last..];
        else if (part.Start is { } start)
        {
            var from = Math.Min(start - 1, v.Length);
            var to = part.End is { } end ? Math.Min(end, v.Length) : v.Length;
            v = to > from ? v[from..to] : "";
        }
        foreach (var (name, args) in part.Filters)
        {
            v = name switch
            {
                "upper" => v.ToUpperInvariant(),
                "lower" => v.ToLowerInvariant(),
                "nospace" => Whitespace().Replace(v, ""),
                "alnum" => new string(v.Where(char.IsLetterOrDigit).ToArray()),
                "word" => v.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                "before" => v.IndexOf(args[0], StringComparison.OrdinalIgnoreCase) is var i and >= 0 ? v[..i] : v,
                "after" => v.IndexOf(args[0], StringComparison.OrdinalIgnoreCase) is var j and >= 0 ? v[(j + args[0].Length)..] : v,
                "replace" => v.Replace(args[0], args[1], StringComparison.OrdinalIgnoreCase),
                "default" => v.Length == 0 ? args[0] : v,
                _ => v,
            };
        }
        return v.Trim();
    }

    /// <summary>
    /// The pattern with its placeholders filled in, or null when the pattern is empty, cannot be read, or a placeholder
    /// has no value (then the default name is used, so "PC-{serial}" never gives "PC-" for every machine without a
    /// serial number: the hostname for hardware, TOPdesk's numbering or "product version" for software).
    /// <paramref name="counter"/> is the number for {counter}; without one the pattern must not use it.
    /// <paramref name="maxLength"/>: a longer result is cut in its longest value, which then ends in "…".
    /// </summary>
    public static string? Expand(string? pattern, Func<string, string?> value, long? counter = null, int? maxLength = null)
    {
        var (parts, error) = Parse(pattern);
        if (error is not null || string.IsNullOrWhiteSpace(pattern)) return null;
        var values = new List<string>();
        foreach (var p in parts)
        {
            if (p.IsCounter)
            {
                if (counter is not { } n) return null;
                values.Add(n.ToString(CultureInfo.InvariantCulture).PadLeft(p.CounterWidth, '0'));
                continue;
            }
            var v = Apply(p, value(p.Name));
            if (v.Length == 0) return null;
            values.Add(v);
        }
        string Build()
        {
            var i = 0;
            return Spaces().Replace(Placeholder().Replace(pattern.Trim(), _ => values[i++]), " ").Trim();
        }
        var result = Build();
        if (maxLength is { } max && result.Length > max)
        {
            // Cut the longest value (never the counter), keeping the rest whole.
            var cut = Enumerable.Range(0, parts.Count).Where(i => !parts[i].IsCounter).OrderByDescending(i => values[i].Length).FirstOrDefault(-1);
            if (cut < 0) return result[..max];
            var keep = values[cut].Length - (result.Length - max) - 1;
            if (keep < 1) return result[..Math.Max(1, max - 1)].TrimEnd() + "…";
            values[cut] = values[cut][..keep].TrimEnd() + "…";
            result = Build();
            if (result.Length > max) result = result[..Math.Max(1, max - 1)].TrimEnd() + "…";
        }
        return result.Length == 0 ? null : result;
    }

    public static bool HasCounter(string? pattern) => Parse(pattern) is { Error: null } r && r.Parts.Any(p => p.IsCounter);

    /// <summary>
    /// For a pattern with {counter}: the text before and after the number for one asset's values, and a regex that finds
    /// the number in an Asset-ID of that form. Null when a value is missing (no Asset-ID from the pattern then).
    /// </summary>
    public static (string Prefix, string Suffix, Regex Match)? CounterForm(string? pattern, Func<string, string?> value)
    {
        const long Marker = 7_301_597_315_317;   // a number no pattern value contains
        var expanded = Expand(pattern, value, Marker);
        if (expanded is null) return null;
        var (parts, _) = Parse(pattern);
        var marker = Marker.ToString(CultureInfo.InvariantCulture).PadLeft(parts.First(p => p.IsCounter).CounterWidth, '0');
        var at = expanded.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var prefix = expanded[..at];
        var suffix = expanded[(at + marker.Length)..];
        return (prefix, suffix, new Regex("^" + Regex.Escape(prefix) + @"(\d+)" + Regex.Escape(suffix) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    /// <summary>
    /// What is wrong with a pattern for the mapping page, or null. <paramref name="known"/> are the value names it may use
    /// (as written in braces); null allows every name in <paramref name="fieldKeys"/>.
    /// </summary>
    public static string? Validate(string? pattern, IReadOnlyCollection<string>? known, IReadOnlyCollection<string> fieldKeys)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;
        var (parts, error) = Parse(pattern);
        if (error is not null) return error;
        if (parts.Count == 0) return "Use at least one value in braces, for example {hostname} or {counter}: a fixed text would give every asset the same Asset-ID.";
        var unknown = parts.Where(p => !p.IsCounter && (known is null
                ? !fieldKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase)
                : !known.Select(Key).Contains(p.Name, StringComparer.OrdinalIgnoreCase)))
            .Select(p => "{" + p.Raw + "}").ToList();
        if (unknown.Count > 0)
            return $"Unknown value {string.Join(", ", unknown)}. Use {string.Join(", ", (known ?? ["hostname", "serial", "manufacturer", "model"]).Select(n => "{" + n + "}"))}" +
                   (known is null ? ", another TopFeed value or {counter}." : " or {counter}.");
        return null;
    }

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Placeholder();
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
    [GeneratedRegex(@"^(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\[\s*(?<a>-?\d+)\s*(?<colon>:\s*(?<b>\d+)?)?\s*\])?\s*(?::\s*(?<width>\d+))?$")]
    private static partial Regex HeadSyntax();
}
