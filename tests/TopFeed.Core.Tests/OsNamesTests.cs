using TopFeed.Core.Model;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Tests;

/// <summary>The names of operating systems as the sources write them, and the one spelling TopFeed uses.</summary>
public class OsNamesTests
{
    /// <summary>Name, version and build of one source; then the name with edition, the name without it and the name with its version.</summary>
    public static TheoryData<string, string?, string?, string, string, string> Names => new()
    {
        // Windows: push agent, Active Directory, Intune, CrowdStrike, VMware Tools
        { "Microsoft Windows 11 Enterprise", "26100.2605", "26100.2605", "Windows 11 Enterprise", "Windows 11", "Windows 11 24H2" },
        { "Windows 11 Enterprise", "10.0 (26100)", null, "Windows 11 Enterprise", "Windows 11", "Windows 11 24H2" },
        { "Windows", "10.0.26200.1742", null, "Windows 11", "Windows 11", "Windows 11 25H2" },
        { "Windows", "10.0.19045.5131", null, "Windows 10", "Windows 10", "Windows 10 22H2" },
        { "Windows 11", null, "22631", "Windows 11", "Windows 11", "Windows 11" },
        { "Microsoft Windows 11 (64-bit)", null, null, "Windows 11", "Windows 11", "Windows 11" },
        { "Windows 10 Pro", "10.0.22631.4602", null, "Windows 11 Pro", "Windows 11", "Windows 11 23H2" },
        { "Microsoft Windows 10 Enterprise 2019 LTSC", "17763.6659", "17763.6659", "Windows 10 Enterprise 2019 LTSC", "Windows 10", "Windows 10 1809" },
        { "Microsoft Windows 11 Enterprise multi-session", "26100.2605", null, "Windows 11 Enterprise multi-session", "Windows 11", "Windows 11 24H2" },
        { "Windows 11 Pro 24H2", "26100.1", null, "Windows 11 Pro", "Windows 11", "Windows 11 24H2" },
        { "Windows 11 Pro", "99999.1", null, "Windows 11 Pro", "Windows 11", "Windows 11 99999" },
        { "Windows 11 Pro", "28000.1", null, "Windows 11 Pro", "Windows 11", "Windows 11 26H1" },
        { "Windows 11 Pro", "26300.1", null, "Windows 11 Pro", "Windows 11", "Windows 11 26H2" },
        { "Windows11", null, null, "Windows 11", "Windows 11", "Windows 11" },
        { "Windows 7 Professional", "6.1 (7601)", null, "Windows 7 Professional", "Windows 7", "Windows 7" },
        { "Microsoft Windows 8.1 Pro", "9600", null, "Windows 8.1 Pro", "Windows 8.1", "Windows 8.1" },
        { "Windows", null, null, "Windows", "Windows", "Windows" },
        // Windows Server
        { "Microsoft Windows Server 2022 Standard", "20348.2966", "20348.2966", "Windows Server 2022 Standard", "Windows Server 2022", "Windows Server 2022" },
        { "Microsoft Windows Server 2022 (64-bit)", null, null, "Windows Server 2022", "Windows Server 2022", "Windows Server 2022" },
        { "Microsoft Windows Server 2021 (64-bit)", null, null, "Windows Server 2022", "Windows Server 2022", "Windows Server 2022" },
        { "Microsoft Windows Server 2022 Datacenter Azure Edition", "10.0.20348.2966", null, "Windows Server 2022 Datacenter Azure Edition", "Windows Server 2022", "Windows Server 2022" },
        { "Windows Server 2012 R2 Standard", "6.3 (9600)", null, "Windows Server 2012 R2 Standard", "Windows Server 2012 R2", "Windows Server 2012 R2" },
        { "Windows Server® 2008 Standard", "6.0 (6002)", null, "Windows Server 2008 Standard", "Windows Server 2008", "Windows Server 2008" },
        { "Microsoft Windows Server 2016 or later (64-bit)", null, null, "Windows Server", "Windows Server", "Windows Server" },
        { "Windows Server", "10.0.17763.6659", null, "Windows Server 2019", "Windows Server 2019", "Windows Server 2019" },
        { "Windows", "10.0.20348.2966", null, "Windows Server 2022", "Windows Server 2022", "Windows Server 2022" },
        // The type in the settings of a virtual machine
        { "WINDOWS_9_64", null, null, "Windows 10", "Windows 10", "Windows 10" },
        { "WINDOWS_9_SERVER_64", null, null, "Windows Server 2016", "Windows Server 2016", "Windows Server 2016" },
        { "WINDOWS_SERVER_2019", null, null, "Windows Server 2019", "Windows Server 2019", "Windows Server 2019" },
        { "WINDOWS_SERVER_2021", null, null, "Windows Server 2022", "Windows Server 2022", "Windows Server 2022" },
        { "WINDOWS_SERVER_2025", null, null, "Windows Server 2025", "Windows Server 2025", "Windows Server 2025" },
        { "DEBIAN_12_64", null, null, "Debian 12", "Debian 12", "Debian 12" },
        { "ORACLE_LINUX_9_64", null, null, "Oracle Linux Server 9", "Oracle Linux Server 9", "Oracle Linux Server 9" },
        { "ALMALINUX_64", null, null, "AlmaLinux", "AlmaLinux", "AlmaLinux" },
        { "WINDOWS_12_64", null, null, "WINDOWS_12_64", "WINDOWS_12_64", "WINDOWS_12_64" },
        { "UBUNTU_64", null, null, "Ubuntu", "Ubuntu", "Ubuntu" },
        { "RHEL_9_64", null, null, "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9" },
        { "OTHER_5X_LINUX_64", null, null, "OTHER_5X_LINUX_64", "OTHER_5X_LINUX_64", "OTHER_5X_LINUX_64" },
        // Linux
        { "Ubuntu 24.04.1 LTS", "24.04", "6.8.0-49-generic", "Ubuntu 24.04", "Ubuntu 24.04", "Ubuntu 24.04" },
        { "Ubuntu Linux (64-bit)", null, null, "Ubuntu", "Ubuntu", "Ubuntu" },
        { "Ubuntu Linux", "22.04", null, "Ubuntu 22.04", "Ubuntu 22.04", "Ubuntu 22.04" },
        { "Ubuntu Linux", "5.15.0-91-generic", null, "Ubuntu", "Ubuntu", "Ubuntu" },
        { "Linux (ubuntu)", "24.04", null, "Ubuntu 24.04", "Ubuntu 24.04", "Ubuntu 24.04" },
        { "Linux (somethingelse)", "3", null, "Linux (somethingelse)", "Linux (somethingelse)", "Linux (somethingelse) 3" },
        { "Debian GNU 11", null, null, "Debian 11", "Debian 11", "Debian 11" },
        { "CentOS release 7.9.2009 (Core)", null, null, "CentOS 7", "CentOS 7", "CentOS 7.9.2009" },
        { "SUSE Linux Enterprise Server 16.0", "16.0", null, "SUSE Linux Enterprise Server 16", "SUSE Linux Enterprise Server 16", "SUSE Linux Enterprise Server 16.0" },
        { "Amazon Linux 2", "2", null, "Amazon Linux 2", "Amazon Linux 2", "Amazon Linux 2" },
        { "Debian GNU/Linux 12 (bookworm)", "12", null, "Debian 12", "Debian 12", "Debian 12" },
        { "Debian GNU/Linux 12 (64-bit)", null, null, "Debian 12", "Debian 12", "Debian 12" },
        { "Debian GNU/Linux trixie/sid", null, null, "Debian GNU/Linux trixie/sid", "Debian GNU/Linux trixie/sid", "Debian GNU/Linux trixie/sid" },
        { "Red Hat Enterprise Linux 9.4 (Plow)", "9.4", null, "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9.4" },
        { "Red Hat Enterprise Linux Server 7.9 (Maipo)", "7.9", null, "Red Hat Enterprise Linux 7 Server", "Red Hat Enterprise Linux 7", "Red Hat Enterprise Linux 7.9" },
        { "RHEL 9.4", null, null, "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9", "Red Hat Enterprise Linux 9.4" },
        { "Rocky Linux 9.5 (Blue Onyx)", "9.5", null, "Rocky Linux 9", "Rocky Linux 9", "Rocky Linux 9.5" },
        { "AlmaLinux 9.4 (Seafoam Ocelot)", "9.4", null, "AlmaLinux 9", "AlmaLinux 9", "AlmaLinux 9.4" },
        { "Oracle Linux Server 8.10", "8.10", null, "Oracle Linux Server 8", "Oracle Linux Server 8", "Oracle Linux Server 8.10" },
        { "CentOS Linux 7 (Core)", "7", null, "CentOS 7", "CentOS 7", "CentOS 7" },
        { "CentOS Stream 9", "9", null, "CentOS Stream 9", "CentOS Stream 9", "CentOS Stream 9" },
        { "SUSE Linux Enterprise Server 15 SP5", "15.5", null, "SUSE Linux Enterprise Server 15", "SUSE Linux Enterprise Server 15", "SUSE Linux Enterprise Server 15.5" },
        { "SUSE Linux Enterprise 15 (64-bit)", null, null, "SUSE Linux Enterprise Server 15", "SUSE Linux Enterprise Server 15", "SUSE Linux Enterprise Server 15" },
        { "SUSE Linux Enterprise Desktop 15 SP5", null, null, "SUSE Linux Enterprise Desktop 15", "SUSE Linux Enterprise Desktop 15", "SUSE Linux Enterprise Desktop 15.5" },
        { "openSUSE Leap 15.6", "15.6", null, "openSUSE Leap 15.6", "openSUSE Leap 15.6", "openSUSE Leap 15.6" },
        { "openSUSE Tumbleweed", "20261220", null, "openSUSE Tumbleweed", "openSUSE Tumbleweed", "openSUSE Tumbleweed" },
        { "Fedora Linux 41 (Workstation Edition)", "41", null, "Fedora Linux 41", "Fedora Linux 41", "Fedora Linux 41" },
        { "Amazon Linux 2023.6.20241212", "2023", null, "Amazon Linux 2023", "Amazon Linux 2023", "Amazon Linux 2023" },
        { "Alpine Linux v3.19", "3.19.1", null, "Alpine Linux 3.19", "Alpine Linux 3.19", "Alpine Linux 3.19.1" },
        { "Linux Mint 21.3", "21.3", null, "Linux Mint 21", "Linux Mint 21", "Linux Mint 21.3" },
        { "Kali GNU/Linux Rolling", "2026.3", null, "Kali Linux", "Kali Linux", "Kali Linux" },
        { "Arch Linux", null, "6.12.1-arch1-1", "Arch Linux", "Arch Linux", "Arch Linux" },
        // Apple and Android
        { "macOS 14.5", "14.5", "23F79", "macOS 14", "macOS 14", "macOS 14.5" },
        { "macOS", "14.5 (23F79)", null, "macOS 14", "macOS 14", "macOS 14.5" },
        { "Ventura(13)", null, null, "macOS 13", "macOS 13", "macOS 13" },
        { "Mojave (10.14)", null, null, "macOS 10.14", "macOS 10.14", "macOS 10.14" },
        { "OS X", "12.5.1 (21G83)", null, "macOS 12", "macOS 12", "macOS 12.5.1" },
        { "Sonoma (14)", null, null, "macOS 14", "macOS 14", "macOS 14" },
        { "Mac OS X 10.15.7", null, null, "macOS 10.15", "macOS 10.15", "macOS 10.15.7" },
        { "iOS", "18.2", null, "iOS 18", "iOS 18", "iOS 18.2" },
        { "iPadOS", "18.2", null, "iPadOS 18", "iPadOS 18", "iPadOS 18.2" },
        { "Android", "14", null, "Android 14", "Android 14", "Android 14" },
        // The rest
        { "VMware ESXi", null, null, "VMware ESXi", "VMware ESXi", "VMware ESXi" },
        { "VMware ESXi 8.0.3", null, null, "VMware ESXi 8.0", "VMware ESXi 8.0", "VMware ESXi 8.0.3" },
        { "Other 5.x or later Linux (64-bit)", null, null, "Other 5.x or later Linux (64-bit)", "Other 5.x or later Linux (64-bit)", "Other 5.x or later Linux (64-bit)" },
        { "Cisco IOS 15.2", null, null, "Cisco IOS 15.2", "Cisco IOS 15.2", "Cisco IOS 15.2" },
        { "IOS 15.2", null, null, "IOS 15.2", "IOS 15.2", "IOS 15.2" },
        { "Windows Embedded Standard", null, null, "Windows Embedded Standard", "Windows Embedded Standard", "Windows Embedded Standard" },
        { "Our own client", "7", null, "Our own client", "Our own client", "Our own client 7" },
        { "Raspbian GNU/Linux 11 (bullseye)", "11", null, "Raspbian GNU/Linux 11 (bullseye)", "Raspbian GNU/Linux 11 (bullseye)", "Raspbian GNU/Linux 11 (bullseye) 11" },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_spelling_becomes_one(string name, string? version, string? build, string full, string withoutEdition, string withVersion)
    {
        var label = OsNames.Read(name, version, build)!;
        Assert.Equal((full, withoutEdition, withVersion), (label.Full, label.Short, OsNames.WithVersion(label, version)));

        // Read again, for example from TOPdesk or from the stored value, it stays the same.
        Assert.Equal(full, OsNames.Full(label.Full));
        Assert.Equal(withoutEdition, OsNames.Full(label.Short));
        // Matching and the type of a device go by the family and by "Server" in the name.
        if (OsNormalizer.Family(name) is not OsFamily.Other) Assert.Equal(OsNormalizer.Family(name), OsNormalizer.Family(label.Full));
        if (OsNormalizer.IsWindowsClient(name)) Assert.True(OsNormalizer.IsWindowsClient(label.Full));
        if (OsNormalizer.IsServerOs(name)) Assert.True(OsNormalizer.IsServerOs(label.Full));
    }

    [Theory]
    [InlineData("Windows", true)]
    [InlineData("Linux", true)]
    [InlineData("Other Linux (64-bit)", true)]
    [InlineData("pc-linux-gnu", true)]
    [InlineData("Other 6.x or later Linux (64-bit)", true)]
    [InlineData("x86_64-redhat-linux-gnu", true)]
    [InlineData("Ubuntu Linux (64-bit)", true)]
    [InlineData("Microsoft Windows Server 2016 or later (64-bit)", true)]
    [InlineData("macOS", true)]
    [InlineData("Windows 11", false)]
    [InlineData("Arch Linux", false)]
    [InlineData("VMware ESXi", false)]
    [InlineData("Our own client", false)] // for example from a value rule: it counts like any other name
    public void A_name_that_leaves_the_release_open_is_vague(string name, bool vague) => Assert.Equal(vague, OsNames.Read(name)!.IsVague);

    [Fact]
    public void No_name_is_nothing()
    {
        Assert.Null(OsNames.Read(null));
        Assert.Null(OsNames.Read("  ", "26100.1"));
        Assert.True(OsNames.Read("WINDOWS_9_64")!.IsSetting);
        Assert.False(OsNames.Read("Windows 10")!.IsSetting);
    }

    [Theory]
    [InlineData("Windows 11 Pro", "26100.2605", "24H2")]
    [InlineData("Windows 10 Pro", "10.0 (19045)", "22H2")]
    [InlineData("Windows 11 Pro", "99999.1", null)] // newer than this table
    [InlineData("Windows 11 Pro", "19045.1", null)] // the two do not belong together
    [InlineData("Windows Server 2025 Standard", "26100.2605", null)]
    [InlineData("macOS 14", "14.5", null)]
    [InlineData("Windows 11 Pro", null, null)]
    public void The_release_of_a_Windows(string name, string? version, string? release) => Assert.Equal(release, OsNames.WindowsRelease(OsNames.Read(name), version));

    [Theory]
    [InlineData("Microsoft Windows 11 Enterprise 26100.2605", "Windows 11 24H2")]
    [InlineData("Windows 26200.1742", "Windows 11 25H2")]
    [InlineData("Windows 10.0.19045.5131", "Windows 10 22H2")]
    [InlineData("Microsoft Windows Server 2022 Standard 20348.2966", "Windows Server 2022")]
    [InlineData("Microsoft Windows Server 2022 (64-bit)", "Windows Server 2022")]
    [InlineData("Windows 7 Professional 7601", "Windows 7")]
    [InlineData("Windows 11", "Windows 11")]
    [InlineData("Windows", "Windows")]
    [InlineData("macOS 14.5", "macOS 14.5")]
    [InlineData("Ubuntu 24.04.1 LTS 24.04", "Ubuntu 24.04")]
    [InlineData("Ubuntu Linux 24.04", "Ubuntu 24.04")]
    [InlineData("Red Hat Enterprise Linux 9.4 (Plow) 9.4", "Red Hat Enterprise Linux 9.4")]
    [InlineData("Debian GNU/Linux 12 (bookworm) 12", "Debian 12")]
    [InlineData("Arch Linux 6.12.1-arch1-1", "Arch Linux")]
    [InlineData("iOS 18.2", "iOS 18.2")]
    [InlineData("VMware ESXi 8.0.3", "VMware ESXi 8.0.3")]
    [InlineData("Our own client 7", "Our own client 7")]
    public void The_daily_numbers_of_before_get_the_new_name(string before, string after)
    {
        Assert.Equal(after, OsNames.RespellWithVersion(before));
        Assert.Equal(after, OsNames.RespellWithVersion(after));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_new_names_of_the_daily_numbers_stay(string name, string? version, string? build, string full, string withoutEdition, string withVersion)
    {
        _ = (name, version, build, full);
        Assert.Equal(withVersion, OsNames.RespellWithVersion(withVersion));
        Assert.Equal(withoutEdition, OsNames.Read(withoutEdition)!.Short);
    }

    [Theory]
    [InlineData("Ubuntu 24.04", "15.5", "Ubuntu 24.04")]
    [InlineData("Red Hat Enterprise Linux 9", "8.10", "Red Hat Enterprise Linux 9")]
    [InlineData("Red Hat Enterprise Linux 9.4 (Plow)", "8.10", "Red Hat Enterprise Linux 9.4")]
    [InlineData("macOS 14", "15.1", "macOS 14")]
    [InlineData("macOS 1", "15.1", "macOS 1")]
    [InlineData("macOS", "15.1", "macOS 15.1")]
    [InlineData("Windows 10", "26100.2605", "Windows 10 26100")]
    public void A_version_of_another_release_is_not_put_to_the_name(string name, string version, string shown) => Assert.Equal(shown, OsNames.WithVersion(OsNames.Read(name)!, version));

    [Theory]
    [InlineData("Windows 11 Enterprise", "26100.2605", "24H2", "Windows 11 Enterprise 24H2 (26100.2605)")]
    [InlineData("Windows 11 Enterprise", "26100.2605", null, "Windows 11 Enterprise 24H2 (26100.2605)")]
    [InlineData("Windows 11", null, "24H2", "Windows 11 24H2")]
    [InlineData("Windows Server 2022 Standard", "20348.2966", null, "Windows Server 2022 Standard (20348.2966)")]
    [InlineData("macOS 14", "14.5", null, "macOS 14.5")]
    [InlineData("Ubuntu 24.04", "24.04", null, "Ubuntu 24.04")]
    [InlineData(null, "24.04", null, "24.04")]
    [InlineData(null, null, null, null)]
    public void Everything_in_one_line(string? name, string? version, string? release, string? text) => Assert.Equal(text, OsNames.Describe(name, version, release));
}
