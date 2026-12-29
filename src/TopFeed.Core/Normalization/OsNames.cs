using System.Globalization;
using System.Text.RegularExpressions;

namespace TopFeed.Core.Normalization;

/// <summary>What the name of an operating system says, see <see cref="OsNames.Read"/>.</summary>
/// <param name="System">"Windows", "Windows Server", "Ubuntu", "macOS". For a name that is not known the whole text.</param>
/// <param name="Release">"11", "2022", "24.04", "14". Null when nobody said it, or when the system has none.</param>
/// <param name="Edition">"Enterprise", "Standard". For Windows, and "Server" or "Workstation" for Red Hat.</param>
/// <param name="Version">The version in the name when it is more exact than the release ("9.4").</param>
/// <param name="IsVague">Leaves open which release it is ("Windows", "Ubuntu Linux"), so a more exact name is better.</param>
/// <param name="IsSetting">The type chosen in the settings of a virtual machine, not what runs in it.</param>
public sealed record OsLabel(string System, string? Release = null, string? Edition = null, string? Version = null, bool IsVague = false, bool IsSetting = false)
{
    /// <summary>"Windows 11"</summary>
    public string Short => Release is null ? System : $"{System} {Release}";

    /// <summary>"Windows 11 Enterprise"</summary>
    public string Full => Edition is null ? Short : $"{Short} {Edition}";

    /// <summary>The same system in the same release, whatever the edition.</summary>
    public bool IsSameRelease(OsLabel other) => System == other.System && Release is not null && Release == other.Release;
}

/// <summary>
/// One spelling for the names of operating systems. The same one is "Microsoft Windows 11 Enterprise" for the push agent,
/// "Windows 11" for CrowdStrike and "Windows" for Intune; a Linux has its patch level or its code name in it, or not. A
/// name that is not in the tables here stays as it is.
/// </summary>
public static partial class OsNames
{
    public const string Windows = "Windows", WindowsServer = "Windows Server", MacOs = "macOS";

    /// <summary>First build of Windows 11. Some systems call it Windows 10, because it says 10.0 about itself.</summary>
    private const int FirstWindows11 = 22000;

    /// <summary>Windows 10 and 11: the build and what Microsoft calls it. A newer one is shown by its number until it is added.</summary>
    private static readonly Dictionary<int, string> ClientReleases = new()
    {
        [10240] = "1507", [10586] = "1511", [14393] = "1607", [15063] = "1703", [16299] = "1709", [17134] = "1803", [17763] = "1809",
        [18362] = "1903", [18363] = "1909", [19041] = "2004", [19042] = "20H2", [19043] = "21H1", [19044] = "21H2", [19045] = "22H2",
        [22000] = "21H2", [22621] = "22H2", [22631] = "23H2", [26100] = "24H2", [26200] = "25H2",
        [26300] = "26H2", [28000] = "26H1", // 26H1 is for new devices only and has the higher number
    };

    /// <summary>Builds of Windows Server, for a source that does not say the year.</summary>
    private static readonly Dictionary<int, string> ServerReleases = new()
    {
        [7601] = "2008 R2", [9200] = "2012", [9600] = "2012 R2", [14393] = "2016", [17763] = "2019", [20348] = "2022", [26100] = "2025",
    };

    /// <param name="Name">The name as the maker writes it, and the one TopFeed uses.</param>
    /// <param name="Parts">How many parts of the version make a release: two for Ubuntu 24.04, one for Debian 12. None: it has no releases.</param>
    /// <param name="Spellings">How the systems write it, without version, as a regular expression.</param>
    private sealed record Distribution(string Name, int Parts, string Spellings)
    {
        // "Server" has to stay in the name: it makes the device a server.
        private const string Variants = "Server|Workstation|Client";

        /// <summary>The spelling, then the version ("9.4", "v3.19", "15 SP5"), then the rest.</summary>
        public Regex Pattern { get; } = new($@"^(?:{Spellings})(?:[ -]+(?:release |version )?v?(?<version>[0-9]+(?:\.[0-9]+)*)(?: ?SP ?(?<sp>[0-9]+))?)?(?: (?<edition>{Variants}))?(?<rest>(?![0-9A-Za-z.]).*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // The first that matches counts: "CentOS Stream" is before "CentOS".
    private static readonly Distribution[] Distributions =
    [
        new("Ubuntu", 2, "Ubuntu(?: Linux)?"),
        new("Debian", 1, "Debian(?: GNU/Linux| GNU| Linux)?"),
        new("Red Hat Enterprise Linux", 1, "(?:Red Hat|RedHat) Enterprise Linux(?: (?<edition>Server|Workstation|Client))?|RHEL"),
        new("CentOS Stream", 1, "CentOS Stream"),
        new("CentOS", 1, "CentOS(?: Linux)?"),
        new("Rocky Linux", 1, "Rocky(?: Linux)?"),
        new("AlmaLinux", 1, "Alma ?Linux"),
        new("Oracle Linux Server", 1, "Oracle Linux(?: Server)?"),
        new("SUSE Linux Enterprise Server", 1, "SUSE Linux Enterprise(?: Server)?|SLES"),
        new("SUSE Linux Enterprise Desktop", 1, "SUSE Linux Enterprise Desktop|SLED"),
        new("openSUSE Leap", 2, "openSUSE Leap"),
        new("openSUSE Tumbleweed", 0, "openSUSE Tumbleweed"),
        new("Fedora Linux", 1, "Fedora(?: Linux)?"),
        new("Amazon Linux", 1, "Amazon Linux"),
        new("Azure Linux", 1, "(?:Microsoft )?Azure Linux"),
        new("Alpine Linux", 2, "Alpine Linux"),
        new("Linux Mint", 1, "Linux Mint"),
        new("Arch Linux", 0, "Arch Linux"),
        new("Kali Linux", 0, "Kali (?:GNU/)?Linux(?: Rolling)?"),
    ];

    /// <summary>The names Apple gives its releases, for a source that has them in place of "macOS".</summary>
    private const string MacNames = "Mojave|Catalina|Big Sur|Monterey|Ventura|Sonoma|Sequoia|Tahoe";

    /// <summary>What a name says. Null for no name.</summary>
    /// <param name="version">The version the same source gives, for a name without one ("Windows" with "10.0.26100.2605").</param>
    /// <param name="build">The build the same source gives.</param>
    public static OsLabel? Read(string? name, string? version = null, string? build = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = name.Trim();
        if (VmType().IsMatch(text) && Setting(text) is { } setting) return setting;

        var clean = Spaces().Replace(Marks().Replace(text, ""), " ").Trim();
        return ReadWindows(clean, version, build) ?? ReadMac(clean, version) ?? ReadPhone(clean, version) ?? ReadEsxi(clean) ?? ReadLinux(clean, version)
               ?? new OsLabel(text, IsVague: Vague().IsMatch(clean));
    }

    /// <summary>The name in the one spelling, with the edition: "Microsoft Windows 11 Enterprise" becomes "Windows 11 Enterprise".</summary>
    public static string Full(string name) => Read(name)?.Full ?? name;

    /// <summary>What Microsoft calls the build of a Windows 10 or 11 ("24H2"). Null for every other system and for a build that is not known.</summary>
    public static string? WindowsRelease(OsLabel? label, string? version) =>
        label is { System: Windows, Release: "10" or "11" } && BuildNumber(version) is { } b && b >= FirstWindows11 == (label.Release == "11")
            ? ClientReleases.GetValueOrDefault(b) : null;

    /// <summary>
    /// The name with what tells its versions apart, for charts and lists: "Windows 11 24H2", "macOS 14.5", "Ubuntu 24.04".
    /// A Windows Server is told apart by its year.
    /// </summary>
    /// <param name="release">The release of Windows, when it is known (<see cref="WindowsRelease"/>).</param>
    public static string WithVersion(OsLabel label, string? version, string? release = null)
    {
        if (label is { System: Windows, Release: "10" or "11" })
            return $"{label.Short} {release ?? WindowsRelease(label, version) ?? BuildNumber(version)?.ToString(CultureInfo.InvariantCulture)}".TrimEnd();
        if (label.System is Windows or WindowsServer || Distributions.Any(d => d.Parts == 0 && d.Name == label.System)) return label.Short;
        version = version?.Trim();
        if (IsKnown(label))
        {
            // The name and the version of a device can be from two sources. When they do not agree on the release, the name counts.
            var number = Numbers(version) is { } n && (label.Release is null || n == label.Release || n.StartsWith(label.Release + ".", StringComparison.Ordinal)) ? n : label.Version;
            return number is null ? label.Short : $"{label.System} {number}";
        }
        return string.IsNullOrEmpty(version) || label.Full.EndsWith(" " + version, StringComparison.OrdinalIgnoreCase) ? label.Full : $"{label.Full} {version}";
    }

    /// <summary>Everything in one line: "Windows 11 Enterprise 24H2 (26100.2605)", "Windows Server 2022 Standard (20348.2966)", "macOS 14.5".</summary>
    public static string? Describe(string? name, string? version, string? release)
    {
        if (Read(name) is not { } label) return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        if (label.System is not (Windows or WindowsServer)) return WithVersion(label, version);
        release ??= WindowsRelease(label, version);
        return label.Full + (release is null ? "" : " " + release) + (string.IsNullOrWhiteSpace(version) ? "" : $" ({version.Trim()})");
    }

    /// <summary>
    /// <see cref="WithVersion"/> for a name and a version in one text, as the daily numbers have them from before there was
    /// one spelling: "Microsoft Windows 11 Enterprise 26100.2605", "Ubuntu 24.04.1 LTS 24.04". The new spelling stays.
    /// </summary>
    public static string RespellWithVersion(string text)
    {
        if (WindowsWithBuild().Match(text) is { Success: true } w) return Join(w);
        if (Read(text) is not { } label) return text;
        if (label.System == Windows) return ClientReleases.Values.Any(r => text == $"{label.Short} {r}") ? text : label.Short;
        if (label.System == WindowsServer) return label.Short; // the number at the end is the year
        return NameWithVersion().Match(text) is { Success: true } m ? Join(m) : WithVersion(label, null);

        static string Join(Match m) => WithVersion(Read(m.Groups["name"].Value, m.Groups["version"].Value)!, m.Groups["version"].Value);
    }

    /// <summary>A system that is not Windows and that is known here. If not, its name is the text of the source.</summary>
    private static bool IsKnown(OsLabel label) => label.System is MacOs or "iOS" or "iPadOS" or "Android" or "VMware ESXi"
                                                  || Distributions.Any(d => d.Name == label.System);

    private static OsLabel? ReadWindows(string text, string? version, string? build)
    {
        if (WindowsName().Match(text) is not { Success: true } m) return null;
        var number = BuildNumber(build) ?? BuildNumber(version);
        var rest = WindowsRest().Replace(m.Groups["rest"].Value, "").Trim();
        // "Windows Server 2016 or later" is what VMware Tools say about each one after it.
        var vague = OrLater().IsMatch(rest);
        var release = vague || m.Groups["release"].Value is not { Length: > 0 } r ? null : r.ToUpperInvariant() is "VISTA" ? "Vista" : r.ToUpperInvariant();
        var edition = vague || rest.Length == 0 ? null : rest;
        // Only Windows Server has this build, also when the source just says "Windows".
        var server = m.Groups["server"].Success || release is null && number == 20348;
        if (server)
        {
            release ??= number is { } s ? ServerReleases.GetValueOrDefault(s) : null;
            if (release == "2021") release = "2022"; // some versions of VMware Tools call it so
            return new OsLabel(WindowsServer, release, edition, IsVague: release is null);
        }
        release = release is null && number is >= 10240 and < FirstWindows11 ? "10" : release is null or "10" && number >= FirstWindows11 ? "11" : release;
        // Another product whose name begins the same way ("Windows Storage Server", "Windows Embedded") is not one of these.
        if (release is null && edition is not null) return null;
        return new OsLabel(Windows, release, edition, IsVague: release is null);
    }

    private static OsLabel? ReadMac(string text, string? version)
    {
        var m = MacName().Match(text);
        if (!m.Success) m = MacCodeName().Match(text);
        return m.Success ? Numbered(MacOs, Value(m, "version") ?? Numbers(version), n => n.StartsWith("10.", StringComparison.Ordinal) ? 2 : 1) : null;
    }

    private static OsLabel? ReadPhone(string text, string? version) => PhoneName().Match(text) is { Success: true } m
        ? Numbered(m.Groups["ios"].Success ? m.Groups["ios"].Value : "Android", Value(m, "version") ?? Numbers(version), _ => 1)
        : null;

    private static OsLabel? ReadEsxi(string text) => EsxiName().Match(text) is { Success: true } m ? Numbered("VMware ESXi", Value(m, "version"), _ => 2) with { IsVague = false } : null;

    private static OsLabel? ReadLinux(string text, string? version)
    {
        // Intune: "Linux (ubuntu)"
        if (LinuxOf().Match(text) is { Success: true } named) text = named.Groups[1].Value;
        foreach (var d in Distributions)
        {
            if (d.Pattern.Match(text) is not { Success: true } m) continue;
            var rest = LinuxRest().Replace(m.Groups["rest"].Value, "").Trim();
            if (OrLater().IsMatch(rest)) return new OsLabel(d.Name, IsVague: true);
            if (rest.Length > 0) continue; // another system, or a variant of its own such as "Debian GNU/Linux trixie/sid"
            if (d.Parts == 0) return new OsLabel(d.Name);
            var own = Value(m, "version");
            if (own is not null && m.Groups["sp"].Success) own += "." + m.Groups["sp"].Value;
            return Numbered(d.Name, own ?? Numbers(version), _ => d.Parts) with { Edition = Value(m, "edition") };
        }
        return null;
    }

    /// <summary>A system with its version number: the first parts are the release, all of it the version.</summary>
    private static OsLabel Numbered(string system, string? number, Func<string, int> parts)
    {
        if (number is null) return new OsLabel(system, IsVague: true);
        var release = string.Join('.', number.Split('.').Take(parts(number)));
        return new OsLabel(system, release, Version: release == number ? null : number);
    }

    /// <summary>The type of a virtual machine as vCenter calls it, for one without VMware Tools: "WINDOWS_9_64", "RHEL_9_64".</summary>
    private static OsLabel? Setting(string code)
    {
        // vCenter counts on from Windows 8: 9 is Windows 10, and the server of it Windows Server 2016. 2021 is what it calls 2022.
        var name = VmTypeEnd().Replace(code, "");
        var label = name switch
        {
            "WINDOWS_7" => new OsLabel(Windows, "7"),
            "WINDOWS_8" => new OsLabel(Windows, "8"),
            "WINDOWS_9" => new OsLabel(Windows, "10"),
            "WINDOWS_11" => new OsLabel(Windows, "11"),
            "WINDOWS_7_SERVER" => new OsLabel(WindowsServer, "2008 R2"),
            "WINDOWS_8_SERVER" => new OsLabel(WindowsServer, "2012"),
            "WINDOWS_9_SERVER" => new OsLabel(WindowsServer, "2016"),
            "WINDOWS_SERVER_2019" => new OsLabel(WindowsServer, "2019"),
            "WINDOWS_SERVER_2021" => new OsLabel(WindowsServer, "2022"),
            "WINDOWS_SERVER_2025" => new OsLabel(WindowsServer, "2025"),
            _ => VmLinux().Match(name) is { Success: true } m && LinuxTypes.TryGetValue(m.Groups["name"].Value, out var linux)
                ? new OsLabel(linux, Value(m, "version")) : null,
        };
        return label is null ? null : label with { IsSetting = true, IsVague = label.Release is null };
    }

    private static readonly Dictionary<string, string> LinuxTypes = new(StringComparer.Ordinal)
    {
        ["UBUNTU"] = "Ubuntu", ["DEBIAN"] = "Debian", ["RHEL"] = "Red Hat Enterprise Linux", ["CENTOS"] = "CentOS", ["ROCKYLINUX"] = "Rocky Linux",
        ["ALMALINUX"] = "AlmaLinux", ["ORACLE_LINUX"] = "Oracle Linux Server", ["SLES"] = "SUSE Linux Enterprise Server", ["FEDORA"] = "Fedora Linux",
    };

    private static int? BuildNumber(string? version) => int.TryParse(OsNormalizer.Build(version), out var b) && b >= 1000 ? b : null;

    /// <summary>"14.5" of "14.5 (23F79)". Null for a text that is no version, for example the one of a Linux kernel ("5.15.0-91-generic").</summary>
    private static string? Numbers(string? version) => version is not null && VersionText().Match(version) is { Success: true } m ? m.Groups[1].Value : null;

    private static string? Value(Match m, string group) => m.Groups[group] is { Success: true, Length: > 0 } g ? g.Value : null;

    // What stands in some names and says nothing about the system.
    [GeneratedRegex(@"[®™©]|\((?:R|TM|C)\)|\s*\((?:64|32)[- ]?bit\)|\s+(?:64|32)[- ]bit\b|^Microsoft (?=Windows)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Marks();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^Windows(?<server> Server)?(?: ?(?<release>(?:20[0-9]{2}(?: R2)?)|8\.1|1[0-2]|[78]|Vista|XP))?(?<rest>(?![0-9A-Za-z.]).*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsName();

    // "Windows 11 Pro 24H2", "Windows 10 Enterprise (10.0.19045)": the release and the build have fields of their own.
    [GeneratedRegex(@",?\s*(?:\bversion )?\b[0-9]{2}H[12]\b|\s*\((?:build |version )?[0-9.]+\)|,\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsRest();

    [GeneratedRegex(@"^(?<name>(?:Microsoft )?Windows\b.*?) (?<version>(?:10\.0\.)?[0-9]{5}(?:\.[0-9]+)?|(?:6\.[0-3]\.)?[0-9]{4}\.[0-9]+|7601|9200|9600)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsWithBuild();

    [GeneratedRegex(@"^(?<name>.+?) (?<version>[0-9]+(?:\.[0-9]+)*(?:-\S+)?)$")]
    private static partial Regex NameWithVersion();

    [GeneratedRegex(@"\bor (?:later|newer)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrLater();

    [GeneratedRegex(@"^(?:Apple )?(?:macOS|Mac OS X|Mac OS|OS X)(?: (?:" + MacNames + @"))?(?: (?<version>[0-9]+(?:\.[0-9]+)*))?(?: \([^)]*\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MacName();

    [GeneratedRegex(@"^(?:" + MacNames + @") ?\((?<version>[0-9]+(?:\.[0-9]+)*)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MacCodeName();

    // As Apple writes them: "IOS 15.2" is a Cisco switch.
    [GeneratedRegex(@"^(?:(?<ios>iOS|iPadOS)|Android(?:Enterprise|ForWork)?)(?: (?<version>[0-9]+(?:\.[0-9]+)*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneName();

    [GeneratedRegex(@"^VMware ESXi(?: (?<version>[0-9]+(?:\.[0-9]+)*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EsxiName();

    [GeneratedRegex(@"^Linux \(([^()]+)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinuxOf();

    // Code names, "LTS", and the architecture.
    [GeneratedRegex(@"\bLTS\b|\([^)]*\)|\bx86_64\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinuxRest();

    // "Linux", "Other 5.x or later Linux", "x86_64-redhat-linux-gnu"
    [GeneratedRegex(@"^(?:(?:GNU/)?Linux|Other(?: .*)?|[a-z0-9_-]*linux-gnu)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Vague();

    [GeneratedRegex(@"^\s*([0-9]+(?:\.[0-9]+)*)(?:\s*\([^)]*\))?\s*$")]
    private static partial Regex VersionText();

    [GeneratedRegex(@"^[A-Z0-9]+(?:_[A-Z0-9]+)+$")]
    private static partial Regex VmType();

    [GeneratedRegex(@"_(?:64|32)$")]
    private static partial Regex VmTypeEnd();

    [GeneratedRegex(@"^(?<name>[A-Z_]+?)(?:_(?<version>[0-9]+))?$")]
    private static partial Regex VmLinux();
}
