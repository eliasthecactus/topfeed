using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The pending list: what TopFeed would change in TOPdesk now, one entry per change, not per run.</summary>
[Collection("pipeline")]
public sealed class PendingChangesTests
{
    [Fact]
    public async Task Dry_run_lists_each_change_once_and_keeps_it_across_runs()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var first = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().ToDictionaryAsync(x => x.Key));
        Assert.NotEmpty(first);
        Assert.All(first.Values, x => Assert.Equal("Dry", x.State));
        Assert.Contains(first.Values, x => x.Kind == nameof(WriteKind.TopdeskFieldUpdate));
        Assert.Contains(first.Values, x => x.Kind == nameof(WriteKind.TopdeskSoftwareAssetCreate));
        // E-mails and incidents are events, not changes: they stay in the run history only.
        Assert.DoesNotContain(first.Values, x => x.Kind is nameof(WriteKind.Email) or nameof(WriteKind.TopdeskIncident));

        // A quiet run and a full re-merge both leave the same list, with the same "since".
        await p.RunAsync();
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        var again = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().ToDictionaryAsync(x => x.Key));
        Assert.Equal(first.Keys.Order(), again.Keys.Order());
        Assert.All(again, kv => Assert.Equal(first[kv.Key].Since, kv.Value.Since));
    }

    [Fact]
    public async Task Going_live_writes_what_is_pending_at_the_next_run()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var fields = await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Kind == nameof(WriteKind.TopdeskFieldUpdate)));
        Assert.True(fields > 0);

        await GoLiveAsync(p);
        await p.RunAsync();

        // No daily re-merge needed: every pending device change is written in this run.
        Assert.Equal(fields, p.Topdesk.Writes.Count(w => w.Kind == "update"));
        Assert.Equal(0, await p.QueryAsync(db => db.PendingChanges.CountAsync()));
    }

    [Fact]
    public async Task A_kind_kept_in_dry_run_stays_on_the_list_and_the_rest_is_written()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await GoLiveAsync(p, keep: [WriteKind.TopdeskFieldUpdate]);
        await p.RunAsync();

        var left = await p.QueryAsync(db => db.PendingChanges.Select(x => x.Kind).Distinct().ToListAsync());
        Assert.Equal([nameof(WriteKind.TopdeskFieldUpdate)], left);
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "update");
    }

    [Fact]
    public async Task A_change_made_in_TOPdesk_by_hand_leaves_the_list_at_the_next_run()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var change = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().FirstAsync(x => x.Kind == nameof(WriteKind.TopdeskFieldUpdate)));
        var asset = await p.QueryAsync(db => db.Devices.Where(d => d.Id == change.DeviceId).Select(d => d.TopdeskAssetId).SingleAsync());

        // Someone enters the values in TOPdesk: nothing is left to change for this device.
        var after = Json.Read<Dictionary<string, string?>>(change.After!);
        await p.Topdesk.UpdateAssetAsync(asset, after, CancellationToken.None);
        await p.RunAsync();

        Assert.False(await p.QueryAsync(db => db.PendingChanges.AnyAsync(x => x.Key == change.Key)));
    }

    private static async Task GoLiveAsync(Pipeline p, List<WriteKind>? keep = null)
    {
        await p.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false, Kinds = keep ?? [] }, "admin");
        await p.QueryAsync(db => db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, false)));
    }
}
