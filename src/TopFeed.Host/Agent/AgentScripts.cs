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

    private static readonly Lazy<string> Windows = new(() => Load("topfeed-agent.ps1"));
    private static readonly Lazy<string> Unix = new(() => Load("topfeed-agent.sh"));

    public static string FileName(AgentPlatform p) => p == AgentPlatform.Windows ? "topfeed-agent.ps1" : "topfeed-agent.sh";

    /// <summary>Public base URL the agents use (config <c>Agent:PublicUrl</c>, otherwise the URL of the current request).</summary>
    public string PublicUrl(HttpRequest? request)
    {
        var configured = config["Agent:PublicUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        return request is null ? "" : $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
    }

    /// <summary>Script text with server URL and (optionally) API key filled in.</summary>
    /// <param name="insecure">The script accepts a server certificate the device does not trust.</param>
    public string Render(AgentPlatform platform, string serverUrl, string? apiKey = null, bool insecure = false)
    {
        if (!SafeUrl().IsMatch(serverUrl)) throw new ArgumentException("Server URL contains characters that are not allowed.", nameof(serverUrl));
        if (apiKey is not null && !SafeKey().IsMatch(apiKey)) throw new ArgumentException("API key has an unexpected format.", nameof(apiKey));
        var text = platform == AgentPlatform.Windows ? Windows.Value : Unix.Value;
        return text.Replace(ServerPlaceholder, serverUrl).Replace(ApiKeyPlaceholder, apiKey ?? "").Replace(InsecurePlaceholder, insecure ? "1" : "");
    }

    /// <summary>
    /// Copy-paste one-liners for the admin UI. Without an enrollment key the device waits for approval; with one it is
    /// approved at once. The key is passed as an environment variable / argument, never in the URL.
    /// </summary>
    /// <param name="insecure">
    /// The commands accept a server certificate the device does not trust, for the download and for the agent itself.
    /// Windows PowerShell 5.1 and PowerShell 7 switch the check off in different ways, so the command has both.
    /// </param>
    public (string Windows, string Unix) OneLiners(string serverUrl, string? enrollmentKey = null, bool insecure = false)
    {
        var hasKey = !string.IsNullOrEmpty(enrollmentKey);
        var url = $"{serverUrl}/agent/windows";
        var windows = (hasKey ? $"$env:TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'; " : "")
            + (insecure
                ? $"$env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) {{ irm -SkipCertificateCheck {url} | iex }} else {{ [Net.ServicePointManager]::ServerCertificateValidationCallback = {{ $true }}; irm {url} | iex }}"
                : $"irm {url} | iex");
        // The key goes into the script stream, not onto a command line: command lines are visible to every local user
        // (ps) for the whole run. echo is a shell builtin, so no process gets it as an argument.
        var download = $"curl -fsSL{(insecure ? "k" : "")} {serverUrl}/agent/unix";
        var unix = (hasKey ? $"(echo \"TOPFEED_ENROLLMENT_KEY='{enrollmentKey}'\"; {download})" : download)
            + " | sudo bash -s -- --install" + (insecure ? " --insecure" : "");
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
}

public static class AgentEndpoints
{
    /// <summary>
    /// Anonymous script download with the server URL filled in. Never contains an API key.
    /// <c>/agent/windows</c> and <c>/agent/unix</c> are short aliases for one-liners.
    /// </summary>
    public static void MapAgentScripts(this WebApplication app)
    {
        IResult Serve(HttpRequest req, AgentScripts scripts, AgentPlatform p) =>
            Results.Text(scripts.Render(p, scripts.PublicUrl(req)), "text/plain; charset=utf-8");

        app.MapGet("/agent/windows", (HttpRequest r, AgentScripts s) => Serve(r, s, AgentPlatform.Windows)).AllowAnonymous();
        app.MapGet("/agent/topfeed-agent.ps1", (HttpRequest r, AgentScripts s) => Serve(r, s, AgentPlatform.Windows)).AllowAnonymous();
        app.MapGet("/agent/unix", (HttpRequest r, AgentScripts s) => Serve(r, s, AgentPlatform.Unix)).AllowAnonymous();
        app.MapGet("/agent/topfeed-agent.sh", (HttpRequest r, AgentScripts s) => Serve(r, s, AgentPlatform.Unix)).AllowAnonymous();
    }
}
