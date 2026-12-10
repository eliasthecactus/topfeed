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
public sealed class GraphCredentialFactory(TrustedCaStore? trustedCas = null) : IGraphCredentialFactory
{
    // Token requests go through a handler that also accepts the CA certificates uploaded in the admin UI
    // (TLS-inspecting proxies). One client for the lifetime of the process.
    private readonly HttpClient? _http = trustedCas is null ? null : new HttpClient(trustedCas.CreateHandler(useCookies: false));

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

        if (config.Setting("certificatePath") is { } path)
        {
            var password = config.Secret("certificatePassword");
            return password is null
                ? new ClientCertificateCredential(tenant, client, path, Options<ClientCertificateCredentialOptions>())
                : new ClientCertificateCredential(tenant, client, X509CertificateLoader.LoadPkcs12FromFile(path, password), Options<ClientCertificateCredentialOptions>());
        }
        if (config.Setting("certificateThumbprint") is { } thumbprint)
        {
            return new ClientCertificateCredential(tenant, client, FromStore(thumbprint), Options<ClientCertificateCredentialOptions>());
        }
        if (config.Secret("clientSecret") is { } secret)
        {
            return new ClientSecretCredential(tenant, client, secret, Options<ClientSecretCredentialOptions>());
        }
        throw new InvalidOperationException($"Integration '{config.Name}': set certificatePath, certificateThumbprint or the clientSecret secret.");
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
            if (found.Count > 0) return found[0];
        }
        throw new InvalidOperationException("Certificate with the configured thumbprint was not found in the certificate store.");
    }
}
