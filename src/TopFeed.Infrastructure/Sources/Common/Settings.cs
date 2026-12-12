using System.Globalization;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Sources.Common;

internal static class SettingsExtensions
{
    public static bool Flag(this IntegrationConfig config, string key, bool defaultValue) =>
        config.Setting(key) is { } v ? bool.TryParse(v, out var b) ? b : defaultValue : defaultValue;

    public static int Int(this IntegrationConfig config, string key, int defaultValue) =>
        int.TryParse(config.Setting(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;

    public static string? Secret(this IntegrationConfig config, string key) =>
        config.Secrets.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;

    public static string IntegrationIdOrKind(this IntegrationConfig config) =>
        string.IsNullOrWhiteSpace(config.Id) ? config.SourceKind.ToString() : config.Id;

    /// <summary>Base URL without trailing slash; adds https:// when the scheme is missing. Rejects non-HTTPS and embedded credentials.</summary>
    public static Uri BaseUri(string raw)
    {
        var s = raw.Trim().TrimEnd('/');
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s + "/", UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Base URL is not a valid absolute URL.");
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Base URL must use https.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Base URL must not contain credentials.");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Base URL must not contain query or fragment parts.");
        return uri;
    }
}

/// <summary>Formats exceptions for connection tests and warnings without leaking response bodies or secrets.</summary>
internal static class SafeError
{
    public static string Describe(Exception ex) => ex switch
    {
        SourceApiException s => s.Message,
        HttpRequestException h => h.StatusCode is { } c ? $"HTTP {(int)c}" : "connection failed (" + (h.HttpRequestError.ToString()) + ")",
        TaskCanceledException => "timeout",
        Novell.Directory.Ldap.LdapException l => $"LDAP error {l.ResultCode}",
        InvalidOperationException i => i.Message, // configuration errors from IntegrationConfig carry key names only
        _ => ex.GetType().Name,
    };
}
