using TopFeed.Core.Model;

namespace TopFeed.Host.Components.Shared;

/// <summary>How a device can be reached, in words: on the device page and on the card inside TOPdesk.</summary>
public static class RemoteAccessText
{
    /// <summary>Only what the agent could tell; the help explains the value.</summary>
    public static IEnumerable<(string Label, string Value, string Help)> Rows(RemoteAccess r)
    {
        if (r.Rdp is { } rdp)
            yield return ("Remote Desktop", !rdp ? "Off" : string.Join(", ", new[] { "On", r.RdpNla switch { true => "with Network Level Authentication", false => "without Network Level Authentication", null => null }, r.RdpPort is { } p && p != 3389 ? $"port {p}" : null }.OfType<string>()),
                "Whether the device accepts Remote Desktop connections. Without Network Level Authentication the logon screen is shown before the user is known.");
        if (r.SshServer is { } ssh)
            yield return ("SSH server", !ssh ? "Off" : string.Join(", ", new[] { r.SshRunning == true ? "On" : "Starts with the device, not running now", r.SshPort is { } p && p != 22 ? $"port {p}" : null }.OfType<string>()),
                "An SSH server that runs or starts with the device (Remote Login on macOS).");
        if (r.SshServer == true && r.SshPasswordLogin is { } pw)
            yield return ("SSH passwords", pw ? "Accepted" : "Not accepted, keys only", "Whether the SSH server lets users log on with a password, also through keyboard-interactive with PAM.");
        if (r.SshServer == true && r.SshRootLogin is { } root)
            yield return ("SSH root login", root switch { "yes" => "Allowed, also with a password", "no" => "Not allowed", "prohibit-password" => "With a key only", "forced-commands-only" => "Only for forced commands", _ => root }, "PermitRootLogin as the SSH server applies it.");
        if (r.Winrm is { } winrm) yield return ("WinRM", winrm ? "On" : "Off", "Windows Remote Management: the service runs and has a listener.");
        if (r.FirewallEnabled is { } fw)
            yield return ("Firewall", fw ? "On" : r.FirewallProfilesOff is { Count: > 0 } off ? $"Off in {string.Join(", ", off)}" : "Off",
                "Windows: on in every profile. macOS: the application firewall. Linux: firewalld or ufw active.");
        if (r.ScreenSharing is { } screen) yield return ("Screen Sharing", screen ? "On" : "Off", "macOS Screen Sharing.");
        if (r.RemoteManagement is { } ard) yield return ("Remote Management", ard ? "On" : "Off", "macOS Remote Management (Apple Remote Desktop).");
    }
}
