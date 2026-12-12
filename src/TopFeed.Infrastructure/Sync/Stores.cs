using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Encrypts secrets at rest (ASP.NET Data Protection).</summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _p = provider.CreateProtector("TopFeed.Secrets.v1");
    public string Protect(string plain) => _p.Protect(plain);
    public string? Unprotect(string? protectedValue) => string.IsNullOrEmpty(protectedValue) ? null : _p.Unprotect(protectedValue);
}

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

    /// <summary>Raised after a setting was saved, with its key (for example so open pages can refresh).</summary>
    public event Action<string>? Changed;

    public async Task SetAsync<T>(string key, T value, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var json = Json.Write(value);
        var old = e?.ValueJson;
        if (e is null) db.Settings.Add(e = new SettingEntity { Key = key });
        e.ValueJson = json;
        e.UpdatedAt = DateTimeOffset.UtcNow;
        e.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "settings", Key = key, OldValue = old, NewValue = json });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        if (old != json) await ApplyToExistingDataAsync(db, key, ct);
        await tx.CommitAsync(ct);
        try { Changed?.Invoke(key); }
        catch (Exception ex) { log?.LogWarning(ex, "A listener for setting changes failed"); }
    }

    /// <summary>
    /// Makes a saved change reach the next sync run. Rules and the TOPdesk mapping decide how devices are merged and
    /// written, so every device is merged again. Matching rules are also applied again to records that are not linked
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
        if (key is not (SettingKeys.Rules or SettingKeys.TopdeskMapping)) return;
        await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "settings changed"), ct);
        if (key == SettingKeys.Rules)
            await db.SourceRecords.Where(r => !r.IsDeleted && (r.DeviceId == null || r.IsWeakLink))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true), ct);
    }

    public Task<DryRunConfig> DryRunAsync(CancellationToken ct = default) => GetAsync<DryRunConfig>(SettingKeys.DryRun, ct);
    public Task<RulesConfig> RulesAsync(CancellationToken ct = default) => GetAsync<RulesConfig>(SettingKeys.Rules, ct);
    public async Task<TopdeskMappingConfig> MappingAsync(CancellationToken ct = default) => (await GetAsync<TopdeskMappingConfig>(SettingKeys.TopdeskMapping, ct)).Upgraded();
    public Task<FieldsConfig> FieldsAsync(CancellationToken ct = default) => GetAsync<FieldsConfig>(SettingKeys.Fields, ct);
    public Task<NotificationConfig> NotificationsAsync(CancellationToken ct = default) => GetAsync<NotificationConfig>(SettingKeys.Notifications, ct);
    public Task<AgentConfig> AgentAsync(CancellationToken ct = default) => GetAsync<AgentConfig>(SettingKeys.Agent, ct);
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
        if (existing is not null && existing.Type != input.Type) return "The type of an integration cannot be changed.";
        if (existing is null)
        {
            if (type == IntegrationType.PushAgent && input.Id != IntegrationRules.PushAgentId)
                return $"The push agent integration must have the ID '{IntegrationRules.PushAgentId}'.";
            if (IntegrationRules.IsSingleInstance(type) && await db.Integrations.AnyAsync(i => i.Type == input.Type, ct))
                return $"There is already a {type} integration. Only one is possible.";
        }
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
        db.Integrations.Remove(e);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "integration", Key = id, OldValue = e.Name, NewValue = "(deleted)" });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// The single gate for every outward-facing action (spec 18). In dry run the action is only recorded as Planned;
/// otherwise it is executed and recorded as Executed or Failed.
/// </summary>
public sealed class ActionDispatcher(TopFeedDbContext db, DryRunSettings dryRun, Guid runId)
{
    public int Planned { get; private set; }
    public int Executed { get; private set; }
    public int Failed { get; private set; }

    public bool IsDry(WriteKind kind, IEnumerable<string>? causing = null) => dryRun.IsDry(kind, causing);

    /// <returns>True if the action was executed successfully; false when only planned or failed.</returns>
    public async Task<bool> RunAsync(PlannedAction action, Func<Task> execute)
    {
        var entity = new PlannedActionEntity
        {
            RunId = runId, Kind = action.Kind.ToString(), Target = action.Target, Summary = Truncate(action.Summary, 500)!,
            Before = Truncate(action.Before, 4000), After = Truncate(action.After, 4000), Reason = Truncate(action.Reason, 1000),
            DeviceId = action.DeviceId, CausingIntegrations = action.CausingIntegrations is null ? null : string.Join(",", action.CausingIntegrations),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.PlannedActions.Add(entity);
        if (dryRun.IsDry(action.Kind, action.CausingIntegrations))
        {
            entity.Status = "Planned";
            Planned++;
            return false;
        }
        try
        {
            await execute();
            entity.Status = "Executed";
            Executed++;
            return true;
        }
        catch (Exception ex)
        {
            // Also a timeout (TaskCanceledException): the write did not happen, so it is recorded as failed.
            entity.Status = "Failed";
            entity.Error = Truncate(ex.Message, 2000);
            Failed++;
            return false;
        }
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
