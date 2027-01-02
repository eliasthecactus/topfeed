using System.Globalization;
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
        ["Oracle Corporation"] = "Oracle", ["Igor Pavlov"] = "7-Zip", ["Advanced Micro Devices"] = "AMD",
        // Renamed: the sources report the old name, the new one and the short one side by side.
        ["Zoom Video Communications"] = "Zoom", ["Zoom Communications"] = "Zoom",
    };

    /// <summary>Raw names matching any of these are excluded (noise).</summary>
    public IReadOnlyList<Regex> Exclusions { get; init; } = DefaultExclusions;

    /// <summary>Titles whose publisher (as reported or as its canonical name) matches any of these are excluded.</summary>
    public IReadOnlyList<Regex> PublisherExclusions { get; init; } = [];

    /// <summary>Curated mappings: raw name (exact, case-insensitive) → product display name.</summary>
    public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, VersionGranularity> Granularity { get; init; } = new Dictionary<string, VersionGranularity>(StringComparer.OrdinalIgnoreCase);

    /// <summary>For products without an entry in <see cref="Granularity"/>.</summary>
    public VersionGranularity DefaultGranularity { get; init; } = VersionGranularity.Full;

    public VersionGranularity GranularityOf(string product, string? publisher = null) => ChosenGranularity(Granularity, product, publisher) ?? DefaultGranularity;

    /// <summary>The version detail chosen for a product, under whichever spelling of its name (<see cref="SoftwareNormalizer.Spellings"/>); null: none chosen.</summary>
    public static VersionGranularity? ChosenGranularity(IReadOnlyDictionary<string, VersionGranularity> byTitle, string product, string? publisher)
    {
        if (byTitle.Count == 0) return null;
        foreach (var name in SoftwareNormalizer.Spellings(publisher, product))
            if (byTitle.TryGetValue(name, out var g)) return g;
        return null;
    }

    /// <summary>
    /// What belongs to a Linux system itself: libraries, kernel, fonts, development files, and the tools every
    /// installation has. Programs worth tracking stay in the catalog (openssh-server, openssl, sudo, curl, python3).
    /// </summary>
    private const string LinuxSystemPackages =
        @"lib(?!re(office(-core)?|cad|wolf)(:|$))\S*|zlib\S*|python3(\.\d+)?-\S*|perl-\S*|fonts-\S*|gir1\.2-\S*|\S+-(dev|devel|dbg|dbgsym)"
        + @"|linux-(image|headers|modules|base|firmware|tools|generic|virtual|libc-dev|sysctl)\S*|kernel(-\S+)?|glibc\S*|gcc-\d+-base"
        + @"|adduser|apt|apt-(utils|listchanges)|base-(files|passwd)|bash(-completion)?|bsd(extra)?utils|bzip2|ca-certificates|coreutils|cpio"
        + @"|cron(-daemon-common)?|dash|dbus(-\S+)?|debconf(-i18n)?|debian-(archive-keyring|faq)|debianutils|diffutils|dirmngr|distro-info-data"
        + @"|dmidecode|dmsetup|dpkg|e2fsprogs(-l10n)?|eject|fdisk|file|findutils|gettext-base|gpgv|grep|groff-base|grub\S*|gzip|hostname|ifupdown"
        + @"|init(-system-helpers)?|initramfs-tools(-\S+)?|iproute2|iputils-\S+|keyboard-configuration|klibc-utils|kmod|less|locales|login|logrotate"
        + @"|logsave|lsb-(base|release)|lsof|man-db|manpages|mawk|media-types|mime-support|mount|ncurses-\S+|netbase|os-prober|passwd|pci\.ids|pciutils"
        + @"|procps|psmisc|readline-common|sed|sensible-utils|shared-mime-info|sysvinit-utils|systemd(-\S+)?|tar|tasksel(-data)?|tzdata"
        + @"|ubuntu-(keyring|minimal|standard|server)|ucf|udev|unzip|usb\.ids|usbutils|util-linux\S*|uuid-runtime|whiptail|x11-common|xkb-data|xxd"
        + @"|xz-utils|zerofree|zip|zstd";

    private static readonly RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    public static readonly IReadOnlyList<Regex> DefaultExclusions =
    [
        // With and without the publisher in front, and the short names Falcon gives parts of Windows and its runtimes.
        new(@"^(Microsoft )?Visual C\+\+( \d{4}.*Redistributable|$)|^(Microsoft )?VBScript$", O),
        new(@"^(Microsoft )?\.NET (Runtime|Host|Framework|Core|AppHost|Targeting|Toolset|SDK|Windows Desktop Runtime)", O),
        new(@"^(Microsoft )?ASP\.NET Core", O),
        new(@"Update for (Microsoft|Windows)|^Security Update|^Hotfix|\(KB\d+\)", O),
        new(@"\bdriver\b|^Intel\(R\) (Chipset|Management Engine|Serial IO|Rapid Storage)|^Realtek .*(Audio|Card Reader|Ethernet)", O),
        new(@"^Microsoft\.(Windows|Xbox|Zune|Bing|Getstarted|People|YourPhone|GetHelp|MicrosoftSolitaire|WindowsCalculator|Paint|ScreenSketch|StorePurchaseApp|DesktopAppInstaller|VCLibs|UI\.Xaml|NET\.Native|Services\.Store|WindowsStore|HEIFImageExtension|VP9VideoExtensions|WebMediaExtensions|WebpImageExtension|RawImageExtension|SecHealthUI|MicrosoftEdge\.Stable|Winget)", O),
        // Store packages that come with Windows: codecs, Cortana (549981C3F5F10), compatibility and runtime packages.
        new(@"^Microsoft\.(AV1VideoExtension|AVCEncoderVideoExtension|HEVCVideoExtension|MPEG2VideoExtension|549981C3F5F10|ApplicationCompatibilityEnhancements|WidgetsPlatformRuntime|WinAppRuntime|WindowsAppRuntime|LanguageExperiencePack|GamingApp|MicrosoftOfficeHub|Edge\.GameAssist|StartExperiencesApp|Copilot|DevHome)", O),
        new(@"^MicrosoftWindows\.|^MicrosoftCorporationII\.(QuickAssist|WinAppRuntime|MicrosoftFamily)|^Clipchamp\.Clipchamp(_|$)", O),
        // Minds the case and takes whole names: a package name is lower case without spaces, "LibreOffice" is no library.
        // dpkg can add the architecture ("zlib1g:amd64").
        new($"^({LinuxSystemPackages})(:[a-z0-9]+)?$", RegexOptions.CultureInvariant),
        new(@"^Windows SDK|^Windows Software Development Kit|^vs_|^Microsoft Windows Desktop Runtime|^Microsoft Update Health Tools", O),
        // The setup program, which some sources list next to the client it installs.
        new(@"^Zoom Installer$", O),
    ];
}

public static partial class SoftwareNormalizer
{
    public static bool IsExcluded(SoftwareItem item, SoftwareRules rules)
    {
        // As reported, and with plain spaces: a rule can be written either way.
        var plain = PlainSpaces(item.Name);
        // A Store package is also checked by its package family name: the agent reports its readable name.
        if (rules.Exclusions.Any(r => SafeRegex.IsMatch(r, item.Name) || (plain != item.Name && SafeRegex.IsMatch(r, plain)) || (item.PackageFamilyName is { Length: > 0 } pfn && SafeRegex.IsMatch(r, pfn)))) return true;
        if (rules.PublisherExclusions.Count == 0 || string.IsNullOrWhiteSpace(item.Publisher)) return false;
        var canonical = CanonicalPublisher(item.Publisher, rules);
        return rules.PublisherExclusions.Any(r => SafeRegex.IsMatch(r, item.Publisher) || (canonical is not null && SafeRegex.IsMatch(r, canonical)));
    }

    public static string? CanonicalPublisher(string? publisher, SoftwareRules rules)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return null;
        var p = PlainSpaces(publisher);
        // Store packages name their publisher as a certificate subject: "CN=Contoso Ltd., O=Contoso Ltd., C=CH".
        var dn = DistinguishedNameRegex().Match(p);
        if (dn.Success) p = dn.Groups["o"].Success ? dn.Groups["o"].Value.Trim() : dn.Groups["cn"].Value.Trim();
        if (p.Length == 0) return null;
        foreach (var (alias, canonical) in rules.PublisherAliases)
        {
            if (p.Contains(alias, StringComparison.OrdinalIgnoreCase) || publisher.Contains(alias, StringComparison.OrdinalIgnoreCase) && !dn.Success) return canonical;
        }
        return WithoutAddress(p);
    }

    /// <summary>
    /// Debian and Ubuntu packages report their maintainer, a person or a team, with the mail address:
    /// "Mark Brown &lt;broonie@debian.org&gt;". The distribution is the publisher then; for another domain the name
    /// counts ("Docker &lt;support@docker.com&gt;"). An address is never kept; without a name there is no publisher.
    /// </summary>
    private static string? WithoutAddress(string publisher)
    {
        if (!publisher.Contains('@')) return publisher;
        var words = publisher.Replace("<", " <").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(words, w => MailDomain(w) is not null);
        if (at < 0) return publisher;
        var domain = MailDomain(words[at])!;
        bool From(params string[] hosts) => hosts.Any(h => domain == h || domain.EndsWith("." + h, StringComparison.Ordinal));
        if (From("debian.org", "debian.net")) return "Debian";
        if (From("ubuntu.com", "canonical.com")) return "Ubuntu";
        var name = string.Join(' ', words.Take(at)).Trim(' ', ',', ';', '"');
        return name.Length == 0 ? null : name;
    }

    private static string? MailDomain(string word)
    {
        var w = word.Trim('<', '>', '(', ')', ',', ';', '"');
        var at = w.IndexOf('@');
        return at > 0 && w.IndexOf('.', at) > at + 1 ? w[(at + 1)..].ToLowerInvariant() : null;
    }

    /// <summary>Legal forms at the end of a company name, written without their dots.</summary>
    private static readonly HashSet<string> LegalForms = new(StringComparer.Ordinal)
    {
        "inc", "incorporated", "llc", "llp", "lp", "ltd", "limited", "plc", "corp", "corporation", "co", "company", "&", "pty", "pvt", "private",
        "gmbh", "mbh", "ag", "kg", "kgaa", "ohg", "ek", "ev", "se", "sa", "sas", "sarl", "sàrl", "srl", "spa", "sl", "bv", "nv", "ab", "as", "a/s",
        "aps", "oy", "oyj", "sro", "kft", "kk",
    };

    /// <summary>
    /// Words at the end of a publisher that say what it is, not who: Falcon reports the short name ("Wireshark", "Cisco")
    /// where the uninstall entry has "The Wireshark developer community" or "Cisco Systems, Inc.".
    /// </summary>
    private static readonly HashSet<string> Descriptions = new(StringComparer.Ordinal)
    {
        "team", "project", "community", "developer", "developers", "development", "contributors", "authors", "foundation", "organization", "organisation",
        "group", "global", "software", "systems", "technology", "technologies", "affiliates", "subsidiaries", "its", "and", "and/or",
    };

    /// <summary>
    /// The publisher as it is compared: "TE-SYSTEMS GmbH" and "TE-SYSTEMS", "Cisco Systems, Inc." and "Cisco", or
    /// "The Wireshark developer community, https://www.wireshark.org" and "Wireshark" are the same one, and so are
    /// "Serif (Europe) Ltd" and "Serif": what stands in brackets at the end is a region or a remark. At least one word
    /// stays. Only for comparing; what is shown and written to TOPdesk is the publisher as reported.
    /// </summary>
    public static string PublisherKey(string? publisher)
    {
        var all = PlainSpaces(publisher ?? "").ToLowerInvariant().Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var words = all.Where(w => !IsWebAddress(w)).ToArray();
        if (words.Length == 0) words = all;
        var first = words.Length > 1 && words[0] == "the" ? 1 : 0;
        var end = words.Length;
        while (end > first + 1)
        {
            var last = words[end - 1];
            var open = last.EndsWith(')') ? Array.FindLastIndex(words, end - 1, end - first - 1, w => w.StartsWith('(')) : -1;
            if (open > first) end = open;
            else if (last.Trim('(', ')').Replace(".", "") is var word && (LegalForms.Contains(word) || Descriptions.Contains(word))) end--;
            else break;
        }
        return string.Join(' ', words[first..end]);
    }

    private static bool IsWebAddress(string word)
    {
        var w = word.TrimStart('(', '<', '[');
        return w.StartsWith("http://", StringComparison.Ordinal) || w.StartsWith("https://", StringComparison.Ordinal) || w.StartsWith("www.", StringComparison.Ordinal);
    }

    /// <summary>
    /// The key of a product by its name and publisher, for one that has no key of its own (MSI, Store). The publisher's
    /// name in front of the product name does not count: Falcon reports "Horizon Client" by "VMware" for what the
    /// uninstall entry calls "VMware Horizon Client" by "VMware, Inc.".
    /// </summary>
    public static string NameKey(string? publisher, string displayName)
    {
        var p = PublisherKey(publisher);
        return $"name:{p}|{WithoutPublisher(p, TitleKey(displayName))}";
    }

    /// <summary>"vmware horizon client" by "vmware" is "horizon client". A product named like its publisher ("7-Zip", "Zoom") keeps its name.</summary>
    private static string WithoutPublisher(string publisherKey, string title) =>
        publisherKey.Length > 0 && title.Length > publisherKey.Length + 1 && title[publisherKey.Length] == ' ' && title.StartsWith(publisherKey, StringComparison.Ordinal)
            ? title[(publisherKey.Length + 1)..] : title;

    /// <summary>The two spellings of a product's name as they are compared, with and without its publisher in front; only the name itself when there is no publisher.</summary>
    public static IReadOnlyList<string> Spellings(string? publisher, string displayName)
    {
        var (p, title) = (PublisherKey(publisher), TitleKey(displayName));
        if (p.Length == 0) return [title];
        var own = WithoutPublisher(p, title);
        return [$"{p} {own}", own];
    }

    /// <summary>
    /// The names under which a product without a publisher is taken for this one: the name as it is reported, and the one
    /// with the publisher in front. Not the one without it: "Client" from nobody knows whom is not "Contoso Client".
    /// </summary>
    public static IReadOnlyList<string> TitleKeys(string? publisher, string displayName)
    {
        var title = TitleKey(displayName);
        var full = Spellings(publisher, displayName)[0];
        return full == title ? [title] : [title, full];
    }

    /// <summary>
    /// The product name as it is compared: without trademark signs, which one source reports and another does not
    /// ("Splashtop® Streamer", "Intel(R) ..."), or as the letter a program without the sign makes of it
    /// ("SplashtopR Streamer"). Only for comparing, as <see cref="PublisherKey"/>.
    /// </summary>
    public static string TitleKey(string displayName)
    {
        var s = PlainSpaces(TradeMarkRegex().Replace(PlainSpaces(displayName), " "));
        return (s.Length == 0 ? displayName.Trim() : s).ToLowerInvariant();
    }

    /// <summary>
    /// A text with plain spaces only. Names that look the same can differ in their spaces: a no-break space or a tab instead
    /// of a plain one, two instead of one, or characters nobody sees (a zero width space, a soft hyphen, a byte order mark).
    /// </summary>
    public static string PlainSpaces(string s)
    {
        // Nearly every name is fine as it is, and there are many of them.
        var plain = true;
        for (var i = 0; plain && i < s.Length; i++)
            plain = s[i] is > ' ' and <= '~' || (s[i] == ' ' && i > 0 && i < s.Length - 1 && s[i - 1] != ' ');
        return plain ? s : AnySpaceRegex().Replace(UnseenRegex().Replace(s, ""), " ").Trim();
    }

    /// <summary>Compares product names as <see cref="TitleKey"/> does.</summary>
    public static readonly IEqualityComparer<string> Titles = EqualityComparer<string>.Create(
        (a, b) => a is null || b is null ? a == b : TitleKey(a) == TitleKey(b), s => TitleKey(s).GetHashCode(StringComparison.Ordinal));

    /// <summary>A name in which "®" became the letter "R": any other spelling of the name is the better one to show.</summary>
    public static bool HasGarbledSign(string displayName) => GarbledSignRegex().IsMatch(displayName);

    /// <summary>
    /// Strips install scope, architecture, locale and version markers from a display name, so every release of a
    /// title is one product: "7-Zip 23.01 (x64 edition)", "DBeaver 25.0.5 (current user)" and
    /// "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)" become "7-Zip", "DBeaver", "Apache Directory Studio".
    /// </summary>
    public static string CleanName(string raw)
    {
        var s = PlainSpaces(raw);
        s = ScopeSuffixRegex().Replace(s, " ");
        s = ArchRegex().Replace(s, " ");
        s = EmptyParensRegex().Replace(s, " ");
        s = LocaleSuffixRegex().Replace(s, " ");
        s = TrailingDashRegex().Replace(s, " ");
        s = TrailingVersionRegex().Replace(s, " ");
        s = UpdateNRegex().Replace(s, " ");
        s = PlainSpaces(s).Trim(' ', '-', ',');
        return s.Length == 0 ? raw.Trim() : s;
    }

    /// <summary>
    /// The version in a display name, for an entry that reports no version of its own:
    /// "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)" gives "2.0.0.v20210717-M17".
    /// </summary>
    public static string? VersionFromName(string raw)
    {
        var s = PlainSpaces(raw);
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
        var named = rules.Aliases.TryGetValue(item.Name.Trim(), out var alias) || rules.Aliases.TryGetValue(PlainSpaces(item.Name), out alias);
        var full = named ? alias! : CleanName(item.Name);
        var display = named ? full : WithoutYear(full, item.Version) ?? full;
        // Stable product keys win over names. The key keeps the year: a machine with Contoplan 2024 and 2025 has two versions of Contoplan.
        var key = item.UpgradeCode is { Length: > 0 } uc ? $"msi:{uc.Trim('{', '}').ToLowerInvariant()}"
            : item.PackageFamilyName is { Length: > 0 } pfn ? $"appx:{pfn.ToLowerInvariant()}"
            : NameKey(publisher, full);
        return new ProductKey(key, display, publisher);
    }

    /// <summary>
    /// The name of a program without the year at its end when its version starts with that year, as the year is no part of
    /// the name then: "Contoplan 2025" in version 2025.1.0 is Contoplan, and "Anaconda3 2022.05 (Python 3.9.12)" in version
    /// 2022.05 is Anaconda3. Null for all others: "AutoCAD 2025" has version 25.0 and keeps its name.
    /// </summary>
    public static string? WithoutYear(string name, string? version) =>
        YearAtEndRegex().Match(name) is { Success: true } m && NormalizeVersion(version, VersionGranularity.Major) == m.Groups["year"].Value
            ? m.Groups["title"].Value.TrimEnd(' ', '-', ',') : null;

    /// <summary>The name ends with a year (<see cref="WithoutYear"/> decides with the version whether it belongs to the name).</summary>
    public static bool EndsWithYear(string name) => YearAtEndRegex().IsMatch(name);

    [GeneratedRegex(@"^(?<title>.*\p{L}.*?)\s+(?<year>(19|20)\d{2})([.-]\d+)*(\s*\(Python [\d.]+\s*\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex YearAtEndRegex();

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

    /// <summary>
    /// What a version is compared by: zeros at the end do not make another one. The installer of Wireshark reports "5.0.1"
    /// and its MSI "5.0.1.0", 7-Zip "23.01" and "23.01.00.0". Only for comparing: a version keeps the spelling it has.
    /// </summary>
    public static string VersionKey(string version) => TrailingZerosRegex().Replace(version, "");

    [GeneratedRegex(@"(?<=\d)(\.0+)+$")]
    private static partial Regex TrailingZerosRegex();
    [GeneratedRegex(@"\((x64|x86|x86_64|(64|32)[- ]?bit|amd64|arm64)(\s+(edition|version|[a-z]{2}(-[a-z]{2})?))?\)|\b(x64|x86|x86_64|(64|32)[- ]?bit)\b", RegexOptions.IgnoreCase)]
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
    [GeneratedRegex(@"\s+")]
    private static partial Regex AnySpaceRegex();
    // Not the two joiners (200C, 200D): some languages spell words with them.
    [GeneratedRegex(@"[\u00AD\u200B\u200E\u200F\u202A-\u202E\u2060\u2066-\u2069\uFEFF]")]
    private static partial Regex UnseenRegex();
    // The letter: a capital R at the end of a word in lower case.
    [GeneratedRegex(@"[®™©]|\((R|r|TM|tm)\)|(?<=\p{Ll}{2})R(?=\s|$)")]
    private static partial Regex TradeMarkRegex();
    [GeneratedRegex(@"(?<=\p{Ll}{2})R(?=\s|$)")]
    private static partial Regex GarbledSignRegex();
    [GeneratedRegex(@"^\d+:(?=\S)")]
    private static partial Regex EpochRegex();
    [GeneratedRegex(@"\d+(\.\d+){0,3}")]
    private static partial Regex VersionRegex();
}

/// <summary>Installed version of one product on one device, mastered across sources.</summary>
/// <param name="Source">The one that is named of the sources that list this version: the first of <see cref="Sources"/>.</param>
/// <param name="LastSeen">The newest report that lists it, of whichever source.</param>
/// <param name="InstalledOn">When it was installed or last updated, for a source that says so (<see cref="InstallDate"/>).</param>
public sealed record EffectiveInstall(ProductKey Product, string Version, SourceKind Source, DateTimeOffset? LastSeen, DateOnly? InstalledOn = null)
{
    /// <summary>All sources that list this version (<see cref="EffectiveSoftwareCalculator.InOrder"/>).</summary>
    public IReadOnlyList<SourceKind> Sources { get; init; } = [Source];
}

/// <summary>Input per source record for the effective software calculation.</summary>
public sealed record SoftwareInput(SourceKind Source, DateTimeOffset? LastSeen, SoftwareReport Report, bool IsStale = false);

public static class EffectiveSoftwareCalculator
{
    private static readonly SourceKind[] TieBreak = [SourceKind.PushAgent, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Intune, SourceKind.VCenter];

    /// <summary>
    /// How far the push agent's report may lie behind the newest one and still decide the version: twice the longest
    /// report interval. An agent that is further behind no longer reports, while others still see the device.
    /// </summary>
    public static readonly TimeSpan AgentLead = TimeSpan.FromDays(2);

    private const string UnknownVersion = "unknown";

    /// <summary>
    /// Union over non-stale sources per product. For a product the push agent lists, its version counts while its report
    /// is current (<see cref="AgentLead"/>): it reads the installed software when it reports, while the other sources only
    /// say when they last saw the device, not how old their list is. Otherwise the version is the one of the freshest
    /// report (tie: push agent > Falcon > SentinelOne > Intune, then the higher version). Spec 11.3.
    /// </summary>
    public static IReadOnlyList<EffectiveInstall> Calculate(IEnumerable<SoftwareInput> inputs, SoftwareRules rules)
    {
        var reports = inputs.Where(i => !i.IsStale).Select(i => (Input: i, Installs: Installs(i, rules).ToList())).ToList();
        var newest = reports.Max(r => r.Input.LastSeen);
        bool IsAgent(SoftwareInput i) => i.Source == SourceKind.PushAgent;
        bool Leads(SoftwareInput i) => IsAgent(i) && (newest is null || i.LastSeen is { } at && newest.Value - at <= AgentLead);
        var agent = reports.Where(r => Leads(r.Input)).SelectMany(r => r.Installs).ToList();
        // The agent decides against the others or, when it is too far behind, the reports made since against the agent.
        VersionList? decisive = null;
        var overruled = reports.Where(r => !Leads(r.Input)).ToList();
        if (agent.Count > 0) decisive = new VersionList(Best(agent).Values);
        else if (reports.Where(r => IsAgent(r.Input)).Select(r => r.Input.LastSeen).Max() is { } last)
        {
            decisive = new VersionList(reports.Where(r => !IsAgent(r.Input) && r.Input.LastSeen > last).SelectMany(r => r.Installs));
            overruled = reports.Where(r => IsAgent(r.Input)).ToList();
        }
        var dropped = decisive is null ? [] : overruled.SelectMany(r => r.Installs).Where(decisive.Contradicts).ToHashSet(ReferenceEqualityComparer.Instance);
        var counted = reports.SelectMany(r => r.Installs).Where(i => !dropped.Contains(i)).ToList();
        var listed = counted.ToLookup(i => (i.Product.Key, SoftwareNormalizer.VersionKey(i.Version)));
        var installs = Best(counted).Values.Select(i =>
        {
            var same = listed[(i.Product.Key, SoftwareNormalizer.VersionKey(i.Version))].ToList();
            var sources = InOrder(same.Select(s => s.Source));
            // The day of the source that is named, or of the next one that knows it.
            var day = sources.Select(s => same.Where(x => x.Source == s).Max(x => x.InstalledOn)).FirstOrDefault(d => d is not null);
            // Spelled as the source that is named spells it: the others may have more zeros at the end.
            var version = same.Where(x => x.Source == sources[0]).MinBy(x => x.Version.Length)!.Version;
            return i with { Version = version, Source = sources[0], Sources = sources, InstalledOn = day };
        }).ToList();
        return WithDates(installs, counted).OrderBy(i => i.Product.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The sources that list a version, each once; the first is the one that is named. The order is always the same (push
    /// agent first) and not the one of their reports: the sources take turns in reporting last, and each turn would rewrite
    /// the lists in TOPdesk.
    /// </summary>
    public static IReadOnlyList<SourceKind> InOrder(IEnumerable<SourceKind> sources) => sources.Distinct().OrderBy(Rank).ThenBy(s => s).ToList();

    /// <summary>
    /// Not every source knows the day: it then comes from another source with the same version of the product, also when
    /// that one knows the product only by its name.
    /// </summary>
    private static IEnumerable<EffectiveInstall> WithDates(IReadOnlyCollection<EffectiveInstall> installs, List<EffectiveInstall> counted)
    {
        if (installs.All(i => i.InstalledOn is not null) || counted.All(i => i.InstalledOn is null)) return installs;
        var days = new Dictionary<(string Product, string Version), DateOnly>();
        foreach (var i in counted)
        {
            if (i.InstalledOn is not { } day) continue;
            var version = SoftwareNormalizer.VersionKey(i.Version);
            foreach (var key in Keys(i)) if (!days.TryGetValue((key, version), out var known) || day > known) days[(key, version)] = day;
        }
        return installs.Select(i => i.InstalledOn is null && Keys(i).Select(k => days.TryGetValue((k, SoftwareNormalizer.VersionKey(i.Version)), out var day) ? day : (DateOnly?)null).FirstOrDefault(d => d is not null) is { } found
            ? i with { InstalledOn = found } : i);

        static string[] Keys(EffectiveInstall i) => [i.Product.Key, SoftwareNormalizer.NameKey(i.Product.Publisher, i.Product.DisplayName)];
    }

    private static IEnumerable<EffectiveInstall> Installs(SoftwareInput input, SoftwareRules rules)
    {
        foreach (var item in input.Report.Items)
        {
            if (SoftwareNormalizer.IsExcluded(item, rules)) continue;
            var product = SoftwareNormalizer.Product(item, rules);
            var g = rules.GranularityOf(product.DisplayName, product.Publisher);
            var version = SoftwareNormalizer.NormalizeVersion(item.Version, g)
                          ?? SoftwareNormalizer.NormalizeVersion(SoftwareNormalizer.VersionFromName(item.Name), g) ?? UnknownVersion;
            yield return new EffectiveInstall(product, version, input.Source, input.LastSeen, item.InstalledOn);
        }
    }

    private static Dictionary<string, EffectiveInstall> Best(IEnumerable<EffectiveInstall> installs)
    {
        var best = new Dictionary<string, EffectiveInstall>(StringComparer.Ordinal);
        foreach (var candidate in installs)
            if (!best.TryGetValue(candidate.Product.Key, out var current) || IsBetter(candidate, current)) best[candidate.Product.Key] = candidate;
        return best;
    }

    /// <summary>
    /// The versions that count, by product. Two sources often know a product under different keys (the agent sends the MSI
    /// upgrade code, Falcon only the name), so it is also found by its name and publisher, as in the catalog. One name can
    /// have several versions (two .NET SDKs, each with its own upgrade code): each of them counts. A version nobody knows
    /// decides nothing. Versions are compared by <see cref="SoftwareNormalizer.VersionKey"/>.
    /// </summary>
    private sealed class VersionList
    {
        private readonly Dictionary<string, HashSet<string>> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Publisher, string Version)>> _byTitle = new(StringComparer.Ordinal);

        public VersionList(IEnumerable<EffectiveInstall> installs)
        {
            foreach (var i in installs.Where(i => i.Version != UnknownVersion))
            {
                var version = SoftwareNormalizer.VersionKey(i.Version);
                Add(i.Product.Key, version);
                var name = SoftwareNormalizer.NameKey(i.Product.Publisher, i.Product.DisplayName);
                if (name != i.Product.Key) Add(name, version);
                foreach (var title in SoftwareNormalizer.TitleKeys(i.Product.Publisher, i.Product.DisplayName))
                {
                    if (!_byTitle.TryGetValue(title, out var list)) _byTitle[title] = list = [];
                    list.Add((SoftwareNormalizer.PublisherKey(i.Product.Publisher), version));
                }
            }
        }

        private void Add(string key, string version)
        {
            if (!_byKey.TryGetValue(key, out var versions)) _byKey[key] = versions = new(StringComparer.Ordinal);
            versions.Add(version);
        }

        /// <summary>The product is in the list in another version, and not in this one.</summary>
        public bool Contradicts(EffectiveInstall other)
        {
            var p = other.Product;
            var version = SoftwareNormalizer.VersionKey(other.Version);
            var known = _byKey.TryGetValue(SoftwareNormalizer.NameKey(p.Publisher, p.DisplayName), out var named) ? named : null;
            if (_byKey.TryGetValue(p.Key, out var keyed)) known = known is null ? keyed : [.. known, .. keyed];
            if (known is not null) return !known.Contains(version);
            // A publisher missing on one side does not make another product while only one publisher has the name.
            var publisher = SoftwareNormalizer.PublisherKey(p.Publisher);
            foreach (var title in SoftwareNormalizer.TitleKeys(p.Publisher, p.DisplayName))
            {
                if (!_byTitle.TryGetValue(title, out var titled)) continue;
                var publishers = titled.Select(t => t.Publisher).Where(t => t.Length > 0).Distinct().ToList();
                if (publishers.Count > 1 || publishers.Count == 1 && publisher.Length > 0) continue;
                return titled.All(t => t.Version != version);
            }
            return false;
        }
    }

    private static bool IsBetter(EffectiveInstall a, EffectiveInstall b)
    {
        var ta = a.LastSeen ?? DateTimeOffset.MinValue;
        var tb = b.LastSeen ?? DateTimeOffset.MinValue;
        if (ta != tb) return ta > tb;
        if (Rank(a.Source) != Rank(b.Source)) return Rank(a.Source) < Rank(b.Source);
        // One source lists the product more than once: the higher version, whatever the order of its list.
        return CompareVersions(a.Version, b.Version) > 0;
    }

    private static int CompareVersions(string a, string b)
    {
        var (x, y) = (Parts(a), Parts(b));
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return string.CompareOrdinal(a, b);

        static decimal[] Parts(string v) => v.Split('.').Select(p => decimal.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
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
