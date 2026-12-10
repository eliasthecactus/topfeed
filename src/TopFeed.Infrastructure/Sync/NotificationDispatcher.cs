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
    private static readonly TimeZoneInfo Zurich = FindZone();

    private sealed record State(DateOnly? LastDigest, DateOnly? LastDigestPlanned);

    public async Task<string> DispatchAsync(TopFeedDbContext db, ActionDispatcher actions, ITopdeskClient topdesk, NotificationConfig cfg,
        DateTimeOffset now, CancellationToken ct)
    {
        var smtp = new SmtpSettings
        {
            Host = cfg.SmtpHost, Port = cfg.SmtpPort, StartTls = cfg.SmtpStartTls, Username = cfg.SmtpUsername,
            Password = protector.Unprotect(cfg.SmtpPasswordProtected), From = cfg.SmtpFrom,
        };
        var incidentOptions = new TopdeskIncidentOptions { Category = cfg.IncidentCategory, OperatorGroup = cfg.IncidentOperatorGroup };
        var open = await db.Alerts.Where(a => a.Status == "open").ToListAsync(ct);
        int immediate = 0, digests = 0, baselines = 0;

        AlertTypeConfig TypeCfg(string type) =>
            !Enum.TryParse<AlertType>(type, out var t) ? new AlertTypeConfig()
            : cfg.Types.TryGetValue(t, out var c) ? c
            // Types added after the configuration was saved use their built-in default.
            : new NotificationConfig().Types.GetValueOrDefault(t) ?? new AlertTypeConfig();
        IReadOnlyList<string> Recipients(string group) => cfg.RecipientGroups.TryGetValue(group, out var l) ? l : [];
        static AlertCandidate ToCandidate(AlertEntity a) =>
            new(Enum.Parse<AlertType>(a.Type), a.DedupKey, a.Title, a.Details, a.DeviceId);

        async Task<bool> SendAsync(NotificationMessage msg, AlertTypeConfig tc, string target)
        {
            var ok = false;
            if (tc.Channel is AlertChannel.Email or AlertChannel.Both)
            {
                if (msg.Recipients.Count == 0)
                    db.PlannedActions.Add(new PlannedActionEntity { Kind = nameof(WriteKind.Email), Target = target, Summary = $"Not sent, no recipients: {msg.Subject}", Status = "Failed", Error = "recipient group is empty", CreatedAt = now });
                else
                    ok |= await actions.RunAsync(new PlannedAction(WriteKind.Email, string.Join(", ", msg.Recipients), msg.Subject, null, msg.TextBody, target),
                        () => email.SendAsync(msg, smtp, ct));
            }
            if (tc.Channel is AlertChannel.TopdeskIncident or AlertChannel.Both)
                ok |= await actions.RunAsync(new PlannedAction(WriteKind.TopdeskIncident, "TOPdesk incident", msg.Subject, null, msg.TextBody, target),
                    () => incidents.SendAsync(topdesk, msg, incidentOptions, ct));
            return ok;
        }

        // 1. Baseline reports: one per recipient group, listing all baseline items not reported yet.
        foreach (var group in open.Where(a => a.Baseline && a.LastSentAt is null).GroupBy(a => TypeCfg(a.Type).RecipientGroup))
        {
            var items = group.Select(ToCandidate).ToList();
            var msg = renderer.RenderDigest("Baseline report (one-time cleanup list)", items, [], Recipients(group.Key), now);
            if (await SendAsync(msg, TypeCfg(group.First().Type) with { Channel = AlertChannel.Email }, $"baseline:{group.Key}"))
                foreach (var a in group) a.LastSentAt = now;
            baselines++;
        }

        // 2. Immediate types, with re-notify interval.
        foreach (var a in open.Where(a => !a.Baseline && !TypeCfg(a.Type).Digest && DueForSend(a, now)))
        {
            var tc = TypeCfg(a.Type);
            if (await SendAsync(renderer.RenderAlert(ToCandidate(a), Recipients(tc.RecipientGroup), now), tc, a.DedupKey)) a.LastSentAt = now;
            immediate++;
        }

        // 3. Daily digest at the configured local hour, once per day.
        var state = Json.TryRead<State>((await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct))?.ValueJson) ?? new State(null, null);
        var local = TimeZoneInfo.ConvertTime(now, Zurich);
        var today = DateOnly.FromDateTime(local.DateTime);
        var digestDue = local.Hour >= cfg.DigestHourLocal && state.LastDigest != today && state.LastDigestPlanned != today;
        if (digestDue)
        {
            var anySent = false;
            var digestTypes = open.Where(a => !a.Baseline && TypeCfg(a.Type).Digest).ToList();
            foreach (var group in digestTypes.GroupBy(a => TypeCfg(a.Type).RecipientGroup))
            {
                var fresh = group.Where(a => a.LastSentAt is null).Select(ToCandidate).ToList();
                if (fresh.Count == 0) continue;
                var counts = group.GroupBy(a => Enum.Parse<AlertType>(a.Type)).Select(g => new DigestOpenCount(g.Key,
                    g.Count(a => now - a.FirstRaisedAt < TimeSpan.FromDays(7)),
                    g.Count(a => now - a.FirstRaisedAt >= TimeSpan.FromDays(7) && now - a.FirstRaisedAt < TimeSpan.FromDays(30)),
                    g.Count(a => now - a.FirstRaisedAt >= TimeSpan.FromDays(30)))).ToList();
                var msg = renderer.RenderDigest("Daily digest", fresh, counts, Recipients(group.Key), now);
                var sent = await SendAsync(msg, TypeCfg(group.First().Type), $"digest:{group.Key}");
                if (sent) foreach (var a in group.Where(a => a.LastSentAt is null)) a.LastSentAt = now;
                anySent |= sent;
                digests++;
            }
            state = anySent ? state with { LastDigest = today } : state with { LastDigestPlanned = today };
            var se = await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct);
            if (se is null) db.Settings.Add(se = new SettingEntity { Key = StateKey });
            se.ValueJson = Json.Write(state);
            se.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return $"{baselines} baseline report(s), {immediate} immediate, {digests} digest(s)";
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

    private static TimeZoneInfo FindZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
