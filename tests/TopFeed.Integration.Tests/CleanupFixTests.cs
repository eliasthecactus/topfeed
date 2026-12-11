using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class CleanupFixTests
{
    [Fact]
    public async Task A_resolved_unknown_device_group_is_reopened_instead_of_duplicated()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, "ad-extra",
                [new SourceRecord { Source = SourceKind.ActiveDirectory, RecordId = "ad-orphan", LastSeen = now, Ids = new Identifiers { Hostname = "pc-orphan" } }],
                true, true, new MatchSettings(), now, default);
            await db.SaveChangesAsync();
        }
        await p.RunAsync();
        var cluster = await p.QueryAsync(db => db.UnknownClusters.SingleAsync(c => c.Hostname == "pc-orphan"));
        await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Resolved, true)));

        // The record is matched again (rules saved) and still has no device: the same group comes back.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.RecordId == "ad-orphan").ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true)));
        await p.RunAsync();

        var rows = await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Hostname == "pc-orphan").ToListAsync());
        var row = Assert.Single(rows);
        Assert.Equal(cluster.Id, row.Id);
        Assert.False(row.Resolved);
    }

    [Fact]
    public async Task A_muted_alert_resolves_when_its_problem_is_gone()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var id = Guid.CreateVersion7();
        await p.QueryAsync(db =>
        {
            db.Alerts.Add(new AlertEntity
            {
                Id = id, Type = "UnknownDevice", DedupKey = "unknown:gone-for-good", Title = "Gone", Status = "suppressed",
                SuppressedUntil = DateTimeOffset.UtcNow.AddDays(5), FirstRaisedAt = DateTimeOffset.UtcNow.AddDays(-1), LastRaisedAt = DateTimeOffset.UtcNow.AddDays(-1),
            });
            return db.SaveChangesAsync();
        });
        await p.RunAsync();
        var a = await p.QueryAsync(db => db.Alerts.SingleAsync(x => x.Id == id));
        Assert.Equal("resolved", a.Status);
    }

    [Fact]
    public async Task Hardware_changed_closes_once_topdesk_has_the_reported_serial()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A record linked by serial number: TOPdesk already has the serial the record reports.
        var rec = await p.QueryAsync(db => db.SourceRecords
            .Where(r => r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.Serial != null && r.MatchMethod == "Serial")
            .OrderBy(r => r.RecordId).FirstAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == rec.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.HardwareChanged, true)));

        await p.RunAsync();

        Assert.False(await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == rec.Id).Select(r => r.HardwareChanged).SingleAsync()));
        Assert.False(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.Type == "HardwareChange" && a.Status == "open" && a.DeviceId == rec.DeviceId)));
    }

    [Fact]
    public async Task Integration_rules_are_enforced_when_saving()
    {
        await using var p = await Pipeline.CreateAsync();
        var store = p.Services.GetRequiredService<IntegrationStore>();
        Task Save(string id, IntegrationType type, bool fake = false) =>
            store.SaveAsync(new IntegrationEntity { Id = id, Type = type.ToString(), Name = id, Enabled = true, UseFake = fake, IntervalMinutes = 60 }, new Dictionary<string, string>(), "test");

        // TOPdesk and the push agent exist once; a push agent always has the fixed ID.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save("topdesk-2", IntegrationType.Topdesk));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save("agents", IntegrationType.PushAgent));
        // The type of an existing integration cannot change.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save("intune", IntegrationType.CrowdStrike));
        // Other types can be added several times.
        await Save("vcenter-2", IntegrationType.VCenter);
        // Demo data cannot be switched on in production.
        store.FakeAllowed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save("vcenter-3", IntegrationType.VCenter, fake: true));
        await Save("vcenter-3", IntegrationType.VCenter);
    }

    [Fact]
    public async Task Software_writes_wait_while_the_sources_behind_them_are_in_dry_run()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await db.Integrations.Where(i => i.Type != nameof(IntegrationType.Topdesk)).ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, true));

        await p.RunAsync();

        var software = await p.QueryAsync(db => db.PlannedActions
            .Where(a => a.Kind == "TopdeskSoftwareAssetCreate" || a.Kind == "TopdeskSoftwareGrid").Select(a => a.Status).ToListAsync());
        Assert.NotEmpty(software);
        Assert.All(software, s => Assert.Equal("Planned", s));
    }

    [Theory]
    [InlineData("2026-12-11", 2026, 12, 11)]
    [InlineData("2026-12-11 00:00", 2026, 12, 11)]
    [InlineData("2026-12-10T23:30:00.000+0000", 2026, 12, 11)] // TOPdesk timestamp, midnight-crossing in Zurich (CET)
    [InlineData("2026-12-11T10:00:00+01:00", 2026, 12, 11)]
    public void Mute_dates_are_read_as_local_dates(string value, int y, int m, int d)
    {
        if (LocalTime.Zone.Id is not ("Europe/Zurich" or "W. Europe Standard Time")) return; // expectations assume Zurich
        Assert.Equal(new DateOnly(y, m, d), LocalTime.ParseDate(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tomorrow")]
    public void Unreadable_mute_dates_are_ignored(string? value) => Assert.Null(LocalTime.ParseDate(value));
}
