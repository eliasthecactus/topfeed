using System.Text.RegularExpressions;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Classification;

public enum ConditionOperator { Is, IsNot, Contains, NotContains, StartsWith, Matches, IsEmpty, IsNotEmpty }

/// <summary>One test on a device value, for example "chassis type is notebook".</summary>
public sealed record RuleCondition
{
    /// <summary>A field key (see <see cref="Model.FieldKeys"/>) or one of <see cref="RuleFields"/>.</summary>
    public string Field { get; init; } = Model.FieldKeys.ChassisType;
    public ConditionOperator Operator { get; init; } = ConditionOperator.Is;
    public string Value { get; init; } = "";
}

/// <summary>How many parts of a group (its conditions and the groups in it) must hold.</summary>
public enum ConditionMode { All, Any, None }

/// <summary>
/// Conditions combined with "and", "or" or "none of", and groups of them inside: "virtual machine is yes, and any of
/// (operating system contains Windows 10, operating system contains Windows 11)".
/// </summary>
public record ConditionGroup
{
    public ConditionMode Mode { get; init; } = ConditionMode.All;
    public List<RuleCondition> Conditions { get; init; } = [];
    public List<ConditionGroup> Groups { get; init; } = [];
}

/// <summary>
/// Template routing: when the conditions hold, the device belongs in <see cref="Template"/>. Up to 0.18 a rule was a list of
/// conditions that all had to hold; read from there, it is the same rule.
/// </summary>
public sealed record TemplateRule : ConditionGroup
{
    /// <summary>Key of the hardware template the device goes to.</summary>
    public string Template { get; init; } = "";
    /// <summary>
    /// Whether an asset that is in another template raises a "Wrong template" alert. Off: the rule only decides where
    /// new assets go.
    /// </summary>
    public bool Flag { get; init; } = true;
}

/// <summary>Values a rule can test besides the merged fields.</summary>
public static class RuleFields
{
    /// <summary>The sources that report the device (PushAgent, Intune, ...).</summary>
    public const string Source = "source";
    /// <summary>The type TopFeed derives from the data: computer, server, phone, tablet, ot, network or iot.</summary>
    public const string Type = "topfeed_type";
}

public sealed record RuleMatch(int Index, TemplateRule Rule);

/// <summary>Evaluates template routing in order; the first rule that holds wins.</summary>
public static class TemplateRuleEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    /// <param name="values">All values a field has. A device has one merged value; an unknown device may have one per record.</param>
    /// <param name="templateExists">Rules pointing to a template that no longer exists are skipped.</param>
    public static RuleMatch? FirstMatch(IReadOnlyList<TemplateRule> rules, Func<string, IReadOnlyList<string>> values, Func<string, bool>? templateExists = null)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (HasEmptyGroup(rule) || string.IsNullOrWhiteSpace(rule.Template)) continue;
            if (templateExists is not null && !templateExists(rule.Template)) continue;
            if (Holds(rule, values)) return new(i, rule);
        }
        return null;
    }

    public static bool Holds(ConditionGroup g, Func<string, IReadOnlyList<string>> values)
    {
        var parts = g.Conditions.Select(c => Holds(c, values(c.Field))).Concat(g.Groups.Select(s => Holds(s, values)));
        return g.Mode switch
        {
            ConditionMode.Any => parts.Any(holds => holds),
            ConditionMode.None => !parts.Any(holds => holds),
            _ => parts.All(holds => holds),
        };
    }

    /// <summary>
    /// Whether the group, or one inside it, has nothing to test. "All of nothing" would hold for every device, so a rule
    /// with such a group is skipped, and the page does not save it.
    /// </summary>
    public static bool HasEmptyGroup(ConditionGroup g) => g.Conditions.Count + g.Groups.Count == 0 || g.Groups.Any(HasEmptyGroup);

    public static bool IsValid(ConditionGroup g) => !HasEmptyGroup(g) && ConditionsOf(g).All(c => Validate(c) is null);

    private static IEnumerable<RuleCondition> ConditionsOf(ConditionGroup g) => g.Conditions.Concat(g.Groups.SelectMany(ConditionsOf));

    public static bool Holds(RuleCondition c, IReadOnlyList<string> values)
    {
        var vs = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();
        var want = c.Value.Trim();
        if (c.Field != Model.FieldKeys.OsName || !NeedsValue(c.Operator)) return Holds(c.Operator, vs, want);

        // The records have the name as their source writes it, a merged device in the one spelling, and a rule either way.
        vs = vs.Concat(vs.Select(OsNames.Full)).ToList();
        vs.AddRange(vs.Where(v => v.StartsWith("Windows", StringComparison.OrdinalIgnoreCase)).Select(v => "Microsoft " + v).ToList());
        if (c.Operator == ConditionOperator.Matches) return Holds(c.Operator, vs, want);
        return c.Operator is ConditionOperator.IsNot or ConditionOperator.NotContains
            ? Holds(c.Operator, vs, want) && Holds(c.Operator, vs, OsNames.Full(want))
            : Holds(c.Operator, vs, want) || Holds(c.Operator, vs, OsNames.Full(want));
    }

    private static bool Holds(ConditionOperator op, List<string> vs, string want)
    {
        return op switch
        {
            ConditionOperator.Is => vs.Any(v => v.Equals(want, StringComparison.OrdinalIgnoreCase)),
            ConditionOperator.IsNot => !vs.Any(v => v.Equals(want, StringComparison.OrdinalIgnoreCase)),
            ConditionOperator.Contains => vs.Any(v => v.Contains(want, StringComparison.OrdinalIgnoreCase)),
            ConditionOperator.NotContains => !vs.Any(v => v.Contains(want, StringComparison.OrdinalIgnoreCase)),
            ConditionOperator.StartsWith => vs.Any(v => v.StartsWith(want, StringComparison.OrdinalIgnoreCase)),
            ConditionOperator.Matches => vs.Any(v => IsMatch(v, want)),
            ConditionOperator.IsEmpty => vs.Count == 0,
            ConditionOperator.IsNotEmpty => vs.Count > 0,
            _ => false,
        };
    }

    /// <summary>Whether the operator compares with a value (the empty checks do not).</summary>
    public static bool NeedsValue(ConditionOperator op) => op is not (ConditionOperator.IsEmpty or ConditionOperator.IsNotEmpty);

    /// <summary>Problem with a condition, or null when it is fine.</summary>
    public static string? Validate(RuleCondition c)
    {
        if (string.IsNullOrWhiteSpace(c.Field)) return "Choose a value to test.";
        if (!NeedsValue(c.Operator)) return null;
        if (string.IsNullOrWhiteSpace(c.Value)) return "Enter a value.";
        if (c.Operator != ConditionOperator.Matches) return null;
        try { _ = new Regex(c.Value, RegexOptions.IgnoreCase, RegexTimeout); return null; }
        catch (ArgumentException ex) { return "Not a valid regular expression: " + ex.Message; }
    }

    private static bool IsMatch(string value, string pattern)
    {
        try { return Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout); }
        catch (ArgumentException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
