using TopFeed.Core.Classification;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

/// <summary>Which name of the operating system a device gets when its sources write it differently.</summary>
public class OperatingSystemMergeTests
{
    private static readonly FieldMerger Merger = new(new MergePolicy());

    private static LinkedRecord Os(SourceKind source, string? name, string? version = null, string? build = null, int daysAgo = 0, bool byName = false, string? parent = null) =>
        new(Rec(source, source.ToString(), b =>
        {
            if (name is not null) b.F(FieldKeys.OsName, name);
            if (version is not null) b.F(FieldKeys.OsVersion, version);
            if (build is not null) b.F(FieldKeys.OsBuild, build);
            if (parent is not null) b.Parent(parent);
            b.Seen(Now.AddDays(-daysAgo).AddMinutes(-5));
        }), IsWeakLink: byName);

    private static MergedDevice Merge(params LinkedRecord[] records) => Merger.Merge(records, Now);

    private static (string? Name, string? Version, string? Release) Of(MergedDevice d) => (d.Get(FieldKeys.OsName), d.Get(FieldKeys.OsVersion), d.Get(FieldKeys.OsRelease));

    [Fact]
    public void Intune_alone_names_Windows_by_its_build()
    {
        var m = Merge(Os(SourceKind.Intune, "Windows", "10.0.26200.1742"));
        Assert.Equal(("Windows 11", "26200.1742", "25H2"), Of(m));
        Assert.Equal("from the build", m.Fields[FieldKeys.OsRelease].Reason);
    }

    [Theory]
    [InlineData("iOS", "18.2", "iOS")]
    [InlineData("iPadOS", "18.2", "iOS")]
    [InlineData("Android", "16", "Android")]
    [InlineData("Windows", "10.0.26200.1742", "Windows")]
    [InlineData("macOS", "15.2", "macOS")]
    [InlineData("Linux (ubuntu)", "24.04", "Linux")]
    [InlineData("OTHER", null, null)] // a virtual machine without VMware Tools
    [InlineData("Cisco IOS XE 17.9", null, null)]
    public void The_family_follows_from_the_name_when_no_source_names_one(string name, string? version, string? family)
    {
        var m = Merge(Os(SourceKind.Intune, name, version));
        Assert.Equal(family, m.Get(FieldKeys.OsFamily));
        if (family is not null) Assert.Equal((SourceKind.Intune, "from the name of the operating system"), (m.Fields[FieldKeys.OsFamily].Source, m.Fields[FieldKeys.OsFamily].Reason));
    }

    [Fact]
    public void The_family_a_source_names_stays_as_it_is()
    {
        var falcon = new LinkedRecord(Rec(SourceKind.CrowdStrike, "f", b => b.F(FieldKeys.OsName, "Sonoma (14)").F(FieldKeys.OsFamily, "Mac")));
        Assert.Equal("Mac", Merge(Os(SourceKind.Intune, "macOS", "14.5"), falcon).Get(FieldKeys.OsFamily));
        var unknown = new LinkedRecord(Rec(SourceKind.CrowdStrike, "f", b => b.F(FieldKeys.OsFamily, "Unknown")));
        Assert.Equal("iOS", Merge(Os(SourceKind.Intune, "iOS", "18.2"), unknown).Get(FieldKeys.OsFamily));
    }

    [Fact]
    public void The_edition_comes_from_the_next_source_with_the_same_release()
    {
        var m = Merge(Os(SourceKind.Intune, "Windows", "10.0.26100.2605"), Os(SourceKind.CrowdStrike, "Windows 11", build: "26100"),
            Os(SourceKind.ActiveDirectory, "Windows 11 Enterprise", "10.0 (26100)"));
        Assert.Equal(("Windows 11 Enterprise", "26100.2605", "24H2"), Of(m));
        Assert.Equal((SourceKind.Intune, "priority, edition from Active Directory"), (m.Fields[FieldKeys.OsName].Source, m.Fields[FieldKeys.OsName].Reason));
    }

    [Fact]
    public void An_edition_of_another_release_does_not_mix_in()
    {
        // The computer object in Active Directory is from before the new installation.
        var m = Merge(Os(SourceKind.Intune, "Windows", "10.0.26100.2605"), Os(SourceKind.ActiveDirectory, "Windows 10 Pro", "10.0 (19045)", daysAgo: 30));
        Assert.Equal("Windows 11", m.Get(FieldKeys.OsName));
    }

    [Fact]
    public void A_source_that_leaves_the_release_open_gives_way()
    {
        var m = Merge(Os(SourceKind.VCenter, "Ubuntu Linux (64-bit)", parent: "host-1"), Os(SourceKind.PushAgent, "Ubuntu 24.04.1 LTS", "24.04", "6.8.0-49-generic"));
        Assert.Equal(("Ubuntu 24.04", "24.04", null), Of(m));
        Assert.Equal((SourceKind.PushAgent, "names the release, vCenter does not"), (m.Fields[FieldKeys.OsName].Source, m.Fields[FieldKeys.OsName].Reason));

        m = Merge(Os(SourceKind.VCenter, "Microsoft Windows Server 2016 or later (64-bit)", parent: "host-1"), Os(SourceKind.CrowdStrike, "Windows Server 2022", build: "20348"));
        Assert.Equal("Windows Server 2022", m.Get(FieldKeys.OsName));
    }

    [Fact]
    public void The_settings_of_a_virtual_machine_count_only_when_nobody_else_names_a_system()
    {
        var setting = Os(SourceKind.VCenter, "WINDOWS_SERVER_2019", parent: "host-1");
        Assert.Equal("Windows Server 2019", Merge(setting).Get(FieldKeys.OsName));
        Assert.Equal("Windows Server 2022 Standard", Merge(setting, Os(SourceKind.PushAgent, "Microsoft Windows Server 2022 Standard", "20348.2966")).Get(FieldKeys.OsName));
        Assert.Equal("Linux", Merge(setting, Os(SourceKind.Intune, "Linux")).Get(FieldKeys.OsName));
    }

    [Fact]
    public void The_first_source_in_the_order_still_wins()
    {
        // What runs in the machine according to VMware Tools: another release than the next source says, so nothing is mixed.
        var m = Merge(Os(SourceKind.VCenter, "Microsoft Windows Server 2019 (64-bit)", parent: "host-1"), Os(SourceKind.CrowdStrike, "Windows Server 2022"));
        Assert.Equal(("Windows Server 2019", "priority"), (m.Get(FieldKeys.OsName), m.Fields[FieldKeys.OsName].Reason));

        var crowdStrikeFirst = new FieldMerger(new MergePolicy { Fields = new Dictionary<string, FieldPolicy> { [FieldKeys.OsName] = new([SourceKind.CrowdStrike]) } });
        m = crowdStrikeFirst.Merge([Os(SourceKind.VCenter, "Microsoft Windows Server 2019 (64-bit)", parent: "host-1"), Os(SourceKind.CrowdStrike, "Windows Server 2022")], Now);
        Assert.Equal("Windows Server 2022", m.Get(FieldKeys.OsName));
    }

    [Fact]
    public void A_name_of_your_own_stays_as_it_is()
    {
        // For example from a value rule.
        var m = Merge(Os(SourceKind.PushAgent, "Kiosk (our image)", "26100.2605"), Os(SourceKind.CrowdStrike, "Windows 11"));
        Assert.Equal(("Kiosk (our image)", "26100.2605", null), Of(m));
    }

    [Fact]
    public void An_upgrade_shows_although_the_first_source_was_not_there_since()
    {
        var m = Merge(Os(SourceKind.PushAgent, "Microsoft Windows 10 Enterprise", "19045.5131", "19045.5131", daysAgo: 5), Os(SourceKind.Intune, "Windows", "10.0.26100.2605"));
        Assert.Equal(("Windows 11 Enterprise", "26100.2605", "24H2"), Of(m));
        Assert.EndsWith("release from the version", m.Fields[FieldKeys.OsName].Reason);
    }

    [Fact]
    public void The_release_follows_the_build_and_is_not_kept_from_before()
    {
        var before = Merge(Os(SourceKind.PushAgent, "Microsoft Windows 11 Pro", "22631.4602", "22631.4602"));
        Assert.Equal(("Windows 11 Pro", "22631.4602", "23H2"), Of(before));
        var after = Merger.Merge([Os(SourceKind.PushAgent, "Microsoft Windows 11 Pro", "26100.2605", "26100.2605")], Now, previous: before.Fields);
        Assert.Equal(("Windows 11 Pro", "26100.2605", "24H2"), Of(after));
        // A build that has no name yet, and one a value rule names.
        Assert.Equal(("Windows 11 Pro", "99999.1", null), Of(Merger.Merge([Os(SourceKind.PushAgent, "Microsoft Windows 11 Pro", "99999.1")], Now, previous: before.Fields)));
        var rule = new LinkedRecord(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.OsName, "Windows 11 Pro").F(FieldKeys.OsVersion, "99999.1").F(FieldKeys.OsRelease, "31H2")), IsWeakLink: false);
        Assert.Equal(("Windows 11 Pro", "99999.1", "31H2"), Of(Merge(rule)));
    }

    [Fact]
    public void A_version_that_is_only_in_the_name_fills_the_version()
    {
        Assert.Equal(("Red Hat Enterprise Linux 9", "9.4", null), Of(Merge(Os(SourceKind.CrowdStrike, "RHEL 9.4", build: "5.14.0-427.13.1.el9_4.x86_64"))));
        Assert.Equal(("Red Hat Enterprise Linux 9", "9.5", null), Of(Merge(Os(SourceKind.CrowdStrike, "RHEL 9.4"), Os(SourceKind.PushAgent, "Red Hat Enterprise Linux 9.5 (Plow)", "9.5"))));
        // The number of a kernel is no version of a distribution.
        Assert.Equal(("Ubuntu", null, null), Of(Merge(Os(SourceKind.CrowdStrike, "Ubuntu", build: "6.1.0"))));
        Assert.Equal(("Windows 11", null, "24H2"), Of(Merge(Os(SourceKind.CrowdStrike, "Windows 11", build: "26100"))));
    }

    [Fact]
    public void A_mac_keeps_its_name_over_an_update()
    {
        var before = Merge(Os(SourceKind.PushAgent, "macOS 15.1", "15.1", "24B83"), Os(SourceKind.Intune, "macOS", "15.1 (24B83)"));
        var after = Merge(Os(SourceKind.PushAgent, "macOS 15.2", "15.2", "24C101"), Os(SourceKind.Intune, "macOS", "15.1 (24B83)", daysAgo: 1));
        Assert.Equal(("macOS 15", "15.2", null), Of(after));
        Assert.Equal(before.Get(FieldKeys.OsName), after.Get(FieldKeys.OsName));
    }

    [Fact]
    public void A_record_linked_by_name_only_fills_the_edition_and_never_overrides()
    {
        var ad = Os(SourceKind.ActiveDirectory, "Windows 11 Enterprise", "10.0 (26100)", byName: true);
        var m = Merge(Os(SourceKind.Intune, "Windows", "10.0.26100.2605"), ad);
        Assert.Equal("Windows 11 Enterprise", m.Get(FieldKeys.OsName));
        Assert.Equal((SourceKind.Intune, false), (m.Fields[FieldKeys.OsName].Source, m.Fields[FieldKeys.OsName].ByName));
        Assert.EndsWith("edition from Active Directory (linked by name)", m.Fields[FieldKeys.OsName].Reason);
        Assert.Equal("Windows 10", Merge(Os(SourceKind.Intune, "Windows", "10.0.19045.5131"), ad).Get(FieldKeys.OsName));
        Assert.Equal("Windows 11 Pro", Merge(Os(SourceKind.PushAgent, "Microsoft Windows 11 Pro", "26100.2605"), ad).Get(FieldKeys.OsName));
        // A missing version is filled in the same way, and then says the release.
        Assert.Equal(("Windows 11 Enterprise", "26100", "24H2"), Of(Merge(Os(SourceKind.Intune, "Windows"), ad)));
        Assert.Equal("Windows 11", Merge(Os(SourceKind.Intune, "Windows 11"), Os(SourceKind.ActiveDirectory, null, byName: true)).Get(FieldKeys.OsName));
        var alone = Merge(ad);
        Assert.Equal(("Windows 11 Enterprise", "26100", "24H2"), Of(alone));
        Assert.True(alone.Fields[FieldKeys.OsName].ByName);
    }

    [Fact]
    public void Kept_values_get_the_spelling_too()
    {
        MergedField Before(string value) => new(value, SourceKind.PushAgent, "p", Now.AddDays(-90), "priority");
        var previous = new Dictionary<string, MergedField> { [FieldKeys.OsName] = Before("Microsoft Windows 10 Pro"), [FieldKeys.OsVersion] = Before("19045.5131") };
        // The agent has not reported for months, and Active Directory, which is newer, names no system.
        var m = Merger.Merge([Os(SourceKind.PushAgent, "Microsoft Windows 10 Pro", "19045.5131", daysAgo: 90), Os(SourceKind.Intune, null)], Now, previous: previous);
        Assert.Equal(("Windows 10 Pro", "19045.5131", "22H2"), Of(m));
        Assert.StartsWith("frozen", m.Fields[FieldKeys.OsName].Reason);
        // The same again gives the same.
        Assert.Equal(Of(m), Of(Merger.Merge([Os(SourceKind.PushAgent, "Microsoft Windows 10 Pro", "19045.5131", daysAgo: 90), Os(SourceKind.Intune, null)], Now, previous: m.Fields)));
    }

    [Fact]
    public void The_type_of_a_device_does_not_change()
    {
        DeviceType Type(params LinkedRecord[] records) => DeviceClassifier.Classify(Merge(records)).Type;
        Assert.Equal(DeviceType.Server, Type(Os(SourceKind.PushAgent, "Red Hat Enterprise Linux Server 7.9 (Maipo)", "7.9")));
        Assert.Equal(DeviceType.Server, Type(Os(SourceKind.PushAgent, "Oracle Linux Server 8.10", "8.10")));
        Assert.Equal(DeviceType.Server, Type(Os(SourceKind.PushAgent, "Microsoft Windows Server 2022 Standard", "20348.1")));
        Assert.Equal(DeviceType.Computer, Type(Os(SourceKind.PushAgent, "Ubuntu 24.04.1 LTS", "24.04")));
        Assert.Equal(DeviceType.Tablet, Type(Os(SourceKind.Intune, "iPadOS", "18.2")));
        Assert.Equal(DeviceType.Phone, Type(Os(SourceKind.Intune, "Android", "14")));
    }

    [Fact]
    public void A_dropdown_with_the_old_names_still_fits()
    {
        (string Id, string Name)[] options = [("o1", "Microsoft Windows 11 Enterprise"), ("o2", "Windows 10 Pro"), ("o3", "macOS 14.5"), ("o4", "Windows 11 Pro"), ("o5", "Microsoft Windows 11 Pro")];
        string? Option(string value, IReadOnlyDictionary<string, string>? translations = null, string field = FieldKeys.OsName) =>
            DropdownValue.Resolve(value, new FieldMapping(field, "f_os", DropdownOptions: translations).WithOptions(options).DropdownOptions);

        Assert.Equal("o1", Option("Windows 11 Enterprise"));
        Assert.Equal("o2", Option("Windows 10 Pro"));
        Assert.Equal("o3", Option("macOS 14"));
        Assert.Equal("o4", Option("Windows 11 Pro")); // the option with exactly this name
        Assert.Null(Option("Ubuntu 24.04"));
        Assert.Equal("o2", Option("Windows 11 Enterprise", new Dictionary<string, string> { ["Microsoft Windows 11 Enterprise"] = "o2" }));
        Assert.Null(Option("Windows 11 Enterprise", field: FieldKeys.Model));
        // A text field takes every value.
        Assert.Equal("Ubuntu 24.04", DropdownValue.Resolve("Ubuntu 24.04", new FieldMapping(FieldKeys.OsName, "f_os").WithOptions([]).DropdownOptions));
    }

    [Theory]
    [InlineData(ConditionOperator.Is, "Microsoft Windows 11 Enterprise", true)]
    [InlineData(ConditionOperator.Is, "Windows 11 Enterprise", true)]
    [InlineData(ConditionOperator.Is, "Windows 11", false)]
    [InlineData(ConditionOperator.IsNot, "Microsoft Windows 11 Enterprise", false)]
    [InlineData(ConditionOperator.IsNot, "Microsoft Windows 10 Enterprise", true)]
    [InlineData(ConditionOperator.Contains, "Windows 11", true)]
    [InlineData(ConditionOperator.Contains, "Microsoft", true)]
    [InlineData(ConditionOperator.NotContains, "Microsoft Windows 11", false)]
    [InlineData(ConditionOperator.NotContains, "Server", true)]
    [InlineData(ConditionOperator.StartsWith, "Microsoft Windows 11", true)]
    [InlineData(ConditionOperator.StartsWith, "Windows", true)]
    [InlineData(ConditionOperator.Matches, "^Microsoft Windows 1[01]", true)]
    [InlineData(ConditionOperator.Matches, "^Windows 1[01] Ent", true)]
    [InlineData(ConditionOperator.IsEmpty, "", false)]
    public void A_rule_holds_for_the_old_and_the_new_text(ConditionOperator op, string value, bool holds)
    {
        var condition = new RuleCondition { Field = FieldKeys.OsName, Operator = op, Value = value };
        Assert.Equal(holds, TemplateRuleEngine.Holds(condition, ["Windows 11 Enterprise"]));
        Assert.Equal(holds, TemplateRuleEngine.Holds(condition, ["Microsoft Windows 11 Enterprise"]));
    }

    [Fact]
    public void A_rule_with_the_old_name_of_a_Linux_still_holds()
    {
        bool Holds(string value, string name) => TemplateRuleEngine.Holds(new RuleCondition { Field = FieldKeys.OsName, Operator = ConditionOperator.Is, Value = value }, [name]);
        Assert.True(Holds("Ubuntu 24.04.1 LTS", "Ubuntu 24.04"));
        Assert.True(Holds("Debian GNU/Linux 12 (bookworm)", "Debian 12"));
        Assert.False(Holds("Ubuntu 22.04.5 LTS", "Ubuntu 24.04"));
    }
}
