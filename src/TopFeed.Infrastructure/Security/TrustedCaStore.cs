using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Security;

/// <summary>One CA certificate an administrator uploaded (public data only).</summary>
public sealed record TrustedCa
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Pem { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Issuer { get; init; } = "";
    public string Thumbprint { get; init; } = "";
    public DateTimeOffset NotBefore { get; init; }
    public DateTimeOffset NotAfter { get; init; }
    /// <summary>Self-signed: used as trust anchor. Otherwise it only helps to build the chain.</summary>
    public bool IsRoot { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public string AddedBy { get; init; } = "";
}

public sealed record TrustedCaConfig
{
    public List<TrustedCa> Items { get; init; } = [];
}

/// <summary>
/// CA certificates trusted for outbound TLS in addition to the system store (TOPdesk, sources, LDAPS, SMTP, Entra ID
/// token requests). Needed when TopFeed runs in a container that does not see the company PKI of the host.
/// The system store is always tried first; the uploaded roots only rescue a chain the system does not trust.
/// A host name mismatch is never forgiven.
/// </summary>
public sealed class TrustedCaStore(IDbContextFactory<TopFeedDbContext> dbFactory, ILogger<TrustedCaStore>? logger = null)
{
    public const string SettingKey = "trusted_cas";
    public const int MaxCertificates = 50;
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(60);

    private readonly ILogger _log = logger ?? NullLogger<TrustedCaStore>.Instance;
    private readonly Lock _gate = new();
    private volatile Snapshot? _snapshot;
    private long _version;
    private int _refreshing;

    /// <summary>Preloads the uploaded CA snapshot asynchronously at startup so the first TLS handshake never blocks on DB I/O.</summary>
    public async Task WarmAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            Apply(await ReadAsync(db, ct));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not preload the uploaded CA certificates");
        }
    }

    private sealed record Snapshot(X509Certificate2Collection Roots, X509Certificate2Collection Intermediates, DateTimeOffset LoadedAt, string? Source = null);

    /// <summary>Server authentication (id-kp-serverAuth). The system check requires it; the fallback must too.</summary>
    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    public async Task<IReadOnlyList<TrustedCa>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await ReadAsync(db, ct)).Items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Adds every certificate found in <paramref name="content"/> (PEM with one or more certificates, or DER).</summary>
    /// <returns>The certificates that were added (already known ones are skipped).</returns>
    public async Task<IReadOnlyList<TrustedCa>> AddAsync(string? name, byte[] content, string user, CancellationToken ct = default)
    {
        var parsed = CertificateParsing.ReadCertificates(content);
        try
        {
            if (parsed.Count == 0) throw new InvalidOperationException("The file contains no certificate. Upload a PEM (.pem, .crt, .cer) or DER file.");
            if (parsed.Any(c => c.HasPrivateKey)) throw new InvalidOperationException("The file contains a private key. Upload only the public CA certificate.");

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // Row lock, as SettingsStore does: two administrators editing at once must not overwrite each other's change.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var entity = await LockedAsync(db, ct);
            var cfg = Json.TryRead<TrustedCaConfig>(entity?.ValueJson) ?? new TrustedCaConfig();
            var now = DateTimeOffset.UtcNow;
            var added = new List<TrustedCa>();
            foreach (var cert in parsed)
            {
                if (cfg.Items.Any(i => i.Thumbprint == cert.Thumbprint)) continue;
                if (cert.NotAfter.ToUniversalTime() < now.UtcDateTime)
                    throw new InvalidOperationException($"The certificate \"{Short(cert.Subject)}\" expired on {cert.NotAfter:dd.MM.yyyy}.");
                var label = string.IsNullOrWhiteSpace(name) ? Short(cert.Subject) : parsed.Count == 1 ? name.Trim() : $"{name.Trim()} ({Short(cert.Subject)})";
                var item = new TrustedCa
                {
                    Id = Guid.CreateVersion7().ToString("N"), Name = label.Length > 120 ? label[..120] : label, Pem = cert.ExportCertificatePem(),
                    Subject = cert.Subject, Issuer = cert.Issuer, Thumbprint = cert.Thumbprint, NotBefore = cert.NotBefore.ToUniversalTime(),
                    NotAfter = cert.NotAfter.ToUniversalTime(), IsRoot = cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData),
                    AddedAt = now, AddedBy = user,
                };
                cfg.Items.Add(item);
                added.Add(item);
                db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "trusted_ca", Key = item.Name, OldValue = null, NewValue = $"added: {item.Subject} (SHA-1 {item.Thumbprint}, valid until {item.NotAfter:dd.MM.yyyy})" });
            }
            if (cfg.Items.Count > MaxCertificates) throw new InvalidOperationException($"At most {MaxCertificates} CA certificates can be stored.");
            if (added.Count == 0) return added;

            if (entity is null) db.Settings.Add(entity = new SettingEntity { Key = SettingKey });
            entity.ValueJson = Json.Write(cfg);
            entity.UpdatedAt = now;
            entity.UpdatedBy = user;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            Apply(cfg);
            return added;
        }
        finally
        {
            foreach (var c in parsed) c.Dispose();
        }
    }

    public async Task RemoveAsync(string id, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await LockedAsync(db, ct);
        var cfg = Json.TryRead<TrustedCaConfig>(entity?.ValueJson) ?? new TrustedCaConfig();
        var item = cfg.Items.FirstOrDefault(i => i.Id == id);
        if (entity is null || item is null) return;
        cfg.Items.Remove(item);
        var now = DateTimeOffset.UtcNow;
        entity.ValueJson = Json.Write(cfg);
        entity.UpdatedAt = now;
        entity.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "trusted_ca", Key = item.Name, OldValue = $"{item.Subject} (SHA-1 {item.Thumbprint})", NewValue = "(removed)" });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Apply(cfg);
    }

    /// <summary>The settings row, locked until the transaction ends (null when nothing was stored yet).</summary>
    private static Task<SettingEntity?> LockedAsync(TopFeedDbContext db, CancellationToken ct) =>
        db.Settings.FromSql($"SELECT * FROM settings WHERE key = {SettingKey} FOR UPDATE").SingleOrDefaultAsync(ct);

    /// <summary>How long a pooled connection is reused. A connection made while a CA was trusted outlives its removal by at most this.</summary>
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Handler for outbound HTTPS that also accepts the uploaded CAs. By default it keeps no cookies (a shared container
    /// would mix the cookies of all integrations that use the handler) and follows no redirects (a redirect would carry
    /// custom session headers to wherever the server points).
    /// </summary>
    public SocketsHttpHandler CreateHandler(bool useCookies = false, bool allowAutoRedirect = false) => new()
    {
        UseCookies = useCookies,
        AllowAutoRedirect = allowAutoRedirect,
        PooledConnectionLifetime = ConnectionLifetime,
        SslOptions = { RemoteCertificateValidationCallback = Validate },
    };

    /// <summary>
    /// <see cref="RemoteCertificateValidationCallback"/>: accepts what the system accepts; when only the chain is
    /// untrusted, tries again with the uploaded roots.
    /// </summary>
    public bool Validate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;

        var snapshot = Current();
        if (snapshot.Roots.Count == 0 && snapshot.Intermediates.Count == 0) return false;

        var leaf = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            // A server that does not send its intermediate certificate: the uploaded intermediates complete the chain
            // to a root the system already trusts.
            if (snapshot.Intermediates.Count > 0)
            {
                using var system = new X509Chain();
                system.ChainPolicy.ExtraStore.AddRange(snapshot.Intermediates);
                if (chain is not null)
                    foreach (var element in chain.ChainElements) system.ChainPolicy.ExtraStore.Add(element.Certificate);
                system.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                system.ChainPolicy.ApplicationPolicy.Add(ServerAuthentication);
                if (system.Build(leaf)) return true;
            }
            if (snapshot.Roots.Count == 0) return false;

            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.AddRange(snapshot.Roots);
            custom.ChainPolicy.ExtraStore.AddRange(snapshot.Intermediates);
            // Intermediates the server sent.
            if (chain is not null)
                foreach (var element in chain.ChainElements) custom.ChainPolicy.ExtraStore.Add(element.Certificate);
            // Internal PKIs often publish revocation lists where a container cannot reach them.
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            // Every caller is a TLS client checking a server: a certificate issued for another purpose (client or user
            // certificate from the same PKI) must not pass.
            custom.ChainPolicy.ApplicationPolicy.Add(ServerAuthentication);
            return custom.Build(leaf);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Certificate validation with the uploaded CAs failed");
            return false;
        }
        finally
        {
            if (!ReferenceEquals(leaf, certificate)) leaf.Dispose();
        }
    }

    private Snapshot Current()
    {
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            lock (_gate)
            {
                if (_snapshot is null)
                {
                    try
                    {
                        using var db = dbFactory.CreateDbContext();
                        var json = db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefault();
                        Apply(Json.TryRead<TrustedCaConfig>(json) ?? new TrustedCaConfig());
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Could not load the uploaded CA certificates");
                        return new Snapshot([], [], DateTimeOffset.MinValue);
                    }
                }
                return _snapshot!;
            }
        }

        // Another instance may have changed the list: refresh in the background, keep answering from the cache.
        if (DateTimeOffset.UtcNow - snapshot.LoadedAt > RefreshAfter && Interlocked.Exchange(ref _refreshing, 1) == 0)
        {
            var expectedVersion = Volatile.Read(ref _version);
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var db = await dbFactory.CreateDbContextAsync();
                    Apply(await ReadAsync(db, CancellationToken.None), expectedVersion);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Refreshing the uploaded CA certificates failed");
                }
                finally
                {
                    Volatile.Write(ref _refreshing, 0);
                }
            });
        }
        return snapshot;
    }

    private void Apply(TrustedCaConfig cfg, long? onlyIfVersion = null)
    {
        lock (_gate)
        {
            // Never let a stale background refresh overwrite a newer local AddAsync/RemoveAsync mutation.
            if (onlyIfVersion is { } expected && _version != expected) return;
            // Unchanged (the usual case of the 60-second refresh): keep the loaded certificates instead of creating new ones.
            var source = string.Join("\n", cfg.Items.Select(i => i.Thumbprint + (i.IsRoot ? "R" : "I")));
            if (_snapshot is { } current && current.Source == source)
            {
                _snapshot = current with { LoadedAt = DateTimeOffset.UtcNow };
                return;
            }
            var roots = new X509Certificate2Collection();
            var intermediates = new X509Certificate2Collection();
            foreach (var item in cfg.Items)
            {
                try
                {
                    var cert = X509Certificate2.CreateFromPem(item.Pem);
                    (item.IsRoot ? roots : intermediates).Add(cert);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Stored CA certificate {Name} could not be read", item.Name);
                }
            }
            _snapshot = new Snapshot(roots, intermediates, DateTimeOffset.UtcNow, source);
            if (onlyIfVersion is null) _version++;
        }
    }

    private static async Task<TrustedCaConfig> ReadAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return Json.TryRead<TrustedCaConfig>(json) ?? new TrustedCaConfig();
    }

    /// <summary>The common name of a distinguished name, or the whole name when it has none.</summary>
    public static string Short(string distinguishedName)
    {
        foreach (var part in distinguishedName.Split(',', StringSplitOptions.TrimEntries))
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return part[3..];
        return distinguishedName;
    }
}

/// <summary>Reads certificates from uploaded files (PEM, DER or PKCS#7).</summary>
public static class CertificateParsing
{
    public const string PemCertificateHeader = "-----BEGIN CERTIFICATE-----";

    public static List<X509Certificate2> ReadCertificates(byte[] content)
    {
        var result = new List<X509Certificate2>();
        if (content.Length == 0) return result;
        // Files glued together without a line break between them ("-----END CERTIFICATE----------BEGIN ...") are common.
        var text = LooksLikeText(content) ? Text(content).Replace("----------BEGIN", "-----\n-----BEGIN", StringComparison.Ordinal) : null;
        if (text is not null && text.Contains(PemCertificateHeader, StringComparison.Ordinal))
        {
            var collection = new X509Certificate2Collection();
            try { collection.ImportFromPem(text); }
            catch (System.Security.Cryptography.CryptographicException) { return result; }
            result.AddRange(collection);
            return result;
        }
        if (text is not null && text.Contains("-----BEGIN PKCS7-----", StringComparison.Ordinal))
        {
            var start = text.IndexOf("-----BEGIN PKCS7-----", StringComparison.Ordinal) + "-----BEGIN PKCS7-----".Length;
            var end = text.IndexOf("-----END PKCS7-----", StringComparison.Ordinal);
            if (end > start)
            {
                try { content = Convert.FromBase64String(text[start..end]); }
                catch (FormatException) { return result; }
            }
        }
        try
        {
            if (X509Certificate2.GetCertContentType(content) is X509ContentType.Pkcs7)
            {
                var collection = new X509Certificate2Collection();
#pragma warning disable SYSLIB0057 // No loader API for PKCS#7 bundles; the content type was checked above.
                collection.Import(content);
#pragma warning restore SYSLIB0057
                result.AddRange(collection);
            }
            else
            {
                result.Add(X509CertificateLoader.LoadCertificate(content));
            }
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Not a certificate.
        }
        return result;
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// PEM text: no control characters but line breaks and tabs. Letters beyond ASCII are text too ("Zürich" in the
    /// header openssl writes above a certificate), as is a UTF-8 byte order mark. DER and PKCS#12 have control bytes
    /// right at the start.
    /// </summary>
    public static bool LooksLikeText(byte[] content)
    {
        var span = content.AsSpan();
        if (span.StartsWith(Utf8Bom)) span = span[Utf8Bom.Length..];
        foreach (var b in span[..Math.Min(span.Length, 512)])
            if (b is 0 or 0x7F || (b < 0x20 && b is not ((byte)'\r' or (byte)'\n' or (byte)'\t'))) return false;
        return true;
    }

    /// <summary>The content as text, without a byte order mark.</summary>
    public static string Text(byte[] content) =>
        System.Text.Encoding.UTF8.GetString(content.AsSpan().StartsWith(Utf8Bom) ? content.AsSpan(Utf8Bom.Length) : content);
}
