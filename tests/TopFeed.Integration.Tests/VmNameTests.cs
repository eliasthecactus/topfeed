using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

/// <summary>A virtual machine without VMware Tools: vCenter knows its name and its serial number, but no hostname.</summary>
[Collection("pipeline")]
public sealed class VmNameTests
{
    private const string Name = "Appliance (old)", Serial = "VMWARE422A3B4C5D6E7F8091A2B3C4D5E6F708";

    [Fact]
    public async Task A_virtual_machine_without_a_hostname_is_called_by_its_name_in_vCenter()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();

        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Serial == Serial));
        Assert.Null(record.Hostname);
        Assert.Equal("serial number not found, and no hostname reported", record.MatchReason);
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Id == record.ClusterId));
        Assert.Null(cluster.Hostname); // the name is for people: matching must not take it for the hostname
        Assert.Contains($"\"{Name}\"", cluster.DetailsJson);
        Assert.Equal(new Dictionary<Guid, string> { [record.Id] = Name }, await p.QueryAsync(db => VmNames.OfAsync(db.SourceRecords.Where(r => r.ClusterId == cluster.Id))));
        // Active Directory has no such name.
        Assert.Empty(await p.QueryAsync(db => VmNames.OfAsync(db.SourceRecords.Where(r => r.Source == nameof(SourceKind.ActiveDirectory)))));
        // Its asset is called like the machine, but gets no hostname from it: that would be a guess.
        var (name, _, fields) = await p.Resolution.ProposeAssetAsync(cluster.Id);
        Assert.Equal(Name.ToUpperInvariant(), name);
        Assert.DoesNotContain("hostname", fields.Keys);

        // The alert, once the machine is known for longer than the grace period.
        await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.FirstSeenAt, DateTimeOffset.UtcNow.AddDays(-60))));
        await p.RunAsync();
        var alert = await p.QueryAsync(db => db.Alerts.AsNoTracking().SingleAsync(a => a.DedupKey == "unknown:" + cluster.ClusterKey));
        Assert.Equal($"Unknown device {Name}", alert.Title);
        Assert.Contains($"Serial: {Serial}.", alert.Details);
        Assert.Contains($"VM name: {Name}.", alert.Details);
    }

    [Fact]
    public async Task Creating_several_machines_at_once_uses_the_same_name()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Serial == Serial));
        var (name, template, fields) = await p.Resolution.ProposeAssetAsync(cluster.Id);
        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template!.Key, name, fields, "test");
        Assert.True(result.Ok, result.Message);
        Assert.Contains(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload.GetValueOrDefault("@name") == Name.ToUpperInvariant());

        // The next sync links the machine to the new asset by its serial number.
        await p.RunAsync();
        var device = await p.QueryAsync(db => db.SourceRecords.Where(r => r.Serial == Serial).Join(db.Devices, r => r.DeviceId, d => d.Id, (_, d) => d).AsNoTracking().SingleAsync());
        Assert.Equal(Name.ToUpperInvariant(), device.TopdeskName);
    }

    [Fact]
    public async Task A_conflict_of_such_a_machine_names_it_too()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // Two assets in TOPdesk have the serial number of the virtual machine.
        var taken = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Source == nameof(SourceKind.VCenter) && r.DeviceId != null && r.Serial != null)
            .OrderBy(r => r.RecordId).Select(r => r.DeviceId!.Value).Take(2).ToListAsync());
        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Serial == Serial));
        await p.QueryAsync(db =>
        {
            db.MatchCandidates.Add(new MatchCandidateEntity
            {
                Id = Guid.CreateVersion7(), SourceRecordEntityId = record.Id, Outcome = nameof(MatchOutcome.Conflict), Reason = "serial belongs to more than one device",
                CandidatesJson = Json.Write(new { ConflictingDevices = taken, Candidates = Array.Empty<object>(), Hints = Array.Empty<string>() }), CreatedAt = DateTimeOffset.UtcNow,
            });
            return db.SaveChangesAsync();
        });
        await p.RunAsync();
        Assert.Contains(await p.QueryAsync(db => db.Alerts.AsNoTracking().Where(a => a.Type == "MatchConflict").Select(a => a.Title).ToListAsync()), t => t == $"Matching conflict: {Name} (VCenter)");
    }
}
