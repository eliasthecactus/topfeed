using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>What the gateway's inventory says about one computer. Software is not read.</summary>
internal sealed record SplashtopHardware
{
    public string? Serial { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? OsBuild { get; init; }
    public string? Domain { get; init; }
    public string? LastUser { get; init; }
    public string? Cpu { get; init; }
    public long? CpuCores { get; init; }
    public long? RamMb { get; init; }
    public long? DiskGb { get; init; }
    public IReadOnlyList<Drive>? Drives { get; init; }
    /// <summary>When the computer reported it. It can be months ago.</summary>
    public DateTimeOffset? ReportedAt { get; init; }
}

/// <summary>
/// Reads one computer of the gateway's inventory. Splashtop's reference (3.38) documents manufacturer, model and operating
/// system, and shows the serial number only in an example of a Mac (<c>hardware.serial_number</c>). The gateway's web console
/// shows much more for Windows: the serial number of the board and of the BIOS, processor, memory, drives, domain and user.
/// Their names in the API are not documented, so names are compared by their letters and digits, at any depth.
/// </summary>
internal static partial class SplashtopInventory
{
    private const int MaxDepth = 6;
    private static readonly string[] SerialNames = ["serialnumber", "serial", "serialno", "sn"];
    private static readonly string[] BiosSerialNames = ["biosserialnumber", "biosserial", "biosserialno", "biossn"];
    private static readonly string[] BoardSerialNames = ["motherboardserialnumber", "motherboardserial", "baseboardserialnumber", "baseboardserial"];
    private static readonly string[] BoardNames = ["motherboard", "baseboard", "mainboard"];
    private static readonly string[] DeviceNames = ["", "hardware", "system", "computersystem", "computer"];
    private static readonly string[] CpuParents = ["processor", "processors", "cpu", "cpus"];
    private static readonly string[] MemoryParents = ["memory", "ram"];
    private static readonly string[] ModuleParents = ["module", "modules", "memorymodules"];
    private static readonly string[] DriveParents = ["drive", "drives", "disk", "disks", "harddrive", "harddrives"];
    private static readonly string[] UserNames = ["lastlogonuser", "lastloggedonuser", "lastloginuser"];

    /// <param name="Owner">The JSON object the value is in, to tell the entries of a list apart.</param>
    private sealed record Leaf(string Path, IReadOnlyList<string> Parents, string Name, string? Value, object Owner)
    {
        public string Parent => Parents.Count == 0 ? "" : Parents[^1];
        public bool In(string[] parents) => Parents.Any(parents.Contains);
    }

    public static SplashtopHardware Read(JsonElement item)
    {
        var leaves = Leaves(item, "", [], 0).Where(l => l.Value is not null).ToList();
        var drives = Drives(leaves);
        var hardware = item.Prop("hardware");
        var os = item.Prop("system")?.Str("operating_system") ?? item.Str("os_product") ?? item.Str("os");
        var version = os is null ? null : VersionInName().Match(os);
        var cpus = leaves.Where(l => CpuParents.Contains(l.Parent)).ToList();
        var domain = leaves.FirstOrDefault(l => l.Name == "domain" && l.Parent is "system" or "")?.Value;
        return new SplashtopHardware
        {
            Serial = Serial(leaves),
            Manufacturer = hardware?.Str("manufacturer"),
            // Lenovo leaves the model empty and gives the product number (21XX0000MZ), as Windows and Intune report it.
            Model = hardware?.Str("model") ?? hardware?.Str("product") ?? hardware?.Str("product_name"),
            OsName = os is null ? null : Bitness().Replace(VersionInName().Replace(os, ""), "").Trim(),
            OsVersion = version is { Success: true } ? version.Groups[1].Value : null,
            OsBuild = item.Str("os_build"),
            // A Mac reports "/Platform SSO", a computer without a domain its workgroup.
            Domain = domain is not null && DomainName().IsMatch(domain) ? domain : null,
            LastUser = leaves.FirstOrDefault(l => UserNames.Contains(l.Name))?.Value,
            Cpu = (cpus.FirstOrDefault(l => l.Name is "type") ?? cpus.FirstOrDefault(l => l.Name is "name" or "model"))?.Value,
            CpuCores = Sum(cpus.Where(l => l.Name is "numberofcores" or "cores" or "corecount")
                .Select(l => long.TryParse(l.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : (long?)null)),
            RamMb = Ram(leaves),
            DiskGb = Sum(drives.Select(d => d.SizeGb)),
            Drives = DriveList.Clean(drives),
            ReportedAt = Date(item.Str("updated_at")),
        };
    }

    /// <summary>
    /// The serial number of the device: the one in the BIOS, else the one of the computer as a whole. Never the one of the
    /// motherboard, a disk or a memory module: those match nothing that other systems know.
    /// </summary>
    private static string? Serial(List<Leaf> leaves)
    {
        var bios = leaves.Where(l => BiosSerialNames.Contains(l.Name) || l.Parent == "bios" && SerialNames.Contains(l.Name)).Select(l => l.Value).FirstOrDefault(Usable);
        if (bios is not null) return bios;
        var boards = leaves.Where(l => BoardSerialNames.Contains(l.Name) || BoardNames.Contains(l.Parent) && SerialNames.Contains(l.Name))
            .Select(l => SerialNormalizer.Normalize(l.Value)).ToHashSet();
        return leaves.Where(l => DeviceNames.Contains(l.Parent) && SerialNames.Contains(l.Name)).Select(l => l.Value)
            .FirstOrDefault(v => Usable(v) && !boards.Contains(SerialNormalizer.Normalize(v)));
    }

    private static bool Usable(string? serial) => SerialNormalizer.Normalize(serial) is not null;

    /// <summary>The sum of the modules, else the total.</summary>
    private static long? Ram(List<Leaf> leaves)
    {
        var sizes = leaves.Where(l => l.In(MemoryParents) && l.Name is "size" or "capacity" or "total" or "totalsize").ToList();
        long? Mb(Leaf l) => Bytes(l.Value, bareUnit: 1L << 20, max: 1L << 43) / (1L << 20);
        return Sum(sizes.Where(l => l.In(ModuleParents)).Select(Mb)) ?? sizes.Where(l => !l.In(ModuleParents)).Select(Mb).Max();
    }

    /// <summary>
    /// Built-in drives, in the decimal GB on their label; partitions, USB sticks and optical drives do not count. Numbered
    /// in a fixed order, so that a drive keeps its name when the gateway lists them in another one.
    /// </summary>
    private static List<Drive> Drives(List<Leaf> leaves) =>
        leaves.Where(l => DriveParents.Contains(l.Parent)).GroupBy(l => l.Owner, ReferenceEqualityComparer.Instance)
            .Where(d => !d.Any(l => l.Name is "type" or "mediatype" && NotBuiltIn().IsMatch(l.Value!)))
            .Select(d => (
                Model: (d.FirstOrDefault(l => l.Name == "model") ?? d.FirstOrDefault(l => l.Name is "name" or "product"))?.Value,
                Type: d.Where(l => l.Name is "type" or "mediatype" or "bustype" or "interface").Select(l => KindOf(l.Value!)).Order(StringComparer.Ordinal).FirstOrDefault(t => t is not null),
                Gb: DecimalGb((d.FirstOrDefault(l => l.Name == "capacity") ?? d.FirstOrDefault(l => l.Name == "size"))?.Value)))
            .Where(d => d.Model is not null || d.Gb is not null)
            .OrderByDescending(d => d.Gb).ThenBy(d => d.Model, StringComparer.OrdinalIgnoreCase)
            .Select((d, i) => new Drive($"Drive {i + 1}", d.Model, d.Type, d.Gb)).ToList();

    private static string? KindOf(string type) =>
        type.Contains("nvme", StringComparison.OrdinalIgnoreCase) ? "NVMe"
        : type.Contains("ssd", StringComparison.OrdinalIgnoreCase) || type.Contains("solid", StringComparison.OrdinalIgnoreCase) ? "SSD"
        : type.Contains("hdd", StringComparison.OrdinalIgnoreCase) ? "HDD" : null;

    private static long? DecimalGb(string? size)
    {
        if (size is null || SizeText().Match(size) is not { Success: true } m || m.Groups[2].Value.Length == 0 || Number(m) is not { } n) return null;
        var gb = (long)Math.Round(m.Groups[2].Value.ToUpperInvariant()[0] switch { 'T' => n * 1000, 'G' => n, 'M' => n / 1000, _ => 0 });
        return gb > 0 ? gb : null;
    }

    private static long? Bytes(string? text, long bareUnit, long max)
    {
        if (text is null || SizeText().Match(text) is not { Success: true } m || Number(m) is not { } n) return null;
        var unit = m.Groups[2].Value.ToUpperInvariant() switch { "" => bareUnit, ['T', ..] => 1L << 40, ['G', ..] => 1L << 30, ['M', ..] => 1L << 20, ['K', ..] => 1L << 10, _ => 1L };
        var bytes = n * unit;
        return bytes >= 1L << 20 && bytes <= max ? (long)bytes : null;
    }

    private static decimal? Number(Match m) =>
        decimal.TryParse(m.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n < 1_000_000_000_000_000 ? n : null;

    private static long? Sum(IEnumerable<long?> values) => values.OfType<long>().ToList() is { Count: > 0 } list ? list.Sum() : null;

    /// <summary>A date as text ("2026-03-04 08:55:04 +0100" in the web console) or as Unix time in seconds or milliseconds.</summary>
    private static DateTimeOffset? Date(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
            ? unix is > 1_000_000_000 and < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : unix is > 1_000_000_000_000 and < 100_000_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : null
            : Json.ParseDate(text);

    /// <summary>
    /// For the connection test: how many computers have what, how old it is and, when something is missing on all of them, the
    /// names of the fields the gateway sent (never a value), so the cause can be seen.
    /// </summary>
    public static string Describe(int asked, IReadOnlyList<JsonElement> found)
    {
        if (found.Count == 0) return $"The inventory is readable but holds none of the first {asked} computers: Splashtop has not collected it there yet.";
        var read = found.Select(Read).ToList();
        (string Name, int Count)[] counts =
        [
            ("serial number", read.Count(r => r.Serial is not null)), ("processor", read.Count(r => r.Cpu is not null)),
            ("memory", read.Count(r => r.RamMb is not null)), ("disk", read.Count(r => r.DiskGb is not null)),
        ];
        var text = $"Inventory of {found.Count} of the first {asked} computers read. With "
                   + string.Join(", ", counts.Select(c => $"{c.Name}: {c.Count}")) + ".";
        text += read.Select(r => r.ReportedAt).OfType<DateTimeOffset>().ToList() is { Count: > 0 } dates
            ? $" Reported between {dates.Min():yyyy-MM-dd} and {dates.Max():yyyy-MM-dd}." : " It has no readable date.";
        if (counts.All(c => c.Count > 0)) return text;
        var fields = found.SelectMany(i => Leaves(i, "", [], 0)).Where(l => l.Parents.Count > 0).Select(l => l.Path).Distinct()
            .OrderByDescending(p => p.Contains("serial", StringComparison.OrdinalIgnoreCase)).Take(60).ToList();
        return text + (fields.Count == 0 ? " It has no details." : $" Fields the gateway sent: {string.Join(", ", fields)}.");
    }

    private static IEnumerable<Leaf> Leaves(JsonElement e, string path, IReadOnlyList<string> parents, int depth)
    {
        if (depth > MaxDepth) yield break;
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in e.EnumerateArray())
                foreach (var l in Leaves(entry, path, parents, depth + 1)) yield return l;
            yield break;
        }
        if (e.ValueKind != JsonValueKind.Object) yield break;
        var owner = new object();
        foreach (var p in e.EnumerateObject())
        {
            var name = new string(p.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (depth == 0 && name == "software") continue;
            var at = path.Length == 0 ? p.Name : path + "." + p.Name;
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                foreach (var l in Leaves(p.Value, at, [.. parents, name], depth + 1)) yield return l;
            else
                yield return new Leaf(at, parents, name, e.Str(p.Name), owner);
        }
    }

    [GeneratedRegex(@"\s*\((\d+(?:\.\d+)+)\)\s*$")]
    private static partial Regex VersionInName();

    [GeneratedRegex(@"\s+(?:64|32)-bit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bitness();

    [GeneratedRegex(@"^(?!workgroup$)[a-z0-9][a-z0-9.-]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DomainName();

    [GeneratedRegex("removable|external|usb|optical|cd-?rom|dvd", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotBuiltIn();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*([kmgt]i?b|bytes|b)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizeText();
}
