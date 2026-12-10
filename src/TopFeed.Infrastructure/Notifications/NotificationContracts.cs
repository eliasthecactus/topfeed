using TopFeed.Core.Alerts;

namespace TopFeed.Infrastructure.Notifications;

/// <summary>One message (single alert or digest) to deliver through one channel.</summary>
public sealed record NotificationMessage(
    AlertType Type,
    string Subject,
    string HtmlBody,
    string TextBody,
    IReadOnlyList<string> Recipients,
    IReadOnlyList<(string FileName, byte[] Content, string ContentType)>? Attachments = null);

public sealed record SmtpSettings
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 587;
    public bool StartTls { get; init; } = true;
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = "topfeed@example.ch";
}

public interface IEmailSender
{
    Task SendAsync(NotificationMessage message, SmtpSettings smtp, CancellationToken ct);
}
