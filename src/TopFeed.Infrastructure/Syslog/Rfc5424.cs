using System.Text;

namespace TopFeed.Infrastructure.Syslog;

/// <summary>Severities of RFC 5424, section 6.2.1.</summary>
public enum SyslogSeverity { Emergency = 0, Alert = 1, Critical = 2, Error = 3, Warning = 4, Notice = 5, Informational = 6, Debug = 7 }

/// <summary>What a message is about; the settings choose which kinds are sent.</summary>
public enum SyslogKind { Audit, Alert, Log, Test }

/// <summary>One message for the syslog server: <paramref name="Data"/> becomes its structured data.</summary>
public sealed record SyslogEvent(SyslogKind Kind, DateTimeOffset At, SyslogSeverity Severity, string Text, IReadOnlyList<KeyValuePair<string, string?>> Data)
{
    /// <summary>MSGID of the message.</summary>
    public string MsgId => Kind switch { SyslogKind.Audit => "audit", SyslogKind.Alert => "alert", SyslogKind.Log => "log", _ => "test" };

    /// <summary>The audit entry of a change of the syslog settings themselves: it goes to the old and the new server.</summary>
    public bool IsSyslogChange => Kind == SyslogKind.Audit && Value("area") == "settings" && Value("key") == Sync.SettingKeys.Syslog;

    internal string? Value(string name) => Data.FirstOrDefault(d => d.Key == name).Value;
}

/// <summary>
/// Writes messages in the syslog format of RFC 5424, for example
/// <c>&lt;133&gt;1 2026-12-21T13:30:00.000000Z topfeed-01 topfeed 1 audit [topfeed@32473 user="admin" area="settings"] admin changed settings: rules</c>.
/// </summary>
public static class Rfc5424
{
    public const string AppName = "topfeed";
    /// <summary>
    /// SD-ID of the structured data. Names with "@" are private; 32473 is the enterprise number that RFC 5612 sets aside
    /// for documentation, as TopFeed has none of its own.
    /// </summary>
    public const string SdId = "topfeed@32473";
    /// <summary>Over UDP, the size every receiver must accept (RFC 5426).</summary>
    public const int UdpMaxBytes = 2048;
    /// <summary>Over TCP and TLS; RFC 5425 receivers accept at least 2'048, rsyslog and syslog-ng 8 KiB by default.</summary>
    public const int StreamMaxBytes = 8192;

    /// <param name="facility">0 to 23, for example 16 for local0.</param>
    /// <param name="maxBytes">The message is cut to this many bytes (UTF-8): long values first, then the text.</param>
    public static byte[] Format(SyslogEvent e, int facility, string hostname, int procId, int maxBytes)
    {
        var pri = Math.Clamp(facility, 0, 23) * 8 + (int)e.Severity;
        var head = $"<{pri}>1 {e.At.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'} {Token(hostname, 255)} {AppName} {procId} {Token(e.MsgId, 32)} ";
        byte[] prefix;
        // Long values are cut more and more until the header leaves room for some text.
        for (var limit = 1024; ; limit /= 2)
        {
            prefix = Encoding.UTF8.GetBytes(head + StructuredData(e.Data, limit));
            if (prefix.Length + 64 <= maxBytes) break;
            if (limit <= 16) { prefix = Encoding.UTF8.GetBytes(head + "-"); break; }
        }
        var text = Encoding.UTF8.GetBytes(" " + Flat(e.Text));
        var room = Math.Max(0, maxBytes - prefix.Length);
        return [.. prefix, .. text.AsSpan(0, CutAt(text, room))];
    }

    /// <summary>The structured data element, or "-" without values. Values are cut at <paramref name="limit"/> characters.</summary>
    internal static string StructuredData(IReadOnlyList<KeyValuePair<string, string?>> data, int limit)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in data)
        {
            if (value is null) continue;
            var v = Flat(value);
            if (v.Length > limit) v = v[..limit] + "...";
            sb.Append(' ').Append(Token(name, 32).Replace("=", "").Replace("]", "").Replace("\"", "")).Append("=\"");
            foreach (var c in v)
            {
                if (c is '"' or '\\' or ']') sb.Append('\\');
                sb.Append(c);
            }
            sb.Append('"');
        }
        return sb.Length == 0 ? "-" : $"[{SdId}{sb}]";
    }

    /// <summary>A header field: printable US-ASCII only (others become "_"), "-" when empty.</summary>
    internal static string Token(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "-";
        var chars = s.Trim().Select(c => c is > ' ' and <= '~' ? c : '_').Take(max).ToArray();
        return new string(chars);
    }

    /// <summary>Line breaks and other control characters become spaces: one message is one line on every receiver.</summary>
    private static string Flat(string s)
    {
        var sb = new StringBuilder(s.Length);
        var inBreak = false;
        foreach (var c in s.Trim())
        {
            if (char.IsControl(c)) { if (!inBreak) sb.Append(' '); inBreak = true; }
            else { sb.Append(c); inBreak = false; }
        }
        return sb.ToString();
    }

    /// <summary>The length to keep of <paramref name="utf8"/> so that it fits <paramref name="room"/> without splitting a character.</summary>
    private static int CutAt(byte[] utf8, int room)
    {
        if (utf8.Length <= room) return utf8.Length;
        var n = room;
        while (n > 0 && (utf8[n] & 0xC0) == 0x80) n--;
        return n;
    }
}
