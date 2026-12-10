using System.Text;
using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Topdesk;
using MimeKit;

namespace TopFeed.Topdesk.Tests;

public class NotificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 13, 30, 0, TimeSpan.FromHours(1));
    private static readonly string[] Recipients = ["support@example.ch"];
    private readonly NotificationRenderer _renderer = new();

    private static AlertCandidate Alert(AlertType type, int i, string? title = null) =>
        new(type, $"{type}:{i}", title ?? $"nb-{i:0000}: unknown device", $"Seen by Intune {i} times", Guid.NewGuid());

    [Fact]
    public void Single_alert_encodes_untrusted_values_and_sanitizes_subject()
    {
        var alert = new AlertCandidate(AlertType.UnknownDevice, "k", "evil\r\nBcc: victim@example.com <script>alert(1)</script>",
            "Model <img src=x onerror=alert(1)> & \"quotes\"", null);
        var msg = _renderer.RenderAlert(alert, Recipients, Now);

        Assert.Equal(AlertType.UnknownDevice, msg.Type);
        Assert.DoesNotContain('\r', msg.Subject);
        Assert.DoesNotContain('\n', msg.Subject);
        Assert.StartsWith("[TopFeed] unknown_device: evil Bcc:", msg.Subject);
        Assert.DoesNotContain("<script>", msg.HtmlBody);
        Assert.DoesNotContain("<img", msg.HtmlBody);
        Assert.Contains("&lt;script&gt;", msg.HtmlBody);
        Assert.Contains("&amp; &quot;quotes&quot;", msg.HtmlBody);
        Assert.DoesNotContain("href", msg.HtmlBody);
        Assert.Contains("Model <img", msg.TextBody); // plain text keeps the raw value
        Assert.Null(msg.Attachments);
    }

    [Fact]
    public void Digest_caps_each_type_at_25_and_attaches_csv()
    {
        var items = Enumerable.Range(0, 30).Select(i => Alert(AlertType.UnknownDevice, i))
            .Concat(Enumerable.Range(0, 3).Select(i => Alert(AlertType.HardwareChange, i, $"pc-{i}: <b>disk</b> changed")))
            .ToList();
        var open = new[] { new DigestOpenCount(AlertType.UnknownDevice, 4, 2, 7), new DigestOpenCount(AlertType.DeviceInactive, 0, 1, 0) };

        var msg = _renderer.RenderDigest("Daily digest", items, open, Recipients, Now);

        Assert.Equal(AlertType.UnknownDevice, msg.Type);
        Assert.Equal("[TopFeed] Daily digest: 30 unknown_device, 3 hardware_change", msg.Subject);
        for (var i = 0; i < 25; i++) Assert.Contains($"nb-{i:0000}: unknown device", msg.HtmlBody);
        for (var i = 25; i < 30; i++) Assert.DoesNotContain($"nb-{i:0000}: unknown device", msg.HtmlBody);
        Assert.Contains("... and 5 more", msg.HtmlBody);
        Assert.Contains("... and 5 more", msg.TextBody);
        Assert.Contains("&lt;b&gt;disk&lt;/b&gt;", msg.HtmlBody);
        Assert.Contains("device_inactive", msg.HtmlBody);
        Assert.Contains("unknown_device: 13 (< 7 d: 4, 7-30 d: 2, > 30 d: 7)", msg.TextBody);

        var att = Assert.Single(msg.Attachments!);
        Assert.Equal("topfeed-unknown_device-2026-12-10.csv", att.FileName);
        Assert.Equal("text/csv", att.ContentType);
        var csv = Encoding.UTF8.GetString(att.Content).TrimStart('﻿');
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("type,title,details,device_id,dedup_key", lines[0]);
        Assert.Equal(31, lines.Length); // header + all 30 items of the type
    }

    [Fact]
    public void Digest_without_new_items_shows_open_counts_only()
    {
        var msg = _renderer.RenderDigest("Weekly digest", [], [new DigestOpenCount(AlertType.GhostDevice, 1, 0, 0)], Recipients, Now);
        Assert.Equal(AlertType.GhostDevice, msg.Type);
        Assert.Contains("no new items", msg.Subject);
        Assert.Contains("ghost_device", msg.HtmlBody);
        Assert.Null(msg.Attachments);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "\"'=HYPERLINK(\"\"http://x\"\")\"")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("plain", "plain")]
    public void Csv_cells_are_quoted_and_formula_safe(string input, string expected) =>
        Assert.Equal(expected, NotificationRenderer.Csv(input));

    [Fact]
    public void Type_keys_are_snake_case() =>
        Assert.Equal("security_posture_mismatch", NotificationRenderer.TypeKey(AlertType.SecurityPostureMismatch));

    [Fact]
    public void Mime_message_has_alternative_bodies_attachment_and_safe_headers()
    {
        var msg = new NotificationMessage(AlertType.UnknownDevice, "Subject\r\nX-Injected: yes", "<p>hi</p>", "hi",
            ["a@example.ch", "bad\r\nBcc: x@example.com", "not-an-address"],
            [("../evil/report.csv", Encoding.UTF8.GetBytes("a,b"), "text/csv")]);
        var mime = SmtpEmailSender.BuildMimeMessage(msg, new SmtpSettings { Host = "smtp", From = "topfeed@example.ch" }, out var skipped);

        Assert.Equal("Subject X-Injected: yes", mime.Subject);
        Assert.Null(mime.Headers["X-Injected"]);
        Assert.Equal(["a@example.ch"], mime.To.Mailboxes.Select(m => m.Address));
        Assert.Equal(2, skipped.Count);
        Assert.Equal("hi", mime.TextBody?.Trim());
        Assert.Equal("<p>hi</p>", mime.HtmlBody?.Trim());
        var attachment = Assert.Single(mime.Attachments.OfType<MimePart>());
        Assert.DoesNotContain("/", attachment.FileName);
        Assert.EndsWith("report.csv", attachment.FileName);
        Assert.Equal("auto-generated", mime.Headers["Auto-Submitted"]);
    }

    [Fact]
    public void Mime_message_without_valid_recipient_throws() =>
        Assert.Throws<InvalidOperationException>(() => SmtpEmailSender.BuildMimeMessage(
            new NotificationMessage(AlertType.Anomaly, "s", "h", "t", ["nope"]), new SmtpSettings { Host = "smtp" }, out _));

    [Fact]
    public async Task Incident_notifier_builds_request_and_sends_via_client()
    {
        var items = Enumerable.Range(0, 30).Select(i => Alert(AlertType.GhostDevice, i)).ToList();
        var msg = _renderer.RenderDigest("Weekly security digest with a rather long name for the subject line", items, [], ["sec@example.ch"], Now);
        var notifier = new TopdeskIncidentNotifier();
        var options = new TopdeskIncidentOptions { Category = "TopFeed", OperatorGroup = "Security", CallerEmail = " " };

        var request = notifier.BuildRequest(msg, options);
        Assert.True(request.BriefDescription.Length <= 80);
        Assert.Equal("TopFeed", request.Category);
        Assert.Equal("Security", request.OperatorGroup);
        Assert.Null(request.CallerEmail);
        Assert.Contains("1 attachment(s) not transferred", request.Request);

        var fake = new FakeTopdeskClient(TopFeed.Infrastructure.Fake.FakeFleet.Create(1, 10, Now));
        var number = await notifier.SendAsync(fake, msg, options, CancellationToken.None);
        var write = Assert.Single(fake.Writes);
        Assert.Equal(("incident", number), (write.Kind, write.Target));
        Assert.Equal("Security", write.Payload["operatorGroup"]);
    }
}
