using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;

namespace TopFeed.Core.Tests;

public class DriveTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, null, 0)]
    [InlineData(2, null, 0)]
    [InlineData(3, null, 5)]
    [InlineData(62, null, 60)]
    [InlineData(63, null, 65)]
    [InlineData(100, null, 100)]
    // Around the middle between 60 and 65 the step of before stays.
    [InlineData(63, 60, 60)]
    [InlineData(62, 65, 65)]
    [InlineData(64, 60, 65)]
    [InlineData(61, 65, 60)]
    [InlineData(90, 10, 90)]
    public void Used_space_is_rounded_to_steps_of_5_and_does_not_jump_back_and_forth(int used, int? before, int expected) =>
        Assert.Equal(expected, DriveList.Step(used, before));

    [Fact]
    public void A_usage_that_hovers_between_two_steps_changes_nothing()
    {
        int? step = null;
        var steps = new List<int?>();
        foreach (var used in new[] { 62, 63, 62, 63, 61, 63, 62 }) steps.Add(step = DriveList.Step(used, step));
        Assert.Equal([60], steps.Distinct());
    }

    [Fact]
    public void Used_space_and_encryption_of_a_drive_come_from_its_volumes()
    {
        var drive = new Drive("Disk 0", Volumes: [new("C:", 1000, 900, true), new("D:", 3000, 100, false), new("E:", null, null, true)]);
        Assert.Equal((25, "Partly"), (drive.UsedPercent, drive.Encryption));
        Assert.Equal(90, drive.Volumes![0].UsedPercent);
        Assert.Equal("Yes", new Drive("a", Volumes: [new("C:", Encrypted: true), new("D:")]).Encryption);
        Assert.Equal("No", new Drive("a", Volumes: [new("C:", Encrypted: false)]).Encryption);
        Assert.Equal((null, null), (new Drive("a").UsedPercent, new Drive("a").Encryption));
    }

    [Fact]
    public void Drives_get_names_of_their_own_and_volumes_larger_than_the_drive_lose_their_numbers()
    {
        var drives = DriveList.Clean(
        [
            new("", "Old agent", "nvme", 476), new("sda", " ", "weird", 0), new("SDA", Type: "hdd", SizeGb: 100, Volumes: [new("/big", 900_000, 5, false), new(" ")]),
        ])!;
        Assert.Equal(["Disk 0", "sda", "SDA (2)"], drives.Select(d => d.Name));
        Assert.Equal(["NVMe", "weird", "HDD"], drives.Select(d => d.Type));
        Assert.Equal((null, null), (drives[1].Model, drives[1].SizeGb));
        Assert.Equal(new DriveVolume("/big", Encrypted: false), Assert.Single(drives[2].Volumes!));
        Assert.Null(DriveList.Clean([]));
    }

    [Fact]
    public void One_source_gives_the_whole_list_the_agent_first_unless_it_has_been_silent_for_a_month()
    {
        static (SourceRecord, DateTimeOffset?) R(SourceKind source, DateTimeOffset? seen, bool drives = true) =>
            (new SourceRecord { Source = source, RecordId = source.ToString(), Drives = drives ? [new Drive(source.ToString())] : null }, seen);
        SourceKind? Best(params (SourceRecord, DateTimeOffset?)[] records) => DriveList.Choose(records)?.Source;

        Assert.Equal(SourceKind.PushAgent, Best(R(SourceKind.Splashtop, Now), R(SourceKind.PushAgent, Now.AddDays(-20))));
        Assert.Equal(SourceKind.Splashtop, Best(R(SourceKind.Splashtop, Now), R(SourceKind.PushAgent, Now.AddDays(-31))));
        Assert.Equal(SourceKind.VCenter, Best(R(SourceKind.Splashtop, Now), R(SourceKind.VCenter, Now)));
        Assert.Equal(SourceKind.PushAgent, Best(R(SourceKind.PushAgent, Now.AddYears(-2)), R(SourceKind.Intune, Now, drives: false)));
        Assert.Null(Best(R(SourceKind.Intune, Now, drives: false)));
        Assert.Equal(SourceKind.VCenter, Best(R(SourceKind.VCenter, null))); // a VM that was never seen running
    }

    [Fact]
    public void Volumes_that_could_not_be_read_stay_and_the_step_goes_on_from_the_one_before()
    {
        IReadOnlyList<Drive> before = [new("Hard disk 1", SizeGb: 100, Volumes: [new("/", 1000, 620)], UsedStep: 60)];
        IReadOnlyList<Drive> off = [new("Hard disk 1", SizeGb: 120), new("Hard disk 2")];
        var kept = DriveList.Continue(off, before, keepVolumes: true)!;
        Assert.Equal((120, 60, 62), (kept[0].SizeGb, kept[0].UsedStep, kept[0].UsedPercent));
        Assert.Null(kept[1].Volumes);
        Assert.Null(DriveList.Continue(off, before, keepVolumes: false)![0].UsedStep);
        Assert.Null(DriveList.Continue(null, before, keepVolumes: true));
    }

    [Fact]
    public void The_system_volume_is_found_on_every_operating_system_or_not_guessed()
    {
        static Drive D(string name, params string[] volumes) => new(name, Volumes: volumes.Length == 0 ? null : volumes.Select(v => new DriveVolume(v)).ToList());
        static string? System(params Drive[] drives) => DriveList.SystemVolume(drives)?.Name;

        Assert.Equal("C:", System(D("Disk 0", "D:"), D("Disk 1", "E:", "C:")));
        Assert.Equal("/", System(D("sda", "/data"), D("nvme0n1", "/", "/home")));
        // macOS: the agent lists the volume it started from first, whatever it is called.
        Assert.Equal("Macintosh HD", System(D("disk0", "Macintosh HD", "BOOTCAMP")));
        Assert.Equal("Mac von Büro", System(D("disk0", "Mac von Büro"), D("disk4")));
        // Not told: which of two drives a Mac started from, a system on a RAID (only the other volumes are listed), no volumes.
        Assert.Null(System(D("disk0", "Daten"), D("disk1", "Macintosh HD")));
        Assert.Null(System(D("sda", "/data")));
        Assert.Null(System(D("Disk 1", "D:")));
        Assert.Null(System(D("Drive 1")));
        Assert.Null(DriveList.SystemVolume(null));
    }

    [Fact]
    public void Rows_for_TOPdesk()
    {
        var rows = DrivesGrid.Rows(([new("Disk 0", "X", "NVMe", 1863, [new("C:", 1000, 620, true), new("D:", 10, 0, true)], 60), new("Disk 1")], SourceKind.PushAgent));
        Assert.Equal(new Dictionary<string, string?>
        {
            ["drive"] = "Disk 0", ["model"] = "X", ["type"] = "NVMe", ["size"] = "1'863 GB", ["volumes"] = "C:, D:", ["used"] = "60 %", ["encrypted"] = "Yes", ["source"] = rows[0].Source,
        }, DrivesGrid.ToTopdesk(rows[0]));
        Assert.Equal((null, null, null), (rows[1].Size, rows[1].Used, rows[1].Volumes));
        Assert.All(DrivesGrid.RowKey, k => Assert.True(DrivesGrid.ToTopdesk(rows[0]).ContainsKey(k)));
        Assert.NotEqual(DrivesGrid.Hash("g", rows), DrivesGrid.Hash("g", [rows[0] with { Used = "65 %" }, rows[1]]));
        Assert.Empty(DrivesGrid.Rows(null));
    }
}
