using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Encrypts secrets at rest (ASP.NET Data Protection).</summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _p = provider.CreateProtector("TopFeed.Secrets.v1");
    public string Protect(string plain) => _p.Protect(plain);
    public string? Unprotect(string? protectedValue) => string.IsNullOrEmpty(protectedValue) ? null : _p.Unprotect(protectedValue);
}

/// <summary>Typed settings with audit log.</summary>
public sealed class SettingsStore(IDbContextFactory<TopFeedDbContext> dbFactory)
{
    public async Task<T> GetAsync<T>(string key, CancellationToken ct = default) where T : class, new()
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        return Json.TryRead<T>(e?.ValueJson) ?? new T();
    }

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
        await db.SaveChangesAsync(ct);
    }

    public Task<DryRunConfig> DryRunAsync(CancellationToken ct = default) => GetAsync<DryRunConfig>(SettingKeys.DryRun, ct);
    public Task<RulesConfig> RulesAsync(CancellationToken ct = default) => GetAsync<RulesConfig>(SettingKeys.Rules, ct);
    public Task<TopdeskMappingConfig> MappingAsync(CancellationToken ct = default) => GetAsync<TopdeskMappingConfig>(SettingKeys.TopdeskMapping, ct);
    public Task<NotificationConfig> NotificationsAsync(CancellationToken ct = default) => GetAsync<NotificationConfig>(SettingKeys.Notifications, ct);
}

/// <summary>CRUD for integrations. Secrets are write-only from the UI's perspective.</summary>
public sealed class IntegrationStore(IDbContextFactory<TopFeedDbContext> dbFactory, SecretProtector protector)
{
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
        return list.Select(ToConfig).ToList();
    }

    public IntegrationConfig ToConfig(IntegrationEntity e) => new()
    {
        Id = e.Id,
        Type = Enum.Parse<IntegrationType>(e.Type),
        Name = e.Name,
        Enabled = e.Enabled,
        DryRun = e.DryRun,
        UseFake = e.UseFake,
        IntervalMinutes = e.IntervalMinutes,
        Settings = Json.TryRead<Dictionary<string, string>>(e.SettingsJson) ?? new(),
        Secrets = Json.TryRead<Dictionary<string, string>>(protector.Unprotect(e.SecretsProtected)) ?? new(),
    };

    /// <summary>Saves an integration. Secrets with empty values keep their stored value (write-only fields).</summary>
    public async Task SaveAsync(IntegrationEntity input, IReadOnlyDictionary<string, string> newSecrets, string user, CancellationToken ct = default)
    {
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

        var secrets = Json.TryRead<Dictionary<string, string>>(protector.Unprotect(e.SecretsProtected)) ?? new();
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            entity.Status = "Failed";
            entity.Error = Truncate(ex.Message, 2000);
            Failed++;
            return false;
        }
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
