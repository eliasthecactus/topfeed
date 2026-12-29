using TopFeed.Core.Reconciliation;

namespace TopFeed.Core.Tests;

public class SupportPageTests
{
    private static readonly SupportLinksConfig Defaults = new();

    private static SupportLinksConfig Own(params (string Manufacturer, string Address)[] links) => new() { Own = links.Select(l => new OwnSupportLink(l.Manufacturer, l.Address)).ToList() };

    [Theory]
    [InlineData("LENOVO", "ThinkPad T14 Gen 4", "PF3ABC12", false, "https://pcsupport.lenovo.com/products/pf3abc12")]
    [InlineData("Lenovo Group Ltd.", null, " pf-3abc12 ", false, "https://pcsupport.lenovo.com/products/pf3abc12")]
    [InlineData("Lenovo", "ThinkSystem SR650", "J301ABCD", true, "https://datacentersupport.lenovo.com/products/j301abcd")]
    [InlineData("LENOVO", null, "1S21CB000SMZPF3ABC12", false, null)] // product number and serial number in one
    [InlineData("Dell Inc.", "Latitude 7440", "abc1234", false, "https://www.dell.com/support/home/en-us/product-support/servicetag/ABC1234")]
    [InlineData("Dell Inc.", "PowerEdge R760", "ABC1234", true, "https://www.dell.com/support/home/en-us/product-support/servicetag/ABC1234")]
    [InlineData("Dell Inc.", "Latitude 7440", "ABC12345", false, null)] // a service tag has seven characters
    [InlineData("HPE", "ProLiant DL380 Gen11", "CZJ1234ABC", true, "https://partsurfer.hpe.com/Search.aspx?SearchText=CZJ1234ABC")]
    [InlineData("Hewlett Packard Enterprise", "ProLiant DL360 Gen10", "CZJ1234ABC", true, "https://partsurfer.hpe.com/Search.aspx?SearchText=CZJ1234ABC")]
    [InlineData("HP", "ProLiant DL380p Gen8", "CZJ1234ABC", true, "https://partsurfer.hpe.com/Search.aspx?SearchText=CZJ1234ABC")]
    [InlineData("HP", "HP EliteBook 840 G9", "5CG1234ABC", false, null)]
    [InlineData("Apple", "iPhone 15", "F2LABC1234", false, "https://checkcoverage.apple.com/?sn=F2LABC1234")]
    [InlineData("Apple Inc.", "MacBookPro18,3", "C02ABC1DEF2G", false, "https://checkcoverage.apple.com/?sn=C02ABC1DEF2G")]
    [InlineData("samsung", "SM-X306B", "R52ABC12345", false, null)]
    [InlineData(null, null, "PF3ABC12", false, null)]
    [InlineData("LENOVO", null, null, false, null)]
    [InlineData("Dell Inc.", null, "None", false, null)]
    [InlineData("LENOVO", null, "To be filled by O.E.M.", false, null)]
    public void Known_manufacturers_have_a_page(string? manufacturer, string? model, string? serial, bool server, string? expected) =>
        Assert.Equal(expected, SupportPages.Of(Defaults, manufacturer, model, serial, server)?.Url);

    [Fact]
    public void The_button_has_the_name_of_the_manufacturer()
    {
        Assert.Equal("HPE page", SupportPages.Of(Defaults, "HP", "ProLiant DL380p Gen8", "CZJ1234ABC", true)?.Text);
        Assert.Equal("Lenovo page", SupportPages.Of(Defaults, "LENOVO", null, "J301ABCD", true)?.Text);
        Assert.Equal("HP page", SupportPages.Of(Own((" HP ", "https://hp.example/{serial}")), "Hewlett-Packard", null, "5CG1234ABC", false)?.Text);
    }

    [Fact]
    public void Built_in_addresses_are_valid_and_their_keys_unique()
    {
        Assert.All(SupportPages.BuiltIn, p => Assert.Null(SupportPages.AddressError(p.Address)));
        Assert.All(SupportPages.BuiltIn, p => Assert.False(SupportPages.IsSameForAll(p.Address)));
        Assert.Equal(SupportPages.BuiltIn.Count, SupportPages.BuiltIn.Select(p => p.Key).Distinct().Count());
    }

    [Fact]
    public void A_changed_address_replaces_the_built_in_one()
    {
        var config = new SupportLinksConfig { Addresses = new() { ["dell"] = " https://www.dell.com/de-ch/{serial}?m={model} ", ["lenovo"] = "", ["apple"] = "javascript:alert(1)" } };
        Assert.Equal("https://www.dell.com/de-ch/ABC1234?m=Latitude%207440", SupportPages.Of(config, "Dell Inc.", "Latitude 7440", "ABC1234", false)?.Url);
        Assert.Null(SupportPages.Of(config, "Dell Inc.", null, "ABC1234", false)); // no model to fill in
        Assert.Equal("https://pcsupport.lenovo.com/products/pf3abc12", SupportPages.Of(config, "LENOVO", null, "PF3ABC12", false)?.Url);
        Assert.Null(SupportPages.Of(config, "Apple", null, "F2LABC1234", false)); // never a script, whatever is stored

        // Without the serial number in the address, a device needs none.
        var general = new SupportLinksConfig { Addresses = new() { ["apple"] = "https://support.apple.com/" } };
        Assert.Equal("https://support.apple.com/", SupportPages.Of(general, "Apple", null, null, false)?.Url);
    }

    [Theory]
    [InlineData("HP Inc.", "HP EliteBook 840 G9", "5CG1234ABC", "https://hp.example/5CG1234ABC")]
    [InlineData("HP", "ProLiant DL380p Gen8", "CZJ1234ABC", "https://partsurfer.hpe.com/Search.aspx?SearchText=CZJ1234ABC")]
    [InlineData("samsung", "SM-X306B", null, "https://samsung.example/?q=SM-X306B")]
    [InlineData("Getac Technology Corporation", "S410", "RK-1234/5", "https://getac.example/RK-1234%2F5")] // as reported, a separator can matter
    [InlineData("Getacular", "X", "RK12345", null)]
    [InlineData("Panasonic Connect Co., Ltd.", "FZ-55", "4KTYA12345", "https://connect.example/4KTYA12345")]
    [InlineData("Panasonic Corporation", "CF-33", "4KTYA12345", "https://panasonic.example/4KTYA12345")]
    [InlineData("Getac", "S410", "Default string", null)]
    public void Own_links_are_for_one_manufacturer(string manufacturer, string? model, string? serial, string? expected) =>
        Assert.Equal(expected, SupportPages.Of(Own(("HP", "https://hp.example/{serial}"), ("Samsung", "https://samsung.example/?q={model}"), ("Getac", "https://getac.example/{serial}"),
            ("Panasonic", "https://panasonic.example/{serial}"), ("Panasonic Connect", "https://connect.example/{serial}")), manufacturer, model, serial, false)?.Url);

    [Theory]
    [InlineData("https://support.example.com/device/{serial}", true)]
    [InlineData("https://support.example.com:8443/?s={serial}&m={model}#x", true)]
    [InlineData("https://support.example.com/warranty", true)]
    [InlineData("", false)]
    [InlineData("support.example.com/{serial}", false)]
    [InlineData("http://support.example.com/{serial}", false)]
    [InlineData("javascript:alert('{serial}')", false)]
    [InlineData("data:text/html,{serial}", false)]
    [InlineData("https://{serial}.example.com/", false)] // a value of the device would choose the website
    [InlineData("https://example.com{model}/", false)]
    [InlineData("https://user:pw@example.com/{serial}", false)]
    [InlineData("https://example.com/{SERIAL}", false)]
    [InlineData("https://example.com/{serialnumber}", false)]
    [InlineData("https://example.com/{serial", false)]
    [InlineData("https://example.com/{ser}ial}", false)]
    [InlineData("https://example.com/a b/{serial}", false)]
    [InlineData("https://example.com/\"{serial}", false)]
    public void Only_a_page_of_one_website_can_be_an_address(string address, bool allowed)
    {
        Assert.Equal(allowed, SupportPages.AddressError(address) is null);
        Assert.Equal(allowed, SupportPages.Of(Own(("Getac", address)), "Getac", "S410", "RK12345", false) is not null);
    }

    [Fact]
    public void An_own_link_needs_a_manufacturer_that_is_not_in_the_table()
    {
        Assert.NotNull(SupportPages.ManufacturerError(" ", []));
        Assert.Contains("Dell", SupportPages.ManufacturerError("DELL Inc.", []));
        Assert.Contains("HPE", SupportPages.ManufacturerError("Hewlett Packard Enterprise", []));
        Assert.Contains("Lenovo", SupportPages.ManufacturerError("lenovo", []));
        Assert.Contains("twice", SupportPages.ManufacturerError("HP", ["Samsung", "Hewlett-Packard"]));
        Assert.Null(SupportPages.ManufacturerError("HP", ["Samsung"]));
    }
}
