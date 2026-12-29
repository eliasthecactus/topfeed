using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;

namespace TopFeed.Infrastructure.Sources.Splashtop;

/// <summary>The links of a Splashtop integration: its web console, and the one that starts a session with a computer.</summary>
public static class SplashtopLinks
{
    public const string SessionSetting = "sessionLink";
    private const string CloudConsole = "https://my.splashtop.com/", CloudConsoleEurope = "https://my.splashtop.eu/";

    /// <summary>The web console: the On-Prem gateway itself, or the console of the cloud. Null when no https address is set.</summary>
    public static string? Console(Func<string, string?> setting)
    {
        if (string.Equals(setting("deployment"), "onprem", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(setting("gatewayUrl")?.Trim(), UriKind.Absolute, out var gateway) && gateway.Scheme == Uri.UriSchemeHttps ? $"https://{gateway.Authority}/" : null;
        return Uri.TryCreate(setting("baseUrl")?.Trim(), UriKind.Absolute, out var api) && api.Host.EndsWith(".splashtop.eu", StringComparison.OrdinalIgnoreCase) ? CloudConsoleEurope : CloudConsole;
    }

    /// <summary>Why the session link in the settings cannot be used; null when it can or when there is none.</summary>
    public static string? Error(Func<string, string?> setting) => DeviceLinks.SessionError(setting(SessionSetting), Console(setting));

    /// <summary>The link that starts a session with this computer; null without the setting or without the value it needs.</summary>
    public static string? Session(Func<string, string?> setting, SourceRecord computer) =>
        DeviceLinks.Session(setting(SessionSetting), Console(setting), computer.RecordId,
            computer.Adapters.Select(a => MacAddressNormalizer.Normalize(a.Mac)).FirstOrDefault(m => m is not null));
}
