using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

/// <summary>Splashtop computers: linked by serial number only, one of several duplicates stays in use, and an alert says so.</summary>
[Collection("pipeline")]
public sealed class SplashtopLinkTests
{
    private const string Source = "splashtop-x";

    private static SourceRecord Computer(string id, string host, string? serial, DateTimeOffset? seen, string model = "M") => new()
    {
        Source = SourceKind.Splashtop, RecordId = id, LastSeen = seen, Ids = new Identifiers { SplashtopId = id, Hostname = host, Serial = serial },
        Fields = new Dictionary<string, FieldValue> { [FieldKeys.Model] = new(model, seen) },
    };

    private static async Task<Dictionary<string, SourceRecordEntity>> StoreAndRunAsync(Pipeline p, DateTimeOffset now, params SourceRecord[] computers)
    {
        await p.QueryAsync(async db => { var s = await RecordStore.UpsertAsync(db, Source, computers, true, true, new MatchSettings(), now, default); await db.SaveChangesAsync(); return s; });
        await p.RunAsync();
        return await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.IntegrationId == Source).ToDictionaryAsync(r => r.RecordId));
    }

    /// <summary>A device with a serial number that no Splashtop record of the demo fleet is linked to.</summary>
    private static Task<(Guid Id, string Serial, string Host)> DeviceAsync(Pipeline p) => p.QueryAsync(async db =>
    {
        var r = await db.SourceRecords.AsNoTracking().Where(r => r.Source == "Intune" && r.DeviceId != null && r.MatchMethod == "Serial" && r.Serial != null && r.Hostname != null && !r.IsDeleted
                && db.Devices.Any(d => d.Id == r.DeviceId && d.TopdeskReadAt != null && !d.TopdeskArchived)
                && !db.SourceRecords.Any(s => s.Source == "Splashtop" && s.Hostname == r.Hostname)
                && db.SourceRecords.Count(s => s.Serial == r.Serial && s.Source == "Intune") == 1)
            .OrderBy(r => r.RecordId).FirstAsync();
        return (r.DeviceId!.Value, r.Serial!, r.Hostname!);
    });

    [Fact]
    public async Task An_unknown_machine_gets_a_Splashtop_computer_of_the_same_name_only_with_the_same_MAC_address()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        const string mac = "3C:52:82:11:22:33";
        var agent = new SourceRecord
        {
            Source = SourceKind.PushAgent, RecordId = Guid.NewGuid().ToString(), LastSeen = now,
            Ids = new Identifiers { Hostname = "PC-NOT-IN-TOPDESK", Serial = "SER-NOT-IN-TOPDESK", Manufacturer = "HP" },
            Adapters = [new NetworkAdapter(mac, AdapterType.Ethernet, BusType.Pci, true)],
        };
        await p.QueryAsync(async db => { var s = await RecordStore.UpsertAsync(db, PushIngest.IntegrationId, [agent], false, true, new MatchSettings(), now, default); await db.SaveChangesAsync(); return s; });
        var byName = Computer("st-name", "PC-NOT-IN-TOPDESK", null, now);
        var withMac = Computer("st-mac", "PC-NOT-IN-TOPDESK", null, now) with { Adapters = [new NetworkAdapter(mac)] };
        var stored = await StoreAndRunAsync(p, now, byName, withMac);

        var cluster = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.RecordId == agent.RecordId).Select(r => r.ClusterId).SingleAsync());
        Assert.NotNull(cluster);
        Assert.Equal(cluster, stored["st-mac"].ClusterId);
        Assert.NotEqual(cluster, stored["st-name"].ClusterId);
    }

    [Fact]
    public async Task The_same_name_waits_for_a_decision_and_the_serial_number_links()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await DeviceAsync(p);
        var now = DateTimeOffset.UtcNow;

        var r = (await StoreAndRunAsync(p, now, Computer("st-x1", d.Host, null, now)))["st-x1"];
        Assert.Equal(("Candidate", (Guid?)null), (r.MatchOutcome, r.DeviceId));
        Assert.True(await p.QueryAsync(db => db.MatchCandidates.AnyAsync(c => c.SourceRecordEntityId == r.Id && c.Status == "open")));

        // The alerts are sentences for people, and name the asset.
        var alerts = await p.QueryAsync(db => db.Alerts.AsNoTracking().ToListAsync());
        Assert.DoesNotContain(alerts, a => a.Details.Contains('{') || a.Details.Contains("Details:"));
        Assert.Contains("Only the name matches, please confirm. Possible asset: ", alerts.Single(a => a.DedupKey == $"hostname:{Source}:st-x1").Details);

        // A link by name from an earlier version is taken back.
        await p.QueryAsync(db => db.SourceRecords.Where(x => x.Id == r.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.DeviceId, d.Id).SetProperty(x => x.MatchOutcome, "Linked").SetProperty(x => x.MatchMethod, "HostnameScored")));
        r = (await StoreAndRunAsync(p, now, Computer("st-x1", d.Host, null, now)))["st-x1"];
        Assert.Equal(("Candidate", (Guid?)null, false), (r.MatchOutcome, r.DeviceId, r.IsWeakLink));

        // A confirmed one stays.
        Assert.True((await p.Resolution.BindAsync(r.Id, d.Id, "test")).Ok);
        r = (await StoreAndRunAsync(p, now, Computer("st-x1", d.Host, null, now)))["st-x1"];
        Assert.Equal(((Guid?)d.Id, "Manual"), (r.DeviceId, r.MatchMethod));

        var bySerial = (await StoreAndRunAsync(p, now, Computer("st-x1", d.Host, null, now), Computer("st-x2", "other-name", d.Serial, now)))["st-x2"];
        Assert.Equal(((Guid?)d.Id, "Serial"), (bySerial.DeviceId, bySerial.MatchMethod));
    }

    [Fact]
    public async Task The_same_name_and_mac_address_link_and_stay_linked()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await DeviceAsync(p);
        var now = DateTimeOffset.UtcNow;
        var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == d.Id && r.Source == "Intune" && !r.IsDeleted).Select(r => r.NormalizedJson).FirstAsync());
        var mac = Json.Read<SourceRecord>(json).Adapters[0].Mac;
        var computer = Computer("st-x1", d.Host, null, now) with { Adapters = [new NetworkAdapter(mac)] };

        DateTimeOffset? boundAt = null;
        for (var run = 0; run < 3; run++)
        {
            var r = (await StoreAndRunAsync(p, now, computer))["st-x1"];
            Assert.Equal(("Linked", (Guid?)d.Id, "NameAndMac", false), (r.MatchOutcome, r.DeviceId, r.MatchMethod, r.IsWeakLink));
            boundAt ??= r.BoundAt;
            Assert.Equal(boundAt, r.BoundAt);
        }
    }

    [Fact]
    public async Task Duplicates_raise_one_alert_and_do_not_take_turns()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await DeviceAsync(p);
        var now = DateTimeOffset.UtcNow;
        async Task<string> InUseAsync(double a, double b)
        {
            var r = await StoreAndRunAsync(p, now, Computer("st-a", "nb-a", d.Serial, now.AddDays(a)), Computer("st-b", "nb-b", d.Serial, now.AddDays(b)));
            Assert.All(r.Values, x => Assert.Equal(d.Id, x.DeviceId));
            return Assert.Single(r.Values, x => x.SupersededBy == null).RecordId;
        }

        Assert.Equal("st-a", await InUseAsync(-20, -21));
        Assert.Equal("st-a", await InUseAsync(-20, -15)); // the other one is online now: no change
        Assert.Equal("st-a", await InUseAsync(-14, -15));
        Assert.Equal("st-b", await InUseAsync(-14, -1)); // seen for more than a week longer
        Assert.Equal("st-b", await InUseAsync(0, -1));

        var alert = Assert.Single(await p.QueryAsync(db => db.Alerts.AsNoTracking().Where(x => x.Type == "DuplicateSerial").ToListAsync()));
        Assert.Equal(("open", (Guid?)d.Id), (alert.Status, alert.DeviceId));
        Assert.Contains("nb-b (ID st-b", alert.Details);
        Assert.Equal(1, alert.OccurrenceCount);

        await StoreAndRunAsync(p, now, Computer("st-b", "nb-b", d.Serial, now));
        await StoreAndRunAsync(p, now, Computer("st-b", "nb-b", d.Serial, now));
        Assert.Equal("resolved", await p.QueryAsync(db => db.Alerts.Where(x => x.Type == "DuplicateSerial").Select(x => x.Status).SingleAsync()));
    }

    [Fact]
    public async Task An_offline_computer_is_not_dated_back_to_its_inventory()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await StoreAndRunAsync(p, now, Computer("st-x1", "nb-x", null, now));
        var r = (await StoreAndRunAsync(p, now, Computer("st-x1", "nb-x", null, now.AddDays(-270))))["st-x1"];
        Assert.Equal(now.ToUnixTimeSeconds(), r.LastSeenAt!.Value.ToUnixTimeSeconds());
        Assert.Equal(now.ToUnixTimeSeconds(), Json.Read<SourceRecord>(r.NormalizedJson).LastSeen!.Value.ToUnixTimeSeconds());
    }
}
