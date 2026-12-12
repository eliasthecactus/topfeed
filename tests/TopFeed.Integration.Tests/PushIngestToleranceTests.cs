using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>
/// Payloads reach <see cref="PushIngest"/> also without the checks of the HTTP endpoint (the queue, held inventory of an
/// approved request): lists that are null and null entries in lists must not stop it.
/// </summary>
[Collection("pipeline")]
public sealed class PushIngestToleranceTests
{
    private static string Payload(Guid agent, DateTimeOffset collectedAt, string hostname, string rest) =>
        $$"""{"schemaVersion":"1.0","agentId":"{{agent}}","collectedAt":"{{collectedAt:O}}","hostname":"{{hostname}}"{{rest}}}""";

    [Fact]
    public void Null_lists_count_as_empty_and_null_entries_are_skipped()
    {
        var agent = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);

        var bare = Json.Read<PushPayload>(Payload(agent, at, "TOL-01", ""","networkAdapters":null,"software":null,"hardware":{"disks":null},"customValues":null"""));
        Assert.Null(bare.NetworkAdapters);
        Assert.Empty(PushIngest.Validate(bare));
        var record = PushIngest.ToRecord(bare, at);
        Assert.Empty(record.Adapters);
        Assert.Null(record.Software);
        Assert.Equal("TOL-01", record.Ids.Hostname);

        var holes = Json.Read<PushPayload>(Payload(agent, at, "TOL-02", """
            ,"hardware":{"ramMb":8192,"disks":[null,{"sizeGb":256},null,{"sizeGb":512}]}
            ,"networkAdapters":[null,{"mac":"AA:BB:CC:00:11:22","ips":[null,"10.1.2.3"]},{"mac":null}]
            ,"softwareInventoryComplete":true,"software":[null,{"name":"Contoso Planner","version":"3.1"},{"name":null}]
            """));
        // The HTTP endpoint still refuses such a payload; Validate reports it without failing.
        Assert.Contains("NetworkAdapters[0]", PushIngest.Validate(holes).Keys);
        Assert.Contains("Software[0]", PushIngest.Validate(holes).Keys);
        record = PushIngest.ToRecord(holes, at);
        Assert.Equal("768", record.Field(TopFeed.Core.Model.FieldKeys.DiskTotalGb));
        Assert.Equal("10.1.2.3", record.Field(TopFeed.Core.Model.FieldKeys.IpAddress));
        var adapter = Assert.Single(record.Adapters);
        Assert.Equal("AA:BB:CC:00:11:22", adapter.Mac);
        Assert.Equal("Contoso Planner", Assert.Single(record.Software!.Items).Name);
    }

    [Fact]
    public async Task A_queued_payload_that_cannot_become_a_record_fails_alone()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        Guid tolerant = Guid.NewGuid(), nothing = Guid.NewGuid(), broken = Guid.NewGuid(), good = Guid.NewGuid();
        var rows = new (Guid Agent, string Json)[]
        {
            (nothing, "null"),
            (broken, """{"schemaVersion":"1.0","agentId":"not-a-guid"}"""),
            (tolerant, Payload(tolerant, now.AddMinutes(-5), "TOL-QUEUE-01", ""","networkAdapters":null,"hardware":{"disks":[null]},"software":[null]""")),
            (good, Payload(good, now.AddMinutes(-5), "TOL-QUEUE-02", ""","networkAdapters":[{"mac":"AA:BB:CC:00:11:33"}]""")),
        };
        await p.QueryAsync(db =>
        {
            var i = 0;
            foreach (var (agent, json) in rows)
                db.IngestQueue.Add(new IngestQueueEntity
                {
                    Id = Guid.CreateVersion7(), AgentId = agent.ToString(), CollectedAt = now.AddMinutes(-5), ReceivedAt = now.AddMinutes(-4).AddSeconds(i++),
                    PayloadJson = json,
                });
            return db.SaveChangesAsync();
        });

        await p.RunAsync();

        var queue = await p.QueryAsync(db => db.IngestQueue.AsNoTracking().ToDictionaryAsync(q => q.AgentId, q => q));
        Assert.Equal("failed", queue[nothing.ToString()].Status);
        Assert.Equal("failed", queue[broken.ToString()].Status);
        Assert.False(string.IsNullOrEmpty(queue[broken.ToString()].LastError));
        Assert.Equal("done", queue[tolerant.ToString()].Status);
        Assert.Equal("done", queue[good.ToString()].Status);
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.IntegrationId == PushIngest.IntegrationId).Select(r => r.RecordId).ToListAsync());
        Assert.Contains(tolerant.ToString(), stored);
        Assert.Contains(good.ToString(), stored);
        Assert.DoesNotContain(nothing.ToString(), stored);
        Assert.DoesNotContain(broken.ToString(), stored);
    }
}

/// <summary>Small follow-ups of the external review outside the queue.</summary>
[Collection("pipeline")]
public sealed class ExternalReviewLeftoverTests
{
    [Fact]
    public async Task Instances_creating_the_signing_key_together_use_the_same_one()
    {
        await using var p = await Pipeline.CreateAsync();
        var factory = p.Services.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
        var protector = p.Services.GetRequiredService<SecretProtector>();
        for (var round = 0; round < 3; round++)
        {
            var instances = Enumerable.Range(0, 4).Select(_ => new AgentSigning(factory, protector)).ToList();
            var keys = await Task.WhenAll(instances.Select(i => Task.Run(() => i.CurrentAsync())));
            Assert.Single(keys.Select(k => k.Id).Distinct());
            var stored = await p.QueryAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Key == AgentSigning.SettingKey));
            Assert.Equal(keys[0].Id, Assert.Single(Json.Read<AgentSigningState>(stored.ValueJson).Keys).Id);
            await p.QueryAsync(db => db.Settings.Where(s => s.Key == AgentSigning.SettingKey).ExecuteDeleteAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creating_an_asset_says_whether_TOPdesk_was_written(bool live)
    {
        await using var p = await Pipeline.CreateAsync(live);
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var computer = mapping.HardwareTemplates.First(t => t.Kind == Core.Classification.TemplateKind.Computer);
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().FirstAsync(c => !c.Resolved));
        var before = p.Topdesk.Writes.Count(w => w.Kind == "create");

        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, computer.Key, "NEW-EXEC-01",
            new Dictionary<string, string?> { ["serial"] = "SER-EXEC-01" }, "test");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(live, result.Executed);
        Assert.Equal(before + (live ? 1 : 0), p.Topdesk.Writes.Count(w => w.Kind == "create"));

        var missing = await p.Resolution.CreateAssetForClusterAsync(Guid.NewGuid(), computer.Key, "NEW-EXEC-02", new Dictionary<string, string?>(), "test");
        Assert.False(missing.Ok);
        Assert.False(missing.Executed);
    }
}
