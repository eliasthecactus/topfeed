using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

/// <summary>Findings of the external review in normalization and matching (E1, E8).</summary>
public class ExternalReviewMatchingTests
{
    private static readonly MatchSettings Settings = new();
    private static readonly DeviceMatcher Matcher = new(Settings);
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    [Theory]
    [InlineData(ZeroGuid)]
    [InlineData("{00000000-0000-0000-0000-000000000000}")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("0")]
    [InlineData("0000-0000")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Placeholder_ids_are_no_identity_anchor(string? raw) => Assert.Null(UuidNormalizer.NormalizeId(raw));

    [Theory]
    [InlineData("3F2504E0-4F89-11D3-9A0C-0305E82C3301", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("3f2504e04f8911d39a0c0305e82c3301", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData(" ST-1001 ", "st-1001")]
    [InlineData("100200", "100200")]
    public void Real_ids_are_still_normalized(string raw, string expected) => Assert.Equal(expected, UuidNormalizer.NormalizeId(raw));

    [Fact]
    public void Record_with_the_all_zero_entra_id_has_no_directory_anchor()
    {
        var facts = RecordFacts.From(Rec(SourceKind.Intune, "11111111-2222-3333-4444-555555555555",
            b => b.Ids(i => i with { EntraDeviceId = ZeroGuid }).Serial("5CG1111AAA")), Settings);
        Assert.DoesNotContain(facts.Anchors, a => a.Type == AnchorType.DirectoryId);
        Assert.Contains(facts.Anchors, a => a.Type == AnchorType.IntuneDeviceId);
    }

    /// <summary>
    /// Graph reports the all-zero GUID as azureADDeviceId of a device that is not Entra joined. Device A is linked to
    /// such a record; another not-joined device must go on to the serial step and find its own asset B.
    /// </summary>
    [Fact]
    public void Devices_that_are_not_entra_joined_do_not_link_to_each_other()
    {
        var linkedToA = RecordFacts.From(Rec(SourceKind.Intune, "aaaaaaaa-0000-0000-0000-000000000001",
            b => b.Ids(i => i with { EntraDeviceId = ZeroGuid }).Serial("5CG1111AAA")), Settings);
        var index = new MatchIndex(
        [
            Dev(A, d => d with { Serials = [("HP", "5CG1111AAA")], Anchors = linkedToA.Anchors.ToList() }),
            Dev(B, d => d with { Serials = [("HP", "5CG2222BBB")] }),
        ]);

        var other = Rec(SourceKind.Intune, "bbbbbbbb-0000-0000-0000-000000000002",
            b => b.Ids(i => i with { EntraDeviceId = ZeroGuid }).Serial("5CG2222BBB"));
        var r = Matcher.Match(other, index, Ctx());

        Assert.Equal(MatchOutcome.Linked, r.Outcome);
        Assert.Equal(B, r.DeviceId);
        Assert.Equal(MatchMethod.Serial, r.Method);

        // And one that is not in TOPdesk at all stays unknown instead of landing on A.
        var unknown = Rec(SourceKind.Intune, "cccccccc-0000-0000-0000-000000000003",
            b => b.Ids(i => i with { EntraDeviceId = ZeroGuid }).Serial("5CG3333CCC"));
        Assert.Equal(MatchOutcome.Unmatched, Matcher.Match(unknown, index, Ctx()).Outcome);
    }

    [Fact]
    public void Addresses_without_a_last_seen_date_are_not_recent()
    {
        var rec = Rec(SourceKind.Intune, "i1", b => b.Host("nb-2001").F(FieldKeys.IpAddress, "10.20.30.40").Seen(null));
        Assert.Empty(RecordFacts.From(rec, Settings).Attributes.RecentIps);

        var seen = Rec(SourceKind.Intune, "i2", b => b.Host("nb-2001").F(FieldKeys.IpAddress, "10.20.30.40"));
        Assert.Equal(("10.20.30.40", Now.AddHours(-2)), Assert.Single(RecordFacts.From(seen, Settings).Attributes.RecentIps));
    }

    [Fact]
    public void Two_records_without_a_last_seen_date_score_no_ip_match()
    {
        // The device's address comes from a linked record that never reported a last-seen date either.
        var linked = RecordFacts.From(Rec(SourceKind.CrowdStrike, "c1", b => b.Host("nb-2001").F(FieldKeys.IpAddress, "10.20.30.40").Seen(null)), Settings);
        var index = new MatchIndex([Dev(A, d => d with { Hostnames = ["nb-2001"], LastStrongSeen = null, Attributes = new DeviceAttributes { RecentIps = linked.Attributes.RecentIps } })]);

        var r = Matcher.Match(Rec(SourceKind.Intune, "i1", b => b.Host("nb-2001").F(FieldKeys.IpAddress, "10.20.30.40").Seen(null)), index, Ctx());

        Assert.DoesNotContain(r.Candidates.SelectMany(c => c.Evidence), e => e.Attribute == "ip");
        Assert.Equal(0, Assert.Single(r.Candidates).Score);
    }

    [Theory]
    [InlineData("DESKTOP-AB12CD3")]
    [InlineData("ubuntu")]
    public void Default_hostname_with_a_valid_serial_is_an_unknown_device(string hostname)
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("HP", "5CG1111AAA")], Hostnames = ["nb-1"] })]);

        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-1", b => b.Host(hostname).Serial("5CG9999ZZZ")), index, Ctx());
        Assert.Equal(MatchOutcome.Unmatched, r.Outcome);

        // Without a serial the name is all there is: out of scope as before.
        var nameOnly = Matcher.Match(Rec(SourceKind.PushAgent, "agent-2", b => b.Host(hostname)), index, Ctx());
        Assert.Equal(MatchOutcome.OutOfScope, nameOnly.Outcome);

        // A placeholder serial is no identity either.
        var dummy = Matcher.Match(Rec(SourceKind.PushAgent, "agent-3", b => b.Host(hostname).Serial("To be filled by O.E.M.")), index, Ctx());
        Assert.Equal(MatchOutcome.OutOfScope, dummy.Outcome);
    }

    [Fact]
    public void Default_hostname_with_a_serial_known_to_TOPdesk_links_by_serial()
    {
        var index = new MatchIndex([Dev(A, d => d with { Serials = [("HP", "5CG1111AAA")] })]);
        var r = Matcher.Match(Rec(SourceKind.PushAgent, "agent-1", b => b.Host("DESKTOP-AB12CD3").Serial("5CG1111AAA")), index, Ctx());
        Assert.Equal(MatchOutcome.Linked, r.Outcome);
        Assert.Equal(A, r.DeviceId);
    }
}
