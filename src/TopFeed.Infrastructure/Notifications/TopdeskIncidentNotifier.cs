using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Infrastructure.Notifications;

/// <summary>Where TOPdesk incidents created for notifications go (category / operator group: name or ID).</summary>
public sealed record TopdeskIncidentOptions
{
    public string? Category { get; init; }
    public string? OperatorGroup { get; init; }
    /// <summary>Caller e-mail (registered person). Empty: incident with the dynamic caller name "TopFeed".</summary>
    public string? CallerEmail { get; init; }
}

/// <summary>
/// Turns a <see cref="NotificationMessage"/> into a TOPdesk incident (spec 9.1 channel "TOPdesk incident"). Uses the plain
/// text body; HTML encoding for TOPdesk happens in the client. Only builds/sends: the dry-run gate is applied by the caller.
/// </summary>
public sealed class TopdeskIncidentNotifier
{
    public const int MaxBriefDescription = 80;
    /// <summary>Limit of the request text as TOPdesk gets it, which is after HTML encoding (see <see cref="TopdeskClient.EncodeIncidentHtml"/>).</summary>
    public const int MaxRequestLength = TopdeskClient.MaxIncidentRequestLength;
    private const string TruncationMarker = "\n\n[truncated, see TopFeed alerts page]";

    public TopdeskIncidentRequest BuildRequest(NotificationMessage message, TopdeskIncidentOptions options)
    {
        var brief = NotificationRenderer.SanitizeSubject(message.Subject);
        if (brief.Length > MaxBriefDescription) brief = brief[..(MaxBriefDescription - 3)] + "...";

        var suffix = message.Attachments is { Count: > 0 } att
            ? $"\n\n{att.Count} attachment(s) not transferred to TOPdesk ({string.Join(", ", att.Select(a => a.FileName))}). See the e-mail or the TopFeed alerts page."
            : "";
        // The client encodes the text for TOPdesk (entities, <br> for line breaks) and cuts what is over the limit at
        // the end. The budget is therefore counted on the encoded text, so the notices at the end survive.
        if (Encoded(suffix) > MaxRequestLength / 4)
            suffix = $"\n\n{message.Attachments!.Count} attachment(s) not transferred to TOPdesk. See the e-mail or the TopFeed alerts page.";
        var request = message.TextBody + suffix;
        if (Encoded(request) > MaxRequestLength)
        {
            var tail = TruncationMarker + suffix;
            var budget = MaxRequestLength - Encoded(tail);
            // Longest beginning of the body that fits: the encoded length only grows with the text, so bisect.
            int low = 0, high = message.TextBody.Length;
            while (low < high)
            {
                var mid = (low + high + 1) / 2;
                if (Encoded(message.TextBody[..mid]) <= budget) low = mid; else high = mid - 1;
            }
            // Not between the two halves of a character outside the BMP, nor between CR and LF.
            if (low > 0 && low < message.TextBody.Length && (char.IsHighSurrogate(message.TextBody[low - 1]) || (message.TextBody[low - 1] == '\r' && message.TextBody[low] == '\n'))) low--;
            request = message.TextBody[..low] + tail;
        }

        return new TopdeskIncidentRequest(brief, request, Blank(options.CallerEmail), Blank(options.Category), Blank(options.OperatorGroup));
    }

    public Task<string> SendAsync(ITopdeskClient client, NotificationMessage message, TopdeskIncidentOptions options, CancellationToken ct) =>
        client.CreateIncidentAsync(BuildRequest(message, options), ct);

    private static int Encoded(string text) => TopdeskClient.EncodeIncidentHtml(text).Length;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
