using TopFeed.Core.Model;
using TopFeed.Core.Software;

namespace TopFeed.Core.Tests;

/// <summary>When software was installed or last updated, as far as a source says so.</summary>
public class InstallDateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly SoftwareRules Rules = new();

    [Theory]
    [InlineData("2026-11-03", "2026-11-03")]
    [InlineData(" 2026-11-03 ", "2026-11-03")]
    [InlineData("2026-11-03T00:00:00Z", "2026-11-03")]
    [InlineData("2026-11-03T00:00:00.000Z", "2026-11-03")]
    [InlineData("2026-11-03 21:45:35", "2026-11-03")]
    [InlineData("2026-11-03T00:30:00+02:00", "2026-11-02")]
    [InlineData("03/11/2026", null)]      // March or November
    [InlineData("20261103", null)]        // The agent turns it into a day first
    [InlineData("2026-02-30", null)]
    [InlineData("2026-13-40T00:00:00Z", null)]
    [InlineData("1970-01-01T00:00:00Z", null)]
    [InlineData("1601-01-01", null)]
    [InlineData("0001-01-01T00:00:00Z", null)]
    [InlineData("2999-01-01", null)]
    [InlineData("yesterday, or so", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_day_that_can_be_one_is_read(string? text, string? expected) =>
        Assert.Equal(expected, InstallDate.Read(text)?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    private static readonly DateOnly Day = new(2026, 11, 3), Earlier = new(2026, 5, 1);
    private static readonly SoftwareItem Msi = new("Contoso Reader", "2.0", "Contoso Ltd.", UpgradeCode: "{23170F69-40C1-2702-0000-000004000000}");

    /// <summary>The agent reported at <c>Now</c>, Falcon saw the device 20 minutes later.</summary>
    private static List<string> Dates(SoftwareItem agent, SoftwareItem falcon) => EffectiveSoftwareCalculator.Calculate(
        [new(SourceKind.PushAgent, Now, new([agent], true)), new(SourceKind.CrowdStrike, Now.AddMinutes(20), new([falcon], true))], Rules)
        .Select(i => $"{i.Version} {i.Source} {i.InstalledOn:yyyy-MM-dd}".Trim()).ToList();

    [Fact]
    public void The_date_is_the_one_of_the_source_that_counts_or_else_of_another_with_the_same_version()
    {
        // Both know the product by its name: the agent is named, although Falcon's report is newer.
        SoftwareItem name = new("Contoso Reader", "2.0", "Contoso");
        Assert.Equal(["2.0 PushAgent 2026-11-03"], Dates(name with { InstalledOn = Day }, name with { InstalledOn = Earlier }));
        Assert.Equal(["2.0 PushAgent 2026-11-03"], Dates(name with { InstalledOn = Day }, name));
        Assert.Equal(["2.0 PushAgent 2026-05-01"], Dates(name, name with { InstalledOn = Earlier }));
        Assert.Equal(["2.0 PushAgent"], Dates(name, name));
        // The agent knows it by its MSI code, Falcon by its name: two entries here, one row in the catalog, one date.
        Assert.Equal(["2.0 PushAgent 2026-05-01", "2.0 CrowdStrike 2026-05-01"], Dates(Msi, new("Contoso Reader", "2.0", "Contoso Ltd.", InstalledOn: Earlier)));
    }

    [Fact]
    public void The_date_of_another_version_is_not_taken()
    {
        // Falcon still lists the version from before the update.
        Assert.Equal(["2.0 PushAgent"], Dates(Msi, new("Contoso Reader", "1.0", "Contoso Ltd.", InstalledOn: Earlier)));
        Assert.Equal(["2.0 PushAgent 2026-11-03"], Dates(Msi with { InstalledOn = Day }, new("Contoso Reader", "1.0", "Contoso Ltd.", InstalledOn: Earlier)));
    }
}
