using Novell.Directory.Ldap;
using TopFeed.Sources.Security;

namespace TopFeed.Sources.ActiveDirectory;

/// <summary>Opens a connection to a domain controller and signs in on it.</summary>
internal static class AdSession
{
    public static async Task<LdapConnection> OpenAsync(AdTarget target, string bindDn, string password, TlsProbe tls, TrustedCaStore? trustedCas, TimeSpan limit, CancellationToken ct)
    {
        // LDAP answers a sign-in without a password with "success" and treats the caller as anonymous.
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is needed.", nameof(password));
        // The chain is validated by the platform; CA certificates uploaded in the admin UI are accepted in addition.
        // There is no trust-all option. The probe keeps the reason when a certificate is rejected.
        var options = new LdapConnectionOptions();
        if (target.Security == LdapSecurity.Ldaps) options.UseSsl();
        options.ConfigureRemoteCertificateValidationCallback(tls.Wrap(trustedCas is null ? null : trustedCas.Validate));
        var conn = new LdapConnection(options) { ConnectionTimeout = (int)Math.Min(15_000, limit.TotalMilliseconds) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await AdStep.RunAsync(AdStage.Connect, async () => { await conn.ConnectAsync(target.Host, target.Port, cts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            if (target.Security == LdapSecurity.StartTls)
                await AdStep.RunAsync(AdStage.StartTls, async () => { await conn.StartTlsAsync(cts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            await AdStep.RunAsync(AdStage.Bind, async () => { await conn.BindAsync(LdapConnection.LdapV3, bindDn, password, cts.Token).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }
}
