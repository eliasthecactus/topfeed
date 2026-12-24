using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

public class CodeReviewFixTests
{
    [Fact]
    public void Revalidation_conflict_is_not_swallowed_as_existing_link()
    {
        var devA = Guid.NewGuid();
        var devB = Guid.NewGuid();
        var index = new MatchIndex([
            Dev(devA, d => d with { Serials = [("HP", "SNSHARED")] }),
            Dev(devB, d => d with { Serials = [("HP", "SNSHARED")] }),
        ]);

        var matcher = new DeviceMatcher(new MatchSettings());
        var rec = Rec(SourceKind.Intune, "int-1", b => b.Serial("SN-SHARED", "HP").Host("NB-01"));
        var res = matcher.Match(rec, index, Ctx(current: devA, reval: true));

        Assert.Equal(MatchOutcome.Conflict, res.Outcome);
        Assert.Contains(devA, res.ConflictingDevices);
        Assert.Contains(devB, res.ConflictingDevices);
    }

    [Fact]
    public void RecordFacts_prefers_os_build_field_over_os_version()
    {
        var rec = Rec(SourceKind.PushAgent, "ag-1", b => b
            .F(FieldKeys.OsVersion, "24H2")
            .F(FieldKeys.OsBuild, "26100.2605"));

        var facts = RecordFacts.From(rec, new MatchSettings());
        Assert.Equal("26100", facts.Attributes.OsBuild);
    }

    [Theory]
    [InlineData("Linux Virtual Machine", OsFamily.Linux)]
    [InlineData("Ubuntu Kiosk 24.04", OsFamily.Linux)]
    [InlineData("Cisco IOS XE 17.9", OsFamily.Other)]
    [InlineData("BIOS Firmware", OsFamily.Other)]
    [InlineData("macOS 15.2", OsFamily.MacOs)]
    [InlineData("Mac OS X 10.15", OsFamily.MacOs)]
    [InlineData("Darwin 24.1.0", OsFamily.MacOs)]
    [InlineData("iOS 18.1", OsFamily.Ios)]
    [InlineData("iPadOS 18.1", OsFamily.Ios)]
    public void OsNormalizer_family_avoids_substring_false_positives(string osName, OsFamily expected) =>
        Assert.Equal(expected, OsNormalizer.Family(osName));

    [Theory]
    [InlineData("26100.2605", "26100")]
    [InlineData("10.0.26100.2605", "26100")]
    [InlineData("10.0.19045", "19045")]
    public void OsNormalizer_build_extracts_major_windows_build_for_two_part_and_four_part_strings(string raw, string expected) =>
        Assert.Equal(expected, OsNormalizer.Build(raw));

    [Theory]
    [InlineData("10.0.26100.2605", "26100.2605")] // Intune, Azure
    [InlineData("10.0.26100", "26100")]
    [InlineData("10.0 (26100)", "26100")]         // Active Directory
    [InlineData("6.3 (9600)", "9600")]
    [InlineData("26100.2605", "26100.2605")]      // push agent
    [InlineData("18.2", "18.2")]
    [InlineData("10.0.1", "10.0.1")]              // not Windows
    [InlineData("8.0.3", "8.0.3")]
    [InlineData("24H2", "24H2")]
    public void OsNormalizer_gives_a_windows_version_one_spelling(string raw, string expected) =>
        Assert.Equal(expected, OsNormalizer.WindowsVersion(raw));

    [Fact]
    public void DropdownValue_resolve_is_case_insensitive_even_with_ordinal_dictionary()
    {
        var ordinal = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Notebook"] = "opt-nb",
            ["Desktop"] = "opt-pc",
        };

        Assert.Equal("opt-nb", DropdownValue.Resolve("notebook", ordinal));
        Assert.Equal("opt-pc", DropdownValue.Resolve("DESKTOP", ordinal));
        Assert.Null(DropdownValue.Resolve("tablet", ordinal));
    }
}
