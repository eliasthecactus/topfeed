using System.Globalization;
using System.Text;

namespace TopFeed.Infrastructure.Sources.ActiveDirectory;

/// <summary>Conversions for AD attribute values.</summary>
public static class AdConvert
{
    /// <summary>objectGUID (16 bytes, little-endian first three groups as in <see cref="Guid(byte[])"/>) → lowercase string.</summary>
    public static string? ObjectGuid(byte[]? bytes) => bytes is { Length: 16 } ? new Guid(bytes).ToString("D") : null;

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
