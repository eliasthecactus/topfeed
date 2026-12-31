using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using TopFeed.Host.Docs;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Integration.Tests;

/// <summary>The documentation is shown in the web app and on the website. Both read docs/nav.json and the same files.</summary>
public class DocsTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", ".."));
    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>The text outside code: fenced blocks and inline code are taken out.</summary>
    private static string Prose(string markdown)
        => Regex.Replace(Regex.Replace(markdown, @"^(> )?```[\s\S]*?^(> )?```", "", RegexOptions.Multiline), "`[^`\n]*`", "");

    private static bool Exists(string link)
    {
        var parts = link.Split('#');
        return DocsLibrary.Find(parts[0]) is { } page && (parts.Length == 1 || page.Ids.Contains(parts[1]));
    }

    [Fact]
    public void Navigation_lists_every_page_once()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Root, "docs"), "*.md", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Path.Combine(Root, "docs"), f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("node_modules/", StringComparison.Ordinal) && !f.StartsWith(".vitepress/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(files.Count > 50);
        Assert.Equal(files, DocsLibrary.Pages.Select(p => p.Path + ".md").Order(StringComparer.Ordinal));
        // Nothing else is built into the app, such as the packages of the website.
        Assert.Equal(files, DocsLibrary.Files.Where(f => f.EndsWith(".md", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Links_lead_to_pages_sections_and_pictures_that_exist()
    {
        var broken = new List<string>();
        var checkedLinks = 0;
        foreach (var page in DocsLibrary.Pages)
        {
            foreach (Match m in Regex.Matches(Prose(DocsLibrary.Source(page.Path)), @"\]\(([^)\s]+)\)"))
            {
                var link = m.Groups[1].Value;
                if (Regex.IsMatch(link, "^(https?|mailto):")) continue;
                checkedLinks++;
                var parts = link.Split('#');
                var target = parts[0].Length == 0 ? page.Path + ".md" : DocsLibrary.Resolve(page.Path, parts[0]);
                var ok = target.EndsWith(".md", StringComparison.Ordinal)
                    ? DocsLibrary.Pages.Any(p => p.Path + ".md" == target) && Exists(target[..^3] + (parts.Length > 1 ? "#" + parts[1] : ""))
                    : DocsLibrary.Files.Contains(target);
                if (!ok) broken.Add($"{page.Path}: {link}");
            }
        }
        Assert.Empty(broken);
        Assert.True(checkedLinks > 100);
    }

    [Fact]
    public void Pages_keep_to_what_the_app_and_the_website_show_the_same_way()
    {
        var odd = new List<string>();
        foreach (var page in DocsLibrary.Pages)
        {
            var source = DocsLibrary.Source(page.Path);
            var text = Prose(source);
            if (Regex.Count(text, "^# ", RegexOptions.Multiline) != 1 || !source.StartsWith("# ", StringComparison.Ordinal)) odd.Add($"{page.Path}: needs one title, in the first line");
            if (text.Contains("{{", StringComparison.Ordinal)) odd.Add($"{page.Path}: {{{{ outside code");
            if (Regex.IsMatch(Regex.Replace(text, @"<https?:[^>\s]+>", ""), @"</?[a-zA-Z][^>\n]*>")) odd.Add($"{page.Path}: HTML outside code");
            if (Regex.IsMatch(text, @"^\s*(!!!|\?\?\?|===) ", RegexOptions.Multiline)) odd.Add($"{page.Path}: a notice or tab in the old format");
            if (Regex.IsMatch(source, "[–—]")) odd.Add($"{page.Path}: a long dash");
        }
        Assert.Empty(odd);
    }

    [Fact]
    public void Help_links_of_the_app_lead_to_pages_that_exist()
    {
        var links = new[] { "TopFeed.Host", "TopFeed.Web", "TopFeed.Proxy" }.SelectMany(p => Directory.EnumerateFiles(Path.Combine(Root, "src", p, "Components"), "*.razor", SearchOption.AllDirectories))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "<PageHeader [^>]*Docs=\"([^\"]+)\"").Select(m => (File: Path.GetFileName(f), Link: m.Groups[1].Value))).ToList();
        Assert.True(links.Count >= 24);
        Assert.DoesNotContain(links, l => !Exists(l.Link));
        foreach (var type in Enum.GetValues<IntegrationType>())
        {
            Assert.NotEqual("sources/overview", DocsLibrary.PageOf(type));
            Assert.True(Exists(DocsLibrary.PageOf(type)), type.ToString());
        }
    }

    [Fact]
    public void Old_addresses_of_the_website_lead_to_sections_that_exist()
    {
        var moved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(Path.Combine(Root, "docs", ".vitepress", "redirects.json")))!;
        Assert.Equal(19, moved.Count);
        Assert.All(moved, m => Assert.True(m.Value.ContainsKey(""), m.Key));
        Assert.All(moved.SelectMany(m => m.Value.Values), target => Assert.True(Exists(target), target));
    }

    [Fact]
    public void Addresses_in_the_repository_lead_to_pages_that_exist()
    {
        foreach (var file in new[] { "README.md", "deploy/README.md", ".github/workflows/release.yml" })
        {
            var links = Regex.Matches(File.ReadAllText(Path.Combine(Root, file)), @"github\.io/topfeed/([a-z][\w/#-]*)").Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(links);
            Assert.All(links, l => Assert.True(Exists(l), $"{file}: {l}"));
        }
    }

    /// <summary>Without TZ the container runs in UTC, and every time on the pages is off by one or two hours.</summary>
    [Fact]
    public void Every_example_that_starts_TopFeed_sets_the_time_zone()
    {
        var starts = new List<string>();
        foreach (var file in new[] { "README.md", "docs/install/installation.md", "deploy/docker-compose.yml", "deploy/docker-compose.full.yml" })
        {
            var text = File.ReadAllText(Path.Combine(Root, file));
            starts.AddRange(Regex.Matches(text, @"docker run -d (?:.*\\\r?\n)+.*").Select(m => m.Value).Where(v => v.Contains("ghcr.io/eliasthecactus/topfeed")));
            // The service "topfeed" of a compose file, up to the next service or the end of the block.
            starts.AddRange(Regex.Matches(text, @"(?m)^  topfeed:\r?\n(?:(?: {4}.*)?\r?\n)+").Select(m => m.Value));
        }
        Assert.Equal(6, starts.Count);
        Assert.All(starts, v => Assert.Matches(@"\bTZ[:=]", v));
    }

    [Fact]
    public void Links_stay_in_the_app_and_other_sites_open_in_a_new_tab()
    {
        var index = DocsLibrary.Find(null)!;
        Assert.Contains("href=\"docs/install/installation\"", index.Html);
        Assert.Contains("href=\"docs/guide/dry-run#going-live\"", index.Html);
        Assert.Contains("src=\"docs/assets/dashboard.png\"", index.Html);
        Assert.Contains("<a href=\"https://eliasthecactus.github.io/topfeed/\" target=\"_blank\"", index.Html);
        Assert.Contains("markdown-alert-warning", index.Html);
        // A link to a section of the same page needs the address of the page: the app has a base address.
        Assert.DoesNotContain(DocsLibrary.Pages, p => Regex.IsMatch(p.Html, "href=\"(#|[^\":]*\\.md)"));
        using var image = DocsLibrary.OpenImage("assets/dashboard.png");
        Assert.NotNull(image);
        Assert.Null(DocsLibrary.OpenImage("nav.json"));
    }

    [Theory]
    [InlineData("POST /api/v1/ingest/device", "post-apiv1ingestdevice")]
    [InlineData("GET /api/v1/agent/extensions/{name}", "get-apiv1agentextensionsname")]
    [InlineData("Step 0: existing link and device IDs", "step-0-existing-link-and-device-ids")]
    [InlineData("Who can, and who can't?", "who-can-and-who-cant")]
    public void Slug_is_the_rule_of_the_website(string heading, string id) => Assert.Equal(id, DocsLibrary.Slug(heading));

    [Fact]
    public void Search_finds_sections_and_puts_titles_first()
    {
        Assert.Equal("guide/matching", DocsLibrary.Search("matching")[0].Page.Path);
        var hit = Assert.Single(DocsLibrary.Search("circuit breaker"), h => h.Heading == "Circuit breaker");
        Assert.Equal(("guide/alerts", "circuit-breaker"), (hit.Page.Path, hit.Id));
        Assert.Contains(DocsLibrary.Search("searchTimeoutMinutes"), h => h.Page.Path == "sources/active-directory" && h.Snippet.Contains("searchTimeoutMinutes"));
        Assert.Empty(DocsLibrary.Search("matching xyzzy"));
        Assert.Empty(DocsLibrary.Search(" a "));
        Assert.Empty(DocsLibrary.Search(null));
    }
}
