using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;

namespace TopFeed.Web.Security;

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

/// <summary><see cref="Refused"/>: the password is right, but the directory does not let the person in (expired, for example).
/// <see cref="Unavailable"/>: the directory did not answer.</summary>
public enum SignInResult { Success, Failed, LockedOut, Refused, Unavailable }

/// <summary>The answer to a name and password: on success either a local account or a session of a directory.</summary>
/// <param name="Message">For the person, with <see cref="SignInResult.Refused"/> and <see cref="SignInResult.Unavailable"/>.</param>
public sealed record SignInAnswer(SignInResult Result, LocalAccount? Account = null, ExternalSession? Session = null, string? Message = null);

/// <summary>
/// The accounts kept in the program itself: the built-in administrator, and the viewers an administrator adds.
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
    /// <summary>With a directory a failed sign-in takes at least this long: how long it takes must not tell which names exist.</summary>
    private static readonly TimeSpan FailureTakes = TimeSpan.FromSeconds(1);

    private readonly IStateStore _store;
    private readonly ILogger<LocalAdminService> _log;
    private readonly TimeProvider _time;
    private readonly Product _product;
    private readonly IExternalSignIn? _external;
    /// <summary>Without <see cref="_external"/>: what the configuration says.</summary>
    private readonly bool _entraInConfiguration;
    private readonly bool _setupAsked;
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

    public LocalAdminService(IStateStore store, IConfiguration config, ILogger<LocalAdminService> log, TimeProvider? time = null, Product? product = null, IExternalSignIn? external = null)
    {
        _store = store;
        _log = log;
        _time = time ?? TimeProvider.System;
        _product = product ?? Product.TopFeed;
        Enabled = IsEnabled(config);
        _external = external;
        _entraInConfiguration = !string.IsNullOrWhiteSpace(config["AzureAd:ClientId"]);
        _setupAsked = config.GetValue<bool?>("LocalAdmin:Enabled") == true || config.GetValue("LocalAdmin:Reset", false);
        SetupWindow = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("LocalAdmin:SetupWindowMinutes", 5), 1, 60));
        StartedAt = _time.GetUtcNow();
        _dummyHash = _hasher.HashPassword("", Guid.NewGuid().ToString());
    }

    /// <summary>
    /// <c>LocalAdmin:Enabled</c>, on by default, also next to Entra ID: the local administrator is the way back in when
    /// Entra ID sign-in or its roles do not work. The one place that reads the setting (start-up and this service).
    /// </summary>
    public static bool IsEnabled(IConfiguration config) => config.GetValue<bool?>("LocalAdmin:Enabled") ?? true;

    /// <summary>False when sign-in is left to Entra ID or Active Directory only (<c>LocalAdmin:Enabled=false</c>).</summary>
    public bool Enabled { get; }

    /// <summary>
    /// Whether the anonymous first-start setup page may create the account. Next to Entra ID or Active Directory only when
    /// <c>LocalAdmin:Enabled=true</c> or <c>LocalAdmin:Reset=true</c> is set explicitly: an installation that never had a
    /// local administrator must not offer the setup to the first visitor after every restart. <c>LocalAdmin:Password</c>
    /// works either way.
    /// </summary>
    public bool SetupOffered => Enabled && (_setupAsked || !(_external?.Available ?? _entraInConfiguration));

    /// <summary>Number of client addresses with failed sign-ins that are remembered right now.</summary>
    public int TrackedAddresses => _failures.Count;
    public TimeSpan SetupWindow { get; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset SetupDeadline => StartedAt + SetupWindow;
    public bool SetupWindowOpen => _time.GetUtcNow() < SetupDeadline;

    /// <summary>The window starts when the server accepts requests, not while migrations run.</summary>
    public void StartSetupWindow() => StartedAt = _time.GetUtcNow();

    /// <summary>True once the administrator exists. While it does not, the store is asked again every few seconds.</summary>
    public async ValueTask<bool> ExistsAsync(CancellationToken ct = default)
    {
        if (_exists) return true;
        var now = _time.GetUtcNow();
        var checkedAt = new DateTimeOffset(Interlocked.Read(ref _existsCheckedTicks), TimeSpan.Zero);
        if (now - checkedAt < TimeSpan.FromSeconds(3)) return false;
        Interlocked.Exchange(ref _existsCheckedTicks, now.UtcTicks);
        return _exists = Json.TryRead<LocalAdminState>(await _store.ReadAsync(SettingKey, ct)) is not null;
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
        var removed = false;
        await _store.ChangeAsync(SettingKey, json =>
        {
            removed = json is not null;
            return removed ? new StateChange(null, "system", Note("system", "removed at start (LocalAdmin:Reset)")) : null;
        }, ct);
        if (!removed) return;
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
            switch (await TryCreateAsync(username, password, "system", $"created from the configuration (user name {username})", ct))
            {
                case Creation.Exists:
                    _log.LogInformation("The local administrator already exists; LocalAdmin:Password is ignored. To set a new password start once with LocalAdmin:Reset=true.");
                    return false;
                case Creation.NameOfViewer:
                    _log.LogError("The administrator from the configuration (LocalAdmin:Username / LocalAdmin:Password) was not created: {Reason}", NameOfViewer);
                    return false;
            }
            _log.LogWarning("Local administrator {Username} created from the configuration. Change the password under Account and remove LocalAdmin:Password from the configuration.", username);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private enum Creation { Created, Exists, NameOfViewer }

    /// <summary>Stores the administrator, unless there is one: also when another instance stores it at the same moment.</summary>
    private async Task<Creation> TryCreateAsync(string username, string password, string by, string note, CancellationToken ct)
    {
        if (await _store.ReadAsync(SettingKey, ct) is null)
        {
            if ((await ViewersAsync(ct)).Any(v => SameName(v.Username, username))) return Creation.NameOfViewer;
            var now = _time.GetUtcNow();
            var state = Json.Write(new LocalAdminState { Username = username, PasswordHash = _hasher.HashPassword(username, password), CreatedAt = now, PasswordChangedAt = now });
            var created = false;
            await _store.ChangeAsync(SettingKey, json => (created = json is null) ? new StateChange(state, by, Note(by, note)) : null, ct);
            ForgetStamp();
            _exists = true;
            if (created) return Creation.Created;
        }
        _exists = true;
        return Creation.Exists;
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
            if (!SetupWindowOpen) return $"The setup time has passed. Restart {_product.Name} to get a new one.";
            var created = await TryCreateAsync(username, password, username, $"created during first-start setup from {remoteAddress ?? "unknown address"}", ct);
            if (created == Creation.Exists) return "The administrator already exists. Sign in instead.";
            if (created == Creation.NameOfViewer) return NameOfViewer;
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
        var answer = await SignInAsync(username, password, remoteAddress, ct);
        return (answer.Result, answer.Account);
    }

    /// <summary>
    /// Checks a name and password: first the local accounts, then Active Directory when it is on. The name of a local account
    /// is only checked here, so its password never leaves the program and the administrator gets in whatever the directory does.
    /// </summary>
    public async Task<SignInAnswer> SignInAsync(string username, string password, string? remoteAddress, CancellationToken ct = default)
    {
        username = username.Trim();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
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
                else if (f.Count >= MaxFailures) return new SignInAnswer(SignInResult.LockedOut);
            }

            var (admin, viewers) = Enabled ? await ReadAccountsAsync(ct) : (null, []);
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
                return new SignInAnswer(SignInResult.Success, account);
            }

            if (_external is { Directory: true } external)
            {
                if (account is null && username.Length > 0 && password.Length is > 0 and <= MaxPasswordLength)
                {
                    var answer = await external.SignInAsync(username, password, ct);
                    if (answer is { Result: SignInResult.Success, Session: { } session })
                    {
                        _failures.TryRemove(key, out _);
                        _log.LogInformation("{Username} signed in with Active Directory from {RemoteAddress} as {Role}", session.Login, remoteAddress, session.Role);
                        return answer;
                    }
                    if (answer.Result is SignInResult.Refused or SignInResult.Unavailable) return answer;
                }
                if (FailureTakes - System.Diagnostics.Stopwatch.GetElapsedTime(started) is { Ticks: > 0 } rest) await Task.Delay(rest, ct);
                now = _time.GetUtcNow();
            }

            PruneFailures(now);
            var entry = _failures.AddOrUpdate(key, _ => (1, now + LockoutTime), (_, old) => old.Until <= now ? (1, now + LockoutTime) : (old.Count + 1, now + LockoutTime));
            _log.LogWarning("Failed sign-in from {RemoteAddress} ({Count} in a row)", remoteAddress, entry.Count);
            if (entry.Count == MaxFailures) await _store.AuditAsync(Note("system", $"sign-in from {remoteAddress ?? "unknown address"} locked for {LockoutTime.TotalMinutes:0} minutes after {MaxFailures} failed attempts"), ct);
            return new SignInAnswer(entry.Count >= MaxFailures ? SignInResult.LockedOut : SignInResult.Failed);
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
            var (stored, _) = await ReadAccountsAsync(ct);
            var isAdmin = stored is not null && SameName(stored.Username, username);
            var error = "Only a local account can change its password here.";
            string? Check(string name, string hash)
            {
                if (current.Length > MaxPasswordLength || _hasher.VerifyHashedPassword(name, hash, current) == PasswordVerificationResult.Failed)
                    return "The current password is not correct.";
                return ValidatePassword(password, confirm, name) ?? (password == current ? "The new password must differ from the current one." : null);
            }
            const string changed = "password changed, other sessions ended";
            await _store.ChangeAsync(isAdmin ? SettingKey : ViewersKey, json =>
            {
                var now = _time.GetUtcNow();
                if (isAdmin)
                {
                    if (Json.TryRead<LocalAdminState>(json) is not { } admin || !SameName(admin.Username, username)) return null;
                    if ((error = Check(admin.Username, admin.PasswordHash)) is not null) return null;
                    return new StateChange(Json.Write(admin with { PasswordHash = _hasher.HashPassword(admin.Username, password), PasswordChangedAt = now }), admin.Username, Note(admin.Username, changed));
                }
                var viewers = Json.TryRead<LocalViewers>(json)?.Items ?? [];
                if (viewers.FirstOrDefault(v => SameName(v.Username, username)) is not { } viewer) return null;
                if ((error = Check(viewer.Username, viewer.PasswordHash)) is not null) return null;
                var next = viewers.Select(v => v != viewer ? v : v with { PasswordHash = _hasher.HashPassword(v.Username, password), PasswordChangedAt = now });
                return new StateChange(Json.Write(new LocalViewers { Items = next.ToList() }), viewer.Username, new AuditNote(viewer.Username, ViewerArea, viewer.Username, null, changed));
            }, ct);
            if (error is not null) return error;
            ForgetStamp();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------- viewers (managed by an administrator on the page Sign-in, in the proxy on the Account page) ----------

    private const string ViewerArea = "local_viewer";
    private const string NameOfViewer = "A viewer already has this user name. Choose another one.";

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public async Task<LocalAdminState?> AdministratorAsync(CancellationToken ct = default) => (await ReadAccountsAsync(ct)).Admin;

    public async Task<IReadOnlyList<LocalViewerState>> ViewersAsync(CancellationToken ct = default) =>
        (await ReadAccountsAsync(ct)).Viewers.OrderBy(v => v.Username, StringComparer.OrdinalIgnoreCase).ToList();

    /// <returns>Null on success, otherwise the message for the user.</returns>
    public async Task<string?> AddViewerAsync(string username, string password, string confirm, string by, CancellationToken ct = default)
    {
        username = username.Trim();
        var (admin, _) = await ReadAccountsAsync(ct);
        return await ChangeViewersAsync(username, by, "created", (items, now) =>
        {
            if ((ValidateUsername(username) ?? ValidatePassword(password, confirm, username)) is { } error) return error;
            if (items.Any(v => SameName(v.Username, username))) return NameOfViewer;
            if (admin is not null && SameName(admin.Username, username)) return "The administrator has this user name. Choose another one.";
            if (items.Count >= MaxViewers) return $"There can be at most {MaxViewers} viewers. For more people, use Active Directory or Entra ID (page Sign-in).";
            items.Add(new LocalViewerState { Username = username, PasswordHash = _hasher.HashPassword(username, password), CreatedAt = now, CreatedBy = by, PasswordChangedAt = now });
            return null;
        }, ct);
    }

    /// <summary>A new password set by an administrator (forgotten password). It ends the sessions of the viewer.</summary>
    /// <returns>Null on success, otherwise the message for the user.</returns>
    public Task<string?> SetViewerPasswordAsync(string username, string password, string confirm, string by, CancellationToken ct = default) =>
        ChangeViewersAsync(username, by, "password set by an administrator, sessions ended", (items, now) =>
        {
            var at = items.FindIndex(v => SameName(v.Username, username));
            if (at < 0) return "This viewer no longer exists.";
            if (ValidatePassword(password, confirm, items[at].Username) is { } error) return error;
            items[at] = items[at] with { PasswordHash = _hasher.HashPassword(items[at].Username, password), PasswordChangedAt = now };
            return null;
        }, ct);

    /// <returns>Null on success, otherwise the message for the user.</returns>
    public Task<string?> RemoveViewerAsync(string username, string by, CancellationToken ct = default) =>
        ChangeViewersAsync(username, by, "removed, sessions ended", (items, _) =>
            items.RemoveAll(v => SameName(v.Username, username)) == 0 ? "This viewer no longer exists." : null, ct);

    private async Task<string?> ChangeViewersAsync(string username, string by, string what, Func<List<LocalViewerState>, DateTimeOffset, string?> change, CancellationToken ct)
    {
        if (!Enabled) return "Local sign-in is switched off (LocalAdmin:Enabled=false).";
        await _gate.WaitAsync(ct);
        try
        {
            string? error = null;
            await _store.ChangeAsync(ViewersKey, json =>
            {
                var items = Json.TryRead<LocalViewers>(json)?.Items ?? [];
                if ((error = change(items, _time.GetUtcNow())) is not null) return null;
                return new StateChange(Json.Write(new LocalViewers { Items = items }), by, new AuditNote(by, ViewerArea, username, null, what));
            }, ct);
            if (error is null) ForgetStamp();
            return error;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AuditNote Note(string user, string what) => new(user, "local_admin", "account", null, what);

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

    private async Task<(LocalAdminState? Admin, IReadOnlyList<LocalViewerState> Viewers)> ReadAccountsAsync(CancellationToken ct) =>
        (Json.TryRead<LocalAdminState>(await _store.ReadAsync(SettingKey, ct)), Json.TryRead<LocalViewers>(await _store.ReadAsync(ViewersKey, ct))?.Items ?? []);
}
