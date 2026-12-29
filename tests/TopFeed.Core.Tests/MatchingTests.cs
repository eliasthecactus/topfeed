using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

public class MatchingTests
{
    [Fact]
    public void Recheck_name_only_record()
    {
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["nb-1001"] })]);
        var rec = Rec(SourceKind.ActiveDirectory, "ad01", b => b.Host("NB-1001"));
        Assert.Equal(MatchOutcome.WeakLinked, Matcher.Match(rec, index, Ctx()).Outcome);
        Assert.Equal(MatchOutcome.WeakLinked, Matcher.Match(rec, index, Ctx(A) with { ExistingIsWeak = true }).Outcome);
    }

    [Fact]
    public void A_record_without_a_hostname_says_what_was_not_found()
    {
        string? Reason(Action<RecBuilder> b) => Matcher.Match(Rec(SourceKind.VCenter, "vm", b), new MatchIndex([], []), Ctx()) is { Outcome: MatchOutcome.Unmatched } r ? r.Reason : "matched";
        Assert.Equal("serial number not found, and no hostname reported", Reason(b => b.Serial("VMware-42 2a 3b 4c 5d 6e 7f 80-91 a2 b3 c4 d5 e6 f7 08", "VMware, Inc.")));
        Assert.Equal("identifiers not found, and no hostname reported", Reason(b => b.Ids(i => i with { VCenterVmInstanceUuid = "502a3b4c-5d6e-7f80-91a2-b3c4d5e6f708" })));
        Assert.Equal("no usable identifier", Reason(_ => { }));
    }

    [Theory]
    [InlineData("Mac", "Sonoma (14)", OsFamily.MacOs)] // CrowdStrike
    [InlineData("Windows", "Windows 11", OsFamily.Windows)]
    [InlineData("Unknown", "Ubuntu 24.04", OsFamily.Linux)]
    [InlineData("99", "Windows 11", OsFamily.Windows)]
    [InlineData(null, "macOS 15.2", OsFamily.MacOs)]
    [InlineData("Linux", null, OsFamily.Linux)]
    [InlineData(null, null, OsFamily.Unknown)]
    public void The_OS_family_a_source_names_or_else_the_one_of_the_OS_name(string? family, string? osName, OsFamily expected) =>
        Assert.Equal(expected, RecordFacts.OsFamilyOf(family, osName));

    [Fact]
    public void Software_grid_is_not_rewritten_for_a_newer_last_seen_date()
    {
        string Hash(DateTimeOffset t) => Software.SoftwareGridBuilder.Hash([new(A, "name", "host", "agent", t)]);
        Assert.Equal(Hash(Now), Hash(Now.AddMinutes(1)));
        Assert.Equal(Hash(Now), Hash(Now.AddDays(1)));
    }

    private static readonly DeviceMatcher Matcher = new(new MatchSettings());
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    [Fact]
    public void Serial_match_links_with_full_confidence()
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("HP", "5CG1234XYZ")] })]);
        var r = Matcher.Match(Rec(SourceKind.CrowdStrike, "aid1", b => b.Serial("5cg-1234 xyz", "Hewlett-Packard")), index, Ctx());
        Assert.Equal(MatchOutcome.Linked, r.Outcome);
        Assert.Equal(A, r.DeviceId);
        Assert.Equal(MatchMethod.Serial, r.Method);
    }

    [Fact]
    public void Serial_with_contradicting_manufacturer_is_conflict()
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("DELL", "ABCD1234")] })]);
        var r = Matcher.Match(Rec(SourceKind.Intune, "i1", b => b.Serial("ABCD1234", "Lenovo")), index, Ctx());
        Assert.Equal(MatchOutcome.Conflict, r.Outcome);
    }

    [Theory]
    [InlineData("To be filled by O.E.M.")]
    [InlineData("Default string")]
    [InlineData("0000000000")]
    [InlineData("N/A")]
    public void Dummy_serials_are_ignored(string serial) => Assert.Null(SerialNormalizer.Normalize(serial));

    [Fact]
    public void VMware_serials_are_not_blocked() =>
        Assert.NotNull(SerialNormalizer.Normalize("VMware-42 1a 2b 3c 4d 5e 6f 70-81 92 a3 b4 c5 d6 e7 f8"));

    [Fact]
    public void Identity_anchor_reported_by_agent_links_before_serial()
    {
        var index = new MatchIndex([Dev(A, d => d with { Anchors = [(AnchorType.FalconAid, "abc123")] })]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-1", b => b.Ids(i => i with { FalconAid = "ABC123" })), index, Ctx());
        Assert.Equal(MatchMethod.IdentityAnchor, r.Method);
        Assert.Equal(A, r.DeviceId);
    }

    [Fact]
    public void Ad_objectGuid_links_to_intune_entra_device_id_hybrid_join()
    {
        var guid = "6f9619ff-8b86-d011-b42d-00c04fc964ff";
        var index = new MatchIndex([Dev(A, d => d with { Anchors = [(AnchorType.DirectoryId, guid)] })]);
        var r = Matcher.Match(Rec(SourceKind.ActiveDirectory, guid.ToUpperInvariant(), b => b.Host("nb-1")), index, Ctx());
        Assert.Equal(MatchMethod.IdentityAnchor, r.Method);
    }

    [Fact]
    public void VCenter_bios_uuid_matches_agent_smbios_uuid_in_swapped_byte_order()
    {
        const string vcenter = "421a2b3c-4d5e-6f70-8192-a3b4c5d6e7f8";
        var swapped = UuidNormalizer.ByteSwapped(vcenter)!;
        Assert.Equal("3c2b1a42-5e4d-706f-8192-a3b4c5d6e7f8", swapped);
        var index = new MatchIndex([Dev(A, d => d with { Anchors = [(AnchorType.SmbiosUuid, vcenter)] })]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-vm", b => b.Ids(i => i with { SmbiosUuid = swapped })), index, Ctx());
        Assert.Equal(A, r.DeviceId);
        Assert.Equal(MatchMethod.IdentityAnchor, r.Method);
    }

    [Fact]
    public void Anchors_pointing_to_two_devices_is_conflict()
    {
        var index = new MatchIndex([
            Dev(A, d => d with { Anchors = [(AnchorType.FalconAid, "aid-a")] }),
            Dev(B, d => d with { Anchors = [(AnchorType.IntuneDeviceId, "intune-b")] }),
        ]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "x", b => b.Ids(i => i with { FalconAid = "aid-a", IntuneDeviceId = "intune-b" })), index, Ctx());
        Assert.Equal(MatchOutcome.Conflict, r.Outcome);
    }

    [Fact]
    public void Stable_onboard_mac_links_when_no_serial()
    {
        var mac = "3C:52:82:AA:BB:CC";
        var index = new MatchIndex([Dev(A)], [new MacIndexEntry(mac, new HashSet<Guid> { A }, Now.AddDays(-30))]);
        var r = Matcher.Match(Rec(SourceKind.CrowdStrike, "aid", b => b.Mac("3c-52-82-aa-bb-cc", AdapterType.Unknown, BusType.Unknown, false)), index, Ctx());
        Assert.Equal(MatchMethod.Mac, r.Method);
    }

    [Fact]
    public void New_mac_is_not_trusted_before_stability_period()
    {
        var mac = "3C:52:82:AA:BB:CC";
        var index = new MatchIndex([Dev(A)], [new MacIndexEntry(mac, new HashSet<Guid> { A }, Now.AddDays(-2))]);
        var r = Matcher.Match(Rec(SourceKind.CrowdStrike, "aid", b => b.Mac(mac)), index, Ctx());
        Assert.NotEqual(MatchMethod.Mac, r.Method);
    }

    [Fact]
    public void Shared_dock_mac_never_links()
    {
        var mac = "3C:52:82:AA:BB:CC";
        var index = new MatchIndex([Dev(A), Dev(B)], [new MacIndexEntry(mac, new HashSet<Guid> { A, B }, Now.AddDays(-60), IsShared: true)]);
        var r = Matcher.Match(Rec(SourceKind.Intune, "i", b => b.Mac(mac)), index, Ctx());
        Assert.NotEqual(MatchOutcome.Linked, r.Outcome);
    }

    [Theory]
    [InlineData("F2:11:22:33:44:55", MacRejectReason.LocallyAdministered)] // randomized
    [InlineData("01:00:5E:00:00:01", MacRejectReason.Multicast)]
    [InlineData("00:15:5D:01:02:03", MacRejectReason.BlockedOui)] // Hyper-V
    [InlineData("00:00:00:00:00:00", MacRejectReason.Zero)]
    public void Unusable_macs_are_rejected(string mac, MacRejectReason expected) =>
        Assert.Equal(expected, MacAddressNormalizer.CheckRecordSide(new NetworkAdapter(mac), SourceKind.PushAgent));

    [Fact]
    public void VMware_mac_is_allowed_from_vcenter_only()
    {
        var a = new NetworkAdapter("00:50:56:AB:CD:EF", AdapterType.Virtual);
        Assert.Equal(MacRejectReason.None, MacAddressNormalizer.CheckRecordSide(a, SourceKind.VCenter));
        Assert.NotEqual(MacRejectReason.None, MacAddressNormalizer.CheckRecordSide(a, SourceKind.CrowdStrike));
    }

    [Fact]
    public void Usb_dock_adapter_is_rejected() =>
        Assert.Equal(MacRejectReason.ExcludedAdapterType,
            MacAddressNormalizer.CheckRecordSide(new NetworkAdapter("3C:52:82:AA:BB:CC", AdapterType.Ethernet, BusType.Usb), SourceKind.PushAgent));

    [Fact]
    public void Hostname_alone_with_common_model_is_not_enough()
    {
        // Standardized fleet: 50 identical devices. Model and OS match everywhere, so they prove little.
        var fleet = Enumerable.Range(0, 50).Select(i => Dev(Guid.NewGuid(), d => d with
        {
            Hostnames = [$"nb-{i:000}"],
            Attributes = new DeviceAttributes { ModelFamily = "ELITEBOOK840G9", OsFamily = OsFamily.Windows },
            LastStrongSeen = Now.AddDays(-30),
        })).ToList();
        var index = new MatchIndex(fleet);
        var r = Matcher.Match(Rec(SourceKind.Splashtop, "st1", b => b.Host("NB-007").F(FieldKeys.Model, "EliteBook 840 G9").F(FieldKeys.OsName, "Windows 11")), index, Ctx());
        Assert.NotEqual(MatchOutcome.Linked, r.Outcome);
    }

    [Fact]
    public void Ad_record_with_corroborated_hostname_is_weak_linked_attach_only()
    {
        var index = new MatchIndex([Dev(A, d => d with
        {
            Hostnames = ["srv-app01"],
            Attributes = new DeviceAttributes { Domain = "corp.example.ch", OuPath = "ou=servers", OsFamily = OsFamily.Windows, OsBuild = "20348" },
            LastStrongSeen = Now.AddDays(-1),
        })]);
        var r = Matcher.Match(Rec(SourceKind.ActiveDirectory, "11111111-2222-3333-4444-555555555555", b => b
            .Host("SRV-APP01.corp.example.ch").F(FieldKeys.Domain, "corp.example.ch").F(FieldKeys.OuPath, "OU=Servers")
            .F(FieldKeys.OsName, "Windows Server 2022").F(FieldKeys.OsVersion, "10.0 (20348)")), index, Ctx());
        Assert.Equal(MatchOutcome.WeakLinked, r.Outcome);
        Assert.Contains(r.Candidates[0].Evidence, e => e.Attribute == "domain_ou");
    }

    [Fact]
    public void Falcon_record_without_serial_links_by_scored_hostname()
    {
        var index = new MatchIndex([Dev(A, d => d with
        {
            Hostnames = ["srv-db02"],
            Attributes = new DeviceAttributes { Domain = "corp.example.ch", OuPath = "ou=servers", OsFamily = OsFamily.Linux, RamMb = 65536, DiskTotalGb = 500 },
            LastStrongSeen = Now.AddDays(-1),
        })]);
        var r = Matcher.Match(Rec(SourceKind.CrowdStrike, "aid-x", b => b
            .Host("srv-db02").F(FieldKeys.Domain, "corp.example.ch").F(FieldKeys.OuPath, "ou=servers").F(FieldKeys.OsName, "Ubuntu 24.04")
            .F(FieldKeys.RamMb, "65536").F(FieldKeys.DiskTotalGb, "500")), index, Ctx());
        Assert.Equal(MatchOutcome.Linked, r.Outcome);
        Assert.Equal(MatchMethod.HostnameScored, r.Method);
    }

    [Fact]
    public void Hostname_veto_on_different_serial_replacement_device()
    {
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["nb-123"], Serials = [("HP", "OLDSERIAL1")] })]);
        var r = Matcher.Match(Rec(SourceKind.CrowdStrike, "aid-new", b => b.Host("nb-123").Serial("NEWSERIAL2")), index, Ctx());
        Assert.Equal(MatchOutcome.Candidate, r.Outcome);
        Assert.Contains("serial", r.Reason);
    }

    [Theory]
    [InlineData(SourceKind.Azure, "srv-az01", "000D3AAABBCC", MatchOutcome.Linked)]
    [InlineData(SourceKind.Azure, "srv-az01", "000D3A000000", MatchOutcome.Candidate)]
    [InlineData(SourceKind.Azure, "srv-other", "000D3AAABBCC", MatchOutcome.Unmatched)] // the MAC alone is not enough
    [InlineData(SourceKind.Intune, "srv-az01", "000D3AAABBCC", MatchOutcome.Candidate)] // only who assigns the MAC
    public void Vm_with_the_name_and_the_mac_that_another_source_reports_is_the_same(SourceKind source, string name, string mac, MatchOutcome expected)
    {
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["srv-az01"], Attributes = new DeviceAttributes { Macs = ["00:0D:3A:AA:BB:CC"] } })]);
        var rec = Rec(source, "4c4c4544-0000-4000-8000-000000000001", b => b.Host(name)) with
        {
            Adapters = [new NetworkAdapter(mac, source == SourceKind.Azure ? AdapterType.Virtual : AdapterType.Unknown)],
        };
        Assert.Equal(expected, Matcher.Match(rec, index, Ctx()).Outcome);
    }

    [Fact]
    public void Hostname_on_two_active_devices_is_conflict()
    {
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["pc-1"] }), Dev(B, d => d with { Hostnames = ["pc-1"] })]);
        var r = Matcher.Match(Rec(SourceKind.ActiveDirectory, "33333333-2222-3333-4444-555555555555", b => b.Host("pc-1")), index, Ctx());
        Assert.Equal(MatchOutcome.Conflict, r.Outcome);
    }

    [Fact]
    public void Splashtop_is_linked_by_serial_number_or_name_and_mac_never_by_one_of_the_two()
    {
        var attributes = new DeviceAttributes { OsFamily = OsFamily.Windows, OsBuild = "26200", Domain = "corp", RamMb = 16384, DiskTotalGb = 512, LastLoggedOnUser = "user1", Macs = ["00:11:22:33:44:55"] };
        MatchIndex Index(bool shared) => new([Dev(A, d => d with { Hostnames = ["nb-9"], Serials = [(null, "PF000001")], Attributes = attributes, LastStrongSeen = Now.AddDays(-1) })],
            [new MacIndexEntry("00:11:22:33:44:55", new HashSet<Guid> { A }, Now.AddDays(-90), shared)]);
        var one = Index(false);
        SourceRecord Computer(string? serial, string host = "nb-9", string mac = "00:11:22:33:44:55")
        {
            var r = Rec(SourceKind.Splashtop, "st", b => b.Host(host).Seen(Now).F(FieldKeys.OsName, "Windows 11").F(FieldKeys.OsBuild, "26200").F(FieldKeys.RamMb, "16384")
                .F(FieldKeys.DiskTotalGb, "512").F(FieldKeys.LastLoggedOnUser, "user1"));
            return r with { Ids = r.Ids with { Serial = serial }, Adapters = [new NetworkAdapter(mac)] };
        }

        var byName = Matcher.Match(Computer(null, mac: "00:11:22:33:44:66"), one, Ctx());
        Assert.Equal((MatchOutcome.Candidate, (Guid?)null), (byName.Outcome, byName.DeviceId));
        Assert.Contains("only the name matches", byName.Reason);
        Assert.Equal(A, byName.Candidates[0].DeviceId);
        Assert.Equal(MatchOutcome.Unmatched, Matcher.Match(Computer(null, "nb-other"), one, Ctx()).Outcome); // the MAC address alone
        Assert.Equal(MatchOutcome.Candidate, Matcher.Match(Computer("PF000002"), one, Ctx()).Outcome); // another serial number
        Assert.Equal(MatchOutcome.Candidate, Matcher.Match(Computer(null), Index(true), Ctx()).Outcome); // a docking station
        var both = Matcher.Match(Computer(null), one, Ctx());
        Assert.Equal((MatchOutcome.Linked, MatchMethod.NameAndMac, (Guid?)A), (both.Outcome, both.Method, both.DeviceId));
        var bySerial = Matcher.Match(Computer("PF000001", "renamed"), one, Ctx());
        Assert.Equal((MatchOutcome.Linked, MatchMethod.Serial, (Guid?)A), (bySerial.Outcome, bySerial.Method, bySerial.DeviceId));
    }

    [Theory]
    [InlineData("00-50-56-a2-00-01", true)] // the VM's network card, as vCenter reports it
    [InlineData("00:50:56:C0:00:01", false)] // an adapter of VMware Workstation, the same on every machine
    public void A_splashtop_computer_on_a_vm_links_by_name_and_the_address_vcenter_reports(string mac, bool links)
    {
        var settings = new MatchSettings();
        var vm = Rec(SourceKind.VCenter, "vm", b => b.Host("srv-9").Seen(Now)) with { Adapters = [new NetworkAdapter("00:50:56:a2:00:01", AdapterType.Virtual)] };
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["srv-9"], Attributes = new DeviceAttributes { Macs = RecordFacts.From(vm, settings).CandidateMacs } })],
            [new MacIndexEntry("00:50:56:A2:00:01", new HashSet<Guid> { A }, Now, false)]);
        var computer = Rec(SourceKind.Splashtop, "st", b => b.Host("srv-9").Seen(Now)) with { Adapters = [new NetworkAdapter("00:50:56:C0:00:08"), new NetworkAdapter(mac)] };
        Assert.Empty(RecordFacts.From(computer, settings).CandidateMacs); // not used to find or describe other devices
        var r = Matcher.Match(computer, index, Ctx());
        Assert.Equal(links ? MatchOutcome.Linked : MatchOutcome.Candidate, r.Outcome);
        if (links) Assert.Equal(MatchMethod.NameAndMac, r.Method);
    }

    [Fact]
    public void A_device_silent_for_weeks_or_a_new_splashtop_id_does_not_stop_the_link_by_name_and_mac()
    {
        var index = new MatchIndex([Dev(A, d => d with
        {
            Hostnames = ["nb-7"], LastStrongSeen = Now.AddDays(-30), Anchors = [(AnchorType.SplashtopId, "old-id")],
            Attributes = new DeviceAttributes { Macs = ["00:11:22:33:44:55"] },
        })]);
        SourceRecord Computer(SourceKind source, string mac) => Rec(source, "st", b => b.Host("nb-7").Seen(Now)) with { Adapters = [new NetworkAdapter(mac)] };
        var both = Matcher.Match(Computer(SourceKind.Splashtop, "00:11:22:33:44:55"), index, Ctx(firstSeen: Now));
        Assert.Equal((MatchOutcome.Linked, MatchMethod.NameAndMac), (both.Outcome, both.Method));
        var name = Matcher.Match(Computer(SourceKind.Splashtop, "00:11:22:33:44:66"), index, Ctx(firstSeen: Now));
        Assert.Equal((MatchOutcome.Candidate, "only the name matches, please confirm"), (name.Outcome, name.Reason));
        // The other sources keep the rule.
        Assert.Contains("last seen long before", Matcher.Match(Computer(SourceKind.CrowdStrike, "00:11:22:33:44:66"), index, Ctx(firstSeen: Now)).Reason);
    }

    [Fact]
    public void A_decision_is_described_in_sentences()
    {
        var scores = new[] { new CandidateScore(A, 15, [new Evidence("temporal_continuity", "x", "y", 15), new Evidence("user", "a", "a", 20), new Evidence("ip", "i", "i", -20)], null) };
        Assert.Equal("Only the name matches, please confirm. Possible asset: NB-7 (score 15: both recently active +15, same user +20, same IP address -20). Decide on the Devices page, tab \"Needs a decision\".",
            MatchText.Describe("only the name matches, please confirm", scores, [], [], _ => "NB-7"));
        Assert.Equal("Serial belongs to more than one device. Points to: NB-7, NB-7. Decide on the Devices page, tab \"Needs a decision\".",
            MatchText.Describe("serial belongs to more than one device", [], [A, A], [], _ => "NB-7"));
        Assert.DoesNotContain("T", MatchText.Value("2026-12-07T06:01:49.7059320+00:00"));
        Assert.Equal("Directory ID: record 1, asset 2", MatchText.Compared(new Evidence("anchor:DirectoryId", "1", "2", 0, true)));
        Assert.Equal("Record first read 1, asset last seen 2", MatchText.Compared(new Evidence("handover", "1", "2", 0, true)));
    }

    [Fact]
    public void Ad_weak_link_for_moderate_score()
    {
        var index = new MatchIndex([Dev(A, d => d with
        {
            Hostnames = ["nb-555"],
            Attributes = new DeviceAttributes { OsFamily = OsFamily.Windows, Domain = "corp", OuPath = "ou=clients" },
            LastStrongSeen = Now.AddDays(-1),
        })]);
        var r = Matcher.Match(Rec(SourceKind.ActiveDirectory, "st", b => b.Host("nb-555").F(FieldKeys.OsName, "Windows 11")), index, Ctx());
        Assert.Equal(MatchOutcome.WeakLinked, r.Outcome);
    }

    [Fact]
    public void Blocklisted_staging_hostname_is_out_of_scope()
    {
        var r = Matcher.Match(Rec(SourceKind.Intune, "i", b => b.Host("MININT-ABC123")), new MatchIndex([]), Ctx());
        Assert.Equal(MatchOutcome.OutOfScope, r.Outcome);
    }

    [Fact]
    public void Netbios_truncated_ad_name_matches_long_dns_name()
    {
        Assert.True(HostnameNormalizer.AreEquivalent("verylongcompute", "verylongcomputername01"));
        Assert.False(HostnameNormalizer.AreEquivalent("short", "shorter"));
    }

    [Fact]
    public void Personal_devices_are_out_of_scope()
    {
        var r = Matcher.Match(Rec(SourceKind.Intune, "i", b => b.Own(Ownership.Personal).Serial("ABCDEF123")), new MatchIndex([]), Ctx());
        Assert.Equal(MatchOutcome.OutOfScope, r.Outcome);
    }

    [Fact]
    public void Existing_link_is_kept_on_mainboard_swap()
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("HP", "OLDSERIAL1")] })]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-1", b => b.Serial("NEWBOARD99")), index, Ctx(current: A, reval: true));
        Assert.Equal(A, r.DeviceId);
        Assert.True(r.HardwareChanged);
    }

    [Fact]
    public void Existing_link_moving_to_other_device_is_conflict()
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("HP", "SERIALAAA")] }), Dev(B, d => d with { Serials = [("HP", "SERIALBBB")] })]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-1", b => b.Serial("SERIALBBB")), index, Ctx(current: A, reval: true));
        Assert.Equal(MatchOutcome.Conflict, r.Outcome);
    }

    [Fact]
    public void Cloned_agent_id_is_detected_as_unstable()
    {
        var history = new[]
        {
            new IdentityObservation(Now.AddDays(-3), "vdi-01", null, "11111111-1111-1111-1111-111111111111"),
            new IdentityObservation(Now.AddDays(-2), "vdi-02", null, "22222222-2222-2222-2222-222222222222"),
            new IdentityObservation(Now.AddDays(-1), "vdi-03", null, "33333333-3333-3333-3333-333333333333"),
        };
        Assert.True(IdentityChecks.IsUnstable(history, Now));
    }

    [Fact]
    public void Matching_is_order_independent()
    {
        var index = new MatchIndex([
            Dev(A, d => d with { Serials = [("HP", "SERIALAAA")], Anchors = [(AnchorType.FalconAid, "aid-a")] }),
            Dev(B, d => d with { Serials = [("DELL", "SERIALBBB")] }),
        ]);
        var records = new[]
        {
            Rec(SourceKind.PushAgent, "p1", b => b.Serial("SERIALAAA")),
            Rec(SourceKind.CrowdStrike, "aid-a"),
            Rec(SourceKind.Intune, "i2", b => b.Serial("SERIALBBB", "Dell Inc.")),
        };
        var expected = records.Select(r => Matcher.Match(r, index, Ctx()).DeviceId).ToList();
        var rnd = new Random(42);
        for (var i = 0; i < 20; i++)
        {
            var shuffled = records.Select((r, idx) => (r, idx)).OrderBy(_ => rnd.Next()).ToList();
            foreach (var (r, idx) in shuffled) Assert.Equal(expected[idx], Matcher.Match(r, index, Ctx()).DeviceId);
        }
    }
}
