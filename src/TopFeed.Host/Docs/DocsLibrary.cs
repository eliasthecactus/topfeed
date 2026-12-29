using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Host.Docs;

public sealed record DocsSection(string Title, IReadOnlyList<DocsPage> Pages);

public sealed record DocsHeading(int Level, string Text, string Id);

/// <summary>A search result: a page, or a section of it when <see cref="Id"/> is not empty.</summary>
public sealed record DocsHit(DocsPage Page, string Heading, string Id, string Snippet);

/// <summary>One page of the documentation. <see cref="Path"/> is its place in docs/ without the extension.</summary>
public sealed class DocsPage
{
    /// <summary>A part of the page under one heading, as plain text for the search. The first one has no heading.</summary>
    internal sealed record Part(string Heading, string Id, string Text);

    internal DocsPage(string path, string section, string title, string html, IReadOnlyList<DocsHeading> headings, IReadOnlySet<string> ids, IReadOnlyList<Part> parts)
        => (Path, Section, Title, Html, Headings, Ids, Parts) = (path, section, title, html, headings, ids, parts);

    public string Path { get; }
    public string Section { get; }
    public string Title { get; }
    public string Html { get; }

    /// <summary>The headings for "On this page" (levels 2 and 3).</summary>
    public IReadOnlyList<DocsHeading> Headings { get; }

    /// <summary>The ids of all headings, to check links.</summary>
    public IReadOnlySet<string> Ids { get; }
    internal IReadOnlyList<Part> Parts { get; }

    public string Url => Path == DocsLibrary.Index ? "docs" : $"docs/{Path}";
}

/// <summary>
/// The documentation built into TopFeed: the Markdown files of docs/, in the order of docs/nav.json. The same files
/// make the website (docs/.vitepress), which has the same rule for the ids of headings.
/// </summary>
public static partial class DocsLibrary
{
    public const string Index = "index";
    private const string Prefix = "TopFeed.Docs/";
    private const int MaxHits = 20;

    private static readonly Assembly Assembly = typeof(DocsLibrary).Assembly;

    // Resource names keep the folder separator of the machine that built them.
    private static readonly Dictionary<string, string> Resources = Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
        .ToDictionary(n => n[Prefix.Length..].Replace('\\', '/'), StringComparer.Ordinal);

    // Raw HTML is switched off: whatever looks like a tag is shown as text.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseAlertBlocks().UseAutoLinks().DisableHtml().Build();

    private static readonly Lazy<IReadOnlyList<DocsSection>> LazySections = new(Load);
    private static readonly Lazy<IReadOnlyList<DocsPage>> LazyPages = new(() => LazySections.Value.SelectMany(s => s.Pages).ToList());
    private static readonly Lazy<Dictionary<string, DocsPage>> ByPath = new(() => LazyPages.Value.ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyList<DocsSection> Sections => LazySections.Value;

    /// <summary>All pages in reading order.</summary>
    public static IReadOnlyList<DocsPage> Pages => LazyPages.Value;

    /// <summary>The files that are built in, by their path in docs/.</summary>
    public static IReadOnlyCollection<string> Files => Resources.Keys;

    public static DocsPage? Find(string? path)
        => ByPath.Value.GetValueOrDefault(path?.Trim('/') is { Length: > 0 } p ? p : Index);

    /// <summary>The page about a kind of integration: what it delivers and its settings.</summary>
    public static string PageOf(IntegrationType type) => type switch
    {
        IntegrationType.PushAgent => "sources/push-agent",
        IntegrationType.ActiveDirectory => "sources/active-directory",
        IntegrationType.Intune => "sources/intune",
        IntegrationType.CrowdStrike => "sources/crowdstrike",
        IntegrationType.Splashtop => "sources/splashtop",
        IntegrationType.VCenter => "sources/vcenter",
        IntegrationType.Topdesk => "sources/topdesk",
        IntegrationType.Azure => "sources/azure",
        IntegrationType.SentinelOne => "sources/sentinelone",
        IntegrationType.TenableOt => "sources/tenable-ot",
        IntegrationType.Lenovo => "sources/lenovo",
        _ => "sources/overview",
    };

    public static Stream? OpenImage(string path)
        => path.EndsWith(".png", StringComparison.Ordinal) && Resources.TryGetValue(path, out var name) ? Assembly.GetManifestResourceStream(name) : null;

    /// <summary>The Markdown text of a page.</summary>
    public static string Source(string path)
    {
        using var reader = new StreamReader(Assembly.GetManifestResourceStream(Resources[path + ".md"])!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The id of a heading. docs/.vitepress/config.mjs has the same rule.</summary>
    public static string Slug(string text)
        => Dashes().Replace(NotInSlug().Replace(text.Normalize(NormalizationForm.FormKD).ToLowerInvariant(), "").Trim(), "-");

    /// <summary>The path in docs/ a relative link leads to, as seen from the page that contains it.</summary>
    public static string Resolve(string fromPage, string link)
    {
        var parts = fromPage.Split('/')[..^1].ToList();
        foreach (var part in link.Split('/'))
        {
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (part is not ("" or ".")) parts.Add(part);
        }
        return string.Join('/', parts);
    }

    /// <summary>Sections that contain every word of the query. Hits in a page title come first, then in a heading, then in the text.</summary>
    public static IReadOnlyList<DocsHit> Search(string? query)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToList();
        if (words.Count == 0) return [];
        var hits = new List<(int Score, DocsHit Hit)>();
        foreach (var page in Pages)
        {
            var inTitle = words.Count(w => Has(page.Title, w));
            foreach (var part in page.Parts)
            {
                var first = part.Id.Length == 0;
                if (!words.All(w => Has(part.Heading, w) || Has(part.Text, w) || (first && Has(page.Title, w)))) continue;
                var score = (first ? 100 * inTitle : 0) + 10 * words.Count(w => Has(part.Heading, w)) + inTitle;
                hits.Add((score, new DocsHit(page, part.Heading, part.Id, Snippet(part.Text, words))));
            }
        }
        return hits.OrderByDescending(h => h.Score).Take(MaxHits).Select(h => h.Hit).ToList();
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static string Snippet(string text, List<string> words)
    {
        var at = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = at < 50 ? 0 : text.IndexOf(' ', at - 50) + 1;
        var end = Math.Min(text.Length, start + 160);
        return (start > 0 ? "… " : "") + text[start..end].Trim() + (end < text.Length ? " …" : "");
    }

    private sealed record NavSection(string Title, string[] Pages);

    private static IReadOnlyList<DocsSection> Load()
    {
        using var stream = Assembly.GetManifestResourceStream(Resources["nav.json"])!;
        var nav = JsonSerializer.Deserialize<NavSection[]>(stream, JsonSerializerOptions.Web)!;
        return nav.Select(s => new DocsSection(s.Title, s.Pages.Select(p => Read(p, s.Title)).ToList())).ToList();
    }

    private static DocsPage Read(string path, string section)
    {
        var document = Markdown.Parse(Source(path), Pipeline);
        var title = path;
        var headings = new List<DocsHeading>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<DocsPage.Part>();
        var (partHeading, partId, text) = ("", "", new StringBuilder());

        foreach (var block in document)
        {
            if (block is not HeadingBlock heading)
            {
                AppendText(block, text);
                continue;
            }
            var name = PlainText(heading.Inline);
            var slug = Slug(name);
            var id = slug;
            for (var n = 1; !ids.Add(id); n++) id = string.Create(CultureInfo.InvariantCulture, $"{slug}-{n}");
            heading.GetAttributes().Id = id;
            if (heading.Level == 1)
            {
                title = name;
                continue;
            }
            if (heading.Level <= 3) headings.Add(new DocsHeading(heading.Level, name, id));
            parts.Add(new DocsPage.Part(partHeading, partId, Clean(text)));
            (partHeading, partId, text) = (name, id, new StringBuilder());
        }
        parts.Add(new DocsPage.Part(partHeading, partId, Clean(text)));

        foreach (var link in document.Descendants<LinkInline>()) Rewrite(link, path);
        foreach (var link in document.Descendants<AutolinkInline>()) OpenOutside(link);
        var html = document.ToHtml(Pipeline)
            .Replace("<table>", "<div class=\"tf-docs-table\"><table>", StringComparison.Ordinal)
            .Replace("</table>", "</table></div>", StringComparison.Ordinal);
        return new DocsPage(path, section, title, html, headings, ids, parts);
    }

    /// <summary>Links between pages become addresses in the app (relative to its base address), links to other sites open in a new tab.</summary>
    private static void Rewrite(LinkInline link, string page)
    {
        var url = link.Url ?? "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
        {
            OpenOutside(link);
            return;
        }
        var hash = url.IndexOf('#');
        var file = hash < 0 ? url : url[..hash];
        var target = file.Length == 0 ? page : Resolve(page, file);
        if (link.IsImage)
        {
            link.Url = "docs/" + target;
            return;
        }
        if (target.EndsWith(".md", StringComparison.Ordinal)) target = target[..^3];
        link.Url = (target == Index ? "docs" : "docs/" + target) + (hash < 0 ? "" : url[hash..]);
    }

    private static void OpenOutside(MarkdownObject link)
    {
        link.GetAttributes().AddPropertyIfNotExist("target", "_blank");
        link.GetAttributes().AddPropertyIfNotExist("rel", "noreferrer");
    }

    private static string PlainText(ContainerInline? inline)
    {
        var text = new StringBuilder();
        if (inline is not null) AppendInline(inline, text);
        return text.ToString().Trim();
    }

    private static void AppendText(Block block, StringBuilder text)
    {
        switch (block)
        {
            case FencedCodeBlock { Info: "mermaid" }: break;
            case CodeBlock code: text.Append(code.Lines.ToString()).Append(' '); break;
            case LeafBlock { Inline: { } inline }: AppendInline(inline, text); text.Append(' '); break;
            case ContainerBlock container: foreach (var child in container) AppendText(child, text); break;
        }
    }

    private static void AppendInline(ContainerInline container, StringBuilder text)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal: text.Append(literal.Content.AsSpan()); break;
                case CodeInline code: text.Append(code.Content); break;
                case AutolinkInline link: text.Append(link.Url); break;
                case HtmlEntityInline entity: text.Append(entity.Transcoded.AsSpan()); break;
                case LineBreakInline: text.Append(' '); break;
                case ContainerInline child: AppendInline(child, text); break;
            }
        }
    }

    private static string Clean(StringBuilder text) => Spaces().Replace(text.ToString(), " ").Trim();

    [GeneratedRegex(@"[^a-z0-9_\s-]")] private static partial Regex NotInSlug();
    [GeneratedRegex(@"[\s-]+")] private static partial Regex Dashes();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
