using System.Globalization;
using System.Net;
using System.Net.Sockets;
using IPNetwork = System.Net.IPNetwork;

namespace TopFeed.Host.Security;

/// <summary>IP addresses and networks as an admin types them.</summary>
public static class NetworkAddress
{
    /// <summary>
    /// The address or network at the start of an entry ("10.0.10.0/24 Admins"); a single address is a network of one. Bits
    /// after the prefix are cut off: "10.0.10.7/24" is 10.0.10.0/24. Null with the reason when it is neither.
    /// </summary>
    public static IPNetwork? Read(string? entry, out string? problem)
    {
        var text = (entry ?? "").Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        problem = $"\"{text}\" is neither an IP address (10.0.10.5) nor a network (10.0.10.0/24).";
        var parts = text.Split('/');
        // .NET also reads "10" and "010.0.0.1" as addresses, and as others than the one that was meant.
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip)
            || ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() != parts[0]) return null;
        var bits = ip.GetAddressBytes().Length * 8;
        var prefix = bits;
        if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > bits)) return null;
        if (ip.IsIPv4MappedToIPv6 && prefix >= 96) prefix -= 96;
        else if (ip.IsIPv4MappedToIPv6) return null;
        ip = Normalize(ip);
        if (prefix == 0 || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            problem = $"\"{text}\" stands for every address.";
            return null;
        }
        problem = null;
        return new IPNetwork(Mask(ip, prefix), prefix);
    }

    /// <summary>One form per address: an IPv4 address that arrived over an IPv6 socket as IPv4, and no zone at a link-local one.</summary>
    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
        : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes()) : address;

    public static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPAddress(bytes);
    }
}
