using TopFeed.Core.Alerts;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Core.Relations;
using TopFeed.Core.Software;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

public class MergeTests
{
    private static readonly FieldMerger Merger = new(new MergePolicy());

    [Fact]
    public void Higher_priority_source_wins()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.CrowdStrike, "c", b => b.F(FieldKeys.Model, "HP EliteBook 840 14 inch G9 Notebook PC"))),
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.Model, "EliteBook 840 G9"))),
        ], Now);
        Assert.Equal("EliteBook 840 G9", m.Get(FieldKeys.Model));
        Assert.Equal(SourceKind.PushAgent, m.Fields[FieldKeys.Model].Source);
    }

    [Fact]
    public void Stale_source_falls_back_relative_to_freshest()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.Model, "Agent model").Seen(Now.AddDays(-40)))),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Model, "Intune model").Seen(Now.AddHours(-1)))),
        ], Now);
        Assert.Equal("Intune model", m.Get(FieldKeys.Model));
        Assert.StartsWith("fallback", m.Fields[FieldKeys.Model].Reason);
    }

    [Fact]
    public void Device_off_during_holidays_does_not_flap()
    {
        // All sources equally old: nothing is stale relative to the freshest, priority still wins.
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.Model, "Agent model").Seen(Now.AddDays(-21)))),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Model, "Intune model").Seen(Now.AddDays(-20)))),
        ], Now);
        Assert.Equal("Agent model", m.Get(FieldKeys.Model));
    }

    [Fact]
    public void Source_in_outage_is_frozen_not_stale()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.Model, "Agent model").Seen(Now.AddDays(-40)))),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Model, "Intune model").Seen(Now))),
        ], Now, new HashSet<SourceKind> { SourceKind.PushAgent });
        Assert.Equal("Agent model", m.Get(FieldKeys.Model));
    }

    [Fact]
    public void Sentinel_and_null_never_overwrite()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.RamMb, "0").F(FieldKeys.Cpu, "Unknown"))),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.RamMb, "16384").F(FieldKeys.Cpu, "Intel i5"))),
        ], Now);
        Assert.Equal("16384", m.Get(FieldKeys.RamMb));
        Assert.Equal("Intel i5", m.Get(FieldKeys.Cpu));
    }

    [Fact]
    public void Volatile_field_uses_freshest()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.IpAddress, "10.0.0.1", Now.AddHours(-10)))),
            new(Rec(SourceKind.CrowdStrike, "c", b => b.F(FieldKeys.IpAddress, "10.0.0.2", Now.AddMinutes(-5)))),
        ], Now);
        Assert.Equal("10.0.0.2", m.Get(FieldKeys.IpAddress));
    }

    [Theory]
    [InlineData("10.0.26100.2605", "26100.2605", "26100.2605")] // Intune last, then the agent
    [InlineData("26100.2605", "10.0.26100.2605", "26100.2605")]
    [InlineData("10.0 (26100)", "26100.2605", "26100.2605")]    // the same build without its patch level
    [InlineData("26100", "26100.2605", "26100.2605")]
    [InlineData("26200", "26100.2605", "26200")]                 // another build: the newest one counts
    [InlineData("10.0.26100.3000", "26100.2605", "26100.3000")]
    [InlineData("26100.2605", "26100.3000", "26100.2605")]       // two patch levels: the newest report counts
    [InlineData("24.04", "22.04", "24.04")]
    public void Windows_version_does_not_change_with_who_reported_last(string newest, string older, string expected)
    {
        foreach (var key in new[] { FieldKeys.OsVersion, FieldKeys.OsBuild })
        {
            var m = Merger.Merge([
                new(Rec(SourceKind.PushAgent, "p", b => b.F(key, older, Now.AddHours(-10)))),
                new(Rec(SourceKind.Intune, "i", b => b.F(key, newest, Now.AddMinutes(-5)))),
            ], Now);
            Assert.Equal(expected, m.Get(key));
        }
    }

    [Fact]
    public void A_patch_level_from_a_stale_source_does_not_count()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "p", b => b.F(FieldKeys.OsBuild, "26100.1742").Seen(Now.AddDays(-30)))),
            new(Rec(SourceKind.CrowdStrike, "c", b => b.F(FieldKeys.OsBuild, "26100"))),
        ], Now);
        Assert.Equal("26100", m.Get(FieldKeys.OsBuild));
    }

    [Fact]
    public void Superseded_weak_and_unstable_records_do_not_master()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.PushAgent, "old", b => b.F(FieldKeys.Model, "Old")), IsSuperseded: true),
            new(Rec(SourceKind.ActiveDirectory, "ad", b => b.F(FieldKeys.Model, "Weak")), IsWeakLink: true),
            new(Rec(SourceKind.CrowdStrike, "clone", b => b.F(FieldKeys.Model, "Clone")), IsIdentityUnstable: true),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Model, "Good"))),
        ], Now);
        Assert.Equal("Good", m.Get(FieldKeys.Model));
    }

    [Fact]
    public void A_record_linked_by_name_fills_only_fields_no_other_source_has()
    {
        var m = Merger.Merge([
            new(Rec(SourceKind.ActiveDirectory, "ad", b => b.F(FieldKeys.Model, "AD model").F(FieldKeys.OuPath, "Clients/Notebooks").F(FieldKeys.Hostname, "nb-1.corp")), IsWeakLink: true),
            new(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Model, "Good"))),
        ], Now);

        Assert.Equal("Good", m.Get(FieldKeys.Model));
        var ou = m.Fields[FieldKeys.OuPath];
        Assert.Equal(("Clients/Notebooks", SourceKind.ActiveDirectory, true), (ou.Value, ou.Source, ou.ByName));
        Assert.False(m.Fields[FieldKeys.Model].ByName);
        Assert.Null(m.Get(FieldKeys.Hostname));
    }

    [Fact]
    public void Splashtop_follows_the_order_but_an_old_inventory_does_not_beat_a_current_value()
    {
        var policy = new MergePolicy { Fields = new Dictionary<string, FieldPolicy> { [FieldKeys.Model] = new([SourceKind.Splashtop, SourceKind.Intune]) } };
        MergedDevice Merge(MergePolicy p, int inventoryAge) => new FieldMerger(p).Merge([
            new(Rec(SourceKind.Splashtop, "st", b => b.Seen(Now)) with
            {
                Fields = new Dictionary<string, FieldValue> { [FieldKeys.Model] = new("Splashtop", Now.AddDays(-inventoryAge)), [FieldKeys.Cpu] = new("CPU", Now.AddDays(-inventoryAge)) },
            }),
            new(Rec(SourceKind.Intune, "i", b => b.Seen(Now.AddDays(-2)).F(FieldKeys.Model, "Intune"))),
        ], Now);

        Assert.Equal("Splashtop", Merge(policy, 5).Get(FieldKeys.Model));
        Assert.Equal("Intune", Merge(policy, 270).Get(FieldKeys.Model));
        Assert.Equal("Intune", Merge(new MergePolicy(), 5).Get(FieldKeys.Model)); // last in the default order
        Assert.Equal("CPU", Merge(policy, 270).Get(FieldKeys.Cpu)); // nobody else has it
        Assert.Equal(Now, Merge(policy, 270).LastSeen); // online in Splashtop counts
    }
}

public class HostnameSuffixTests
{
    [Theory]
    [InlineData("1045.ext.net", ".ext.net", "1045")]
    [InlineData("NB-7.EXT.NET.", "ext.net", "NB-7")]
    [InlineData("nb-7.corp.example.com", ".ext.net", "nb-7.corp.example.com")]
    [InlineData("nb-7.corp.example.com", "*", "nb-7")]
    [InlineData("10.1.2.3", "*", "10.1.2.3")]
    [InlineData("ext.net", ".ext.net", "ext.net")]
    public void Suffixes_are_removed(string hostname, string suffix, string expected) =>
        Assert.Equal(expected, new MergePolicy { HostnameSuffixes = [suffix] }.ShapeHostname(hostname));

    /// <summary>The order of the list does not matter: each case holds for the list as it is and turned around.</summary>
    [Theory]
    [InlineData("nb-7.lab.ext.net", "nb-7", "ext.net", "lab.ext.net")]
    [InlineData("nb-7.ext.net", "nb-7", "ext.net", "lab.ext.net")]
    [InlineData("lab.ext.net", "lab", "ext.net", "lab.ext.net")] // a machine with the name of the subdomain
    [InlineData("nb-7.mylab.ext.net", "nb-7.mylab", ".ext.net", ".lab.ext.net")] // whole labels only
    [InlineData("nb-7.a.lab.ext.net", "nb-7", ".ext.net", "*", ".lab.ext.net")]
    [InlineData("nb-7.example.com", "nb-7.example.com", "ext.net", " ", ".")]
    public void The_longest_suffix_is_removed_whatever_the_order(string hostname, string expected, params string[] suffixes)
    {
        Assert.Equal(expected, new MergePolicy { HostnameSuffixes = suffixes }.ShapeHostname(hostname));
        Assert.Equal(expected, new MergePolicy { HostnameSuffixes = suffixes.Reverse().ToArray() }.ShapeHostname(hostname));
    }

    [Fact]
    public void The_merged_hostname_has_no_suffix_and_says_why()
    {
        var merger = new FieldMerger(new MergePolicy { HostnameSuffixes = [".ext.net"] });
        var m = merger.Merge([new(Rec(SourceKind.ActiveDirectory, "a", b => b.F(FieldKeys.Hostname, "1045.ext.net")))], Now);
        Assert.Equal("1045", m.Get(FieldKeys.Hostname));
        Assert.Contains("DNS suffix removed", m.Fields[FieldKeys.Hostname].Reason);
    }
}

public class SoftwareTests
{
    private static readonly SoftwareRules Rules = new();

    [Theory]
    [InlineData("Mozilla Firefox (x64 de)", "Mozilla Firefox")]
    [InlineData("Mozilla Firefox 115.5.0 ESR (x64 de)", "Mozilla Firefox")]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip")]
    [InlineData("Microsoft 365 Apps for enterprise - de-de", "Microsoft 365 Apps for enterprise")]
    [InlineData("7-Zip 23.01 (x64 edition)", "7-Zip")]
    [InlineData("DBeaver 25.0.5 (current user)", "DBeaver")]
    [InlineData("Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)", "Apache Directory Studio")]
    [InlineData("Apache Directory Studio - (remove only)", "Apache Directory Studio")]
    [InlineData("Bruno 1.20.4 (all users)", "Bruno")]
    [InlineData("Python 3.12.1 (64-bit)", "Python")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++")]
    [InlineData("Git version 2.45.1", "Git version")]
    [InlineData("Microsoft 365", "Microsoft 365")]
    [InlineData("Java(TM) SE Development Kit 21.0.2 (64-bit)", "Java(TM) SE Development Kit")]
    [InlineData("VLC media player", "VLC media player")]
    [InlineData("Zoom VDI Plugin Management(64bit)", "Zoom VDI Plugin Management")]
    [InlineData("Contoso Viewer 64 Bit", "Contoso Viewer")]
    public void Names_are_cleaned(string raw, string expected) => Assert.Equal(expected, SoftwareNormalizer.CleanName(raw));

    /// <summary>A no-break space, a narrow one, a tab, two spaces, and characters nobody sees: a zero width space, a soft hyphen, a byte order mark.</summary>
    [Theory]
    [InlineData("Contoso SQL Server 2025\u00a0LocalDB")]
    [InlineData("Contoso\u202fSQL Server\u20072025 LocalDB")]
    [InlineData("Contoso SQL\tServer  2025 LocalDB \u00a0")]
    [InlineData("\ufeffContoso SQL Ser\u00adver 2025 Local\u200bDB")]
    public void A_name_that_only_looks_the_same_is_the_same_product(string raw)
    {
        const string plain = "Contoso SQL Server 2025 LocalDB";
        Assert.Equal((plain, plain), (SoftwareNormalizer.CleanName(raw), SoftwareNormalizer.Product(new SoftwareItem(raw, "17.0", "Contoso"), Rules).DisplayName));
        // As a source reports it, and as the catalog of an earlier version may hold it.
        Assert.Equal(SoftwareNormalizer.Product(new SoftwareItem(plain, "17.0", "Contoso"), Rules), SoftwareNormalizer.Product(new SoftwareItem(raw, "17.0", "Contoso"), Rules));
        Assert.Equal(SoftwareNormalizer.NameKey("Contoso", plain), SoftwareNormalizer.NameKey("Contoso", raw));
        Assert.True(SoftwareNormalizer.Titles.Equals(plain, raw));
    }

    [Fact]
    public void Rules_for_names_publishers_and_exclusions_find_a_name_with_other_spaces()
    {
        var rules = Rules with
        {
            Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Contoso Reader DC"] = "Contoso Reader", ["Contoso  Writer"] = "Writer" },
            PublisherAliases = new Dictionary<string, string> { ["Contoso Holding"] = "Contoso", ["Two  Spaces"] = "Spaces" },
            Exclusions = [new("^Contoso Helper$"), new("^Two  spaces$")],
        };
        Assert.Equal(new ProductKey("name:contoso|reader", "Contoso Reader", "Contoso"), SoftwareNormalizer.Product(new SoftwareItem("Contoso Reader\u00a0DC", "1", "Contoso\u00a0Holding AG"), rules));
        Assert.True(SoftwareNormalizer.IsExcluded(new SoftwareItem("Contoso\u00a0Helper", "1"), rules));
        // A rule written with two spaces, as the source reports the name, still counts.
        Assert.Equal("Writer", SoftwareNormalizer.Product(new SoftwareItem("Contoso  Writer", "1"), rules).DisplayName);
        Assert.True(SoftwareNormalizer.IsExcluded(new SoftwareItem("Two  spaces", "1"), rules));
        Assert.Equal("Spaces", SoftwareNormalizer.CanonicalPublisher("Two  Spaces Ltd", rules));
        Assert.Equal(("Contoso Energy AG", "contoso energy"), (SoftwareNormalizer.CanonicalPublisher("Contoso\u00a0Energy\u200b  AG", Rules), SoftwareNormalizer.PublisherKey("Contoso\u00a0Energy\u200b AG")));
        Assert.Equal("2.1", SoftwareNormalizer.VersionFromName("Contoso Tool\u00a02.1\u200b"));
    }

    [Theory]
    [InlineData("Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)", "2.0.0.v20210717-M17")]
    [InlineData("DBeaver 25.0.5 (current user)", "25.0.5")]
    [InlineData("Apache Directory Studio - (remove only)", null)]
    [InlineData("Microsoft 365", null)]
    public void A_version_is_read_from_the_name(string raw, string? expected) => Assert.Equal(expected, SoftwareNormalizer.VersionFromName(raw));

    [Fact]
    public void An_entry_without_a_version_takes_the_one_in_its_name()
    {
        var installs = EffectiveSoftwareCalculator.Calculate(
            [new SoftwareInput(SourceKind.PushAgent, Now, new SoftwareReport([new SoftwareItem("Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)", null)], true))], Rules);
        Assert.Equal("2.0.0", Assert.Single(installs).Version);
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135")]
    [InlineData("Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135")]
    // As Falcon names them.
    [InlineData("Visual c++")]
    [InlineData("Vbscript")]
    [InlineData(".Net Framework")]
    [InlineData("ASP.NET Core Runtime")]
    [InlineData("Realtek Audio Driver")]
    [InlineData("Microsoft.WindowsCalculator")]
    [InlineData("Microsoft.HEVCVideoExtension")]
    [InlineData("Microsoft.549981C3F5F10")]
    [InlineData("MicrosoftWindows.Client.WebExperience")]
    [InlineData("Zoom Installer")]
    [InlineData("libssl3")]
    [InlineData("libssl3:amd64")]
    [InlineData("libreoffice-calc")]
    [InlineData("zlib1g")]
    [InlineData("zlib1g-dev")]
    [InlineData("zlib1g:amd64")]
    [InlineData("zip")]
    [InlineData("zerofree")]
    [InlineData("python3-yaml")]
    [InlineData("perl-Carp")]
    [InlineData("linux-image-6.8.0-31-generic")]
    [InlineData("glibc-common")]
    public void Noise_is_excluded(string name) => Assert.True(SoftwareNormalizer.IsExcluded(new SoftwareItem(name, "1"), Rules));

    [Fact]
    public void A_store_package_is_excluded_by_its_family_name_too() =>
        Assert.True(SoftwareNormalizer.IsExcluded(new SoftwareItem("HEVC Video Extensions from Device Manufacturer", "2.1", PackageFamilyName: "Microsoft.HEVCVideoExtension_8wekyb3d8bbwe"), Rules));

    [Theory]
    [InlineData("Microsoft.PowerAutomateDesktop")]
    [InlineData("Microsoft.CompanyPortal")]
    public void Store_apps_people_use_are_kept(string name) => Assert.False(SoftwareNormalizer.IsExcluded(new SoftwareItem(name, "1"), Rules));

    [Theory]
    [InlineData("LibreOffice 24.8.3.2")]
    [InlineData("Visual Studio Tools For Applications")]
    [InlineData("Visual Studio Code")]
    [InlineData("Microsoft Visual C++ Build Tools")]
    [InlineData("VBScript Editor")]
    [InlineData(".NET Reflector")]
    [InlineData("LibreCAD")]
    [InlineData("Liberica JDK 21")]
    [InlineData("libreoffice-core")]
    [InlineData("libreoffice-core:amd64")]
    [InlineData("librecad")]
    [InlineData("ZIP Manager (zip, rar, 7z)")]
    [InlineData("7zip")]
    [InlineData("openssh-server")]
    [InlineData("openssl")]
    [InlineData("python3")]
    [InlineData("nginx-common")]
    [InlineData("Zoom Client")]
    [InlineData("Language: Deutsch (German)")]     // a language pack of Firefox
    public void Programs_that_only_look_like_noise_are_kept(string name) => Assert.False(SoftwareNormalizer.IsExcluded(new SoftwareItem(name, "1"), Rules));

    [Theory]
    [InlineData("Splashtop® Streamer", "Splashtop Streamer", true)]
    [InlineData("SplashtopR Streamer", "Splashtop® Streamer", true)]
    [InlineData("Intel(R) Graphics Command Center", "Intel® Graphics Command Center", true)]
    [InlineData("Splashtop® Streamer", "Splashtop® App", false)]
    [InlineData("WinRAR", "WinRA", false)]
    [InlineData("R", "", false)]
    [InlineData("RStudio", "Studio", false)]
    public void Trademark_signs_do_not_count_when_product_names_are_compared(string a, string b, bool same)
    {
        Assert.Equal(same, SoftwareNormalizer.Titles.Equals(a, b));
        // What is shown keeps the sign.
        Assert.Equal(a, SoftwareNormalizer.Product(new SoftwareItem(a, "1.0", "X"), new SoftwareRules()).DisplayName);
    }

    [Fact]
    public void A_product_one_source_lists_twice_has_the_higher_version_whatever_the_order()
    {
        SoftwareItem older = new("Splashtop® Streamer", "3.7.2.0", "Splashtop Inc."), newer = new("SplashtopR Streamer", "3.10.0.1", "Splashtop Inc.");
        foreach (var list in new[] { new[] { older, newer }, [newer, older] })
            Assert.Equal("3.10.0.1", Assert.Single(EffectiveSoftwareCalculator.Calculate([new(SourceKind.CrowdStrike, Now, new(list, true))], new SoftwareRules())).Version);
    }

    [Theory]
    [InlineData("TE-SYSTEMS", "TE-SYSTEMS GmbH")]
    [InlineData("Zed Industries", "Zed Industries, Inc.")]
    [InlineData("Zoom", "Zoom Video Communications, Inc.")]
    [InlineData("Zoom Communications, Inc.", "Zoom Video Communications, Inc.")]
    [InlineData("Contoso", "CONTOSO  GmbH & Co. KG")]
    [InlineData("Contoso", "Contoso Pty. Ltd.")]
    [InlineData("Contoso", "Contoso (Pty) Ltd")]
    [InlineData("Contoso", "Contoso S.r.l.")]
    // The short name as Falcon reports it, and the one of the uninstall entry.
    [InlineData("Wireshark", "The Wireshark developer community, https://www.wireshark.org")]
    [InlineData("Git", "The Git Development Community")]
    [InlineData("Notepad++", "Notepad++ Team")]
    [InlineData("Serif", "Serif (Europe) Ltd")]
    [InlineData("Contoso", "Contoso (United Kingdom) Ltd.")]
    [InlineData("AMD", "Advanced Micro Devices, Inc")]
    [InlineData("Python", "Python Software Foundation")]
    [InlineData("PostgreSQL", "PostgreSQL Global Development Group")]
    [InlineData("Cisco", "Cisco Systems, Inc.")]
    [InlineData("HP", "HP Development Company, L.P.")]
    [InlineData("Contoso", "Contoso Software")]
    [InlineData("Contoso", "Contoso and/or its affiliates")]
    [InlineData("Contoso", "Contoso (www.contoso.com)")]
    public void The_legal_form_and_the_kind_of_publisher_make_no_other_product(string a, string b) =>
        Assert.Equal(SoftwareNormalizer.Product(new SoftwareItem("Tool", "1", a), Rules).Key, SoftwareNormalizer.Product(new SoftwareItem("Tool", "1", b), Rules).Key);

    [Theory]
    [InlineData("0install-win", "Bastian Eicher")]
    [InlineData("Contoso", "Contoso Energy")]
    [InlineData("Contoso", "Software for Contoso")]
    [InlineData("AG", "GmbH")]
    // At least one word stays, and an address counts when there is nothing else.
    [InlineData("The Team", "The Foundation")]
    [InlineData("Software Team", "Systems Team")]
    [InlineData("https://www.contoso.com", "https://www.fabrikam.com")]
    [InlineData("Contoso", null)]
    public void Other_publishers_stay_other_products(string? a, string? b) =>
        Assert.NotEqual(SoftwareNormalizer.Product(new SoftwareItem("Tool", "1", a), Rules).Key, SoftwareNormalizer.Product(new SoftwareItem("Tool", "1", b), Rules).Key);

    [Theory]
    [InlineData("Horizon Client", "VMware", "VMware Horizon Client", "VMware, Inc.", true)]
    [InlineData("Edge", "Microsoft", "Microsoft Edge", "Microsoft Corporation", true)]
    [InlineData("Streamer", "Splashtop", "Splashtop® Streamer", "Splashtop Inc.", true)]
    [InlineData("Command | Update", "Dell", "Dell Command | Update", "Dell Inc.", true)]
    // Another program, another publisher, a word that only begins like the publisher, and a name that is the publisher's.
    [InlineData("Horizon Client", "VMware", "VMware Horizon Agent", "VMware, Inc.", false)]
    [InlineData("Horizon Client", "VMware", "Omnissa Horizon Client", "Omnissa, LLC", false)]
    [InlineData("Horizon Client", "Omnissa", "VMware Horizon Client", "VMware, Inc.", false)]
    [InlineData("Horizon Client", "VMware", "VMware Horizon Client", "Omnissa, LLC", false)]
    [InlineData("Works", "Zoom", "ZoomWorks", "Zoom", false)]
    [InlineData("Zoom", "Zoom", "Zoom Workplace", "Zoom", false)]
    [InlineData("7-Zip", "7-Zip", "7-Zip", "Igor Pavlov", true)]
    public void The_publisher_in_front_of_the_product_name_does_not_count(string a, string publisherA, string b, string publisherB, bool same)
    {
        var (x, y) = (SoftwareNormalizer.Product(new SoftwareItem(a, "1", publisherA), Rules), SoftwareNormalizer.Product(new SoftwareItem(b, "1", publisherB), Rules));
        Assert.Equal(same, x.Key == y.Key);
        // What is shown stays as reported.
        Assert.Equal((a, b), (x.DisplayName, y.DisplayName));
    }

    [Fact]
    public void The_agents_version_counts_for_a_product_Falcon_names_without_its_publisher()
    {
        SoftwareItem agent = new("VMware Horizon Client", "8.13.0", "VMware, Inc.", UpgradeCode: "{11111111-2222-3333-4444-555555555555}");
        // Falcon still has the version from before the update; one source knows no publisher.
        var installs = EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.PushAgent, Now.AddHours(-1), new([agent], true)),
            new(SourceKind.CrowdStrike, Now, new([new("Horizon Client", "8.12.0", "VMware")], true)),
            new(SourceKind.Intune, Now, new([new("VMware Horizon Client", "8.11.0")], true)),
        ], Rules);
        Assert.Equal("8.13.0", Assert.Single(installs).Version);

        // The other way round: the agent reports the short name, and the long one without a publisher is the same product.
        installs = EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.PushAgent, Now.AddHours(-1), new([agent with { Name = "Horizon Client" }], true)),
            new(SourceKind.Intune, Now, new([new("VMware Horizon Client", "8.11.0")], true)),
        ], Rules);
        Assert.Equal("8.13.0", Assert.Single(installs).Version);

        // "Client" without a publisher may be anything.
        installs = EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.PushAgent, Now.AddHours(-1), new([new("Contoso Client", "2.0", "Contoso")], true)),
            new(SourceKind.Intune, Now, new([new("Client", "1.0")], true)),
        ], Rules);
        Assert.Equal(2, installs.Count);
    }

    [Theory]
    [InlineData("TE-SYSTEMS", "TE-SYSTEMS GmbH")]
    [InlineData("Wireshark", "The Wireshark developer community, https://www.wireshark.org")]
    public void Two_sources_that_spell_the_publisher_differently_report_one_installation(string falcon, string agent)
    {
        var install = Assert.Single(EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.CrowdStrike, Now.AddHours(-2), new([new("XCAPI", "3.6.0", falcon)], true)),
            new(SourceKind.PushAgent, Now, new([new("XCAPI", "3.6.1", agent)], true)),
        ], Rules));
        Assert.Equal("3.6.1", install.Version);
        // Shown and written to TOPdesk as reported.
        Assert.Equal(agent, install.Product.Publisher);
    }

    [Theory]
    [InlineData("Mark Brown <broonie@debian.org>", "Debian")]
    [InlineData("Debian OpenSSL Team <pkg-openssl-devel@alioth-lists.debian.net>", "Debian")]
    [InlineData("Ubuntu Developers <ubuntu-devel-discuss@lists.ubuntu.com>", "Ubuntu")]
    [InlineData("Docker <support@docker.com>", "Docker")]
    [InlineData("Contoso, Inc.<packages@contoso.com>", "Contoso, Inc.")]
    [InlineData("Microsoft Corporation <packages@microsoft.com>", "Microsoft")]
    [InlineData("someone@example.com", null)]
    [InlineData("@stake", "@stake")]
    public void The_address_of_a_package_maintainer_is_never_kept(string raw, string? expected) =>
        Assert.Equal(expected, SoftwareNormalizer.CanonicalPublisher(raw, Rules));

    [Fact]
    public void Titles_of_an_excluded_publisher_are_left_out()
    {
        var rules = Rules with { PublisherExclusions = [new System.Text.RegularExpressions.Regex("^Contoso$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)] };
        Assert.True(SoftwareNormalizer.IsExcluded(new SoftwareItem("Contoso Tool", "1", "CN=Contoso, O=Contoso, C=CH"), rules));
        Assert.False(SoftwareNormalizer.IsExcluded(new SoftwareItem("Other Tool", "1", "Fabrikam"), rules));
    }

    [Theory]
    [InlineData("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", "Microsoft")]
    [InlineData("CN=Bruno Software Inc, O=Bruno Software Inc, C=US", "Bruno Software Inc")]
    [InlineData("CN=4975D7F1-2C5C-4A8C-9F7D-1F5E2C3B0A11", "4975D7F1-2C5C-4A8C-9F7D-1F5E2C3B0A11")]
    [InlineData("Axis Communications AB", "Axis Communications AB")]
    public void Store_publishers_are_read_from_the_certificate_subject(string raw, string expected) =>
        Assert.Equal(expected, SoftwareNormalizer.CanonicalPublisher(raw, Rules));

    [Fact]
    public void Freshest_version_per_product_wins_no_duplicates()
    {
        var installs = EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.Intune, Now.AddDays(-6), new([new("Google Chrome", "131.0.6778.70", "Google LLC")], true)),
            new(SourceKind.PushAgent, Now.AddHours(-1), new([new("Google Chrome", "131.0.6778.86", "Google LLC")], true)),
        ], Rules);
        var chrome = Assert.Single(installs);
        Assert.Equal("131.0.6778.86", chrome.Version);
    }

    /// <summary>What counts when the agent reported at <c>Now</c> and Falcon, which saw the device 20 minutes later, still has an old list.</summary>
    private static List<string> WithLaterFalcon(SoftwareItem[] agent, SoftwareItem[] falcon, TimeSpan? later = null) => EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.PushAgent, Now, new(agent, true)),
            new(SourceKind.CrowdStrike, Now + (later ?? TimeSpan.FromMinutes(20)), new(falcon, true)),
        ], Rules).Select(i => $"{i.Product.DisplayName} {i.Version} {i.Source}").ToList();

    [Fact]
    public void The_version_of_the_agent_counts_although_another_source_saw_the_device_later()
    {
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([new("Contoso Reader", "2.0", "Contoso")], [new("Contoso Reader", "1.0", "Contoso")]));
        // Falcon does not know the MSI upgrade code the agent sends, and may leave out the publisher.
        SoftwareItem msi = new("Contoso Reader", "2.0", "Contoso Ltd.", UpgradeCode: "{23170F69-40C1-2702-0000-000004000000}");
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([msi], [new("Contoso Reader", "1.0", "Contoso")]));
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([msi], [new("Contoso Reader", "1.0", null)]));
        // Another publisher is another product, and what only Falcon knows stays.
        Assert.Equal(["Contoso Reader 2.0 PushAgent", "Contoso Reader 1.0 CrowdStrike"], WithLaterFalcon([msi], [new("Contoso Reader", "1.0", "Fabrikam")]));
        Assert.Equal(["Contoso Reader 2.0 PushAgent", "Fabrikam Editor 5.0 CrowdStrike"], WithLaterFalcon([msi], [new("Fabrikam Editor", "5.0", "Fabrikam")]));
    }

    [Fact]
    public void The_agent_decides_only_the_version_and_only_while_it_reports()
    {
        SoftwareItem[] agent = [new("Contoso Reader", "2.0", "Contoso")];
        // Both have the same version: the agent is named, whoever reported last.
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon(agent, [new("Contoso Reader", "2.0", "Contoso")]));
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon(agent, [new("Contoso Reader", "2.0", "Contoso")], TimeSpan.FromHours(-3)));
        // An agent that is more than two days behind has stopped reporting.
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon(agent, [new("Contoso Reader", "3.0", "Contoso")], TimeSpan.FromDays(2)));
        Assert.Equal(["Contoso Reader 3.0 CrowdStrike"], WithLaterFalcon(agent, [new("Contoso Reader", "3.0", "Contoso")], TimeSpan.FromDays(2.1)));
        SoftwareItem msi = new("Contoso Reader", "2.0", "Contoso", UpgradeCode: "{23170F69-40C1-2702-0000-000004000000}");
        Assert.Equal(["Contoso Reader 3.0 CrowdStrike"], WithLaterFalcon([msi], [new("Contoso Reader", "3.0", "Contoso")], TimeSpan.FromDays(3)));
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([msi], [], TimeSpan.FromDays(3)));
        // Nor can it decide a version it does not know.
        Assert.Equal(["Contoso Reader 1.0 CrowdStrike"], WithLaterFalcon([new("Contoso Reader", null, "Contoso")], [new("Contoso Reader", "1.0", "Contoso")]));
    }

    [Theory]
    [InlineData("Contoplan 2025", "2025.1.0", "Contoplan")]
    [InlineData("Anaconda3 2022.05 (Python 3.9.12 64-bit)", "2022.05", "Anaconda3")]
    [InlineData("Anaconda3 2024.10-1 (Python 3.12.7 64-bit)", "2024.10-1", "Anaconda3")]
    [InlineData("AutoCAD 2025", "25.0.58", "AutoCAD 2025")]     // the version does not say the year
    [InlineData("Allplan 2025", "25.0", "Allplan 2025")]               // the year in two digits does not count
    [InlineData("Contoplan 2025", "2024.2", "Contoplan 2025")]
    [InlineData("Contoplan 2025", null, "Contoplan 2025")]
    [InlineData("Affinity Photo 2", "2.6.5", "Affinity Photo 2")]     // another program than Affinity Photo
    [InlineData("2025", "2025.1", "2025")]
    public void A_year_the_version_starts_with_is_no_part_of_the_name(string name, string? version, string expected) =>
        Assert.Equal(expected, SoftwareNormalizer.Product(new SoftwareItem(name, version, "Contoso"), Rules).DisplayName);

    [Fact]
    public void Two_years_of_a_program_on_one_machine_are_two_versions_of_it()
    {
        SoftwareItem[] both = [new("Contoplan 2024", "2024.0.3", "CONTOPLAN GmbH"), new("Contoplan 2025", "2025.1.0", "CONTOPLAN GmbH")];
        Assert.Equal(["Contoplan 2024.0.3 PushAgent", "Contoplan 2025.1.0 PushAgent"], WithLaterFalcon(both, []).Order());
        // Falcon leaves the year out and lists one of them: the same installation.
        var installs = WithLaterFalcon(both, [new("Contoplan", "2025.1.0", "Contoplan GmbH")]);
        Assert.Equal(["Contoplan 2024.0.3", "Contoplan 2025.1.0"], installs.Select(i => string.Join(' ', i.Split(' ')[..2])).Distinct().Order());
        // A name given on the Software catalog page is taken as it is.
        var rules = Rules with { Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Contoplan 2024"] = "Contoplan Classic 2024" } };
        Assert.Equal("Contoplan Classic 2024", SoftwareNormalizer.Product(both[0], rules).DisplayName);
    }

    [Theory]
    [InlineData("5.0.1.0", "5.0.1")]
    [InlineData("23.01.00.0", "23.01")]
    [InlineData("8.0.0.0", "8")]
    [InlineData("0.0", "0")]
    [InlineData("3.10", "3.10")]     // not 3.1
    [InlineData("10", "10")]
    [InlineData("1.0.10.0", "1.0.10")]
    [InlineData("unknown", "unknown")]
    public void Zeros_at_the_end_do_not_make_another_version(string version, string key) => Assert.Equal(key, SoftwareNormalizer.VersionKey(version));

    [Fact]
    public void A_version_with_more_zeros_at_the_end_is_the_same_for_all_sources()
    {
        // The installer says 5.0.1, the MSI that CrowdStrike and Intune list 5.0.1.0.
        EffectiveInstall Calculate(string agent, string other, TimeSpan later) => Assert.Single(EffectiveSoftwareCalculator.Calculate([
            new(SourceKind.PushAgent, Now, new([new("Contoso Capture", agent, "Contoso")], true)),
            new(SourceKind.Intune, Now + later, new([new("Contoso Capture", other, "Contoso") { InstalledOn = new DateOnly(2026, 11, 5) }], true)),
        ], Rules));
        foreach (var later in new[] { TimeSpan.FromMinutes(20), TimeSpan.FromHours(-3) })
        {
            // Spelled as the source that is named spells it, whoever reported last.
            var install = Calculate("5.0.1", "5.0.1.0", later);
            Assert.Equal(("5.0.1", SourceKind.PushAgent), (install.Version, install.Source));
            Assert.Equal([SourceKind.PushAgent, SourceKind.Intune], install.Sources);
            Assert.Equal(new DateOnly(2026, 11, 5), install.InstalledOn);
            Assert.Equal("5.0.1.0", Calculate("5.0.1.0", "5.0.1", later).Version);
        }
        // Another version stays another one.
        Assert.Equal([SourceKind.PushAgent], Calculate("5.0.1", "5.0.10", TimeSpan.FromMinutes(20)).Sources);
        // One source lists both: the shorter spelling.
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([new("Contoso Reader", "2.0.0.0", "Contoso"), new("Contoso Reader", "2.0", "Contoso")], []));
    }

    [Fact]
    public void The_source_that_is_named_does_not_depend_on_the_order_and_the_others_are_kept()
    {
        SourceKind[] order = [SourceKind.PushAgent, SourceKind.CrowdStrike, SourceKind.SentinelOne, SourceKind.Intune];
        Assert.Equal(order, EffectiveSoftwareCalculator.InOrder([.. order.Reverse(), SourceKind.Intune]));
        SoftwareReport list = new([new("Contoso Reader", "2.0", "Contoso")], true), older = new([new("Contoso Reader", "1.0", "Contoso")], true);
        for (var last = 0; last < order.Length; last++)
        {
            var install = Assert.Single(EffectiveSoftwareCalculator.Calculate(order.Reverse().Select((s, i) => new SoftwareInput(s, Now.AddMinutes(i == last ? 30 : i), list)), Rules));
            Assert.Equal((SourceKind.PushAgent, Now.AddMinutes(30)), (install.Source, install.LastSeen));
            Assert.Equal(order, install.Sources);
        }
        // One that lists another version does not list this one.
        Assert.Equal([SourceKind.PushAgent, SourceKind.Intune], Assert.Single(EffectiveSoftwareCalculator.Calculate([new(SourceKind.Intune, Now, list), new(SourceKind.CrowdStrike, Now, older), new(SourceKind.PushAgent, Now, list)], Rules)).Sources);
    }

    [Fact]
    public void Versions_the_agent_finds_side_by_side_all_stay()
    {
        SoftwareItem[] agent =
        [
            new("Contoso SDK", "8.0.1", "Contoso", UpgradeCode: "{00000000-0000-0000-0000-000000000008}"),
            new("Contoso SDK", "9.0.1", "Contoso", UpgradeCode: "{00000000-0000-0000-0000-000000000009}"),
        ];
        var versions = (SoftwareItem[] falcon) => WithLaterFalcon(agent, falcon).Select(i => i.Split(' ')[2]).Distinct().Order().ToList();
        Assert.Equal(["8.0.1", "9.0.1"], versions([new("Contoso SDK", "7.0.1", "Contoso")]));
        Assert.Equal(["8.0.1", "9.0.1"], versions([new("Contoso SDK", "8.0.1", "Contoso")]));
        // The same product listed twice counts once, with the higher version, and Falcon does not bring the lower one back.
        Assert.Equal(["Contoso Reader 2.0 PushAgent"], WithLaterFalcon([new("Contoso Reader", "1.0", "Contoso"), new("Contoso Reader", "2.0", "Contoso")], [new("Contoso Reader", "1.0", "Contoso")]));
    }

    [Fact]
    public void Granularity_major_minor()
    {
        Assert.Equal("131.0", SoftwareNormalizer.NormalizeVersion("131.0.6778.86", VersionGranularity.MajorMinor));
        Assert.Equal("8", SoftwareNormalizer.NormalizeVersion("8.0.4310.11", VersionGranularity.Major));
    }

    [Fact]
    public void The_default_version_detail_counts_for_products_without_their_own()
    {
        var rules = Rules with
        {
            DefaultGranularity = VersionGranularity.Major,
            Granularity = new Dictionary<string, VersionGranularity>(StringComparer.OrdinalIgnoreCase) { ["7-Zip"] = VersionGranularity.Full },
        };
        var installs = EffectiveSoftwareCalculator.Calculate(
            [new(SourceKind.PushAgent, Now, new([new("7-Zip", "24.08", "Igor Pavlov"), new("Google Chrome", "131.0.6778.86", "Google LLC")], true))], rules);
        Assert.Equal(["24.08", "131"], installs.Select(i => i.Version));
    }

    [Theory]
    [InlineData("5:29.10.2-1~ubuntu.24.04~noble", VersionGranularity.Full, "29.10.2")]
    [InlineData("5:29.10.2-1~ubuntu.24.04~noble", VersionGranularity.Major, "29")]
    [InlineData("1:9.6p1-3ubuntu13.5", VersionGranularity.Full, "9.6")]
    [InlineData("5.8.1-1~ubuntu.24.04~noble", VersionGranularity.Full, "5.8.1")]
    public void Epoch_of_a_linux_package_is_not_its_version(string raw, VersionGranularity g, string expected) =>
        Assert.Equal(expected, SoftwareNormalizer.NormalizeVersion(raw, g));

    [Fact]
    public void Grid_contains_only_active_not_ignored_devices()
    {
        var ff = new EffectiveInstall(new ProductKey("name:mozilla|mozilla firefox", "Mozilla Firefox", "Mozilla"), "133.0.3", SourceKind.PushAgent, Now);
        var grids = SoftwareGridBuilder.Build([
            new(Guid.NewGuid(), "NB-1", "nb-1", true, false, [ff]),
            new(Guid.NewGuid(), "NB-2", "nb-2", false, false, [ff]),
            new(Guid.NewGuid(), "NB-3", "nb-3", true, true, [ff]),
        ]);
        var rows = Assert.Single(grids).Value;
        Assert.Equal("NB-1", Assert.Single(rows).TopdeskAssetName);
    }
}

public class ClassificationTests
{
    [Fact]
    public void VCenter_host_is_bare_metal_hypervisor()
    {
        var c = DeviceClassifier.Classify(Rec(SourceKind.VCenter, "host-12", b => b.F(FieldKeys.OsName, "VMware ESXi 8.0.3")));
        Assert.Equal((DeviceType.Server, ServerType.BareMetal, ServerRole.Hypervisor), (c.Type, c.ServerType, c.ServerRole));
    }

    [Fact]
    public void VCenter_vm_is_virtual_os_server()
    {
        var c = DeviceClassifier.Classify(Rec(SourceKind.VCenter, "uuid", b => b.Parent("host-12").F(FieldKeys.OsName, "Microsoft Windows Server 2022")));
        Assert.Equal((DeviceType.Server, ServerType.Virtual, ServerRole.Os), (c.Type, c.ServerType, c.ServerRole));
    }

    [Theory]
    [InlineData("Microsoft Windows 11 (64-bit)", DeviceType.Computer)]
    [InlineData("WINDOWS_9_64", DeviceType.Computer)] // Windows 10 without VMware Tools
    [InlineData("WINDOWS_2019SRV_64", DeviceType.Server)]
    [InlineData("Ubuntu Linux (64-bit)", DeviceType.Server)]
    [InlineData(null, DeviceType.Server)]
    public void VCenter_vm_with_a_windows_for_workstations_is_a_computer(string? os, DeviceType expected)
    {
        var record = Rec(SourceKind.VCenter, "uuid", b => { b.Parent("host-12").F(FieldKeys.IsVirtual, "true"); if (os is not null) b.F(FieldKeys.OsName, os); });
        Assert.Equal(expected, DeviceClassifier.Classify(record).Type);

        // The same once merged, also with the push agent's form factor.
        MergedField V(string value) => new(value, SourceKind.VCenter, "uuid", Now, "priority");
        var fields = new Dictionary<string, MergedField> { [FieldKeys.HypervisorHost] = V("esx-01"), [FieldKeys.IsVirtual] = V("true"), [FieldKeys.ChassisType] = V("virtual"), [FieldKeys.Manufacturer] = V("VMware, Inc.") };
        if (os is not null) fields[FieldKeys.OsName] = V(os);
        Assert.Equal(expected, DeviceClassifier.Classify(new MergedDevice(fields, Now)).Type);
    }

    [Fact]
    public void Notebook_is_computer()
    {
        var c = DeviceClassifier.Classify(Rec(SourceKind.PushAgent, "a", b => b.F(FieldKeys.OsName, "Windows 11 Enterprise").F(FieldKeys.ChassisType, "notebook")));
        Assert.Equal(DeviceType.Computer, c.Type);
    }

    [Fact]
    public void Iphone_is_phone() =>
        Assert.Equal(DeviceType.Phone, DeviceClassifier.Classify(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.OsName, "iOS 18.2"))).Type);

    [Theory]
    // As Intune reports them: "iOS" for an iPad too, and no device type.
    [InlineData("iOS", "iPad Air (5th generation)", null, DeviceType.Tablet)]
    [InlineData("iOS", "iPad13,16", null, DeviceType.Tablet)]
    [InlineData("iOS", "iPad", null, DeviceType.Tablet)]
    [InlineData("iOS", "iPhone 15", null, DeviceType.Phone)]
    [InlineData("iOS", null, null, DeviceType.Phone)]
    [InlineData("Android", "SM-X306B", null, DeviceType.Tablet)]
    [InlineData("Android", "SM-T636B", null, DeviceType.Tablet)]
    [InlineData("Android", "SM-P613", null, DeviceType.Tablet)]
    [InlineData("AndroidEnterprise", "samsung sm-x306b", null, DeviceType.Tablet)]
    [InlineData("Android", "Galaxy Tab Active5", null, DeviceType.Tablet)]
    [InlineData("Android", "SM-S921B", null, DeviceType.Phone)]
    [InlineData("Android", "SM-A556B", null, DeviceType.Phone)]
    [InlineData("Android", "SM-G556B", null, DeviceType.Phone)]
    [InlineData("Android", "Pixel 9", null, DeviceType.Phone)]
    [InlineData("Android", null, null, DeviceType.Phone)]
    // A source that names the type is believed before the model.
    [InlineData("Android", "Pixel 9", "tablet", DeviceType.Tablet)]
    [InlineData("Android", "SM-X306B", "phone", DeviceType.Phone)]
    [InlineData("iOS", "iPad Air (5th generation)", "iPad", DeviceType.Tablet)]
    // The model decides only between phone and tablet.
    [InlineData("Windows 11 Pro", "SM-X306B", null, DeviceType.Computer)]
    public void A_tablet_is_recognised_by_its_model(string os, string? model, string? deviceType, DeviceType expected)
    {
        Assert.Equal(expected, DeviceClassifier.Classify(Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.OsName, os).F(FieldKeys.Model, model).F(FieldKeys.DeviceType, deviceType))).Type);

        MergedField V(string value) => new(value, SourceKind.Intune, "i", Now, "priority");
        var fields = new Dictionary<string, MergedField> { [FieldKeys.OsName] = V(os) };
        if (model is not null) fields[FieldKeys.Model] = V(model);
        if (deviceType is not null) fields[FieldKeys.DeviceType] = V(deviceType);
        Assert.Equal(expected, DeviceClassifier.Classify(new MergedDevice(fields, Now)).Type);
    }
}

public class DiffAndDryRunTests
{
    private static MergedDevice Desired(string model) =>
        new(new Dictionary<string, MergedField> { [FieldKeys.Model] = new(model, SourceKind.PushAgent, "p", Now, "priority") }, Now);

    [Fact]
    public void Writes_only_changed_fields()
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook"), new Dictionary<string, string?> { ["f_model"] = "EliteBook" },
            new Dictionary<string, string?>(), [new FieldMapping(FieldKeys.Model, "f_model")]);
        Assert.True(cs.IsEmpty);
    }

    [Fact]
    public void One_value_can_go_into_two_TOPdesk_fields()
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook"), new Dictionary<string, string?> { ["f_model"] = "EliteBook" }, new Dictionary<string, string?>(),
            [new FieldMapping(FieldKeys.Model, "f_model"), new FieldMapping(FieldKeys.Model, "f_label")]);
        var change = Assert.Single(cs.Changes);
        Assert.Equal(("f_label", "EliteBook"), (change.TopdeskFieldId, change.NewValue));
    }

    [Fact]
    public void A_TOPdesk_field_mapped_twice_takes_the_first_value_only()
    {
        var desired = new MergedDevice(new Dictionary<string, MergedField>
        {
            [FieldKeys.OsVersion] = new("26200.9457", SourceKind.PushAgent, "p", Now, "priority"),
            ["custom_windows_release"] = new("25H2", SourceKind.PushAgent, "p", Now, "priority"),
        }, Now);
        var cs = TopdeskDiff.Compute(desired, new Dictionary<string, string?>(), new Dictionary<string, string?>(),
            [new FieldMapping(FieldKeys.OsVersion, "f_os"), new FieldMapping("custom_windows_release", "f_os")]);
        Assert.Equal("26200.9457", Assert.Single(cs.Changes).NewValue);
        Assert.Contains(cs.Skipped, s => s.StartsWith("custom_windows_release"));
    }

    [Fact]
    public void A_dropdown_value_is_written_as_the_option_with_that_name()
    {
        var options = new[] { ("opt-hp", "HP"), ("opt-dell", "Dell") };
        var mapping = new FieldMapping(FieldKeys.Model, "f_model").WithOptions(options);
        var cs = TopdeskDiff.Compute(Desired("hp"), new Dictionary<string, string?>(), new Dictionary<string, string?>(), [mapping]);
        Assert.Equal("opt-hp", Assert.Single(cs.Changes).NewValue);

        // TOPdesk already holds that option: nothing to write.
        Assert.True(TopdeskDiff.Compute(Desired("HP"), new Dictionary<string, string?> { ["f_model"] = "opt-hp" }, new Dictionary<string, string?>(), [mapping]).IsEmpty);

        // No option for the value: skipped instead of a write that TOPdesk refuses.
        var none = TopdeskDiff.Compute(Desired("Lenovo"), new Dictionary<string, string?>(), new Dictionary<string, string?>(), [mapping]);
        Assert.True(none.IsEmpty);
        Assert.Single(none.Skipped);

        // A translation on the mapping wins over the option names.
        var translated = new FieldMapping(FieldKeys.Model, "f_model", DropdownOptions: new Dictionary<string, string> { ["Hewlett-Packard"] = "opt-hp" }).WithOptions(options);
        Assert.Equal("opt-hp", Assert.Single(TopdeskDiff.Compute(Desired("Hewlett-Packard"), new Dictionary<string, string?>(), new Dictionary<string, string?>(), [translated]).Changes).NewValue);

        // A text field (no options, no translations) takes the value as it is.
        Assert.Equal("Lenovo", DropdownValue.Resolve("Lenovo", new FieldMapping(FieldKeys.Model, "f_model").WithOptions([]).DropdownOptions));
    }

    [Fact]
    public void Manual_change_in_topdesk_is_respected()
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook G10"),
            new Dictionary<string, string?> { ["f_model"] = "Edited by human" },
            new Dictionary<string, string?> { ["f_model"] = "EliteBook G9" },
            [new FieldMapping(FieldKeys.Model, "f_model")]);
        Assert.True(cs.IsEmpty);
        Assert.Single(cs.Conflicts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void A_field_cleared_in_topdesk_is_filled_again(string? cleared)
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook G10"),
            new Dictionary<string, string?> { ["f_model"] = cleared },
            new Dictionary<string, string?> { ["f_model"] = "EliteBook G9" },
            [new FieldMapping(FieldKeys.Model, "f_model")]);
        Assert.Equal("EliteBook G10", Assert.Single(cs.Changes).NewValue);
        Assert.Empty(cs.Conflicts);
    }

    [Fact]
    public void A_field_topdesk_did_not_return_is_not_taken_as_cleared()
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook G10"), new Dictionary<string, string?> { ["f_other"] = null },
            new Dictionary<string, string?> { ["f_model"] = "EliteBook G9" }, [new FieldMapping(FieldKeys.Model, "f_model")]);
        Assert.True(cs.IsEmpty);
        Assert.Single(cs.Conflicts);
    }

    [Fact]
    public void TopFeed_owned_field_overwrites()
    {
        var cs = TopdeskDiff.Compute(Desired("EliteBook G10"),
            new Dictionary<string, string?> { ["f_model"] = "Edited by human" },
            new Dictionary<string, string?> { ["f_model"] = "EliteBook G9" },
            [new FieldMapping(FieldKeys.Model, "f_model", FieldOwnership.TopFeedOwns)]);
        Assert.Single(cs.Changes);
    }

    [Fact]
    public void Dry_run_scopes()
    {
        Assert.True(new DryRunSettings().IsDry(WriteKind.Email)); // default: global dry run
        var s = new DryRunSettings { Global = false, Integrations = new HashSet<string> { "vcenter-1" }, Kinds = new HashSet<WriteKind> { WriteKind.Email } };
        Assert.True(s.IsDry(WriteKind.Email));
        Assert.True(s.IsDry(WriteKind.TopdeskFieldUpdate, ["vcenter-1"]));
        Assert.False(s.IsDry(WriteKind.TopdeskFieldUpdate, ["intune"]));
    }

    [Fact]
    public void Placement_is_debounced()
    {
        var p = new Placement("host-2", "cl-1", Now.AddHours(-2));
        Assert.Null(PlacementDebouncer.DesiredParent(p, "host-1", Now, TimeSpan.FromHours(24), RelationTarget.Host));
        Assert.Equal("host-2", PlacementDebouncer.DesiredParent(p with { Since = Now.AddDays(-2) }, "host-1", Now, TimeSpan.FromHours(24), RelationTarget.Host));
        Assert.Null(PlacementDebouncer.DesiredParent(p, "cl-1", Now, TimeSpan.FromHours(24), RelationTarget.Cluster));
    }
}

public class AlertTests
{
    private static readonly InactivitySettings S = new();

    [Fact]
    public void Silent_notebook_raises_inactive()
    {
        var a = AlertRules.Evaluate(new DeviceActivity { DeviceId = Guid.NewGuid(), Name = "NB-1", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-70),
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = Now.AddDays(-70) } }, Now, S).ToList();
        Assert.Contains(a, x => x.Type == AlertType.DeviceInactive);
    }

    [Fact]
    public void Dates_in_alerts_have_the_time_in_the_time_zone_of_the_pages()
    {
        var seen = Now.AddDays(-70);
        var a = AlertRules.Evaluate(new DeviceActivity { DeviceId = Guid.NewGuid(), Name = "NB-1", TopdeskStatus = "in use", LastStrongSeen = seen,
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = seen } }, Now, S).Single(x => x.Type == AlertType.DeviceInactive);
        Assert.Contains($"Last seen {seen.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.", a.Details);
    }

    [Fact]
    public void Device_in_stock_does_not_alert() =>
        Assert.Empty(AlertRules.Evaluate(new DeviceActivity { DeviceId = Guid.NewGuid(), Name = "NB-1", TopdeskStatus = "in stock", LastStrongSeen = Now.AddDays(-200) }, Now, S));

    [Fact]
    public void Ad_disabled_after_entra_migration_is_ignored()
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-1", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-1), ExpectedAdJoined = false,
            DisableSignals = [(SourceKind.ActiveDirectory, new DisableSignal("account disabled", Now.AddDays(-30)))],
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = Now.AddDays(-1) },
        }, Now, S);
        Assert.Empty(a);
    }

    [Fact]
    public void Ghost_device_in_splashtop()
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-OLD", TopdeskStatus = "archived",
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Splashtop] = Now.AddDays(-1) },
        }, Now, S).ToList();
        Assert.Contains(a, x => x.Type == AlertType.GhostDevice);
    }

    [Fact]
    public void Suppression_field_silences_alerts() =>
        Assert.Empty(AlertRules.Evaluate(new DeviceActivity { DeviceId = Guid.NewGuid(), Name = "NB-1", TopdeskStatus = "in use",
            LastStrongSeen = Now.AddDays(-100), SuppressAlertsUntil = DateOnly.FromDateTime(Now.UtcDateTime).AddDays(10) }, Now, S));

    [Fact]
    public void Windows_device_without_falcon_or_agent_raises_agent_gap()
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-2", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-1), IsWindows = true, KnownSince = Now.AddDays(-20),
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = Now.AddDays(-1), [SourceKind.CrowdStrike] = Now.AddDays(-12) },
        }, Now, S).ToList();
        Assert.Contains(a, x => x.Type == AlertType.AgentGap);
    }

    [Theory]
    [InlineData(SourceKind.CrowdStrike, false, false)] // Falcon reported yesterday
    [InlineData(SourceKind.PushAgent, false, false)]   // push agent reported yesterday
    [InlineData(null, true, false)]                     // mobile devices are excluded
    [InlineData(null, false, true)]                     // not Windows
    public void Agent_gap_exclusions(SourceKind? protectedBy, bool mobile, bool notWindows)
    {
        var seen = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = Now.AddDays(-1) };
        if (protectedBy is { } k) seen[k] = Now.AddDays(-1);
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-3", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-1), IsWindows = !notWindows, IsMobile = mobile,
            KnownSince = Now.AddDays(-30), LastSeenBySource = seen,
        }, Now, S);
        Assert.DoesNotContain(a, x => x.Type == AlertType.AgentGap);
    }

    [Fact]
    public void Windows_vm_seen_only_by_vcenter_raises_agent_gap()
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "SRV-1", TopdeskStatus = "in use", Type = DeviceType.Server, ServerType = ServerType.Virtual,
            LastStrongSeen = Now.AddDays(-1), IsWindows = true, KnownSince = Now.AddDays(-30), LinkedSources = new HashSet<SourceKind> { SourceKind.VCenter },
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.VCenter] = Now.AddDays(-1) },
        }, Now, S).ToList();
        var gap = Assert.Single(a);
        Assert.Equal(AlertType.AgentGap, gap.Type);
        Assert.Contains("VCenter", gap.Details);
    }

    [Fact]
    public void Powered_off_vm_becomes_inactive_not_topdesk_only()
    {
        DeviceActivity Vm(DateTimeOffset lastOn) => new()
        {
            DeviceId = Guid.NewGuid(), Name = "SRV-2", TopdeskStatus = "in use", Type = DeviceType.Server, ServerType = ServerType.Virtual,
            LastStrongSeen = lastOn, KnownSince = Now.AddDays(-400), FirstLinkedAt = Now.AddDays(-400), LastSourceContact = Now,
            LinkedSources = new HashSet<SourceKind> { SourceKind.VCenter },
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.VCenter] = lastOn },
        };
        Assert.Empty(AlertRules.Evaluate(Vm(Now.AddDays(-20)), Now, S));
        var a = Assert.Single(AlertRules.Evaluate(Vm(Now.AddDays(-40)), Now, S));
        Assert.Equal(AlertType.DeviceInactive, a.Type);
    }

    [Theory]
    [InlineData(SourceKind.VCenter, 5, false)]    // never powered on, linked 5 days ago
    [InlineData(SourceKind.VCenter, 40, true)]    // never powered on, linked 40 days ago (VM threshold 30)
    [InlineData(SourceKind.Splashtop, 70, true)]  // seen by Splashtop, but never by a linked record
    public void Device_known_to_sources_without_activity_becomes_inactive(SourceKind source, int linkedDaysAgo, bool expected)
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "DEV-1", TopdeskStatus = "in use",
            Type = source == SourceKind.VCenter ? DeviceType.Server : DeviceType.Computer, ServerType = ServerType.Virtual,
            KnownSince = Now.AddDays(-400), FirstLinkedAt = Now.AddDays(-linkedDaysAgo), LastSourceContact = Now,
            LinkedSources = new HashSet<SourceKind> { source },
            LastSeenBySource = source == SourceKind.Splashtop ? new Dictionary<SourceKind, DateTimeOffset> { [source] = Now.AddDays(-1) } : new Dictionary<SourceKind, DateTimeOffset>(),
        }, Now, S).ToList();
        Assert.DoesNotContain(a, x => x.Type == AlertType.TopdeskOnly);
        Assert.Equal(expected, a.Any(x => x.Type == AlertType.DeviceInactive));
    }

    [Theory]
    [InlineData(5, null, false)]   // TopFeed has known the asset for 5 days
    [InlineData(40, null, true)]   // 40 days, never in a source
    [InlineData(400, 5, false)]    // a source reported it 5 days ago
    [InlineData(400, 40, true)]    // the last source record went away 40 days ago
    public void Topdesk_only_waits_for_the_configured_days(int knownDaysAgo, int? lastContactDaysAgo, bool expected)
    {
        var a = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-9", TopdeskStatus = "in use", KnownSince = Now.AddDays(-knownDaysAgo),
            LastSourceContact = lastContactDaysAgo is { } d ? Now.AddDays(-d) : null,
        }, Now, S);
        Assert.Equal(expected, a.Any(x => x.Type == AlertType.TopdeskOnly));
    }

    // TOPdesk status against what the sources show. "none" = no alert.
    [Theory]
    [InlineData("in use", "active", "none")]
    [InlineData("in use", "stale", "DeviceInactive")]
    [InlineData("in use", "nosource", "TopdeskOnly")]
    [InlineData("inactive", "active", "GhostDevice")]
    [InlineData("inactive", "stale", "none")]
    [InlineData("inactive", "nosource", "TopdeskOnly")]
    [InlineData("retired", "active", "GhostDevice")]
    [InlineData("retired", "stale", "GhostDevice")]
    [InlineData("retired", "nosource", "none")]
    [InlineData("archived", "stale", "GhostDevice")]
    [InlineData("in stock", "active", "none")]
    [InlineData("in stock", "nosource", "none")]
    public void Status_must_fit_what_the_sources_show(string status, string seen, string expected)
    {
        var last = seen == "active" ? Now.AddDays(-1) : Now.AddDays(-200);
        var d = new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-7", TopdeskStatus = status, KnownSince = Now.AddDays(-400),
            LastStrongSeen = seen == "nosource" ? null : last, FirstLinkedAt = seen == "nosource" ? null : Now.AddDays(-300),
            LastSourceContact = seen == "nosource" ? Now.AddDays(-90) : Now,
            LinkedSources = seen == "nosource" ? new HashSet<SourceKind>() : new HashSet<SourceKind> { SourceKind.Intune },
            LastSeenBySource = seen == "nosource" ? new Dictionary<SourceKind, DateTimeOffset>() : new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = last },
        };
        var types = AlertRules.Evaluate(d, Now, S).Select(a => a.Type.ToString()).ToList();
        if (expected == "none") Assert.Empty(types); else Assert.Equal([expected], types);
        Assert.Equal(seen switch { "active" => SeenState.Active, "stale" => SeenState.Inactive, _ => SeenState.NoSource }, AlertRules.Seen(d, Now, S));
    }

    [Fact]
    public void Data_from_before_the_status_change_is_not_fresh()
    {
        DeviceActivity Device(DateTimeOffset seen) => new()
        {
            DeviceId = Guid.NewGuid(), Name = "NB-8", TopdeskStatus = "inactive", TopdeskStatusChangedAt = Now.AddDays(-2),
            LastStrongSeen = seen, LinkedSources = new HashSet<SourceKind> { SourceKind.Intune },
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = seen },
        };
        Assert.Empty(AlertRules.Evaluate(Device(Now.AddDays(-3)), Now, S));
        var a = Assert.Single(AlertRules.Evaluate(Device(Now.AddDays(-1)), Now, S));
        Assert.Equal(AlertType.GhostDevice, a.Type);
        Assert.Contains("Intune", a.Details);
    }

    [Fact]
    public void A_status_listed_as_inactive_and_retired_counts_as_retired() =>
        Assert.Equal(TopdeskState.Retired, AlertRules.StatusOf("disposed", S with { InactiveStatuses = new HashSet<string> { "disposed" } }));

    [Fact]
    public void New_device_gets_grace_period_before_agent_gap() =>
        Assert.DoesNotContain(AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = Guid.NewGuid(), Name = "NB-4", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-1), IsWindows = true, KnownSince = Now.AddDays(-2),
            LastSeenBySource = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.Intune] = Now.AddDays(-1) },
        }, Now, S), x => x.Type == AlertType.AgentGap);

    [Theory]
    [InlineData("{\"os_volume\":\"off\",\"method\":\"XtsAes256\"}", "true", true)]
    [InlineData("{\"os_volume\":\"on\"}", "true", false)]
    [InlineData("\"on\"", "false", true)]
    [InlineData("on", null, false)]
    [InlineData(null, "false", false)]
    [InlineData("{\"os_volume\":null}", "true", false)]
    public void Encryption_posture_mismatch(string? agent, string? intune, bool expected) =>
        Assert.Equal(expected, AlertRules.EvaluatePosture(Guid.NewGuid(), "NB-5", agent, intune) is { Type: AlertType.SecurityPostureMismatch });

    [Fact]
    public void Circuit_breaker() => Assert.True(AlertRules.ExceedsCircuitBreaker(60, 5000));
}

public class SourcesGridTests
{
    [Fact]
    public void Rows_carry_details_and_links_and_the_hash_follows_the_content()
    {
        var intune = new SourceRecord { Source = SourceKind.Intune, RecordId = "11111111-2222-3333-4444-555555555555", Ids = new Identifiers { Hostname = "NB-1" } };
        var falcon = new SourceRecord { Source = SourceKind.CrowdStrike, RecordId = "abc123", Ids = new Identifiers { Hostname = "nb-1" } };
        var ad = new SourceRecord
        {
            Source = SourceKind.ActiveDirectory, RecordId = "guid-1", Ids = new Identifiers { Hostname = "nb-1.corp.example.ch" },
            Fields = new Dictionary<string, FieldValue> { [FieldKeys.OuPath] = new("Clients/Notebooks", Now), [FieldKeys.Domain] = new("corp.example.ch", Now) },
        };
        var rows = TopFeed.Core.Reconciliation.SourcesGridBuilder.Order(
        [
            TopFeed.Core.Reconciliation.SourcesGridBuilder.Row(intune, "Intune", null, false, Now),
            TopFeed.Core.Reconciliation.SourcesGridBuilder.Row(falcon, "Falcon EU", "https://api.eu-1.crowdstrike.com", false, Now),
            TopFeed.Core.Reconciliation.SourcesGridBuilder.Row(ad, "AD", null, true, Now),
        ]);
        Assert.Equal(["Active Directory", "CrowdStrike Falcon", "Intune"], rows.Select(r => r.Source));
        Assert.Equal("by name", rows[0].Link);
        Assert.Equal("Domain: corp.example.ch, OU: Clients/Notebooks", rows[0].Details);
        Assert.Null(rows[0].Url);
        Assert.Equal("https://falcon.eu-1.crowdstrike.com/hosts/hosts/host/abc123", rows[1].Url);
        Assert.EndsWith("/mdmDeviceId/11111111-2222-3333-4444-555555555555", rows[2].Url);

        var hash = TopFeed.Core.Reconciliation.SourcesGridBuilder.Hash("sources", rows);
        Assert.Equal(hash, TopFeed.Core.Reconciliation.SourcesGridBuilder.Hash("sources", rows));
        Assert.NotEqual(hash, TopFeed.Core.Reconciliation.SourcesGridBuilder.Hash("sources", rows.Take(2).ToList()));
        Assert.NotEqual(hash, TopFeed.Core.Reconciliation.SourcesGridBuilder.Hash("other_field", rows));
    }
}

public class StatusToSetTests
{
    private static readonly InactivitySettings S = new();
    private static readonly StatusWrites W = new("inactive", "in use");

    [Theory]
    [InlineData(SeenState.Inactive, "in use", null, "inactive")]
    [InlineData(SeenState.Inactive, "In Use", null, "inactive")]
    [InlineData(SeenState.Active, "inactive", "inactive", "in use")]
    [InlineData(SeenState.Active, "inactive", null, null)]          // someone else set it inactive: theirs
    [InlineData(SeenState.Active, "inaktiv", "inactive", null)]     // changed since TopFeed set it
    [InlineData(SeenState.Active, "in use", null, null)]
    [InlineData(SeenState.Inactive, "inactive", "inactive", null)]
    [InlineData(SeenState.Inactive, "in stock", null, null)]        // in none of the lists
    [InlineData(SeenState.Inactive, "disposed", null, null)]        // retired
    [InlineData(SeenState.NoSource, "in use", null, null)]          // "Only in TOPdesk" stays an alert
    [InlineData(SeenState.Inactive, null, null, null)]
    public void Status_to_set(SeenState seen, string? status, string? setByTopFeed, string? expected) =>
        Assert.Equal(expected, AlertRules.StatusToSet(seen, status, false, false, setByTopFeed, S, W));

    [Fact]
    public void Archived_and_excluded_assets_are_left_alone()
    {
        Assert.Null(AlertRules.StatusToSet(SeenState.Inactive, "in use", true, false, null, S, W));
        Assert.Null(AlertRules.StatusToSet(SeenState.Inactive, "in use", false, true, null, S, W));
    }
}

public class NetworkGridTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);
    private static ReportedAdapter From(SourceKind source, NetworkAdapter adapter, int daysAgo = 0) => new(adapter, source, Now.AddDays(-daysAgo));

    [Fact]
    public void An_adapter_is_listed_once_with_all_its_sources_physical_first()
    {
        var eth = new NetworkAdapter("00-50-56-a2-5e-1b", AdapterType.Ethernet, BusType.Pci, true, "Intel(R) 82574L", ["172.22.48.144"]);
        var vm8 = new NetworkAdapter("00:50:56:C0:00:08", AdapterType.Virtual, BusType.Unknown, false, "VMnet8", ["192.168.58.1"]);
        var rows = NetworkGrid.Rows([From(SourceKind.PushAgent, vm8), From(SourceKind.PushAgent, eth), From(SourceKind.PushAgent, eth with { Mac = "00:50:56:A2:5E:1B" }),
            From(SourceKind.VCenter, eth), From(SourceKind.PushAgent, new NetworkAdapter("nonsense"))]);

        Assert.Equal(2, rows.Count);
        Assert.Equal(("00:50:56:A2:5E:1B", "Push agent, vCenter"), (rows[0].Mac, rows[0].Source));
        Assert.Equal("Virtual", rows[1].Type);
        Assert.Equal("172.22.48.144", rows[0].IpAddresses);
        Assert.Equal("Ethernet (virtual)", NetworkGrid.TypeText(eth with { IsPhysical = false }));
        Assert.NotEqual(NetworkGrid.Hash("g", rows), NetworkGrid.Hash("g", [rows[0] with { IpAddresses = "10.0.0.1" }, rows[1]]));
    }

    [Fact]
    public void Gateway_dns_servers_dhcp_and_network_are_columns_and_a_row_is_known_by_mac()
    {
        var wifi = new NetworkAdapter("84:2F:57:02:A6:F7", AdapterType.Wifi, BusType.Pci, true, "Wi-Fi", ["192.168.1.226"],
            ["192.168.1.1"], ["192.168.1.1", "8.8.8.8"], true);
        NetworkAdapterRow Row(NetworkAdapter a) => Assert.Single(NetworkGrid.Rows([From(SourceKind.PushAgent, a)]));
        var row = Row(wifi);
        var cells = NetworkGrid.ToTopdesk(row);
        Assert.Equal("192.168.1.1", cells["gateway"]);
        Assert.Equal("192.168.1.1, 8.8.8.8", cells["dns_servers"]);
        Assert.Equal("Yes", cells["dhcp"]);
        Assert.Null(cells["network"]);
        Assert.Equal("No", NetworkGrid.ToTopdesk(Row(wifi with { Dhcp = false }))["dhcp"]);
        Assert.Null(NetworkGrid.ToTopdesk(Row(wifi with { Dhcp = null, Gateways = [] }))["gateway"]);
        Assert.Equal("VLAN 20", NetworkGrid.ToTopdesk(Row(wifi with { Network = "VLAN 20" }))["network"]);
        Assert.All(NetworkGrid.RowKey, k => Assert.True(cells.ContainsKey(k)));
        Assert.NotEqual(NetworkGrid.Hash("g", [row]), NetworkGrid.Hash("g", [row with { Gateways = "10.0.0.1" }]));
        Assert.NotEqual(NetworkGrid.Hash("g", [row]), NetworkGrid.Hash("g", [row with { Network = "VLAN 20" }]));
    }

    [Fact]
    public void A_source_that_only_lists_addresses_adds_nothing_but_its_name()
    {
        // A VM with VMware Workstation and Hyper-V inside: vCenter knows its own adapter only, Splashtop all addresses.
        var vnic = new NetworkAdapter("00:50:56:A2:00:01", AdapterType.Virtual, BusType.Virtual, false, "Network adapter 1 (VMXNET3)", ["10.0.0.5"], ["10.0.0.1"], ["10.0.0.2"], false, "Servers");
        var rows = NetworkGrid.Rows([
            From(SourceKind.Splashtop, new NetworkAdapter("00:15:5D:00:00:01")), From(SourceKind.Splashtop, new NetworkAdapter("00:50:56:A2:00:01")),
            From(SourceKind.Splashtop, new NetworkAdapter("00:50:56:C0:00:08")), From(SourceKind.Splashtop, new NetworkAdapter("3C:52:82:00:00:01")), From(SourceKind.VCenter, vnic)]);

        Assert.Equal([("3C:52:82:00:00:01", "Unknown", "Splashtop"), ("00:15:5D:00:00:01", "Virtual", "Splashtop"), ("00:50:56:A2:00:01", "Virtual", "Splashtop, vCenter"), ("00:50:56:C0:00:08", "Virtual", "Splashtop")],
            rows.Select(r => (r.Mac, r.Type, r.Source)));
        Assert.Equal(new NetworkAdapterRow("00:50:56:A2:00:01", "Virtual", "Network adapter 1 (VMXNET3)", "10.0.0.5", "Splashtop, vCenter", "10.0.0.1", "10.0.0.2", "No", "Servers"), rows[2]);
        Assert.Null(rows[0].Description);
    }

    [Fact]
    public void Values_come_from_the_best_source_and_not_from_an_outdated_one()
    {
        var agent = new NetworkAdapter("3C:52:82:00:00:01", AdapterType.Ethernet, BusType.Pci, true, "Intel", ["10.0.0.5"], Dhcp: true);
        var other = new NetworkAdapter("3C:52:82:00:00:01", IpAddresses: ["10.0.0.9"], Gateways: ["10.0.0.1"]);

        // Both are current: the agent's address, however little older it is, and the gateway only the other one knows.
        var row = Assert.Single(NetworkGrid.Rows([From(SourceKind.CrowdStrike, other), From(SourceKind.PushAgent, agent, 1)]));
        Assert.Equal(("10.0.0.5", "10.0.0.1", "Ethernet"), (row.IpAddresses, row.Gateways, row.Type));

        // The agent has been silent for weeks: its address is the old one, but the kind of adapter is still right.
        row = Assert.Single(NetworkGrid.Rows([From(SourceKind.PushAgent, agent, 30), From(SourceKind.CrowdStrike, other)]));
        Assert.Equal(("10.0.0.9", "Intel", "Ethernet", "Yes"), (row.IpAddresses, row.Description, row.Type, row.Dhcp));
    }

    [Fact]
    public void Details_that_could_not_be_read_stay()
    {
        var before = new NetworkAdapter("00:50:56:A2:00:01", AdapterType.Virtual, Description: "old", IpAddresses: ["10.0.0.5"], Gateways: ["10.0.0.1"], DnsServers: ["10.0.0.2"], Dhcp: false);
        var kept = AdapterList.KeepDetails([new NetworkAdapter("00-50-56-a2-00-01", AdapterType.Virtual, Description: "new"), new NetworkAdapter("00:50:56:A2:00:02")], [before]);
        Assert.Equal("new", kept[0].Description);
        Assert.Equal(["10.0.0.5"], kept[0].IpAddresses!);
        Assert.Equal(["10.0.0.1"], kept[0].Gateways!);
        Assert.False(kept[0].Dhcp);
        Assert.Null(kept[1].IpAddresses);
    }
}
