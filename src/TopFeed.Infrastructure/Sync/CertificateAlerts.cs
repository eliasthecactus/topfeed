using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Security;

namespace TopFeed.Infrastructure.Sync;

/// <summary>The part of the stored HTTPS certificate state the alert rules need (setting <c>server_certificate</c>).</summary>
public sealed record StoredServerCertificate
{
    public string Source { get; init; } = "";
    public string? Subject { get; init; }
    public string? Fingerprint { get; init; }
    public DateTimeOffset? NotAfter { get; init; }
}

/// <summary>
/// Alerts for certificates an administrator uploaded: the HTTPS certificate and the trusted CA certificates.
/// One alert when less than <see cref="WarnBefore"/> is left and a separate one once the certificate has expired, so
/// the expiry is reported again. The self-signed HTTPS certificate is renewed automatically and never alerts.
/// </summary>
public static class CertificateAlerts
{
    public const string ServerCertificateKey = "server_certificate";
    public const string TrustedCasKey = "trusted_cas";
    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(30);

    public static IEnumerable<AlertCandidate> Evaluate(StoredServerCertificate? server, IReadOnlyList<TrustedCa> trustedCas, DateTimeOffset now)
    {
        if (server is { Source: "uploaded", NotAfter: { } serverEnd })
        {
            var id = Short(server.Fingerprint ?? server.Subject ?? "server");
            var name = server.Subject ?? "(unknown subject)";
            if (serverEnd <= now)
                yield return new AlertCandidate(AlertType.CertificateExpiry, $"cert:server:{id}:expired", "The HTTPS certificate of TopFeed has expired",
                    $"{name} expired on {serverEnd.UtcDateTime:dd.MM.yyyy}. Browsers and push agents now refuse the connection. "
                    + "Upload a new certificate under Certificates, or switch back to a self-signed one there.");
            else if (serverEnd - now < WarnBefore)
                yield return new AlertCandidate(AlertType.CertificateExpiry, $"cert:server:{id}:soon", $"The HTTPS certificate of TopFeed expires in {DaysLeft(serverEnd, now)}",
                    $"{name} is valid until {serverEnd.UtcDateTime:dd.MM.yyyy}. Upload the renewed certificate under Certificates "
                    + "(create a signing request there if the key should stay in TopFeed). After the expiry browsers and push agents refuse the connection.");
        }

        foreach (var ca in trustedCas)
        {
            var id = Short(ca.Thumbprint);
            if (ca.NotAfter <= now)
                yield return new AlertCandidate(AlertType.CertificateExpiry, $"cert:ca:{id}:expired", $"Trusted CA certificate {ca.Name} has expired",
                    $"{ca.Subject} expired on {ca.NotAfter.UtcDateTime:dd.MM.yyyy}. Connections to servers that rely on it fail. "
                    + "Upload the new CA certificate under Certificates and remove this one.");
            else if (ca.NotAfter - now < WarnBefore)
                yield return new AlertCandidate(AlertType.CertificateExpiry, $"cert:ca:{id}:soon", $"Trusted CA certificate {ca.Name} expires in {DaysLeft(ca.NotAfter, now)}",
                    $"{ca.Subject} is valid until {ca.NotAfter.UtcDateTime:dd.MM.yyyy}. Upload the new CA certificate under Certificates before that date, "
                    + "otherwise connections to servers that rely on it fail.");
        }
    }

    private static string DaysLeft(DateTimeOffset end, DateTimeOffset now) =>
        (int)Math.Floor((end - now).TotalDays) is var d && d == 1 ? "1 day" : d < 1 ? "less than a day" : $"{d} days";

    private static string Short(string value)
    {
        var clean = new string(value.Where(char.IsLetterOrDigit).ToArray());
        return clean.Length > 16 ? clean[..16] : clean;
    }
}
