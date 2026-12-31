using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace TopFeed.Web.Security;

/// <summary>
/// The Data Protection key ring: where it is stored and what encrypts it at rest. The keys in it encrypt the secrets
/// in the database (integration passwords, the private keys of the HTTPS certificate and of agent signing).
/// </summary>
public static class DataProtectionSetup
{
    /// <summary>
    /// Sets up the key ring from <c>DataProtection:*</c> and returns the warnings for the log (none when the key ring
    /// has its own folder and is encrypted). The certificate comes from a file (<c>CertificatePath</c> with
    /// <c>CertificatePassword</c> or <c>CertificatePasswordFile</c>; works in every container and with a self-signed
    /// certificate) or from the certificate store (<c>CertificateThumbprint</c>).
    /// </summary>
    /// <param name="application">What one program encrypts, another one with the same keys cannot read.</param>
    /// <param name="secretsIn">Where the encrypted values are, for the warnings.</param>
    public static IReadOnlyList<string> Configure(IDataProtectionBuilder dp, IConfiguration config, string contentRoot, string application = "TopFeed", string secretsIn = "the database")
    {
        var warnings = new List<string>();
        var configuredDir = config["DataProtection:KeyDirectory"];
        var keyDir = string.IsNullOrWhiteSpace(configuredDir) ? Path.Combine(contentRoot, ".keys") : configuredDir;
        dp.SetApplicationName(application).PersistKeysToFileSystem(new DirectoryInfo(keyDir));
        if (string.IsNullOrWhiteSpace(configuredDir))
            warnings.Add($"DataProtection:KeyDirectory is not set: the key ring is stored in {keyDir}. In a container this folder is lost when the container is replaced, "
                         + "and with it every stored password, token and private key. Point DataProtection__KeyDirectory at a volume.");

        var thumbprint = config["DataProtection:CertificateThumbprint"];
        var path = config["DataProtection:CertificatePath"];
        if (!string.IsNullOrWhiteSpace(thumbprint) && !string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Set DataProtection:CertificatePath or DataProtection:CertificateThumbprint, not both.");

        if (!string.IsNullOrWhiteSpace(path))
        {
            dp.ProtectKeysWithCertificate(LoadCertificate(path, config));
            WarnAboutPlainKeys(keyDir, warnings);
        }
        else if (!string.IsNullOrWhiteSpace(thumbprint))
        {
            dp.ProtectKeysWithCertificate(thumbprint);
            WarnAboutPlainKeys(keyDir, warnings);
        }
        else
        {
            warnings.Add($"The Data Protection key ring in {keyDir} is not encrypted: whoever can read that folder and {secretsIn} can read every stored password, "
                         + "token and private key. Set DataProtection__CertificatePath (a PFX file) or DataProtection__CertificateThumbprint, or keep the folder on protected storage.");
        }
        return warnings;
    }

    /// <summary>The certificate only encrypts keys created from now on: keys already in the folder stay readable.</summary>
    private static void WarnAboutPlainKeys(string keyDir, List<string> warnings)
    {
        try
        {
            if (!Directory.Exists(keyDir)) return;
            var plain = Directory.EnumerateFiles(keyDir, "key-*.xml").Count(f => !File.ReadAllText(f).Contains("<encryptedSecret", StringComparison.Ordinal));
            if (plain > 0)
                warnings.Add($"{plain} key file(s) in {keyDir} were written before the certificate was configured and are not encrypted. They stay in use until they "
                             + "expire (about 90 days) and keep decrypting stored secrets afterwards. Keep the folder on protected storage.");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static X509Certificate2 LoadCertificate(string path, IConfiguration config)
    {
        var password = config["DataProtection:CertificatePassword"];
        var passwordFile = config["DataProtection:CertificatePasswordFile"];
        if (!File.Exists(path))
            throw new InvalidOperationException($"DataProtection:CertificatePath: {path} cannot be read (the file does not exist or is not readable for the application user).");
        try
        {
            if (string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(passwordFile))
                password = File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, string.IsNullOrEmpty(password) ? null : password);
            if (!certificate.HasPrivateKey)
                throw new InvalidOperationException($"DataProtection:CertificatePath: {path} has no private key. A PFX (PKCS#12) file with the key is needed.");
            if (certificate.GetRSAPrivateKey() is null)
                throw new InvalidOperationException($"DataProtection:CertificatePath: {path} is not an RSA certificate. The key ring can only be encrypted with RSA.");
            return certificate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"DataProtection:CertificatePath: the certificate or its password file cannot be read ({ex.Message}).", ex);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"DataProtection:CertificatePath: {path} cannot be opened. It must be a PFX (PKCS#12) file; check DataProtection:CertificatePassword or DataProtection:CertificatePasswordFile.", ex);
        }
    }
}
