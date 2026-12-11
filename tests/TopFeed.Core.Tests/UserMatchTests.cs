using TopFeed.Core.Matching;

namespace TopFeed.Core.Tests;

public class UserMatchTests
{
    [Theory]
    [InlineData(@"CORP\jdoe", "jdoe@corp.example", true)]
    [InlineData("JDoe@corp.example", "jdoe", true)]
    [InlineData(@"corp\jdoe", @"OTHER\JDOE", true)]
    [InlineData(@"CORP\jdoe", "jdoe2@corp.example", false)]
    [InlineData("jdoe", null, false)]
    [InlineData("", "", false)]
    [InlineData(@"CORP\", @"CORP\", false)]
    public void Users_are_compared_by_account_name(string? a, string? b, bool same) =>
        Assert.Equal(same, DeviceMatcher.SameUser(a, b));
}
