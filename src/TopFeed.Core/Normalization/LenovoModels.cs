using System.Text.RegularExpressions;
using TopFeed.Core.Model;

namespace TopFeed.Core.Normalization;

/// <summary>
/// Lenovo gives a computer two models: the number of its configuration (21D8006XMZ) and the name people know (ThinkPad P15v
/// Gen 3). Windows has the number where other manufacturers have the name, so most tools report the number. Its first four
/// characters are the machine type, and all computers of a machine type have the same name.
/// </summary>
public static partial class LenovoModels
{
    public const string Manufacturer = "LENOVO";

    /// <summary>What some computers have in the place of the name.</summary>
    private static readonly HashSet<string> NoName = new(StringComparer.OrdinalIgnoreCase)
    {
        "Lenovo", "Lenovo Product", "ThinkPad", "ThinkCentre", "ThinkStation", "ThinkBook", "IdeaPad", "Invalid", "None", "Unknown", "Not Available", "Not Defined",
        "Not Specified", "Default string", "System Version", "System Product Name", "To be filled by O.E.M.",
    };

    /// <summary>The machine type of a model number: 21CB of 21CB000SMZ. Null for a name such as "ThinkPad T14 Gen 3".</summary>
    public static string? MachineType(string? model) => Normalized(model)?[..4];

    /// <summary>The model number in upper case, when the model of a Lenovo device is one and not a name.</summary>
    public static string? Number(string? manufacturer, string? model) =>
        ManufacturerNormalizer.Normalize(manufacturer) == Manufacturer ? Normalized(model) : null;

    /// <summary>True for a text that names a model, not a number or a placeholder.</summary>
    public static bool IsName(string? model) =>
        model?.Trim() is { Length: > 3 } m && m.Any(char.IsLetter) && !NoName.Contains(m) && Normalized(m) is null;

    /// <summary>Whether two model numbers can be those of one computer; null when one is missing. Some tools give only the beginning.</summary>
    public static bool? SameNumber(string? a, string? b) =>
        a is null || b is null ? null : a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);

    /// <summary>
    /// The names of machine types, from computers one source reports with the number and another one with the name. The name
    /// most of the computers have counts. What was learned before stays, also when the computer that had the name is gone.
    /// </summary>
    /// <param name="reports">The models of Lenovo devices by serial number.</param>
    /// <param name="rank">Which source counts for the model, the lowest first.</param>
    public static Dictionary<string, string> Learn(IEnumerable<(string Serial, SourceKind Source, string Model)> reports, Func<SourceKind, int> rank,
        IReadOnlyDictionary<string, string> known)
    {
        var votes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var computer in reports.GroupBy(r => r.Serial, StringComparer.Ordinal))
        {
            // Two machine types for one serial number: one of them is wrong, and nobody knows which.
            var types = computer.Select(r => MachineType(r.Model)).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToList();
            if (types.Count != 1) continue;
            var name = computer.Where(r => IsName(r.Model)).OrderBy(r => rank(r.Source)).ThenBy(r => r.Model, StringComparer.Ordinal).Select(r => r.Model.Trim()).FirstOrDefault();
            if (name is null) continue;
            if (!votes.TryGetValue(types[0], out var names)) votes[types[0]] = names = [];
            names.Add(name);
        }
        var learned = new Dictionary<string, string>(known, StringComparer.Ordinal);
        foreach (var (type, names) in votes)
            learned[type] = names.GroupBy(n => n, StringComparer.Ordinal).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key == known.GetValueOrDefault(type) ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
        return learned;
    }

    private static string? Normalized(string? model) => model?.Trim().ToUpperInvariant() is { } m && ModelNumber().IsMatch(m) ? m : null;

    /// <summary>The machine type alone, with the configuration (seven characters, on older computers), or with the country too (ten).</summary>
    [GeneratedRegex("^[0-9][0-9A-Z]{3}([0-9A-Z]{3}|[0-9A-Z]{6})?$")]
    private static partial Regex ModelNumber();
}

/// <summary>The names of Lenovo's machine types: learned from the fleet, or typed by an admin, which counts more.</summary>
public sealed class ModelNameBook
{
    public static readonly ModelNameBook Empty = new([], []);

    private readonly Dictionary<string, string> _learned, _typed;
    /// <summary>The typed name for a learned one, both as <see cref="ModelNormalizer.Family"/>: two names of one model.</summary>
    private readonly Dictionary<string, string> _alias = new(StringComparer.Ordinal);

    public ModelNameBook(IEnumerable<KeyValuePair<string, string>> learned, IEnumerable<KeyValuePair<string, string>> typed)
    {
        _learned = Clean(learned);
        _typed = Clean(typed);
        foreach (var (type, name) in _typed)
            if (_learned.TryGetValue(type, out var other) && ModelNormalizer.Family(other) is { } from && ModelNormalizer.Family(name) is { } to && from != to)
                _alias.TryAdd(from, to);
    }

    public IReadOnlyDictionary<string, string> Learned => _learned;
    public IReadOnlyDictionary<string, string> Typed => _typed;

    /// <summary>The names in use, by machine type.</summary>
    public IReadOnlyDictionary<string, string> Names =>
        _learned.Concat(_typed).GroupBy(n => n.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);

    /// <summary>The name for a model number or a machine type; null when there is none yet.</summary>
    public string? NameOf(string? number) => LenovoModels.MachineType(number) is { } type ? _typed.GetValueOrDefault(type) ?? _learned.GetValueOrDefault(type) : null;

    public bool IsTyped(string? number) => LenovoModels.MachineType(number) is { } type && _typed.ContainsKey(type);

    /// <summary>The model for people: the name where the model is a number with a known name, otherwise the model as it is.</summary>
    public string? Readable(string? manufacturer, string? model) => NameOf(LenovoModels.Number(manufacturer, model)) ?? model;

    /// <summary>The model for comparing two devices. The number, the learned and the typed name of a model give the same.</summary>
    public string? Family(string? manufacturer, string? model) =>
        ModelNormalizer.Family(Readable(manufacturer, model)) is { } family ? _alias.GetValueOrDefault(family, family) : null;

    private static Dictionary<string, string> Clean(IEnumerable<KeyValuePair<string, string>> names)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, name) in names)
            if (LenovoModels.MachineType(type) is { } key && !string.IsNullOrWhiteSpace(name)) clean[key] = name.Trim();
        return clean;
    }
}
