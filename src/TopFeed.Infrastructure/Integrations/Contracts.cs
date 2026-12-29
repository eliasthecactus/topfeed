using TopFeed.Core.Model;

namespace TopFeed.Infrastructure.Integrations;

public enum IntegrationType { PushAgent, ActiveDirectory, Intune, CrowdStrike, Splashtop, VCenter, Topdesk, Azure, SentinelOne, TenableOt, Lenovo }

/// <summary>
/// One configured integration instance (several vCenters are several instances). Stored in the database and edited in
/// the admin UI. Secrets are decrypted only when the configuration is handed to an adapter.
/// </summary>
public sealed record IntegrationConfig
{
    public required string Id { get; init; }
    public required IntegrationType Type { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    /// <summary>Actions caused by this integration's data are only recorded (spec 18).</summary>
    public bool DryRun { get; init; } = true;
    /// <summary>Use the generated fake fleet instead of the real API (non-production, demos, tests).</summary>
    public bool UseFake { get; init; }
    public int IntervalMinutes { get; init; } = 60;
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Secrets { get; init; } = new Dictionary<string, string>();
    /// <summary>Stored secrets exist but cannot be decrypted (Data Protection keys changed). They must be entered again.</summary>
    public bool SecretsUnreadable { get; init; }

    public string? Setting(string key) => Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
    public string RequiredSetting(string key) => Setting(key) ?? throw new InvalidOperationException($"Integration '{Name}': setting '{key}' is missing.");
    public string RequiredSecret(string key) =>
        Secrets.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : throw new InvalidOperationException(SecretsUnreadable
            ? $"Integration '{Name}': the stored secrets cannot be decrypted (the encryption keys changed). Enter them again."
            : $"Integration '{Name}': secret '{key}' is missing.");
    public SourceKind SourceKind => Type switch
    {
        IntegrationType.PushAgent => SourceKind.PushAgent,
        IntegrationType.ActiveDirectory => SourceKind.ActiveDirectory,
        IntegrationType.Intune => SourceKind.Intune,
        IntegrationType.CrowdStrike => SourceKind.CrowdStrike,
        IntegrationType.Splashtop => SourceKind.Splashtop,
        IntegrationType.VCenter => SourceKind.VCenter,
        IntegrationType.Azure => SourceKind.Azure,
        IntegrationType.SentinelOne => SourceKind.SentinelOne,
        IntegrationType.TenableOt => SourceKind.TenableOt,
        IntegrationType.Lenovo => SourceKind.Lenovo,
        _ => SourceKind.Topdesk,
    };
}

/// <summary>Rules for integration types that may exist only once.</summary>
public static class IntegrationRules
{
    /// <summary>Agent data is always stored under this ID, so the push agent integration must use it.</summary>
    public const string PushAgentId = "push-agent";

    /// <summary>TOPdesk is the one target, the push agent is one endpoint and there is one Lenovo: a second instance would be ignored.</summary>
    public static bool IsSingleInstance(IntegrationType t) => t is IntegrationType.Topdesk or IntegrationType.PushAgent or IntegrationType.Lenovo;

    /// <summary>
    /// Read with an <see cref="ISourceAdapter"/>. The others are TOPdesk (the target), the push agent (reports by itself) and
    /// Lenovo, which only adds values to devices the sources already found.
    /// </summary>
    public static bool IsPulled(IntegrationType t) => !IsSingleInstance(t);

    /// <summary>
    /// Has a dry run switch of its own, which holds back what its records cause. TOPdesk is the target, and Lenovo has no
    /// records: its values reach TOPdesk only through a field an admin maps, together with the other fields of the device.
    /// </summary>
    public static bool HasOwnDryRun(IntegrationType t) => t is not (IntegrationType.Topdesk or IntegrationType.Lenovo);

    /// <summary>TOPdesk is read, the agent queue processed and new Lenovo devices looked up in every run, so their interval is the scheduler's.</summary>
    public static bool HasOwnInterval(IntegrationType t) => !IsSingleInstance(t);

    /// <summary>The enabled instance of a single-instance type (the oldest ID wins if old data has more than one).</summary>
    public static IntegrationConfig? Active(this IEnumerable<IntegrationConfig> configs, IntegrationType type) =>
        configs.Where(c => c.Type == type && c.Enabled).OrderBy(c => c.Id == PushAgentId ? 0 : 1).ThenBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
}

/// <summary>Describes a setting or secret an integration type needs, so the admin UI can render the form.</summary>
/// <param name="Options">A fixed choice instead of free text; the first option is the default.</param>
/// <param name="ShowWhen">Shown (and checked) only while the setting <c>Key</c> has the value <c>Value</c>; an empty setting counts as its first option.</param>
public sealed record SettingDescriptor(string Key, string Label, bool IsSecret = false, bool Required = true, string? Placeholder = null, string? Help = null,
    IReadOnlyList<SettingOption>? Options = null, (string Key, string Value)? ShowWhen = null);

public sealed record SettingOption(string Value, string Text);

/// <summary>Result of a full pull. <see cref="IsComplete"/> must be false if any page failed (deletion guard).</summary>
public sealed record SourceFetchResult(IReadOnlyList<SourceRecord> Records, bool IsComplete, IReadOnlyList<string> Warnings)
{
    public static SourceFetchResult Complete(IReadOnlyList<SourceRecord> records) => new(records, true, []);
}

public sealed record ConnectionTestResult(bool Ok, string Message);

/// <summary>A pull source (AD, Intune, CrowdStrike, Splashtop, vCenter, Azure, SentinelOne, Tenable OT Security). Push agent data arrives via the ingest API.</summary>
public interface ISourceAdapter
{
    IntegrationType Type { get; }
    IReadOnlyList<SettingDescriptor> Settings { get; }
    Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct);
    Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct);
}

/// <summary>Resolves the adapter for an integration (fake adapter when <see cref="IntegrationConfig.UseFake"/>).</summary>
public interface ISourceAdapterFactory
{
    ISourceAdapter Get(IntegrationConfig config);
    IReadOnlyList<SettingDescriptor> SettingsFor(IntegrationType type);
}

/// <summary>Health of an integration, the same in the admin UI and in /api/v1/health.</summary>
public static class IntegrationHealth
{
    /// <summary>
    /// Healthy, Degraded, Unhealthy or Disabled. A source is read at the first scheduler tick after its interval, so it
    /// counts as late after twice the larger of the two; TOPdesk, the push agent and Lenovo are handled in every run.
    /// </summary>
    public static string Of(Persistence.IntegrationEntity i, int schedulerMinutes, DateTimeOffset now)
    {
        if (!i.Enabled) return "Disabled";
        if (i.ConsecutiveFailures >= 3) return "Unhealthy";
        var own = Enum.TryParse<IntegrationType>(i.Type, out var t) && IntegrationRules.HasOwnInterval(t) ? i.IntervalMinutes : 0;
        var expected = TimeSpan.FromMinutes(2 * Math.Max(own, Math.Max(1, schedulerMinutes)));
        return i.LastSuccessAt is null || now - i.LastSuccessAt > expected || i.LastError is not null ? "Degraded" : "Healthy";
    }
}
