using System.Text.RegularExpressions;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Reconciliation;

/// <summary>Links from a device to its pages elsewhere: the manufacturer's page, and a remote session in Splashtop.</summary>
public static partial class DeviceLinks
{
    /// <summary>What the session link of Splashtop can contain, replaced for each device.</summary>
    public static readonly IReadOnlyList<string> SessionPlaceholders = ["{uuid}", "{mac}", "{macWithColons}"];

    /// <summary>True for a device of Lenovo with a serial number that can be one of theirs.</summary>
    public static bool IsLenovo(string? manufacturer, string? serial) =>
        ManufacturerNormalizer.Normalize(manufacturer) == "LENOVO" && SerialNormalizer.Normalize(serial) is { } s && LenovoSerial().IsMatch(s);

    /// <summary>
    /// Lenovo's support page of the device, found by its serial number: warranty, drivers and parts. Servers have a site
    /// of their own. Null when the device is not from Lenovo or has no usable serial number.
    /// </summary>
    public static string? LenovoPage(string? manufacturer, string? serial, bool server) =>
        !IsLenovo(manufacturer, serial) ? null
        : $"https://{(server ? "datacentersupport" : "pcsupport")}.lenovo.com/products/{SerialNormalizer.Normalize(serial)!.ToLowerInvariant()}";

    /// <summary>
    /// The link that starts a session with one computer: the template from the settings with its placeholders replaced.
    /// Null when the template is empty or not allowed, or when the computer has no value for a placeholder.
    /// </summary>
    /// <param name="console">Address of the web console; an https link must lead there.</param>
    public static string? Session(string? template, string? console, string? uuid, string? mac)
    {
        if (string.IsNullOrWhiteSpace(template) || SessionError(template, console) is not null) return null;
        var hex = new string((mac ?? "").Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["{uuid}"] = string.IsNullOrWhiteSpace(uuid) ? null : Uri.EscapeDataString(uuid.Trim()),
            ["{mac}"] = hex.Length == 12 ? hex : null,
            ["{macWithColons}"] = hex.Length == 12 ? string.Join(':', hex.Chunk(2).Select(c => new string(c))) : null,
        };
        var link = template.Trim();
        foreach (var (placeholder, value) in values)
        {
            if (!link.Contains(placeholder, StringComparison.Ordinal)) continue;
            if (value is null) return null;
            link = link.Replace(placeholder, value, StringComparison.Ordinal);
        }
        return link;
    }

    /// <summary>
    /// Why a session link cannot be used, or null when it can. People click it on every device, so only the Splashtop app
    /// and the gateway itself are possible targets, never a script or another site.
    /// </summary>
    public static string? SessionError(string? template, string? console)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var link = template.Trim();
        if (link.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '<' or '>' or '\\')) return "The session link contains a space or a character that no link can have.";
        var unknown = Placeholder().Matches(link).Select(m => m.Value).FirstOrDefault(p => !SessionPlaceholders.Contains(p));
        if (unknown is not null) return $"The session link has the unknown placeholder {unknown}. Possible are {string.Join(", ", SessionPlaceholders)}.";
        // Without one, every device would open the same computer.
        if (!SessionPlaceholders.Any(p => link.Contains(p, StringComparison.Ordinal))) return $"The session link needs a placeholder for the computer: {string.Join(", ", SessionPlaceholders)}.";
        // A placeholder in the address itself would let a value of a device choose where the link leads.
        var filled = link;
        foreach (var p in SessionPlaceholders) filled = filled.Replace(p, "0", StringComparison.Ordinal);
        if (AppScheme().IsMatch(link)) return null;
        if (!Uri.TryCreate(filled, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || Authority().Match(link).Value.Contains('{'))
            return "The session link must start with a link of the Splashtop app (st...:// or splashtop...://) or be an https address of the gateway.";
        return Uri.TryCreate(console, UriKind.Absolute, out var home) && string.Equals(home.Authority, uri.Authority, StringComparison.OrdinalIgnoreCase)
            ? null : "An https session link must lead to the gateway itself (the same address as \"Gateway URL\").";
    }

    // Seven or eight characters on notebooks and desktops (PF..., MP...), up to ten on servers. Longer ones are the product
    // number and the serial number in one, which Lenovo does not look up.
    [GeneratedRegex("^[A-Z0-9]{7,10}$")]
    private static partial Regex LenovoSerial();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("^(st|splashtop)[a-z0-9.+-]*://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppScheme();

    [GeneratedRegex("^[^:]*://[^/?#]*")]
    private static partial Regex Authority();
}
