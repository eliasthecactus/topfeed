using System.Security.Cryptography.X509Certificates;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Security;
using TopFeed.Infrastructure.Sources.Common;
using Azure.Core;
using Azure.Identity;

namespace TopFeed.Infrastructure.Sources.Intune;

/// <summary>Creates the Entra ID credential for an Intune integration (seam for tests).</summary>
public interface IGraphCredentialFactory
{
    TokenCredential Create(IntegrationConfig config);
}

/// <summary>Certificate (path or thumbprint in the machine/user store) preferred, client secret as fallback.</summary>
public sealed class GraphCredentialFactory(TrustedCaStore? trustedCas = null) : IGraphCredentialFactory, IDisposable
{
    // Token requests go through a handler that also accepts the CA certificates uploaded in the admin UI
    // (TLS-inspecting proxies). One client for the lifetime of the process.
    private readonly HttpClient? _http = trustedCas is null ? null : new HttpClient(trustedCas.CreateHandler(useCookies: false));
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Fingerprint, TokenCredential Credential, X509Certificate2? OwnedCert)> _cache = new(StringComparer.Ordinal);

    private T Options<T>() where T : TokenCredentialOptions, new()
    {
        var options = new T();
        if (_http is not null) options.Transport = new Azure.Core.Pipeline.HttpClientTransport(_http);
        return options;
    }

    public TokenCredential Create(IntegrationConfig config)
    {
        var tenant = config.RequiredSetting("tenantId");
        var client = config.RequiredSetting("clientId");
        var path = config.Setting("certificatePath");
        var thumbprint = config.Setting("certificateThumbprint");
        var certPassword = config.Secret("certificatePassword");
        var secret = config.Secret("clientSecret");
        var key = config.IntegrationIdOrKind();
        // The certificate file's time and size count too, so a certificate renewed in place is picked up at the next run.
        var file = path is not null && File.Exists(path) ? new FileInfo(path) : null;
        var fingerprint = FingerprintOf(tenant, client, $"{path}|{file?.LastWriteTimeUtc.Ticks}|{file?.Length}", thumbprint, certPassword, secret);

        TokenCredential credential;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) && cached.Fingerprint == fingerprint)
                return cached.Credential;
            X509Certificate2? owned = null;
            if (path is not null)
            {
                if (certPassword is null)
                    credential = new ClientCertificateCredential(tenant, client, path, Options<ClientCertificateCredentialOptions>());
                else
                {
                    owned = X509CertificateLoader.LoadPkcs12FromFile(path, certPassword);
                    credential = new ClientCertificateCredential(tenant, client, owned, Options<ClientCertificateCredentialOptions>());
                }
            }
            else if (thumbprint is not null)
            {
                owned = FromStore(thumbprint);
                credential = new ClientCertificateCredential(tenant, client, owned, Options<ClientCertificateCredentialOptions>());
            }
            else if (secret is not null)
            {
                credential = new ClientSecretCredential(tenant, client, secret, Options<ClientSecretCredentialOptions>());
            }
            else
            {
                throw new InvalidOperationException($"Integration '{config.Name}': set certificatePath, certificateThumbprint or the clientSecret secret.");
            }
            _cache[key] = (fingerprint, credential, owned);
        }
        // The replaced credential's certificate is not disposed here: a sync that is running may still request a token with
        // it (for example while "Test connection" runs with edited values). It is released when it is no longer used.
        return credential;
    }

    private static string FingerprintOf(string tenant, string client, string? path, string? thumbprint, string? certPassword, string? secret)
    {
        var raw = $"{tenant}|{client}|{path}|{thumbprint}|{certPassword}|{secret}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
    }

    private static X509Certificate2 FromStore(string thumbprint)
    {
        var clean = thumbprint.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (Exception) { continue; }
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, clean, validOnly: false);
            try
            {
                if (found.Count > 0)
                {
                    var selected = found[0];
                    for (var i = 1; i < found.Count; i++) found[i].Dispose();
                    return selected;
                }
            }
            catch
            {
                foreach (var c in found) c.Dispose();
                throw;
            }
        }
        throw new InvalidOperationException("Certificate with the configured thumbprint was not found in the certificate store.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _cache.Values) entry.OwnedCert?.Dispose();
            _cache.Clear();
        }
        _http?.Dispose();
    }
}
