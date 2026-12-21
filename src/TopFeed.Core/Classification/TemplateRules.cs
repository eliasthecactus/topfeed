using System.Text.RegularExpressions;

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

/// <summary>Template routing: when all conditions hold, the device belongs in <see cref="Template"/>.</summary>
public sealed record TemplateRule
{
    /// <summary>Key of the hardware template the device goes to.</summary>
    public string Template { get; init; } = "";
    public List<RuleCondition> Conditions { get; init; } = [];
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

/// <summary>Evaluates template routing in order; the first rule whose conditions all hold wins.</summary>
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
            if (rule.Conditions.Count == 0 || string.IsNullOrWhiteSpace(rule.Template)) continue;
            if (templateExists is not null && !templateExists(rule.Template)) continue;
            if (rule.Conditions.All(c => Holds(c, values(c.Field)))) return new(i, rule);
        }
        return null;
    }

    public static bool Holds(RuleCondition c, IReadOnlyList<string> values)
    {
        var vs = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();
        var want = c.Value.Trim();
        return c.Operator switch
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
