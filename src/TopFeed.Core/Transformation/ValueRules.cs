using System.Globalization;
using System.Text.RegularExpressions;
using TopFeed.Core.Classification;
using TopFeed.Core.Model;

namespace TopFeed.Core.Transformation;

/// <summary>A field the user adds. Its key in the field map is <c>custom_</c> plus <see cref="Key"/>.</summary>
public sealed record CustomField
{
    /// <summary>Lower-case letters, digits and underscores, for example <c>risk_score</c>.</summary>
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Description { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public string FieldKey => CustomFields.Prefix + Key;
}

public static class CustomFields
{
    public const string Prefix = "custom_";
    public const int MaxKeyLength = 40;
    public const int MaxValueLength = 1000;
    private static readonly Regex KeyPattern = new("^[a-z0-9_]{1,40}$", RegexOptions.CultureInvariant);

    public static bool IsCustom(string fieldKey) => fieldKey.StartsWith(Prefix, StringComparison.Ordinal);
    public static bool IsValidKey(string? key) => key is not null && KeyPattern.IsMatch(key);

    /// <summary>Turns a name into a key: "Risk score" becomes "risk_score".</summary>
    public static string KeyFrom(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant()
                .Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss"), "[^a-z0-9]+", "_").Trim('_');
        return s.Length > MaxKeyLength ? s[..MaxKeyLength].TrimEnd('_') : s;
    }
}

public enum ValueStepKind { Extract, Replace, Before, After, Map, Combine, Upper, Lower, Title, Trim, Default }

public sealed record MapEntry
{
    public string From { get; init; } = "";
    public string To { get; init; } = "";
}

/// <summary>A further capture group of an extract step and the field it is written to.</summary>
public sealed record GroupTarget
{
    public int Group { get; init; } = 2;
    public string Field { get; init; } = "";
}

/// <summary>One step of a value rule. Each step changes the current value; which properties count depends on <see cref="Kind"/>.</summary>
public sealed record ValueStep
{
    public ValueStepKind Kind { get; init; } = ValueStepKind.Extract;
    /// <summary>Extract: regular expression (group 1 becomes the value). Replace: text or pattern to find. Before/After: separator.</summary>
    public string Pattern { get; init; } = "";
    /// <summary>Replace: replacement. Combine: template with {field} placeholders and {value}. Default: the value for an empty one.</summary>
    public string With { get; init; } = "";
    /// <summary>
    /// Replace: <see cref="Pattern"/> is a regular expression. Map: every entry is a regular expression (its "becomes" may
    /// use groups such as $1); otherwise an entry may use the wildcards * and ?.
    /// </summary>
    public bool IsRegex { get; init; }
    /// <summary>Extract: other capture groups written to other fields, for example group 2 to the OS build.</summary>
    public List<GroupTarget> Groups { get; init; } = [];
    /// <summary>Map: lookup table, compared without regard to case. An exact entry wins, then the first entry that matches.</summary>
    public List<MapEntry> Map { get; init; } = [];
    /// <summary>Map: value for anything not in the table; empty keeps the value.</summary>
    public string Otherwise { get; init; } = "";
}

/// <summary>
/// Changes a value of a source record before the records are merged, for example "11 (26200)" into OS version 11
/// and OS build 26200. Rules run in order, each on the result of the ones before.
/// </summary>
public sealed record ValueRule
{
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    /// <summary>The source the rule applies to; null for every source.</summary>
    public SourceKind? Source { get; init; }
    /// <summary>The field read.</summary>
    public string Field { get; init; } = FieldKeys.OsVersion;
    /// <summary>The field written; empty writes back to <see cref="Field"/>.</summary>
    public string Target { get; init; } = "";
    /// <summary>All must hold; they test the record's values (and "source").</summary>
    public List<RuleCondition> Conditions { get; init; } = [];
    public List<ValueStep> Steps { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore] public string TargetField => string.IsNullOrWhiteSpace(Target) ? Field : Target;
}

/// <summary>What a rule did to one field of a record.</summary>
public sealed record ValueChange(int RuleIndex, string RuleName, string Field, string? Before, string? After);

public static class ValueRuleEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly Regex Placeholder = new(@"\{([a-z0-9_]+)\}", RegexOptions.CultureInvariant);

    /// <summary>Fields a rule must not write: they carry the identity that matching rests on.</summary>
    public static readonly IReadOnlySet<string> ProtectedFields = new HashSet<string>(StringComparer.Ordinal) { FieldKeys.Hostname, FieldKeys.Serial };

    /// <summary>Applies the rules to the record's fields. Returns the record unchanged (same instance) when no rule changed anything.</summary>
    public static (SourceRecord Record, IReadOnlyList<ValueChange> Changes) Apply(IReadOnlyList<ValueRule> rules, SourceRecord record)
    {
        if (rules.Count == 0) return (record, []);
        var fields = new Dictionary<string, FieldValue>(record.Fields, StringComparer.Ordinal);
        var changes = new List<ValueChange>();
        string? Get(string key) => key == RuleFields.Source ? record.Source.ToString() : fields.TryGetValue(key, out var v) ? v.Value : null;
        DateTimeOffset? At(string key) => fields.TryGetValue(key, out var v) ? v.SourceUpdatedAt : null;

        void Set(int index, ValueRule rule, string key, string? value, DateTimeOffset? at)
        {
            if (ProtectedFields.Contains(key) || key == RuleFields.Source) return;
            value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (value is { Length: > CustomFields.MaxValueLength }) value = value[..CustomFields.MaxValueLength];
            var before = Get(key);
            if (before == value) return;
            if (value is null) fields.Remove(key);
            else fields[key] = new FieldValue(value, at);
            changes.Add(new ValueChange(index, rule.Name, key, before, value));
        }

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (!rule.Enabled || rule.Steps.Count == 0 || string.IsNullOrWhiteSpace(rule.Field)) continue;
            if (rule.Source is { } src && src != record.Source) continue;
            if (!rule.Conditions.All(c => TemplateRuleEngine.Holds(c, Get(c.Field) is { } v ? [v] : []))) continue;

            var at = At(rule.Field);
            var value = Get(rule.Field);
            var extra = new List<(string Field, string? Value)>();
            foreach (var step in rule.Steps)
                value = Run(step, value, Get, extra);
            Set(i, rule, rule.TargetField, value, at);
            foreach (var (field, v) in extra) Set(i, rule, field, v, at);
        }
        return changes.Count == 0 ? (record, changes) : (record with { Fields = fields }, changes);
    }

    private static string? Run(ValueStep step, string? value, Func<string, string?> get, List<(string, string?)> extra)
    {
        switch (step.Kind)
        {
            case ValueStepKind.Extract:
            {
                if (value is null || string.IsNullOrEmpty(step.Pattern)) return value;
                var m = TryMatch(value, step.Pattern);
                if (m is null || !m.Success) return value;
                foreach (var g in step.Groups.Where(g => !string.IsNullOrWhiteSpace(g.Field) && g.Group > 0 && g.Group < m.Groups.Count))
                    extra.Add((g.Field, m.Groups[g.Group].Success ? m.Groups[g.Group].Value : null));
                return m.Groups.Count > 1 ? (m.Groups[1].Success ? m.Groups[1].Value : null) : m.Value;
            }
            case ValueStepKind.Replace:
                if (value is null || string.IsNullOrEmpty(step.Pattern)) return value;
                if (!step.IsRegex) return value.Replace(step.Pattern, step.With, StringComparison.OrdinalIgnoreCase);
                try { return Regex.Replace(value, step.Pattern, step.With, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout); }
                catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return value; }
            case ValueStepKind.Before:
            {
                if (value is null || string.IsNullOrEmpty(step.Pattern)) return value;
                var i = value.IndexOf(step.Pattern, StringComparison.OrdinalIgnoreCase);
                return i < 0 ? value : value[..i];
            }
            case ValueStepKind.After:
            {
                if (value is null || string.IsNullOrEmpty(step.Pattern)) return value;
                var i = value.LastIndexOf(step.Pattern, StringComparison.OrdinalIgnoreCase);
                return i < 0 ? value : value[(i + step.Pattern.Length)..];
            }
            case ValueStepKind.Map:
            {
                var input = value?.Trim() ?? "";
                var exact = step.Map.FirstOrDefault(e => string.Equals(e.From.Trim(), input, StringComparison.OrdinalIgnoreCase));
                if (exact is not null) return exact.To;
                foreach (var e in step.Map)
                {
                    if (string.IsNullOrWhiteSpace(e.From)) continue;
                    if (step.IsRegex)
                    {
                        if (TryMatch(input, e.From) is { Success: true } m) return Substitute(m, e.To);
                    }
                    else if (IsWildcard(e.From) && TryMatch(input, WildcardPattern(e.From.Trim())) is { Success: true }) return e.To;
                }
                return string.IsNullOrWhiteSpace(step.Otherwise) ? value : step.Otherwise;
            }
            case ValueStepKind.Combine:
            {
                var current = value;
                return Placeholder.Replace(step.With, m => m.Groups[1].Value == "value" ? current ?? "" : get(m.Groups[1].Value) ?? "")
                    .Trim() is { Length: > 0 } s ? CollapseSpaces(s) : null;
            }
            case ValueStepKind.Upper: return value?.ToUpperInvariant();
            case ValueStepKind.Lower: return value?.ToLowerInvariant();
            case ValueStepKind.Title: return value is null ? null : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant());
            case ValueStepKind.Trim: return value is null ? null : CollapseSpaces(value.Trim());
            case ValueStepKind.Default: return string.IsNullOrWhiteSpace(value) ? step.With : value;
            default: return value;
        }
    }

    private static string CollapseSpaces(string s) => Regex.Replace(s, @"\s{2,}", " ");

    private static bool IsWildcard(string s) => s.Contains('*') || s.Contains('?');

    /// <summary>A wildcard entry as a regular expression over the whole value: * is any text, ? one character.</summary>
    private static string WildcardPattern(string s) => "^" + Regex.Escape(s).Replace("\\*", ".*").Replace("\\?", ".") + "$";

    /// <summary>The "becomes" text with $1, ${name} and so on filled in from the match.</summary>
    private static string Substitute(Match m, string to)
    {
        if (!to.Contains('$')) return to;
        try { return m.Result(to); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return to; }
    }

    private static Match? TryMatch(string value, string pattern)
    {
        try { return Regex.Match(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout); }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return null; }
    }

    /// <summary>Number of capture groups of a pattern, or null when it is not valid.</summary>
    public static int? GroupCount(string pattern)
    {
        try { return new Regex(pattern, RegexOptions.None, RegexTimeout).GetGroupNumbers().Length - 1; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Problems with a rule, empty when it is fine.</summary>
    public static IReadOnlyList<string> Validate(ValueRule rule)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rule.Field)) errors.Add("Choose the value the rule reads.");
        if (ProtectedFields.Contains(rule.TargetField)) errors.Add("The hostname and the serial number cannot be changed by a rule: matching relies on them.");
        if (rule.Steps.Count == 0) errors.Add("Add at least one step.");
        foreach (var c in rule.Conditions) if (TemplateRuleEngine.Validate(c) is { } e) errors.Add(e);
        foreach (var s in rule.Steps)
        {
            switch (s.Kind)
            {
                case ValueStepKind.Extract:
                    if (string.IsNullOrWhiteSpace(s.Pattern)) errors.Add("Extract: enter a pattern.");
                    else if (GroupCount(s.Pattern) is not { } n) errors.Add("Extract: the pattern is not a valid regular expression.");
                    else
                        foreach (var g in s.Groups)
                        {
                            if (g.Group < 2 || g.Group > n) errors.Add($"Extract: the pattern has no group {g.Group}.");
                            if (ProtectedFields.Contains(g.Field)) errors.Add("Extract: the hostname and the serial number cannot be written.");
                        }
                    break;
                case ValueStepKind.Replace when string.IsNullOrEmpty(s.Pattern):
                    errors.Add("Replace: enter the text to find.");
                    break;
                case ValueStepKind.Replace when s.IsRegex && GroupCount(s.Pattern) is null:
                    errors.Add("Replace: the pattern is not a valid regular expression.");
                    break;
                case ValueStepKind.Before or ValueStepKind.After when string.IsNullOrEmpty(s.Pattern):
                    errors.Add("Enter the separator.");
                    break;
                case ValueStepKind.Map when s.Map.Count == 0:
                    errors.Add("Map: add at least one entry.");
                    break;
                case ValueStepKind.Map when s.IsRegex:
                    foreach (var e in s.Map.Where(e => !string.IsNullOrWhiteSpace(e.From) && GroupCount(e.From) is null))
                        errors.Add($"Map: '{e.From}' is not a valid regular expression.");
                    break;
                case ValueStepKind.Combine when string.IsNullOrWhiteSpace(s.With):
                    errors.Add("Combine: enter the text, for example {manufacturer} {model}.");
                    break;
            }
        }
        return errors;
    }
}
