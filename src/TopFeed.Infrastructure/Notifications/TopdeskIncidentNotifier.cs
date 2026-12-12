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
    public const int MaxRequestLength = 20_000;

    public TopdeskIncidentRequest BuildRequest(NotificationMessage message, TopdeskIncidentOptions options)
    {
        var brief = NotificationRenderer.SanitizeSubject(message.Subject);
        if (brief.Length > MaxBriefDescription) brief = brief[..(MaxBriefDescription - 3)] + "...";

        var suffix = message.Attachments is { Count: > 0 } att
            ? $"\n\n{att.Count} attachment(s) not transferred to TOPdesk ({string.Join(", ", att.Select(a => a.FileName))}). See the e-mail or the TopFeed alerts page."
            : "";
        var request = message.TextBody;
        if (request.Length + suffix.Length > MaxRequestLength)
        {
            const string marker = "\n\n[truncated, see TopFeed alerts page]";
            var budget = Math.Max(0, MaxRequestLength - marker.Length - suffix.Length);
            request = (request.Length > budget ? request[..budget] : request) + marker + suffix;
        }
        else
        {
            request += suffix;
        }

        return new TopdeskIncidentRequest(brief, request, Blank(options.CallerEmail), Blank(options.Category), Blank(options.OperatorGroup));
    }

    public Task<string> SendAsync(ITopdeskClient client, NotificationMessage message, TopdeskIncidentOptions options, CancellationToken ct) =>
        client.CreateIncidentAsync(BuildRequest(message, options), ct);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
