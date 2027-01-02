using Microsoft.Extensions.Logging;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;
using TopFeed.Sources.Security;
using TopFeed.Sources.SignIn;

namespace TopFeed.Sources.ActiveDirectory;

/// <summary>How TopFeed reaches Active Directory for signing people in. Always encrypted: passwords of people go over it.</summary>
/// <param name="Servers">Domain controllers of the same domain: the next one is asked when one does not answer.</param>
/// <param name="Port">0: the standard port, 636 with LDAPS and 389 with StartTLS.</param>
public sealed record AdConnection(IReadOnlyList<string> Servers, bool StartTls, int Port, string BaseDn, string BindDn, string Password)
{
    internal IEnumerable<AdTarget> Targets => Servers.Select(s =>
        new AdTarget(s.Trim(), Port > 0 ? Port : StartTls ? 389 : 636, StartTls ? LdapSecurity.StartTls : LdapSecurity.Ldaps));
}

/// <summary>Finds people and groups in Active Directory and checks passwords there. Reads and signs in, never writes.</summary>
public sealed class AdSignIn(ILogger<AdSignIn> log, TrustedCaStore? trustedCas = null)
{
    public const int MaxHits = 50;
    private const string People = "(&(objectCategory=person)(objectClass=user)";
    /// <summary>Is in the group, also through other groups (LDAP_MATCHING_RULE_IN_CHAIN).</summary>
    private const string InChain = "1.2.840.113556.1.4.1941";
    /// <summary>Has all these bits (LDAP_MATCHING_RULE_BIT_AND).</summary>
    private const string HasBits = "1.2.840.113556.1.4.803";
    private const string SecurityGroup = "2147483648";
    private static readonly string[] PersonAttributes = ["objectSid", "sAMAccountName", "userPrincipalName", "displayName", "cn", "userAccountControl", "accountExpires", "primaryGroupID"];
    private static readonly string[] HitAttributes = ["objectSid", "sAMAccountName", "userPrincipalName", "displayName", "cn", "objectClass"];

    /// <summary>For one domain controller to take the connection; a person waits for it.</summary>
    internal TimeSpan ConnectLimit { get; init; } = TimeSpan.FromSeconds(8);
    internal TimeSpan SearchLimit { get; init; } = TimeSpan.FromSeconds(20);

    private sealed record Open(LdapConnection Connection, AdTarget Target);

    /// <summary>Users and security groups with the text in their name. At most <see cref="MaxHits"/>.</summary>
    public Task<IReadOnlyList<DirectoryHit>> SearchAsync(AdConnection ad, string text, CancellationToken ct = default) => RunAsync(ad, async (open, limit) =>
    {
        var t = AdConvert.FilterValue(text.Trim());
        // Only security groups: Active Directory does not count a distribution group as a membership that gives rights.
        var filter = $"(|{People}(|(sAMAccountName=*{t}*)(userPrincipalName=*{t}*)(displayName=*{t}*)(cn=*{t}*)))"
                     + $"(&(objectCategory=group)(groupType:{HasBits}:={SecurityGroup})(|(sAMAccountName=*{t}*)(cn=*{t}*))))";
        var hits = await FirstAsync(open.Connection, ad.BaseDn, filter, HitAttributes, MaxHits, limit).ConfigureAwait(false);
        return (IReadOnlyList<DirectoryHit>)hits.Select(Hit).OfType<DirectoryHit>().OrderBy(h => h.Kind).ThenBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    /// <summary>A person by the SID; null when there is none (any more).</summary>
    public Task<DirectoryPerson?> FindAsync(AdConnection ad, string sid, CancellationToken ct = default) => RunAsync(ad, async (open, limit) =>
        AdConvert.SidBytes(sid) is { } bytes && await OneAsync(open, ad, $"(objectSid={AdConvert.FilterValue(bytes)})", limit).ConfigureAwait(false) is { } entry
            ? await PersonAsync(open, ad, entry, limit).ConfigureAwait(false) : null, ct);

    /// <summary>A person by the name they sign in with; null when there is none.</summary>
    public Task<DirectoryPerson?> FindByLoginAsync(AdConnection ad, string login, CancellationToken ct = default) => RunAsync(ad, async (open, limit) =>
        LoginFilter(login) is { } filter && await OneAsync(open, ad, filter, limit).ConfigureAwait(false) is { } entry
            ? await PersonAsync(open, ad, entry, limit).ConfigureAwait(false) : null, ct);

    /// <summary>
    /// Checks a name and password. The password only goes to Active Directory for somebody who <paramref name="may"/> sign in:
    /// the sign-in page is no place to try passwords of the whole domain, or to lock its accounts.
    /// </summary>
    public Task<PasswordAnswer> CheckAsync(AdConnection ad, string login, string password, Func<DirectoryPerson, bool> may, CancellationToken ct = default) => RunAsync(ad, async (open, limit) =>
    {
        if (password.Length == 0 || LoginFilter(login) is not { } filter || await OneAsync(open, ad, filter, limit).ConfigureAwait(false) is not { } entry) return new PasswordAnswer(PasswordCheck.Unknown);
        var person = await PersonAsync(open, ad, entry, limit).ConfigureAwait(false);
        if (person is null) return new PasswordAnswer(PasswordCheck.Unknown);
        if (!person.Enabled || !may(person)) return new PasswordAnswer(PasswordCheck.NotAllowed, person);
        try
        {
            // On a connection of its own, which ends right away: nothing is read as this person.
            using var own = await AdSession.OpenAsync(open.Target, entry.Dn, password, new TlsProbe(), trustedCas, ConnectLimit, ct).ConfigureAwait(false);
            return new PasswordAnswer(PasswordCheck.Accepted, person);
        }
        catch (AdStepException ex) when (ex is { Stage: AdStage.Bind, InnerException: LdapException { ResultCode: LdapException.InvalidCredentials } refused })
        {
            return AdErrors.PersonRefused(refused.LdapErrorMessage) is { } reason ? new PasswordAnswer(PasswordCheck.Refused, person, reason) : new PasswordAnswer(PasswordCheck.Wrong, person);
        }
    }, ct);

    /// <summary>Signs in with the account of TopFeed and looks whether the search base has people.</summary>
    /// <returns>A sentence for the administrator.</returns>
    public async Task<string> TestAsync(AdConnection ad, CancellationToken ct = default)
    {
        var parts = new List<string>();
        // Every domain controller on its own: one that does not work would only show when the first one fails.
        foreach (var server in ad.Servers)
        {
            await RunAsync(ad with { Servers = [server] }, async (open, limit) =>
            {
                var some = await FirstAsync(open.Connection, ad.BaseDn, People + ")", ["objectSid"], 1, limit).ConfigureAwait(false);
                if (some.Count == 0) throw new DirectoryException($"Signed in to {open.Target.Host}, but there is nobody below \"{ad.BaseDn}\" that the account can see.");
                return true;
            }, ct).ConfigureAwait(false);
            parts.Add(server.Trim());
        }
        return $"Signed in to {string.Join(" and ", parts)}, and people are found below {ad.BaseDn}.";
    }

    /// <summary>"anna", "CORP\anna" or "anna@corp.example.ch" as a filter for one person; null when it cannot be a name.</summary>
    internal static string? LoginFilter(string login)
    {
        login = login.Trim();
        if (login.IndexOf('\\') is >= 0 and var at) login = login[(at + 1)..];
        if (login.Length is 0 or > 256 || login.Any(char.IsControl)) return null;
        var value = AdConvert.FilterValue(login);
        return $"{People}{(login.Contains('@') ? $"(userPrincipalName={value})" : $"(sAMAccountName={value})")})";
    }

    private async Task<T> RunAsync<T>(AdConnection ad, Func<Open, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (ad.Servers.Count == 0 || ad.BaseDn.Length == 0 || ad.BindDn.Length == 0) throw new DirectoryException("Enter the domain controller, the search base and the account first.");
        if (ad.Password.Length == 0) throw new DirectoryException("Enter the password of the account first.");
        List<string> failed = [];
        foreach (var target in ad.Targets)
        {
            var tls = new TlsProbe();
            try
            {
                using var conn = await AdSession.OpenAsync(target, ad.BindDn, ad.Password, tls, trustedCas, ConnectLimit, ct).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(SearchLimit);
                return await AdStep.RunAsync(AdStage.Search, () => work(new Open(conn, target), limit.Token), ct).ConfigureAwait(false);
            }
            catch (AdStepException ex) when (ex.InnerException is DirectoryException known) { throw known; }
            catch (AdStepException ex)
            {
                var what = ex is { Stage: AdStage.Search, InnerException: TimeoutException } ? $"{target.Host} did not answer the search in time." : AdErrors.Describe(ex, tls, target, ad.BaseDn);
                failed.Add(what);
                log.LogWarning("Sign-in with Active Directory: {Reason}", what);
                // A wrong password of the account is wrong on every domain controller, and asking them all would lock it.
                if (ex is { Stage: AdStage.Bind, InnerException: LdapException { ResultCode: LdapException.InvalidCredentials } }) break;
            }
        }
        throw new DirectoryException(string.Join(" ", failed.Distinct()));
    }

    private async Task<LdapEntry?> OneAsync(Open open, AdConnection ad, string filter, CancellationToken ct)
    {
        var found = await FirstAsync(open.Connection, ad.BaseDn, filter, PersonAttributes, 2, ct).ConfigureAwait(false);
        if (found.Count > 1) log.LogWarning("Sign-in with Active Directory: more than one account matches {Filter}, so none counts", filter);
        return found.Count == 1 ? found[0] : null;
    }

    private async Task<DirectoryPerson?> PersonAsync(Open open, AdConnection ad, LdapEntry e, CancellationToken ct)
    {
        var sid = AdConvert.Sid(Bytes(e, "objectSid"));
        // With the domain in any case: "admin" alone would look like the local administrator in the audit log.
        if (sid is null || (Text(e, "userPrincipalName") ?? (Text(e, "sAMAccountName") is { } sam ? $"{sam}@{AdConvert.Domain(e.Dn)}" : null)) is not { } login) return null;
        var enabled = !AdConvert.IsDisabled(Text(e, "userAccountControl")) && !(AdConvert.FileTime(Text(e, "accountExpires")) <= DateTimeOffset.UtcNow);
        return new DirectoryPerson(sid, login, Text(e, "displayName") ?? Text(e, "cn") ?? login, enabled, await GroupsAsync(open, ad, e, sid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The SIDs of all security groups. Active Directory works them out itself (tokenGroups), with groups in groups and the
    /// primary group. An account that may not read that gets them by asking for the groups the person is in.
    /// </summary>
    private async Task<IReadOnlySet<string>> GroupsAsync(Open open, AdConnection ad, LdapEntry person, string sid, CancellationToken ct)
    {
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var result = await open.Connection.SearchAsync(person.Dn, LdapConnection.ScopeBase, "(objectClass=*)", ["tokenGroups"], false, ct).ConfigureAwait(false);
        while (await result.HasMoreAsync(ct).ConfigureAwait(false))
            if ((await result.NextAsync(ct).ConfigureAwait(false)).GetAttributeSet().TryGetAttribute("tokenGroups", out var tokens))
                groups.UnionWith(tokens.ByteValueArray.Select(AdConvert.Sid).OfType<string>());
        if (groups.Count > 0) return groups;

        log.LogDebug("Sign-in with Active Directory: tokenGroups of {Person} cannot be read, asking for the groups instead", person.Dn);
        if (Text(person, "primaryGroupID") is { } primary && sid.LastIndexOf('-') is > 0 and var end) groups.Add($"{sid[..end]}-{primary}");
        var (entries, _) = await ActiveDirectoryAdapter.SearchPagedAsync(async constraints => await open.Connection.SearchAsync(ad.BaseDn, LdapConnection.ScopeSub,
            $"(&(objectCategory=group)(groupType:{HasBits}:={SecurityGroup})(member:{InChain}:={AdConvert.FilterValue(person.Dn)}))", ["objectSid"], false, constraints, ct).ConfigureAwait(false),
            ActiveDirectoryAdapter.PageSize, ct).ConfigureAwait(false);
        groups.UnionWith(entries.Select(g => AdConvert.Sid(Bytes(g, "objectSid"))).OfType<string>());
        return groups;
    }

    /// <summary>The first entries of a search: one page, and no more are asked for. References to other partitions are skipped.</summary>
    private static async Task<List<LdapEntry>> FirstAsync(LdapConnection conn, string baseDn, string filter, string[] attributes, int count, CancellationToken ct)
    {
        var constraints = new LdapSearchConstraints { ReferralFollowing = false, MaxResults = 0, BatchSize = 0 };
        constraints.SetControls(new SimplePagedResultsControl(count, SimplePagedResultsControl.GetEmptyCookie));
        var result = await conn.SearchAsync(baseDn, LdapConnection.ScopeSub, filter, attributes, false, constraints, ct).ConfigureAwait(false);
        var found = new List<LdapEntry>();
        LdapReferralException? referral = null;
        while (await result.HasMoreAsync(ct).ConfigureAwait(false))
        {
            try { found.Add(await result.NextAsync(ct).ConfigureAwait(false)); }
            catch (LdapReferralException ex) { referral = ex; }
        }
        // Without an answer to the paging, the whole search was answered with "ask another server".
        if (referral is not null && found.Count == 0 && result.ResponseControls?.OfType<SimplePagedResultsControl>().Any() != true) throw referral;
        return found;
    }

    private static DirectoryHit? Hit(LdapEntry e)
    {
        if (AdConvert.Sid(Bytes(e, "objectSid")) is not { } sid || (Text(e, "displayName") ?? Text(e, "cn") ?? Text(e, "sAMAccountName")) is not { } name) return null;
        var isGroup = e.GetAttributeSet().TryGetAttribute("objectClass", out var classes) && classes.StringValueArray.Contains("group", StringComparer.OrdinalIgnoreCase);
        return isGroup
            ? new DirectoryHit(PrincipalKind.Group, sid, Text(e, "cn") ?? name, Place(e.Dn))
            : new DirectoryHit(PrincipalKind.User, sid, name, Text(e, "userPrincipalName") ?? Text(e, "sAMAccountName") ?? "");
    }

    /// <summary>"CN=IT,OU=Groups,DC=corp,DC=example" is in "corp.example/Groups".</summary>
    internal static string Place(string dn)
    {
        var parts = AdConvert.SplitDn(dn).Skip(1).ToList();
        return string.Join('/', parts.Where(p => !p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase)).Reverse().Select(p => p[(p.IndexOf('=') + 1)..]).Prepend(AdConvert.Domain(dn) ?? ""));
    }

    private static string? Text(LdapEntry e, string name) => e.GetAttributeSet().TryGetAttribute(name, out var a) && a.StringValue is { Length: > 0 } s ? s : null;
    private static byte[]? Bytes(LdapEntry e, string name) => e.GetAttributeSet().TryGetAttribute(name, out var a) ? a.ByteValue : null;
}
