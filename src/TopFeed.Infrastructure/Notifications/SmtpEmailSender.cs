using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace TopFeed.Infrastructure.Notifications;

/// <summary>
/// Sends notifications via SMTP with MailKit (STARTTLS by default, optional authentication). Headers are built through
/// MimeKit and the subject is sanitized, so untrusted values cannot inject headers. Only sends: the dry-run gate is
/// applied by the caller.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly ILogger _logger;
    private readonly Func<ISmtpClient> _clientFactory;

    public SmtpEmailSender(ILogger<SmtpEmailSender>? logger = null) : this(logger, null) { }

    /// <param name="clientFactory">Test seam; defaults to a real MailKit <see cref="SmtpClient"/>.</param>
    public SmtpEmailSender(ILogger<SmtpEmailSender>? logger, Func<ISmtpClient>? clientFactory)
    {
        _logger = logger ?? NullLogger<SmtpEmailSender>.Instance;
        _clientFactory = clientFactory ?? (() => new SmtpClient());
    }

    /// <summary>Optional TLS validation (system store plus the CA certificates uploaded in the admin UI).</summary>
    public System.Net.Security.RemoteCertificateValidationCallback? CertificateValidation { get; init; }

    public async Task SendAsync(NotificationMessage message, SmtpSettings smtp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(smtp.Host)) throw new InvalidOperationException("SMTP host is not configured.");
        var mime = BuildMimeMessage(message, smtp, out var skipped);
        foreach (var r in skipped) _logger.LogWarning("Skipping invalid notification recipient address ({Length} characters)", r.Length);

        using var client = _clientFactory();
        if (client is SmtpClient realClient) realClient.Timeout = 30_000;
        if (CertificateValidation is not null) client.ServerCertificateValidationCallback = CertificateValidation;
        // Port 465 uses implicit TLS (SslOnConnect), even when StartTls stays at its default true.
        var security = SecurityFor(smtp);
        if (security == SecureSocketOptions.None)
            _logger.LogWarning("SMTP connection to {Host}:{Port} is not encrypted", smtp.Host, smtp.Port);

        await client.ConnectAsync(smtp.Host, smtp.Port, security, ct).ConfigureAwait(false);
        var sent = false;
        try
        {
            if (!string.IsNullOrEmpty(smtp.Username))
                await client.AuthenticateAsync(smtp.Username, smtp.Password ?? "", ct).ConfigureAwait(false);
            await client.SendAsync(new MailKit.SendRequest(mime), ct).ConfigureAwait(false);
            sent = true;
            _logger.LogInformation("Sent {Type} notification to {Count} recipient(s)", message.Type, mime.To.Count);
        }
        finally
        {
            try
            {
                using var disconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.DisconnectAsync(sent, disconnectCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SMTP disconnect after send failed");
            }
        }
    }

    /// <summary>TLS mode for the given SMTP settings. Port 465 always uses implicit TLS.</summary>
    public static SecureSocketOptions SecurityFor(SmtpSettings smtp) =>
        smtp.Port == 465 ? SecureSocketOptions.SslOnConnect : smtp.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;

    /// <summary>Builds the MIME message (HTML + plain-text alternative + attachments). Invalid recipients are skipped.</summary>
    public static MimeMessage BuildMimeMessage(NotificationMessage message, SmtpSettings smtp, out IReadOnlyList<string> skippedRecipients)
    {
        var mime = new MimeMessage();
        mime.From.Add(ParseAddress(smtp.From)
            ?? throw new InvalidOperationException("The SMTP sender address (From) is not a valid e-mail address. It needs the form name@domain."));
        var skipped = new List<string>();
        foreach (var r in message.Recipients)
        {
            if (ParseAddress(r) is { } addr) mime.To.Add(addr);
            else skipped.Add(r);
        }
        if (mime.To.Count == 0) throw new InvalidOperationException("Notification has no valid recipient (an address needs the form name@domain).");

        mime.Subject = NotificationRenderer.SanitizeSubject(message.Subject);
        mime.Headers.Add("Auto-Submitted", "auto-generated");

        var body = new BodyBuilder { HtmlBody = message.HtmlBody, TextBody = message.TextBody };
        foreach (var (fileName, content, contentType) in message.Attachments ?? [])
            body.Attachments.Add(SafeFileName(fileName), content, ContentType.Parse(contentType));
        mime.Body = body.ToMessageBody();
        skippedRecipients = skipped;
        return mime;
    }

    /// <summary>MimeKit accepts "name" without a domain by default; a mail server would refuse or misroute such an address.</summary>
    private static readonly ParserOptions StrictAddresses = new() { AllowAddressesWithoutDomain = false };

    /// <summary>One mailbox (optionally with a display name) with local part and domain, or null. Never throws.</summary>
    internal static MailboxAddress? ParseAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\r', '\n']) >= 0) return null;
        if (!MailboxAddress.TryParse(StrictAddresses, value.Trim(), out var address)) return null;
        var at = address.Address.LastIndexOf('@');
        return at > 0 && at < address.Address.Length - 1 ? address : null;
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':']).ToHashSet();
        var s = new string(name.Where(c => !char.IsControl(c)).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return s.Length == 0 ? "attachment" : s.Length > 100 ? s[..100] : s;
    }
}
