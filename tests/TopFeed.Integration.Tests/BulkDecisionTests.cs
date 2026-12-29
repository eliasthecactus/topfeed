using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Matching;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>Several machines at once on the Devices page: linking to likely assets and creating assets.</summary>
[Collection("pipeline")]
public sealed class BulkDecisionTests
{
    private static MatchCandidateEntity Decision(string outcome, Guid[] conflicting, params CandidateScore[] candidates) => new()
    {
        Outcome = outcome, CandidatesJson = Json.Write(new { ConflictingDevices = conflicting, Candidates = candidates, Hints = Array.Empty<string>() }),
    };

    [Fact]
    public void Only_a_single_asset_can_be_confirmed_in_bulk_and_what_speaks_against_it_is_named()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        static CandidateScore Score(Guid id, int score, string? veto = null) => new(id, score, veto is null ? [] : [new Evidence(veto, "R", "A", 0, true)], veto);

        // Two records of a machine that point to the same asset: it counts once, with its best score.
        var same = MatchResolutionService.LikelyAsset([Decision("Candidate", [], Score(a, 15)), Decision("Candidate", [], Score(a, 35))]);
        Assert.Equal((a, 35, null), (same.Asset!.DeviceId, same.Asset.Score, same.RuledOut));
        // A ruled-out asset next to it does not matter.
        var clear = MatchResolutionService.LikelyAsset([Decision("Candidate", [], Score(a, 15), Score(b, 60, "serial"))]);
        Assert.Equal((a, null), (clear.Asset!.DeviceId, clear.RuledOut));
        // Ruled out for one record of the machine is ruled out for the machine. All rules are named, with what they compared.
        var against = MatchResolutionService.LikelyAsset([Decision("Candidate", [], Score(a, 50)), Decision("Candidate", [], Score(a, 20, "serial")), Decision("Candidate", [], Score(a, 10, "handover"))]);
        Assert.Equal((a, "the asset has another serial number, the asset was last seen long before this record first appeared"), (against.Asset!.DeviceId, against.RuledOut));
        Assert.Equal(["serial", "handover"], against.Asset.Evidence.Where(e => e.IsVeto).Select(e => e.Attribute));

        void Refused(string why, params MatchCandidateEntity[] decisions)
        {
            var (asset, reason, _) = MatchResolutionService.LikelyAsset(decisions);
            Assert.Null(asset);
            Assert.Equal(why, reason);
        }
        Refused("2 assets are possible", Decision("Candidate", [], Score(a, 50), Score(b, 5)));
        Refused("2 assets are possible", Decision("Candidate", [], Score(a, 50)), Decision("Candidate", [], Score(b, 50)));
        Refused("Points to several assets", Decision("Candidate", [], Score(a, 50)), Decision("Conflict", [a, b]));
        Refused("2 assets have the name, and rules exclude all of them", Decision("Candidate", [], Score(a, 50, "handover"), Score(b, 50, "serial")));
        Refused("No likely asset");
    }

    /// <summary>An unknown device with several records, for which one existing asset is likely.</summary>
    private static async Task<(UnknownClusterEntity Cluster, Guid Decision, Guid Device, List<Guid> Records)> LikelyAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var cluster = (await db.UnknownClusters.Where(c => !c.Resolved).ToListAsync())
            .OrderByDescending(c => db.SourceRecords.Count(r => r.ClusterId == c.Id)).First();
        var records = await db.SourceRecords.Where(r => r.ClusterId == cluster.Id && !r.IsDeleted).Select(r => r.Id).ToListAsync();
        Assert.True(records.Count > 1, "The demo data has no unknown device with several records.");
        await db.MatchCandidates.Where(c => records.Contains(c.SourceRecordEntityId)).ExecuteDeleteAsync();
        var device = await db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).OrderBy(d => d.TopdeskName).Select(d => d.Id).FirstAsync();
        var c = Decision("Candidate", [], new CandidateScore(device, 15, [], null));
        (c.Id, c.SourceRecordEntityId, c.CreatedAt) = (Guid.CreateVersion7(), records[0], DateTimeOffset.UtcNow);
        db.MatchCandidates.Add(c);
        await db.SaveChangesAsync();
        return (cluster, c.Id, device, records);
    }

    [Fact]
    public async Task Confirming_the_likely_asset_links_all_records_and_the_machine_is_no_longer_unknown()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var (cluster, decision, device, records) = await LikelyAsync(p);

        var result = await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "admin");

        Assert.True(result.Ok, result.Message);
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => records.Contains(r.Id)).AllAsync(r => r.DeviceId == device && r.MatchMethod == "Manual")));
        Assert.Equal("bound", await p.QueryAsync(db => db.MatchCandidates.Where(c => c.Id == decision).Select(c => c.Status).SingleAsync()));
        // Not only after the next sync: until then it would be listed as not in TOPdesk, ready to be created once more.
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
        // The same list confirmed a second time, by someone who still has it open.
        Assert.False((await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "other")).Ok);

        // A record unlinked again makes the machine unknown again in the next run.
        foreach (var id in records) Assert.True((await p.Resolution.UnbindAsync(id, "admin")).Ok);
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => records.Contains(r.Id)).AllAsync(r => db.UnknownClusters.Any(c => c.Id == r.ClusterId && !c.Resolved))));
    }

    [Fact]
    public async Task A_decision_that_changed_since_the_list_was_loaded_is_not_confirmed()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var (_, decision, device, records) = await LikelyAsync(p);
        // A sync found another possible asset for a second record of the machine.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var other = await db.Devices.Where(d => d.TopdeskReadAt != null && d.Id != device).Select(d => d.Id).FirstAsync();
            var c = Decision("Candidate", [], new CandidateScore(other, 40, [], null));
            (c.Id, c.SourceRecordEntityId, c.CreatedAt) = (Guid.CreateVersion7(), records[1], DateTimeOffset.UtcNow);
            db.MatchCandidates.Add(c);
            await db.SaveChangesAsync();
        }

        var result = await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "admin");

        Assert.False(result.Ok);
        Assert.False(await p.QueryAsync(db => db.SourceRecords.AnyAsync(r => records.Contains(r.Id) && r.DeviceId != null)));
    }

    [Fact]
    public async Task An_asset_a_rule_excludes_is_linked_only_for_the_reason_that_was_shown()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var (_, decision, device, records) = await LikelyAsync(p);
        var excluded = Json.Write(new
        {
            ConflictingDevices = Array.Empty<Guid>(), Hints = Array.Empty<string>(),
            Candidates = new[] { new CandidateScore(device, 0, [new Evidence("handover", "R", "A", 0, true)], "handover") },
        });
        await p.QueryAsync(db => db.MatchCandidates.Where(c => c.Id == decision).ExecuteUpdateAsync(s => s.SetProperty(c => c.CandidatesJson, excluded)));

        // Confirmed as an asset nothing speaks against, or for another reason: the list was older than the decision.
        Assert.False((await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "admin")).Ok);
        Assert.False((await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "admin", MatchText.RuledOut("serial"))).Ok);
        Assert.False(await p.QueryAsync(db => db.SourceRecords.AnyAsync(r => records.Contains(r.Id) && r.DeviceId != null)));

        var result = await p.Resolution.ConfirmLikelyAssetAsync([decision], device, "admin", MatchText.RuledOut("handover"));

        Assert.True(result.Ok, result.Message);
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => records.Contains(r.Id)).AllAsync(r => r.DeviceId == device && r.MatchReason!.Contains("although the asset was last seen long before"))));
        // The next run keeps it, although the rule still speaks against it.
        await p.RunAsync();
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => records.Contains(r.Id)).AllAsync(r => r.DeviceId == device && r.MatchMethod == "Manual")));
    }

    /// <summary>Unknown devices without an open decision: what the tab "Not in TOPdesk" lists.</summary>
    private static Task<List<UnknownClusterEntity>> NotInTopdeskAsync(Pipeline p) => p.QueryAsync(db => db.UnknownClusters.AsNoTracking()
        .Where(c => !c.Resolved && (c.Hostname != null || c.Serial != null)
            && !db.MatchCandidates.Any(m => m.Status == "open" && db.SourceRecords.Any(r => r.Id == m.SourceRecordEntityId && r.ClusterId == c.Id)))
        .OrderBy(c => c.ClusterKey).ToListAsync());

    private static Task<List<SyncRunEntity>> CreateRunsAsync(Pipeline p) =>
        p.QueryAsync(db => db.SyncRuns.AsNoTracking().Where(r => r.Job == "manual: create asset").ToListAsync());

    [Fact]
    public async Task Assets_for_several_unknown_devices_are_created_in_one_run_and_one_failure_does_not_stop_the_rest()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var (deciding, _, _, _) = await LikelyAsync(p);
        var clusters = await NotInTopdeskAsync(p);
        Assert.True(clusters.Count > 1, "The demo data has too few unknown devices.");
        Assert.DoesNotContain(clusters, c => c.Id == deciding.Id);
        var (client, calls) = CountingClient.For(p.Topdesk);
        p.TopdeskOverride = client;
        var writes = p.Topdesk.Writes.Count;
        var results = new Dictionary<Guid, ResolutionResult>();

        await p.Resolution.CreateProposedAssetsAsync([deciding.Id, .. clusters.Select(c => c.Id)], null, "admin", (id, r) => { results.Add(id, r); return Task.CompletedTask; });

        // A likely asset waits for a decision: creating the machine could create it twice.
        Assert.False(results[deciding.Id].Ok);
        Assert.Contains("needs a decision", results[deciding.Id].Message);
        Assert.All(clusters, c => Assert.True(results[c.Id] is { Ok: true, Executed: true }, results[c.Id].Message));
        Assert.Equal(clusters.Count, p.Topdesk.Writes.Skip(writes).Count(w => w.Kind == "create"));
        var ids = clusters.Select(c => c.Id).ToList();
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => ids.Contains(c.Id)).AllAsync(c => c.Resolved)));
        // One entry on the Sync runs page with all changes, not one per asset; the templates are read once.
        var run = Assert.Single(await CreateRunsAsync(p));
        Assert.Equal("partial", run.Status);
        Assert.NotNull(run.FinishedAt);
        Assert.Contains($"{clusters.Count} created", run.Summary);
        Assert.Equal(clusters.Count, await p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.RunId == run.Id && a.Status == "Executed")));
        Assert.Equal(1, calls.Count(nameof(ITopdeskClient.GetTemplatesAsync)));

        // The next sync links them to their assets and does not open them again.
        p.TopdeskOverride = null;
        await p.Orchestrator.RunAsync("manual");
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => ids.Contains(c.Id)).AllAsync(c => c.Resolved)));
    }

    [Fact]
    public async Task In_dry_run_the_assets_are_only_planned()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var clusters = await NotInTopdeskAsync(p);
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var writes = p.Topdesk.Writes.Count;
        var results = new List<ResolutionResult>();

        await p.Resolution.CreateProposedAssetsAsync(clusters.Select(c => c.Id).ToList(), mapping.HardwareTemplates.First(t => t.Name == "Computer").Key, "admin", (_, r) => { results.Add(r); return Task.CompletedTask; });

        Assert.Equal(clusters.Count, results.Count);
        Assert.All(results, r => Assert.True(r is { Ok: true, Executed: false }, r.Message));
        Assert.Equal(writes, p.Topdesk.Writes.Count);
        Assert.Equal(clusters.Count, (await NotInTopdeskAsync(p)).Count);
        var run = Assert.Single(await CreateRunsAsync(p));
        Assert.Equal("ok", run.Status);
        // The chosen template is used for all, whatever was proposed.
        Assert.True(await p.QueryAsync(db => db.PlannedActions.Where(a => a.RunId == run.Id).AllAsync(a => a.Status == "Planned" && a.Target == "new Computer asset")));
    }

    [Fact]
    public async Task An_Asset_ID_is_not_given_twice()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var clusters = (await NotInTopdeskAsync(p)).Take(3).ToList();
        Assert.Equal(3, clusters.Count);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            // The first has the name of an existing asset, the other two have the same name.
            var existing = await db.Devices.Where(d => d.TopdeskReadAt != null).Select(d => d.TopdeskName).FirstAsync();
            foreach (var (c, name) in new[] { (clusters[0], existing.ToLowerInvariant()), (clusters[1], "twin-01"), (clusters[2], "TWIN-01") })
                await db.UnknownClusters.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Hostname, name));
        }
        var writes = p.Topdesk.Writes.Count;
        var results = new List<ResolutionResult>();

        await p.Resolution.CreateProposedAssetsAsync(clusters.Select(c => c.Id).ToList(), null, "admin", (_, r) => { results.Add(r); return Task.CompletedTask; });

        Assert.Equal([false, true, false], results.Select(r => r.Ok));
        Assert.Contains("TOPdesk already has an asset", results[0].Message);
        Assert.Contains("Another machine of this selection", results[2].Message);
        Assert.Single(p.Topdesk.Writes.Skip(writes), w => w.Kind == "create");
    }

    [Fact]
    public async Task Stopping_ends_the_work_after_the_current_machine_and_closes_the_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var clusters = await NotInTopdeskAsync(p);
        var writes = p.Topdesk.Writes.Count;
        using var stop = new CancellationTokenSource();

        await p.Resolution.CreateProposedAssetsAsync(clusters.Select(c => c.Id).ToList(), null, "admin", (_, _) => { stop.Cancel(); return Task.CompletedTask; }, stop.Token);

        Assert.Single(p.Topdesk.Writes.Skip(writes), w => w.Kind == "create");
        Assert.Equal(clusters.Count - 1, (await NotInTopdeskAsync(p)).Count);
        var run = Assert.Single(await CreateRunsAsync(p));
        Assert.Equal("ok", run.Status);
        Assert.Contains($"{clusters.Count - 1} not done (stopped)", run.Summary);
    }

    [Fact]
    public async Task A_sync_that_starts_meanwhile_does_not_take_the_run_for_an_interrupted_one()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var clusters = (await NotInTopdeskAsync(p)).Take(2).ToList();
        string? during = null;

        await p.Resolution.CreateProposedAssetsAsync(clusters.Select(c => c.Id).ToList(), null, "admin", async (_, _) =>
        {
            if (during is not null) return;
            await p.Orchestrator.RunAsync("manual");
            during = Assert.Single(await CreateRunsAsync(p)).Status;
        });

        Assert.Equal("running", during);
        var run = Assert.Single(await CreateRunsAsync(p));
        Assert.Equal(("ok", null), (run.Status, run.Error));
    }

    /// <summary>Passes everything on and counts the calls by method.</summary>
    public class CountingClient : DispatchProxy
    {
        private ITopdeskClient _inner = null!;
        private readonly List<string> _calls = [];

        public int Count(string method) => _calls.Count(c => c == method);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _calls.Add(method!.Name);
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
        }

        public static (ITopdeskClient Client, CountingClient Calls) For(ITopdeskClient inner)
        {
            var client = Create<ITopdeskClient, CountingClient>();
            var calls = (CountingClient)(object)client;
            calls._inner = inner;
            return (client, calls);
        }
    }
}
