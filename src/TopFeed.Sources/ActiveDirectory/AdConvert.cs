using System.Globalization;
using System.Text;

namespace TopFeed.Sources.ActiveDirectory;

/// <summary>Conversions for AD attribute values.</summary>
public static class AdConvert
{
    /// <summary>objectGUID (16 bytes, little-endian first three groups as in <see cref="Guid(byte[])"/>) → lowercase string.</summary>
    public static string? ObjectGuid(byte[]? bytes) => bytes is { Length: 16 } ? new Guid(bytes).ToString("D") : null;

    /// <summary>A SID as text ("S-1-5-21-…-1104"); null when the bytes are not one.</summary>
    public static string? Sid(byte[]? bytes)
    {
        if (bytes is not { Length: >= 8 } || bytes[0] != 1 || bytes.Length != 8 + bytes[1] * 4) return null;
        var authority = 0L;
        for (var i = 2; i < 8; i++) authority = (authority << 8) | bytes[i];
        var sb = new StringBuilder(FormattableString.Invariant($"S-1-{authority}"));
        for (var i = 8; i < bytes.Length; i += 4) sb.Append(CultureInfo.InvariantCulture, $"-{System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i))}");
        return sb.ToString();
    }

    /// <summary>The bytes of a SID given as text; null when it is not one.</summary>
    public static byte[]? SidBytes(string? sid)
    {
        var parts = (sid ?? "").Split('-');
        if (parts.Length is < 4 or > 18 || parts[0] != "S" || parts[1] != "1") return null;
        if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var authority) || authority >= 1L << 48) return null;
        var bytes = new byte[8 + (parts.Length - 3) * 4];
        (bytes[0], bytes[1]) = (1, (byte)(parts.Length - 3));
        for (var i = 7; i >= 2; i--, authority >>= 8) bytes[i] = (byte)authority;
        for (var i = 3; i < parts.Length; i++)
        {
            if (!uint.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var part)) return null;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8 + (i - 3) * 4), part);
        }
        return bytes;
    }

    /// <summary>A value for an LDAP filter, so that nothing in it is read as part of the filter (RFC 4515).</summary>
    public static string FilterValue(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
            if (c is '\\' or '*' or '(' or ')' or '\0') sb.Append(CultureInfo.InvariantCulture, $"\\{(int)c:x2}");
            else sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Bytes for an LDAP filter.</summary>
    public static string FilterValue(byte[] value) => string.Concat(value.Select(b => $"\\{b:x2}"));

    /// <summary>FILETIME (100 ns since 1601) as string, e.g. lastLogonTimestamp / pwdLastSet. 0 and "never" map to null.</summary>
    public static DateTimeOffset? FileTime(string? raw)
    {
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ft)) return null;
        if (ft <= 0 || ft == long.MaxValue) return null;
        try { return new DateTimeOffset(DateTime.FromFileTimeUtc(ft)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Generalized time ("20241201123000.0Z") → UTC.</summary>
    public static DateTimeOffset? GeneralizedTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().TrimEnd('Z');
        var dot = s.IndexOf('.');
        if (dot > 0) s = s[..dot];
        return DateTime.TryParseExact(s, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? new DateTimeOffset(d, TimeSpan.Zero) : null;
    }

    public static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    public static bool IsDisabled(string? userAccountControl) =>
        long.TryParse(userAccountControl, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uac) && (uac & 0x2) != 0;

    /// <summary>Splits a DN into RDNs, honouring backslash escapes ("CN=Doe\, John,OU=x").</summary>
    public static IReadOnlyList<string> SplitDn(string dn)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < dn.Length; i++)
        {
            var c = dn[i];
            if (c == '\\' && i + 1 < dn.Length) { sb.Append(c).Append(dn[++i]); continue; }
            if (c == ',') { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(c);
        }
        if (sb.Length > 0) parts.Add(sb.ToString().Trim());
        return parts;
    }

    /// <summary>Container path without the object's own RDN, lowercase ("ou=clients,dc=corp,dc=example,dc=ch").</summary>
    public static string? OuPath(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;
        var parts = SplitDn(dn);
        return parts.Count < 2 ? null : string.Join(',', parts.Skip(1)).ToLowerInvariant();
    }

    /// <summary>DNS domain from the DC components ("corp.example.ch").</summary>
    public static string? Domain(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;
        var dcs = SplitDn(dn).Where(p => p.StartsWith("dc=", StringComparison.OrdinalIgnoreCase)).Select(p => p[3..]).ToList();
        return dcs.Count == 0 ? null : string.Join('.', dcs).ToLowerInvariant();
    }
}
