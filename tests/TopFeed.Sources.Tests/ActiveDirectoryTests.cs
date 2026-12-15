using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.ActiveDirectory;

namespace TopFeed.Sources.Tests;

public class ActiveDirectoryTests
{
    [Fact]
    public void ObjectGuid_bytes_use_AD_byte_order()
    {
        // AD stores objectGUID with the first three groups little-endian; this is the LDAP wire form of
        // {01020304-0506-0708-090a-0b0c0d0e0f10}.
        byte[] bytes = [0x04, 0x03, 0x02, 0x01, 0x06, 0x05, 0x08, 0x07, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f, 0x10];
        Assert.Equal("01020304-0506-0708-090a-0b0c0d0e0f10", AdConvert.ObjectGuid(bytes));
        Assert.Null(AdConvert.ObjectGuid([1, 2, 3]));
    }

    [Theory]
    [InlineData("133780000000000000", "2024-12-06T23:06:40Z")]
    [InlineData("0", null)]
    [InlineData("9223372036854775807", null)]
    [InlineData("", null)]
    public void FileTime_is_converted(string raw, string? expected)
    {
        var actual = AdConvert.FileTime(raw);
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), actual);
    }

    [Fact]
    public void Dn_gives_ou_path_and_domain()
    {
        const string dn = @"CN=PC\, Test,OU=Clients,OU=Zurich,DC=corp,DC=example,DC=ch";
        Assert.Equal("ou=clients,ou=zurich,dc=corp,dc=example,dc=ch", AdConvert.OuPath(dn));
        Assert.Equal("corp.example.ch", AdConvert.Domain(dn));
    }

    [Fact]
    public void Map_uses_max_of_lastLogonTimestamp_and_pwdLastSet_and_disabled_bit()
    {
        var guid = Guid.NewGuid();
        var older = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var newer = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var c = new AdComputer("CN=NB-1001,OU=Clients,DC=corp,DC=example,DC=ch", guid.ToByteArray(), "NB-1001", null,
            "Windows 11 Enterprise", "10.0 (26100)", older.ToFileTime().ToString(), newer.ToFileTime().ToString(), "4098", "20261125103000.0Z");

        var r = AdMapper.Map("ad", c)!;

        Assert.Equal(SourceKind.ActiveDirectory, r.Source);
        Assert.Equal(guid.ToString(), r.RecordId);
        Assert.Equal(guid.ToString(), r.Ids.AdObjectGuid);
        Assert.Equal("NB-1001", r.Ids.Hostname); // cn fallback when dNSHostName is missing
        Assert.Equal(newer, r.LastSeen);
        Assert.Equal("ou=clients,dc=corp,dc=example,dc=ch", r.Field(FieldKeys.OuPath));
        Assert.Equal("corp.example.ch", r.Field(FieldKeys.Domain));
        Assert.NotNull(r.Disabled);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 10, 30, 0, TimeSpan.Zero), r.Disabled!.Since);
        Assert.Null(r.Ids.Serial);
        Assert.Empty(r.Adapters);
    }

    [Theory]
    [InlineData("  Reception desk,\r\n  2nd floor ", "Reception desk, 2nd floor")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Description_is_requested_and_mapped_as_one_line(string? value, string? expected)
    {
        Assert.Contains("description", AdMapper.Attributes);
        var c = new AdComputer("CN=X,DC=a", Guid.NewGuid().ToByteArray(), "X", "x.a", null, null, null, null, "4096", null, value);
        Assert.Equal(expected, AdMapper.Map("ad", c)!.Field(FieldKeys.Description));
    }

    [Fact]
    public void Enabled_account_has_no_disable_signal_and_no_secret_attributes_are_requested()
    {
        var c = new AdComputer("CN=X,DC=a", Guid.NewGuid().ToByteArray(), "X", "x.a", null, null, null, null, "4096", null);
        Assert.Null(AdMapper.Map("ad", c)!.Disabled);
        Assert.DoesNotContain(AdMapper.Attributes, a => a.Contains("LAPS", StringComparison.OrdinalIgnoreCase)
            || a.Contains("AdmPwd", StringComparison.OrdinalIgnoreCase) || a.Contains("FVE", StringComparison.OrdinalIgnoreCase));
    }
}
