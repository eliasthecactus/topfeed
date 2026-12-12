using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Core.Transformation;

namespace TopFeed.Core.Tests;

public class ValueRuleTests
{
    private static SourceRecord Rec(SourceKind source, params (string Key, string Value)[] fields) => new()
    {
        Source = source, RecordId = "r1",
        Fields = fields.ToDictionary(f => f.Key, f => new FieldValue(f.Value)),
    };

    private static ValueRule Rule(string field, params ValueStep[] steps) => new() { Name = "test", Field = field, Steps = [.. steps] };

    [Fact]
    public void Extract_splits_one_value_into_two_fields()
    {
        var rule = Rule(FieldKeys.OsVersion, new ValueStep
        {
            Kind = ValueStepKind.Extract, Pattern = @"^(\d+)\s*\((\d+)\)$", Groups = [new GroupTarget { Group = 2, Field = FieldKeys.OsBuild }],
        });
        var (r, changes) = ValueRuleEngine.Apply([rule], Rec(SourceKind.Intune, (FieldKeys.OsVersion, "11 (26200)")));

        Assert.Equal("11", r.Field(FieldKeys.OsVersion));
        Assert.Equal("26200", r.Field(FieldKeys.OsBuild));
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void A_pattern_that_does_not_match_leaves_the_value_alone()
    {
        var rule = Rule(FieldKeys.OsVersion, new ValueStep { Kind = ValueStepKind.Extract, Pattern = @"^(\d+) \(" });
        var record = Rec(SourceKind.Intune, (FieldKeys.OsVersion, "10.0.26100"));
        var (r, changes) = ValueRuleEngine.Apply([rule], record);
        Assert.Same(record, r);
        Assert.Empty(changes);
    }

    [Theory]
    [InlineData(ValueStepKind.Before, ".", "", "nb-1001.corp.example.ch", "nb-1001")]
    [InlineData(ValueStepKind.After, "\\", "", "CORP\\jdoe", "jdoe")]
    [InlineData(ValueStepKind.Replace, "Microsoft ", "", "Microsoft Windows 11", "Windows 11")]
    [InlineData(ValueStepKind.Upper, "", "", "Latitude", "LATITUDE")]
    [InlineData(ValueStepKind.Title, "", "", "LATITUDE 7440", "Latitude 7440")]
    [InlineData(ValueStepKind.Trim, "", "", "  HP   EliteBook ", "HP EliteBook")]
    public void Simple_steps(ValueStepKind kind, string pattern, string with, string input, string expected)
    {
        var rule = Rule("custom_x", new ValueStep { Kind = kind, Pattern = pattern, With = with });
        var (r, _) = ValueRuleEngine.Apply([rule], Rec(SourceKind.PushAgent, ("custom_x", input)));
        Assert.Equal(expected, r.Field("custom_x"));
    }

    [Fact]
    public void Map_combine_default_and_regex_replace()
    {
        var map = Rule(FieldKeys.Manufacturer, new ValueStep
        {
            Kind = ValueStepKind.Map, Map = [new MapEntry { From = "hewlett-packard", To = "HP Inc." }, new MapEntry { From = "HP", To = "HP Inc." }],
        });
        var combine = Rule(FieldKeys.Model, new ValueStep { Kind = ValueStepKind.Combine, With = "{manufacturer}  {value}" }) with { Target = "custom_full_model" };
        var fallback = Rule("custom_owner", new ValueStep { Kind = ValueStepKind.Default, With = "unknown" });
        var regex = Rule(FieldKeys.Cpu, new ValueStep { Kind = ValueStepKind.Replace, IsRegex = true, Pattern = @"\s*@.*$", With = "" });

        var (r, _) = ValueRuleEngine.Apply([map, combine, fallback, regex], Rec(SourceKind.PushAgent,
            (FieldKeys.Manufacturer, "Hewlett-Packard"), (FieldKeys.Model, "EliteBook 840"), (FieldKeys.Cpu, "Intel Core i7 @ 2.80GHz")));

        Assert.Equal("HP Inc.", r.Field(FieldKeys.Manufacturer));
        Assert.Equal("HP Inc. EliteBook 840", r.Field("custom_full_model"));
        Assert.Equal("EliteBook 840", r.Field(FieldKeys.Model));
        Assert.Equal("unknown", r.Field("custom_owner"));
        Assert.Equal("Intel Core i7", r.Field(FieldKeys.Cpu));
    }

    [Theory]
    [InlineData("VMware, Inc.", "Virtual")]
    [InlineData("vmw", "Virtual")]               // * also stands for no text
    [InlineData("QEMU", "Virtual")]               // ? is one character
    [InlineData("Microsoft Corporation", "Physical")] // the exact entry wins over the wildcard above it
    [InlineData("Microsoft Hyper-V", "Virtual")]
    [InlineData("Dell Inc.", "Unknown")]
    public void Map_entries_can_use_wildcards(string manufacturer, string expected)
    {
        var rule = Rule(FieldKeys.Manufacturer, new ValueStep
        {
            Kind = ValueStepKind.Map, Otherwise = "Unknown",
            Map = [new MapEntry { From = "Microsoft*", To = "Virtual" }, new MapEntry { From = "VMW*", To = "Virtual" },
                   new MapEntry { From = "QEM?", To = "Virtual" }, new MapEntry { From = "microsoft corporation", To = "Physical" }],
        }) with { Target = "custom_type" };
        Assert.Equal(expected, ValueRuleEngine.Apply([rule], Rec(SourceKind.Intune, (FieldKeys.Manufacturer, manufacturer))).Record.Field("custom_type"));
    }

    [Fact]
    public void Map_entries_can_be_regular_expressions_with_groups()
    {
        var rule = Rule(FieldKeys.Model, new ValueStep
        {
            Kind = ValueStepKind.Map, IsRegex = true,
            Map = [new MapEntry { From = @"^(Latitude|Precision) (\d+)", To = "Dell $1" }, new MapEntry { From = "VMware|VirtualBox", To = "Virtual machine" }],
        });
        string? Run(string v) => ValueRuleEngine.Apply([rule], Rec(SourceKind.Intune, (FieldKeys.Model, v))).Record.Field(FieldKeys.Model);
        Assert.Equal("Dell Latitude", Run("Latitude 7440"));
        Assert.Equal("Dell precision", Run("precision 3680")); // case is ignored when matching; $1 keeps the text as it was
        Assert.Equal("Virtual machine", Run("VMware Virtual Platform"));
        Assert.Equal("EliteBook 840", Run("EliteBook 840")); // no match, nothing for "anything else": kept
        Assert.Contains("not a valid regular expression", Assert.Single(ValueRuleEngine.Validate(rule with { Steps = [rule.Steps[0] with { Map = [new MapEntry { From = "(", To = "x" }] }] })));
        // Without the switch, regex characters are plain text.
        Assert.Equal("EliteBook 840", ValueRuleEngine.Apply([rule with { Steps = [rule.Steps[0] with { IsRegex = false }] }], Rec(SourceKind.Intune, (FieldKeys.Model, "EliteBook 840"))).Record.Field(FieldKeys.Model));
    }

    [Fact]
    public void Source_conditions_and_switched_off_rules_are_respected()
    {
        var upper = new ValueStep { Kind = ValueStepKind.Upper };
        var onlyIntune = Rule(FieldKeys.Model, upper) with { Source = SourceKind.Intune };
        var onlyHp = Rule(FieldKeys.Model, upper) with { Conditions = [new RuleCondition { Field = FieldKeys.Manufacturer, Operator = ConditionOperator.Is, Value = "HP" }] };
        var off = Rule(FieldKeys.Model, upper) with { Enabled = false };

        Assert.Equal("elitebook", ValueRuleEngine.Apply([onlyIntune], Rec(SourceKind.CrowdStrike, (FieldKeys.Model, "elitebook"))).Record.Field(FieldKeys.Model));
        Assert.Equal("ELITEBOOK", ValueRuleEngine.Apply([onlyIntune], Rec(SourceKind.Intune, (FieldKeys.Model, "elitebook"))).Record.Field(FieldKeys.Model));
        Assert.Equal("elitebook", ValueRuleEngine.Apply([onlyHp], Rec(SourceKind.Intune, (FieldKeys.Model, "elitebook"), (FieldKeys.Manufacturer, "Dell"))).Record.Field(FieldKeys.Model));
        Assert.Equal("elitebook", ValueRuleEngine.Apply([off], Rec(SourceKind.Intune, (FieldKeys.Model, "elitebook"))).Record.Field(FieldKeys.Model));
    }

    [Fact]
    public void Hostname_and_serial_are_never_written_and_an_empty_result_removes_the_field()
    {
        var toHost = Rule(FieldKeys.Model, new ValueStep { Kind = ValueStepKind.Upper }) with { Target = FieldKeys.Hostname };
        var empty = Rule(FieldKeys.OsName, new ValueStep { Kind = ValueStepKind.Replace, Pattern = "Windows", With = "" });
        var (r, _) = ValueRuleEngine.Apply([toHost, empty], Rec(SourceKind.Intune, (FieldKeys.Hostname, "pc-1"), (FieldKeys.Model, "x"), (FieldKeys.OsName, "Windows")));

        Assert.Equal("pc-1", r.Field(FieldKeys.Hostname));
        Assert.Null(r.Field(FieldKeys.OsName));
        Assert.NotEmpty(ValueRuleEngine.Validate(toHost));
    }

    [Fact]
    public void A_slow_or_broken_pattern_does_not_throw()
    {
        var evil = Rule("custom_x", new ValueStep { Kind = ValueStepKind.Extract, Pattern = "^(a+)+$" });
        var (r, _) = ValueRuleEngine.Apply([evil], Rec(SourceKind.PushAgent, ("custom_x", new string('a', 40) + "!")));
        Assert.StartsWith("aaa", r.Field("custom_x"));

        var broken = Rule("custom_x", new ValueStep { Kind = ValueStepKind.Extract, Pattern = "(" });
        Assert.Contains(ValueRuleEngine.Validate(broken), e => e.Contains("not a valid"));
        Assert.Contains(ValueRuleEngine.Validate(Rule("custom_x", new ValueStep { Kind = ValueStepKind.Extract, Pattern = "(a)", Groups = [new GroupTarget { Group = 2, Field = "custom_y" }] })),
            e => e.Contains("no group 2"));
    }

    [Theory]
    [InlineData("Risk score", "risk_score")]
    [InlineData("Grösse (cm)", "groesse_cm")]
    [InlineData("Bürostandort", "buerostandort")]
    public void Keys_from_names(string name, string key) => Assert.Equal(key, CustomFields.KeyFrom(name));
}
