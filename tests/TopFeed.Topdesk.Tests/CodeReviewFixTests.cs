using System.Text;
using MailKit.Security;
using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Topdesk.Tests;

public class CodeReviewFixTests
{
    [Fact]
    public void Asset_list_query_includes_status_and_modification_date()
    {
        var q = Uri.UnescapeDataString(TopdeskClient.BuildAssetListQuery("tpl-1", false, ["serial"], null, 0, 50));
        Assert.Contains("fields=name,archived,serial,@status,modificationDate", q);
    }

    [Fact]
    public void Incident_payload_caps_encoded_html_at_20000_chars_without_splitting_entities_or_breaks()
    {
        // Every '<' expands to "&lt;" (4 chars) and '\n' to "<br>" (4 chars).
        var raw = string.Join('\n', Enumerable.Repeat("<<<>>>&&&\"\"\"", 1000));
        var payload = TopdeskClient.BuildIncidentPayload(new TopdeskIncidentRequest("Brief", raw, null, null, null));
        var html = payload["request"]!.GetValue<string>();

        Assert.True(html.Length <= 20_000, $"Expected <= 20000 chars, got {html.Length}");
        // Must not end mid-entity (&lt without ;) or mid-tag (<br without >).
        var lastAmp = html.LastIndexOf('&');
        if (lastAmp >= 0) Assert.True(html.IndexOf(';', lastAmp) > lastAmp, "Truncated inside HTML entity");
        var lastLt = html.LastIndexOf('<');
        if (lastLt >= 0) Assert.True(html.IndexOf('>', lastLt) > lastLt, "Truncated inside <br> tag");
    }

    [Fact]
    public void Incident_notifier_preserves_attachment_notice_when_text_body_is_huge()
    {
        var notifier = new TopdeskIncidentNotifier();
        var huge = new string('x', 25_000);
        var msg = new NotificationMessage(
            AlertType.UnknownDevice,
            "Digest",
            "<p>html</p>",
            huge,
            ["ops@example.ch"],
            [("report.csv", Encoding.UTF8.GetBytes("a,b"), "text/csv")]);

        var req = notifier.BuildRequest(msg, new TopdeskIncidentOptions());

        Assert.True(req.Request.Length <= 20_000);
        Assert.Contains("1 attachment(s) not transferred to TOPdesk (report.csv)", req.Request);
    }

    [Fact]
    public void Throttle_rejects_non_finite_rates_and_registry_replaces_changed_config()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopdeskRequestThrottle(double.PositiveInfinity, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopdeskRequestThrottle(double.NaN, 4));

        using var registry = new TopdeskThrottleRegistry();
        var cfg1 = TestConfig.Topdesk(new() { ["requestsPerSecond"] = "2", ["maxConcurrency"] = "2" });
        var cfg2 = TestConfig.Topdesk(new() { ["requestsPerSecond"] = "4", ["maxConcurrency"] = "3" });
        var t1 = registry.Get(cfg1);
        var t2 = registry.Get(cfg2);
        Assert.NotSame(t1, t2);
        Assert.Equal(4, t2.RequestsPerSecond);
        Assert.Equal(3, t2.MaxConcurrency);
    }

    [Fact]
    public void Smtp_port_465_uses_implicit_ssl_even_when_starttls_is_default_true()
    {
        Assert.Equal(SecureSocketOptions.SslOnConnect, SmtpEmailSender.SecurityFor(new SmtpSettings { Host = "mail", Port = 465, StartTls = true }));
        Assert.Equal(SecureSocketOptions.StartTls, SmtpEmailSender.SecurityFor(new SmtpSettings { Host = "mail", Port = 587, StartTls = true }));
        Assert.Equal(SecureSocketOptions.None, SmtpEmailSender.SecurityFor(new SmtpSettings { Host = "mail", Port = 25, StartTls = false }));
    }
}
