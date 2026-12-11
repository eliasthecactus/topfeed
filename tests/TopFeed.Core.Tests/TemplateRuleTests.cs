using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Tests;

public sealed class TemplateRuleTests
{
    private static RuleCondition C(string field, ConditionOperator op, string value = "") => new() { Field = field, Operator = op, Value = value };
    private static TemplateRule R(string template, params RuleCondition[] conditions) => new() { Template = template, Conditions = [.. conditions] };

    private static Func<string, IReadOnlyList<string>> Values(params (string Key, string Value)[] values) =>
        key => values.Where(v => v.Key == key).Select(v => v.Value).ToList();

    [Fact]
    public void First_rule_whose_conditions_all_hold_wins()
    {
        List<TemplateRule> rules =
        [
            R("workstation", C(FieldKeys.ChassisType, ConditionOperator.Is, "desktop"), C(FieldKeys.Model, ConditionOperator.Contains, "Precision")),
            R("notebook", C(FieldKeys.ChassisType, ConditionOperator.Is, "notebook")),
            R("desktop", C(FieldKeys.ChassisType, ConditionOperator.Is, "desktop")),
        ];

        Assert.Equal("desktop", TemplateRuleEngine.FirstMatch(rules, Values((FieldKeys.ChassisType, "Desktop"), (FieldKeys.Model, "OptiPlex 7010")))?.Rule.Template);
        Assert.Equal("workstation", TemplateRuleEngine.FirstMatch(rules, Values((FieldKeys.ChassisType, "desktop"), (FieldKeys.Model, "Precision 3660")))?.Rule.Template);
        var nb = TemplateRuleEngine.FirstMatch(rules, Values((FieldKeys.ChassisType, "notebook")));
        Assert.Equal(1, nb?.Index);
        Assert.Null(TemplateRuleEngine.FirstMatch(rules, Values((FieldKeys.ChassisType, "tablet"))));
    }

    [Fact]
    public void Rules_without_conditions_or_with_a_removed_template_are_skipped()
    {
        List<TemplateRule> rules = [R("all"), R("gone", C(FieldKeys.Model, ConditionOperator.IsNotEmpty)), R("ok", C(FieldKeys.Model, ConditionOperator.IsNotEmpty))];
        var m = TemplateRuleEngine.FirstMatch(rules, Values((FieldKeys.Model, "X1")), t => t != "gone");
        Assert.Equal("ok", m?.Rule.Template);
    }

    [Theory]
    [InlineData(ConditionOperator.Is, "thinkpad x1", false)]
    [InlineData(ConditionOperator.Is, "ThinkPad X1 Carbon", true)]
    [InlineData(ConditionOperator.IsNot, "ThinkPad X1 Carbon", false)]
    [InlineData(ConditionOperator.Contains, "x1", true)]
    [InlineData(ConditionOperator.NotContains, "latitude", true)]
    [InlineData(ConditionOperator.StartsWith, "thinkpad", true)]
    [InlineData(ConditionOperator.Matches, "^(Latitude|ThinkPad)", true)]
    [InlineData(ConditionOperator.Matches, "^Latitude", false)]
    [InlineData(ConditionOperator.IsEmpty, "", false)]
    [InlineData(ConditionOperator.IsNotEmpty, "", true)]
    public void Operators_compare_without_case(ConditionOperator op, string value, bool expected) =>
        Assert.Equal(expected, TemplateRuleEngine.Holds(C(FieldKeys.Model, op, value), ["ThinkPad X1 Carbon"]));

    [Fact]
    public void Several_values_hold_when_any_value_matches_and_negations_need_all()
    {
        // An unknown device can have one value per record.
        string[] values = ["notebook", "desktop"];
        Assert.True(TemplateRuleEngine.Holds(C(FieldKeys.ChassisType, ConditionOperator.Is, "desktop"), values));
        Assert.False(TemplateRuleEngine.Holds(C(FieldKeys.ChassisType, ConditionOperator.IsNot, "desktop"), values));
        Assert.True(TemplateRuleEngine.Holds(C(FieldKeys.ChassisType, ConditionOperator.IsEmpty), ["", " "]));
    }

    [Fact]
    public void Invalid_regular_expressions_are_reported_and_never_match()
    {
        var c = C(FieldKeys.Model, ConditionOperator.Matches, "([a-");
        Assert.NotNull(TemplateRuleEngine.Validate(c));
        Assert.False(TemplateRuleEngine.Holds(c, ["([a-"]));
        Assert.Equal("Enter a value.", TemplateRuleEngine.Validate(C(FieldKeys.Model, ConditionOperator.Is)));
        Assert.Null(TemplateRuleEngine.Validate(C(FieldKeys.Model, ConditionOperator.IsEmpty)));
    }

    [Theory]
    [InlineData("Laptop", "notebook")]
    [InlineData("Notebook", "notebook")]
    [InlineData("Convertible", "notebook")]
    [InlineData("Detachable", "notebook")]
    [InlineData("laptop", "notebook")]
    [InlineData("Mini Tower", "desktop")]
    [InlineData("Low Profile Desktop", "desktop")]
    [InlineData("All in One", "desktop")]
    [InlineData("worksWorkstation", "desktop")]
    [InlineData("Rack Mount Chassis", "server")]
    [InlineData("enterpriseServer", "server")]
    [InlineData("Tablet", "tablet")]
    [InlineData("phone", "phone")]
    [InlineData("virtual", "virtual")]
    [InlineData("Other", null)]
    [InlineData("unknown", null)]
    [InlineData("Docking station", "docking station")]
    public void Chassis_types_of_all_sources_end_up_in_one_vocabulary(string raw, string? expected) =>
        Assert.Equal(expected, ChassisNormalizer.Normalize(raw));
}
