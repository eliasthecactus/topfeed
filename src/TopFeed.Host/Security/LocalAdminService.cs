using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Security;

public sealed record LocalAdminState
{
    public string Username { get; init; } = "";
    public string PasswordHash { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset PasswordChangedAt { get; init; }
}

public enum SignInResult { Success, Failed, LockedOut }

/// <summary>
/// The built-in administrator account. It does not exist after installation: whoever opens the setup page within
/// the setup window after the process started chooses the password. When the window has passed without that, the
/// process must be restarted to get a new window.
/// </summary>
public sealed class LocalAdminService
{
    public const string SettingKey = "local_admin";
    public const int MinPasswordLength = 12;
    public const int MaxPasswordLength = 256;
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(5);

    private readonly IDbContextFactory<TopFeedDbContext> _dbFactory;
    private readonly ILogger<LocalAdminService> _log;
    private readonly TimeProvider _time;
    private readonly PasswordHasher<string> _hasher = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    // One sign-in at a time per client address. A fixed set of locks shared by hash: nothing to create, grow or clear.
    private readonly SemaphoreSlim[] _verifyLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Until)> _failures = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Most client addresses with failed sign-ins that are remembered at the same time.</summary>
    public const int MaxTrackedAddresses = 10_000;
    private static readonly TimeSpan PruneEvery = TimeSpan.FromSeconds(30);
    private long _prunedTicks = DateTimeOffset.MinValue.UtcTicks;
    private readonly string _dummyHash;
    private volatile bool _exists;
    private long _existsCheckedTicks = DateTimeOffset.MinValue.UtcTicks;
    private sealed record StampCache(string? Stamp, DateTimeOffset LoadedAt);
    private volatile StampCache? _stamp;
    private static readonly TimeSpan StampCacheTime = TimeSpan.FromSeconds(30);

    public LocalAdminService(IDbContextFactory<TopFeedDbContext> dbFactory, IConfiguration config, ILogger<LocalAdminService> log, TimeProvider? time = null)
    {
        _dbFactory = dbFactory;
        _log = log;
        _time = time ?? TimeProvider.System;
        Enabled = IsEnabled(config);
        SetupOffered = Enabled && (string.IsNullOrWhiteSpace(config["AzureAd:ClientId"]) || config.GetValue<bool?>("LocalAdmin:Enabled") == true);
        SetupWindow = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("LocalAdmin:SetupWindowMinutes", 5), 1, 60));
        StartedAt = _time.GetUtcNow();
        _dummyHash = _hasher.HashPassword("", Guid.NewGuid().ToString());
    }

    /// <summary>
    /// <c>LocalAdmin:Enabled</c>, on by default, also next to Entra ID: the local administrator is the way back in when
    /// Entra ID sign-in or its roles do not work. The one place that reads the setting (start-up and this service).
    /// </summary>
    public static bool IsEnabled(IConfiguration config) => config.GetValue<bool?>("LocalAdmin:Enabled") ?? true;

    /// <summary>False when sign-in is left to Entra ID only (<c>LocalAdmin:Enabled=false</c>).</summary>
    public bool Enabled { get; }

    /// <summary>
    /// Whether the anonymous first-start setup page may create the account. Next to Entra ID only when
    /// <c>LocalAdmin:Enabled=true</c> is set explicitly: an Entra ID installation that never had a local administrator
    /// must not offer the setup to the first visitor after every restart. <c>LocalAdmin:Password</c> works either way.
    /// </summary>
    public bool SetupOffered { get; }

    /// <summary>Number of client addresses with failed sign-ins that are remembered right now.</summary>
    public int TrackedAddresses => _failures.Count;
    public TimeSpan SetupWindow { get; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset SetupDeadline => StartedAt + SetupWindow;
    public bool SetupWindowOpen => _time.GetUtcNow() < SetupDeadline;

    /// <summary>The window starts when the server accepts requests, not while migrations run.</summary>
    public void StartSetupWindow() => StartedAt = _time.GetUtcNow();

    /// <summary>True once the administrator exists. While it does not, the database is asked again every few seconds.</summary>
    public async ValueTask<bool> ExistsAsync(CancellationToken ct = default)
    {
        if (_exists) return true;
        var now = _time.GetUtcNow();
        var checkedAt = new DateTimeOffset(Interlocked.Read(ref _existsCheckedTicks), TimeSpan.Zero);
        if (now - checkedAt < TimeSpan.FromSeconds(3)) return false;
        Interlocked.Exchange(ref _existsCheckedTicks, now.UtcTicks);
        return _exists = await ReadAsync(ct) is not null;
    }

    /// <summary>
    /// Value stored in the session cookie at sign-in. It changes with the password and when the account is removed
    /// or created again, so older sessions stop working (<see cref="IsSessionValidAsync"/>).
    /// </summary>
    public static string Stamp(LocalAdminState state)
    {
        var raw = $"{state.Username.ToLowerInvariant()}|{state.CreatedAt.UtcTicks}|{state.PasswordChangedAt.UtcTicks}|{state.PasswordHash}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..32];
    }

    public async Task<string?> CurrentStampAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (_stamp is { } cached && now - cached.LoadedAt < StampCacheTime) return cached.Stamp;
        var state = await ReadAsync(ct);
        var stamp = state is null ? null : Stamp(state);
        _stamp = new StampCache(stamp, now);
        return stamp;
    }

    /// <summary>
    /// A local session is valid while the account is enabled, exists, and the password has not changed since sign-in.
    /// Changes made by another instance are seen within 30 seconds.
    /// </summary>
    public async Task<bool> IsSessionValidAsync(string? stamp, CancellationToken ct = default) =>
        Enabled && !string.IsNullOrEmpty(stamp) && await CurrentStampAsync(ct) is { } current
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(current), System.Text.Encoding.ASCII.GetBytes(stamp));

    private void ForgetStamp() => _stamp = null;

    /// <summary>Removes the account so the next start opens a new setup window (<c>LocalAdmin:Reset=true</c>).</summary>
    public async Task ResetAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
        if (entity is null) return;
        db.Settings.Remove(entity);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = _time.GetUtcNow(), User = "system", Area = "local_admin", Key = "account", OldValue = null, NewValue = "removed at start (LocalAdmin:Reset)" });
        await db.SaveChangesAsync(ct);
        _exists = false;
        ForgetStamp();
        _log.LogWarning("The local administrator was removed because LocalAdmin:Reset is set. Remove the setting after the new password is chosen.");
    }

    /// <summary>
    /// Unattended installation: creates the administrator from <c>LocalAdmin:Password</c> (or the file named by
    /// <c>LocalAdmin:PasswordFile</c>, for container secrets) and <c>LocalAdmin:Username</c> (default "admin").
    /// Does nothing when the administrator already exists: the setting never overwrites a password that was changed
    /// later. An unusable password is reported in the log and the browser setup stays available.
    /// </summary>
    /// <returns>True when the account was created now.</returns>
    public async Task<bool> ProvisionFromConfigurationAsync(IConfiguration config, CancellationToken ct = default)
    {
        var password = config["LocalAdmin:Password"];
        var file = config["LocalAdmin:PasswordFile"];
        if (string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(file))
        {
            try { password = (await File.ReadAllTextAsync(file, ct)).TrimEnd('\r', '\n'); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogError("LocalAdmin:PasswordFile {File} cannot be read ({Reason}). The administrator was not created.", file, ex.Message);
                return false;
            }
        }
        if (string.IsNullOrEmpty(password)) return false;

        var username = (config["LocalAdmin:Username"] ?? "admin").Trim();
        if ((ValidateUsername(username) ?? ValidatePassword(password, password, username)) is { } error)
        {
            _log.LogError("The administrator from the configuration (LocalAdmin:Username / LocalAdmin:Password) was not created: {Reason}", error);
            return false;
        }

        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            if (await db.Settings.AnyAsync(s => s.Key == SettingKey, ct))
            {
                _exists = true;
                _log.LogInformation("The local administrator already exists; LocalAdmin:Password is ignored. To set a new password start once with LocalAdmin:Reset=true.");
                return false;
            }
            var now = _time.GetUtcNow();
            var state = new LocalAdminState { Username = username, PasswordHash = _hasher.HashPassword(username, password), CreatedAt = now, PasswordChangedAt = now };
            db.Settings.Add(new SettingEntity { Key = SettingKey, ValueJson = Json.Write(state), UpdatedAt = now, UpdatedBy = "system" });
            db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = "system", Area = "local_admin", Key = "account", OldValue = null, NewValue = $"created from the configuration (user name {username})" });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Another instance that started at the same moment created the account first.
                _exists = true;
                ForgetStamp();
                _log.LogInformation("The local administrator was created by another instance at the same time; LocalAdmin:Password is ignored here.");
                return false;
            }
            _exists = true;
            ForgetStamp();
            _log.LogWarning("Local administrator {Username} created from the configuration. Change the password under Account and remove LocalAdmin:Password from the configuration.", username);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Creates the administrator. Only possible once and only while the setup window is open.</summary>
    /// <returns>Null on success, otherwise the message for the user.</returns>
    public async Task<string?> CreateAsync(string username, string password, string confirm, string? remoteAddress, CancellationToken ct = default)
    {
        username = username.Trim();
        if (ValidateUsername(username) is { } nameError) return nameError;
        if (ValidatePassword(password, confirm, username) is { } passwordError) return passwordError;

        await _gate.WaitAsync(ct);
        try
        {
            if (!SetupWindowOpen) return "The setup time has passed. Restart TopFeed to get a new one.";
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            if (await db.Settings.AnyAsync(s => s.Key == SettingKey, ct))
            {
                _exists = true;
                return "The administrator already exists. Sign in instead.";
            }
            var now = _time.GetUtcNow();
            var state = new LocalAdminState { Username = username, PasswordHash = _hasher.HashPassword(username, password), CreatedAt = now, PasswordChangedAt = now };
            db.Settings.Add(new SettingEntity { Key = SettingKey, ValueJson = Json.Write(state), UpdatedAt = now, UpdatedBy = username });
            db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = username, Area = "local_admin", Key = "account", OldValue = null, NewValue = $"created during first-start setup from {remoteAddress ?? "unknown address"}" });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Created through another instance between the check above and the save.
                _exists = true;
                ForgetStamp();
                return "The administrator already exists. Sign in instead.";
            }
            _exists = true;
            ForgetStamp();
            _log.LogWarning("Local administrator {Username} created from {RemoteAddress}", username, remoteAddress);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(SignInResult Result, string? Username)> VerifyAsync(string username, string password, string? remoteAddress, CancellationToken ct = default)
    {
        var (result, state) = await VerifyStateAsync(username, password, remoteAddress, ct);
        return (result, state?.Username);
    }

    /// <summary>Like <see cref="VerifyAsync"/>, with the account state on success (for the session stamp).</summary>
    public async Task<(SignInResult Result, LocalAdminState? State)> VerifyStateAsync(string username, string password, string? remoteAddress, CancellationToken ct = default)
    {
        username = username.Trim();
        var now = _time.GetUtcNow();
        // Counted per client address, whatever name is tried: one address cannot guess on, and a stranger cannot lock
        // the administrator out from elsewhere. The rate limit (20 attempts per address in 5 minutes) applies as well.
        var key = string.IsNullOrEmpty(remoteAddress) ? "unknown" : remoteAddress;
        var keyLock = _verifyLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % (uint)_verifyLocks.Length];
        await keyLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_failures.TryGetValue(key, out var f))
            {
                if (f.Until <= now) _failures.TryRemove(key, out _);
                else if (f.Count >= MaxFailures) return (SignInResult.LockedOut, null);
            }

            var state = await ReadAsync(ct);
            var nameMatches = state is not null && string.Equals(state.Username, username, StringComparison.OrdinalIgnoreCase);
            // Always hash, so an unknown name takes as long as a wrong password.
            var verified = password.Length <= MaxPasswordLength
                ? _hasher.VerifyHashedPassword(username, nameMatches ? state!.PasswordHash : _dummyHash, password)
                : PasswordVerificationResult.Failed;
            if (nameMatches && verified != PasswordVerificationResult.Failed)
            {
                _failures.TryRemove(key, out _);
                _log.LogInformation("Local administrator signed in from {RemoteAddress}", remoteAddress);
                return (SignInResult.Success, state);
            }

            PruneFailures(now);
            var entry = _failures.AddOrUpdate(key, _ => (1, now + LockoutTime), (_, old) => old.Until <= now ? (1, now + LockoutTime) : (old.Count + 1, now + LockoutTime));
            _log.LogWarning("Failed sign-in for the local administrator from {RemoteAddress} ({Count} in a row)", remoteAddress, entry.Count);
            if (entry.Count == MaxFailures) await AuditAsync("system", $"sign-in from {remoteAddress ?? "unknown address"} locked for {LockoutTime.TotalMinutes:0} minutes after {MaxFailures} failed attempts", ct);
            return (entry.Count >= MaxFailures ? SignInResult.LockedOut : SignInResult.Failed, null);
        }
        finally
        {
            keyLock.Release();
        }
    }

    /// <returns>Null on success, otherwise the message for the user.</returns>
    public async Task<string?> ChangePasswordAsync(string username, string current, string password, string confirm, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entity = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
            var state = Json.TryRead<LocalAdminState>(entity?.ValueJson);
            if (entity is null || state is null || !string.Equals(state.Username, username, StringComparison.OrdinalIgnoreCase))
                return "Only the local administrator can change this password.";
            if (current.Length > MaxPasswordLength || _hasher.VerifyHashedPassword(state.Username, state.PasswordHash, current) == PasswordVerificationResult.Failed)
                return "The current password is not correct.";
            if (ValidatePassword(password, confirm, state.Username) is { } error) return error;
            if (password == current) return "The new password must differ from the current one.";
            var now = _time.GetUtcNow();
            entity.ValueJson = Json.Write(state with { PasswordHash = _hasher.HashPassword(state.Username, password), PasswordChangedAt = now });
            entity.UpdatedAt = now;
            entity.UpdatedBy = state.Username;
            db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = state.Username, Area = "local_admin", Key = "account", OldValue = null, NewValue = "password changed, other sessions ended" });
            await db.SaveChangesAsync(ct);
            ForgetStamp();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Keeps the table of failed sign-ins bounded. Ended entries are dropped at most every 30 seconds (not on every
    /// failure: with many addresses that was a full pass per attempt), and above <see cref="MaxTrackedAddresses"/> at
    /// once: first addresses that are not locked, then any, so memory stays bounded whatever arrives.
    /// </summary>
    private void PruneFailures(DateTimeOffset now)
    {
        var over = _failures.Count >= MaxTrackedAddresses;
        var last = Interlocked.Read(ref _prunedTicks);
        if (!over && (_failures.Count <= 1000 || now.UtcTicks - last < PruneEvery.Ticks)) return;
        // One pass at a time; the others carry on.
        if (Interlocked.CompareExchange(ref _prunedTicks, now.UtcTicks, last) != last) return;
        foreach (var (k, v) in _failures)
            if (v.Until <= now) _failures.TryRemove(k, out _);
        if (_failures.Count < MaxTrackedAddresses) return;
        var target = MaxTrackedAddresses * 9 / 10;
        foreach (var (k, v) in _failures)
        {
            if (_failures.Count <= target) return;
            if (v.Count < MaxFailures) _failures.TryRemove(k, out _);
        }
        foreach (var k in _failures.Keys)
        {
            if (_failures.Count <= target) return;
            _failures.TryRemove(k, out _);
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

    public static string? ValidateUsername(string username) =>
        username.Length is < 3 or > 64 ? "The user name needs 3 to 64 characters."
        : !username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '@') ? "The user name can contain letters, digits and . - _ @"
        : null;

    public static string? ValidatePassword(string password, string confirm, string username) =>
        password.Length < MinPasswordLength ? $"The password needs at least {MinPasswordLength} characters."
        : password.Length > MaxPasswordLength ? $"The password can have at most {MaxPasswordLength} characters."
        : password != confirm ? "The two passwords are not the same."
        : string.Equals(password, username, StringComparison.OrdinalIgnoreCase) ? "The password must not be the user name."
        : password.Distinct().Count() < 5 ? "The password is too simple."
        : null;

    private async Task<LocalAdminState?> ReadAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return json is null ? null : Json.TryRead<LocalAdminState>(json);
    }

    private async Task AuditAsync(string user, string text, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = _time.GetUtcNow(), User = user, Area = "local_admin", Key = "account", OldValue = null, NewValue = text });
        await db.SaveChangesAsync(ct);
    }
}
