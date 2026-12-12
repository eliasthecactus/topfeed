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
public sealed partial class AgentScripts(IConfiguration config)
{
    public const string ServerPlaceholder = "__TOPFEED_SERVER__";
    public const string ApiKeyPlaceholder = "__TOPFEED_ENROLLMENT_KEY__";
    public const string InsecurePlaceholder = "__TOPFEED_INSECURE__";
    public const string SigningKeyPlaceholder = "__TOPFEED_SIGNING_KEY__";
    public const string AllowUpdatePlaceholder = "__TOPFEED_ALLOW_UPDATE__";
    public const string AllowExtensionsPlaceholder = "__TOPFEED_ALLOW_EXTENSIONS__";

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
    /// (for example through a reverse proxy), otherwise <see cref="PublicUrl"/>.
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
        return origin;
    }

    /// <summary>Public base URL the agents use (config <c>Agent:PublicUrl</c>, otherwise the URL of the current request).</summary>
    public string PublicUrl(HttpRequest? request)
    {
        var configured = config["Agent:PublicUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        return request is null ? "" : $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
    }

    /// <summary>Script text with server URL, TopFeed's signing key and (optionally) API key filled in.</summary>
    /// <param name="signingKey">Public key the agent pins when it is installed (base64 SubjectPublicKeyInfo).</param>
    /// <param name="insecure">The script accepts a server certificate the device does not trust.</param>
    /// <param name="allowUpdate">An installation from this script allows updates started by TopFeed.</param>
    /// <param name="allowExtensions">An installation from this script runs extensions from TopFeed.</param>
    public string Render(AgentPlatform platform, string serverUrl, string? signingKey, string? apiKey = null, bool insecure = false,
        bool allowUpdate = false, bool allowExtensions = false)
    {
        if (!SafeUrl().IsMatch(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (apiKey is not null && !SafeKey().IsMatch(apiKey)) throw new ArgumentException("API key has an unexpected format.", nameof(apiKey));
        if (signingKey is not null && !SafeBase64().IsMatch(signingKey)) throw new ArgumentException("Signing key has an unexpected format.", nameof(signingKey));
        var text = platform == AgentPlatform.Windows ? Windows.Value : Unix.Value;
        return text.Replace(ServerPlaceholder, serverUrl).Replace(ApiKeyPlaceholder, apiKey ?? "").Replace(InsecurePlaceholder, insecure ? "1" : "")
            .Replace(SigningKeyPlaceholder, signingKey ?? "")
            .Replace(AllowUpdatePlaceholder, allowUpdate ? "1" : "").Replace(AllowExtensionsPlaceholder, allowExtensions ? "1" : "");
    }

    /// <summary>The rendered script as UTF-8 bytes (no BOM): exactly what is served and signed.</summary>
    public static byte[] Bytes(string script) => new System.Text.UTF8Encoding(false).GetBytes(script);

    /// <summary>
    /// Copy-paste one-liners for the admin UI. Without an enrollment key the device waits for approval; with one it is
    /// approved at once. The key is passed as an environment variable / argument, never in the URL.
    /// </summary>
    /// <param name="insecure">
    /// The commands accept a server certificate the device does not trust, for the download and for the agent itself.
    /// Windows PowerShell 5.1 and PowerShell 7 switch the check off in different ways, so the command has both.
    /// </param>
    /// <param name="allowUpdate">The device allows updates started by TopFeed (-AllowUpdate / --allow-update).</param>
    /// <param name="allowExtensions">The device runs extensions from TopFeed (-AllowExtensions / --allow-extensions).</param>
    public (string Windows, string Unix) OneLiners(string serverUrl, string? enrollmentKey = null, bool insecure = false,
        bool allowUpdate = false, bool allowExtensions = false)
    {
        if (!SafeUrl().IsMatch(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (!string.IsNullOrEmpty(enrollmentKey) && !SafeKey().IsMatch(enrollmentKey)) throw new ArgumentException("API key has an unexpected format.", nameof(enrollmentKey));
        var hasKey = !string.IsNullOrEmpty(enrollmentKey);
        var url = $"{serverUrl}/agent/windows";
        // The server goes into the environment as well: it wins over the address the server writes into the script,
        // which matters when the download comes through a reverse proxy the server does not know about.
        var windows = $"$env:TOPFEED_SERVER='{serverUrl}'; " + (hasKey ? $"$env:TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'; " : "")
            + (allowUpdate ? "$env:TOPFEED_ALLOW_UPDATE='1'; " : "") + (allowExtensions ? "$env:TOPFEED_ALLOW_EXTENSIONS='1'; " : "")
            + (insecure
                ? $"$env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) {{ irm -SkipCertificateCheck {url} | iex }} else {{ [Net.ServicePointManager]::ServerCertificateValidationCallback = {{ $true }}; irm {url} | iex }}"
                : $"irm {url} | iex");
        // The key goes into the script stream, not onto a command line: command lines are visible to every local user
        // (ps) for the whole run. echo is a shell builtin, so no process gets it as an argument.
        var download = $"curl -fsSL{(insecure ? "k" : "")} {serverUrl}/agent/unix";
        var unix = (hasKey ? $"(echo \"TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'\"; {download})" : download)
            + $" | sudo bash -s -- --install --server {serverUrl}" + (insecure ? " --insecure" : "")
            + (allowUpdate ? " --allow-update" : "") + (allowExtensions ? " --allow-extensions" : "");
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
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(AgentPlatform Platform, string Server, string CurrentKey, string RequestedKey), CachedScript> Cache = new();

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
            var serverUrl = scripts.ServerFor(req, addresses);
            var currentKey = (await signing.CurrentAsync(ct)).PublicKey;
            var requestedKey = req.Query["key"].FirstOrDefault() ?? "";
            var cacheKey = (p, serverUrl, currentKey, requestedKey);
            if (!Cache.TryGetValue(cacheKey, out var cached))
            {
                string rendered;
                try { rendered = scripts.Render(p, serverUrl, currentKey); }
                catch (ArgumentException) { return Results.Problem("Invalid server host.", statusCode: 400); }
                var bytes = AgentScripts.Bytes(rendered);
                var (keyId, signature) = await signing.SignAsync(AgentSigning.ScriptContext, bytes, string.IsNullOrEmpty(requestedKey) ? null : requestedKey, ct);
                cached = new CachedScript(bytes, keyId, signature);
                if (Cache.Count > 128) Cache.Clear();
                Cache[cacheKey] = cached;
            }
            req.HttpContext.Response.Headers[AgentSigning.KeyIdHeader] = cached.KeyId;
            req.HttpContext.Response.Headers[AgentSigning.SignatureHeader] = cached.Signature;
            return Results.Bytes(cached.Bytes, "text/plain; charset=utf-8");
        }

        app.MapGet("/agent/windows", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Windows)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous();
        app.MapGet("/agent/topfeed-agent.ps1", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Windows)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous();
        app.MapGet("/agent/unix", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Unix)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous();
        app.MapGet("/agent/topfeed-agent.sh", (HttpRequest r, AgentScripts s, SettingsStore st, AgentSigning sg) => Serve(r, s, st, sg, AgentPlatform.Unix)).RequireRateLimiting(ScriptRateLimit).AllowAnonymous();
    }
}
