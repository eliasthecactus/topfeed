using System.Globalization;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;

namespace TopFeed.Core.Tests;

public class DeviceLinkTests
{
    private const string Gateway = "https://splashtop.corp.example.ch/";

    [Theory]
    [InlineData("LENOVO", "PF3ABC12", false, "https://pcsupport.lenovo.com/products/pf3abc12")]
    [InlineData("Lenovo Group Ltd.", " pf-3abc12 ", false, "https://pcsupport.lenovo.com/products/pf3abc12")]
    [InlineData("Lenovo", "J301ABCD", true, "https://datacentersupport.lenovo.com/products/j301abcd")]
    [InlineData("HP", "5CG1234ABC", false, null)]
    [InlineData(null, "PF3ABC12", false, null)]
    [InlineData("LENOVO", null, false, null)]
    [InlineData("LENOVO", "To be filled by O.E.M.", false, null)]
    [InlineData("LENOVO", "1S21CB000SMZPF3ABC12", false, null)] // product number and serial number in one
    public void Lenovo_devices_link_to_their_support_page(string? manufacturer, string? serial, bool server, string? expected) =>
        Assert.Equal(expected, DeviceLinks.LenovoPage(manufacturer, serial, server));

    [Theory]
    [InlineData("st-business://com.splashtop.business?uuid={uuid}", "st-business://com.splashtop.business?uuid=a%26b%20c")]
    [InlineData("st-business://com.splashtop.business?account=&mac={mac}", "st-business://com.splashtop.business?account=&mac=3C5282AABBCC")]
    [InlineData("splashtop-onprem://connect/{macWithColons}/{uuid}", "splashtop-onprem://connect/3C:52:82:AA:BB:CC/a%26b%20c")]
    [InlineData("https://splashtop.corp.example.ch/web/connect?id={uuid}", "https://splashtop.corp.example.ch/web/connect?id=a%26b%20c")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_session_link_gets_the_values_of_the_computer(string? template, string? expected)
    {
        Assert.Null(DeviceLinks.SessionError(template, Gateway));
        Assert.Equal(expected, DeviceLinks.Session(template, Gateway, "a&b c", "3c-52-82-aa-bb-cc"));
    }

    [Fact]
    public void Without_the_value_a_session_link_needs_there_is_none()
    {
        Assert.Null(DeviceLinks.Session("st-business://x?mac={mac}", Gateway, "id", null));
        Assert.Null(DeviceLinks.Session("st-business://x?uuid={uuid}", Gateway, " ", "3c:52:82:aa:bb:cc"));
        Assert.NotNull(DeviceLinks.Session("st-business://x?uuid={uuid}", Gateway, "id", null));
    }

    [Theory]
    [InlineData("javascript:alert('{uuid}')")]
    [InlineData("data:text/html,{uuid}")]
    [InlineData("file:///etc/{uuid}")]
    [InlineData("http://splashtop.corp.example.ch/{uuid}")]
    [InlineData("https://elsewhere.example/{uuid}")]
    [InlineData("https://splashtop.corp.example.ch@elsewhere.example/{uuid}")]
    [InlineData("https://{uuid}.elsewhere.example/")]
    [InlineData("https://splashtop.corp.example.ch.elsewhere.example/{uuid}")]
    [InlineData("st-business://com.splashtop.business")]              // the same computer for every device
    [InlineData("st-business://x?uuid={uuid}&name={hostname}")]       // unknown placeholder
    [InlineData("st-business://x?uuid={uuid} --run")]
    [InlineData("{uuid}://x")]
    public void Only_the_app_and_the_gateway_can_be_the_target_of_a_session_link(string template)
    {
        Assert.NotNull(DeviceLinks.SessionError(template, Gateway));
        Assert.Null(DeviceLinks.Session(template, Gateway, "javascript:x", "3c:52:82:aa:bb:cc"));
    }

    [Fact]
    public void An_https_session_link_needs_a_gateway() => Assert.NotNull(DeviceLinks.SessionError("https://splashtop.corp.example.ch/{uuid}", null));
}

public class WarrantyTests
{
    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public void The_service_that_ends_last_counts()
    {
        var w = Warranty.Of(
        [
            new("3 Year Depot", "Base", Day("2024-03-01"), Day("2027-02-28")), new("5 Year Premier", "Upgrade", Day("2024-03-05"), Day("2029-02-28")),
            new("Battery", "Extended", Day("2024-03-01"), Day("2025-02-28")),
        ], Day("2024-02-20"));
        Assert.Equal([(FieldKeys.WarrantyStart, "2024-03-01"), (FieldKeys.WarrantyEnd, "2029-02-28"), (FieldKeys.WarrantyName, "5 Year Premier"), (FieldKeys.ShippedOn, "2024-02-20")], w.Fields());
    }

    [Fact]
    public void Of_two_that_end_together_the_one_bought_on_top_gives_the_name()
    {
        WarrantyPeriod basic = new("3 Year Depot", "Base", Day("2024-03-01"), Day("2027-02-28")), premier = new("3 Year Premier", "Upgrade", Day("2024-03-01"), Day("2027-02-28"));
        Assert.Equal("3 Year Premier", Warranty.Of([basic, premier], null).Name);
        Assert.Equal("3 Year Premier", Warranty.Of([premier, basic], null).Name);
    }

    [Fact]
    public void What_the_manufacturer_does_not_say_is_left_out()
    {
        Assert.Empty(Warranty.Of([], null).Fields());
        Assert.Equal([(FieldKeys.ShippedOn, "2024-02-20")], Warranty.Of([], Day("2024-02-20")).Fields());
        Assert.Null(Warranty.Of([new("No end", null, Day("2024-03-01"), null)], null).Name);
    }

    [Theory]
    [InlineData("2027-05-11", "Premier Support", "Until 2027-05-11 (Premier Support)")]
    [InlineData("2026-12-29", null, "Until 2026-12-29")]
    [InlineData("2026-12-28", " ", "Ended on 2026-12-28")]
    [InlineData(null, "Premier Support", null)]
    [InlineData("soon", null, null)]
    public void The_warranty_in_words(string? end, string? name, string? expected) => Assert.Equal(expected, Warranty.Describe(end, name, Day("2026-12-29")));
}

/// <summary>TOPdesk returns a date field as a timestamp: the day TopFeed wrote must not look like a change made by a person.</summary>
public class TopdeskDateTests
{
    private static readonly FieldMapping[] Mapping = [new(FieldKeys.WarrantyEnd, "warranty")];
    private static DateOnly? Read(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
        ? DateOnly.FromDateTime(t.ToOffset(TimeSpan.FromHours(1)).DateTime) : null;

    private static TopdeskChangeSet Compute(string? topdesk, string? pushed, string wanted = "2027-01-11") => TopdeskDiff.Compute(
        new MergedDevice(new Dictionary<string, MergedField> { [FieldKeys.WarrantyEnd] = new(wanted, SourceKind.Lenovo, "PF3ABC12", null, "test") }, null),
        new Dictionary<string, string?> { ["warranty"] = topdesk }, pushed is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["warranty"] = pushed }, Mapping, Read);

    [Theory]
    [InlineData("2027-01-11")]
    [InlineData("2027-01-11T00:00:00.000+0100")]
    [InlineData("2027-01-10T23:00:00.000Z")]
    public void The_same_day_is_no_change(string topdesk)
    {
        Assert.True(Compute(topdesk, null).IsEmpty);
        var set = Compute(topdesk, "2027-01-11");
        Assert.True(set.IsEmpty && set.Conflicts.Count == 0);
    }

    [Fact]
    public void Another_day_is_a_change_and_one_a_person_entered_is_kept()
    {
        Assert.Equal("2029-01-11", Assert.Single(Compute("2027-01-11T00:00:00.000+0100", "2027-01-11", "2029-01-11").Changes).NewValue);
        var byHand = Compute("2028-06-30T00:00:00.000+0200", "2027-01-11");
        Assert.True(byHand.IsEmpty);
        Assert.Single(byHand.Conflicts);
    }
}
