using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TopFeed.Core.Model;

namespace TopFeed.Core.Normalization;

/// <summary>Patterns an admin enters run with a timeout: one that takes too long counts as not matching, it never stops a run.</summary>
public static class SafeRegex
{
    public static bool IsMatch(Regex regex, string input)
    {
        try { return regex.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

public static partial class SerialNormalizer
{
    /// <summary>Literal dummy values (compared after normalization). VM vendor serials are deliberately not blocked.</summary>
    public static readonly IReadOnlySet<string> DefaultBlocklist = new HashSet<string>(StringComparer.Ordinal)
    {
        "TOBEFILLEDBYOEM", "DEFAULTSTRING", "SYSTEMSERIALNUMBER", "0", "00000000", "000000000000",
        "123456789", "1234567890", "NONE", "NA", "NULL", "UNKNOWN", "NOTAPPLICABLE", "NOTSPECIFIED",
        "CHASSISSERIALNUMBER", "SERIALNUMBER", "INVALID", "OEM", "XXXXXXXXXX",
    };

    /// <summary>Trim, uppercase, remove whitespace and separators. Returns null for empty or blocklisted values.</summary>
    public static string? Normalize(string? raw, IReadOnlySet<string>? blocklist = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim().ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        var s = sb.ToString();
        if (s.Length < 4) return null;
        if ((blocklist ?? DefaultBlocklist).Contains(s)) return null;
        if (AllSameChar(s)) return null;
        return s;
    }

    private static bool AllSameChar(string s) => s.All(c => c == s[0]);
}

public static class ManufacturerNormalizer
{
    private static readonly (string Prefix, string Canonical)[] Aliases =
    [
        ("HEWLETTPACKARDENTERPRISE", "HPE"), ("HPE", "HPE"),
        ("HEWLETTPACKARD", "HP"), ("HPINC", "HP"), ("HP", "HP"),
        ("DELLINC", "DELL"), ("DELL", "DELL"),
        ("LENOVO", "LENOVO"),
        ("MICROSOFTCORPORATION", "MICROSOFT"), ("MICROSOFT", "MICROSOFT"),
        ("APPLEINC", "APPLE"), ("APPLE", "APPLE"),
        ("VMWARE", "VMWARE"),
        ("FUJITSU", "FUJITSU"),
        ("SAMSUNG", "SAMSUNG"),
        ("SUPERMICRO", "SUPERMICRO"),
        ("CISCO", "CISCO"),
        ("ASUSTEK", "ASUS"), ("ASUS", "ASUS"),
        ("ACER", "ACER"),
        ("GOOGLE", "GOOGLE"),
        ("QEMU", "QEMU"), ("INNOTEKGMBH", "VIRTUALBOX"), ("XEN", "XEN"),
    ];

    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var compact = new string(raw.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (compact.Length == 0 || compact is "TOBEFILLEDBYOEM" or "SYSTEMMANUFACTURER" or "DEFAULTSTRING") return null;
        foreach (var (prefix, canonical) in Aliases)
        {
            if (compact.StartsWith(prefix, StringComparison.Ordinal)) return canonical;
        }
        return compact;
    }

    /// <summary>The start of the name is one of the vendors listed above.</summary>
    public static bool IsKnown(string? raw) => Normalize(raw) is { } n && Aliases.Any(a => a.Canonical == n);

    public static bool IsHypervisorVendor(string? normalized) =>
        normalized is "VMWARE" or "QEMU" or "VIRTUALBOX" or "XEN";
}

public static partial class HostnameNormalizer
{
    public static readonly IReadOnlyList<Regex> DefaultBlocklist =
    [
        new("^minwinpc$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^minint-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^win-[a-z0-9]{8,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^desktop-[a-z0-9]{7}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^laptop-[a-z0-9]{8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^localhost$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^(ubuntu|debian|fedora|centos|rhel|kali)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^unknown$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    /// <summary>Lowercase short name (FQDN domain stripped).</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().TrimEnd('.').ToLowerInvariant();
        var dot = s.IndexOf('.');
        if (dot > 0 && !IsIpAddress(s)) s = s[..dot];
        return s.Length == 0 ? null : s;
    }

    public static bool IsBlocked(string normalized, IReadOnlyList<Regex>? blocklist = null) =>
        (blocklist ?? DefaultBlocklist).Any(r => SafeRegex.IsMatch(r, normalized));

    /// <summary>Equal, or equal on the first 15 characters when one side is a NetBIOS-truncated name.</summary>
    public static bool AreEquivalent(string? a, string? b)
    {
        if (a is null || b is null) return false;
        if (a == b) return true;
        if (a.Length == 15 && b.Length > 15) return b.StartsWith(a, StringComparison.Ordinal);
        if (b.Length == 15 && a.Length > 15) return a.StartsWith(b, StringComparison.Ordinal);
        return false;
    }

    /// <summary>Key used for lookups (NetBIOS length).</summary>
    public static string LookupKey(string normalized) => normalized.Length > 15 ? normalized[..15] : normalized;

    private static bool IsIpAddress(string s) => System.Net.IPAddress.TryParse(s, out _);
}

public static class UuidNormalizer
{
    /// <summary>Lowercase canonical 8-4-4-4-12 form or null. Rejects all-zero and all-F UUIDs.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 32) return null;
        if (hex.All(c => c == '0') || hex.All(c => c == 'f')) return null;
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>
    /// The first three UUID groups are little-endian in SMBIOS 2.6+, so guest OS tools and vCenter can show
    /// byte-swapped variants of the same UUID. Returns the swapped form.
    /// </summary>
    public static string? ByteSwapped(string? normalized)
    {
        if (normalized is null) return null;
        var p = normalized.Split('-');
        if (p.Length != 5) return null;
        return $"{Swap(p[0])}-{Swap(p[1])}-{Swap(p[2])}-{p[3]}-{p[4]}";

        static string Swap(string group)
        {
            var sb = new StringBuilder(group.Length);
            for (var i = group.Length - 2; i >= 0; i -= 2) sb.Append(group, i, 2);
            return sb.ToString();
        }
    }

    /// <summary>Both byte orders, for lookups.</summary>
    public static IEnumerable<string> Variants(string? raw)
    {
        var n = Normalize(raw);
        if (n is null) yield break;
        yield return n;
        var s = ByteSwapped(n);
        if (s is not null && s != n) yield return s;
    }

    /// <summary>
    /// Normalizes a source ID used as identity anchor (Entra device ID, objectGUID, Intune ID, Falcon AID, ...): GUIDs
    /// to lowercase canonical form, other IDs trimmed and lowercased. Placeholders are no ID and give null: the
    /// all-zero and all-F GUID (Graph reports the all-zero GUID as azureADDeviceId of devices that are not Entra
    /// joined), and values without any character other than '0' ("0", "0000-0000").
    /// </summary>
    public static string? NormalizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var hex = raw.Where(Uri.IsHexDigit).ToArray();
        // 32 hex digits are a GUID: canonical form, or no ID at all when Normalize rejects it as a placeholder.
        if (hex.Length == 32) return Normalize(raw);
        var id = raw.Trim().ToLowerInvariant();
        return id.Where(char.IsLetterOrDigit).All(c => c == '0') ? null : id;
    }
}

public enum MacRejectReason
{
    None, Invalid, Zero, Broadcast, Multicast, LocallyAdministered, ExcludedAdapterType, BlockedOui,
}

public static class MacAddressNormalizer
{
    /// <summary>OUIs of virtual NICs (Hyper-V, VMware, VirtualBox, Docker, Parallels, QEMU/KVM).</summary>
    public static readonly IReadOnlySet<string> DefaultOuiBlocklist = new HashSet<string>(StringComparer.Ordinal)
    {
        "00155D", "005056", "000C29", "000569", "001C14", "080027", "0242AC", "001C42", "525400",
    };

    /// <summary>VMware OUIs, allowed when the record comes from vCenter (vCenter owns the vNIC).</summary>
    public static readonly IReadOnlySet<string> VmwareOuis = new HashSet<string>(StringComparer.Ordinal) { "005056", "000C29", "000569" };

    /// <summary>Canonical form "AA:BB:CC:DD:EE:FF" or null.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12) return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>
    /// Record-side matchability check (spec 5.2 step 2). Index-side stability (seen on one device for 14 days,
    /// never on two) is enforced by the match index.
    /// </summary>
    public static MacRejectReason CheckRecordSide(NetworkAdapter adapter, SourceKind source, IReadOnlySet<string>? ouiBlocklist = null)
    {
        var mac = Normalize(adapter.Mac);
        if (mac is null) return MacRejectReason.Invalid;
        var hex = mac.Replace(":", "");
        if (hex.All(c => c == '0')) return MacRejectReason.Zero;
        if (hex.All(c => c == 'F')) return MacRejectReason.Broadcast;
        var first = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if ((first & 0x01) != 0) return MacRejectReason.Multicast;
        if ((first & 0x02) != 0) return MacRejectReason.LocallyAdministered;
        if (adapter.Type is AdapterType.Virtual or AdapterType.Vpn or AdapterType.Bluetooth or AdapterType.UsbDock)
        {
            // The network interfaces vCenter and Azure report are "virtual" but owned by exactly one VM.
            if (!(source is SourceKind.VCenter or SourceKind.Azure && adapter.Type == AdapterType.Virtual)) return MacRejectReason.ExcludedAdapterType;
        }
        if (adapter.Bus is BusType.Usb) return MacRejectReason.ExcludedAdapterType;
        var oui = hex[..6];
        var blocked = (ouiBlocklist ?? DefaultOuiBlocklist).Contains(oui);
        if (blocked && !(source == SourceKind.VCenter && VmwareOuis.Contains(oui))) return MacRejectReason.BlockedOui;
        return MacRejectReason.None;
    }

    /// <summary>
    /// Whether this source classifies adapters well enough to establish an index entry (push agent with physical PCI
    /// adapter, or the network interface of a VM from vCenter or Azure). Unclassified MACs (Falcon, Intune) can only be looked up, never seed the index.
    /// </summary>
    public static bool CanSeedIndex(NetworkAdapter adapter, SourceKind source) => source switch
    {
        SourceKind.PushAgent => adapter.IsPhysical == true && adapter.Bus is BusType.Pci or BusType.Unknown && adapter.Type is AdapterType.Ethernet or AdapterType.Wifi,
        SourceKind.VCenter or SourceKind.Azure => true,
        _ => false,
    };
}

public static partial class OsNormalizer
{
    public static OsFamily Family(string? osName)
    {
        if (string.IsNullOrWhiteSpace(osName)) return OsFamily.Unknown;
        var s = osName.ToLowerInvariant();
        if (s.Contains("esxi") || s.Contains("vmkernel")) return OsFamily.Esxi;
        if (s.Contains("windows")) return OsFamily.Windows;
        if (s.Contains("ipados") || (!s.Contains("cisco") && IosWordRegex().IsMatch(s))) return OsFamily.Ios;
        if (s.Contains("android")) return OsFamily.Android;
        if (s.Contains("macos") || s.Contains("mac os") || OsXWordRegex().IsMatch(s) || DarwinWordRegex().IsMatch(s) || s.Trim() == "mac")
            return OsFamily.MacOs;
        if (s.Contains("linux") || s.Contains("ubuntu") || s.Contains("debian") || s.Contains("red hat") || s.Contains("rhel")
            || s.Contains("suse") || s.Contains("centos") || s.Contains("rocky") || s.Contains("alma") || s.Contains("fedora"))
            return OsFamily.Linux;
        return OsFamily.Other;
    }

    /// <summary>
    /// The family as people write it, for a device whose sources name none: Intune, Active Directory and vCenter give only
    /// the name of the system. Null when the name says none.
    /// </summary>
    public static string? FamilyName(string? osName) => Family(osName) switch
    {
        OsFamily.Windows => "Windows",
        OsFamily.Linux => "Linux",
        OsFamily.MacOs => "macOS",
        OsFamily.Ios => "iOS",
        OsFamily.Android => "Android",
        OsFamily.Esxi => "ESXi",
        _ => null,
    };

    /// <summary>Extracts the build number: "10.0 (26100)" → 26100, "10.0.26100.2605" → 26100, "26100.2605" → 26100, "26100" → 26100.</summary>
    public static string? Build(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var m = BuildRegex().Match(version);
        if (m.Success) return m.Groups[1].Value;
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 3) return parts[2];
        if (parts.Length == 2 && parts[0].Length >= 4 && parts[0].All(char.IsDigit) && parts[1].All(char.IsDigit)) return parts[0];
        return parts.Length == 1 && parts[0].All(char.IsDigit) ? parts[0] : null;
    }

    /// <summary>
    /// One spelling for a Windows version: the build, with its patch level where the source knows it, as the push agent
    /// reports it. "10.0.26100.2605" (Intune, Azure) → "26100.2605", "10.0 (26100)" (Active Directory) → "26100".
    /// Any other text stays as it is.
    /// </summary>
    public static string WindowsVersion(string version) =>
        WindowsVersionRegex().Match(version) is { Success: true } m ? m.Groups["build"].Value : version;

    /// <summary>True when both name the same Windows build and only <paramref name="other"/> has the patch level ("26100" and "26100.2605").</summary>
    public static bool AddsPatchLevel(string version, string other)
    {
        var build = WindowsVersion(version.Trim());
        return build.Length is 4 or 5 && build.All(char.IsAsciiDigit)
            && WindowsVersion(other.Trim()) is { } o && o.Length > build.Length + 1 && o.StartsWith(build + ".", StringComparison.Ordinal)
            && o[(build.Length + 1)..].All(char.IsAsciiDigit);
    }

    public static bool IsServerOs(string? osName) =>
        osName is not null && (osName.Contains("Server", StringComparison.OrdinalIgnoreCase) || Family(osName) == OsFamily.Esxi);

    /// <summary>
    /// A Windows version for workstations, by its name ("Microsoft Windows 11 (64-bit)") or by the code vCenter gives for a
    /// VM without VMware Tools ("WINDOWS_11_64"; Windows 10 is "WINDOWS_9_64" there). A name that is not known is none.
    /// </summary>
    public static bool IsWindowsClient(string? osName) => osName is not null && !IsServerOs(osName) && WindowsClientRegex().IsMatch(osName);

    [GeneratedRegex(@"\bwin(?:dows)?[ _]*(?:xp|vista|7|8|9|10|11|12)(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsClientRegex();

    [GeneratedRegex(@"\((\d{4,6})\)")]
    private static partial Regex BuildRegex();

    // Windows 10 and later have builds of five digits, Windows Vista to 8.1 (6.0 to 6.3) of four.
    [GeneratedRegex(@"^\s*(?:10\.0(?:\.|\s*\()(?<build>[0-9]{5}(?:\.[0-9]+)?)|6\.[0-3](?:\.|\s*\()(?<build>[0-9]{4}(?:\.[0-9]+)?))\)?\s*$")]
    private static partial Regex WindowsVersionRegex();

    [GeneratedRegex(@"\bios\b")]
    private static partial Regex IosWordRegex();

    [GeneratedRegex(@"\bdarwin\b")]
    private static partial Regex DarwinWordRegex();

    [GeneratedRegex(@"\bos\s?x\b")]
    private static partial Regex OsXWordRegex();
}

public static class ModelNormalizer
{
    /// <summary>Model family used for comparison: uppercase, alphanumerics only, vendor marketing suffixes removed.</summary>
    public static string? Family(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var s = model.ToUpperInvariant();
        foreach (var noise in new[] { "NOTEBOOK PC", "DESKTOP PC", "NOTEBOOK", " PC", "INCH", "LAPTOP" })
            s = s.Replace(noise, " ", StringComparison.Ordinal);
        var compact = new string(s.Where(char.IsLetterOrDigit).ToArray());
        return compact.Length == 0 || compact is "SYSTEMPRODUCTNAME" or "TOBEFILLEDBYOEM" ? null : compact;
    }
}

/// <summary>
/// Brings chassis types to one vocabulary: notebook, desktop, tablet, phone, server, virtual. The push agent
/// reports these already; CrowdStrike reports SMBIOS names ("Laptop", "Mini Tower") and Intune its own values
/// ("laptop", "worksWorkstation"). Unknown values are kept in lower case; "unknown" and "other" are dropped.
/// </summary>
public static class ChassisNormalizer
{
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim().ToLowerInvariant();
        if (v is "unknown" or "other" or "mobileunknown" or "mobileother" or "n/a" or "none") return null;
        if (v.Contains("virtual")) return "virtual";
        if (v.Contains("tablet") || v == "detachable") return v == "detachable" ? "notebook" : "tablet";
        if (v.Contains("phone")) return "phone";
        if (v.Contains("server") || v.Contains("rack") || v.Contains("blade") || v.Contains("multi-system")) return "server";
        if (v.Contains("laptop") || v.Contains("notebook") || v.Contains("portable") || v.Contains("convertible")
            || v.Contains("hand held") || v.Contains("handheld")) return "notebook";
        if (v.Contains("desktop") || v.Contains("tower") || v.Contains("all in one") || v.Contains("all-in-one") || v.Contains("mini pc")
            || v.Contains("stick pc") || v.Contains("space-saving") || v.Contains("lunch box") || v.Contains("pizza box")
            || v.Contains("sealed-case") || v.Contains("workstation")) return "desktop";
        return v;
    }
}
