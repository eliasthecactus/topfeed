using System.Globalization;
using System.Net;
using System.Text;
using TopFeed.Core.Alerts;

namespace TopFeed.Infrastructure.Notifications;

/// <summary>Still-open items of one type, as counts in age buckets (spec 9.2 item 2).</summary>
public sealed record DigestOpenCount(AlertType Type, int Under7Days, int Days7To30, int Over30Days)
{
    public int Total => Under7Days + Days7To30 + Over30Days;
}

/// <summary>
/// Builds e-mail content for single alerts and digests. Every value that can originate from a source (titles, details,
/// hostnames, software names) is HTML-encoded; no links are built from untrusted data; the subject is stripped of control
/// characters (header injection). Only builds messages: the dry-run gate is applied by the caller.
/// </summary>
public sealed class NotificationRenderer
{
    public const int MaxItemsPerType = 25;
    public const int MaxSubjectLength = 200;
    private const string Product = "TopFeed";

    public NotificationMessage RenderAlert(AlertCandidate alert, IReadOnlyList<string> recipients, DateTimeOffset now)
    {
        var type = TypeKey(alert.Type);
        var subject = SanitizeSubject($"[{Product}] {type}: {alert.Title}");

        var html = new StringBuilder();
        HtmlHeader(html, $"{Product} alert: {type}");
        html.Append("<table style=\"border-collapse:collapse\">");
        Row(html, "Type", type);
        Row(html, "Title", alert.Title);
        Row(html, "Details", alert.Details);
        if (alert.DeviceId is { } id) Row(html, "Device ID", id.ToString());
        Row(html, "Detected", now.ToString("dd.MM.yyyy HH.mm 'Uhr' (zzz)", CultureInfo.InvariantCulture));
        html.Append("</table>");
        HtmlFooter(html);

        var text = new StringBuilder();
        text.AppendLine($"{Product} alert: {type}").AppendLine();
        text.AppendLine($"Title:    {OneLine(alert.Title)}");
        text.AppendLine($"Details:  {alert.Details}");
        if (alert.DeviceId is { } id2) text.AppendLine($"Device:   {id2}");
        text.AppendLine($"Detected: {now.ToString("dd.MM.yyyy HH.mm", CultureInfo.InvariantCulture)} Uhr");
        TextFooter(text);

        return new NotificationMessage(alert.Type, subject, html.ToString(), text.ToString(), recipients);
    }

    /// <summary>
    /// Digest grouped by type: at most <see cref="MaxItemsPerType"/> new items listed per type; for larger types the rest
    /// is given as a count and the complete list of that type is attached as CSV. Open items appear only as counts.
    /// <see cref="NotificationMessage.Type"/> is the single type of the digest, or the first type (enum order) if mixed.
    /// </summary>
    public NotificationMessage RenderDigest(string digestName, IReadOnlyList<AlertCandidate> newItems, IReadOnlyList<DigestOpenCount> openCounts,
        IReadOnlyList<string> recipients, DateTimeOffset now)
    {
        var groups = newItems.GroupBy(a => a.Type).OrderBy(g => g.Key).ToList();
        var allTypes = groups.Select(g => g.Key).Concat(openCounts.Select(o => o.Type)).Distinct().OrderBy(t => t).ToList();
        var primary = allTypes.Count > 0 ? allTypes[0] : AlertType.Anomaly;
        var date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var attachments = new List<(string FileName, byte[] Content, string ContentType)>();

        var summary = groups.Count == 0 ? "no new items" : string.Join(", ", groups.Select(g => $"{g.Count()} {TypeKey(g.Key)}"));
        var subject = SanitizeSubject($"[{Product}] {digestName}: {summary}");

        var html = new StringBuilder();
        var text = new StringBuilder();
        HtmlHeader(html, $"{Product} {digestName}");
        html.Append("<p>").Append(Enc(now.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture))).Append("</p>");
        text.AppendLine($"{Product} {OneLine(digestName)}, {now.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}").AppendLine();

        if (groups.Count == 0)
        {
            html.Append("<p>No new items.</p>");
            text.AppendLine("No new items.").AppendLine();
        }

        foreach (var g in groups)
        {
            var items = g.ToList();
            var key = TypeKey(g.Key);
            html.Append("<h3>").Append(Enc(key)).Append(": ").Append(items.Count).Append(" new</h3>");
            html.Append("<table style=\"border-collapse:collapse\"><tr><th align=\"left\">Title</th><th align=\"left\">Details</th></tr>");
            text.AppendLine($"== {key}: {items.Count} new ==");
            foreach (var a in items.Take(MaxItemsPerType))
            {
                html.Append("<tr><td style=\"padding:2px 8px 2px 0\">").Append(Enc(a.Title)).Append("</td><td style=\"padding:2px 0\">")
                    .Append(Enc(a.Details)).Append("</td></tr>");
                text.AppendLine($"- {OneLine(a.Title)}: {OneLine(a.Details)}");
            }
            html.Append("</table>");
            if (items.Count > MaxItemsPerType)
            {
                var file = $"topfeed-{key}-{date}.csv";
                attachments.Add((file, BuildCsv(items), "text/csv"));
                var rest = items.Count - MaxItemsPerType;
                html.Append("<p>... and ").Append(rest).Append(" more. Complete list in the attachment ").Append(Enc(file)).Append(".</p>");
                text.AppendLine($"... and {rest} more. Complete list in the attachment {file}.");
            }
            text.AppendLine();
        }

        if (openCounts.Count > 0)
        {
            html.Append("<h3>Still open</h3><table style=\"border-collapse:collapse\"><tr><th align=\"left\">Type</th><th>Total</th><th>&lt; 7 d</th><th>7-30 d</th><th>&gt; 30 d</th></tr>");
            text.AppendLine("== Still open ==");
            foreach (var o in openCounts.OrderBy(o => o.Type))
            {
                html.Append("<tr><td style=\"padding:2px 8px 2px 0\">").Append(Enc(TypeKey(o.Type))).Append("</td>")
                    .Append(Td(o.Total)).Append(Td(o.Under7Days)).Append(Td(o.Days7To30)).Append(Td(o.Over30Days)).Append("</tr>");
                text.AppendLine($"- {TypeKey(o.Type)}: {o.Total} (< 7 d: {o.Under7Days}, 7-30 d: {o.Days7To30}, > 30 d: {o.Over30Days})");
            }
            html.Append("</table>");
            text.AppendLine();
        }

        HtmlFooter(html);
        TextFooter(text);
        return new NotificationMessage(primary, subject, html.ToString(), text.ToString(), recipients, attachments.Count > 0 ? attachments : null);

        static string Td(int n) => $"<td align=\"right\" style=\"padding:2px 8px\">{n.ToString(CultureInfo.InvariantCulture)}</td>";
    }

    /// <summary>CSV (UTF-8 with BOM, semicolon-free RFC 4180 quoting) with formula-injection protection.</summary>
    public static byte[] BuildCsv(IEnumerable<AlertCandidate> items)
    {
        var sb = new StringBuilder();
        sb.Append("type,title,details,device_id,dedup_key\r\n");
        foreach (var a in items)
        {
            sb.Append(Csv(TypeKey(a.Type))).Append(',').Append(Csv(a.Title)).Append(',').Append(Csv(a.Details)).Append(',')
              .Append(Csv(a.DeviceId?.ToString() ?? "")).Append(',').Append(Csv(a.DedupKey)).Append("\r\n");
        }
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        return [.. preamble, .. body];
    }

    internal static string Csv(string value)
    {
        // Spreadsheet formula injection: neutralise leading = + - @ tab CR.
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    /// <summary>alert type in the snake_case form used in the spec and admin UI (e.g. <c>unknown_device</c>).</summary>
    public static string TypeKey(AlertType type)
    {
        var name = type.ToString();
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(name[i]));
        }
        return sb.ToString();
    }

    /// <summary>Single line, no control characters, collapsed whitespace, max <see cref="MaxSubjectLength"/> characters.</summary>
    public static string SanitizeSubject(string subject)
    {
        var s = OneLine(subject);
        return s.Length <= MaxSubjectLength ? s : s[..(MaxSubjectLength - 3)] + "...";
    }

    private static string OneLine(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var c in s)
        {
            var ws = char.IsControl(c) || char.IsWhiteSpace(c); // includes U+2028/U+2029/U+0085
            if (ws) { if (!space && sb.Length > 0) sb.Append(' '); space = true; }
            else { sb.Append(c); space = false; }
        }
        return sb.ToString().TrimEnd();
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private static void Row(StringBuilder html, string label, string value) =>
        html.Append("<tr><th align=\"left\" style=\"padding:2px 12px 2px 0\">").Append(Enc(label)).Append("</th><td>")
            .Append(Enc(value).Replace("\n", "<br>")).Append("</td></tr>");

    private static void HtmlHeader(StringBuilder html, string title) =>
        html.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>").Append(Enc(title))
            .Append("</title></head><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px\"><h2>").Append(Enc(title)).Append("</h2>");

    private static void HtmlFooter(StringBuilder html) =>
        html.Append("<p style=\"color:#666;font-size:12px\">Automatic message from TopFeed. Manage alerts and suppression in the TopFeed admin UI or via the TOPdesk field \"TopFeed: suppress alerts until\".</p></body></html>");

    private static void TextFooter(StringBuilder text) =>
        text.AppendLine("--").AppendLine("Automatic message from TopFeed. Manage alerts and suppression in the TopFeed admin UI or via the TOPdesk field \"TopFeed: suppress alerts until\".");
}
