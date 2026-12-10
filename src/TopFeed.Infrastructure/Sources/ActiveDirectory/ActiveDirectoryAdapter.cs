using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources.Common;
using Microsoft.Extensions.Logging;
using Novell.Directory.Ldap;

namespace TopFeed.Infrastructure.Sources.ActiveDirectory;

/// <summary>Active Directory computers via LDAPS simple bind and paged search (full read each run, no USN delta).</summary>
public sealed class ActiveDirectoryAdapter(ILogger<ActiveDirectoryAdapter> logger, TrustedCaStore? trustedCas = null) : ISourceAdapter
{
    public const string DefaultFilter = "(objectCategory=computer)";
    public const int PageSize = 1000;

    public IntegrationType Type => IntegrationType.ActiveDirectory;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("server", "Domain controller (LDAPS)", Placeholder: "dc01.corp.example.ch"),
        new("port", "Port", Required: false, Placeholder: "636"),
        new("baseDn", "Search base", Placeholder: "DC=corp,DC=example,DC=ch"),
        new("filter", "LDAP filter", Required: false, Placeholder: DefaultFilter),
        new("bindDn", "Bind DN or UPN", Placeholder: "svc-topfeed@corp.example.ch"),
        new("password", "Bind password", IsSecret: true),
    ];

    public async Task<SourceFetchResult> FetchAsync(IntegrationConfig config, CancellationToken ct)
    {
        var integrationId = config.IntegrationIdOrKind();
        using var conn = await ConnectAsync(config, ct).ConfigureAwait(false);
        var options = new SearchOptions(config.RequiredSetting("baseDn"), LdapConnection.ScopeSub, config.Setting("filter") ?? DefaultFilter, AdMapper.Attributes);
        // Paged search throws on any failed page, so a partial result is never returned as complete.
        var entries = await conn.SearchUsingSimplePagingAsync(options, PageSize, ct).ConfigureAwait(false);
        var records = entries.Select(e => AdMapper.Map(integrationId, ToComputer(e))).OfType<SourceRecord>().ToList();
        logger.LogInformation("AD {Integration}: {Count} computer objects", config.Name, records.Count);
        return SourceFetchResult.Complete(records);
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        try
        {
            using var conn = await ConnectAsync(config, ct).ConfigureAwait(false);
            return new ConnectionTestResult(true, "LDAPS bind successful.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, "AD: " + SafeError.Describe(ex));
        }
    }

    private async Task<LdapConnection> ConnectAsync(IntegrationConfig config, CancellationToken ct)
    {
        // The chain is validated by the platform; CA certificates uploaded in the admin UI are accepted in addition.
        // There is no trust-all option.
        var options = new LdapConnectionOptions().UseSsl();
        if (trustedCas is not null) options.ConfigureRemoteCertificateValidationCallback(trustedCas.Validate);
        var conn = new LdapConnection(options);
        try
        {
            await conn.ConnectAsync(config.RequiredSetting("server"), config.Int("port", 636), ct).ConfigureAwait(false);
            await conn.BindAsync(LdapConnection.LdapV3, config.RequiredSetting("bindDn"), config.RequiredSecret("password"), ct).ConfigureAwait(false);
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
            S("lastLogonTimestamp"), S("pwdLastSet"), S("userAccountControl"), S("whenChanged"));
    }
}
