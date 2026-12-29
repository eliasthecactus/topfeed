using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TopFeed.Infrastructure.Sync;

public sealed record RunResult(Guid RunId, string Status, bool DryRun, string Summary);

/// <summary>
/// One full cycle: TOPdesk read → pull sources → push queue → matching → merge and write-back → software → alerts → notifications.
/// Only one cycle runs at a time: a semaphore within the process and a PostgreSQL advisory lock across processes.
/// The stages themselves are in <see cref="SyncRun"/>.
/// </summary>
public sealed class SyncOrchestrator(
    IDbContextFactory<TopFeedDbContext> dbFactory,
    IntegrationStore integrations,
    SettingsStore settings,
    ISourceAdapterFactory adapters,
    ITopdeskClientFactory topdeskFactory,
    INotificationDispatcher notifier,
    MatchResolutionService resolution,
    AgentEnrollmentService enrollments,
    ILogger<SyncOrchestrator> log,
    AssetCardKeys cardKeys,
    Warranties.WarrantyLookup warranties,
    Microsoft.Extensions.Configuration.IConfiguration? config = null)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public const string RemergeStateKey = "daily_remerge_state";

    public bool IsRunning => Gate.CurrentCount == 0;

    /// <summary>Where the sync running in this process is.</summary>
    public SyncProgress Progress { get; } = new();
    public const string StepSecondsKey = "sync_step_seconds";

    private const long SyncLockKey = 0x54_4F_50_46_45_45_44; // "TOPFEED"

    private static async Task<bool> AdvisoryLockAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("k", SyncLockKey);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <param name="onlyIntegrationId">Pull only this source (other sources are not fetched, everything else runs).</param>
    public async Task<RunResult> RunAsync(string trigger, string? onlyIntegrationId = null, CancellationToken ct = default)
    {
        if (!await Gate.WaitAsync(0, ct)) return new RunResult(Guid.Empty, "skipped", true, "another run is in progress");
        try
        {
            // Across processes (a second instance by mistake, scheduled and manual runs alike): a PostgreSQL advisory
            // lock held on its own connection for the duration of the run and released right after it.
            string cs;
            await using (var db = await dbFactory.CreateDbContextAsync(ct)) cs = db.Database.GetConnectionString()!;
            await using var lockConn = new NpgsqlConnection(cs);
            await lockConn.OpenAsync(ct);
            if (!await AdvisoryLockAsync(lockConn, "select pg_try_advisory_lock(@k)", ct))
                return new RunResult(Guid.Empty, "skipped", true, "another TopFeed instance is running a sync");
            try
            {
                return await new SyncRun(dbFactory, integrations, settings, adapters, topdeskFactory, notifier, resolution, enrollments, log, cardKeys, warranties, config,
                    Progress, trigger, onlyIntegrationId, ct).ExecuteAsync();
            }
            finally
            {
                try { await AdvisoryLockAsync(lockConn, "select pg_advisory_unlock(@k)", CancellationToken.None); }
                catch (Exception ex) { log.LogWarning(ex, "Releasing the sync lock failed; it is released when the connection closes"); }
            }
        }
        finally { Progress.Stop(); Gate.Release(); }
    }

    /// <summary>
    /// Does something that must not happen during a sync (a reset): waits for the running one, at most
    /// <paramref name="wait"/>, and lets no other start until it is done.
    /// </summary>
    internal async Task<T> ExclusiveAsync<T>(TimeSpan wait, Func<Task<T>> action, CancellationToken ct = default)
    {
        const string busy = "A sync is still running, so nothing was done. Wait until it has finished and try again.";
        var until = DateTimeOffset.UtcNow + wait;
        if (!await Gate.WaitAsync(wait, ct)) throw new InvalidOperationException(busy);
        try
        {
            string cs;
            await using (var db = await dbFactory.CreateDbContextAsync(ct)) cs = db.Database.GetConnectionString()!;
            await using var lockConn = new NpgsqlConnection(cs);
            await lockConn.OpenAsync(ct);
            while (!await AdvisoryLockAsync(lockConn, "select pg_try_advisory_lock(@k)", ct))
            {
                if (DateTimeOffset.UtcNow >= until) throw new InvalidOperationException(busy);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            try { return await action(); }
            finally
            {
                try { await AdvisoryLockAsync(lockConn, "select pg_advisory_unlock(@k)", CancellationToken.None); }
                catch (Exception ex) { log.LogWarning(ex, "Releasing the sync lock failed; it is released when the connection closes"); }
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>What went wrong, for the pages. A failed save only says "see the inner exception": the database's own message is shown then.</summary>
    internal static string Reason(Exception ex) => ex is DbUpdateException { InnerException: { } inner }
        ? "Saving to the database failed: " + (inner is Npgsql.PostgresException pg ? $"{pg.MessageText} ({pg.SqlState})" : inner.Message)
        : ex.Message;
}
