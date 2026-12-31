using System.Security.Cryptography;
using System.Text.RegularExpressions;
using TopFeed.Sources.Splashtop;

namespace TopFeed.Proxy.Reading;

/// <summary>An integration of this proxy, as it is stored.</summary>
public sealed record StoredIntegration
{
    public string Id { get; init; } = "";
    public IntegrationType Type { get; init; }
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public bool UseFake { get; init; }
    public int IntervalMinutes { get; init; } = 60;
    public Dictionary<string, string> Settings { get; init; } = [];
    public string? SecretsProtected { get; init; }
    /// <summary>Changes with everything that is saved: what was read with the values before is not sent any more.</summary>
    public Guid Version { get; init; }
}

/// <summary>The integrations of this proxy. Their credentials stay here.</summary>
public sealed partial class ProxyIntegrations(IStateStore store, SecretProtector protector, IHostEnvironment environment)
{
    private const string Key = "integrations", Area = "integration";
    private volatile IReadOnlyList<StoredIntegration> current = [];

    public IReadOnlyList<StoredIntegration> List => current;
    public bool FakeAllowed => !environment.IsProduction();
    public static IReadOnlyList<IntegrationType> Types { get; } = [.. Enum.GetValues<IntegrationType>().Where(IntegrationRules.IsPulled)];

    /// <summary>Raised after a change.</summary>
    public event Action? Changed;

    public async Task LoadAsync(CancellationToken ct = default) => Apply(Parse(await store.ReadAsync(Key, ct)));

    private static List<StoredIntegration> Parse(string? json) => json is null ? [] : Json.Read<List<StoredIntegration>>(json);
    private void Apply(IEnumerable<StoredIntegration> next) => current = [.. next.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];

    public IntegrationConfig ConfigOf(StoredIntegration i)
    {
        var secrets = SecretsOf(i, out var unreadable);
        return new()
        {
            Id = i.Id, Type = i.Type, Name = i.Name, Enabled = i.Enabled, DryRun = true, UseFake = i.UseFake, IntervalMinutes = i.IntervalMinutes,
            Settings = i.Settings, Secrets = secrets, SecretsUnreadable = unreadable,
        };
    }

    private Dictionary<string, string> SecretsOf(StoredIntegration i, out bool unreadable)
    {
        unreadable = false;
        try { return Json.TryRead<Dictionary<string, string>>(protector.Unprotect(i.SecretsProtected)) ?? []; }
        catch (CryptographicException)
        {
            unreadable = true;
            return [];
        }
    }

    /// <summary>What is wrong with the ID of a new integration, or null.</summary>
    public string? CheckId(string id) => !IdPattern().IsMatch(id) ? "2 to 41 characters: lowercase letters, digits and dashes." : current.Any(i => i.Id == id) ? "This ID is already used." : null;

    /// <summary>Saves an integration. Secrets that are not named keep their stored value.</summary>
    public async Task SaveAsync(StoredIntegration input, bool isNew, IReadOnlyDictionary<string, string> newSecrets, string user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new InvalidOperationException("A name is required.");
        if (isNew && CheckId(input.Id) is { } wrongId) throw new InvalidOperationException(wrongId);
        if (!IntegrationRules.IsPulled(input.Type)) throw new InvalidOperationException($"{IntegrationText.Name(input.Type)} is set up in TopFeed itself.");
        if (input.Type == IntegrationType.Splashtop && SplashtopLinks.Error(input.Settings.GetValueOrDefault) is { } linkError) throw new InvalidOperationException(linkError);
        await ChangeAsync(list =>
        {
            var stored = list.FirstOrDefault(i => i.Id == input.Id);
            if (isNew && stored is not null) throw new InvalidOperationException("This ID is already used.");
            if (!isNew && stored is null) throw new InvalidOperationException($"{input.Name} no longer exists.");
            if (stored is not null && stored.Type != input.Type) throw new InvalidOperationException("The type of an integration cannot be changed.");
            if (input.UseFake && !FakeAllowed && stored?.UseFake != true) throw new InvalidOperationException("Demo data cannot be switched on in production.");
            if (stored is null && list.Count >= ProxyProtocol.MaxIntegrations) throw new InvalidOperationException($"A proxy can have {ProxyProtocol.MaxIntegrations} integrations.");
            var secrets = stored is null ? [] : SecretsOf(stored, out _);
            foreach (var (key, value) in newSecrets) secrets[key] = value;
            var next = input with
            {
                Name = input.Name.Trim(), IntervalMinutes = Math.Clamp(input.IntervalMinutes, 5, 10080), Version = Guid.NewGuid(), SecretsProtected = protector.Protect(Json.Write(secrets)),
            };
            return ([.. list.Where(i => i.Id != input.Id), next],
                new AuditNote(user, Area, input.Id, stored is null ? null : Text(stored), Text(next) + (newSecrets.Count > 0 ? $"|secrets changed: {string.Join(",", newSecrets.Keys)}" : "")));
        }, user, ct);
    }

    private static string Text(StoredIntegration i) => $"{i.Name}|{i.Type}|{(i.Enabled ? "on" : "off")}|every {i.IntervalMinutes} min|fake={i.UseFake}|{Json.Write(i.Settings)}";

    public Task SetEnabledAsync(string id, bool on, string user, CancellationToken ct = default) => ChangeAsync(list =>
    {
        var stored = list.FirstOrDefault(i => i.Id == id) ?? throw new InvalidOperationException("The integration no longer exists.");
        var next = stored with { Enabled = on, Version = Guid.NewGuid() };
        return ([.. list.Select(i => i.Id == id ? next : i)], new AuditNote(user, Area, id, Text(stored), Text(next)));
    }, user, ct);

    public Task DeleteAsync(string id, string user, CancellationToken ct = default) => ChangeAsync(list =>
    {
        var stored = list.FirstOrDefault(i => i.Id == id) ?? throw new InvalidOperationException("The integration no longer exists.");
        return ([.. list.Where(i => i.Id != id)], new AuditNote(user, Area, id, Text(stored), "(deleted)"));
    }, user, ct);

    private async Task ChangeAsync(Func<List<StoredIntegration>, (List<StoredIntegration> Next, AuditNote Note)> change, string user, CancellationToken ct)
    {
        List<StoredIntegration> next = [];
        await store.ChangeAsync(Key, json =>
        {
            (next, var note) = change(Parse(json));
            return new StateChange(Json.Write(next), user, note);
        }, ct);
        Apply(next);
        Changed?.Invoke();
    }

    [GeneratedRegex(ProxyProtocol.IdPattern)]
    private static partial Regex IdPattern();
}
