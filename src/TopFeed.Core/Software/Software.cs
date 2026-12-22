using System.Text.RegularExpressions;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Software;

public enum VersionGranularity { Full, MajorMinor, Major }

/// <summary>Product identity after normalization.</summary>
public sealed record ProductKey(string Key, string DisplayName, string? Publisher);

public sealed record SoftwareRules
{
    /// <summary>Publisher aliases (case-insensitive contains → canonical).</summary>
    public IReadOnlyDictionary<string, string> PublisherAliases { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft Corporation"] = "Microsoft", ["Microsoft Corp."] = "Microsoft", ["Mozilla"] = "Mozilla",
        ["Google LLC"] = "Google", ["Google Inc."] = "Google", ["Adobe Systems Incorporated"] = "Adobe", ["Adobe Inc."] = "Adobe",
        ["Oracle Corporation"] = "Oracle", ["Igor Pavlov"] = "7-Zip",
    };

    /// <summary>Raw names matching any of these are excluded (noise).</summary>
    public IReadOnlyList<Regex> Exclusions { get; init; } = DefaultExclusions;

    /// <summary>Titles whose publisher (as reported or as its canonical name) matches any of these are excluded.</summary>
    public IReadOnlyList<Regex> PublisherExclusions { get; init; } = [];

    /// <summary>Curated mappings: raw name (exact, case-insensitive) → product display name.</summary>
    public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, VersionGranularity> Granularity { get; init; } = new Dictionary<string, VersionGranularity>(StringComparer.OrdinalIgnoreCase);

    private static readonly RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    public static readonly IReadOnlyList<Regex> DefaultExclusions =
    [
        new(@"^Microsoft Visual C\+\+ \d{4}.*Redistributable", O),
        new(@"^Microsoft \.NET (Runtime|Host|Framework|Core|AppHost|Targeting|Toolset|SDK|Windows Desktop Runtime)", O),
        new(@"^Microsoft ASP\.NET Core", O),
        new(@"Update for (Microsoft|Windows)|^Security Update|^Hotfix|\(KB\d+\)", O),
        new(@"\bdriver\b|^Intel\(R\) (Chipset|Management Engine|Serial IO|Rapid Storage)|^Realtek .*(Audio|Card Reader|Ethernet)", O),
        new(@"^Microsoft\.(Windows|Xbox|Zune|Bing|Getstarted|People|YourPhone|GetHelp|MicrosoftSolitaire|WindowsCalculator|Paint|ScreenSketch|StorePurchaseApp|DesktopAppInstaller|VCLibs|UI\.Xaml|NET\.Native|Services\.Store|WindowsStore|HEIFImageExtension|VP9VideoExtensions|WebMediaExtensions|WebpImageExtension|RawImageExtension|SecHealthUI|MicrosoftEdge\.Stable|Winget)", O),
        // Store packages that come with Windows: codecs, Cortana (549981C3F5F10), compatibility and runtime packages.
        new(@"^Microsoft\.(AV1VideoExtension|AVCEncoderVideoExtension|HEVCVideoExtension|MPEG2VideoExtension|549981C3F5F10|ApplicationCompatibilityEnhancements|WidgetsPlatformRuntime|WinAppRuntime|WindowsAppRuntime|LanguageExperiencePack|GamingApp|MicrosoftOfficeHub|Edge\.GameAssist|StartExperiencesApp|Copilot|DevHome)", O),
        new(@"^MicrosoftWindows\.|^MicrosoftCorporationII\.(QuickAssist|WinAppRuntime|MicrosoftFamily)|^Clipchamp\.Clipchamp(_|$)", O),
        new(@"^(lib|python3-|perl-|fonts-|gir1\.2-|linux-(image|headers|modules))", O),
        new(@"^Windows SDK|^Windows Software Development Kit|^vs_|^Microsoft Windows Desktop Runtime|^Microsoft Update Health Tools", O),
    ];
}

public static partial class SoftwareNormalizer
{
    public static bool IsExcluded(SoftwareItem item, SoftwareRules rules)
    {
        // A Store package is also checked by its package family name: the agent reports its readable name.
        if (rules.Exclusions.Any(r => SafeRegex.IsMatch(r, item.Name) || (item.PackageFamilyName is { Length: > 0 } pfn && SafeRegex.IsMatch(r, pfn)))) return true;
        if (rules.PublisherExclusions.Count == 0 || string.IsNullOrWhiteSpace(item.Publisher)) return false;
        var canonical = CanonicalPublisher(item.Publisher, rules);
        return rules.PublisherExclusions.Any(r => SafeRegex.IsMatch(r, item.Publisher) || (canonical is not null && SafeRegex.IsMatch(r, canonical)));
    }

    public static string? CanonicalPublisher(string? publisher, SoftwareRules rules)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return null;
        var p = publisher.Trim();
        // Store packages name their publisher as a certificate subject: "CN=Contoso Ltd., O=Contoso Ltd., C=CH".
        if (DistinguishedNameRegex().Match(p) is { Success: true } dn) p = dn.Groups["o"].Success ? dn.Groups["o"].Value.Trim() : dn.Groups["cn"].Value.Trim();
        if (p.Length == 0) return null;
        foreach (var (alias, canonical) in rules.PublisherAliases)
        {
            if (p.Contains(alias, StringComparison.OrdinalIgnoreCase)) return canonical;
        }
        return p;
    }

    /// <summary>
    /// Strips install scope, architecture, locale and version markers from a display name, so every release of a
    /// title is one product: "7-Zip 23.01 (x64 edition)", "DBeaver 25.0.5 (current user)" and
    /// "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)" become "7-Zip", "DBeaver", "Apache Directory Studio".
    /// </summary>
    public static string CleanName(string raw)
    {
        var s = raw.Trim();
        s = ScopeSuffixRegex().Replace(s, " ");
        s = ArchRegex().Replace(s, " ");
        s = EmptyParensRegex().Replace(s, " ");
        s = LocaleSuffixRegex().Replace(s, " ");
        s = TrailingDashRegex().Replace(s, " ");
        s = TrailingVersionRegex().Replace(s, " ");
        s = UpdateNRegex().Replace(s, " ");
        s = MultiSpaceRegex().Replace(s, " ").Trim(' ', '-', ',');
        return s.Length == 0 ? raw.Trim() : s;
    }

    /// <summary>
    /// The version in a display name, for an entry that reports no version of its own:
    /// "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)" gives "2.0.0.v20210717-M17".
    /// </summary>
    public static string? VersionFromName(string raw)
    {
        var s = raw.Trim();
        s = ScopeSuffixRegex().Replace(s, " ");
        s = ArchRegex().Replace(s, " ");
        s = EmptyParensRegex().Replace(s, " ");
        s = LocaleSuffixRegex().Replace(s, " ");
        s = TrailingDashRegex().Replace(s, " ");
        var m = TrailingVersionRegex().Match(s);
        return m.Success ? m.Value.Trim().TrimStart('v', 'V') : null;
    }

    public static ProductKey Product(SoftwareItem item, SoftwareRules rules)
    {
        var publisher = CanonicalPublisher(item.Publisher, rules);
        var display = rules.Aliases.TryGetValue(item.Name.Trim(), out var alias) ? alias : CleanName(item.Name);
        // Stable product keys win over names.
        var key = item.UpgradeCode is { Length: > 0 } uc ? $"msi:{uc.Trim('{', '}').ToLowerInvariant()}"
            : item.PackageFamilyName is { Length: > 0 } pfn ? $"appx:{pfn.ToLowerInvariant()}"
            : $"name:{(publisher ?? "").ToLowerInvariant()}|{display.ToLowerInvariant()}";
        return new ProductKey(key, display, publisher);
    }

    public static string? NormalizeVersion(string? version, VersionGranularity g)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        // Linux packages put an epoch before the version ("5:29.10.2-1~ubuntu.24.04~noble"): it only orders the packages.
        var v = EpochRegex().Replace(version.Trim(), "");
        var m = VersionRegex().Match(v);
        if (!m.Success) return v;
        var parts = m.Value.Split('.');
        return g switch
        {
            VersionGranularity.Major => parts[0],
            VersionGranularity.MajorMinor => parts.Length > 1 ? $"{parts[0]}.{parts[1]}" : parts[0],
            _ => m.Value,
        };
    }

    [GeneratedRegex(@"\((x64|x86|x86_64|64-bit|32-bit|amd64|arm64)(\s+(edition|version|[a-z]{2}(-[a-z]{2})?))?\)|\b(x64|x86|x86_64|64-bit|32-bit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ArchRegex();
    /// <summary>Install scope and uninstaller notes at the end: "(current user)", "(all users)", "- (remove only)".</summary>
    [GeneratedRegex(@"(\s*-?\s*\((current user|all users|per[- ]?user|user|machine|remove only|only remove)\))+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ScopeSuffixRegex();
    [GeneratedRegex(@"^CN=(?<cn>(""[^""]*""|[^,])*)(.*?,\s*O=(?<o>(""[^""]*""|[^,])*))?", RegexOptions.IgnoreCase)]
    private static partial Regex DistinguishedNameRegex();
    [GeneratedRegex(@"\(\s*\)")]
    private static partial Regex EmptyParensRegex();
    [GeneratedRegex(@"\s+-\s*$")]
    private static partial Regex TrailingDashRegex();
    [GeneratedRegex(@"\s-\s[a-z]{2}-[a-z]{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex LocaleSuffixRegex();
    [GeneratedRegex(@"\sv?\d+(\.\d+){1,3}([.+-][0-9a-z][0-9a-z.+-]*)?(\s?ESR)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersionRegex();
    [GeneratedRegex(@"\bUpdate \d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex UpdateNRegex();
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
    [GeneratedRegex(@"^\d+:(?=\S)")]
    private static partial Regex EpochRegex();
    [GeneratedRegex(@"\d+(\.\d+){0,3}")]
    private static partial Regex VersionRegex();
}

/// <summary>Installed version of one product on one device, mastered across sources.</summary>
public sealed record EffectiveInstall(ProductKey Product, string Version, SourceKind Source, DateTimeOffset? LastSeen);

/// <summary>Input per source record for the effective software calculation.</summary>
public sealed record SoftwareInput(SourceKind Source, DateTimeOffset? LastSeen, SoftwareReport Report, bool IsStale = false);

public static class EffectiveSoftwareCalculator
{
    private static readonly SourceKind[] TieBreak = [SourceKind.PushAgent, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Intune, SourceKind.VCenter];

    /// <summary>
    /// Union over non-stale sources per product; the version per product is the freshest report
    /// (tie: push agent > Falcon > SentinelOne > Intune). Spec 11.3.
    /// </summary>
    public static IReadOnlyList<EffectiveInstall> Calculate(IEnumerable<SoftwareInput> inputs, SoftwareRules rules)
    {
        var best = new Dictionary<string, EffectiveInstall>(StringComparer.Ordinal);
        foreach (var input in inputs.Where(i => !i.IsStale))
        {
            foreach (var item in input.Report.Items)
            {
                if (SoftwareNormalizer.IsExcluded(item, rules)) continue;
                var product = SoftwareNormalizer.Product(item, rules);
                var g = rules.Granularity.TryGetValue(product.DisplayName, out var gg) ? gg : VersionGranularity.Full;
                var version = SoftwareNormalizer.NormalizeVersion(item.Version, g)
                              ?? SoftwareNormalizer.NormalizeVersion(SoftwareNormalizer.VersionFromName(item.Name), g) ?? "unknown";
                var candidate = new EffectiveInstall(product, version, input.Source, input.LastSeen);
                if (!best.TryGetValue(product.Key, out var current) || IsBetter(candidate, current)) best[product.Key] = candidate;
            }
        }
        return best.Values.OrderBy(i => i.Product.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsBetter(EffectiveInstall a, EffectiveInstall b)
    {
        var ta = a.LastSeen ?? DateTimeOffset.MinValue;
        var tb = b.LastSeen ?? DateTimeOffset.MinValue;
        if (ta != tb) return ta > tb;
        return Rank(a.Source) < Rank(b.Source);
    }

    private static int Rank(SourceKind s) { var i = Array.IndexOf(TieBreak, s); return i < 0 ? int.MaxValue : i; }
}

/// <summary>Row of the data grid on a TOPdesk Software asset (spec 11.4).</summary>
public sealed record SoftwareGridRow(Guid DeviceId, string? TopdeskAssetName, string? Hostname, string Source, DateTimeOffset? LastSeen, DateTimeOffset? MissingSince = null);

public sealed record SoftwareVersionKey(string ProductKey, string Version);

public sealed record DeviceSoftwareState(Guid DeviceId, string? TopdeskAssetName, string? Hostname, bool IsActive, bool IsIgnored, IReadOnlyList<EffectiveInstall> Installs);

public static class SoftwareGridBuilder
{
    /// <summary>Builds the grid of active, non-ignored devices per product + version.</summary>
    public static IReadOnlyDictionary<SoftwareVersionKey, IReadOnlyList<SoftwareGridRow>> Build(IEnumerable<DeviceSoftwareState> devices)
    {
        var grids = new Dictionary<SoftwareVersionKey, List<SoftwareGridRow>>();
        foreach (var d in devices.Where(d => d.IsActive && !d.IsIgnored))
        {
            foreach (var i in d.Installs)
            {
                var k = new SoftwareVersionKey(i.Product.Key, i.Version);
                if (!grids.TryGetValue(k, out var rows)) grids[k] = rows = [];
                rows.Add(new SoftwareGridRow(d.DeviceId, d.TopdeskAssetName, d.Hostname, i.Source.ToString(), i.LastSeen));
            }
        }
        return grids.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<SoftwareGridRow>)kv.Value.OrderBy(r => r.TopdeskAssetName ?? r.Hostname, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Stable content hash of a grid, to write only when it changed.</summary>
    public static string Hash(IReadOnlyList<SoftwareGridRow> rows)
    {
        // The last-seen date is left out: it moves every day and would rewrite every grid daily. It is refreshed
        // whenever the grid is written for another reason.
        var text = string.Join('\n', rows.Select(r => $"{r.DeviceId}|{r.TopdeskAssetName}|{r.Hostname}|{r.Source}"
            + (r.MissingSince is null ? "" : "|" + InstallStatus.Text(r.MissingSince))));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }
}
