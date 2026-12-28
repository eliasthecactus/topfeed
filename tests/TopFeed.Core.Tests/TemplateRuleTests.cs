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

    private static ConditionGroup G(ConditionMode mode, params RuleCondition[] conditions) => new() { Mode = mode, Conditions = [.. conditions] };

    [Fact]
    public void Conditions_and_groups_combine_with_and_or_and_none_of()
    {
        // Desktop by its form factor, or by its model where no source reports the form factor.
        var desktop = new TemplateRule
        {
            Template = "desktop", Mode = ConditionMode.Any,
            Conditions = [C(FieldKeys.ChassisType, ConditionOperator.Is, "desktop")],
            Groups = [G(ConditionMode.All, C(FieldKeys.ChassisType, ConditionOperator.IsEmpty), C(FieldKeys.Model, ConditionOperator.Matches, "OptiPlex|EliteDesk"))],
        };
        // A group in a group: Lenovo, and (Windows 10 or 11, or (Linux and not a server)).
        var nested = new TemplateRule
        {
            Template = "nested", Conditions = [C(FieldKeys.Manufacturer, ConditionOperator.Is, "Lenovo")],
            Groups = [new ConditionGroup
            {
                Mode = ConditionMode.Any,
                Conditions = [C(FieldKeys.OsName, ConditionOperator.Contains, "Windows 10"), C(FieldKeys.OsName, ConditionOperator.Contains, "Windows 11")],
                Groups = [new ConditionGroup
                {
                    Conditions = [C(FieldKeys.OsName, ConditionOperator.Contains, "Linux")],
                    Groups = [G(ConditionMode.None, C(FieldKeys.ChassisType, ConditionOperator.Is, "server"), C(FieldKeys.Hostname, ConditionOperator.StartsWith, "srv-"))],
                }],
            }],
        };
        string? Rule(params (string, string)[] values) => TemplateRuleEngine.FirstMatch([desktop, nested], Values(values))?.Rule.Template;

        Assert.Equal("desktop", Rule((FieldKeys.ChassisType, "desktop"), (FieldKeys.Model, "unknown")));
        Assert.Equal("desktop", Rule((FieldKeys.Model, "OptiPlex 7010")));
        Assert.Null(Rule((FieldKeys.ChassisType, "notebook"), (FieldKeys.Model, "OptiPlex 7010"))); // the reported form factor counts more
        Assert.Null(Rule((FieldKeys.Model, "Latitude 7440")));
        Assert.Equal("nested", Rule((FieldKeys.Manufacturer, "Lenovo"), (FieldKeys.OsName, "Windows 11 Pro")));
        Assert.Null(Rule((FieldKeys.Manufacturer, "HP"), (FieldKeys.OsName, "Windows 11 Pro")));
        Assert.Equal("nested", Rule((FieldKeys.Manufacturer, "Lenovo"), (FieldKeys.OsName, "Oracle Linux 9"), (FieldKeys.Hostname, "dev-1")));
        Assert.Null(Rule((FieldKeys.Manufacturer, "Lenovo"), (FieldKeys.OsName, "Oracle Linux 9"), (FieldKeys.Hostname, "srv-1")));
        Assert.Null(Rule((FieldKeys.Manufacturer, "Lenovo"), (FieldKeys.OsName, "Oracle Linux 9"), (FieldKeys.ChassisType, "server")));
    }

    [Theory]
    [InlineData(ConditionMode.All)]
    [InlineData(ConditionMode.Any)]
    [InlineData(ConditionMode.None)]
    public void A_rule_with_an_empty_group_is_skipped_and_not_valid(ConditionMode mode)
    {
        // "All of nothing" and "none of nothing" hold for every device: such a rule must not take them all.
        var rule = new TemplateRule { Template = "all", Mode = mode, Conditions = [C(FieldKeys.Model, ConditionOperator.IsEmpty)], Groups = [new ConditionGroup { Groups = [G(mode)] }] };
        Assert.Null(TemplateRuleEngine.FirstMatch([rule], Values()));
        Assert.False(TemplateRuleEngine.IsValid(rule));
        Assert.False(TemplateRuleEngine.IsValid(new TemplateRule { Template = "all" }));
        // A mistake deep in a group counts as well.
        Assert.False(TemplateRuleEngine.IsValid(rule with { Groups = [new ConditionGroup { Groups = [G(mode, C(FieldKeys.Model, ConditionOperator.Is))] }] }));
        Assert.True(TemplateRuleEngine.IsValid(rule with { Groups = [new ConditionGroup { Groups = [G(mode, C(FieldKeys.Model, ConditionOperator.Is, "X1"))] }] }));
    }

    [Theory]
    [InlineData("Microsoft Windows 11 (64-bit)", true)]
    [InlineData("Microsoft Windows 8.x (64-bit)", true)]
    [InlineData("Windows 10 Enterprise LTSC", true)]
    [InlineData("Microsoft Windows XP Professional (32-bit)", true)]
    [InlineData("WINDOWS_9_64", true)] // vCenter's code for Windows 10
    [InlineData("WINDOWS_11_64", true)]
    [InlineData("WINDOWS_9_SERVER_64", false)] // Windows Server 2016
    [InlineData("WINDOWS_2019SRV_64", false)]
    [InlineData("WINDOWS_2022SRV_NEXT_64", false)]
    [InlineData("WINDOWS_HYPERV", false)]
    [InlineData("Microsoft Windows Server 2022 (64-bit)", false)]
    [InlineData("Windows", false)]
    [InlineData("Ubuntu Linux (64-bit)", false)]
    [InlineData("Darwin 11", false)]
    [InlineData(null, false)]
    public void Windows_for_workstations_is_told_from_windows_server(string? os, bool expected) =>
        Assert.Equal(expected, OsNormalizer.IsWindowsClient(os));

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
