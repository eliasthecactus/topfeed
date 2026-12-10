using TopFeed.Core.Model;

namespace TopFeed.Infrastructure.Integrations;

public enum IntegrationType { PushAgent, ActiveDirectory, Intune, CrowdStrike, Splashtop, VCenter, Topdesk, Smtp }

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

    public string? Setting(string key) => Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
    public string RequiredSetting(string key) => Setting(key) ?? throw new InvalidOperationException($"Integration '{Name}': setting '{key}' is missing.");
    public string RequiredSecret(string key) =>
        Secrets.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : throw new InvalidOperationException($"Integration '{Name}': secret '{key}' is missing.");
    public SourceKind SourceKind => Type switch
    {
        IntegrationType.PushAgent => SourceKind.PushAgent,
        IntegrationType.ActiveDirectory => SourceKind.ActiveDirectory,
        IntegrationType.Intune => SourceKind.Intune,
        IntegrationType.CrowdStrike => SourceKind.CrowdStrike,
        IntegrationType.Splashtop => SourceKind.Splashtop,
        IntegrationType.VCenter => SourceKind.VCenter,
        _ => SourceKind.Topdesk,
    };
}

/// <summary>Describes a setting or secret an integration type needs, so the admin UI can render the form.</summary>
public sealed record SettingDescriptor(string Key, string Label, bool IsSecret = false, bool Required = true, string? Placeholder = null, string? Help = null);

/// <summary>Result of a full pull. <see cref="IsComplete"/> must be false if any page failed (deletion guard).</summary>
public sealed record SourceFetchResult(IReadOnlyList<SourceRecord> Records, bool IsComplete, IReadOnlyList<string> Warnings)
{
    public static SourceFetchResult Complete(IReadOnlyList<SourceRecord> records) => new(records, true, []);
}

public sealed record ConnectionTestResult(bool Ok, string Message);

/// <summary>A pull source (AD, Intune, CrowdStrike, Splashtop, vCenter). Push agent data arrives via the ingest API.</summary>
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
