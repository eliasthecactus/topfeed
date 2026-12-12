using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// A script TopFeed hands to push agents (setting "agent_extensions"). The agent runs it at every report like a script
/// in its own custom.d folder and sends the name=value lines it prints. Only agents installed with -AllowExtensions /
/// --allow-extensions take extensions, and only from a check-in answer signed with TopFeed's key.
/// </summary>
public sealed class AgentExtension
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary><see cref="AgentExtensions.Windows"/>, <see cref="AgentExtensions.Linux"/>, <see cref="AgentExtensions.MacOs"/> or <see cref="AgentExtensions.Unix"/> (Linux and macOS).</summary>
    public string Platform { get; set; } = AgentExtensions.Windows;
    public string Script { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>All devices of the platform that allow extensions, or only <see cref="Hostnames"/>.</summary>
    public bool AllDevices { get; set; } = true;
    public List<string> Hostnames { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class AgentExtensionsConfig
{
    public List<AgentExtension> Extensions { get; set; } = [];
}

public static partial class AgentExtensions
{
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string MacOs = "macos";
    public const string Unix = "unix";
    public static readonly string[] Platforms = [Windows, Linux, MacOs, Unix];
    /// <summary>What agents report as their platform.</summary>
    public static readonly string[] AgentPlatforms = [Windows, Linux, MacOs];
    public const int MaxExtensions = 50;
    public const int MaxScriptBytes = 32 * 1024;
    public const int MaxHostnames = 500;

    public static string PlatformName(string platform) => platform switch
    {
        Windows => "Windows (PowerShell)",
        Linux => "Linux (shell script)",
        MacOs => "macOS (shell script)",
        Unix => "Linux and macOS (shell script)",
        _ => platform,
    };

    /// <summary>Line endings as the agent gets them: LF only.</summary>
    public static string Normalize(string script) => script.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>
    /// The bytes an agent downloads and hashes. Windows scripts get a UTF-8 byte order mark: Windows PowerShell 5.1
    /// reads a script without one in the ANSI code page and garbles umlauts.
    /// </summary>
    public static byte[] Bytes(AgentExtension e)
    {
        var body = new UTF8Encoding(false).GetBytes(Normalize(e.Script));
        return e.Platform == Windows ? [.. Encoding.UTF8.Preamble, .. body] : body;
    }

    public static string Sha256(AgentExtension e) => Convert.ToHexStringLower(SHA256.HashData(Bytes(e)));

    /// <summary>File name on the device: name.ps1 on Windows, the bare name on Linux and macOS.</summary>
    public static string FileName(AgentExtension e) => e.Platform == Windows ? e.Name + ".ps1" : e.Name;

    public static bool ValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>Problems with one extension, empty when it can be saved.</summary>
    public static List<string> Validate(AgentExtension e)
    {
        var errors = new List<string>();
        if (!ValidName(e.Name)) errors.Add("The name has 1 to 40 lower-case letters, digits, hyphens or underscores and starts with a letter or digit.");
        if (!Platforms.Contains(e.Platform)) errors.Add("Choose a platform.");
        if (string.IsNullOrWhiteSpace(e.Script)) errors.Add("The script is empty.");
        else if (Encoding.UTF8.GetByteCount(Normalize(e.Script)) > MaxScriptBytes) errors.Add($"The script is larger than {MaxScriptBytes / 1024} KB.");
        if (e.Platform != Windows && !string.IsNullOrWhiteSpace(e.Script) && !Normalize(e.Script).StartsWith("#!", StringComparison.Ordinal))
            errors.Add("A shell script starts with a line like #!/bin/sh.");
        if (!e.AllDevices && e.Hostnames.Count(h => !string.IsNullOrWhiteSpace(h)) == 0) errors.Add("Enter at least one device name, or choose all devices.");
        if (e.Hostnames.Count > MaxHostnames) errors.Add($"At most {MaxHostnames} device names.");
        return errors;
    }

    /// <summary>Problems with the whole list (limits, duplicate names), plus those of each extension.</summary>
    public static List<string> Validate(AgentExtensionsConfig cfg)
    {
        var errors = new List<string>();
        if (cfg.Extensions.Count > MaxExtensions) errors.Add($"At most {MaxExtensions} extensions.");
        foreach (var dup in cfg.Extensions.GroupBy(e => e.Name).Where(g => g.Count() > 1)) errors.Add($"The name {dup.Key} is used twice.");
        foreach (var e in cfg.Extensions)
            errors.AddRange(Validate(e).Select(x => $"{(string.IsNullOrEmpty(e.Name) ? "New extension" : e.Name)}: {x}"));
        return errors;
    }

    /// <summary>The extension is enabled and meant for an agent on this platform with this host name.</summary>
    public static bool AppliesTo(AgentExtension e, string? platform, string? hostname)
    {
        if (!e.Enabled || platform is null || !AgentPlatforms.Contains(platform)) return false;
        if (e.Platform != platform && !(e.Platform == Unix && platform is Linux or MacOs)) return false;
        if (e.AllDevices) return true;
        if (string.IsNullOrWhiteSpace(hostname)) return false;
        // A listed name matches the full name or the short name (before the first dot) of the device, and a listed full
        // name matches a device that reports only its short name.
        var shortName = hostname.Split('.')[0];
        return e.Hostnames.Any(h => !string.IsNullOrWhiteSpace(h) && (Same(h.Trim(), hostname) || Same(h.Trim(), shortName)
            || (!hostname.Contains('.') && Same(h.Trim().Split('.')[0], hostname))));

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What a check-in answer lists: "name:sha256" pairs separated by ";" (a plain string, which the bash agent reads
    /// with a simple pattern). Empty when nothing applies, so the agent removes what it has.
    /// </summary>
    public static string Manifest(IEnumerable<AgentExtension> extensions, string? platform, string? hostname) =>
        string.Join(';', extensions.Where(e => ValidName(e.Name) && AppliesTo(e, platform, hostname)).OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e => $"{e.Name}:{Sha256(e)}"));

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,39}$")]
    private static partial Regex NameRegex();
}
