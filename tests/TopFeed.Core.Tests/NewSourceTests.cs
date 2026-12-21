using TopFeed.Core.Alerts;
using TopFeed.Core.Classification;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

/// <summary>SentinelOne and Tenable OT Security in matching, classification and alerts.</summary>
public class NewSourceTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly DeviceMatcher Matcher = new(new MatchSettings());

    [Fact]
    public void SentinelOne_links_by_serial_and_then_by_its_own_id()
    {
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["nb-1"], Serials = [(null, "PF000001")] })], []);
        var r = Matcher.Match(Rec(SourceKind.SentinelOne, "101", b => b.Serial("PF000001", null)), index, Ctx());
        Assert.Equal((MatchOutcome.Linked, (Guid?)A), (r.Outcome, r.DeviceId));

        var later = new MatchIndex([Dev(A, d => d with { Anchors = [(AnchorType.SentinelOneId, "101")] })], []);
        Assert.Equal(A, Matcher.Match(Rec(SourceKind.SentinelOne, "101"), later, Ctx()).DeviceId);
    }

    [Fact]
    public void Tenable_ot_links_by_serial_or_by_name_and_mac_never_by_name_alone()
    {
        const string mac = "28:63:36:AA:BB:CC";
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["hmi-1"], Serials = [(null, "PF000001")], Attributes = new DeviceAttributes { Macs = [mac] } })],
            [new MacIndexEntry(mac, new HashSet<Guid> { A }, Now.AddDays(-90), false)]);
        MatchResult Match(string host, string? serial, string adapter) =>
            Matcher.Match(Rec(SourceKind.TenableOt, "a1", b => { b.Host(host).Mac(adapter, AdapterType.Unknown); if (serial is not null) b.Serial(serial, null); }), index, Ctx());

        Assert.Equal(A, Match("other", "PF000001", "28:63:36:00:00:01").DeviceId);
        Assert.Equal(MatchMethod.NameAndMac, Match("hmi-1", null, mac).Method);
        Assert.Equal((MatchOutcome.Candidate, (Guid?)null), (Match("hmi-1", null, "28:63:36:00:00:01").Outcome, Match("hmi-1", null, "28:63:36:00:00:01").DeviceId));
        Assert.Equal(MatchOutcome.Unmatched, Match("other", null, mac).Outcome);
    }

    [Fact]
    public void The_type_from_tenable_counts_only_while_no_other_source_reports_an_operating_system()
    {
        var ot = Rec(SourceKind.TenableOt, "a1", b => b.Host("x-1").F(FieldKeys.DeviceType, "ot").F(FieldKeys.OsName, "Windows"));
        var s1 = Rec(SourceKind.SentinelOne, "101", b => b.Host("x-1").F(FieldKeys.OsName, "Windows 11 Pro"));
        MergedDevice Merge(params SourceRecord[] records) => new FieldMerger(new MergePolicy()).Merge(records.Select(r => new LinkedRecord(r)).ToList(), Now);

        Assert.Equal(DeviceType.Ot, DeviceClassifier.Classify(Merge(ot)).Type);
        Assert.Equal(DeviceType.Computer, DeviceClassifier.Classify(Merge(ot, s1)).Type);
    }

    [Theory]
    [InlineData(DeviceType.Computer, false, true)]
    [InlineData(DeviceType.Computer, true, false)]
    [InlineData(DeviceType.Ot, false, false)]
    public void Missing_security_agent_knows_sentinelone_and_leaves_ot_devices_alone(DeviceType type, bool sensor, bool alert)
    {
        var seen = new Dictionary<SourceKind, DateTimeOffset> { [SourceKind.TenableOt] = Now.AddDays(-1) };
        if (sensor) seen[SourceKind.SentinelOne] = Now.AddDays(-1);
        var found = AlertRules.Evaluate(new DeviceActivity
        {
            DeviceId = A, Name = "X-1", TopdeskStatus = "in use", LastStrongSeen = Now.AddDays(-1), IsWindows = true, Type = type,
            KnownSince = Now.AddDays(-30), LastSeenBySource = seen,
        }, Now, new InactivitySettings());
        Assert.Equal(alert, found.Any(x => x.Type == AlertType.AgentGap));
    }
}
