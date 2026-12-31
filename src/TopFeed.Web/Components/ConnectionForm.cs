using TopFeed.Sources.Splashtop;

namespace TopFeed.Web.Components;

/// <summary>What the form of an integration holds about its connection: the settings and secrets its type needs, and what was typed.</summary>
public sealed class ConnectionForm(IntegrationType type, IReadOnlyList<SettingDescriptor> fields)
{
    private readonly Dictionary<string, string> _settings = [];
    private readonly Dictionary<string, string> _newSecrets = [];
    private HashSet<string> _storedSecrets = [];

    public IntegrationType Type => type;
    public IReadOnlyList<SettingDescriptor> Fields => fields;
    /// <summary>Stored settings this version has no field for.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> OtherSettings { get; private init; } = [];
    /// <summary>The stored secrets cannot be decrypted, so they must be entered again.</summary>
    public bool SecretsUnreadable { get; private set; }

    /// <summary>The form for a stored integration. Only the names of its secrets are used: the values never reach a form field.</summary>
    public static ConnectionForm Of(IntegrationConfig stored, IReadOnlyList<SettingDescriptor> fields)
    {
        var form = new ConnectionForm(stored.Type, fields)
        {
            OtherSettings = stored.Settings.Where(s => fields.All(f => f.Key != s.Key)).ToList(),
            SecretsUnreadable = stored.SecretsUnreadable,
            _storedSecrets = stored.Secrets.Where(s => !string.IsNullOrEmpty(s.Value)).Select(s => s.Key).ToHashSet(),
        };
        foreach (var (key, value) in stored.Settings) form._settings[key] = value;
        return form;
    }

    public string? Setting(string key) => _settings.GetValueOrDefault(key);
    public void Set(string key, string? value) => _settings[key] = value ?? "";
    public string? NewSecret(string key) => _newSecrets.GetValueOrDefault(key);
    public void SetSecret(string key, string? value) => _newSecrets[key] = value ?? "";
    public bool HasStoredSecret(string key) => _storedSecrets.Contains(key);

    /// <summary>A setting that belongs to another choice (for example the Splashtop cloud while the gateway is chosen) is hidden.</summary>
    public bool Visible(SettingDescriptor d) => d.ShowWhen is not { } w || string.Equals(Current(w.Key), w.Value, StringComparison.OrdinalIgnoreCase);

    private string Current(string key) => _settings.GetValueOrDefault(key) is { Length: > 0 } v ? v
        : fields.FirstOrDefault(x => x.Key == key)?.Options?.FirstOrDefault()?.Value ?? "";

    /// <summary>What is wrong with the value of one field, shown next to it.</summary>
    public string? ErrorOf(SettingDescriptor d) => type == IntegrationType.Splashtop && d.Key == SplashtopLinks.SessionSetting ? SplashtopLinks.Error(Setting) : null;

    /// <summary>Why the form cannot be saved, or null.</summary>
    /// <param name="used">Whether the integration is on and reads the real system: only then everything it needs must be there.</param>
    public string? Problem(bool used)
    {
        if (fields.Select(ErrorOf).FirstOrDefault(e => e is not null) is { } wrong) return wrong;
        if (!used) return null;
        var missing = fields.Where(d => Visible(d) && d.Required
            && (d.IsSecret ? !HasStoredSecret(d.Key) && string.IsNullOrEmpty(NewSecret(d.Key)) : string.IsNullOrWhiteSpace(Setting(d.Key)))).Select(d => d.Label).ToList();
        return missing.Count > 0 ? "Required when the integration is on: " + string.Join(", ", missing) : null;
    }

    /// <summary>The settings to store or to test: without empty ones.</summary>
    public Dictionary<string, string> Settings() => _settings.Where(s => !string.IsNullOrWhiteSpace(s.Value)).ToDictionary(s => s.Key, s => s.Value.Trim());

    /// <summary>The secrets that were typed; the others keep their stored value.</summary>
    public Dictionary<string, string> NewSecrets() => _newSecrets.Where(s => !string.IsNullOrEmpty(s.Value)).ToDictionary();

    /// <summary>The integration as the form shows it, to test the connection before it is saved.</summary>
    public IntegrationConfig ForTest(string? id, string name, bool useFake, IReadOnlyDictionary<string, string>? storedSecrets)
    {
        var secrets = new Dictionary<string, string>(storedSecrets ?? new Dictionary<string, string>());
        foreach (var (key, value) in NewSecrets()) secrets[key] = value;
        return new IntegrationConfig
        {
            Id = string.IsNullOrWhiteSpace(id) ? "test" : id, Type = type, Name = name, Enabled = true, DryRun = true, UseFake = useFake,
            Settings = Settings(), Secrets = secrets,
        };
    }

    /// <summary>Runs a connection test, at most a minute, with its error as the result.</summary>
    public static async Task<ConnectionTestResult> TestAsync(Func<CancellationToken, Task<ConnectionTestResult>> test)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { return await test(cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || cts.IsCancellationRequested) { return new ConnectionTestResult(false, ex.Message); }
    }
}
