using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// How long history is kept, in days; 0 keeps it for good (spec 12). An installation that set <c>Safety:HistoryDays</c>
/// before the field history had a value of its own keeps the one value for both.
/// </summary>
/// <param name="RunDays">Finished sync runs and the actions they planned or made.</param>
/// <param name="FieldDays">Old and new values of device fields.</param>
/// <param name="DeletedRecordDays">Records a source no longer reports.</param>
/// <param name="TrendDays">Numbers for reports over time. They name no device or person, so they are kept longest.</param>
internal sealed record HistoryLimits(int RunDays, int FieldDays, int DeletedRecordDays, int TrendDays)
{
    internal const int MaxDays = 36500;

    internal static HistoryLimits From(IConfiguration? config)
    {
        int? Days(string key) =>
            int.TryParse(config?["Safety:" + key], out var value) && value is >= 0 and <= MaxDays ? value : null;
        var runs = Days("HistoryDays");
        return new(runs ?? 90, Days("FieldHistoryDays") ?? runs ?? 180, Days("DeletedRecordDays") ?? 365, Days("TrendDays") ?? 1095);
    }
}

/// <summary>What one cleanup removed.</summary>
internal sealed record HistoryRemoved(int Runs, int Actions, int Fields, int Records, int Trends)
{
    internal bool Any => Runs + Actions + Fields + Records + Trends > 0;
    public override string ToString() => string.Join(", ", new[]
    {
        (Runs, "run(s)"), (Actions, "action(s)"), (Fields, "field change(s)"), (Records, "record(s) no source reports any more"), (Trends, "trend row(s)"),
    }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"));
}

/// <summary>
/// Deletes history older than its limit. It only touches TopFeed's own database, so it also runs in dry run and while
/// writes are paused: an installation that stays in dry run would otherwise grow without end. The settings audit,
/// pending changes and alerts are not history in this sense and stay.
/// </summary>
internal static class HistoryCleanup
{
    internal static async Task<HistoryRemoved> RunAsync(TopFeedDbContext db, HistoryLimits limits, DateTimeOffset now, CancellationToken ct)
    {
        int runs = 0, actions = 0, fields = 0, records = 0, trends = 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (limits.RunDays > 0)
        {
            var since = now.AddDays(-limits.RunDays);
            actions = await db.PlannedActions.Where(x => x.CreatedAt < since).ExecuteDeleteAsync(ct);
            runs = await db.SyncRuns.Where(x => x.FinishedAt < since).ExecuteDeleteAsync(ct);
        }
        if (limits.FieldDays > 0)
        {
            var since = now.AddDays(-limits.FieldDays);
            fields = await db.FieldHistory.Where(x => x.At < since).ExecuteDeleteAsync(ct);
        }
        if (limits.DeletedRecordDays > 0)
        {
            var since = now.AddDays(-limits.DeletedRecordDays);
            // A record that took the place of one still reported stays: without it that one would count as in use again.
            // SQL, because the row also holds the software report (an entity of its own), which ExecuteDelete refuses.
            records = await db.Database.ExecuteSqlAsync($"""
                delete from source_records r where r.is_deleted and r.last_received_at < {since}
                    and not exists (select 1 from source_records x where x.superseded_by = r.id and not x.is_deleted)
                """, ct);
        }
        if (limits.TrendDays > 0)
        {
            var since = Reporting.TrendRecorder.DayOf(now.AddDays(-limits.TrendDays));
            var week = Reporting.TrendRecorder.WeekOf(since);
            trends = await db.TrendCounts.Where(t => t.Day < since).ExecuteDeleteAsync(ct)
                     + await db.SoftwareTrends.Where(t => t.Week < week).ExecuteDeleteAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(runs, actions, fields, records, trends);
    }
}
