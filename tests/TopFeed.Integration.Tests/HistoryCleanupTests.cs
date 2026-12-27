using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class HistoryCleanupTests
{
    private static async Task AgeAsync(Pipeline p, int days)
    {
        var old = DateTimeOffset.UtcNow.AddDays(-days);
        await p.QueryAsync(db => db.SyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.FinishedAt, old)));
        await p.QueryAsync(db => db.PlannedActions.ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, old)));
        await p.QueryAsync(db => db.FieldHistory.ExecuteUpdateAsync(s => s.SetProperty(h => h.At, old)));
    }

    private static Task<bool> HasRunAsync(Pipeline p, Guid id) => p.QueryAsync(db => db.SyncRuns.AnyAsync(r => r.Id == id));
    private static Task<bool> HasActionsAsync(Pipeline p) => p.QueryAsync(db => db.PlannedActions.AnyAsync(a => a.CreatedAt < DateTimeOffset.UtcNow.AddDays(-1)));
    private static Task<bool> HasFieldsAsync(Pipeline p) => p.QueryAsync(db => db.FieldHistory.AnyAsync(h => h.At < DateTimeOffset.UtcNow.AddDays(-1)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the default mode: a cleanup that waits for the first live run never comes there
    public async Task Old_history_goes_on_schedule_live_and_in_dry_run(bool live)
    {
        await using var p = await Pipeline.CreateAsync(live);
        var first = await p.RunAsync();
        await AgeAsync(p, 100);
        Assert.True(await HasActionsAsync(p));

        await p.RunAsync(); // a manual run removes nothing
        Assert.True(await HasRunAsync(p, first.RunId));

        var scheduled = await p.Orchestrator.RunAsync("scheduled");
        Assert.Equal("ok", scheduled.Status);
        Assert.Contains("Old history removed", scheduled.Summary);
        Assert.False(await HasRunAsync(p, first.RunId));
        Assert.False(await HasActionsAsync(p));
        Assert.True(await HasFieldsAsync(p)); // 180 days
        Assert.True(await p.QueryAsync(db => db.ConfigAudit.AnyAsync()));

        await AgeAsync(p, 181);
        await p.Orchestrator.RunAsync("scheduled");
        Assert.False(await HasFieldsAsync(p));
    }

    [Fact]
    public async Task Zero_keeps_everything()
    {
        await using var p = await Pipeline.CreateAsync();
        p.Configuration["Safety:HistoryDays"] = "0";
        var first = await p.RunAsync();
        await AgeAsync(p, 4000);
        await p.Orchestrator.RunAsync("scheduled");
        Assert.True(await HasRunAsync(p, first.RunId));
        Assert.True(await HasActionsAsync(p));
        Assert.True(await HasFieldsAsync(p));
    }

    [Fact]
    public async Task Records_no_source_reports_any_more_go_after_a_year()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        var ids = await p.QueryAsync(db => db.SourceRecords.OrderBy(r => r.Id).Select(r => r.Id).Take(5).ToListAsync());
        var (gone, recent, reported, replacement, replaced) = (ids[0], ids[1], ids[2], ids[3], ids[4]);
        Task Set(Guid id, bool deleted, int days, Guid? by = null) => p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.IsDeleted, deleted).SetProperty(r => r.LastReceivedAt, now.AddDays(-days)).SetProperty(r => r.SupersededBy, by)));
        await Set(gone, true, 400);
        await Set(recent, true, 300);
        await Set(reported, false, 400);
        await Set(replacement, true, 400);
        await Set(replaced, false, 1, replacement);

        await using var db = await p.DbFactory.CreateDbContextAsync();
        var removed = await HistoryCleanup.RunAsync(db, HistoryLimits.From(null), now, default);
        Assert.Equal(1, removed.Records);
        var left = await p.QueryAsync(x => x.SourceRecords.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync());
        Assert.DoesNotContain(gone, left);
        Assert.Equal(4, left.Count);
    }

    [Fact]
    public async Task Trends_go_after_their_own_limit()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        var day = Infrastructure.Reporting.TrendRecorder.DayOf(now);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        db.TrendCounts.Add(new TrendCountEntity { Day = day.AddDays(-1200), Measure = "Source", Value = "old", Count = 1 });
        db.TrendCounts.Add(new TrendCountEntity { Day = day.AddDays(-1000), Measure = "Source", Value = "kept", Count = 1 });
        await db.SaveChangesAsync();
        Assert.Equal(1, (await HistoryCleanup.RunAsync(db, HistoryLimits.From(null), now, default)).Trends);
        Assert.True(await db.TrendCounts.AnyAsync(t => t.Value == "kept"));
    }

    [Theory]
    [InlineData(null, null, 90, 180)]
    [InlineData("30", null, 30, 30)]   // set before the field history had its own value: still one value for both
    [InlineData("0", null, 0, 0)]
    [InlineData("30", "60", 30, 60)]
    [InlineData("-1", "x", 90, 180)]
    public void Limits_come_from_the_configuration(string? history, string? fields, int runDays, int fieldDays)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Safety:HistoryDays"] = history, ["Safety:FieldHistoryDays"] = fields }).Build();
        var limits = HistoryLimits.From(config);
        Assert.Equal((runDays, fieldDays), (limits.RunDays, limits.FieldDays));
    }
}
