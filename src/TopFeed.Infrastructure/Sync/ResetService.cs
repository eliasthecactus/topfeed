using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TopFeed.Infrastructure.Sync;

/// <summary>What TopFeed stores now, shown before a reset and written to the audit log with it.</summary>
public sealed record ResetCounts(int Devices, int Records, int SoftwareVersions, int Alerts, int Runs, int Changes, int WaitingReports,
    int Topdesk, int Sources, int Agents, int EnrollmentKeys, int AuditEntries);

/// <summary>
/// Starts TopFeed again: only its data (with the groups chosen) or everything. Nothing is changed in TOPdesk. What belongs
/// to what is in <see cref="ResetCatalog"/>. A reset happens completely or not at all, and never while a sync runs.
/// </summary>
public sealed class ResetService(IDbContextFactory<TopFeedDbContext> dbFactory, SyncOrchestrator orchestrator, SettingsStore settings, ILogger<ResetService> log)
{
    public const string AuditArea = "reset";
    private const string EnrollmentScope = "ingest";
    private const string Topdesk = nameof(IntegrationType.Topdesk);

    /// <summary>How long a reset waits for a running sync.</summary>
    public TimeSpan Wait { get; set; } = TimeSpan.FromMinutes(10);

    public async Task<ResetCounts> CountAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await CountAsync(db, ct);
    }

    private static async Task<ResetCounts> CountAsync(TopFeedDbContext db, CancellationToken ct) => new(
        await db.Devices.CountAsync(ct),
        await db.SourceRecords.CountAsync(ct),
        await db.SoftwareVersions.CountAsync(ct),
        await db.Alerts.CountAsync(ct),
        await db.SyncRuns.CountAsync(ct),
        await db.PlannedActions.CountAsync(ct),
        await db.IngestQueue.CountAsync(q => q.Status == "pending", ct),
        await db.Integrations.CountAsync(i => i.Type == Topdesk, ct),
        await db.Integrations.CountAsync(i => i.Type != Topdesk, ct),
        await db.AgentEnrollments.CountAsync(e => e.Status == "approved", ct),
        await db.ApiKeys.CountAsync(k => k.Scope == EnrollmentScope && !k.Revoked, ct),
        await db.ConfigAudit.CountAsync(ct));

    /// <summary>
    /// Clears what TopFeed learned, and the settings of the groups in <paramref name="also"/>. Afterwards every integration
    /// is off and dry run is on, so nothing happens until an admin has looked at the settings.
    /// </summary>
    public async Task<ResetCounts> ResetDataAsync(IReadOnlyCollection<ResetGroup> also, string user, CancellationToken ct = default)
    {
        var groups = also.Where(g => g is not (ResetGroup.Data or ResetGroup.Kept)).Append(ResetGroup.Data).ToHashSet();
        var changed = new List<string> { SettingKeys.DryRun };
        var counts = await RunAsync(async db =>
        {
            var before = await CountAsync(db, ct);
            var now = DateTimeOffset.UtcNow;
            await TruncateAsync(db, ResetCatalog.Tables.Where(t => groups.Contains(t.Value)).Select(t => t.Key), restartIds: false, ct);
            // A product that is not tracked is a decision of an admin, kept with the other software rules.
            await db.SoftwareProducts.Where(p => !p.Excluded || groups.Contains(ResetGroup.Rules)).ExecuteDeleteAsync(ct);

            var keys = await db.Settings.Select(s => s.Key).ToListAsync(ct);
            var remove = keys.Where(k => ResetCatalog.GroupOf(k) is { } g && groups.Contains(g)).ToList();
            await db.Settings.Where(s => remove.Contains(s.Key)).ExecuteDeleteAsync(ct);
            changed.AddRange(remove);

            if (groups.Contains(ResetGroup.Topdesk)) await db.Integrations.Where(i => i.Type == Topdesk).ExecuteDeleteAsync(ct);
            if (groups.Contains(ResetGroup.Sources)) await db.Integrations.Where(i => i.Type != Topdesk).ExecuteDeleteAsync(ct);
            await db.Integrations.ExecuteUpdateAsync(s => s
                .SetProperty(i => i.Enabled, false)
                .SetProperty(i => i.LastRunAt, (DateTimeOffset?)null).SetProperty(i => i.LastSuccessAt, (DateTimeOffset?)null)
                .SetProperty(i => i.LastError, (string?)null).SetProperty(i => i.LastRecordCount, (int?)null)
                .SetProperty(i => i.ConsecutiveFailures, 0).SetProperty(i => i.UpdatedAt, now)
                // Switched on in a proxy it would be on again at the proxy's next contact: here it is paused.
                .SetProperty(i => i.Paused, i => i.ProxyId != null).SetProperty(i => i.ReadRequestedAt, (DateTimeOffset?)null), ct);

            if (groups.Contains(ResetGroup.Agents)) await db.ApiKeys.Where(k => k.Scope == EnrollmentScope).ExecuteDeleteAsync(ct);
            else
            {
                // Approved agents stay approved and send everything at their next check-in, as if they had never reported.
                await db.AgentEnrollments.ExecuteUpdateAsync(s => s.SetProperty(e => e.LastReportAt, (DateTimeOffset?)null).SetProperty(e => e.NotesJson, (string?)null), ct);
                // The asset it named is no longer known. The agent's next report works it out again.
                var unknown = Json.Write(new AgentPreview("review", null, null, null, "Not known after the reset: worked out again when the agent reports next. Let a sync read TOPdesk first."));
                await db.AgentEnrollments.Where(e => e.PreviewJson != null).ExecuteUpdateAsync(s => s.SetProperty(e => e.PreviewJson, unknown), ct);
            }

            var dry = Json.TryRead<DryRunConfig>(await ValueAsync(db, SettingKeys.DryRun, ct)) ?? new();
            await SetAsync(db, SettingKeys.DryRun, dry with { Global = true }, user, now, ct);
            // The ID of an archiving reason is only valid in the TOPdesk it was chosen in.
            if (groups.Contains(ResetGroup.Topdesk) && Json.TryRead<RulesConfig>(await ValueAsync(db, SettingKeys.Rules, ct)) is { SoftwareArchiveReasonId.Length: > 0 } rules)
            {
                await SetAsync(db, SettingKeys.Rules, rules with { SoftwareArchiveReasonId = "" }, user, now, ct);
                changed.Add(SettingKeys.Rules);
            }

            db.ConfigAudit.Add(Audit(user, now, "data", before, groups));
            await db.SaveChangesAsync(ct);
            return before;
        }, ct);
        settings.RaiseChanged(changed.Distinct());
        log.LogWarning("TopFeed was reset by {User}: {Groups}. All integrations are off and dry run is on", user, string.Join(", ", groups.Order()));
        return counts;
    }

    /// <summary>
    /// Empties the whole database. The caller then stops TopFeed: certificate, signing key and administrator are held in
    /// memory, and the first start of an empty database sets them up.
    /// </summary>
    public async Task<ResetCounts> ResetEverythingAsync(string user, CancellationToken ct = default)
    {
        var counts = await RunAsync(async db =>
        {
            var before = await CountAsync(db, ct);
            await TruncateAsync(db, ResetCatalog.Tables.Keys.Concat(ResetCatalog.ByRow.Keys), restartIds: true, ct);
            db.ConfigAudit.Add(Audit(user, DateTimeOffset.UtcNow, "everything", before, null));
            await db.SaveChangesAsync(ct);
            return before;
        }, ct);
        log.LogWarning("TopFeed was reset completely by {User}", user);
        return counts;
    }

    private Task<ResetCounts> RunAsync(Func<TopFeedDbContext, Task<ResetCounts>> reset, CancellationToken ct) =>
        orchestrator.ExclusiveAsync(Wait, async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                // An open page or agent request that still reads: wait for it, but not forever.
                await db.Database.ExecuteSqlRawAsync("set local lock_timeout = '30s'", ct);
                var counts = await reset(db);
                await tx.CommitAsync(ct);
                return counts;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                throw new InvalidOperationException("The database is busy, so nothing was reset. Try again in a moment.", ex);
            }
        }, ct);

    private static async Task TruncateAsync(TopFeedDbContext db, IEnumerable<Type> entities, bool restartIds, CancellationToken ct)
    {
        // In one statement: the tables refer to each other.
        var tables = entities.Select(t => db.Model.FindEntityType(t)!.GetTableName()!).Distinct().Order(StringComparer.Ordinal).Select(t => $"\"{t}\"");
        var sql = $"truncate table {string.Join(", ", tables)}{(restartIds ? " restart identity" : "")}";
        await db.Database.ExecuteSqlRawAsync(sql, ct);
    }

    private static Task<string?> ValueAsync(TopFeedDbContext db, string key, CancellationToken ct) =>
        db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);

    private static async Task SetAsync<T>(TopFeedDbContext db, string key, T value, string user, DateTimeOffset now, CancellationToken ct)
    {
        var e = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var old = e?.ValueJson;
        if (e is null) db.Settings.Add(e = new SettingEntity { Key = key });
        e.ValueJson = Json.Write(value);
        e.UpdatedAt = now;
        e.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "settings", Key = key, OldValue = old, NewValue = e.ValueJson });
    }

    private static ConfigAuditEntity Audit(string user, DateTimeOffset at, string what, ResetCounts before, IEnumerable<ResetGroup>? groups) => new()
    {
        At = at, User = user, Area = AuditArea, Key = what, OldValue = Json.Write(before),
        NewValue = groups is null ? null : Json.Write(new { reset = groups.Order().Select(g => g.ToString()) }),
    };
}
