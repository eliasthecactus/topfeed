using System.Text;
using System.Text.RegularExpressions;

namespace TopFeed.Infrastructure.Search;

/// <summary>One word of a search, and what else it can be than text.</summary>
/// <param name="Text">The word as it was typed.</param>
/// <param name="IsIp">It can be an IP address or the start of one: "10.1.2.3", "10.1.", "fe80::1".</param>
/// <param name="Mac">The hexadecimal digits when it can be a MAC address or a part of one, whatever separates them; else null.</param>
public sealed partial record SearchWord(string Text, bool IsIp, string? Mac)
{
    public const int MinLength = 2, MaxLength = 200, MaxWords = 8;

    /// <summary>The words of what somebody typed. Empty when it is too short to search for.</summary>
    /// <param name="minLength">1 for a list that somebody filters; a search over everything needs more to be of use.</param>
    public static IReadOnlyList<SearchWord> Parse(string? query, int minLength = MinLength)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        // PostgreSQL takes no NUL character and no half of a surrogate pair. Other control characters come along when a value is copied.
        var clean = new StringBuilder();
        foreach (var rune in query.EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar || Rune.IsControl(rune)) clean.Append(' ');
            else clean.Append(rune.ToString());
            if (clean.Length >= MaxLength) break;
        }
        var text = clean.ToString().Trim();
        return text.Length < minLength ? []
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxWords).Select(Of).ToList();
    }

    private static SearchWord Of(string word) => new(word, Ipv4().IsMatch(word) || Ipv6().IsMatch(word), MacDigits(word));

    private static string? MacDigits(string word)
    {
        // Without separators at least one digit: "facade" is a word, not half a MAC address.
        if (!MacWithSeparators().IsMatch(word) && !(MacPlain().IsMatch(word) && word.Any(char.IsAsciiDigit))) return null;
        return new string(word.Where(char.IsAsciiHexDigit).ToArray()).ToLowerInvariant();
    }

    [GeneratedRegex(@"^\d{1,3}\.(\d{1,3}\.){0,2}\d{0,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4();

    [GeneratedRegex("^(?=.*:.*:)[0-9a-f:]{3,39}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6();

    // AA:BB:CC, AA-BB-CC-DD-EE-FF and Cisco's aabb.ccdd.eeff; at least three bytes, which is the maker.
    [GeneratedRegex(@"^([0-9a-f]{2}[:-]){2,5}[0-9a-f]{2}$|^[0-9a-f]{4}(\.[0-9a-f]{4}){1,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MacWithSeparators();

    [GeneratedRegex("^[0-9a-f]{6,12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MacPlain();
}
