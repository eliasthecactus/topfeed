using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>Switching "includeSoftware" off takes back what the source had reported; a report that only failed does not.</summary>
[Collection("pipeline")]
public sealed class SoftwareImportOffTests
{
    private const int Count = 150; // more creates than one run may make without a review

    private static async Task ImportAsync(Pipeline p, bool on)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var e = await db.Integrations.SingleAsync(i => i.Id == "crowdstrike");
        e.SettingsJson = Json.Write(new Dictionary<string, string> { ["includeSoftware"] = on ? "true" : "false" });
        await db.SaveChangesAsync();
    }

    private static Task<int> LeftAsync(Pipeline p) => p.QueryAsync(db => db.DeviceSoftware.CountAsync(s => s.Source == "CrowdStrike"));
    private static Task<int> PendingAsync(Pipeline p) => p.QueryAsync(db => db.PendingChanges.CountAsync(c => c.Summary.Contains("Falcon Tool")));

    [Fact]
    public async Task Switching_the_import_off_removes_its_software_and_what_was_waiting_for_it()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await ImportAsync(p, on: true);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var device = await db.SourceRecords.Where(r => r.IntegrationId == "crowdstrike" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink).OrderBy(r => r.Id).Select(r => r.DeviceId!.Value).FirstAsync();
            for (var i = 0; i < Count; i++)
            {
                var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = $"name:|falcon tool {i}", DisplayName = $"Falcon Tool {i}", CreatedAt = DateTimeOffset.UtcNow };
                var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = "1.0", SourcesCsv = "CrowdStrike", CreatedAt = DateTimeOffset.UtcNow };
                db.AddRange(product, version, new DeviceSoftwareEntity { DeviceId = device, VersionId = version.Id, Source = "CrowdStrike", LastSeenAt = DateTimeOffset.UtcNow });
            }
            await db.SaveChangesAsync();
        }

        // The import is on and the source sends no list, as after a failed report: everything stays, the writes wait.
        await p.Orchestrator.RunAsync("manual");
        await p.Orchestrator.RunAsync("manual");
        var settings = p.Services.GetRequiredService<SettingsStore>();
        Assert.Equal(Count, await LeftAsync(p));
        Assert.True(await PendingAsync(p) >= Count);
        Assert.Contains($"{Count} creates", (await settings.GetAsync<WriteReview>(WriteReview.Setting)).Summary);

        await ImportAsync(p, on: false);
        await p.Orchestrator.RunAsync("manual");

        Assert.Equal(0, await LeftAsync(p));
        Assert.Equal(0, await PendingAsync(p));
        var review = await settings.GetAsync<WriteReview>(WriteReview.Setting);
        Assert.NotNull(review.Key); // still for a person to close, with the figures of now
        Assert.Contains(" 0 creates, 0 fewer installations", review.Summary);
        Assert.True(await p.QueryAsync(db => db.DeviceSoftware.AnyAsync(s => s.Source == "PushAgent")));
    }
}
