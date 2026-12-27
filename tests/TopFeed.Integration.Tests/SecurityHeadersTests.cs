using TopFeed.Host.Security;

namespace TopFeed.Integration.Tests;

public sealed class SecurityHeadersTests
{
    private static Dictionary<string, string> Policy(bool entra, bool development) =>
        SecurityHeaders.ContentPolicy(entra, development).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Split(' ', 2)).ToDictionary(d => d[0], d => d.Length > 1 ? d[1] : "");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Scripts_come_only_from_TopFeed_and_no_other_site_frames_a_page(bool entra, bool development)
    {
        var policy = Policy(entra, development);
        Assert.Equal("'self'", policy["script-src"]);
        Assert.Equal("'self'", policy["default-src"]);
        Assert.Equal("'self'", policy["base-uri"]);
        Assert.Equal("'none'", policy["object-src"]);
        Assert.Equal("'none'", policy["frame-ancestors"]);
    }

    [Fact]
    public void Only_development_connects_elsewhere_and_only_Entra_ID_takes_a_form()
    {
        Assert.Equal("'self'", Policy(false, false)["connect-src"]);
        Assert.Equal("'self'", Policy(false, false)["form-action"]);
        Assert.Contains("https:", Policy(true, false)["form-action"]);
        Assert.Contains("localhost", Policy(false, true)["connect-src"]);
    }

    /// <summary>The policy blocks scripts written into a page, so there must not be one.</summary>
    [Fact]
    public void No_page_contains_a_script_of_its_own()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "TopFeed.slnx"))) root = Path.GetDirectoryName(root)!;
        var files = Directory.EnumerateFiles(Path.Combine(root, "src", "TopFeed.Host"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs")).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")).ToList();
        Assert.NotEmpty(files);
        Assert.DoesNotContain(files, f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"<script(?![^>]*\ssrc=)[^>]*>|\son(click|load|error|submit)="""));
    }
}
