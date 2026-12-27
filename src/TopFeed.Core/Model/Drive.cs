using System.Text.Json.Serialization;

namespace TopFeed.Core.Model;

/// <summary>A file system on a drive: "C:" on Windows, the mount point on Linux, the volume name on a Mac.</summary>
/// <param name="SizeMb">Size in MiB. Null when the source does not say.</param>
public sealed record DriveVolume(string Name, long? SizeMb = null, long? UsedMb = null, bool? Encrypted = null)
{
    [JsonIgnore] public int? UsedPercent => Percent(UsedMb, SizeMb);

    internal static int? Percent(long? used, long? size) =>
        used is { } u && size is > 0 and { } s ? (int)Math.Clamp(Math.Round(100m * u / s, MidpointRounding.AwayFromZero), 0, 100) : null;
}

/// <summary>A built-in drive of a device, or a virtual disk of a virtual machine.</summary>
/// <param name="Name">What tells the drives of the device apart: "Disk 0", "nvme0n1", "Hard disk 1".</param>
/// <param name="Type">"NVMe", "SSD", "HDD", "Virtual"; null when unknown.</param>
/// <param name="SizeGb">As the source counts it: the operating systems in GiB, so a drive sold as 1 TB has 932.</param>
/// <param name="Volumes">Null when the source cannot say which volumes are on the drive (RAID, storage pools, LVM over several drives).</param>
/// <param name="UsedStep">The used space in steps of <see cref="DriveList.StepPercent"/> %, as it is written to TOPdesk (<see cref="DriveList.Step"/>).</param>
public sealed record Drive(string Name, string? Model = null, string? Type = null, long? SizeGb = null,
    IReadOnlyList<DriveVolume>? Volumes = null, int? UsedStep = null)
{
    /// <summary>Used space of the volumes that report it, in percent of their size.</summary>
    [JsonIgnore]
    public int? UsedPercent
    {
        get
        {
            var known = (Volumes ?? []).Where(v => v.UsedPercent is not null).ToList();
            return known.Count == 0 ? null : DriveVolume.Percent(known.Sum(v => v.UsedMb), known.Sum(v => v.SizeMb));
        }
    }

    /// <summary>"Yes", "No", "Partly" (some volumes are, some are not); null when no volume says.</summary>
    [JsonIgnore]
    public string? Encryption => (Volumes ?? []).Select(v => v.Encrypted).OfType<bool>().Distinct().ToList() switch
    {
        [] => null, [true] => "Yes", [false] => "No", _ => "Partly",
    };
}

public static class DriveList
{
    /// <summary>Used space changes all the time. TOPdesk gets it in steps, so that not every report writes every asset.</summary>
    public const int StepPercent = 5;
    /// <summary>The list of a source not heard from for so long, while another one was, is not used.</summary>
    public static readonly TimeSpan OutdatedAfter = TimeSpan.FromDays(30);

    /// <summary>
    /// The used space rounded to a step. The step before stays until the value is clearly past the middle: a drive
    /// between two steps would otherwise jump back and forth and be written each time.
    /// </summary>
    public static int Step(int used, int? before) =>
        before is { } b && Math.Abs(used - b) <= StepPercent / 2 + 1 ? b
            : Math.Min(100, (int)Math.Round(used / (decimal)StepPercent, MidpointRounding.AwayFromZero) * StepPercent);

    /// <summary>
    /// A source's drives ready to be stored: each with a name of its own, the type in one spelling. Volumes that are
    /// larger than the drive they are said to be on span several drives: their numbers say nothing about this one.
    /// </summary>
    public static IReadOnlyList<Drive>? Clean(IEnumerable<Drive> drives)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Drive>();
        foreach (var d in drives)
        {
            var name = Text(d.Name) ?? $"Disk {list.Count}";
            for (var n = 2; !names.Add(name); n++) name = $"{Text(d.Name)} ({n})";
            var volumes = d.Volumes?.Where(v => Text(v.Name) is not null).Select(v => v with { Name = v.Name.Trim() }).ToList();
            if (volumes is not null && d.SizeGb is { } gb && volumes.Sum(v => v.SizeMb ?? 0) > gb * 1024 * 1.1m)
                volumes = volumes.Select(v => v with { SizeMb = null, UsedMb = null }).ToList();
            list.Add(d with
            {
                Name = name, Model = Text(d.Model), SizeGb = d.SizeGb is > 0 ? d.SizeGb : null, Volumes = volumes is { Count: > 0 } ? volumes : null,
                Type = Text(d.Type) is { } t ? t.ToLowerInvariant() switch { "nvme" => "NVMe", "ssd" => "SSD", "hdd" => "HDD", "virtual" => "Virtual", _ => t } : null,
            });
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>Takes over from the stored drives what depends on them: the step of the used space and, when asked, volumes that could not be read this time.</summary>
    public static IReadOnlyList<Drive>? Continue(IReadOnlyList<Drive>? now, IReadOnlyList<Drive>? before, bool keepVolumes) =>
        now?.Select(d =>
        {
            var old = before?.FirstOrDefault(b => string.Equals(b.Name, d.Name, StringComparison.OrdinalIgnoreCase));
            if (keepVolumes && d.Volumes is null) d = d with { Volumes = old?.Volumes };
            return d with { UsedStep = d.UsedPercent is { } used ? Step(used, old?.UsedStep) : null };
        }).ToList();

    /// <summary>
    /// The volume the operating system is on: "C:" on Windows, "/" on Linux. A Mac names its volumes instead ("Macintosh
    /// HD"), and the agent lists the one macOS started from first; with volumes on several drives that order says nothing.
    /// Null when it cannot be told, for example a system on a RAID of several drives, whose volumes are on none of them.
    /// </summary>
    public static DriveVolume? SystemVolume(IReadOnlyList<Drive>? drives)
    {
        var withVolumes = (drives ?? []).Where(d => d.Volumes is { Count: > 0 }).ToList();
        var volumes = withVolumes.SelectMany(d => d.Volumes!).ToList();
        if (volumes.FirstOrDefault(v => v.Name is "/" || v.Name.Equals("C:", StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        // Other mount points or drive letters: Linux or Windows, and the system volume is not among them.
        return withVolumes.Count == 1 && !volumes.Any(v => v.Name.StartsWith('/') || v.Name is [_, ':', ..]) ? volumes[0] : null;
    }

    /// <summary>
    /// Whose list counts when several sources know the drives of a device: one list as a whole, because the same drive has
    /// another name in each. The agent on the device knows most, then the platform of a virtual machine, then Splashtop.
    /// A source that has been silent for a month while another one was not comes last.
    /// </summary>
    public static (IReadOnlyList<Drive> Drives, SourceKind Source)? Choose(IEnumerable<(SourceRecord Record, DateTimeOffset? LastSeen)> current)
    {
        var known = current.Where(r => r.Record.Drives is { Count: > 0 }).ToList();
        if (known.Count == 0) return null;
        var newest = known.Max(r => r.LastSeen);
        var best = known.OrderBy(r => newest is not null && (r.LastSeen is not { } at || newest - at > OutdatedAfter))
            .ThenBy(r => r.Record.Source switch { SourceKind.PushAgent => 0, SourceKind.VCenter => 1, SourceKind.Azure => 2, _ => 3 })
            .ThenByDescending(r => r.LastSeen).ThenBy(r => r.Record.RecordId, StringComparer.Ordinal).First();
        return (best.Record.Drives!, best.Record.Source);
    }

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
