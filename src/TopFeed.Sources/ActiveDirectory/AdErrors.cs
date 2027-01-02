using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using TopFeed.Sources.Common;
using Novell.Directory.Ldap;

namespace TopFeed.Sources.ActiveDirectory;

public enum LdapSecurity { Ldaps, StartTls, None }

/// <summary>Where and how to connect, from the integration settings.</summary>
public sealed record AdTarget(string Host, int Port, LdapSecurity Security)
{
    public static AdTarget From(IntegrationConfig config)
    {
        var security = (config.Setting("security") ?? "").Trim().ToLowerInvariant() switch
        {
            "starttls" => LdapSecurity.StartTls,
            "none" or "plain" or "ldap" => LdapSecurity.None,
            _ => LdapSecurity.Ldaps,
        };
        return new AdTarget(config.RequiredSetting("server").Trim(), config.Int("port", security == LdapSecurity.Ldaps ? 636 : 389), security);
    }
}

public enum AdStage { Connect, StartTls, Bind, Search }

/// <summary>An LDAP step failed; carries the step so the message can name the cause.</summary>
public sealed class AdStepException(AdStage stage, Exception inner) : Exception($"AD {stage} failed", inner)
{
    public AdStage Stage { get; } = stage;
}

internal static class AdStep
{
    /// <summary>
    /// Runs one LDAP step. A cancellation that did not come from <paramref name="outer"/> (the caller's token) is a time
    /// limit of the step and is reported as an AD failure of that step, not as a cancelled run.
    /// </summary>
    public static async Task<T> RunAsync<T>(AdStage stage, Func<Task<T>> step, CancellationToken outer = default)
    {
        try { return await step().ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!outer.IsCancellationRequested)
        {
            throw new AdStepException(stage, new TimeoutException($"The {stage} step took too long.", ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not AdStepException)
        {
            throw new AdStepException(stage, ex);
        }
    }
}

/// <summary>
/// Wraps the certificate check and keeps what was wrong with a rejected certificate. The TLS layer only reports
/// "rejected by the validation callback", which says nothing about the cause.
/// </summary>
public sealed class TlsProbe
{
    public bool Rejected { get; private set; }
    public SslPolicyErrors Errors { get; private set; }
    public IReadOnlyList<X509ChainStatusFlags> ChainStatus { get; private set; } = [];
    public string? Issuer { get; private set; }
    public IReadOnlyList<string> Names { get; private set; } = [];
    public DateTime? NotBefore { get; private set; }
    public DateTime? NotAfter { get; private set; }

    public System.Net.Security.RemoteCertificateValidationCallback Wrap(System.Net.Security.RemoteCertificateValidationCallback? inner) => (sender, cert, chain, errors) =>
    {
        var ok = inner?.Invoke(sender, cert, chain, errors) ?? errors == SslPolicyErrors.None;
        if (!ok) Record(cert, chain, errors);
        return ok;
    };

    internal void Record(X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        Rejected = true;
        Errors = errors;
        ChainStatus = chain?.ChainStatus.Select(s => s.Status).Where(s => s != X509ChainStatusFlags.NoError).Distinct().ToList() ?? [];
        if (cert is null) return;
        using var c = new X509Certificate2(cert);
        Issuer = c.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        NotBefore = c.NotBefore;
        NotAfter = c.NotAfter;
        var names = c.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()).ToList();
        if (names.Count == 0 && c.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } cn) names.Add(cn);
        Names = names;
    }
}

/// <summary>Turns LDAP, TLS and socket failures into one sentence an administrator can act on. Never contains secrets.</summary>
public static partial class AdErrors
{
    public static string Describe(AdStepException ex, TlsProbe tls, AdTarget t, string? baseDn)
    {
        var where = $"{t.Host}:{t.Port}";
        if (tls.Rejected) return Certificate(tls, t.Host);

        var chain = Flatten(ex.InnerException).ToList();
        if (ex.InnerException is TimeoutException)
            return ex.Stage == AdStage.Search
                ? $"Reading from {where} took longer than allowed (the computer list is limited by the setting searchTimeoutMinutes). Narrow the base DN or the filter, or raise the limit."
                : $"No answer from {where} in time ({ex.Stage}). A firewall may drop the connection, or the address or port is wrong.";
        if (chain.OfType<SocketException>().FirstOrDefault() is { } se)
        {
            return se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => $"The name \"{t.Host}\" cannot be resolved. Check the server name and the DNS server of the TopFeed host.",
                SocketError.ConnectionRefused => $"{t.Host} refuses connections on port {t.Port}. Nothing listens on that port, or a firewall rejects the connection.",
                SocketError.TimedOut => $"No answer from {where}. A firewall may drop the connection, or the address is wrong.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => $"{t.Host} cannot be reached from the TopFeed host (no route).",
                SocketError.ConnectionReset => ResetMessage(t),
                _ => $"Cannot connect to {where} ({se.SocketErrorCode}).",
            };
        }

        var ldap = chain.OfType<LdapException>().FirstOrDefault();
        var tlsFailure = chain.Any(e => e is AuthenticationException or IOException);
        if (ex.Stage == AdStage.StartTls && (tlsFailure || ldap is not null))
            return $"StartTLS with {where} failed. The domain controller may have no certificate for TLS, or does not offer StartTLS on this port. Use LDAPS on port 636, or check the certificate of the domain controller.";
        if (ex.Stage == AdStage.Connect && (tlsFailure || ldap?.ResultCode == LdapException.ConnectError) && t.Security == LdapSecurity.Ldaps)
            return t.Port == 389
                ? "Port 389 is plain LDAP and does not speak LDAPS. Use port 636 with LDAPS, or choose StartTLS or no encryption for port 389."
                : $"The TLS handshake with {where} failed. The domain controller may have no certificate for LDAPS, or another service listens on port {t.Port}.";

        if (ldap is not null) return Ldap(ldap, t, baseDn);
        if (tlsFailure) return $"The connection to {where} broke off: {ex.InnerException?.Message}";
        return SafeError.Describe(ex.InnerException ?? ex);
    }

    private static string ResetMessage(AdTarget t) => t.Security == LdapSecurity.Ldaps && t.Port == 389
        ? "Port 389 is plain LDAP and does not speak LDAPS. Use port 636 with LDAPS, or choose StartTLS or no encryption for port 389."
        : $"{t.Host} closed the connection on port {t.Port}.";

    internal static string Certificate(TlsProbe tls, string host)
    {
        if (tls.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            return $"{host} sent no certificate.";
        var parts = new List<string>();
        if (tls.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            var names = tls.Names.Count == 0 ? "other names" : string.Join(", ", tls.Names.Take(5));
            parts.Add($"The certificate of the domain controller is issued to {names}, not to \"{host}\". Enter the server name as it appears in the certificate (an IP address or a short name does not work).");
        }
        if (tls.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            var s = tls.ChainStatus;
            var day = CultureInfo.InvariantCulture;
            if (s.Contains(X509ChainStatusFlags.NotTimeValid))
                parts.Add(tls.NotAfter is { } na && na < DateTime.Now
                    ? $"The certificate of the domain controller expired on {na.ToString("dd.MM.yyyy", day)}."
                    : $"The certificate of the domain controller is not valid yet (from {tls.NotBefore?.ToString("dd.MM.yyyy", day)}).");
            if (s.Contains(X509ChainStatusFlags.UntrustedRoot) || s.Contains(X509ChainStatusFlags.PartialChain) || s.Count == 0)
                parts.Add($"The certificate was issued by \"{tls.Issuer ?? "an unknown authority"}\", which TopFeed does not trust. Upload the root certificate of that authority, and any intermediate one, under Certificates > Trusted certificate authorities.");
            var other = s.Where(x => x is not (X509ChainStatusFlags.NotTimeValid or X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain)).ToList();
            if (other.Count > 0) parts.Add($"The certificate chain is not valid ({string.Join(", ", other)}).");
        }
        return parts.Count > 0 ? string.Join(" ", parts) : "The certificate of the domain controller was rejected.";
    }

    internal static string Ldap(LdapException l, AdTarget t, string? baseDn)
    {
        var diag = l.LdapErrorMessage?.Trim();
        return l.ResultCode switch
        {
            LdapException.InvalidCredentials => Credentials(diag),
            LdapException.StrongAuthRequired or LdapException.ConfidentialityRequired =>
                "The domain controller only accepts encrypted sign-ins (LDAP signing or channel binding is required). Choose LDAPS or StartTLS.",
            LdapException.NoSuchObject => $"The search base \"{baseDn}\" does not exist. Check its spelling, for example DC=corp,DC=example,DC=ch.",
            LdapException.InvalidDnSyntax => $"\"{baseDn}\" is not a valid search base. A search base looks like OU=Clients,DC=corp,DC=example,DC=ch.",
            LdapException.Referral => $"{t.Host} does not hold the search base \"{baseDn}\" and points to another server. Use a domain controller of the domain the search base belongs to.",
            LdapException.InsufficientAccessRights => "The bind account may not read the search base.",
            LdapException.ServerDown or LdapException.ConnectError => $"Cannot connect to {t.Host}:{t.Port}.",
            LdapException.LdapTimeout => $"No answer from {t.Host}:{t.Port} in time.",
            LdapException.Unavailable or LdapException.Busy => $"{t.Host} is not available at the moment (LDAP {l.ResultCode}).",
            _ => $"LDAP error {l.ResultCode} ({l.ResultCodeToString()})" + (string.IsNullOrEmpty(diag) ? "." : $": {diag}"),
        };
    }

    /// <summary>Active Directory puts the reason of a failed bind in the diagnostic message as "data 52e" and similar.</summary>
    internal static string Credentials(string? diagnostic)
    {
        var code = diagnostic is null ? null : AdDataCode().Match(diagnostic) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;
        return code switch
        {
            "525" => "The bind account does not exist. Check the bind DN or UPN.",
            "52e" => "The user name or password of the bind account is wrong.",
            "530" => "The bind account may not sign in at this time.",
            "531" => "The bind account may not sign in from this computer.",
            "532" => "The password of the bind account has expired.",
            "533" => "The bind account is disabled.",
            "568" => "The bind account is in too many groups to sign in.",
            "701" => "The bind account has expired.",
            "773" => "The bind account must change its password before it can sign in.",
            "775" => "The bind account is locked out.",
            _ => "The user name or password of the bind account is wrong.",
        };
    }

    /// <summary>
    /// Why Active Directory refused somebody whose password was right; null when the password was wrong. It gives these
    /// reasons only after a right password, so they tell a stranger nothing. A locked account is not one of them.
    /// </summary>
    internal static string? PersonRefused(string? diagnostic) => (diagnostic is null ? null : AdDataCode().Match(diagnostic) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null) switch
    {
        "530" => "Your account may not sign in at this time.",
        "531" => "Your account may not sign in from TopFeed's server. Ask your administrator.",
        "532" => "Your password has expired. Change it in Windows, then sign in here.",
        "533" => "Your account is disabled.",
        "701" => "Your account has expired.",
        "773" => "You have to change your password first. Do that in Windows, then sign in here.",
        _ => null,
    };

    private static IEnumerable<Exception> Flatten(Exception? e)
    {
        for (var depth = 0; e is not null && depth < 10; depth++, e = e.InnerException)
        {
            yield return e;
            if (e is AggregateException ag) foreach (var i in ag.InnerExceptions) yield return i;
        }
    }

    [GeneratedRegex(@"\bdata ([0-9a-fA-F]{3,4})\b")]
    private static partial Regex AdDataCode();
}
