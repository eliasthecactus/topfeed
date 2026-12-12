using TopFeed.Core.Alerts;
using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Sends open alerts (spec 9): immediate types one by one, the others as a daily digest per recipient group, and the
/// first evaluation of a type as a one-time baseline report. Channels per type: e-mail, TOPdesk incident or both.
/// </summary>
public sealed class NotificationDispatcher(IEmailSender email, NotificationRenderer renderer, TopdeskIncidentNotifier incidents, SecretProtector protector)
    : INotificationDispatcher
{
    private const string StateKey = "notification_state";

    private sealed record State(DateOnly? LastDigest, DateOnly? LastDigestPlanned);

    public async Task<string> DispatchAsync(TopFeedDbContext db, ActionDispatcher actions, ITopdeskClient topdesk, NotificationConfig cfg,
        DateTimeOffset now, CancellationToken ct)
    {
        var smtp = new SmtpSettings
        {
            Host = cfg.SmtpHost, Port = cfg.SmtpPort, StartTls = cfg.SmtpStartTls, Username = cfg.SmtpUsername,
            Password = protector.Unprotect(cfg.SmtpPasswordProtected), From = cfg.SmtpFrom,
        };
        var incidentOptions = new TopdeskIncidentOptions
        {
            Category = cfg.IncidentCategory, OperatorGroup = cfg.IncidentOperatorGroup, CallerEmail = cfg.IncidentCallerEmail,
        };
        // Alerts of a type this version no longer knows are left alone instead of stopping all notifications.
        var open = (await db.Alerts.Where(a => a.Status == "open").ToListAsync(ct)).Where(a => Enum.TryParse<AlertType>(a.Type, out _)).ToList();
        int immediate = 0, digests = 0, baselines = 0;
        var noRecipients = new SortedSet<string>(StringComparer.Ordinal);

        AlertTypeConfig TypeCfg(string type) => cfg.TypeConfig(Enum.Parse<AlertType>(type));
        IReadOnlyList<string> Recipients(string group) => cfg.RecipientGroups.TryGetValue(group, out var l) ? l : [];
        static AlertCandidate ToCandidate(AlertEntity a) =>
            new(Enum.Parse<AlertType>(a.Type), a.DedupKey, a.Title, a.Details, a.DeviceId);
        // Grouped messages (baseline, digest) go per recipient group and channel, so every type keeps its own channel.
        (string Group, AlertChannel Channel) Route(AlertEntity a) => (TypeCfg(a.Type).RecipientGroup, TypeCfg(a.Type).Channel);

        // Returns (Sent, Failed, Dry) across the configured channel(s). incidentId receives the TOPdesk incident number.
        async Task<(bool Sent, bool Failed, bool Dry)> SendAsync(NotificationMessage msg, AlertChannel channel, string group, string target, Action<string>? incidentId = null)
        {
            var sent = false;
            var failed = false;
            var dry = false;
            if (channel is AlertChannel.Email or AlertChannel.Both)
            {
                // An empty group is reported in the run summary (and on the Notifications page), not as a failed write every run.
                if (msg.Recipients.Count == 0) noRecipients.Add(group);
                else
                {
                    var failedBefore = actions.Failed;
                    var plannedBefore = actions.Planned;
                    var ok = await actions.RunAsync(new PlannedAction(WriteKind.Email, string.Join(", ", msg.Recipients), msg.Subject, null, msg.TextBody, target),
                        () => email.SendAsync(msg, smtp, ct), ct: ct);
                    sent |= ok;
                    failed |= actions.Failed > failedBefore;
                    dry |= actions.Planned > plannedBefore;
                }
            }
            if (channel is AlertChannel.TopdeskIncident or AlertChannel.Both)
            {
                var failedBefore = actions.Failed;
                var plannedBefore = actions.Planned;
                var ok = await actions.RunAsync(new PlannedAction(WriteKind.TopdeskIncident, "TOPdesk incident", msg.Subject, null, msg.TextBody, target),
                    async () =>
                    {
                        var number = await incidents.SendAsync(topdesk, msg, incidentOptions, ct);
                        incidentId?.Invoke(number);
                    }, ct: ct);
                sent |= ok;
                failed |= actions.Failed > failedBefore;
                dry |= actions.Planned > plannedBefore;
            }
            return (sent, failed, dry);
        }

        // 1. Baseline reports: one per recipient group and channel, listing all baseline items not reported yet.
        foreach (var group in open.Where(a => a.Baseline && a.LastSentAt is null && TypeCfg(a.Type).Channel != AlertChannel.Off).GroupBy(Route))
        {
            var items = group.Select(ToCandidate).ToList();
            var msg = renderer.RenderDigest("Baseline report (one-time cleanup list)", items, [], Recipients(group.Key.Group), now);
            var r = await SendAsync(msg, group.Key.Channel, group.Key.Group, $"baseline:{group.Key.Group}");
            if (r.Sent && !r.Failed)
                foreach (var a in group) a.LastSentAt = now;
            baselines++;
        }

        // 2. Immediate types, with re-notify interval.
        foreach (var a in open.Where(a => !a.Baseline && !TypeCfg(a.Type).Digest && TypeCfg(a.Type).Channel != AlertChannel.Off && DueForSend(a, now)))
        {
            var tc = TypeCfg(a.Type);
            var alert = a;
            var r = await SendAsync(renderer.RenderAlert(ToCandidate(a), Recipients(tc.RecipientGroup), now), tc.Channel, tc.RecipientGroup, a.DedupKey,
                number => alert.TopdeskIncidentId = number);
            if (r.Sent && !r.Failed)
                a.LastSentAt = now;
            immediate++;
        }

        // 3. Daily digest at the configured local hour, once per day.
        var state = Json.TryRead<State>((await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct))?.ValueJson) ?? new State(null, null);
        var local = TimeZoneInfo.ConvertTime(now, LocalTime.Zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var digestDue = local.Hour >= cfg.DigestHourLocal && state.LastDigest != today && state.LastDigestPlanned != today;
        if (digestDue)
        {
            var anySent = false;
            var anyFailed = false;
            var anyDry = false;
            var digestTypes = open.Where(a => !a.Baseline && TypeCfg(a.Type).Digest && TypeCfg(a.Type).Channel != AlertChannel.Off).ToList();
            foreach (var group in digestTypes.GroupBy(Route))
            {
                var fresh = group.Where(a => a.LastSentAt is null).Select(ToCandidate).ToList();
                if (fresh.Count == 0) continue;
                var counts = group.GroupBy(a => Enum.Parse<AlertType>(a.Type)).Select(g => new DigestOpenCount(g.Key,
                    g.Count(a => now - a.FirstRaisedAt < TimeSpan.FromDays(7)),
                    g.Count(a => now - a.FirstRaisedAt >= TimeSpan.FromDays(7) && now - a.FirstRaisedAt < TimeSpan.FromDays(30)),
                    g.Count(a => now - a.FirstRaisedAt >= TimeSpan.FromDays(30)))).ToList();
                var msg = renderer.RenderDigest("Daily digest", fresh, counts, Recipients(group.Key.Group), now);
                var r = await SendAsync(msg, group.Key.Channel, group.Key.Group, $"digest:{group.Key.Group}");
                if (r.Sent && !r.Failed) foreach (var a in group.Where(a => a.LastSentAt is null)) a.LastSentAt = now;
                anySent |= r.Sent;
                anyFailed |= r.Failed;
                anyDry |= r.Dry;
                digests++;
            }
            // Only record completion when nothing failed: transient SMTP/TOPdesk errors must retry in the next run.
            if (!anyFailed && (anySent || anyDry))
            {
                state = anySent ? state with { LastDigest = today } : state with { LastDigestPlanned = today };
                var se = await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct);
                if (se is null) db.Settings.Add(se = new SettingEntity { Key = StateKey });
                se.ValueJson = Json.Write(state);
                se.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(ct);
        return $"{baselines} baseline report(s), {immediate} immediate, {digests} digest(s)"
               + (noRecipients.Count > 0 ? $"; no e-mail sent to the empty recipient group(s) {string.Join(", ", noRecipients)}" : "");
    }

    private static bool DueForSend(AlertEntity a, DateTimeOffset now)
    {
        if (a.LastSentAt is null) return true;
        var interval = a.Type switch
        {
            nameof(AlertType.MatchConflict) => TimeSpan.FromDays(7),
            nameof(AlertType.GhostDevice) => TimeSpan.FromDays(30),
            nameof(AlertType.SyncFailure) => TimeSpan.FromHours(24),
            nameof(AlertType.CertificateExpiry) => TimeSpan.FromDays(7),
            _ => TimeSpan.MaxValue,
        };
        return interval != TimeSpan.MaxValue && now - a.LastSentAt.Value >= interval;
    }
}
