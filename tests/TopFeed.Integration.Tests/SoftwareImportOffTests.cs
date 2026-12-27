using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Model;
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
            // In use: software only on an archived or ignored device gets no asset, so nothing would wait.
            var device = await db.SourceRecords.Where(r => r.IntegrationId == "crowdstrike" && !r.IsDeleted && !r.IsWeakLink
                    && db.Devices.Any(d => d.Id == r.DeviceId && !d.TopdeskArchived && !d.IgnoreDynamicSync))
                .OrderBy(r => r.Id).Select(r => r.DeviceId!.Value).FirstAsync();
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

    [Theory]
    [InlineData(false)] // the integration is disabled
    [InlineData(true)]  // it is read, and that fails
    public async Task Switching_the_import_off_works_while_the_source_is_not_read(bool enabled)
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await EnableAsync(p, false);
        await ImportAsync(p, on: true);
        // The last list the source sent, as it stays on its record.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var record = await db.SourceRecords.Where(r => r.IntegrationId == "crowdstrike" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null)
                .OrderBy(r => r.Id).FirstAsync();
            db.SourceRecordSoftware.Add(new SourceRecordSoftwareEntity
            {
                Id = record.Id, SoftwareJson = Json.Write(new SoftwareReport([new SoftwareItem("Falcon Tool", "1.0", "Example")], IsComplete: true)),
            });
            (await db.Devices.SingleAsync(d => d.Id == record.DeviceId)).Dirty = true;
            await db.SaveChangesAsync();
        }
        await p.Orchestrator.RunAsync("manual");
        Assert.Equal(1, await LeftAsync(p));

        await ImportAsync(p, on: false);
        await EnableAsync(p, enabled);
        if (enabled) p.EmptySources.Add("crowdstrike"); // refused, so the source counts as not read
        await p.Orchestrator.RunAsync("manual");
        Assert.Equal(0, await LeftAsync(p));

        // The devices are not merged again and again for it.
        var next = await p.Orchestrator.RunAsync("manual");
        Assert.Contains("Devices merged: 0", next.Summary);
    }

    private static async Task EnableAsync(Pipeline p, bool on)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        (await db.Integrations.SingleAsync(i => i.Id == "crowdstrike")).Enabled = on;
        await db.SaveChangesAsync();
    }
}
