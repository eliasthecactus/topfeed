using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Model;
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
    Microsoft.Extensions.Configuration.IConfiguration? config = null)
{
    private int SchedulerMinutes => Math.Max(1, int.TryParse(config?["Scheduler:IntervalMinutes"], out var m) ? m : 15);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    public const string RemergeStateKey = "daily_remerge_state";
    private sealed record RemergeState(DateTimeOffset? LastRemerge);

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
            try { return await RunInternalAsync(trigger, onlyIntegrationId, ct); }
            finally
            {
                try { await AdvisoryLockAsync(lockConn, "select pg_advisory_unlock(@k)", CancellationToken.None); }
                catch (Exception ex) { log.LogWarning(ex, "Releasing the sync lock failed; it is released when the connection closes"); }
            }
        }
        finally { Progress.Stop(); Gate.Release(); }
    }

    /// <summary>Numbers for reports over time. They never fail or delay a sync: without them only a day is missing.</summary>
    private async Task RecordTrendsAsync(TopdeskMappingConfig mapping, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            // An own context: a failure must not leave anything behind in that of the run.
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await Reporting.TrendRecorder.RecordAsync(db, mapping, now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "The numbers for reports over time could not be stored for this run");
        }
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

    private async Task<RunResult> RunInternalAsync(string trigger, string? onlyIntegrationId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var dryCfg = await settings.DryRunAsync(ct);
        var rules = await settings.RulesAsync(ct);
        var mapping = await settings.MappingAsync(ct);
        var notifications = await settings.NotificationsAsync(ct);
        var configs = await integrations.GetConfigsAsync(ct);
        var dry = dryCfg.ToSettings(configs.Where(c => c.DryRun).Select(c => c.Id));
        var matchSettings = rules.ToMatchSettings();

        // Fresh installation: nothing to do yet, and no failed run every interval. A manual run still reports the error.
        if (trigger == "scheduled" && !configs.Any(c => c.Type == IntegrationType.Topdesk && c.Enabled))
            return new RunResult(Guid.Empty, "skipped", dry.Global, "no enabled TOPdesk integration is configured yet");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // This instance holds the sync lock, so a run still marked as running was cut off (TopFeed stopped mid-run).
        await db.SyncRuns.Where(r => r.Status == "running").ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, "failed")
            .SetProperty(r => r.Error, "Interrupted: TopFeed stopped during the run.")
            .SetProperty(r => r.FinishedAt, now), ct);
        var run = new SyncRunEntity { Id = Guid.CreateVersion7(), Job = trigger, IntegrationId = onlyIntegrationId, StartedAt = now, DryRun = dry.Global };
        db.SyncRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var actions = new ActionDispatcher(db, dry, run.Id);
        var summary = new List<string>();
        var topdeskCfg = configs.Active(IntegrationType.Topdesk);
        ITopdeskClient? topdesk = null;
        string? topdeskError = null;
        var alertsDone = false;
        var partial = false;
        var empty = new List<string>();
        var priorCounts = await db.Integrations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.LastRecordCount, ct);
        var safety = WriteSafety.From(config);
        // An approved review that names an empty source accepts its empty result.
        var approved = await settings.GetAsync<WriteReview>(WriteReview.Setting, ct);
        var acceptEmpty = approved.ApprovedUntil > now ? approved.EmptySources() : [];

        var stepSeconds = await db.Settings.AsNoTracking().Where(s => s.Key == StepSecondsKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        var pullable = configs.Where(c => c.Enabled && c.Type is not (IntegrationType.Topdesk or IntegrationType.PushAgent)
            && (onlyIntegrationId is null || c.Id == onlyIntegrationId)).ToList();
        Progress.Start(trigger, now, Json.TryRead<Dictionary<string, double>>(stepSeconds),
            [SyncProgress.TopdeskStep, .. pullable.Select(c => SyncProgress.SourceStep(c.Id)), SyncProgress.AgentsStep, SyncProgress.MatchingStep,
             SyncProgress.ListsStep, SyncProgress.PreviewStep, SyncProgress.DevicesStep, SyncProgress.SoftwareStep, SyncProgress.AlertsStep]);

        try
        {
            if (topdeskCfg is null) throw new InvalidOperationException("No enabled TOPdesk integration configured.");
            topdesk = topdeskFactory.Create(topdeskCfg.WithStatusField(mapping.StatusFieldId));

            // 1. TOPdesk read. A failure counts for the TOPdesk integration like for any source (SyncFailure alert).
            Progress.Step(SyncProgress.TopdeskStep, "Reading the assets from TOPdesk");
            TopdeskReadStats tdStats;
            string? softwareTemplateId;
            try
            {
                var target = bool.TryParse(config?["Topdesk:IncrementalReads"], out var enabled) && enabled
                    ? Json.Write(new { topdeskCfg.Id, topdeskCfg.UseFake, topdeskCfg.Settings }) : null;
                (tdStats, softwareTemplateId) = await TopdeskReader.ReadAsync(db, topdesk, mapping, now, ct, target, trigger == "scheduled", safety.AbsentPercent, log, Progress);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                topdeskError = ex.Message;
                throw;
            }
            await MarkIntegrationAsync(db, topdeskCfg.Id, null, tdStats.Assets, now, ct);
            // Columns added to a grid in TOPdesk get filled: the grids are written again when their columns change.
            await GridColumnWatch.CheckAsync(db, topdesk, mapping, now, log, ct);
            // Products with the same name and publisher are one (an MSI and an EXE install of 7-Zip, say).
            var mergedProducts = await ProductCatalog.MergeSameNamedAsync(db, ct);
            if (mergedProducts.Merged > 0)
            {
                summary.Add($"Software catalog: {mergedProducts.Merged} product(s) merged into one of the same name");
                if (mergedProducts.LeftInTopdesk.Count > 0)
                    log.LogWarning("Merging products left {Count} TOPdesk software asset(s) without a version in TopFeed: {Assets}",
                        mergedProducts.LeftInTopdesk.Count, string.Join(", ", mergedProducts.LeftInTopdesk));
            }
            db.ReleaseSaved();
            // One context serves the whole run. After each stage what it loaded is let go of (everything is saved by
            // then), so the context never tracks the whole fleet with all records and installations at once. What the
            // run keeps references to stays tracked: see TrackerExtensions.ReleaseSaved.
            db.ReleaseSaved();
            if (tdStats.Delta is { } delta) summary.Add($"TOPdesk incremental read: {delta} returned");
            summary.Add($"TOPdesk: {tdStats.Assets} assets ({tdStats.New} new, {tdStats.Changed} changed)");

            // 2. Pull sources. Scheduled runs only pull integrations whose interval has elapsed (1 min tolerance);
            // manual runs pull everything (or only the requested integration).
            var lastRuns = await db.Integrations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.LastRunAt, ct);
            empty.AddRange(await db.Integrations.Where(i => i.Enabled && i.LastError != null && i.LastError.StartsWith("Empty snapshot"))
                .Select(i => i.Id).ToListAsync(ct));
            var emptyBefore = empty.ToHashSet();
            bool Due(IntegrationConfig c) => trigger != "scheduled" || onlyIntegrationId is not null
                || lastRuns.GetValueOrDefault(c.Id) is not { } last || now - last >= TimeSpan.FromMinutes(Math.Max(1, c.IntervalMinutes - 1));
            var toPull = pullable.Where(Due).ToList();
            Progress.OnlySources(toPull.Select(c => c.Id));
            foreach (var cfg in toPull)
            {
                Progress.Step(SyncProgress.SourceStep(cfg.Id), toPull.Count == 1 ? $"Reading {cfg.Name}" : $"Reading {cfg.Name} (source {toPull.IndexOf(cfg) + 1} of {toPull.Count})");
                try
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var result = await adapters.Get(cfg).FetchAsync(cfg, ct);
                    var last = priorCounts.GetValueOrDefault(cfg.Id);
                    summary.Add($"{cfg.Name} fetched in {timer.ElapsedMilliseconds} ms, previous count {last?.ToString() ?? "unknown"}");
                    if (result.Records.Count == 0 && last > 0)
                    {
                        if (!empty.Contains(cfg.Id)) empty.Add(cfg.Id);
                        // A source can really be empty. Live, an administrator accepts that by approving the review
                        // that names it. In global dry run nothing is written, so the second empty pull in a row is
                        // taken (the first live run still asks for a review). The record store then removes the
                        // records only after a further confirmation.
                        var accepted = acceptEmpty.Contains(cfg.Id) || dry.Global && emptyBefore.Contains(cfg.Id);
                        if (!accepted)
                            throw new InvalidOperationException("Empty snapshot after nonempty inventory. Retaining last good records. " +
                                (dry.Global ? "The next empty result is accepted." : "Approve the write review on the Changes page or the Dashboard if the source is really empty."));
                        summary.Add($"{cfg.Name}: empty result accepted");
                    }
                    if (result.Records.Count > 0) empty.Remove(cfg.Id);
                    // Warnings alone do not make a run partial: only a result that is not complete does.
                    partial |= !result.IsComplete;
                    foreach (var w in result.Warnings) summary.Add($"{cfg.Name} warning: {w}");
                    var stats = await RecordStore.UpsertAsync(db, cfg.Id, result.Records, isFullSnapshot: true, result.IsComplete, matchSettings, now, ct);
                    await MarkIntegrationAsync(db, cfg.Id, result.IsComplete ? null : "incomplete result: " + string.Join("; ", result.Warnings), stats.Returned, now, ct);
                    partial |= stats.DeletionGuardTriggered;
                    run.RecordsReturned += stats.Returned;
                    run.RecordsChanged += stats.New + stats.Changed;
                    run.RecordsMissing += stats.Missing;
                    summary.Add($"{cfg.Name}: {stats.Returned} records ({stats.New} new, {stats.Changed} changed, {stats.Deleted} deleted" +
                                (stats.DeletionGuardTriggered ? ", deletion guard active" : "") + ")");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    partial = true;
                    log.LogWarning(ex, "Integration {Integration} failed", cfg.Name);
                    var reason = Reason(ex);
                    await MarkIntegrationAsync(db, cfg.Id, reason, null, now, ct);
                    summary.Add($"{cfg.Name}: FAILED ({reason})");
                }
            }

            // 2b. Push agent queue
            Progress.Step(SyncProgress.AgentsStep, "Reading the reports of the push agents");
            var pushCfg = configs.Active(IntegrationType.PushAgent);
            if (pushCfg is not null)
            {
                var pushed = await PushIngest.ProcessQueueAsync(db, matchSettings, now, ct);
                if (pushCfg.UseFake)
                {
                    var fake = await adapters.Get(pushCfg).FetchAsync(pushCfg, ct);
                    await RecordStore.UpsertAsync(db, PushIngest.IntegrationId, fake.Records, isFullSnapshot: false, isComplete: true, matchSettings, now, ct);
                    pushed += fake.Records.Count;
                }
                await MarkIntegrationAsync(db, pushCfg.Id, null, pushed, now, ct);
                summary.Add($"Push agents: {pushed} payloads");
            }
            db.ReleaseSaved();

            // 3. Matching
            Progress.Step(SyncProgress.MatchingStep, "Matching records to devices");
            var inUse = rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var m = await new MatchingService(matchSettings, inUse, mapping).RunAsync(db, now, ct);
            summary.Add($"Matching: {m.Processed} processed, {m.Linked} linked, {m.WeakLinked} weak, {m.Conflicts} conflicts, {m.Candidates} candidates, {m.Clusters} unknown devices");
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();

            // 4. Merge + write-back. Once a day every device is re-merged (staleness depends on time).
            // The last re-merge is kept in its own setting: checking for earlier "ok" runs never fires with a 15-minute schedule.
            var remergeState = await db.Settings.FirstOrDefaultAsync(s => s.Key == RemergeStateKey, ct);
            var lastRemerge = Json.TryRead<RemergeState>(remergeState?.ValueJson)?.LastRemerge;
            if (lastRemerge is null || now - lastRemerge.Value >= TimeSpan.FromDays(1))
            {
                var marked = await DeviceDirty.MarkAsync(db, db.Devices, _ => true, "daily re-merge", ct);
                if (remergeState is null) db.Settings.Add(remergeState = new SettingEntity { Key = RemergeStateKey });
                remergeState.ValueJson = Json.Write(new RemergeState(now));
                remergeState.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                summary.Add($"Daily re-merge: {marked} device(s) marked");
            }
            // Pending changes that can be written now (dry run switched off for them, or a write failed last time): their
            // devices are merged again, so the change is written in this run instead of at the next daily re-merge.
            var retry = await PendingDevicesToRetryAsync(db, dry, ct);
            if (retry.Count > 0)
            {
                await DeviceDirty.MarkAsync(db, db.Devices.Where(d => retry.Contains(d.Id) && !d.Dirty),
                    d => retry.Contains(d.Id) && !d.Dirty, "pending change can be written", ct);
                summary.Add($"Pending changes: {retry.Count} device(s) to write");
            }
            // Software import switched off: the devices that still have software from there are merged in this run.
            var softwareOff = configs.Where(c => adapters.SettingsFor(c.Type).Any(s => s.Key == "includeSoftware") && !c.Flag("includeSoftware", false)).ToList();
            var softwareOffIds = softwareOff.Select(c => c.Id).ToHashSet();
            var offSources = softwareOff.Select(c => c.SourceKind.ToString()).Distinct()
                .Where(s => configs.Where(c => c.SourceKind.ToString() == s).All(c => softwareOffIds.Contains(c.Id))).ToList();
            var leftover = offSources.Count == 0 ? [] : await db.DeviceSoftware.Where(s => offSources.Contains(s.Source)).Select(s => s.DeviceId).Distinct().ToHashSetAsync(ct);
            if (leftover.Count > 0)
                await DeviceDirty.MarkAsync(db, db.Devices.Where(d => leftover.Contains(d.Id) && !d.Dirty),
                    d => leftover.Contains(d.Id) && !d.Dirty, "software import switched off", ct);
            // Per integration: with two vCenters, one being down must not freeze the data of the other.
            var outage = configs.Where(c => c.Enabled && c.Type != IntegrationType.Topdesk)
                .Where(c => IsInOutage(db, c, now)).Select(c => c.Id).ToHashSet();
            var ctx = new ProcessContext(topdesk, actions, mapping, rules, outage, now)
            {
                Integrations = configs.ToDictionary(c => c.Id, c => (c.Name, c.Setting("baseUrl"))),
                DropdownOptions = await TopdeskReader.OptionsAsync(db, ct),
                SoftwareImportOff = softwareOffIds,
                Progress = Progress,
            };
            var bySource = configs.Where(c => c.Type != IntegrationType.Topdesk).GroupBy(c => c.SourceKind.ToString())
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(c => c.Id).ToList());
            await db.SaveChangesAsync(ct);
            // Lists changed by hand in TOPdesk: their devices are merged in this run, and so are part of the preview below.
            Progress.Step(SyncProgress.ListsStep, "Comparing the lists on assets with TOPdesk");
            var lists = await new DeviceProcessor().CheckGridsAsync(db, ctx, ct);
            if (lists.Changed > 0) summary.Add($"Lists on assets: {lists.Changed} of {lists.Compared} compared were changed in TOPdesk and are written again");
            if (lists.Error is { } listError) summary.Add("Some lists on assets could not be compared with TOPdesk: " + listError);
            var prior = await settings.GetAsync<WriteReview>(WriteReview.Setting, ct);
            if (!dry.Global && await PreviewNeededAsync(db, safety, prior, empty, tdStats, rules, now, ct))
            {
                // Run the same planners on an isolated transaction. Never publish from this context.
                Progress.Step(SyncProgress.PreviewStep, "Checking what would change before writing");
                await using var simulation = await dbFactory.CreateDbContextAsync(ct);
                await using var tx = await simulation.Database.BeginTransactionAsync(ct);
                var preview = new ActionDispatcher(simulation, dry with { Global = true }, run.Id, dry);
                await CreateAssetsForApprovedAgentsAsync(simulation, preview, now, ct);
                await new DeviceProcessor().ProcessDirtyAsync(simulation, ctx with { Actions = preview, Progress = null }, ct);
                await UnlinkedSoftware.RebuildAsync(simulation, rules, softwareOffIds, ct);
                await SoftwarePublisher.PublishAsync(simulation, topdesk, preview, mapping, rules, softwareTemplateId, bySource, now, ct);
                var fleet = await simulation.Devices.CountAsync(x => x.TopdeskReadAt != null && !x.TopdeskArchived, ct);
                await tx.RollbackAsync(ct);
                var hold = safety.Review(prior, preview, fleet, empty, dry, topdeskCfg, softwareTemplateId, mapping, now,
                    await EmptyImpactAsync(db, empty, ct));
                // The verdict rests on the review as it was read before the simulation. If it was approved (or replaced)
                // in the meantime, the stored one stays and this run writes nothing: the next run decides on it.
                var overtaken = hold != prior && !await settings.TrySetReviewAsync(prior, hold, "scheduler", ct);
                if (hold.Key != null || overtaken)
                {
                    summary.Add(overtaken ? "Writes paused. The write review changed during this run; the next run decides on it."
                        : "Writes paused. " + hold.Summary);
                    partial = true;
                    run.DryRun = true;
                    dry = Paused(dry);
                    actions = new ActionDispatcher(db, dry, run.Id);
                    ctx = ctx with { Actions = actions };
                }
            }
            Progress.Step(SyncProgress.DevicesStep, "Updating devices");
            // Agents approved with "create the TOPdesk asset": create it once the device is an unknown device.
            var created = await CreateAssetsForApprovedAgentsAsync(db, actions, now, ct);
            if (created > 0) summary.Add($"Agent approvals: {created} TOPdesk asset(s) created");
            var expired = await enrollments.ExpireAsync(TimeSpan.FromDays(30), ct);
            if (expired > 0) summary.Add($"Agent approvals: {expired} request(s) older than 30 days removed");

            var processed = await new DeviceProcessor().ProcessDirtyAsync(db, ctx, ct);
            summary.Add($"Devices merged: {processed}");

            Progress.Step(SyncProgress.SoftwareStep, "Updating software");
            // 5. Software (first that of devices not in TOPdesk yet: it goes into the catalog, not into TOPdesk)
            var unlinked = await UnlinkedSoftware.RebuildAsync(db, rules, softwareOffIds, ct);
            if (unlinked > 0) summary.Add($"Software of devices not in TOPdesk: {unlinked} device(s)");
            actions.Cover(PendingSlot.SoftwareScope);
            var sw = await SoftwarePublisher.PublishAsync(db, topdesk, actions, mapping, rules, softwareTemplateId, bySource, now, ct, Progress);
            summary.Add($"Software: {sw.Versions} versions, {sw.Created} assets created, {sw.GridsWritten} grids written" +
                (sw.Found > 0 ? $", {sw.Found} found in TOPdesk and used" : "") +
                (sw.Linked > 0 ? $", {sw.Linked} linked to devices" : "") +
                (sw.Removed > 0 ? $", {sw.Removed} {(rules.SoftwareRemoval == SoftwareRemoval.Archive ? "archived" : "deleted")}" : ""));
            if (sw.Ambiguous > 0) summary.Add($"Software: {sw.Ambiguous} version(s) exist several times in TOPdesk, so none was chosen or created. See the Changes page.");
            if (sw.ListError is { } listingError) summary.Add("The software assets in TOPdesk could not be listed, so no software asset was created: " + listingError);
            if (sw.LinkCheckError is { } linkError) summary.Add("Some links of software assets could not be compared with TOPdesk: " + linkError);
            if (sw.GridCheckError is { } gridError) summary.Add("Some device lists of software assets could not be compared with TOPdesk: " + gridError);
            if (ctx.UnsettledGrids.Count + sw.UnsettledGrids is > 0 and var unsettled)
                summary.Add($"{unsettled} list(s) look different in TOPdesk right after they were written, probably because a column is not a text field. They are compared again in 7 days.");
            await actions.SavePendingAsync(ct);
            // Products that nothing reports any more, for example spellings the name rules now merge into one product.
            var removedProducts = await ProductCatalog.RemoveUnusedAsync(db, ct);
            if (removedProducts > 0) summary.Add($"Software catalog: {removedProducts} unused product(s) removed");
            if (dryCfg.Global && prior.Key == null && (empty.Count != 0 || safety.LargeRemoval(actions)))
                await settings.SetAsync(WriteReview.Setting, new WriteReview("dry", "Loss detected during dry run. Review the first live preview before approval."), "scheduler", ct);

            // 6. Alerts + notifications
            Progress.Step(SyncProgress.AlertsStep, "Checking alerts and sending notifications");
            var statusWrites = rules.ToStatusWrites();
            var alerts = await AlertService.EvaluateAsync(db, rules, notifications, mapping, now, ct,
                statusWrites is null ? null : new StatusPlan(statusWrites, causing => !actions.IsDry(WriteKind.TopdeskAssetStatus, causing)));
            // Statuses in TOPdesk (in use / inactive): an empty plan still clears what an earlier run held back.
            var status = await AssetStatusWriter.ApplyAsync(db, topdesk, actions, alerts.StatusChanges, now, ct);
            if (alerts.StatusChanges.Count > 0)
                summary.Add($"TOPdesk status: {status.Inactive} set to inactive, {status.InUse} set back to in use"
                            + (status.Unarchived > 0 ? $", {status.Unarchived} taken out of the archive" : "") + (status.Planned > 0 ? $", {status.Planned} planned (dry run)" : ""));
            summary.Add($"Alerts: {alerts.Open} open, {alerts.New} new, {alerts.Resolved} resolved" +
                        (alerts.SuppressedByCircuitBreaker.Count > 0 ? $", circuit breaker: {string.Join(",", alerts.SuppressedByCircuitBreaker)}" : ""));
            summary.Add($"Preview: {actions.Serials} serial replacements, {actions.Creates} creates, {actions.Removed} fewer installations");
            var sent = await notifier.DispatchAsync(db, actions, topdesk, notifications, now, ct);
            summary.Add($"Notifications: {sent}");
            alertsDone = true;
            await RecordTrendsAsync(mapping, now, ct);
            await KeepStepSecondsAsync(db, Progress.Complete(), now, ct);
            if (trigger == "scheduled" && !dry.Global && !run.DryRun && safety.HistoryDays > 0)
            {
                var since = now.AddDays(-safety.HistoryDays);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.PlannedActions.Where(x => x.CreatedAt < since).ExecuteDeleteAsync(ct);
                await db.FieldHistory.Where(x => x.At < since).ExecuteDeleteAsync(ct);
                await db.SyncRuns.Where(x => x.FinishedAt < since).ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
            }

            summary.Add($"Actions: {actions.Executed} executed, {actions.Planned} planned (dry run), {actions.Failed} failed" + (actions.NotTried > 0 ? $", {actions.NotTried} grid write(s) not tried after TOPdesk refused one" : ""));
            run.Status = partial || actions.Failed > 0 ? "partial" : "ok";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Sync run failed");
            run.Status = "failed";
            run.Error = Reason(ex);
            await AfterFailureAsync();
            run.FinishedAt = DateTimeOffset.UtcNow;
            run.Summary = string.Join("\n", summary);
            // Persist run failure on a fresh DbContext: the failed step may have left half-done or broken entities in db.
            await using var finish = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            await finish.SyncRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, run.Status)
                .SetProperty(r => r.DryRun, run.DryRun)
                .SetProperty(r => r.Error, run.Error)
                .SetProperty(r => r.FinishedAt, run.FinishedAt)
                .SetProperty(r => r.Summary, run.Summary)
                .SetProperty(r => r.RecordsReturned, run.RecordsReturned)
                .SetProperty(r => r.RecordsChanged, run.RecordsChanged)
                .SetProperty(r => r.RecordsMissing, run.RecordsMissing), CancellationToken.None);
            return new RunResult(run.Id, run.Status, run.DryRun, run.Summary);
        }
        run.FinishedAt = DateTimeOffset.UtcNow;
        run.Summary = string.Join("\n", summary);
        await db.SaveChangesAsync(CancellationToken.None);
        return new RunResult(run.Id, run.Status, run.DryRun, run.Summary);

        // A failed run must not silence the alerts: the TOPdesk failure is counted, and the alert step runs on the data
        // already stored (sync failures, certificates, agents waiting for approval). Fresh context: the failed step may
        // have left half-done changes in the run's context.
        async Task AfterFailureAsync()
        {
            try
            {
                await using var recovery = await dbFactory.CreateDbContextAsync(CancellationToken.None);
                if (topdeskError is not null && topdeskCfg is not null)
                {
                    await MarkIntegrationAsync(recovery, topdeskCfg.Id, "TOPdesk read failed: " + topdeskError, null, now, CancellationToken.None);
                    summary.Add($"TOPdesk: FAILED ({topdeskError})");
                }
                if (alertsDone) return;
                var review = await settings.GetAsync<WriteReview>(WriteReview.Setting, CancellationToken.None);
                var recoveryActions = new ActionDispatcher(recovery, review.Key != null ? Paused(dry) : dry, run.Id);
                var alerts = await AlertService.EvaluateAsync(recovery, rules, notifications, mapping, now, CancellationToken.None);
                summary.Add($"Alerts (after the failure): {alerts.Open} open, {alerts.New} new, {alerts.Resolved} resolved");
                if (topdesk is not null)
                {
                    var sent = await notifier.DispatchAsync(recovery, recoveryActions, topdesk, notifications, now, CancellationToken.None);
                    summary.Add($"Notifications: {sent}");
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Evaluating alerts after the failed sync run failed too");
            }
        }
    }

    /// <summary>Keeps how long the steps took, for the progress bar of the next run.</summary>
    private static async Task KeepStepSecondsAsync(TopFeedDbContext db, IReadOnlyDictionary<string, double> seconds, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == StepSecondsKey, ct);
        if (row is null) db.Settings.Add(row = new SettingEntity { Key = StepSecondsKey });
        row.ValueJson = Json.Write(seconds);
        row.UpdatedAt = now;
        row.UpdatedBy = "sync";
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A write pause holds every write to assets. E-mails and incidents stay as configured: the alerts, among them the
    /// one that says a review is waiting, must still reach someone.
    /// </summary>
    private static DryRunSettings Paused(DryRunSettings dry) => dry.Global ? dry : dry with
    {
        Kinds = Enum.GetValues<WriteKind>().Where(k => dry.Kinds.Contains(k) || k is not (WriteKind.Email or WriteKind.TopdeskIncident)).ToHashSet(),
    };

    /// <summary>
    /// The preview repeats the merge and the software publication, so it is skipped when this run cannot plan a
    /// write that reaches a threshold: no open review, no empty source, no device to merge, no asset that left the
    /// TOPdesk inventory, and fewer waiting asset creations than the limit. Installation counts only change through
    /// a merged device or a device that left the inventory; the stored installations are compared with the published
    /// counts all the same.
    /// </summary>
    private static async Task<bool> PreviewNeededAsync(TopFeedDbContext db, WriteSafety safety, WriteReview prior, List<string> empty,
        TopdeskReadStats read, RulesConfig rules, DateTimeOffset now, CancellationToken ct)
    {
        if (prior.Key != null || empty.Count > 0 || read.Absent > 0) return true;
        if (await db.Devices.AnyAsync(d => d.Dirty && d.TopdeskReadAt != null, ct)) return true;
        // Cross-check: fewer stored installations than the published counts means installations went another way.
        var published = await db.SoftwareVersions.SumAsync(v => (long)v.InstallCount, ct);
        if (await db.DeviceSoftware.LongCountAsync(ct) < published) return true;
        var creates = await db.SoftwareVersions.CountAsync(v => v.TopdeskAssetId == null, ct)
            + await db.AgentEnrollments.CountAsync(e => e.Status == "approved" && e.CreateAssetOnApproval && !e.AssetCreated, ct);
        if (creates > 0 && creates >= safety.Creates) return true;
        // Software assets that would be archived or deleted now (whether they are ticked is only known from TOPdesk).
        if (rules.SoftwareRemoval == SoftwareRemoval.Never) return false;
        var since = now - TimeSpan.FromDays(rules.SoftwareRemoveAfterDays);
        var due = await db.SoftwareVersions.CountAsync(v => v.TopdeskAssetId != null && v.Status != "archived"
            && v.EmptySince != null && v.EmptySince <= since, ct);
        return due > 0 && due >= safety.SoftwareRemovals;
    }

    /// <summary>What accepting the empty result of a source removes: its stored records and the devices they are linked to.</summary>
    private static async Task<Dictionary<string, (int Records, int Devices)>> EmptyImpactAsync(TopFeedDbContext db, List<string> empty, CancellationToken ct)
    {
        if (empty.Count == 0) return [];
        var rows = await db.SourceRecords.AsNoTracking().Where(r => empty.Contains(r.IntegrationId) && !r.IsDeleted)
            .GroupBy(r => r.IntegrationId)
            .Select(g => new { Id = g.Key, Records = g.Count(), Devices = g.Where(r => r.DeviceId != null).Select(r => r.DeviceId).Distinct().Count() })
            .ToListAsync(ct);
        return empty.ToDictionary(id => id, id => rows.FirstOrDefault(r => r.Id == id) is { } hit ? (hit.Records, hit.Devices) : (0, 0));
    }

    private bool IsInOutage(TopFeedDbContext db, IntegrationConfig c, DateTimeOffset now)
    {
        var e = db.Integrations.Local.FirstOrDefault(i => i.Id == c.Id) ?? db.Integrations.AsNoTracking().FirstOrDefault(i => i.Id == c.Id);
        if (e?.LastSuccessAt is null) return c.Type != IntegrationType.PushAgent;
        if (c.Type == IntegrationType.PushAgent) return false; // push agents report individually
        // A source is read at the first scheduled run after its interval, so it is late after twice the larger of both.
        return now - e.LastSuccessAt.Value > TimeSpan.FromMinutes(2 * Math.Max(c.IntervalMinutes, SchedulerMinutes));
    }

    /// <summary>
    /// Devices with a pending change that the current dry-run settings let through, or whose write failed last time.
    /// </summary>
    private static async Task<HashSet<Guid>> PendingDevicesToRetryAsync(TopFeedDbContext db, DryRunSettings dry, CancellationToken ct)
    {
        var rows = await db.PendingChanges.AsNoTracking().Where(p => p.DeviceId != null && p.Scope.StartsWith("device:"))
            .Select(p => new { p.DeviceId, p.Kind, p.State, p.CausingIntegrations }).ToListAsync(ct);
        return rows.Where(r => r.State == "Failed" || Enum.TryParse<WriteKind>(r.Kind, out var kind)
                && !dry.IsDry(kind, r.CausingIntegrations?.Split(',', StringSplitOptions.RemoveEmptyEntries)))
            .Select(r => r.DeviceId!.Value).ToHashSet();
    }

    /// <summary>
    /// Agents approved with "create the TOPdesk asset": once the inventory made the device an unknown device, the asset
    /// is created. While asset creation is held back by dry run it stays on the pending list (checked in every run, no
    /// extra run or audit entry each time) and is created in the first run that may write it.
    /// </summary>
    private async Task<int> CreateAssetsForApprovedAgentsAsync(TopFeedDbContext db, ActionDispatcher actions, DateTimeOffset now, CancellationToken ct)
    {
        actions.Cover(PendingSlot.AgentAssetScope);
        var todo = await db.AgentEnrollments
            .Where(e => e.Status == "approved" && e.CreateAssetOnApproval && !e.AssetCreated)
            .ToListAsync(ct);
        var count = 0;
        foreach (var e in todo)
        {
            var slot = PendingSlot.AgentAsset(e.Id);
            var rec = await db.SourceRecords.AsNoTracking()
                .FirstOrDefaultAsync(r => r.IntegrationId == PushIngest.IntegrationId && r.RecordId == e.AgentId && !r.IsDeleted, ct);
            if (rec is null) continue;                                   // inventory not processed yet
            if (rec.DeviceId is not null) { e.AssetCreated = true; continue; } // matched an existing asset after all
            if (rec.ClusterId is not { } clusterId) continue;
            // Not while a decision is open for one of its records (a conflict, or a possible match with an existing
            // asset): creating the asset now could create it a second time.
            if (await db.SourceRecords.AnyAsync(x => x.ClusterId == clusterId && !x.IsDeleted &&
                (x.MatchOutcome == "Conflict" || x.MatchOutcome == "Candidate"), ct)) continue;
            PlannedAction? plan = null;
            try
            {
                var (name, template, fields) = await resolution.ProposeAssetAsync(clusterId, ct);
                if (template is null) { log.LogWarning("No hardware template is mapped, so no TOPdesk asset is created for agent {Agent}", e.AgentId); continue; }
                var causing = await db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == clusterId).Select(r => r.IntegrationId).Distinct().ToListAsync(ct);
                plan = new PlannedAction(WriteKind.TopdeskAssetCreate, $"new {template.Name} asset",
                    $"Create {template.Name} asset {name} for {e.Hostname ?? rec.Hostname ?? e.AgentId}", null,
                    Json.Write(new { template = template.Name, name, fields = fields.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary() }),
                    $"approved by {e.DecidedBy} with \"create the TOPdesk asset\"", null, causing);
                if (actions.IsDry(WriteKind.TopdeskAssetCreate, causing))
                {
                    actions.RecordAgentCreate(plan);
                    await actions.HoldAsync(plan, slot);
                    continue;
                }
                var r = await resolution.CreateAssetForClusterAsync(clusterId, template.Key, name, fields, $"agent approval by {e.DecidedBy}", ct);
                if (!r.Ok)
                {
                    log.LogWarning("Creating the TOPdesk asset for agent {Agent} failed: {Message}", e.AgentId, r.Message);
                    await actions.HoldAsync(plan, slot, r.Message);
                    continue;
                }
                // Ok also stands for a creation that was only planned: the service reads the dry run settings itself, and
                // they may have been switched on since this run started.
                if (!r.Executed)
                {
                    await actions.HoldAsync(plan, slot);
                    continue;
                }
                e.AssetCreated = true;
                await db.SaveChangesAsync(ct);
                count++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Creating the TOPdesk asset for agent {Agent} failed", e.AgentId);
                if (plan is not null) await actions.HoldAsync(plan, slot, ex.Message);
            }
        }
        await db.SaveChangesAsync(ct);
        return count;
    }

    /// <summary>What went wrong, for the pages. A failed save only says "see the inner exception": the database's own message is shown then.</summary>
    internal static string Reason(Exception ex) => ex is DbUpdateException { InnerException: { } inner }
        ? "Saving to the database failed: " + (inner is Npgsql.PostgresException pg ? $"{pg.MessageText} ({pg.SqlState})" : inner.Message)
        : ex.Message;

    private static async Task MarkIntegrationAsync(TopFeedDbContext db, string id, string? error, int? count, DateTimeOffset now, CancellationToken ct)
    {
        var e = await db.Integrations.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (e is null) return;
        e.LastRunAt = now;
        if (error is null)
        {
            e.LastSuccessAt = now;
            e.LastError = null;
            e.ConsecutiveFailures = 0;
        }
        else
        {
            e.LastError = error.Length > 1000 ? error[..1000] : error;
            e.ConsecutiveFailures++;
        }
        if (count is not null) e.LastRecordCount = count;
        await db.SaveChangesAsync(ct);
    }
}
