using System.Text.RegularExpressions;

namespace TopFeed.Web.Agents;

/// <summary>The commands that install the push agent on a device.</summary>
public static partial class AgentCommands
{
    /// <summary>The certificate check that accepts every certificate, as the agent script defines it (topfeed-agent.ps1).</summary>
    private const string TrustAllType =
        "using System.Net.Security; using System.Security.Cryptography.X509Certificates; public static class TopFeedTrustAll { "
        + "public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) { return true; } "
        + "public static RemoteCertificateValidationCallback Callback { get { return new RemoteCertificateValidationCallback(Accept); } } }";

    /// <summary>
    /// Copy-paste one-liners for the admin UI. Without an enrollment key the device waits for approval; with one it is
    /// approved at once. The key is passed as an environment variable / argument, never in the URL.
    /// </summary>
    /// <param name="insecure">
    /// The commands accept a server certificate the device does not trust, for the download and for the agent itself.
    /// Windows PowerShell 5.1 and PowerShell 7 switch the check off in different ways, so the command has both. In 5.1 the
    /// check is a compiled callback (the same type the agent script uses): .NET may call it on a thread without a
    /// PowerShell runspace, where a script block like <c>{ $true }</c> fails and the connection is closed
    /// ("unexpected error on send").
    /// </param>
    /// <param name="allowUpdate">The device allows updates started by TopFeed (-AllowUpdate / --allow-update).</param>
    /// <param name="allowExtensions">The device runs extensions from TopFeed (-AllowExtensions / --allow-extensions).</param>
    /// <param name="collectAccess">The device collects accounts and access (-CollectAccess / --collect-access).</param>
    public static (string Windows, string Unix) OneLiners(string serverUrl, string? enrollmentKey = null, bool insecure = false,
        bool allowUpdate = false, bool allowExtensions = false, bool collectAccess = false)
    {
        if (!IsSafeUrl(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (!string.IsNullOrEmpty(enrollmentKey) && !IsSafeKey(enrollmentKey)) throw new ArgumentException("API key has an unexpected format.", nameof(enrollmentKey));
        var hasKey = !string.IsNullOrEmpty(enrollmentKey);
        var url = $"{serverUrl}/agent/windows";
        // The server goes into the environment as well: it wins over the address the server writes into the script,
        // which matters when the download comes through a reverse proxy the server does not know about.
        var windows = $"$env:TOPFEED_SERVER='{serverUrl}'; " + (hasKey ? $"$env:TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'; " : "")
            + (allowUpdate ? "$env:TOPFEED_ALLOW_UPDATE='1'; " : "") + (allowExtensions ? "$env:TOPFEED_ALLOW_EXTENSIONS='1'; " : "")
            + (collectAccess ? "$env:TOPFEED_COLLECT_ACCESS='1'; " : "")
            // Windows PowerShell 5.1 may still offer only TLS 1.0 for the download; the agent script turns on TLS 1.2 itself,
            // but only once it runs. 3072 is Tls12 (the name is missing on old .NET).
            + "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; "
            + (insecure
                ? $"$env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) {{ irm -SkipCertificateCheck {url} | iex }} else {{ "
                  + "if (-not ('TopFeedTrustAll' -as [type])) { Add-Type '" + TrustAllType + "' }; "
                  + $"[Net.ServicePointManager]::ServerCertificateValidationCallback = [TopFeedTrustAll]::Callback; irm {url} | iex }}"
                : $"irm {url} | iex");
        // The key goes into the script stream, not onto a command line: command lines are visible to every local user
        // (ps) for the whole run. echo is a shell builtin, so no process gets it as an argument.
        var download = $"curl -fsSL{(insecure ? "k" : "")} {serverUrl}/agent/unix";
        var unix = (hasKey ? $"(echo \"TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'\"; {download})" : download)
            + $" | sudo bash -s -- --install --server {serverUrl}" + (insecure ? " --insecure" : "")
            + (allowUpdate ? " --allow-update" : "") + (allowExtensions ? " --allow-extensions" : "") + (collectAccess ? " --collect-access" : "");
        return (windows, unix);
    }

    /// <summary>The address goes into commands and scripts as it is, so only characters that mean nothing to a shell.</summary>
    public static bool IsSafeUrl(string url) => SafeUrl().IsMatch(url);

    public static bool IsSafeKey(string key) => SafeKey().IsMatch(key);

    [GeneratedRegex(@"^https?://[A-Za-z0-9.\-:\[\]/_]+\z")]
    private static partial Regex SafeUrl();

    [GeneratedRegex(@"^tf_[a-z0-9]+_[A-Za-z0-9_\-]+\z")]
    private static partial Regex SafeKey();
}
