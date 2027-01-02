using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.ActiveDirectory;
using TopFeed.Sources.SignIn;

namespace TopFeed.Host.Security;

/// <summary>
/// Sign-in with Active Directory and Entra ID as the page Sign-in sets it up (<see cref="SignInConfig"/>): who may, with
/// which role, and whether that still holds for a session. The local accounts are not part of it (<see cref="LocalAdminService"/>).
/// </summary>
public sealed class SignInService(SettingsStore settings, SecretProtector protector, IConfiguration configuration, AdSignIn directory, EntraSignIn graph,
    ILogger<SignInService> log, TimeProvider? time = null) : IExternalSignIn
{
    /// <summary>How long a session goes on without the directory confirming it: when it does not answer, or is not asked (Entra ID without a client secret).</summary>
    public static readonly TimeSpan MaxUnconfirmed = TimeSpan.FromHours(12);
    /// <summary>How long an answer about a person counts: whoever leaves a group, or is disabled, is out after this time.</summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    /// <summary>Changes another instance saved are seen after this time.</summary>
    private static readonly TimeSpan ReloadAfter = TimeSpan.FromSeconds(30);
    /// <summary>Wrong passwords for one person, from all addresses together, before Active Directory is no longer asked for a while: a stranger must not lock accounts there.</summary>
    public const int MaxWrongPasswords = 4;
    private static readonly TimeSpan WrongPasswordsCount = TimeSpan.FromMinutes(15);
    private const int MaxRemembered = 5_000;

    /// <param name="Ad">Null: switched off.</param>
    /// <param name="Graph">Null: switched off, or without a client secret.</param>
    private sealed record State(SignInConfig Config, EntraSignInConfig Entra, AdConnection? Ad, EntraConnection? Graph, DateTimeOffset LoadedAt);

    /// <param name="Person">Null: gone.</param>
    private sealed record Known(DirectoryPerson? Person, DateTimeOffset At, DateTimeOffset AskAgain);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _reloading = new(1, 1);
    private readonly ConcurrentDictionary<(SignInSource, string), Known> _known = new();
    private readonly ConcurrentDictionary<(SignInSource, string), Lazy<Task<Known>>> _asking = new();
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Until)> _wrong = new(StringComparer.Ordinal);
    private volatile State _state = new(new SignInConfig(), new EntraSignInConfig(), null, null, DateTimeOffset.MinValue);

    public bool Directory => _state.Ad is not null;
    public bool Microsoft => _state.Entra.Enabled;
    public bool Available => Directory || Microsoft;

    /// <summary>The app registration that counts now: the one of the page or, as long as nobody saved one there, of the configuration.</summary>
    public EntraSignInConfig Entra => _state.Entra;

    /// <summary>Raised when <see cref="Entra"/> is another one than before.</summary>
    public event Action? EntraChanged;

    /// <summary>Entra ID as the configuration sets it up (<c>AzureAd:TenantId</c>, <c>AzureAd:ClientId</c>).</summary>
    public EntraSignInConfig EntraInConfiguration => configuration["AzureAd:ClientId"]?.Trim() is { Length: > 0 } client
        ? new EntraSignInConfig { Enabled = true, TenantId = configuration["AzureAd:TenantId"]?.Trim() ?? "", ClientId = client } : new EntraSignInConfig();

    // ---------- settings ----------

    /// <summary>Settings that cannot be read are an error: with the defaults everybody would be signed out without a word.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        bool changed;
        await _reloading.WaitAsync(ct);
        try
        {
            var config = await settings.GetOrThrowAsync<SignInConfig>(SettingKeys.SignIn, ct);
            var (before, entra) = (_state, config.EntraId ?? EntraInConfiguration);
            var ad = config.ActiveDirectory;
            _state = new State(config, entra,
                ad.Enabled ? Connection(ad, Unprotect(ad.PasswordProtected)) : null,
                entra.Enabled && Secret(config) is { } secret ? new EntraConnection(entra.TenantId, entra.ClientId, secret) : null,
                _time.GetUtcNow());
            changed = (before.Entra.Enabled, before.Entra.TenantId, before.Entra.ClientId) != (entra.Enabled, entra.TenantId, entra.ClientId);
            if (changed || before.Graph != _state.Graph || Json.Write(before.Config.ActiveDirectory) != Json.Write(ad)) _known.Clear();
        }
        finally { _reloading.Release(); }
        if (changed) EntraChanged?.Invoke();
    }

    private async Task<State> CurrentAsync(CancellationToken ct)
    {
        var state = _state;
        if (_time.GetUtcNow() - state.LoadedAt < ReloadAfter) return state;
        try { await ReloadAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "The sign-in settings cannot be read, so the ones read before still count");
            _state = state with { LoadedAt = _time.GetUtcNow() };
        }
        return _state;
    }

    private static AdConnection Connection(ActiveDirectorySignInConfig ad, string? password) => new(ad.Servers, ad.StartTls, ad.Port, ad.BaseDn.Trim(), ad.BindDn.Trim(), password ?? "");

    /// <summary>The client secret that belongs to the app registration that counts.</summary>
    private string? Secret(SignInConfig config) => config.EntraId is { } saved ? Unprotect(saved.SecretProtected)
        : configuration["AzureAd:ClientSecret"] is { Length: > 0 } secret ? secret : null;

    private string? Unprotect(string? value)
    {
        try { return protector.Unprotect(value); }
        catch (CryptographicException)
        {
            log.LogError("A password of the page Sign-in cannot be decrypted (the encryption keys changed). Enter it again there.");
            return null;
        }
    }

    /// <summary>Why the settings cannot be saved, or null. Passwords are checked when saving.</summary>
    public static string? Check(SignInConfig config)
    {
        var ad = config.ActiveDirectory;
        if (ad.Enabled)
        {
            if (ad.Servers.Count is 0 or > 5) return "Active Directory: enter one to five domain controllers.";
            if (ad.Servers.FirstOrDefault(s => CheckServer(s) is not null) is { } server) return $"Active Directory: {CheckServer(server)}";
            if (ad.Port is < 0 or > 65535) return "Active Directory: the port is a number up to 65535, or empty for the standard port.";
            if (!ad.BaseDn.Contains("DC=", StringComparison.OrdinalIgnoreCase)) return "Active Directory: enter the search base, for example DC=corp,DC=example,DC=ch.";
            if (string.IsNullOrWhiteSpace(ad.BindDn)) return "Active Directory: enter the account TopFeed looks people up with.";
        }
        if (config.EntraId is { Enabled: true } entra)
        {
            if (CheckTenant(entra.TenantId) is { } tenant) return "Entra ID: " + tenant;
            if (!Guid.TryParse(entra.ClientId, out _)) return "Entra ID: enter the application (client) ID of the app registration.";
        }
        if (config.Allowed.Count > SignInConfig.MaxAllowed) return $"The list can have at most {SignInConfig.MaxAllowed} entries. Use groups.";
        foreach (var a in config.Allowed)
            if (a.Source == SignInSource.ActiveDirectory ? AdConvert.SidBytes(a.Id) is null : !Guid.TryParse(a.Id, out _))
                return $"Who may sign in: \"{a.Name}\" has no valid ID.";
        return config.Allowed.GroupBy(a => (a.Source, a.Id.ToUpperInvariant())).FirstOrDefault(g => g.Count() > 1) is { } twice ? $"Who may sign in: \"{twice.First().Name}\" is in the list twice." : null;
    }

    public static string? CheckServer(string server) =>
        Uri.CheckHostName(server.Trim()) is UriHostNameType.Unknown ? $"\"{server.Trim()}\" is not the name of a server. Enter it without ldaps:// and without a port, for example dc1.corp.example.ch." : null;

    /// <summary>One tenant only: with "common" or "organizations" Microsoft would sign in people of every company.</summary>
    private static string? CheckTenant(string tenant) =>
        Guid.TryParse(tenant, out _) || (tenant.Contains('.') && Uri.CheckHostName(tenant) == UriHostNameType.Dns) ? null : "enter the directory (tenant) ID of your organisation.";

    /// <summary>Saves the page. A password left empty keeps the stored one.</summary>
    public async Task SaveAsync(SignInConfig config, string? adPassword, string? entraSecret, bool clearEntraSecret, string user, CancellationToken ct = default)
    {
        if (Check(config) is { } problem) throw new InvalidOperationException(problem);
        var stored = await settings.GetOrThrowAsync<SignInConfig>(SettingKeys.SignIn, ct);
        var ad = config.ActiveDirectory with { PasswordProtected = string.IsNullOrEmpty(adPassword) ? stored.ActiveDirectory.PasswordProtected : protector.Protect(adPassword) };
        if (ad.Enabled && string.IsNullOrEmpty(Unprotect(ad.PasswordProtected))) throw new InvalidOperationException("Active Directory: enter the password of the account.");
        var inConfiguration = EntraInConfiguration;
        var entra = config.EntraId;
        // As long as nobody changes it here, what the configuration says goes on to count.
        if (stored.EntraId is null && string.IsNullOrEmpty(entraSecret) && entra is not null
            && (entra.Enabled, entra.TenantId, entra.ClientId) == (inConfiguration.Enabled, inConfiguration.TenantId, inConfiguration.ClientId)) entra = null;
        if (entra is not null)
            entra = entra with
            {
                SecretProtected = !string.IsNullOrEmpty(entraSecret) ? protector.Protect(entraSecret) : clearEntraSecret ? null
                    : stored.EntraId is { } before ? before.SecretProtected : Secret(stored) is { } secret ? protector.Protect(secret) : null,
            };
        if (!LocalAdminService.IsEnabled(configuration) && !ad.Enabled && !(entra ?? inConfiguration).Enabled)
            throw new InvalidOperationException("The configuration switches the local accounts off (LocalAdmin__Enabled=false), so one of the two must stay on. Otherwise nobody could sign in.");
        await settings.SetAsync(SettingKeys.SignIn, config with { ActiveDirectory = ad, EntraId = entra }, user, ct);
        await ReloadAsync(ct);
    }

    // ---------- signing in ----------

    public async Task<SignInAnswer> SignInAsync(string username, string password, CancellationToken ct)
    {
        var state = await CurrentAsync(ct);
        if (state.Ad is null) return new SignInAnswer(SignInResult.Failed);
        PasswordAnswer answer;
        var locked = false;
        try
        {
            answer = await directory.CheckAsync(state.Ad, username, password,
                p => state.Config.RoleOf(SignInSource.ActiveDirectory, p) is not null && !(locked = TooManyWrong(p.Id)), ct);
        }
        catch (DirectoryException ex)
        {
            log.LogError("Nobody can sign in with Active Directory right now: {Reason}", ex.Message);
            return new SignInAnswer(SignInResult.Unavailable, Message: "Active Directory does not answer, so only local accounts can sign in right now. The reason is in the log of TopFeed.");
        }
        if (locked) return new SignInAnswer(SignInResult.LockedOut);
        switch (answer.Check)
        {
            case PasswordCheck.Accepted when answer.Person is { } person:
                _wrong.TryRemove(person.Id, out _);
                Remember((SignInSource.ActiveDirectory, person.Id), person);
                return new SignInAnswer(SignInResult.Success, Session: Session(state, SignInSource.ActiveDirectory, person, []));
            case PasswordCheck.Refused:
                log.LogWarning("{Person} cannot sign in with Active Directory: {Reason}", answer.Person?.Login, answer.Reason);
                return new SignInAnswer(SignInResult.Refused, Message: answer.Reason);
            case PasswordCheck.Wrong when answer.Person is { } person:
                CountWrong(person.Id);
                log.LogWarning("Wrong password for {Person} (Active Directory)", person.Login);
                break;
            case PasswordCheck.NotAllowed:
                log.LogWarning("{Person} tried to sign in with Active Directory, but {Reason}", answer.Person?.Login, answer.Person?.Enabled == false ? "the account is disabled or has expired" : "neither the account nor one of its groups is on the page Sign-in");
                break;
        }
        return new SignInAnswer(SignInResult.Failed);
    }

    /// <summary>Somebody came back from Microsoft with a valid token. Null when they have no role in TopFeed.</summary>
    public async Task<ExternalSession?> SignInWithMicrosoftAsync(ClaimsPrincipal token, CancellationToken ct)
    {
        var state = await CurrentAsync(ct);
        if (!state.Entra.Enabled || token.FindFirst("oid")?.Value is not { Length: > 0 } id) return null;
        var login = token.FindFirst("preferred_username")?.Value ?? token.FindFirst("name")?.Value ?? id;
        var person = new DirectoryPerson(id, login, token.FindFirst("name")?.Value ?? login, true, token.FindAll("groups").Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (state.Graph is { } connection)
        {
            try
            {
                if (await graph.FindAsync(connection, id, ct) is not { Enabled: true } found) return null;
                Remember((SignInSource.EntraId, id), found);
                person = found with { Login = login };
            }
            catch (DirectoryException ex) { log.LogWarning("Microsoft does not say which groups {Person} is in, so only the token counts: {Reason}", login, ex.Message); }
        }
        var session = Session(state, SignInSource.EntraId, person, token.FindAll("roles").Select(c => c.Value).Where(r => r is Roles.Admin or Roles.Viewer).ToList());
        if (session is null) log.LogWarning("{Person} signed in at Microsoft, but neither the account nor one of its groups is on the page Sign-in", login);
        else log.LogInformation("{Person} signed in with Entra ID as {Role}", login, session.Role);
        return session;
    }

    /// <summary>A session with the role the person has now, or null without one.</summary>
    private ExternalSession? Session(State state, SignInSource source, DirectoryPerson person, IReadOnlyList<string> appRoles, DateTimeOffset? since = null)
    {
        var role = state.Config.RoleOf(source, person);
        if (appRoles.Contains(Roles.Admin)) role = SignInRole.Admin;
        else if (appRoles.Contains(Roles.Viewer)) role ??= SignInRole.Viewer;
        if (role is null) return null;
        var groups = state.Config.Allowed.Where(a => a.Source == source && a.Kind == PrincipalKind.Group && person.Groups.Contains(a.Id)).Select(a => a.Id).ToList();
        return new ExternalSession(source == SignInSource.EntraId ? ExternalSession.EntraId : ExternalSession.ActiveDirectory, person.Id, person.Login,
            role == SignInRole.Admin ? Roles.Admin : Roles.Viewer, groups, appRoles, since ?? _time.GetUtcNow());
    }

    public async Task<ExternalSession?> CheckAsync(ExternalSession session, CancellationToken ct)
    {
        var state = await CurrentAsync(ct);
        var source = session.Source == ExternalSession.EntraId ? SignInSource.EntraId : SignInSource.ActiveDirectory;
        if (source == SignInSource.ActiveDirectory ? state.Ad is null : !state.Entra.Enabled) return null;
        // What the session itself knows: who it is, and the groups that counted at the sign-in.
        var (person, since) = (new DirectoryPerson(session.Id, session.Login, session.Login, true, session.Groups.ToHashSet(StringComparer.OrdinalIgnoreCase)), session.Since);
        if (source == SignInSource.ActiveDirectory || state.Graph is not null)
        {
            var known = await KnownAsync(state, source, person, since, ct);
            if (known.Person is not { Enabled: true } now) return null;
            person = now with { Login = session.Login };
            // The roles of a token are as old as the sign-in, so a session of Entra ID always ends after the same time.
            if (source == SignInSource.ActiveDirectory && known.At > since) since = known.At;
        }
        return _time.GetUtcNow() - since > MaxUnconfirmed ? null : Session(state, source, person, session.AppRoles, since);
    }

    /// <summary>The person as the directory knew them at most <see cref="AskAgainAfter"/> ago. Without an answer: as before.</summary>
    private async Task<Known> KnownAsync(State state, SignInSource source, DirectoryPerson before, DateTimeOffset since, CancellationToken ct)
    {
        var key = (source, before.Id);
        if (_known.TryGetValue(key, out var known) && _time.GetUtcNow() < known.AskAgain) return known;
        // A page asks for many things at once: all of them wait for the same answer.
        var asking = _asking.GetOrAdd(key, _ => new Lazy<Task<Known>>(() => Task.Run(async () =>
        {
            try
            {
                var person = source == SignInSource.ActiveDirectory ? await directory.FindAsync(state.Ad!, before.Id) : await graph.FindAsync(state.Graph!, before.Id);
                return Remember(key, person);
            }
            catch (Exception ex)
            {
                log.LogWarning("Whether {Person} may still sign in cannot be checked right now: {Reason}", before.Login, ex is DirectoryException ? ex.Message : ex.GetType().Name);
                return _known[key] = (known ?? new Known(before, since, default)) with { AskAgain = _time.GetUtcNow() + RetryAfter };
            }
            finally { _asking.TryRemove(key, out Lazy<Task<Known>>? _); }
        })));
        return await asking.Value.WaitAsync(ct);
    }

    private Known Remember((SignInSource, string) key, DirectoryPerson? person)
    {
        var now = _time.GetUtcNow();
        if (_known.Count >= MaxRemembered)
            foreach (var (k, v) in _known)
                if (v.AskAgain < now) _known.TryRemove(k, out _);
        return _known[key] = new Known(person, now, now + AskAgainAfter);
    }

    /// <summary>Whether somebody who is signed in would still be an administrator with other settings.</summary>
    public static bool StaysAdmin(SignInConfig draft, ExternalSession session)
    {
        if (session.Role != Roles.Admin) return true;
        var source = session.Source == ExternalSession.EntraId ? SignInSource.EntraId : SignInSource.ActiveDirectory;
        if (source == SignInSource.EntraId ? draft.EntraId is { Enabled: false } : !draft.ActiveDirectory.Enabled) return false;
        return session.AppRoles.Contains(Roles.Admin)
               || draft.RoleOf(source, new DirectoryPerson(session.Id, session.Login, session.Login, true, session.Groups.ToHashSet(StringComparer.OrdinalIgnoreCase))) == SignInRole.Admin;
    }

    private bool TooManyWrong(string id) => _wrong.TryGetValue(id, out var w) && w.Count >= MaxWrongPasswords && _time.GetUtcNow() < w.Until;

    private void CountWrong(string id)
    {
        // Only people who may sign in are counted, so this stays small.
        var now = _time.GetUtcNow();
        _wrong.AddOrUpdate(id, _ => (1, now + WrongPasswordsCount), (_, old) => old.Until <= now ? (1, now + WrongPasswordsCount) : (old.Count + 1, now + WrongPasswordsCount));
    }

    // ---------- for the page ----------

    /// <summary>People and groups to choose from, with the settings as they are on the page.</summary>
    /// <param name="password">The one typed on the page; empty: the stored one.</param>
    public async Task<IReadOnlyList<DirectoryHit>> SearchAsync(SignInConfig draft, SignInSource source, string? password, string text, CancellationToken ct = default) =>
        source == SignInSource.ActiveDirectory
            ? await directory.SearchAsync(await DraftAdAsync(draft, password, ct), text, ct)
            : await graph.SearchAsync(await DraftEntraAsync(draft, password, ct), text, ct);

    /// <summary>A person by the name they sign in with. Null when there is none.</summary>
    public async Task<DirectoryPerson?> FindAsync(SignInConfig draft, SignInSource source, string? password, string login, CancellationToken ct = default) =>
        source == SignInSource.ActiveDirectory
            ? await directory.FindByLoginAsync(await DraftAdAsync(draft, password, ct), login, ct)
            : await graph.FindAsync(await DraftEntraAsync(draft, password, ct), login, ct);

    public async Task<string> TestActiveDirectoryAsync(SignInConfig draft, string? password, CancellationToken ct = default) =>
        await directory.TestAsync(await DraftAdAsync(draft, password, ct), ct);

    public Task TestEntraSecretAsync(SignInConfig draft, string? secret, CancellationToken ct = default) =>
        DraftEntraAsync(draft, secret, ct).ContinueWith(c => graph.TestAsync(c.GetAwaiter().GetResult(), ct), ct, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    private async Task<AdConnection> DraftAdAsync(SignInConfig draft, string? password, CancellationToken ct)
    {
        if (Check(new SignInConfig { ActiveDirectory = draft.ActiveDirectory with { Enabled = true } }) is { } problem) throw new DirectoryException(problem);
        return Connection(draft.ActiveDirectory, string.IsNullOrEmpty(password) ? Unprotect((await settings.GetOrThrowAsync<SignInConfig>(SettingKeys.SignIn, ct)).ActiveDirectory.PasswordProtected) : password);
    }

    private async Task<EntraConnection> DraftEntraAsync(SignInConfig draft, string? secret, CancellationToken ct)
    {
        var entra = draft.EntraId ?? EntraInConfiguration;
        if (Check(new SignInConfig { EntraId = entra with { Enabled = true } }) is { } problem) throw new DirectoryException(problem);
        if (string.IsNullOrEmpty(secret)) secret = Secret(await settings.GetOrThrowAsync<SignInConfig>(SettingKeys.SignIn, ct));
        return new EntraConnection(entra.TenantId, entra.ClientId, string.IsNullOrEmpty(secret) ? throw new DirectoryException("Enter a client secret first: TopFeed reads the names from Microsoft Graph with it.") : secret);
    }
}
