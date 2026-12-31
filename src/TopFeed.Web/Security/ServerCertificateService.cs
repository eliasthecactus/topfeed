using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using TopFeed.Sources.Security;

namespace TopFeed.Web.Security;

/// <summary>Stored state of the HTTPS certificate. Private keys are protected with Data Protection.</summary>
public sealed record ServerCertificateState
{
    /// <summary>PKCS#12 (leaf with key plus chain), base64, protected.</summary>
    public string? PfxProtected { get; init; }
    public string Source { get; init; } = ServerCertificateService.SelfSigned;
    /// <summary>
    /// PKCS#8 key of the self-signed certificate, base64, protected. Every self-signed certificate is made with it, also after
    /// an uploaded one: who trusts the key (an integration proxy) goes on trusting the server when the certificate is renewed.
    /// </summary>
    public string? SelfSignedKeyProtected { get; init; }
    public DateTimeOffset? InstalledAt { get; init; }
    public string? InstalledBy { get; init; }
    /// <summary>Extra names for the self-signed certificate (kept for renewals).</summary>
    public List<string> Hostnames { get; init; } = [];
    public PendingCsr? Csr { get; init; }
    /// <summary>Readable without the key (used by the expiry alert).</summary>
    public string? Subject { get; init; }
    public string? Fingerprint { get; init; }
    public DateTimeOffset? NotAfter { get; init; }
}

public sealed record PendingCsr
{
    /// <summary>PKCS#8 private key, base64, protected.</summary>
    public string KeyProtected { get; init; } = "";
    public string Pem { get; init; } = "";
    public string Subject { get; init; } = "";
    public List<string> Names { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public string CreatedBy { get; init; } = "";
}

public sealed record CsrRequest(string CommonName, IReadOnlyList<string> AlternativeNames, string? Organization, string? OrganizationalUnit,
    string? Locality, string? State, string? Country, int KeySize = 2048);

public sealed record ServerCertificateInfo(string Subject, string Issuer, IReadOnlyList<string> Names, DateTimeOffset NotBefore, DateTimeOffset NotAfter,
    string Sha256, string Source, int ChainLength, DateTimeOffset? InstalledAt, string? InstalledBy)
{
    public bool IsSelfSigned => Source == ServerCertificateService.SelfSigned;
    public int DaysLeft => (int)Math.Floor((NotAfter - DateTimeOffset.UtcNow).TotalDays);
}

/// <summary>
/// The certificate Kestrel presents (built-in HTTPS). Starts with a self-signed certificate that is renewed before
/// it expires, with the same key; an administrator can replace it with an uploaded certificate or with one issued for a CSR
/// created here. Changes apply to new connections at once, without a restart.
/// </summary>
public sealed class ServerCertificateService(IStateStore store, SecretProtector protector, IConfiguration config,
    IHostEnvironment environment, ILogger<ServerCertificateService> log)
{
    public const string SettingKey = "server_certificate";
    public const string SelfSigned = "self-signed";
    public const string Uploaded = "uploaded";
    public static readonly TimeSpan SelfSignedLifetime = TimeSpan.FromDays(397);
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Loaded? _current;

    private sealed record Loaded(SslStreamCertificateContext Context, X509Certificate2 Leaf, ServerCertificateInfo Info, string StoredValue);

    /// <summary>True when Kestrel serves HTTPS itself (<c>Tls:Enabled</c>; default on outside Development).</summary>
    public bool Enabled { get; } = IsEnabled(config, environment);

    public static bool IsEnabled(IConfiguration config, IHostEnvironment env) => config.GetValue<bool?>("Tls:Enabled") ?? !env.IsDevelopment();

    /// <summary>Used by Kestrel for every TLS handshake.</summary>
    public SslStreamCertificateContext Context =>
        _current?.Context ?? throw new InvalidOperationException("The server certificate is not loaded yet.");

    public ServerCertificateInfo? Info => _current?.Info;

    public async Task<PendingCsr?> PendingCsrAsync(CancellationToken ct = default) => Parse(await store.ReadAsync(SettingKey, ct)).Csr;

    /// <summary>Loads the stored certificate; creates or renews the self-signed one when needed.</summary>
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = Parse(await store.ReadAsync(SettingKey, ct));

            Loaded? loaded = null;
            var uploadedUnreadable = false;
            if (state.PfxProtected is not null)
            {
                // Unchanged since the last check (the common case).
                if (_current is { } cur && cur.StoredValue == state.PfxProtected) loaded = cur;
                else
                {
                    try { loaded = Load(state); }
                    catch (Exception ex)
                    {
                        if (state.Source == Uploaded)
                        {
                            uploadedUnreadable = true;
                            log.LogCritical(ex, "The uploaded server certificate cannot be decrypted (Data Protection key ring missing or changed?). Serving a temporary in-memory self-signed certificate without overwriting the stored certificate.");
                        }
                        else
                        {
                            log.LogError(ex, "The stored server certificate cannot be read; a new self-signed certificate is created");
                        }
                    }
                }
            }

            var now = DateTimeOffset.UtcNow;
            if (uploadedUnreadable)
            {
                // Keep the stored uploaded certificate intact so restoring the key ring recovers it.
                if (_current is null)
                {
                    _current = Load(WithSelfSigned(state, state.Hostnames, now, "system (temporary fallback)"));
                }
                return;
            }
            var renew = loaded is null || (loaded.Info.IsSelfSigned && loaded.Info.NotAfter - now < RenewBefore);
            if (!renew)
            {
                if (!ReferenceEquals(loaded, _current))
                {
                    _current = loaded;
                    log.LogInformation("Server certificate loaded: {Subject}, valid until {NotAfter:dd.MM.yyyy} ({Source})", loaded!.Info.Subject, loaded.Info.NotAfter, loaded.Info.Source);
                }
                // Installations from before the end date and the key were stored next to the certificate.
                var keyMissing = loaded!.Info.IsSelfSigned && state.SelfSignedKeyProtected is null;
                if (state.NotAfter != loaded.Info.NotAfter || state.Fingerprint != loaded.Info.Sha256 || keyMissing)
                    await store.ChangeAsync(SettingKey, json =>
                    {
                        var current = Parse(json);
                        if (current.PfxProtected != state.PfxProtected) return null;
                        if (current.SelfSignedKeyProtected is null && loaded.Info.IsSelfSigned && SelfSignedKey(current) is { } key)
                            using (key) current = current with { SelfSignedKeyProtected = Protect(key.ExportPkcs8PrivateKey()) };
                        return new StateChange(Json.Write(Describe(current, loaded)), null);
                    }, ct);
                if (loaded.Info.NotAfter < now)
                    log.LogError("The uploaded server certificate expired on {NotAfter:dd.MM.yyyy}. Upload a new one or switch back to a self-signed certificate.", loaded.Info.NotAfter);
                else if (loaded.Info.NotAfter - now < RenewBefore)
                    log.LogWarning("The uploaded server certificate expires on {NotAfter:dd.MM.yyyy}", loaded.Info.NotAfter);
                return;
            }

            var reason = loaded is null ? "created" : "renewed (the previous one was about to expire)";
            Loaded? created = null;
            var byOther = false;
            await store.ChangeAsync(SettingKey, json =>
            {
                var current = Parse(json);
                // Two instances checked at the same moment and the other one stored its certificate first. Use that one,
                // so all instances present the same certificate.
                byOther = current.PfxProtected != state.PfxProtected;
                var next = byOther ? current : WithSelfSigned(current, current.Hostnames, now, "system");
                created = Load(next);
                return byOther ? null : new StateChange(Json.Write(Describe(next, created)), "system", Note("system", $"self-signed certificate {reason}"));
            }, ct);
            _current = created!;
            if (byOther)
            {
                log.LogInformation("Server certificate created by another instance at the same time: {Subject}, valid until {NotAfter:dd.MM.yyyy}", _current.Info.Subject, _current.Info.NotAfter);
                return;
            }
            log.LogWarning("Self-signed server certificate {Reason}: SHA-256 {Fingerprint}, valid until {NotAfter:dd.MM.yyyy}", reason, _current.Info.Sha256, _current.Info.NotAfter);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replaces the certificate with a new self-signed one for the given extra names.</summary>
    /// <param name="newKey">Also a new key, for example because the old one may have got out. Whoever trusts the key must trust the new one.</param>
    public Task UseSelfSignedAsync(IReadOnlyList<string> hostnames, string user, bool newKey = false, CancellationToken ct = default) => ChangeAsync(state =>
    {
        var names = CleanNames(hostnames);
        return (WithSelfSigned(state with { Hostnames = names }, names, DateTimeOffset.UtcNow, user, newKey),
            newKey ? "new self-signed certificate with a new key" : "new self-signed certificate");
    }, user, ct);

    /// <summary>Creates a key and a certificate signing request. The key stays here until the signed certificate is uploaded.</summary>
    public async Task<string> CreateCsrAsync(CsrRequest request, string user, CancellationToken ct = default)
    {
        var cn = request.CommonName.Trim();
        if (cn.Length is 0 or > 64) throw new InvalidOperationException("Enter the host name (common name), at most 64 characters.");
        if (request.Country is { Length: > 0 } c && (c.Trim().Length != 2 || !c.Trim().All(char.IsAsciiLetter)))
            throw new InvalidOperationException("Country must be the two-letter code, for example CH.");
        if (request.KeySize is not (2048 or 3072 or 4096)) throw new InvalidOperationException("Key size must be 2048, 3072 or 4096.");

        var dn = new X500DistinguishedNameBuilder();
        dn.AddCommonName(cn);
        if (Clean(request.OrganizationalUnit) is { } ou) dn.AddOrganizationalUnitName(ou);
        if (Clean(request.Organization) is { } o) dn.AddOrganizationName(o);
        if (Clean(request.Locality) is { } l) dn.AddLocalityName(l);
        if (Clean(request.State) is { } st) dn.AddStateOrProvinceName(st);
        if (Clean(request.Country) is { } co) dn.AddCountryOrRegion(co.ToUpperInvariant());

        var names = CleanNames([cn, .. request.AlternativeNames]);
        using var rsa = RSA.Create(request.KeySize);
        var req = new CertificateRequest(dn.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(SubjectAlternativeNames(names));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var pem = req.CreateSigningRequestPem();
        var csr = new PendingCsr
        {
            KeyProtected = protector.Protect(Convert.ToBase64String(rsa.ExportPkcs8PrivateKey())), Pem = pem, Subject = dn.Build().Name, Names = names,
            CreatedAt = DateTimeOffset.UtcNow, CreatedBy = user,
        };
        await ChangeAsync(state => (state with { Csr = csr }, $"certificate signing request created for {string.Join(", ", names)}"), user, ct, reload: false);
        return pem;
    }

    public Task DiscardCsrAsync(string user, CancellationToken ct = default) =>
        ChangeAsync(state => (state with { Csr = null }, "certificate signing request discarded"), user, ct, reload: false);

    /// <summary>
    /// Installs an uploaded certificate. Accepted: PKCS#12 (.pfx/.p12) with its password; or certificates as PEM, DER
    /// or PKCS#7 together with a PEM private key (in the same file or in <paramref name="keyFile"/>); or, without any
    /// key, the certificate issued for the pending signing request.
    /// </summary>
    public Task InstallAsync(byte[] certificateFile, byte[]? keyFile, string? password, string user, CancellationToken ct = default) => ChangeAsync(state =>
    {
        byte[] pfx;
        bool usedCsr;
        X509Certificate2Collection loaded;
        try
        {
            (pfx, usedCsr) = BuildPfx(certificateFile, keyFile, password, state.Csr);
            loaded = LoadCollection(pfx);
        }
        // A file that is no certificate at all (or a damaged one) ends in the platform's own error: say what is accepted.
        catch (CryptographicException) { throw new InvalidOperationException(UnreadableCertificate); }
        try
        {
            var leaf = Leaf(loaded);
            if (leaf.NotAfter.ToUniversalTime() < DateTime.UtcNow) throw new InvalidOperationException($"The certificate expired on {leaf.NotAfter:dd.MM.yyyy}.");
            if (leaf.NotBefore.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5)) throw new InvalidOperationException($"The certificate is not valid before {leaf.NotBefore:dd.MM.yyyy}.");
            using var rsaPub = leaf.GetRSAPublicKey();
            using var ecPub = leaf.GetECDsaPublicKey();
            if (rsaPub is null && ecPub is null) throw new InvalidOperationException("Only RSA and ECDSA certificates are supported.");
            foreach (var ext in leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>())
                if (ext.EnhancedKeyUsages.Count > 0 && ext.EnhancedKeyUsages.Cast<Oid>().All(o => o.Value != "1.3.6.1.5.5.7.3.1"))
                    throw new InvalidOperationException("The certificate is not issued for server authentication.");
            var next = state with { PfxProtected = Protect(pfx), Source = Uploaded, InstalledAt = DateTimeOffset.UtcNow, InstalledBy = user, Csr = usedCsr ? null : state.Csr };
            return (next, $"certificate installed: {leaf.Subject}, SHA-256 {Sha256(leaf)}, valid until {leaf.NotAfter.ToUniversalTime():dd.MM.yyyy}");
        }
        finally
        {
            foreach (var c in loaded) c.Dispose();
        }
    }, user, ct);

    // ---- internals ----

    private async Task ChangeAsync(Func<ServerCertificateState, (ServerCertificateState Next, string Audit)> change, string user, CancellationToken ct, bool reload = true)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Loaded? loaded = null;
            await store.ChangeAsync(SettingKey, json =>
            {
                var (next, audit) = change(Parse(json));
                loaded = reload ? Load(next) : null;
                if (loaded is not null) next = Describe(next, loaded);
                return new StateChange(Json.Write(next), user, Note(user, audit));
            }, ct);
            if (loaded is not null) _current = loaded;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ServerCertificateState Parse(string? json) => Json.TryRead<ServerCertificateState>(json) ?? new ServerCertificateState();

    /// <summary>An audit entry about the certificate. It never contains key material.</summary>
    private static AuditNote Note(string user, string what) => new(user, "server_certificate", "https", null, what);

    private static ServerCertificateState Describe(ServerCertificateState state, Loaded loaded) =>
        state with { Subject = loaded.Info.Subject, Fingerprint = loaded.Info.Sha256, NotAfter = loaded.Info.NotAfter };

    private string Protect(byte[] pfx) => protector.Protect(Convert.ToBase64String(pfx));

    private Loaded Load(ServerCertificateState state)
    {
        var pfx = Convert.FromBase64String(protector.Unprotect(state.PfxProtected) ?? throw new InvalidOperationException("No certificate stored."));
        var all = LoadCollection(pfx);
        var leaf = Leaf(all);
        var chain = new X509Certificate2Collection();
        foreach (var c in all)
            if (!ReferenceEquals(c, leaf) && !c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)) chain.Add(c);
        var context = SslStreamCertificateContext.Create(leaf, chain, offline: true);
        var info = new ServerCertificateInfo(leaf.Subject, leaf.Issuer, NamesOf(leaf), leaf.NotBefore.ToUniversalTime(), leaf.NotAfter.ToUniversalTime(),
            Sha256(leaf), state.Source, chain.Count, state.InstalledAt, state.InstalledBy);
        return new Loaded(context, leaf, info, state.PfxProtected!);
    }

    private static X509Certificate2Collection LoadCollection(byte[] pfx) =>
        X509CertificateLoader.LoadPkcs12Collection(pfx, null, X509KeyStorageFlags.Exportable);

    private static X509Certificate2 Leaf(X509Certificate2Collection all) =>
        all.FirstOrDefault(c => c.HasPrivateKey) ?? throw new InvalidOperationException("The certificate has no private key.");

    private const string UnreadableCertificate = "The file contains no certificate. Supported: .pfx/.p12, PEM, DER (.cer/.crt) and PKCS#7 (.p7b).";

    /// <summary>PKCS#12 or not. Bytes that are no certificate format at all make the platform throw: that is a "no".</summary>
    private static bool IsPkcs12(byte[] content)
    {
        try { return X509Certificate2.GetCertContentType(content) == X509ContentType.Pkcs12; }
        catch (CryptographicException) { return false; }
    }

    private (byte[] Pfx, bool UsedCsr) BuildPfx(byte[] certificateFile, byte[]? keyFile, string? password, PendingCsr? csr)
    {
        if (certificateFile.Length == 0) throw new InvalidOperationException("Choose a certificate file.");
        password = string.IsNullOrEmpty(password) ? null : password;

        if (!CertificateParsing.LooksLikeText(certificateFile) && IsPkcs12(certificateFile))
        {
            X509Certificate2Collection all;
            try { all = X509CertificateLoader.LoadPkcs12Collection(certificateFile, password, X509KeyStorageFlags.Exportable); }
            catch (CryptographicException) { throw new InvalidOperationException("The PKCS#12 file could not be opened. Check the password."); }
            try
            {
                Leaf(all);
                return (Export(all), false);
            }
            finally
            {
                foreach (var c in all) c.Dispose();
            }
        }

        var certs = CertificateParsing.ReadCertificates(certificateFile);
        try
        {
            if (certs.Count == 0) throw new InvalidOperationException(UnreadableCertificate);

            var keyPem = keyFile is { Length: > 0 } ? CertificateParsing.Text(keyFile)
                : CertificateParsing.LooksLikeText(certificateFile) && CertificateParsing.Text(certificateFile) is var t && t.Contains("PRIVATE KEY-----", StringComparison.Ordinal) ? t
                : null;

            AsymmetricAlgorithm key;
            var usedCsr = false;
            if (keyPem is not null) key = ReadKey(keyPem, password);
            else if (csr is not null)
            {
                var rsa = RSA.Create();
                rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(protector.Unprotect(csr.KeyProtected)!), out _);
                key = rsa;
                usedCsr = true;
            }
            else throw new InvalidOperationException("A private key is needed: upload a .pfx file, add the key file, or create a signing request here first.");

            using (key)
            {
                var publicKey = key switch
                {
                    RSA r => r.ExportSubjectPublicKeyInfo(),
                    ECDsa e => e.ExportSubjectPublicKeyInfo(),
                    _ => throw new InvalidOperationException("Only RSA and ECDSA keys are supported."),
                };
                var match = certs.FirstOrDefault(c => PublicKeyOf(c) is { } pk && pk.AsSpan().SequenceEqual(publicKey))
                    ?? throw new InvalidOperationException(usedCsr
                        ? "The certificate does not belong to the pending signing request. Upload the certificate that was issued for it, or add its key file."
                        : "The private key does not belong to the certificate.");
                using var withKey = key switch { RSA r => match.CopyWithPrivateKey(r), ECDsa e => match.CopyWithPrivateKey(e), _ => throw new InvalidOperationException() };
                var all = new X509Certificate2Collection { withKey };
                foreach (var c in certs) if (!ReferenceEquals(c, match)) all.Add(c);
                return (Export(all), usedCsr);
            }
        }
        finally
        {
            foreach (var c in certs) c.Dispose();
        }
    }

    private static byte[] Export(X509Certificate2Collection all) =>
        all.Export(X509ContentType.Pkcs12) ?? throw new InvalidOperationException("The certificate could not be stored.");

    private static byte[]? PublicKeyOf(X509Certificate2 c)
    {
        using var rsa = c.GetRSAPublicKey();
        if (rsa is not null) return rsa.ExportSubjectPublicKeyInfo();
        using var ec = c.GetECDsaPublicKey();
        return ec?.ExportSubjectPublicKeyInfo();
    }

    private static AsymmetricAlgorithm ReadKey(string pem, string? password)
    {
        var encrypted = pem.Contains("ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
        if (pem.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal))
            throw new InvalidOperationException("This old encrypted key format is not supported. Convert it with: openssl pkcs8 -topk8 -in key.pem -out key-pkcs8.pem");
        if (encrypted && password is null) throw new InvalidOperationException("The private key is encrypted. Enter its password.");
        try
        {
            if (pem.Contains("EC PRIVATE KEY-----", StringComparison.Ordinal))
            {
                var ec = ECDsa.Create();
                ec.ImportFromPem(pem);
                return ec;
            }
            var rsa = RSA.Create();
            try
            {
                if (encrypted) rsa.ImportFromEncryptedPem(pem, password);
                else rsa.ImportFromPem(pem);
                return rsa;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                rsa.Dispose();
                var ec = ECDsa.Create();
                if (encrypted) ec.ImportFromEncryptedPem(pem, password);
                else ec.ImportFromPem(pem);
                return ec;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new InvalidOperationException(encrypted ? "The private key could not be read. Check the password." : "The private key could not be read (expected PEM, RSA or ECDSA).");
        }
    }

    private ServerCertificateState WithSelfSigned(ServerCertificateState state, IReadOnlyList<string> extraNames, DateTimeOffset at, string by, bool newKey = false)
    {
        using var key = (newKey ? null : SelfSignedKey(state)) ?? RSA.Create(2048);
        return state with
        {
            PfxProtected = Protect(CreateSelfSigned(extraNames, key)), SelfSignedKeyProtected = Protect(key.ExportPkcs8PrivateKey()),
            Source = SelfSigned, InstalledAt = at, InstalledBy = by,
        };
    }

    /// <summary>The key of the self-signed certificate; null when there was none yet or it cannot be read any more.</summary>
    private RSA? SelfSignedKey(ServerCertificateState state)
    {
        try
        {
            if (protector.Unprotect(state.SelfSignedKeyProtected) is { } stored)
            {
                var key = RSA.Create();
                key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored), out _);
                return key;
            }
            // Before the key was stored on its own, it was only in the certificate.
            if (state.Source != SelfSigned || protector.Unprotect(state.PfxProtected) is not { } pfx) return null;
            return KeyIn(Convert.FromBase64String(pfx));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            log.LogWarning(ex, "The key of the self-signed certificate cannot be read; the certificate gets a new one");
            return null;
        }
    }

    /// <summary>
    /// The private key in a PFX without a password. Read from the file itself: macOS does not give out the key of a loaded
    /// certificate in a form that can be stored.
    /// </summary>
    private static RSA? KeyIn(byte[] pfx)
    {
        foreach (var safe in Pkcs12Info.Decode(pfx, out _, skipCopy: true).AuthenticatedSafe)
        {
            if (safe.ConfidentialityMode == Pkcs12ConfidentialityMode.Password) safe.Decrypt((string?)null);
            foreach (var bag in safe.GetBags())
            {
                var key = RSA.Create();
                try
                {
                    if (bag is Pkcs12ShroudedKeyBag shrouded) key.ImportEncryptedPkcs8PrivateKey((string?)null, shrouded.EncryptedPkcs8PrivateKey.Span, out _);
                    else if (bag is Pkcs12KeyBag plain) key.ImportPkcs8PrivateKey(plain.Pkcs8PrivateKey.Span, out _);
                    else { key.Dispose(); continue; }
                    return key;
                }
                catch { key.Dispose(); throw; }
            }
        }
        return null;
    }

    private byte[] CreateSelfSigned(IReadOnlyList<string> extraNames, RSA rsa)
    {
        var names = DefaultNames(extraNames);
        var req = new CertificateRequest($"CN={Escape(names[0])}, O=TopFeed self-signed", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(SubjectAlternativeNames(names));
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.Add(SelfSignedLifetime));
        return cert.Export(X509ContentType.Pkcs12);
    }

    /// <summary>Configured names first (Tls:Hostnames, Agent:PublicUrl, the given ones), then the machine name and localhost.</summary>
    private List<string> DefaultNames(IReadOnlyList<string> extra)
    {
        var names = new List<string>();
        names.AddRange(extra);
        names.AddRange((config["Tls:Hostnames"] ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (Uri.TryCreate(config["Agent:PublicUrl"], UriKind.Absolute, out var publicUrl)) names.Add(publicUrl.Host);
        names.Add(Environment.MachineName);
        names.AddRange(["localhost", "127.0.0.1", "::1"]);
        // These names come from the environment, not from a form: one that cannot go into a certificate (a machine
        // name with an underscore, a typing error in Tls:Hostnames) is left out with a warning. Refusing it here would
        // keep the server from starting at all.
        var skipped = new List<string>();
        var clean = CleanNames(names, skipped);
        if (skipped.Count > 0)
            log.LogWarning("Left out of the self-signed certificate, not valid host names or IP addresses: {Names}. Check Tls:Hostnames, Agent:PublicUrl and the machine name.", string.Join(", ", skipped));
        return clean.Count > 50 ? clean[..50] : clean;
    }

    /// <summary>Checked, trimmed names without duplicates. Invalid names throw, or go to <paramref name="skipped"/> when given.</summary>
    private static List<string> CleanNames(IEnumerable<string> names, List<string>? skipped = null)
    {
        var result = new List<string>();
        foreach (var raw in names)
        {
            var n = raw.Trim().Trim('[', ']');
            if (n.Length is 0 or > 253) continue;
            if (!IPAddress.TryParse(n, out _) && Uri.CheckHostName(n.Replace("*.", "", StringComparison.Ordinal)) != UriHostNameType.Dns)
            {
                if (skipped is null) throw new InvalidOperationException($"\"{n}\" is not a valid host name or IP address.");
                skipped.Add(n);
                continue;
            }
            if (!result.Contains(n, StringComparer.OrdinalIgnoreCase)) result.Add(n);
        }
        if (skipped is null && result.Count > 50) throw new InvalidOperationException("At most 50 names.");
        return result;
    }

    private static X509Extension SubjectAlternativeNames(IEnumerable<string> names)
    {
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in names)
        {
            if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip);
            else san.AddDnsName(n);
        }
        return san.Build();
    }

    private static IReadOnlyList<string> NamesOf(X509Certificate2 cert)
    {
        var names = new List<string>();
        foreach (var ext in cert.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            names.AddRange(ext.EnumerateDnsNames());
            names.AddRange(ext.EnumerateIPAddresses().Select(i => i.ToString()));
        }
        if (names.Count == 0) names.Add(TrustedCaStore.Short(cert.Subject));
        return names;
    }

    /// <summary>Identifies the key of a certificate: it stays the same when the certificate is renewed with its key.</summary>
    public static string KeySha256(X509Certificate2 cert) => Convert.ToHexStringLower(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));

    public static string Sha256(X509Certificate2 cert) => string.Join(':', Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)).Chunk(2).Select(p => new string(p)));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim() is { Length: <= 64 } v ? v : throw new InvalidOperationException("Subject fields can have at most 64 characters.");

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal);
}

/// <summary>Checks twice a day whether the self-signed certificate must be renewed (or another instance replaced the certificate).</summary>
public sealed class ServerCertificateRenewal(ServerCertificateService certificates, ILogger<ServerCertificateRenewal> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!certificates.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await certificates.EnsureAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError(ex, "Checking the server certificate failed"); }
        }
    }
}
