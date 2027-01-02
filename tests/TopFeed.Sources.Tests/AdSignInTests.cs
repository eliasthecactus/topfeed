using TopFeed.Sources.ActiveDirectory;

namespace TopFeed.Sources.Tests;

public sealed class AdSignInTests
{
    [Theory]
    [InlineData("S-1-5-21-3623811015-3361044348-30300820-1013", "010500000000000515000000C7F7FED77C7755C8945ACE01F5030000")]
    [InlineData("S-1-5-32-544", "01020000000000052000000020020000")]
    public void A_sid_is_read_and_written(string text, string hex)
    {
        Assert.Equal(text, AdConvert.Sid(Convert.FromHexString(hex)));
        Assert.Equal(hex, Convert.ToHexString(AdConvert.SidBytes(text)!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("IT")]
    [InlineData("S-1-5")]
    [InlineData("S-2-5-21-1")]
    [InlineData("S-1-5-21-4294967296")]
    [InlineData("S-1-5-21--1")]
    [InlineData("S-1-5-21-1)(objectClass=*")]
    public void Anything_else_is_no_sid(string? text) => Assert.Null(AdConvert.SidBytes(text));

    [Fact]
    public void Bytes_that_are_no_sid_are_refused()
    {
        foreach (var bytes in new byte[]?[] { null, [], [1, 1, 0, 0, 0, 0, 0, 5], [2, 0, 0, 0, 0, 0, 0, 5], [1, 1, 0, 0, 0, 0, 0, 5, 1, 2, 3] }) Assert.Null(AdConvert.Sid(bytes));
    }

    [Theory]
    [InlineData("anna", "(sAMAccountName=anna)")]
    [InlineData(" anna ", "(sAMAccountName=anna)")]
    [InlineData(@"CORP\anna", "(sAMAccountName=anna)")]
    [InlineData("anna@corp.example.ch", "(userPrincipalName=anna@corp.example.ch)")]
    [InlineData("*", @"(sAMAccountName=\2a)")]
    [InlineData("a)(objectClass=*", @"(sAMAccountName=a\29\28objectClass=\2a)")]
    public void A_name_becomes_a_filter_for_one_person(string login, string expected) =>
        Assert.Equal($"(&(objectCategory=person)(objectClass=user){expected})", AdSignIn.LoginFilter(login));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"CORP\")]
    [InlineData("an\0na")]
    [InlineData("an\nna")]
    public void Not_a_name(string login) => Assert.Null(AdSignIn.LoginFilter(login));

    [Theory]
    [InlineData("532", "expired")]
    [InlineData("773", "change your password")]
    [InlineData("533", "disabled")]
    // A wrong password, an unknown name and a locked account say nothing to a stranger.
    [InlineData("52e", null)]
    [InlineData("525", null)]
    [InlineData("775", null)]
    public void Only_reasons_behind_a_right_password_are_told(string code, string? expected)
    {
        var reason = AdErrors.PersonRefused($"80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data {code}, v4563");
        if (expected is null) Assert.Null(reason);
        else Assert.Contains(expected, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_group_says_where_it_is() => Assert.Equal("corp.example.ch/Groups/IT", AdSignIn.Place(@"CN=Team\, Bern,OU=IT,OU=Groups,DC=corp,DC=example,DC=ch"));
}
