using TopFeed.Sources.Common;
using TopFeed.Core.Classification;
using TopFeed.Core.DryRun;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Proxies;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// One sync run, stage by stage (see <see cref="ExecuteAsync"/>), with what the stages hand on to each other. Used once,
/// by <see cref="SyncOrchestrator"/>, which holds the lock.
/// </summary>
internal sealed class SyncRun(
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
    Microsoft.Extensions.Configuration.IConfiguration? config,
    SyncProgress progress,
    string trigger, string? onlyIntegrationId, CancellationToken ct)
{
    /// <param name="Rules">The <see cref="FieldMerger.Rules"/> of that merge; 0 before there was a number.</param>
    private sealed record RemergeState(DateTimeOffset? LastRemerge, int Rules = 0);

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly List<string> _summary = [];
    private readonly WriteSafety _safety = WriteSafety.From(config);

    // The settings as they were at the start.
    private DryRunConfig _dryConfig = null!;
    private RulesConfig _rules = null!;
    private TopdeskMappingConfig _mapping = null!;
    private NotificationConfig _notifications = null!;
    private IReadOnlyList<IntegrationConfig> _configs = [];
    private MatchSettings _matchSettings = null!;
    private IntegrationConfig? _topdeskConfig;

    // One context serves the whole run. After each stage what it loaded is let go of (everything is saved by then), so the
    // context never tracks the whole fleet with all records and installations at once. What the run keeps references to
    // stays tracked: see TrackerExtensions.ReleaseSaved.
    private TopFeedDbContext _db = null!;
    private SyncRunEntity _run = null!;
    // Both change when the preview pauses the writes of this run.
    private DryRunSettings _dry = null!;
    private ActionDispatcher _actions = null!;

    // Set by the stage that reads TOPdesk.
    private ITopdeskClient? _topdesk;
    private string? _topdeskError;
    private TopdeskReadStats _read = null!;
    private string? _softwareTemplate;

    // Sources: what is read in this run, and which of them returned nothing.
    private List<IntegrationConfig> _pullable = [];
    private IntegrationConfig? _lenovo;
    private Dictionary<string, int?> _priorCounts = [];
    private readonly List<string> _empty = [];
    private IReadOnlyCollection<string> _acceptEmpty = [];
    // Integrations of a proxy with a delivery that was not used yet; true: held back because it is empty.
    private Dictionary<string, bool> _delivered = [];

    // For the stages that write.
    private ProcessContext _context = null!;
    private HashSet<string> _softwareOff = [];
    private Dictionary<string, IReadOnlyList<string>> _bySource = [];
    private WriteReview _review = null!;

    private bool _partial, _alertsDone;

    public async Task<RunResult> ExecuteAsync()
    {
        await LoadSettingsAsync();
        // Fresh installation: nothing to do yet, and no failed run every interval. A manual run still reports the error.
        if (trigger == "scheduled" && !_configs.Any(c => c.Type == IntegrationType.Topdesk && c.Enabled))
            return new RunResult(Guid.Empty, "skipped", _dry.Global, "no enabled TOPdesk integration is configured yet");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        _db = db;
        await StartAsync();
        try
        {
            await ReadTopdeskAsync();
            await PullSourcesAsync();
            await ReadAgentReportsAsync();
            await LearnModelNamesAsync();
            await MatchAsync();
            await AssignDnsNamesAsync();
            await LookUpWarrantiesAsync();
            await MarkDevicesAsync();
            await PrepareWritesAsync();
            await CompareListsAsync();
            await PreviewAsync();
            await UpdateDevicesAsync();
            await UpdateSoftwareAsync();
            await AlertAsync();
            await FinishAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return await FailAsync(ex);
        }
        _run.FinishedAt = DateTimeOffset.UtcNow;
        _run.Summary = string.Join("\n", _summary);
        await _db.SaveChangesAsync(CancellationToken.None);
        return new RunResult(_run.Id, _run.Status, _run.DryRun, _run.Summary);
    }

    // ---------- start ----------

    private async Task LoadSettingsAsync()
    {
        _dryConfig = await settings.DryRunAsync(ct);
        _rules = await settings.RulesAsync(ct);
        _mapping = await settings.MappingAsync(ct);
        _notifications = await settings.NotificationsAsync(ct);
        _configs = await integrations.GetConfigsAsync(ct);
        _dry = _dryConfig.ToSettings(_configs.Where(c => c.DryRun).Select(c => c.Id));
        _matchSettings = _rules.ToMatchSettings();
        _topdeskConfig = _configs.Active(IntegrationType.Topdesk);
    }

    /// <summary>Stores the run as running, and tells the progress bar which steps come.</summary>
    private async Task StartAsync()
    {
        // This instance holds the sync lock, so a run still marked as running was cut off (TopFeed stopped mid-run).
        // Except the bulk creation of assets, which an admin can have running next to a sync.
        var active = MatchResolutionService.ActiveBatchRuns;
        await _db.SyncRuns.Where(r => r.Status == "running" && !active.Contains(r.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, "failed")
            .SetProperty(r => r.Error, "Interrupted: TopFeed stopped during the run.")
            .SetProperty(r => r.FinishedAt, _now), ct);
        _run = new SyncRunEntity { Id = Guid.CreateVersion7(), Job = trigger, IntegrationId = onlyIntegrationId, StartedAt = _now, DryRun = _dry.Global };
        _db.SyncRuns.Add(_run);
        await _db.SaveChangesAsync(ct);
        _actions = new ActionDispatcher(_db, _dry, _run.Id);
        _priorCounts = await _db.Integrations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.LastRecordCount, ct);
        // An approved review that names an empty source accepts its empty result.
        var approved = await settings.GetAsync<WriteReview>(WriteReview.Setting, ct);
        _acceptEmpty = approved.ApprovedUntil > _now ? approved.EmptySources() : [];

        var stepSeconds = await _db.Settings.AsNoTracking().Where(s => s.Key == SyncOrchestrator.StepSecondsKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        _lenovo = _configs.Active(IntegrationType.Lenovo) is { } l && (onlyIntegrationId is null || l.Id == onlyIntegrationId) ? l : null;
        _pullable = _configs.Where(c => c.Enabled && IntegrationRules.IsPulled(c.Type)
            && (onlyIntegrationId is null || c.Id == onlyIntegrationId)).ToList();
        progress.Start(trigger, _now, Json.TryRead<Dictionary<string, double>>(stepSeconds),
            [SyncProgress.TopdeskStep, .. _pullable.Select(c => SyncProgress.SourceStep(c.Id)), SyncProgress.AgentsStep, SyncProgress.MatchingStep, .. _lenovo is null ? (string[])[] : [SyncProgress.WarrantyStep],
             SyncProgress.ListsStep, SyncProgress.PreviewStep, SyncProgress.DevicesStep, SyncProgress.SoftwareStep, SyncProgress.AlertsStep]);
    }

    // ---------- reading ----------

    /// <summary>Reads TOPdesk. A failure counts for the TOPdesk integration like for any source (SyncFailure alert).</summary>
    private async Task ReadTopdeskAsync()
    {
        if (_topdeskConfig is null) throw new InvalidOperationException("No enabled TOPdesk integration configured.");
        _topdesk = topdeskFactory.Create(_topdeskConfig.WithStatusField(_mapping.StatusFieldId));

        progress.Step(SyncProgress.TopdeskStep, "Reading the assets from TOPdesk");
        try
        {
            var target = bool.TryParse(config?["Topdesk:IncrementalReads"], out var enabled) && enabled
                ? Json.Write(new { _topdeskConfig.Id, _topdeskConfig.UseFake, _topdeskConfig.Settings }) : null;
            (_read, _softwareTemplate) = await TopdeskReader.ReadAsync(_db, _topdesk, _mapping, _now, ct, target, trigger == "scheduled", _safety.AbsentPercent, log, progress);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _topdeskError = ex.Message;
            throw;
        }
        await MarkIntegrationAsync(_db, _topdeskConfig.Id, null, _read.Assets, _now, ct);
        // Columns added to a grid in TOPdesk get filled: the grids are written again when their columns change.
        await GridColumnWatch.CheckAsync(_db, _topdesk, _mapping, _now, log, ct);
        // Products with the same name and publisher are one (an MSI and an EXE install of 7-Zip, say). The publishers first:
        // a rule added since the product was stored may be what makes them the same.
        var publishers = await ProductCatalog.ApplyPublisherRulesAsync(_db, _rules.ToSoftwareRules(), ct);
        if (publishers > 0) _summary.Add($"Software catalog: publisher name of {publishers} product(s) updated");
        var years = await ProductCatalog.ApplyYearRuleAsync(_db, _rules.ToSoftwareRules(), ct);
        if (years > 0) _summary.Add($"Software catalog: year taken off the name of {years} product(s) whose versions start with it");
        var mergedProducts = await ProductCatalog.MergeSameNamedAsync(_db, ct);
        if (mergedProducts.Merged > 0) _summary.Add($"Software catalog: {mergedProducts.Merged} product(s) merged into one of the same name");
        _db.ReleaseSaved();
        // Then the versions of a product that are one, also those the merge brought together.
        var mergedVersions = await ProductCatalog.MergeSameVersionsAsync(_db, ct);
        if (mergedVersions.Merged > 0) _summary.Add($"Software catalog: {mergedVersions.Merged} version(s) merged that differed only in zeros at the end, such as 5.0.1 and 5.0.1.0");
        List<string> leftInTopdesk = [.. mergedProducts.LeftInTopdesk, .. mergedVersions.LeftInTopdesk];
        if (leftInTopdesk.Count > 0)
        {
            const int shown = 20;
            var more = leftInTopdesk.Count - shown;
            _summary.Add($"Software catalog: {leftInTopdesk.Count} software asset(s) in TOPdesk are left over from the merge and can be archived there: "
                + string.Join(", ", leftInTopdesk.Take(shown)) + (more > 0 ? $" and {more} more (all are in the log)" : ""));
            log.LogWarning("Merging software left {Count} TOPdesk software asset(s) without a version in TopFeed: {Assets}", leftInTopdesk.Count, string.Join(", ", leftInTopdesk));
        }
        _db.ReleaseSaved();
        if (_read.Delta is { } delta) _summary.Add($"TOPdesk incremental read: {delta} returned");
        _summary.Add($"TOPdesk: {_read.Assets} assets ({_read.New} new, {_read.Changed} changed)");
    }

    /// <summary>
    /// Reads the sources. Scheduled runs only pull integrations whose interval has elapsed (1 min tolerance);
    /// manual runs pull everything (or only the requested integration). An integration of a proxy is due when a delivery waits:
    /// the proxy itself decides when to read.
    /// </summary>
    private async Task PullSourcesAsync()
    {
        var lastRuns = await _db.Integrations.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.LastRunAt, ct);
        _empty.AddRange(await _db.Integrations.Where(i => i.Enabled && i.LastError != null && i.LastError.StartsWith("Empty snapshot"))
            .Select(i => i.Id).ToListAsync(ct));
        var emptyBefore = _empty.ToHashSet();
        _delivered = await ProxyDelivery.WaitingAsync(_db, ct);
        bool Due(IntegrationConfig c) => c.ReadByProxy ? _delivered.TryGetValue(c.Id, out var held) && (!held || _acceptEmpty.Contains(c.Id)) : trigger != "scheduled" || onlyIntegrationId is not null
            || lastRuns.GetValueOrDefault(c.Id) is not { } last || _now - last >= TimeSpan.FromMinutes(Math.Max(1, c.IntervalMinutes - 1));
        var toPull = _pullable.Where(Due).ToList();
        progress.OnlySources(toPull.Select(c => c.Id));
        if (trigger != "scheduled")
            foreach (var c in _pullable.Where(c => c.ReadByProxy && !toPull.Contains(c))) _summary.Add($"{c.Name}: nothing new from its integration proxy");
        foreach (var cfg in toPull)
        {
            progress.Step(SyncProgress.SourceStep(cfg.Id), toPull.Count == 1 ? $"Reading {cfg.Name}" : $"Reading {cfg.Name} (source {toPull.IndexOf(cfg) + 1} of {toPull.Count})");
            await PullAsync(cfg, emptyBefore);
        }
    }

    /// <summary>Reads one source. A failure is kept with the integration, and the run goes on with the last good records.</summary>
    private async Task PullAsync(IntegrationConfig cfg, HashSet<string> emptyBefore)
    {
        ProxyDelivery? delivery = null;
        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (cfg.ReadByProxy && (delivery = await ProxyDelivery.OpenAsync(_db, cfg, ct)) is null) return;
            var result = delivery?.Result ?? await adapters.Get(cfg).FetchAsync(cfg, ct);
            var last = _priorCounts.GetValueOrDefault(cfg.Id);
            _summary.Add($"{cfg.Name} fetched in {timer.ElapsedMilliseconds} ms, previous count {last?.ToString() ?? "unknown"}");
            if (result.Records.Count == 0 && last > 0)
            {
                if (!_empty.Contains(cfg.Id)) _empty.Add(cfg.Id);
                // A source can really be empty. Live, an administrator accepts that by approving the review
                // that names it. In global dry run nothing is written, so the second empty pull in a row is
                // taken (the first live run still asks for a review). The record store then removes the
                // records only after a further confirmation.
                var accepted = _acceptEmpty.Contains(cfg.Id) || _dry.Global && emptyBefore.Contains(cfg.Id);
                if (!accepted && delivery is not null) await delivery.HoldAsync(ct);
                if (!accepted)
                    throw new InvalidOperationException("Empty snapshot after nonempty inventory. Retaining last good records. " +
                        (_dry.Global ? "The next empty result is accepted." : "Approve the write review on the Changes page or on Home if the source is really empty."));
                _summary.Add($"{cfg.Name}: empty result accepted");
            }
            if (result.Records.Count > 0) _empty.Remove(cfg.Id);
            // Warnings alone do not make a run partial: only a result that is not complete does.
            _partial |= !result.IsComplete;
            foreach (var w in result.Warnings) _summary.Add($"{cfg.Name} warning: {w}");
            var stats = await RecordStore.UpsertAsync(_db, cfg.Id, result.Records, isFullSnapshot: true, result.IsComplete, _matchSettings, _now, ct);
            if (result.Dns is { } dns)
            {
                await DnsNames.StoreAsync(_db, cfg.Id, dns, _now, ct);
                var unreadable = dns.Zones.Sum(z => z.Unreadable);
                _summary.Add($"{cfg.Name}: {dns.Zones.Count} DNS zone(s) with {dns.Zones.Sum(z => z.Entries.Count)} entries" + (unreadable > 0 ? $", {unreadable} more that the account cannot read" : ""));
            }
            await MarkIntegrationAsync(_db, cfg.Id, result.IsComplete ? null : "incomplete result: " + string.Join("; ", result.Warnings), stats.Returned, _now, ct, delivery?.ReadAt);
            if (delivery is not null) await delivery.FinishAsync(ct);
            _partial |= stats.DeletionGuardTriggered;
            _run.RecordsReturned += stats.Returned;
            _run.RecordsChanged += stats.New + stats.Changed;
            _run.RecordsMissing += stats.Missing;
            _summary.Add($"{cfg.Name}: {stats.Returned} records ({stats.New} new, {stats.Changed} changed, {stats.Deleted} deleted" +
                        (stats.DeletionGuardTriggered ? ", deletion guard active" : "") + ")");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _partial = true;
            log.LogWarning(ex, "Integration {Integration} failed", cfg.Name);
            var reason = SyncOrchestrator.Reason(ex);
            // Nothing of a delivery that failed is stored, and what this run noted about it goes with it.
            if (delivery is not null)
            {
                await delivery.DisposeAsync();
                foreach (var entry in _db.ChangeTracker.Entries<IntegrationEntity>().Where(e => e.Entity.Id == cfg.Id).ToList()) entry.State = EntityState.Detached;
            }
            await MarkIntegrationAsync(_db, cfg.Id, reason, null, _now, ct);
            _summary.Add($"{cfg.Name}: FAILED ({reason})");
        }
        finally
        {
            if (delivery is not null) await delivery.DisposeAsync();
        }
    }

    /// <summary>Takes in what the push agents sent since the last run.</summary>
    private async Task ReadAgentReportsAsync()
    {
        progress.Step(SyncProgress.AgentsStep, "Reading the reports of the push agents");
        var pushCfg = _configs.Active(IntegrationType.PushAgent);
        if (pushCfg is not null)
        {
            var pushed = await PushIngest.ProcessQueueAsync(_db, _matchSettings, _now, ct);
            if (pushCfg.UseFake)
            {
                var fake = await adapters.Get(pushCfg).FetchAsync(pushCfg, ct);
                await RecordStore.UpsertAsync(_db, PushIngest.IntegrationId, fake.Records, isFullSnapshot: false, isComplete: true, _matchSettings, _now, ct);
                pushed += fake.Records.Count;
            }
            await MarkIntegrationAsync(_db, pushCfg.Id, null, pushed, _now, ct);
            _summary.Add($"Push agents: {pushed} payloads");
        }
        _db.ReleaseSaved();
    }

    // ---------- matching and merging ----------

    /// <summary>
    /// Names for the model numbers of Lenovo, from what the sources reported now. Before the matching, which compares models
    /// too, and before the merge, which writes the name.
    /// </summary>
    private async Task LearnModelNamesAsync()
    {
        var (book, marked) = await ModelNames.LearnAsync(_db, _rules, _now, ct);
        _rules = _rules with { ModelNames = book };
        _matchSettings = _rules.ToMatchSettings();
        if (marked > 0) _summary.Add($"Model names: new or changed for {marked} device(s)");
    }

    /// <summary>Links the records of all sources to devices.</summary>
    private async Task MatchAsync()
    {
        progress.Step(SyncProgress.MatchingStep, "Matching records to devices");
        var inUse = _rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var m = await new MatchingService(_matchSettings, inUse, _mapping).RunAsync(_db, _now, ct);
        _summary.Add($"Matching: {m.Processed} processed, {m.Linked} linked, {m.WeakLinked} weak, {m.Conflicts} conflicts, {m.Candidates} candidates, {m.Clusters} unknown devices");
        await _db.SaveChangesAsync(ct);
        _db.ReleaseSaved();
    }

    /// <summary>The names in DNS that lead to each device, from the zones read now or before. After the matching: a new device has its names in the same run.</summary>
    private async Task AssignDnsNamesAsync()
    {
        var readBy = DnsNames.ReadBy(_configs);
        var r = await DnsNames.AssignAsync(_db, readBy, _rules.HostnameScoring.IgnoredIpRanges, ct);
        if (readBy.Count > 0 || r.Changed > 0) _summary.Add($"DNS names: {r.Names} on {r.Devices} device(s), changed on {r.Changed}");
        _db.ReleaseSaved();
    }

    /// <summary>
    /// Asks Lenovo for the warranty of new devices, and again for those asked long ago. After the matching, so that a new
    /// device has its warranty in the same run. A failure is kept with the integration, like for a source.
    /// </summary>
    private async Task LookUpWarrantiesAsync()
    {
        if (_lenovo is not { } cfg) return;
        progress.Step(SyncProgress.WarrantyStep, "Looking up warranties at Lenovo");
        try
        {
            var r = await warranties.RunAsync(_db, cfg, _now, n => progress.Expect(n), progress.Advance, ct);
            await MarkIntegrationAsync(_db, cfg.Id, null, r.Known, _now, ct);
            _summary.Add($"{cfg.Name}: {r.Asked} serial numbers looked up ({r.Found} found, {r.Changed} changed), warranty known for {r.Known}" + (r.Left > 0 ? $", {r.Left} left for the next runs" : ""));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _partial = true;
            log.LogWarning(ex, "Integration {Integration} failed", cfg.Name);
            var reason = SyncOrchestrator.Reason(ex);
            await MarkIntegrationAsync(_db, cfg.Id, reason, null, _now, ct);
            _summary.Add($"{cfg.Name}: FAILED ({reason})");
        }
        _db.ReleaseSaved();
    }

    /// <summary>
    /// Marks the devices to merge although no record changed: every device once a day (staleness depends on time) and after
    /// an update that merges in another way, and those with a change that can be written now.
    /// </summary>
    private async Task MarkDevicesAsync()
    {
        // The last re-merge is kept in its own setting: checking for earlier "ok" runs never fires with a 15-minute schedule.
        var remergeState = await _db.Settings.FirstOrDefaultAsync(s => s.Key == SyncOrchestrator.RemergeStateKey, ct);
        var last = Json.TryRead<RemergeState>(remergeState?.ValueJson);
        var otherRules = last?.LastRemerge is not null && last.Rules != FieldMerger.Rules;
        if (last?.LastRemerge is not { } lastRemerge || otherRules || _now - lastRemerge >= TimeSpan.FromDays(1))
        {
            var marked = await DeviceDirty.MarkAsync(_db, _db.Devices, _ => true, otherRules ? "TopFeed was updated" : "daily re-merge", ct);
            if (remergeState is null) _db.Settings.Add(remergeState = new SettingEntity { Key = SyncOrchestrator.RemergeStateKey });
            remergeState.ValueJson = Json.Write(new RemergeState(_now, FieldMerger.Rules));
            remergeState.UpdatedAt = _now;
            await _db.SaveChangesAsync(ct);
            _summary.Add($"{(otherRules ? "Merge after the update" : "Daily re-merge")}: {marked} device(s) marked");
            // Lists that looked different right after they were written wait a week: this version may write them right.
            if (otherRules)
            {
                var turn = _now + DeviceProcessor.GridCheckInterval;
                await _db.Devices.Where(d => d.GridCheckAfter > turn).ExecuteUpdateAsync(s => s.SetProperty(d => d.GridCheckAfter, (DateTimeOffset?)null), ct);
                await _db.SoftwareVersions.Where(v => v.GridCheckAfter > turn).ExecuteUpdateAsync(s => s.SetProperty(v => v.GridCheckAfter, (DateTimeOffset?)null), ct);
            }
        }
        // Pending changes that can be written now (dry run switched off for them, or a write failed last time): their
        // devices are merged again, so the change is written in this run instead of at the next daily re-merge.
        var retry = await PendingDevicesToRetryAsync(_db, _dry, ct);
        if (retry.Count > 0)
        {
            await DeviceDirty.MarkAsync(_db, _db.Devices.Where(d => retry.Contains(d.Id) && !d.Dirty),
                d => retry.Contains(d.Id) && !d.Dirty, "pending change can be written", ct);
            _summary.Add($"Pending changes: {retry.Count} device(s) to write");
        }
    }

    /// <summary>What the writing stages need to know about the integrations.</summary>
    private async Task PrepareWritesAsync()
    {
        // Software import switched off: the devices that still have software from there are merged in this run.
        var softwareOff = _configs.Where(c => adapters.SettingsFor(c.Type).Any(s => s.Key == "includeSoftware") && !c.Flag("includeSoftware", false)).ToList();
        _softwareOff = softwareOff.Select(c => c.Id).ToHashSet();
        var offSources = softwareOff.Select(c => c.SourceKind.ToString()).Distinct()
            .Where(s => _configs.Where(c => c.SourceKind.ToString() == s).All(c => _softwareOff.Contains(c.Id))).ToList();
        var leftover = offSources.Count == 0 ? [] : await _db.DeviceSoftware.Where(s => offSources.Contains(s.Source)).Select(s => s.DeviceId).Distinct().ToHashSetAsync(ct);
        if (leftover.Count > 0)
            await DeviceDirty.MarkAsync(_db, _db.Devices.Where(d => leftover.Contains(d.Id) && !d.Dirty),
                d => leftover.Contains(d.Id) && !d.Dirty, "software import switched off", ct);
        // Per integration: with two vCenters, one being down must not freeze the data of the other.
        var outage = _configs.Where(c => c.Enabled && c.Type != IntegrationType.Topdesk)
            .Where(c => IsInOutage(_db, c, _now)).Select(c => c.Id).ToHashSet();
        // The keys of the cards in TOPdesk: only when the card is on and there is a field to write them to.
        var signer = _mapping.CardKeyFields.Count > 0 && (await settings.CardAsync(ct)).Enabled ? await cardKeys.EnsureAsync("scheduler", ct) : null;
        _context = new ProcessContext(_topdesk!, _actions, _mapping, _rules, outage, _now)
        {
            CardKeys = signer,
            Integrations = _configs.ToDictionary(c => c.Id, c => (c.Name, c.Setting("baseUrl"))),
            DropdownOptions = await TopdeskReader.OptionsAsync(_db, ct),
            SoftwareImportOff = _softwareOff,
            DnsReadBy = DnsNames.ReadBy(_configs),
            Warranties = (await _db.Warranties.AsNoTracking().Where(w => w.Found).ToListAsync(ct)).ToDictionary(w => w.Serial, w => (w.Read()!, w.CheckedAt), StringComparer.Ordinal),
            Progress = progress,
        };
        _bySource = _configs.Where(c => c.Type != IntegrationType.Topdesk).GroupBy(c => c.SourceKind.ToString())
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(c => c.Id).ToList());
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Lists changed by hand in TOPdesk: their devices are merged in this run, and so are part of the preview.</summary>
    private async Task CompareListsAsync()
    {
        progress.Step(SyncProgress.ListsStep, "Comparing the lists on assets with TOPdesk");
        var lists = await new DeviceProcessor().CheckGridsAsync(_db, _context, ct);
        if (lists.Changed > 0) _summary.Add($"Lists on assets: {lists.Changed} of {lists.Compared} compared were changed in TOPdesk and are written again");
        if (lists.Error is { } listError) _summary.Add("Some lists on assets could not be compared with TOPdesk: " + listError);
    }

    // ---------- writing ----------

    /// <summary>Checks what this run would change before it writes. Too much of it, and a write review pauses the writes.</summary>
    private async Task PreviewAsync()
    {
        _review = await settings.GetAsync<WriteReview>(WriteReview.Setting, ct);
        if (_dry.Global || !await PreviewNeededAsync(_db, _safety, _review, _empty, _read, _rules, _now, ct)) return;
        // Run the same planners on an isolated transaction. Never publish from this context.
        progress.Step(SyncProgress.PreviewStep, "Checking what would change before writing");
        await using var simulation = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await simulation.Database.BeginTransactionAsync(ct);
        var preview = new ActionDispatcher(simulation, _dry with { Global = true }, _run.Id, _dry);
        await CreateAssetsForApprovedAgentsAsync(simulation, preview, _now, ct);
        await new DeviceProcessor().ProcessDirtyAsync(simulation, _context with { Actions = preview, Progress = null }, ct);
        await UnlinkedSoftware.RebuildAsync(simulation, _rules, _softwareOff, ct);
        await SoftwarePublisher.PublishAsync(simulation, _topdesk!, preview, _mapping, _rules, _softwareTemplate, _bySource, _now, ct, cardKeys: _context.CardKeys);
        var fleet = await simulation.Devices.CountAsync(x => x.TopdeskReadAt != null && !x.TopdeskArchived, ct);
        await tx.RollbackAsync(ct);
        var hold = _safety.Review(_review, preview, fleet, _empty, _dry, _topdeskConfig!, _softwareTemplate, _mapping, _now,
            await EmptyImpactAsync(_db, _empty, ct));
        // The verdict rests on the review as it was read before the simulation. If it was approved (or replaced)
        // in the meantime, the stored one stays and this run writes nothing: the next run decides on it.
        var overtaken = hold != _review && !await settings.TrySetReviewAsync(_review, hold, "scheduler", ct);
        if (hold.Key != null || overtaken)
        {
            _summary.Add(overtaken ? "Writes paused. The write review changed during this run; the next run decides on it."
                : "Writes paused. " + hold.Summary);
            _partial = true;
            _run.DryRun = true;
            _dry = Paused(_dry);
            _actions = new ActionDispatcher(_db, _dry, _run.Id);
            _context = _context with { Actions = _actions };
        }
    }

    /// <summary>Merges the marked devices and writes their changes.</summary>
    private async Task UpdateDevicesAsync()
    {
        progress.Step(SyncProgress.DevicesStep, "Updating devices");
        // Agents approved with "create the TOPdesk asset": create it once the device is an unknown device.
        var created = await CreateAssetsForApprovedAgentsAsync(_db, _actions, _now, ct);
        if (created > 0) _summary.Add($"Agent approvals: {created} TOPdesk asset(s) created");
        var expired = await enrollments.ExpireAsync(TimeSpan.FromDays(30), ct);
        if (expired > 0) _summary.Add($"Agent approvals: {expired} request(s) older than 30 days removed");

        var processed = await new DeviceProcessor().ProcessDirtyAsync(_db, _context, ct);
        _summary.Add($"Devices merged: {processed}");
    }

    /// <summary>Creates, updates and removes the software assets.</summary>
    private async Task UpdateSoftwareAsync()
    {
        progress.Step(SyncProgress.SoftwareStep, "Updating software");
        // First that of devices not in TOPdesk yet: it goes into the catalog, not into TOPdesk.
        var unlinked = await UnlinkedSoftware.RebuildAsync(_db, _rules, _softwareOff, ct);
        if (unlinked > 0) _summary.Add($"Software of devices not in TOPdesk: {unlinked} device(s)");
        _actions.Cover(PendingSlot.SoftwareScope);
        var sw = await SoftwarePublisher.PublishAsync(_db, _topdesk!, _actions, _mapping, _rules, _softwareTemplate, _bySource, _now, ct, progress, _context.CardKeys);
        _summary.Add($"Software: {sw.Versions} versions, {sw.Created} assets created, {sw.GridsWritten} grids written" +
            (sw.Found > 0 ? $", {sw.Found} found in TOPdesk and used" : "") +
            (sw.Linked > 0 ? $", {sw.Linked} linked to devices" : "") +
            (sw.Removed > 0 ? $", {sw.Removed} {(_rules.SoftwareRemoval == SoftwareRemoval.Archive ? "archived" : "deleted")}" : ""));
        if (sw.Ambiguous > 0) _summary.Add($"Software: {sw.Ambiguous} version(s) exist several times in TOPdesk, so none was chosen or created. See the Changes page.");
        if (sw.ListError is { } listingError) _summary.Add("The software assets in TOPdesk could not be listed, so no software asset was created: " + listingError);
        if (sw.LinkCheckError is { } linkError) _summary.Add("Some links of software assets could not be compared with TOPdesk: " + linkError);
        if (sw.GridCheckError is { } gridError) _summary.Add("Some device lists of software assets could not be compared with TOPdesk: " + gridError);
        if (_context.UnsettledGrids.Count + sw.UnsettledGrids is > 0 and var unsettled)
            _summary.Add($"{unsettled} list(s) look different in TOPdesk right after they were written, probably because a column is not a text field or TOPdesk does not delete a row. They are compared again in 7 days.");
        await _actions.SavePendingAsync(ct);
        // Products that nothing reports any more, for example spellings the name rules now merge into one product.
        var removedProducts = await ProductCatalog.RemoveUnusedAsync(_db, ct);
        if (removedProducts > 0) _summary.Add($"Software catalog: {removedProducts} unused product(s) removed");
        if (_dryConfig.Global && _review.Key == null && (_empty.Count != 0 || _safety.LargeRemoval(_actions)))
            await settings.SetAsync(WriteReview.Setting, new WriteReview("dry", "Loss detected during dry run. Review the first live preview before approval."), "scheduler", ct);
    }

    /// <summary>Works out the alerts, writes the statuses that follow from them and sends the notifications.</summary>
    private async Task AlertAsync()
    {
        progress.Step(SyncProgress.AlertsStep, "Checking alerts and sending notifications");
        var statusWrites = _rules.ToStatusWrites();
        var alerts = await AlertService.EvaluateAsync(_db, _rules, _notifications, _mapping, _now, ct,
            statusWrites is null ? null : new StatusPlan(statusWrites, causing => !_actions.IsDry(WriteKind.TopdeskAssetStatus, causing)));
        // Statuses in TOPdesk (in use / inactive): an empty plan still clears what an earlier run held back.
        var status = await AssetStatusWriter.ApplyAsync(_db, _topdesk!, _actions, alerts.StatusChanges, _now, ct);
        if (alerts.StatusChanges.Count > 0)
            _summary.Add($"TOPdesk status: {status.Inactive} set to inactive, {status.InUse} set back to in use"
                        + (status.Unarchived > 0 ? $", {status.Unarchived} taken out of the archive" : "") + (status.Planned > 0 ? $", {status.Planned} planned (dry run)" : ""));
        _summary.Add($"Alerts: {alerts.Open} open, {alerts.New} new, {alerts.Resolved} resolved" +
                    (alerts.SuppressedByCircuitBreaker.Count > 0 ? $", circuit breaker: {string.Join(",", alerts.SuppressedByCircuitBreaker)}" : ""));
        _summary.Add($"Preview: {_actions.Serials} serial replacements, {_actions.Creates} creates, {_actions.Removed} fewer installations");
        var sent = await notifier.DispatchAsync(_db, _actions, _topdesk!, _notifications, _now, ct);
        _summary.Add($"Notifications: {sent}");
        _alertsDone = true;
    }

    /// <summary>Numbers for reports and the progress bar, clean-up, and the result of the run.</summary>
    private async Task FinishAsync()
    {
        await RecordTrendsAsync(_mapping, _now, ct);
        await KeepStepSecondsAsync(_db, progress.Complete(), _now, ct);
        // Scheduled runs only: a manual run never removes what someone may be looking at.
        if (trigger == "scheduled" && await RemoveOldHistoryAsync(_now, ct) is { Any: true } removed)
            _summary.Add($"Old history removed: {removed}");

        _summary.Add($"Actions: {_actions.Executed} executed, {_actions.Planned} planned (dry run), {_actions.Failed} failed" + (_actions.NotTried > 0 ? $", {_actions.NotTried} grid write(s) not tried after TOPdesk refused one" : ""));
        _run.Status = _partial || _actions.Failed > 0 ? "partial" : "ok";
    }

    /// <summary>A stage failed: the alerts are still worked out, and the run is stored as failed.</summary>
    private async Task<RunResult> FailAsync(Exception ex)
    {
        log.LogError(ex, "Sync run failed");
        _run.Status = "failed";
        _run.Error = SyncOrchestrator.Reason(ex);
        await AfterFailureAsync();
        _run.FinishedAt = DateTimeOffset.UtcNow;
        _run.Summary = string.Join("\n", _summary);
        // Persist run failure on a fresh DbContext: the failed step may have left half-done or broken entities in _db.
        await using var finish = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await finish.SyncRuns.Where(r => r.Id == _run.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, _run.Status)
            .SetProperty(r => r.DryRun, _run.DryRun)
            .SetProperty(r => r.Error, _run.Error)
            .SetProperty(r => r.FinishedAt, _run.FinishedAt)
            .SetProperty(r => r.Summary, _run.Summary)
            .SetProperty(r => r.RecordsReturned, _run.RecordsReturned)
            .SetProperty(r => r.RecordsChanged, _run.RecordsChanged)
            .SetProperty(r => r.RecordsMissing, _run.RecordsMissing), CancellationToken.None);
        return new RunResult(_run.Id, _run.Status, _run.DryRun, _run.Summary);
    }

    /// <summary>
    /// A failed run must not silence the alerts: the TOPdesk failure is counted, and the alert step runs on the data
    /// already stored (sync failures, certificates, agents waiting for approval). Fresh context: the failed step may
    /// have left half-done changes in the run's context.
    /// </summary>
    private async Task AfterFailureAsync()
    {
        try
        {
            await using var recovery = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            if (_topdeskError is not null && _topdeskConfig is not null)
            {
                await MarkIntegrationAsync(recovery, _topdeskConfig.Id, "TOPdesk read failed: " + _topdeskError, null, _now, CancellationToken.None);
                _summary.Add($"TOPdesk: FAILED ({_topdeskError})");
            }
            if (_alertsDone) return;
            var review = await settings.GetAsync<WriteReview>(WriteReview.Setting, CancellationToken.None);
            var recoveryActions = new ActionDispatcher(recovery, review.Key != null ? Paused(_dry) : _dry, _run.Id);
            var alerts = await AlertService.EvaluateAsync(recovery, _rules, _notifications, _mapping, _now, CancellationToken.None);
            _summary.Add($"Alerts (after the failure): {alerts.Open} open, {alerts.New} new, {alerts.Resolved} resolved");
            if (_topdesk is not null)
            {
                var sent = await notifier.DispatchAsync(recovery, recoveryActions, _topdesk, _notifications, _now, CancellationToken.None);
                _summary.Add($"Notifications: {sent}");
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Evaluating alerts after the failed sync run failed too");
        }
    }

    // ---------- helpers ----------

    private int SchedulerMinutes => Math.Max(1, int.TryParse(config?["Scheduler:IntervalMinutes"], out var m) ? m : 15);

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

    /// <summary>Deletes history past its limit. A failure is logged and tried again in the next run: the sync itself is done by then.</summary>
    private async Task<HistoryRemoved?> RemoveOldHistoryAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // The first cleanup of an installation that kept everything until now can have millions of rows to delete.
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            return await HistoryCleanup.RunAsync(db, HistoryLimits.From(config), now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Old history could not be removed; the next scheduled run tries again");
            return null;
        }
    }

    /// <summary>Keeps how long the steps took, for the progress bar of the next run.</summary>
    private static async Task KeepStepSecondsAsync(TopFeedDbContext db, IReadOnlyDictionary<string, double> seconds, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == SyncOrchestrator.StepSecondsKey, ct);
        if (row is null) db.Settings.Add(row = new SettingEntity { Key = SyncOrchestrator.StepSecondsKey });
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
        return now - e.LastSuccessAt.Value > IntegrationHealth.LateAfter(c.IntervalMinutes, SchedulerMinutes, c.ReadByProxy);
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

    /// <param name="readAt">When an integration proxy read the system, some time before this run.</param>
    private static async Task MarkIntegrationAsync(TopFeedDbContext db, string id, string? error, int? count, DateTimeOffset now, CancellationToken ct, DateTimeOffset? readAt = null)
    {
        var e = await db.Integrations.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (e is null) return;
        e.LastRunAt = now;
        if (error is null)
        {
            e.LastSuccessAt = readAt ?? now;
            // The proxy may have failed since the read that is stored now: that error stays.
            if (readAt is null || e.ProxyFailedAt is null || e.ProxyFailedAt < readAt)
            {
                e.LastError = null;
                e.ConsecutiveFailures = 0;
            }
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
