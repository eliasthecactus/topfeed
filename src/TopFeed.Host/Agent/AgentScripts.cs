using TopFeed.Host.Api;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Sync;
using System.Reflection;
using System.Text.RegularExpressions;

namespace TopFeed.Host.Agent;

public enum AgentPlatform
{
    /// <summary>PowerShell 5.1+ script for Windows.</summary>
    Windows,
    /// <summary>bash script for Linux and macOS.</summary>
    Unix,
}

/// <summary>
/// Serves the push-agent scripts (repo folder <c>agent/</c>, embedded at build time). The server URL and optionally an
/// enrollment key are written into the script's configuration placeholders, so a downloaded copy runs without parameters.
/// </summary>
public sealed partial class AgentScripts(IConfiguration config, IHostEnvironment? environment = null,
    ServerCertificateService? certificates = null)
{
    public const string ServerPlaceholder = "__TOPFEED_SERVER__";
    public const string ApiKeyPlaceholder = "__TOPFEED_ENROLLMENT_KEY__";
    public const string InsecurePlaceholder = "__TOPFEED_INSECURE__";
    public const string SigningKeyPlaceholder = "__TOPFEED_SIGNING_KEY__";
    public const string AllowUpdatePlaceholder = "__TOPFEED_ALLOW_UPDATE__";
    public const string AllowExtensionsPlaceholder = "__TOPFEED_ALLOW_EXTENSIONS__";
    public const string CollectAccessPlaceholder = "__TOPFEED_COLLECT_ACCESS__";

    private static readonly Lazy<string> Windows = new(() => Load("topfeed-agent.ps1"));
    private static readonly Lazy<string> Unix = new(() => Load("topfeed-agent.sh"));

    public static string FileName(AgentPlatform p) => p == AgentPlatform.Windows ? "topfeed-agent.ps1" : "topfeed-agent.sh";

    /// <summary>Version of the scripts this server hands out (both scripts carry the same one; a test checks it).</summary>
    public static string Version => VersionOf(AgentPlatform.Windows);

    public static string VersionOf(AgentPlatform p) => p == AgentPlatform.Windows
        ? WindowsVersion().Match(Windows.Value).Groups[1].Value
        : UnixVersion().Match(Unix.Value).Groups[1].Value;

    /// <summary>
    /// Address written into a served script: an address from the Agent deployment page when the download came in under it
    /// (for example through a reverse proxy), otherwise <c>Agent:PublicUrl</c>, otherwise the address of the request when
    /// its host is one this server is known under (<see cref="IsKnownHost"/>). Empty for any other host: the download is
    /// anonymous and signed, so a made-up <c>Host</c> header must not end up in a signed script. A script without an
    /// address asks for <c>-Server</c> / <c>--server</c>, which the one-liners of the Agent deployment page always pass.
    /// Only in Development the address of the request is used as it is. A service built without a host environment
    /// follows the strict rule as well.
    /// </summary>
    public string ServerFor(HttpRequest request, IEnumerable<string> addresses)
    {
        var list = addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.TrimEnd('/')).ToList();
        var origin = $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
        var match = list.FirstOrDefault(a => string.Equals(a, origin, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;
        var configured = config["Agent:PublicUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        // The extra addresses are alternatives (an external proxy, say), not the primary address: a script fetched over
        // another address keeps that address (configuration.md). Set Agent:PublicUrl to pin one address for all scripts.
        if (environment?.IsDevelopment() == true || IsKnownHost(request.Host.Host, list)) return origin;
        return "";
    }

    /// <summary>
    /// True for a host name this server is configured for: <c>localhost</c> and the loopback addresses, the machine name,
    /// <c>Tls:Hostnames</c>, the names in the server certificate (self-signed or uploaded), and the hosts of the addresses
    /// on the Agent deployment page.
    /// </summary>
    public bool IsKnownHost(string? host, IEnumerable<string> addresses)
    {
        host = (host ?? "").Trim().Trim('[', ']').TrimEnd('.');
        if (host.Length == 0) return false;
        if (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip)) return true;
        var known = new List<string> { "localhost", Environment.MachineName };
        known.AddRange((config["Tls:Hostnames"] ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (certificates?.Info is { } certificate) known.AddRange(certificate.Names);
        foreach (var a in addresses)
            if (Uri.TryCreate(a, UriKind.Absolute, out var uri)) known.Add(uri.Host);
        foreach (var raw in known)
        {
            var name = raw.Trim().Trim('[', ']').TrimEnd('.');
            if (name.Length == 0) continue;
            if (string.Equals(name, host, StringComparison.OrdinalIgnoreCase)) return true;
            if (ip is not null && System.Net.IPAddress.TryParse(name, out var knownIp) && knownIp.Equals(ip)) return true;
            // "*.example.ch" in a certificate covers exactly one more label.
            if (name.StartsWith("*.", StringComparison.Ordinal) && ip is null)
            {
                var dot = host.IndexOf('.');
                if (dot > 0 && string.Equals(host[dot..], name[1..], StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    /// <summary>Public base URL the agents use (config <c>Agent:PublicUrl</c>, otherwise the URL of the current request).</summary>
    public string PublicUrl(HttpRequest? request)
    {
        var configured = config["Agent:PublicUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        return request is null ? "" : $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
    }

    /// <summary>Script text with server URL, TopFeed's signing key and (optionally) API key filled in.</summary>
    /// <param name="serverUrl">Address for the script; empty leaves it out (the script then needs -Server / --server).</param>
    /// <param name="signingKey">Public key the agent pins when it is installed (base64 SubjectPublicKeyInfo).</param>
    /// <param name="insecure">The script accepts a server certificate the device does not trust.</param>
    /// <param name="allowUpdate">An installation from this script allows updates started by TopFeed.</param>
    /// <param name="allowExtensions">An installation from this script runs extensions from TopFeed.</param>
    /// <param name="collectAccess">An installation from this script collects accounts and access.</param>
    public string Render(AgentPlatform platform, string serverUrl, string? signingKey, string? apiKey = null, bool insecure = false,
        bool allowUpdate = false, bool allowExtensions = false, bool collectAccess = false)
    {
        if (serverUrl.Length > 0 && !SafeUrl().IsMatch(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (apiKey is not null && !SafeKey().IsMatch(apiKey)) throw new ArgumentException("API key has an unexpected format.", nameof(apiKey));
        if (signingKey is not null && !SafeBase64().IsMatch(signingKey)) throw new ArgumentException("Signing key has an unexpected format.", nameof(signingKey));
        var text = platform == AgentPlatform.Windows ? Windows.Value : Unix.Value;
        return text.Replace(ServerPlaceholder, serverUrl).Replace(ApiKeyPlaceholder, apiKey ?? "").Replace(InsecurePlaceholder, insecure ? "1" : "")
            .Replace(SigningKeyPlaceholder, signingKey ?? "")
            .Replace(AllowUpdatePlaceholder, allowUpdate ? "1" : "").Replace(AllowExtensionsPlaceholder, allowExtensions ? "1" : "")
            .Replace(CollectAccessPlaceholder, collectAccess ? "1" : "");
    }

    /// <summary>The rendered script as UTF-8 bytes (no BOM): exactly what is served and signed.</summary>
    public static byte[] Bytes(string script) => new System.Text.UTF8Encoding(false).GetBytes(script);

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
    /// <summary>The certificate check that accepts every certificate, as the agent script defines it (topfeed-agent.ps1).</summary>
    private const string TrustAllType =
        "using System.Net.Security; using System.Security.Cryptography.X509Certificates; public static class TopFeedTrustAll { "
        + "public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) { return true; } "
        + "public static RemoteCertificateValidationCallback Callback { get { return new RemoteCertificateValidationCallback(Accept); } } }";

    public (string Windows, string Unix) OneLiners(string serverUrl, string? enrollmentKey = null, bool insecure = false,
        bool allowUpdate = false, bool allowExtensions = false, bool collectAccess = false)
    {
        if (!SafeUrl().IsMatch(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (!string.IsNullOrEmpty(enrollmentKey) && !SafeKey().IsMatch(enrollmentKey)) throw new ArgumentException("API key has an unexpected format.", nameof(enrollmentKey));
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

    private static string Load(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resource = asm.GetManifestResourceNames().Single(n => n.EndsWith(name, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^https?://[A-Za-z0-9.\-:\[\]/_]+$")]
    private static partial Regex SafeUrl();

    [GeneratedRegex(@"^tf_[a-z0-9]+_[A-Za-z0-9_\-]+$")]
    private static partial Regex SafeKey();

    [GeneratedRegex(@"^[A-Za-z0-9+/]{100,2000}={0,2}$")]
    private static partial Regex SafeBase64();

    [GeneratedRegex(@"(?m)^\$AgentVersion = '([0-9.]+)'")]
    private static partial Regex WindowsVersion();

    [GeneratedRegex(@"(?m)^AGENT_VERSION=""([0-9.]+)""")]
    private static partial Regex UnixVersion();
}

public static class AgentEndpoints
{
    public const string ScriptRateLimit = "agent-script";

    private sealed record CachedScript(byte[] Bytes, string KeyId, string Signature);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(AgentPlatform Platform, string Server, string CurrentKey, string SigningKeyId), CachedScript> Cache = new();
    private const int MaxCachedScripts = 128;

    /// <summary>Key IDs are 16 hex characters (<see cref="AgentSigning.IdOf"/>); anything else is not looked up.</summary>
    public static bool LooksLikeKeyId(string? value) => value is { Length: 16 } && value.All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// Keeps the cache at its size without emptying it: entries for an older signing key go first, then any other.
    /// The entries are few by design (platforms x known addresses x signing keys TopFeed has).
    /// </summary>
    private static void MakeRoom(string currentKey)
    {
        if (Cache.Count < MaxCachedScripts) return;
        foreach (var k in Cache.Keys)
            if (k.CurrentKey != currentKey) Cache.TryRemove(k, out _);
        foreach (var k in Cache.Keys)
        {
            if (Cache.Count < MaxCachedScripts) break;
            Cache.TryRemove(k, out _);
        }
    }

    /// <summary>
    /// Anonymous script download with the server URL and TopFeed's signing key filled in. Never contains an API key.
    /// <c>/agent/windows</c> and <c>/agent/unix</c> are short aliases for one-liners. The response is signed
    /// (<see cref="AgentSigning.SignatureHeader"/>) with the key named in <c>?key=</c> when TopFeed has it, otherwise
    /// with the current key: an installed agent asks for the key it trusts before it replaces itself.
    /// </summary>
    public static void MapAgentScripts(this WebApplication app)
    {
        async Task<IResult> Serve(HttpRequest req, AgentScripts scripts, SettingsStore settings, AgentSigning signing, AgentPlatform p)
        {
            var ct = req.HttpContext.RequestAborted;
            var addresses = (await settings.AgentAsync(ct)).Addresses.Select(a => a.Url).ToList();
            // Through an integration proxy the agent goes on talking to that proxy: it may not reach TopFeed itself.
            var serverUrl = AgentRelay.ProxyOf(req.HttpContext) is { } proxy ? proxy.AgentAddress?.TrimEnd('/') ?? "" : scripts.ServerFor(req, addresses);
            var current = await signing.CurrentAsync(ct);
            var currentKey = current.PublicKey;
            // The key the caller names is checked before it is used for anything: only a key TopFeed has gets its own
            // signature (and cache entry); every other value is answered like no value, with the current key.
            var requestedKey = req.Query["key"].FirstOrDefault();
            var signingKeyId = LooksLikeKeyId(requestedKey) && await signing.KnowsAsync(requestedKey, ct) ? requestedKey! : current.Id;
            var cacheKey = (p, serverUrl, currentKey, signingKeyId);
            if (!Cache.TryGetValue(cacheKey, out var cached))
            {
                string rendered;
                try { rendered = scripts.Render(p, serverUrl, currentKey); }
                catch (ArgumentException) { return Results.Problem("Invalid server host.", statusCode: 400); }
                var bytes = AgentScripts.Bytes(rendered);
                var (keyId, signature) = await signing.SignAsync(AgentSigning.ScriptContext, bytes, signingKeyId, ct);
                cached = new CachedScript(bytes, keyId, signature);
                MakeRoom(currentKey);
                Cache[cacheKey] = cached;
            }
            req.HttpContext.Response.Headers[AgentSigning.KeyIdHeader] = cached.KeyId;
            req.HttpContext.Response.Headers[AgentSigning.SignatureHeader] = cached.Signature;
            return Results.Bytes(cached.Bytes, "text/plain; charset=utf-8");
        }

        app.MapGet("/agent/windows", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Windows)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous().InArea(AccessArea.Agents, AccessArea.Web);
        app.MapGet("/agent/topfeed-agent.ps1", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Windows)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous().InArea(AccessArea.Agents, AccessArea.Web);
        app.MapGet("/agent/unix", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Unix)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous().InArea(AccessArea.Agents, AccessArea.Web);
        app.MapGet("/agent/topfeed-agent.sh", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Unix)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous().InArea(AccessArea.Agents, AccessArea.Web);
    }
}
