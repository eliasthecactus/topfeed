using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;

namespace TopFeed.Infrastructure.Sources.ActiveDirectory;

/// <summary>
/// Active Directory computers via simple bind and paged search (full read each run, no USN delta). The connection is
/// LDAPS (default), StartTLS or, if an administrator chooses it, unencrypted LDAP. Read only: bind and search, nothing else.
/// </summary>
public sealed class ActiveDirectoryAdapter(ILogger<ActiveDirectoryAdapter> logger, TrustedCaStore? trustedCas = null) : ISourceAdapter
{
    public const string DefaultFilter = "(objectCategory=computer)";
    public const int PageSize = 1000;
    private static readonly TimeSpan TestSearchTimeout = TimeSpan.FromSeconds(30);

    public IntegrationType Type => IntegrationType.ActiveDirectory;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("server", "Domain controller", Placeholder: "dc01.corp.example.ch",
            Help: "DNS name of the domain controller. With LDAPS or StartTLS it must be a name in its certificate, not an IP address."),
        new("security", "Connection security", Required: false, Options:
        [
            new("ldaps", "LDAPS (encrypted, port 636)"),
            new("starttls", "StartTLS (encrypted, port 389)"),
            new("none", "None (port 389, password in clear text)"),
        ], Help: "Without encryption the bind password and all data cross the network in clear text. Domain controllers that require LDAP signing refuse it."),
        new("port", "Port", Required: false, Placeholder: "636 with LDAPS, 389 otherwise"),
        new("baseDn", "Search base", Placeholder: "DC=corp,DC=example,DC=ch"),
        new("filter", "LDAP filter", Required: false, Placeholder: DefaultFilter),
        new("bindDn", "Bind DN or UPN", Placeholder: "svc-topfeed@corp.example.ch"),
        new("password", "Bind password", IsSecret: true),
        new("searchTimeoutMinutes", "Search time limit (minutes)", Required: false, Placeholder: "30"),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        var target = AdTarget.From(config);
        var tls = new TlsProbe();
        if (target.Security == LdapSecurity.None)
            logger.LogWarning("AD {Integration}: unencrypted LDAP, the bind password crosses the network in clear text", config.Name);
        try
        {
            using var conn = await ConnectAsync(config, target, tls, ct).ConfigureAwait(false);
            var baseDn = config.RequiredSetting("baseDn");
            var filter = config.Setting("filter") ?? DefaultFilter;
            using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            searchCts.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(config.Int("searchTimeoutMinutes", 30), 1, 24 * 60)));
            // Paged search throws on any failed page, so a partial result is never returned as complete.
            var (entries, references) = await AdStep.RunAsync(AdStage.Search, () => SearchPagedAsync(
                async constraints => await conn.SearchAsync(baseDn, LdapConnection.ScopeSub, filter, AdMapper.Attributes, false, constraints, searchCts.Token).ConfigureAwait(false),
                PageSize, searchCts.Token), ct).ConfigureAwait(false);
            if (references > 0)
                logger.LogDebug("AD {Integration}: skipped {Count} references to other directory partitions", config.Name, references);
            var records = entries.Select(e => AdMapper.Map(integrationId, ToComputer(e))).OfType<SourceRecord>().ToList();
            logger.LogInformation("AD {Integration}: {Count} computer objects", config.Name, records.Count);
            return SourceFetchResult.Complete(records);
        }
        catch (AdStepException ex)
        {
            throw new SourceApiException("AD: " + AdErrors.Describe(ex, tls, target, config.Setting("baseDn")));
        }
    }

    /// <summary>
    /// Paged search (RFC 2696) that skips search result references. A search from the domain root makes Active Directory
    /// add references to other partitions (CN=Configuration, DC=DomainDnsZones, DC=ForestDnsZones); they hold no
    /// computers of this domain. They are never followed: following would send the bind credentials to whatever host
    /// the reference names. The size limit is off, because the library's default of 1000 would end a large search.
    /// </summary>
    internal static async Task<(List<LdapEntry> Entries, int References)> SearchPagedAsync(
        Func<LdapSearchConstraints, Task<ILdapSearchResults>> search, int pageSize, CancellationToken ct)
    {
        var entries = new List<LdapEntry>();
        var references = 0;
        var cookie = SimplePagedResultsControl.GetEmptyCookie;
        while (true)
        {
            var constraints = new LdapSearchConstraints { ReferralFollowing = false, MaxResults = 0, BatchSize = 0 };
            constraints.SetControls(new SimplePagedResultsControl(pageSize, cookie));
            var page = await search(constraints).ConfigureAwait(false);
            LdapReferralException? referral = null;
            while (await page.HasMoreAsync(ct).ConfigureAwait(false))
            {
                try { entries.Add(await page.NextAsync(ct).ConfigureAwait(false)); }
                catch (LdapReferralException ex) { references++; referral = ex; }
            }
            var paging = page.ResponseControls?.OfType<SimplePagedResultsControl>().FirstOrDefault();
            if (paging is null)
            {
                // No paging answer: the search itself was answered with a referral (the server does not hold the search
                // base), or the server does not page. Either way the result is not the full list.
                throw referral ?? new LdapException("The server did not answer the paged search with a paging control.", LdapException.UnavailableCriticalExtension, null);
            }
            if (paging.IsEmptyCookie()) return (entries, references);
            cookie = paging.Cookie;
        }
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        var tls = new TlsProbe();
        AdTarget target;
        try { target = AdTarget.From(config); }
        catch (InvalidOperationException ex) { return new ConnectionTestResult(false, "AD: " + ex.Message); }
        try
        {
            using var conn = await ConnectAsync(config, target, tls, ct).ConfigureAwait(false);
            // The search base is checked too, so a typo there shows up now and not in the first sync run.
            var baseDn = config.RequiredSetting("baseDn");
            // Its own time limit: a domain controller that accepts the bind but never answers the search must not hang the test.
            using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            searchCts.CancelAfter(TestSearchTimeout);
            await AdStep.RunAsync(AdStage.Search, async () =>
            {
                var result = await conn.SearchAsync(baseDn, LdapConnection.ScopeBase, "(objectClass=*)", ["1.1"], false, searchCts.Token).ConfigureAwait(false);
                while (await result.HasMoreAsync(searchCts.Token).ConfigureAwait(false)) await result.NextAsync(searchCts.Token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            var how = target.Security switch
            {
                LdapSecurity.StartTls => "over StartTLS",
                LdapSecurity.None => "without encryption. The password crosses the network in clear text: use LDAPS or StartTLS where possible",
                _ => "over LDAPS",
            };
            return new ConnectionTestResult(true, $"Signed in to {target.Host}:{target.Port} {how}. The search base exists.");
        }
        catch (AdStepException ex)
        {
            return new ConnectionTestResult(false, "AD: " + AdErrors.Describe(ex, tls, target, config.Setting("baseDn")));
        }
        catch (InvalidOperationException ex)
        {
            return new ConnectionTestResult(false, "AD: " + ex.Message);
        }
    }

    private async Task<LdapConnection> ConnectAsync(IntegrationConfig config, AdTarget target, TlsProbe tls, CancellationToken ct)
    {
        var bindDn = config.RequiredSetting("bindDn");
        var password = config.RequiredSecret("password");
        // The chain is validated by the platform; CA certificates uploaded in the admin UI are accepted in addition.
        // There is no trust-all option. The probe keeps the reason when a certificate is rejected.
        var options = new LdapConnectionOptions();
        if (target.Security == LdapSecurity.Ldaps) options.UseSsl();
        options.ConfigureRemoteCertificateValidationCallback(tls.Wrap(trustedCas is null ? null : trustedCas.Validate));
        var conn = new LdapConnection(options) { ConnectionTimeout = 15_000 };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await AdStep.RunAsync(AdStage.Connect, async () => { await conn.ConnectAsync(target.Host, target.Port, connectCts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            if (target.Security == LdapSecurity.StartTls)
                await AdStep.RunAsync(AdStage.StartTls, async () => { await conn.StartTlsAsync(connectCts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            await AdStep.RunAsync(AdStage.Bind, async () => { await conn.BindAsync(LdapConnection.LdapV3, bindDn, password, connectCts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static AdComputer ToComputer(LdapEntry e)
    {
        var attrs = e.GetAttributeSet();
        string? S(string name) => attrs.TryGetAttribute(name, out var a) ? a.StringValue : null;
        byte[]? B(string name) => attrs.TryGetAttribute(name, out var a) ? a.ByteValue : null;
        return new AdComputer(e.Dn, B("objectGUID"), S("cn"), S("dNSHostName"), S("operatingSystem"), S("operatingSystemVersion"),
            S("lastLogonTimestamp"), S("pwdLastSet"), S("userAccountControl"), S("whenChanged"), S("description"));
    }
}
