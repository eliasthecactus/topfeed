namespace TopFeed.Sources.Storage;

/// <summary>
/// Small values under a name, stored as JSON, whose changes are written to the audit log: the settings table of TopFeed, or
/// the data folder of an integration proxy.
/// </summary>
public interface IStateStore
{
    /// <summary>The stored value, or null when there is none.</summary>
    Task<string?> ReadAsync(string key, CancellationToken ct = default);

    /// <summary>For a caller that cannot wait, like the check of a TLS certificate. Everybody else uses <see cref="ReadAsync"/>.</summary>
    string? Read(string key);

    /// <summary>
    /// Changes a value. <paramref name="change"/> gets the stored value (null: none) while nobody else can change it, and
    /// returns what to store, or null to leave it as it is. It is called a second time when somebody else stored the first
    /// value of this name at the same moment, so it must do nothing but work out the change.
    /// </summary>
    Task ChangeAsync(string key, Func<string?, StateChange?> change, CancellationToken ct = default);

    /// <summary>An entry in the audit log without a change.</summary>
    Task AuditAsync(AuditNote note, CancellationToken ct = default);
}

/// <param name="Value">The new value as JSON; null removes it.</param>
/// <param name="By">Who changed it; null keeps the name stored with the value (a change that nobody made).</param>
public sealed record StateChange(string? Value, string? By, params IReadOnlyList<AuditNote> Notes);

/// <summary>An entry of the audit log. It must never contain a secret.</summary>
public sealed record AuditNote(string User, string Area, string Key, string? OldValue, string? NewValue);
