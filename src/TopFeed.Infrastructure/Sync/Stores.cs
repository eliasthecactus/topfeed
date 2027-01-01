using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Typed settings with audit log.</summary>
public sealed class SettingsStore(IDbContextFactory<TopFeedDbContext> dbFactory, ILogger<SettingsStore>? log = null)
{
    public async Task<T> GetAsync<T>(string key, CancellationToken ct = default) where T : class, new()
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (string.IsNullOrWhiteSpace(e?.ValueJson)) return new T();
        if (Json.TryRead<T>(e.ValueJson) is { } value) return value;
        // Defaults are used so TopFeed keeps running. The stored value stays until the next save, and every saved
        // version is in the audit log (old and new value), so it can be restored from there.
        log?.LogError("The setting {Key} cannot be read and its defaults are used. Saving it replaces the stored value; "
                      + "the previous value is in the audit log", key);
        return new T();
    }

    /// <summary>
    /// Like <see cref="GetAsync{T}"/>, but a stored value that cannot be read is an error. For settings whose defaults would
    /// open something an admin had closed.
    /// </summary>
    public async Task<T> GetOrThrowAsync<T>(string key, CancellationToken ct = default) where T : class, new()
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var json = await db.Settings.Where(s => s.Key == key).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? new T() : Json.TryRead<T>(json) ?? throw new InvalidOperationException($"The setting {key} cannot be read.");
    }

    /// <summary>Raised after a setting was saved, with its key (for example so open pages can refresh).</summary>
    public event Action<string>? Changed;

    /// <summary>For settings changed without this store (a reset).</summary>
    internal void RaiseChanged(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            try { Changed?.Invoke(key); }
            catch (Exception ex) { log?.LogWarning(ex, "A listener for setting changes failed"); }
        }
    }

    public Task SetAsync<T>(string key, T value, string user, CancellationToken ct = default) =>
        SaveAsync(key, value, user, null, ct);

    public async Task<WriteReview> ApproveAsync(WriteReview preview, string user, CancellationToken ct = default)
    {
        if (preview.Key is null or "dry" || preview.ApprovedUntil > DateTimeOffset.UtcNow)
            throw new InvalidOperationException("No preview awaiting approval.");
        var approved = preview with { ApprovedUntil = DateTimeOffset.UtcNow.AddHours(1) };
        if (!await SaveAsync(WriteReview.Setting, approved, user, preview, ct))
            throw new InvalidOperationException("Preview changed. Reload before approving.");
        return approved;
    }

    /// <summary>
    /// Stores the write review only when the stored one is still <paramref name="expected"/>, the one the new value
    /// was derived from. A sync run reads the review, simulates for a while and then stores its verdict: an approval
    /// given in between must not be overwritten. Returns false, and stores nothing, when the review has changed.
    /// </summary>
    public Task<bool> TrySetReviewAsync(WriteReview expected, WriteReview value, string user, CancellationToken ct = default) =>
        SaveAsync(WriteReview.Setting, value, user, expected, ct);

    /// <returns>False when <paramref name="expected"/> is given and the stored review is another one: nothing is stored then.</returns>
    private async Task<bool> SaveAsync<T>(string key, T value, string user, WriteReview? expected, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var e = await db.Settings.FromSql($"SELECT * FROM settings WHERE key = {key} FOR UPDATE").SingleOrDefaultAsync(ct);
        // No stored review is the empty one.
        if (expected != null && (Json.TryRead<WriteReview>(e?.ValueJson) ?? new WriteReview()) != expected) return false;
        var json = Json.Write(value);
        var old = e?.ValueJson;
        if (e is null) db.Settings.Add(e = new SettingEntity { Key = key });
        e.ValueJson = json;
        e.UpdatedAt = DateTimeOffset.UtcNow;
        e.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "settings", Key = key, OldValue = old, NewValue = json });
        await db.SaveChangesAsync(ct);
        if (old != json) await ApplyToExistingDataAsync(db, key, ct);
        await tx.CommitAsync(ct);
        try { Changed?.Invoke(key); }
        catch (Exception ex) { log?.LogWarning(ex, "A listener for setting changes failed"); }
        return true;
    }

    /// <summary>
    /// Makes a saved change reach the next sync run. Rules, the TOPdesk mapping and the card in TOPdesk decide how devices
    /// are merged and written, so every device is merged again. Matching rules are also applied again to records that are not linked
    /// or only weakly linked; strong links and manual decisions stay as they are.
    /// </summary>
    private static async Task ApplyToExistingDataAsync(TopFeedDbContext db, string key, CancellationToken ct)
    {
        if (key == SettingKeys.Fields)
        {
            var cfg = Json.TryRead<FieldsConfig>(await db.Settings.Where(s => s.Key == key).Select(s => s.ValueJson).FirstAsync(ct)) ?? new();
            await ValueRuleService.ReapplyAsync(db, cfg.ValueRules, DateTimeOffset.UtcNow, ct);
            return;
        }
        if (key is not (SettingKeys.Rules or SettingKeys.TopdeskMapping or SettingKeys.TopdeskCard)) return;
        await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "settings changed"), ct);
        if (key == SettingKeys.Rules)
            await db.SourceRecords.Where(r => !r.IsDeleted && (r.DeviceId == null || r.IsWeakLink))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
    }

    public Task<DryRunConfig> DryRunAsync(CancellationToken ct = default) => GetAsync<DryRunConfig>(SettingKeys.DryRun, ct);
    public async Task<RulesConfig> RulesAsync(CancellationToken ct = default) => await GetAsync<RulesConfig>(SettingKeys.Rules, ct) with { ModelNames = await ModelNamesAsync(ct) };
    /// <summary>The names for Lenovo's model numbers: those learned in the sync runs and those typed on the Fields page.</summary>
    public async Task<ModelNameBook> ModelNamesAsync(CancellationToken ct = default) =>
        new((await GetAsync<ModelNameState>(ModelNames.StateKey, ct)).Learned, (await FieldsAsync(ct)).ModelNames);
    public async Task<TopdeskMappingConfig> MappingAsync(CancellationToken ct = default) => (await GetAsync<TopdeskMappingConfig>(SettingKeys.TopdeskMapping, ct)).Upgraded();
    public Task<FieldsConfig> FieldsAsync(CancellationToken ct = default) => GetAsync<FieldsConfig>(SettingKeys.Fields, ct);
    public Task<NotificationConfig> NotificationsAsync(CancellationToken ct = default) => GetAsync<NotificationConfig>(SettingKeys.Notifications, ct);
    public Task<AgentConfig> AgentAsync(CancellationToken ct = default) => GetAsync<AgentConfig>(SettingKeys.Agent, ct);
    public Task<SupportLinksConfig> SupportLinksAsync(CancellationToken ct = default) => GetAsync<SupportLinksConfig>(SettingKeys.SupportLinks, ct);
    public Task<TopdeskCardConfig> CardAsync(CancellationToken ct = default) => GetAsync<TopdeskCardConfig>(SettingKeys.TopdeskCard, ct);
    public Task<SyslogConfig> SyslogAsync(CancellationToken ct = default) => GetAsync<SyslogConfig>(SettingKeys.Syslog, ct);
    public Task<AgentExtensionsConfig> ExtensionsAsync(CancellationToken ct = default) => GetAsync<AgentExtensionsConfig>(SettingKeys.AgentExtensions, ct);
}

/// <summary>CRUD for integrations. Secrets are write-only from the UI's perspective.</summary>
public sealed class IntegrationStore(IDbContextFactory<TopFeedDbContext> dbFactory, SecretProtector protector)
{
    /// <summary>False in Production: demo data must not be switched on there (set by the host at start).</summary>
    public bool FakeAllowed { get; set; } = true;

    public async Task<IReadOnlyList<IntegrationEntity>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Integrations.AsNoTracking().OrderBy(i => i.Type).ThenBy(i => i.Name).ToListAsync(ct);
    }

    public async Task<IntegrationConfig?> GetConfigAsync(string id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Integrations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        return e is null ? null : ToConfig(e);
    }

    public async Task<IReadOnlyList<IntegrationConfig>> GetConfigsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.Integrations.AsNoTracking().ToListAsync(ct);
        // An entry of a type this version no longer knows is left out instead of breaking every run.
        return list.Where(e => Enum.TryParse<IntegrationType>(e.Type, out _)).Select(ToConfig).ToList();
    }

    public IntegrationConfig ToConfig(IntegrationEntity e)
    {
        var secrets = TryUnprotect(e.SecretsProtected, out var unreadable);
        return new()
        {
            Id = e.Id,
            Type = Enum.Parse<IntegrationType>(e.Type),
            Name = e.Name,
            Enabled = e.Enabled,
            DryRun = e.DryRun,
            UseFake = e.UseFake,
            IntervalMinutes = e.IntervalMinutes,
            Settings = Json.TryRead<Dictionary<string, string>>(e.SettingsJson) ?? new(),
            Secrets = secrets,
            SecretsUnreadable = unreadable,
            ReadByProxy = e.ProxyId is not null,
        };
    }

    /// <summary>
    /// Decrypts the stored secrets. If the Data Protection keys changed (e.g. a database restored without its key
    /// volume), the secrets cannot be read: they count as not set, so the admin can enter them again.
    /// </summary>
    private Dictionary<string, string> TryUnprotect(string? protectedValue, out bool unreadable)
    {
        unreadable = false;
        try { return Json.TryRead<Dictionary<string, string>>(protector.Unprotect(protectedValue)) ?? new(); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            unreadable = true;
            return new();
        }
    }

    /// <summary>Checks the rules for a new or changed integration. Returns an error message, or null when it is fine.</summary>
    public async Task<string?> ValidateAsync(IntegrationEntity input, CancellationToken ct = default)
    {
        if (!Enum.TryParse<IntegrationType>(input.Type, out var type)) return $"Unknown integration type '{input.Type}'.";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Integrations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == input.Id, ct);
        if (existing?.ProxyId is not null) return "This integration is set up in its integration proxy. TopFeed only decides about dry run and pause.";
        if (existing is not null && existing.Type != input.Type) return "The type of an integration cannot be changed.";
        if (existing is null)
        {
            if (type == IntegrationType.PushAgent && input.Id != IntegrationRules.PushAgentId)
                return $"The push agent integration must have the ID '{IntegrationRules.PushAgentId}'.";
            if (IntegrationRules.IsSingleInstance(type) && await db.Integrations.AnyAsync(i => i.Type == input.Type, ct))
                return $"There is already a {type} integration. Only one is possible.";
        }
        if (type == IntegrationType.Splashtop && Json.TryRead<Dictionary<string, string>>(input.SettingsJson) is { } splashtop
            && Sources.Splashtop.SplashtopLinks.Error(splashtop.GetValueOrDefault) is { } linkError) return linkError;
        if (input.UseFake && !FakeAllowed && existing?.UseFake != true) return "Demo data cannot be switched on in production.";
        return null;
    }

    /// <summary>Saves an integration. Secrets with empty values keep their stored value (write-only fields).</summary>
    public async Task SaveAsync(IntegrationEntity input, IReadOnlyDictionary<string, string> newSecrets, string user, CancellationToken ct = default)
    {
        if (await ValidateAsync(input, ct) is { } error) throw new InvalidOperationException(error);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Integrations.FirstOrDefaultAsync(i => i.Id == input.Id, ct);
        var now = DateTimeOffset.UtcNow;
        var isNew = e is null;
        if (e is null) db.Integrations.Add(e = new IntegrationEntity { Id = input.Id, CreatedAt = now });
        var before = isNew ? null : $"{e.Name}|enabled={e.Enabled}|dry={e.DryRun}|fake={e.UseFake}|{e.SettingsJson}";

        e.Type = input.Type;
        e.Name = input.Name;
        e.Enabled = input.Enabled;
        e.DryRun = input.DryRun;
        e.UseFake = input.UseFake;
        e.IntervalMinutes = Math.Max(5, input.IntervalMinutes);
        e.SettingsJson = input.SettingsJson;
        e.UpdatedAt = now;

        var secrets = TryUnprotect(e.SecretsProtected, out _);
        var changedSecrets = new List<string>();
        foreach (var (k, v) in newSecrets)
        {
            if (string.IsNullOrEmpty(v)) continue;
            secrets[k] = v;
            changedSecrets.Add(k);
        }
        e.SecretsProtected = protector.Protect(Json.Write(secrets));

        var after = $"{e.Name}|enabled={e.Enabled}|dry={e.DryRun}|fake={e.UseFake}|{e.SettingsJson}" +
                    (changedSecrets.Count > 0 ? $"|secrets changed: {string.Join(",", changedSecrets)}" : "");
        db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "integration", Key = e.Id, OldValue = before, NewValue = after });
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(string id, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Integrations.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (e is null) return;
        // The proxy would bring it back at its next contact.
        if (e.ProxyState is ProxiedState.On or ProxiedState.Off && await db.IntegrationProxies.AnyAsync(p => p.Id == e.ProxyId && p.Status == TopFeed.Sources.Proxies.ProxyStatus.Approved, ct))
            throw new InvalidOperationException($"{e.Name} is still set up in its integration proxy. Delete it there first.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ProxySnapshots.Where(s => s.IntegrationId == id).ExecuteDeleteAsync(ct);
        var affectedDevices = await db.SourceRecords.AsNoTracking()
            .Where(r => r.IntegrationId == id && r.DeviceId != null && !r.IsDeleted)
            .Select(r => r.DeviceId!.Value).Distinct().ToListAsync(ct);
        await db.SourceRecords.Where(r => r.IntegrationId == id && !r.IsDeleted)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true).SetProperty(r => r.NeedsMatch, false), ct);
        if (affectedDevices.Count > 0)
            await db.Devices.Where(d => affectedDevices.Contains(d.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "integration deleted"), ct);
        // The names leave the devices in the next sync run.
        await db.DnsZones.Where(z => z.IntegrationId == id).ExecuteDeleteAsync(ct);
        if (e.Type == nameof(IntegrationType.Lenovo)) await Warranties.WarrantyLookup.ForgetAsync(db, ct);
        db.Integrations.Remove(e);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "integration", Key = id, OldValue = e.Name, NewValue = "(deleted)" });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}

/// <summary>Where a change lives in the pending list: its own key, and the scope a run recomputes as a whole.</summary>
public sealed record PendingSlot(string Scope, string Key)
{
    public static string DeviceScope(Guid deviceId) => $"device:{deviceId}";
    public static PendingSlot Device(Guid deviceId, string what) => new(DeviceScope(deviceId), $"{what}:{deviceId}");
    public const string SoftwareScope = "software";
    public static PendingSlot Software(Guid versionId, string what) => new(SoftwareScope, $"sw-{what}:{versionId}");
    public const string StatusScope = "asset-status";
    public static PendingSlot Status(Guid deviceId) => new(StatusScope, $"status:{deviceId}");
    public const string AgentAssetScope = "agent-assets";
    public static PendingSlot AgentAsset(Guid enrollmentId) => new(AgentAssetScope, $"agent-asset:{enrollmentId}");
}

/// <summary>
/// The single gate for every outward-facing action (spec 18). In dry run the action is only recorded as Planned;
/// otherwise it is executed and recorded as Executed or Failed.
/// <para>
/// It also keeps the pending list (<see cref="PendingChangeEntity"/>): an action with a <see cref="PendingSlot"/> that is
/// held back by dry run or fails is kept there until it is written or no longer needed. A run declares with
/// <see cref="Cover"/> what it recomputed; <see cref="SavePendingAsync"/> then removes the entries of those scopes that
/// the run did not confirm.
/// </para>
/// </summary>
public sealed class ActionDispatcher(TopFeedDbContext db, DryRunSettings dryRun, Guid runId, DryRunSettings? previewFor = null)
{
    public bool SourceHeld(string id) => dryRun.Integrations.Contains(id);
    public int Serials { get; private set; }
    public int Creates { get; private set; }
    public long Removed { get; private set; }
    public long Previous { get; private set; }

    internal void RecordSerial(IReadOnlyList<string> sources)
    {
        if (previewFor?.IsDry(WriteKind.TopdeskFieldUpdate, sources) != true) Serials++;
    }

    internal void RecordInstalls(int before, int after)
    {
        Previous += before;
        Removed += Math.Max(0, before - after);
    }

    /// <summary>Software assets archived or deleted, unless the preview's own settings hold the removal back.</summary>
    public int Removals { get; private set; }

    internal void RecordRemoval(PlannedAction plan)
    {
        if (previewFor?.IsDry(plan.Kind, plan.CausingIntegrations) != true) Removals++;
    }

    internal void RecordAgentCreate(PlannedAction plan)
    {
        if (previewFor?.IsDry(plan.Kind, plan.CausingIntegrations) != true) Creates++;
    }

    /// <summary>This is the simulation before a run: it writes nothing and its database changes are thrown away.</summary>
    internal bool IsPreview => previewFor != null;

    public int Planned { get; private set; }
    public int Executed { get; private set; }
    public int Failed { get; private set; }
    /// <summary>Grid and link writes not tried because TOPdesk refused one of the same kind earlier in the run.</summary>
    public int NotTried { get; private set; }
    private readonly HashSet<WriteKind> refusedGrids = [];
    /// <summary>A write to the rows of a list (a data grid) in TOPdesk.</summary>
    public static bool IsGrid(WriteKind k) =>
        k is WriteKind.TopdeskSourcesGrid or WriteKind.TopdeskInstalledSoftwareGrid or WriteKind.TopdeskNetworkGrid or WriteKind.TopdeskDrivesGrid or WriteKind.TopdeskAccountsGrid or WriteKind.TopdeskSoftwareGrid;

    private readonly HashSet<string> _covered = [];
    private readonly HashSet<string> _confirmed = [];
    private Dictionary<string, PendingChangeEntity>? _pending;

    public bool IsDry(WriteKind kind, IEnumerable<string>? causing = null) => dryRun.IsDry(kind, causing);

    /// <summary>This run recomputes everything in <paramref name="scope"/>: entries it does not confirm are removed.</summary>
    public void Cover(string scope) => _covered.Add(scope);

    /// <returns>True if the action was executed successfully; false when only planned or failed.</returns>
    public Task<bool> RunAsync(PlannedAction action, Func<Task> execute, PendingSlot? slot = null, CancellationToken ct = default) =>
        RunAsync(action, execute, null, slot, ct);

    /// <summary>
    /// Writes a list. What TOPdesk had before is only known once it is written: the action then keeps the rows that differ,
    /// before and after, instead of the whole list.
    /// </summary>
    /// <returns>True if the list was written; false when only planned or failed.</returns>
    public Task<bool> RunListAsync(PlannedAction action, Func<Task<Topdesk.GridChange>> write, IReadOnlyList<string> rowKey, PendingSlot slot, CancellationToken ct)
    {
        Topdesk.GridChange? change = null;
        return RunAsync(action, async () => change = await write(), entity => (entity.Before, entity.After) = change!.Text(rowKey), slot, ct);
    }

    private async Task<bool> RunAsync(PlannedAction action, Func<Task> execute, Action<PlannedActionEntity>? executed, PendingSlot? slot, CancellationToken ct)
    {
        // The preflight never executes an action or writes a second copy of the pending list.
        if (previewFor != null)
        {
            if (previewFor.IsDry(action.Kind, action.CausingIntegrations)) return false;
            if (action.Kind == WriteKind.TopdeskSoftwareAssetCreate) Creates++;
            return false;
        }
        if (action.Kind == WriteKind.TopdeskSoftwareAssetCreate) Creates++;
        // TOPdesk refused a grid write of this kind in this run: the others would fail the same way, and hundreds of
        // failures in a row would open the circuit breaker for every other call. They wait for the next run.
        if (refusedGrids.Contains(action.Kind) && !dryRun.IsDry(action.Kind, action.CausingIntegrations))
        {
            NotTried++;
            if (slot is not null) await HoldAsync(action, slot, "Not tried in this run: TOPdesk refused the same kind of write for another asset. See the failed change of this kind in this run.");
            return false;
        }
        var entity = new PlannedActionEntity
        {
            RunId = runId, Kind = action.Kind.ToString(), Target = action.Target, Summary = Truncate(action.Summary, 500)!,
            Before = Truncate(action.Before, Topdesk.GridChange.MaxText), After = Truncate(action.After, Topdesk.GridChange.MaxText), Reason = Truncate(action.Reason, 1000),
            DeviceId = action.DeviceId, CausingIntegrations = action.CausingIntegrations is null ? null : string.Join(",", action.CausingIntegrations),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.PlannedActions.Add(entity);
        if (dryRun.IsDry(action.Kind, action.CausingIntegrations))
        {
            entity.Status = "Planned";
            Planned++;
            if (slot is not null) await HoldAsync(action, slot);
            return false;
        }
        try
        {
            await execute();
            executed?.Invoke(entity);
            entity.Status = "Executed";
            Executed++;
            if (slot is not null) await ResolveAsync(slot);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Also a timeout (TaskCanceledException): the write did not happen, so it is recorded as failed.
            entity.Status = "Failed";
            entity.Error = Truncate(ex.Message, 2000);
            Failed++;
            if (ex is Topdesk.TopdeskApiException { StatusCode: var code } && (code is >= System.Net.HttpStatusCode.InternalServerError or System.Net.HttpStatusCode.BadRequest
                    ? IsGrid(action.Kind) || action.Kind == WriteKind.TopdeskSoftwareLinks
                    // No permission, or a template that cannot be linked: the same for every software asset.
                    : action.Kind == WriteKind.TopdeskSoftwareLinks && code is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound))
                refusedGrids.Add(action.Kind);
            if (slot is not null) await HoldAsync(action, slot, entity.Error);
            return false;
        }
    }

    /// <summary>Records an action that failed before execution (e.g. live pre-write GET failed) and keeps it pending.</summary>
    public async Task RecordFailureAsync(PlannedAction action, string error, PendingSlot? slot = null)
    {
        var err = Truncate(error, 2000);
        db.PlannedActions.Add(new PlannedActionEntity
        {
            RunId = runId, Kind = action.Kind.ToString(), Target = action.Target, Summary = Truncate(action.Summary, 500)!,
            Before = Truncate(action.Before, Topdesk.GridChange.MaxText), After = Truncate(action.After, Topdesk.GridChange.MaxText), Reason = Truncate(action.Reason, 1000),
            DeviceId = action.DeviceId, CausingIntegrations = action.CausingIntegrations is null ? null : string.Join(",", action.CausingIntegrations),
            Status = "Failed", Error = err, CreatedAt = DateTimeOffset.UtcNow,
        });
        Failed++;
        if (slot is not null) await HoldAsync(action, slot, err);
    }

    /// <summary>
    /// Keeps a change on the pending list without running it: held back by dry run, or failed (with
    /// <paramref name="error"/>). Also for changes that are carried out elsewhere (an asset created after approval).
    /// </summary>
    public async Task HoldAsync(PlannedAction action, PendingSlot slot, string? error = null)
    {
        if (previewFor != null) return;
        var all = await PendingAsync();
        var now = DateTimeOffset.UtcNow;
        if (!all.TryGetValue(slot.Key, out var p))
        {
            p = new PendingChangeEntity { Key = slot.Key, Since = now };
            db.PendingChanges.Add(p);
            all[slot.Key] = p;
        }
        p.Scope = slot.Scope;
        p.Kind = action.Kind.ToString();
        p.Target = Truncate(action.Target, 500)!;
        p.Summary = Truncate(action.Summary, 500)!;
        p.Before = Truncate(action.Before, Topdesk.GridChange.MaxText);
        p.After = Truncate(action.After, Topdesk.GridChange.MaxText);
        p.Reason = Truncate(action.Reason, 1000);
        p.DeviceId = action.DeviceId;
        p.CausingIntegrations = action.CausingIntegrations is null ? null : string.Join(",", action.CausingIntegrations);
        p.State = error is null ? "Dry" : "Failed";
        p.Error = error;
        p.CheckedAt = now;
        _confirmed.Add(slot.Key);
    }

    /// <summary>The change was written (or is no longer needed): it leaves the pending list.</summary>
    public async Task ResolveAsync(PendingSlot slot)
    {
        var all = await PendingAsync();
        if (all.Remove(slot.Key, out var p)) db.PendingChanges.Remove(p);
        _confirmed.Remove(slot.Key);
    }

    /// <summary>Removes the entries of the covered scopes that this run did not confirm, and those of deleted devices.</summary>
    public async Task SavePendingAsync(CancellationToken ct)
    {
        var all = await PendingAsync(ct);
        foreach (var (key, p) in all.ToList())
        {
            if (!_covered.Contains(p.Scope) || _confirmed.Contains(key)) continue;
            db.PendingChanges.Remove(p);
            all.Remove(key);
        }
        await db.SaveChangesAsync(ct);
        await db.PendingChanges.Where(p => p.DeviceId != null && !db.Devices.Any(d => d.Id == p.DeviceId)).ExecuteDeleteAsync(ct);
        _covered.Clear();
    }

    private async Task<Dictionary<string, PendingChangeEntity>> PendingAsync(CancellationToken ct = default) =>
        _pending ??= await db.PendingChanges.ToDictionaryAsync(p => p.Key, ct);

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
