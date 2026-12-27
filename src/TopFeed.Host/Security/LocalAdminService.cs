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

/// <summary>A local account with the viewer role: it sees every page and changes nothing.</summary>
public sealed record LocalViewerState
{
    public string Username { get; init; } = "";
    public string PasswordHash { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public string CreatedBy { get; init; } = "";
    public DateTimeOffset PasswordChangedAt { get; init; }
}

public sealed record LocalViewers
{
    public List<LocalViewerState> Items { get; init; } = [];
}

/// <summary>An account that signed in locally, with the stamp its session carries.</summary>
public sealed record LocalAccount(string Username, string Role, string Stamp);

public enum SignInResult { Success, Failed, LockedOut }

/// <summary>
/// The accounts kept in TopFeed itself: the built-in administrator, and the viewers an administrator adds.
/// The administrator does not exist after installation: whoever opens the setup page within
/// the setup window after the process started chooses the password. When the window has passed without that, the
/// process must be restarted to get a new window.
/// </summary>
public sealed class LocalAdminService
{
    public const string SettingKey = "local_admin";
    public const string ViewersKey = "local_viewers";
    public const int MaxViewers = 200;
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
    private sealed record StampCache(IReadOnlyList<string> Stamps, DateTimeOffset LoadedAt);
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
    public static string Stamp(LocalAdminState state) => Stamp("", state.Username, state.CreatedAt, state.PasswordChangedAt, state.PasswordHash);

    /// <summary>Never the stamp of an administrator, whatever the account contains.</summary>
    public static string Stamp(LocalViewerState state) => Stamp("viewer|", state.Username, state.CreatedAt, state.PasswordChangedAt, state.PasswordHash);

    private static string Stamp(string kind, string username, DateTimeOffset created, DateTimeOffset changed, string hash)
    {
        var raw = $"{kind}{username.ToLowerInvariant()}|{created.UtcTicks}|{changed.UtcTicks}|{hash}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..32];
    }

    private async Task<IReadOnlyList<string>> CurrentStampsAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_stamp is { } cached && now - cached.LoadedAt < StampCacheTime) return cached.Stamps;
        var (admin, viewers) = await ReadAccountsAsync(ct);
        List<string> stamps = [.. viewers.Select(Stamp)];
        if (admin is not null) stamps.Add(Stamp(admin));
        _stamp = new StampCache(stamps, now);
        return stamps;
    }

    /// <summary>
    /// A local session is valid while local sign-in is enabled, the account exists, and its password has not changed since
    /// sign-in. Changes made by another instance are seen within 30 seconds.
    /// </summary>
    public async Task<bool> IsSessionValidAsync(string? stamp, CancellationToken ct = default)
    {
        if (!Enabled || string.IsNullOrEmpty(stamp)) return false;
        var given = System.Text.Encoding.UTF8.GetBytes(stamp);
        var valid = false;
        foreach (var current in await CurrentStampsAsync(ct))
            valid |= System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(current), given);
        return valid;
    }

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
            if (await IsViewerNameAsync(db, username, ct))
            {
                _log.LogError("The administrator from the configuration (LocalAdmin:Username / LocalAdmin:Password) was not created: {Reason}", NameOfViewer);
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
            if (await IsViewerNameAsync(db, username, ct)) return NameOfViewer;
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

    /// <summary>Checks a local sign-in. On success with the account, its role and the stamp for the session.</summary>
    public async Task<(SignInResult Result, LocalAccount? Account)> VerifyAsync(string username, string password, string? remoteAddress, CancellationToken ct = default)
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

            var (admin, viewers) = await ReadAccountsAsync(ct);
            // The administrator first: a viewer can never stand in for the account with that name.
            var (hash, account) = admin is not null && SameName(admin.Username, username)
                ? (admin.PasswordHash, new LocalAccount(admin.Username, Roles.Admin, Stamp(admin)))
                : viewers.FirstOrDefault(v => SameName(v.Username, username)) is { } viewer
                    ? (viewer.PasswordHash, new LocalAccount(viewer.Username, Roles.Viewer, Stamp(viewer)))
                    : (_dummyHash, (LocalAccount?)null);
            // Always hash, so an unknown name takes as long as a wrong password.
            var verified = password.Length <= MaxPasswordLength
                ? _hasher.VerifyHashedPassword(username, hash, password)
                : PasswordVerificationResult.Failed;
            if (account is not null && verified != PasswordVerificationResult.Failed)
            {
                _failures.TryRemove(key, out _);
                _log.LogInformation("Local account {Username} signed in from {RemoteAddress}", account.Username, remoteAddress);
                return (SignInResult.Success, account);
            }

            PruneFailures(now);
            var entry = _failures.AddOrUpdate(key, _ => (1, now + LockoutTime), (_, old) => old.Until <= now ? (1, now + LockoutTime) : (old.Count + 1, now + LockoutTime));
            _log.LogWarning("Failed local sign-in from {RemoteAddress} ({Count} in a row)", remoteAddress, entry.Count);
            if (entry.Count == MaxFailures) await AuditAsync("system", $"sign-in from {remoteAddress ?? "unknown address"} locked for {LockoutTime.TotalMinutes:0} minutes after {MaxFailures} failed attempts", ct);
            return (entry.Count >= MaxFailures ? SignInResult.LockedOut : SignInResult.Failed, null);
        }
        finally
        {
            keyLock.Release();
        }
    }

    /// <summary>A local account changes its own password.</summary>
    /// <returns>Null on success, otherwise the message for the user.</returns>
    public async Task<string?> ChangePasswordAsync(string username, string current, string password, string confirm, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entity = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
            var admin = Json.TryRead<LocalAdminState>(entity?.ValueJson);
            var isAdmin = entity is not null && admin is not null && SameName(admin.Username, username);
            var (row, viewers) = isAdmin ? (null, new LocalViewers()) : await ViewersAsync(db, ct);
            var viewer = viewers.Items.FirstOrDefault(v => SameName(v.Username, username));
            if (!isAdmin && viewer is null) return "Only a local account can change its password here.";
            var name = isAdmin ? admin!.Username : viewer!.Username;
            if (current.Length > MaxPasswordLength || _hasher.VerifyHashedPassword(name, isAdmin ? admin!.PasswordHash : viewer!.PasswordHash, current) == PasswordVerificationResult.Failed)
                return "The current password is not correct.";
            if (ValidatePassword(password, confirm, name) is { } error) return error;
            if (password == current) return "The new password must differ from the current one.";
            var now = _time.GetUtcNow();
            if (isAdmin)
            {
                entity!.ValueJson = Json.Write(admin! with { PasswordHash = _hasher.HashPassword(name, password), PasswordChangedAt = now });
                entity.UpdatedAt = now;
                entity.UpdatedBy = name;
            }
            else SetViewers(db, row, viewers.Items.Select(v => v != viewer ? v : v with { PasswordHash = _hasher.HashPassword(name, password), PasswordChangedAt = now }), name, now);
            db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = name, Area = isAdmin ? "local_admin" : ViewerArea, Key = isAdmin ? "account" : name, OldValue = null, NewValue = "password changed, other sessions ended" });
            await db.SaveChangesAsync(ct);
            ForgetStamp();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------- viewers (managed by an administrator on the Account page) ----------

    private const string ViewerArea = "local_viewer";
    private const string NameOfViewer = "A viewer already has this user name. Choose another one.";

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<LocalViewerState>> ViewersAsync(CancellationToken ct = default) =>
        (await ReadAccountsAsync(ct)).Viewers.OrderBy(v => v.Username, StringComparer.OrdinalIgnoreCase).ToList();

    /// <returns>Null on success, otherwise the message for the user.</returns>
    public Task<string?> AddViewerAsync(string username, string password, string confirm, string by, CancellationToken ct = default)
    {
        username = username.Trim();
        return ChangeViewersAsync(username, by, "created", async (db, items, now) =>
        {
            if ((ValidateUsername(username) ?? ValidatePassword(password, confirm, username)) is { } error) return error;
            if (items.Any(v => SameName(v.Username, username))) return NameOfViewer;
            var admin = Json.TryRead<LocalAdminState>(await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct));
            if (admin is not null && SameName(admin.Username, username)) return "The administrator has this user name. Choose another one.";
            if (items.Count >= MaxViewers) return $"There can be at most {MaxViewers} viewers. Use Entra ID for more.";
            items.Add(new LocalViewerState { Username = username, PasswordHash = _hasher.HashPassword(username, password), CreatedAt = now, CreatedBy = by, PasswordChangedAt = now });
            return null;
        }, ct);
    }

    /// <summary>A new password set by an administrator (forgotten password). It ends the sessions of the viewer.</summary>
    /// <returns>Null on success, otherwise the message for the user.</returns>
    public Task<string?> SetViewerPasswordAsync(string username, string password, string confirm, string by, CancellationToken ct = default) =>
        ChangeViewersAsync(username, by, "password set by an administrator, sessions ended", (_, items, now) =>
        {
            var at = items.FindIndex(v => SameName(v.Username, username));
            if (at < 0) return Task.FromResult<string?>("This viewer no longer exists.");
            if (ValidatePassword(password, confirm, items[at].Username) is { } error) return Task.FromResult<string?>(error);
            items[at] = items[at] with { PasswordHash = _hasher.HashPassword(items[at].Username, password), PasswordChangedAt = now };
            return Task.FromResult<string?>(null);
        }, ct);

    /// <returns>Null on success, otherwise the message for the user.</returns>
    public Task<string?> RemoveViewerAsync(string username, string by, CancellationToken ct = default) =>
        ChangeViewersAsync(username, by, "removed, sessions ended", (_, items, _) =>
            Task.FromResult(items.RemoveAll(v => SameName(v.Username, username)) == 0 ? "This viewer no longer exists." : null), ct);

    private async Task<string?> ChangeViewersAsync(string username, string by, string what,
        Func<TopFeedDbContext, List<LocalViewerState>, DateTimeOffset, Task<string?>> change, CancellationToken ct)
    {
        if (!Enabled) return "Local sign-in is switched off (LocalAdmin:Enabled=false).";
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var (row, viewers) = await ViewersAsync(db, ct);
            var items = viewers.Items.ToList();
            var now = _time.GetUtcNow();
            if (await change(db, items, now) is { } error) return error;
            SetViewers(db, row, items, by, now);
            db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = by, Area = ViewerArea, Key = username, OldValue = null, NewValue = what });
            await db.SaveChangesAsync(ct);
            ForgetStamp();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<(SettingEntity? Row, LocalViewers Viewers)> ViewersAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == ViewersKey, ct);
        return (row, Json.TryRead<LocalViewers>(row?.ValueJson) ?? new());
    }

    private static async Task<bool> IsViewerNameAsync(TopFeedDbContext db, string username, CancellationToken ct) =>
        (await ViewersAsync(db, ct)).Viewers.Items.Any(v => SameName(v.Username, username));

    private static void SetViewers(TopFeedDbContext db, SettingEntity? row, IEnumerable<LocalViewerState> items, string by, DateTimeOffset now)
    {
        if (row is null) db.Settings.Add(row = new SettingEntity { Key = ViewersKey });
        row.ValueJson = Json.Write(new LocalViewers { Items = items.ToList() });
        row.UpdatedAt = now;
        row.UpdatedBy = by;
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

    private async Task<(LocalAdminState? Admin, IReadOnlyList<LocalViewerState> Viewers)> ReadAccountsAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var stored = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey || s.Key == ViewersKey).ToDictionaryAsync(s => s.Key, s => s.ValueJson, ct);
        return (Json.TryRead<LocalAdminState>(stored.GetValueOrDefault(SettingKey)), Json.TryRead<LocalViewers>(stored.GetValueOrDefault(ViewersKey))?.Items ?? []);
    }

    private async Task AuditAsync(string user, string text, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = _time.GetUtcNow(), User = user, Area = "local_admin", Key = "account", OldValue = null, NewValue = text });
        await db.SaveChangesAsync(ct);
    }
}
