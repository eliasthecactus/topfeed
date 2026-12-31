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
    public const string StateKey = "notification_state";

    /// <param name="PlannedUnder">The dry run setup under which <paramref name="LastDigestPlanned"/> was recorded.</param>
    private sealed record State(DateOnly? LastDigest, DateOnly? LastDigestPlanned, string? PlannedUnder = null);

    public async Task<string> DispatchAsync(TopFeedDbContext db, ActionDispatcher actions, ITopdeskClient topdesk, NotificationConfig cfg,
        DateTimeOffset now, CancellationToken ct)
    {
        // A password the data protection keys no longer open (keys lost or replaced, say after a restore) fails the
        // e-mails with that reason; it does not stop the TOPdesk incidents or the run.
        string? password = null, unreadable = null;
        try { password = protector.Unprotect(cfg.SmtpPasswordProtected); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            unreadable = "The SMTP password cannot be read with the current data protection keys. Enter it again on the Notifications page.";
        }
        var smtp = new SmtpSettings
        {
            Host = cfg.SmtpHost, Port = cfg.SmtpPort, StartTls = cfg.SmtpStartTls, Username = cfg.SmtpUsername,
            Password = password, From = cfg.SmtpFrom,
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
        var devices = (await db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted && r.DeviceId != null)
            .Select(r => new { r.DeviceId, r.IntegrationId }).Distinct().ToListAsync(ct))
            .ToLookup(r => r.DeviceId, r => r.IntegrationId);
        var clusters = (await (from r in db.SourceRecords where !r.IsDeleted
            join c in db.UnknownClusters on r.ClusterId equals c.Id
            where !c.Resolved select new { c.ClusterKey, r.IntegrationId }).Distinct().ToListAsync(ct))
            .ToLookup(r => "unknown:" + r.ClusterKey, r => r.IntegrationId);
        var sources = await db.Integrations.Select(i => i.Id).ToListAsync(ct);
        string[] Causes(AlertEntity a)
        {
            var ids = devices[a.DeviceId].Concat(clusters[a.DedupKey]).ToHashSet();
            if (a.Type == nameof(AlertType.AgentApprovalPending)) ids.Add(PushIngest.IntegrationId);
            if (a.Type == nameof(AlertType.Anomaly)) ids.UnionWith(sources);
            if (a.Type is "MatchConflict" or "HostnameUncorroborated" or "SyncFailure" or "HardwareChange")
            {
                if (a.DedupKey.Split(':') is [_, var source, ..]) ids.Add(source);
                else ids.UnionWith(sources);
            }
            return ids.Order().ToArray();
        }
        var causes = open.ToDictionary(a => a.Id, Causes);
        (string Group, AlertChannel Channel, string? Done, bool Held) Route(AlertEntity a) =>
            (TypeCfg(a.Type).RecipientGroup, TypeCfg(a.Type).Channel, a.SentChannels,
                causes[a.Id].Any(actions.SourceHeld));

        // Sends over the configured channel(s), skipping those in `done` (already delivered in an earlier run).
        // Returns the channels delivered now, whether one failed and whether one was held back by dry run.
        // incidentId receives the TOPdesk incident number.
        async Task<(HashSet<AlertChannel> Delivered, bool Failed, bool Dry)> SendAsync(NotificationMessage msg, AlertChannel channel, string group, string target,
            IEnumerable<AlertEntity> batch, Action<string>? incidentId = null)
        {
            var done = Done(batch);
            var ids = batch.SelectMany(a => causes[a.Id]).Distinct().ToList();
            var delivered = new HashSet<AlertChannel>();
            var failed = false;
            var dry = false;
            if (channel is AlertChannel.Email or AlertChannel.Both && !done.Contains(AlertChannel.Email))
            {
                // An empty group is reported in the run summary (and on the Notifications page), not as a failed write every run.
                if (msg.Recipients.Count == 0) noRecipients.Add(group);
                else
                {
                    var failedBefore = actions.Failed;
                    var plannedBefore = actions.Planned;
                    var ok = await actions.RunAsync(new PlannedAction(WriteKind.Email, string.Join(", ", msg.Recipients), msg.Subject, null, msg.TextBody, target, CausingIntegrations: ids),
                        () => unreadable is null ? email.SendAsync(msg, smtp, ct) : throw new InvalidOperationException(unreadable), ct: ct);
                    if (ok) delivered.Add(AlertChannel.Email);
                    failed |= actions.Failed > failedBefore;
                    dry |= actions.Planned > plannedBefore;
                }
            }
            if (channel is AlertChannel.TopdeskIncident or AlertChannel.Both && !done.Contains(AlertChannel.TopdeskIncident))
            {
                var failedBefore = actions.Failed;
                var plannedBefore = actions.Planned;
                var ok = await actions.RunAsync(new PlannedAction(WriteKind.TopdeskIncident, "TOPdesk incident", msg.Subject, null, msg.TextBody, target, CausingIntegrations: ids),
                    async () =>
                    {
                        var number = await incidents.SendAsync(topdesk, msg, incidentOptions, ct);
                        incidentId?.Invoke(number);
                    }, ct: ct);
                if (ok) delivered.Add(AlertChannel.TopdeskIncident);
                failed |= actions.Failed > failedBefore;
                dry |= actions.Planned > plannedBefore;
            }
            return (delivered, failed, dry);
        }

        // Channels already delivered for all of these alerts (only those are skipped for a grouped message).
        static IReadOnlySet<AlertChannel> Done(IEnumerable<AlertEntity> alerts)
        {
            HashSet<AlertChannel>? common = null;
            foreach (var a in alerts)
            {
                var mine = (a.SentChannels ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(c => Enum.TryParse<AlertChannel>(c, out var ch) ? ch : (AlertChannel?)null).OfType<AlertChannel>().ToHashSet();
                if (common is null) common = mine; else common.IntersectWith(mine);
            }
            return common ?? [];
        }

        // Complete when nothing failed: the notification counts as sent. Otherwise remember what got through, so only the
        // failed channel is tried again in the next run (and nothing is sent twice).
        static void Record(IEnumerable<AlertEntity> alerts, (HashSet<AlertChannel> Delivered, bool Failed, bool Dry) r, DateTimeOffset now)
        {
            foreach (var a in alerts)
            {
                if (!r.Failed && !r.Dry)
                {
                    if (r.Delivered.Count > 0 || a.SentChannels is not null) { a.LastSentAt = now; a.SentChannels = null; }
                    continue;
                }
                if (r.Delivered.Count == 0) continue;
                var all = (a.SentChannels ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Concat(r.Delivered.Select(c => c.ToString())).Distinct();
                a.SentChannels = string.Join(",", all);
            }
        }

        // 1. Baseline reports: one per recipient group and channel, listing all baseline items not reported yet.
        foreach (var group in open.Where(a => a.Baseline && a.LastSentAt is null && TypeCfg(a.Type).Channel != AlertChannel.Off).GroupBy(Route))
        {
            var items = group.Select(ToCandidate).ToList();
            var msg = renderer.RenderDigest("Baseline report (one-time cleanup list)", items, [], Recipients(group.Key.Group), now);
            var r = await SendAsync(msg, group.Key.Channel, group.Key.Group, $"baseline:{group.Key.Group}", group);
            Record(group, r, now);
            if (r.Delivered.Count > 0) await db.SaveChangesAsync(ct);
            baselines++;
        }

        // 2. Immediate types, with re-notify interval.
        foreach (var a in open.Where(a => !a.Baseline && !TypeCfg(a.Type).Digest && TypeCfg(a.Type).Channel != AlertChannel.Off && DueForSend(a, now)))
        {
            var tc = TypeCfg(a.Type);
            var alert = a;
            var r = await SendAsync(renderer.RenderAlert(ToCandidate(a), Recipients(tc.RecipientGroup), now), tc.Channel, tc.RecipientGroup, a.DedupKey,
                [a], number => alert.TopdeskIncidentId = number);
            Record([a], r, now);
            if (r.Delivered.Count > 0) await db.SaveChangesAsync(ct);
            immediate++;
        }

        // 3. Daily digest at the configured local hour, once per day.
        var state = Json.TryRead<State>((await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct))?.ValueJson) ?? new State(null, null);
        var local = TimeZoneInfo.ConvertTime(now, LocalTime.Zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        // A digest that dry run only planned is done for the day while dry run stays as it was (not planned again in
        // every run). Once dry run is switched off, or changed, the digest of that day is still to be sent.
        var heldBy = $"{actions.IsDry(WriteKind.Email)}|{actions.IsDry(WriteKind.TopdeskIncident)}|{string.Join(",", sources.Where(actions.SourceHeld).Order(StringComparer.Ordinal))}";
        var digestDue = local.Hour >= cfg.DigestHourLocal && state.LastDigest != today
                        && (state.LastDigestPlanned != today || state.PlannedUnder != heldBy);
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
                var pending = group.Where(a => a.LastSentAt is null).ToList();
                var r = await SendAsync(msg, group.Key.Channel, group.Key.Group, $"digest:{group.Key.Group}", pending);
                Record(pending, r, now);
                if (r.Delivered.Count > 0) await db.SaveChangesAsync(ct);
                anySent |= r.Delivered.Count > 0;
                anyFailed |= r.Failed;
                anyDry |= r.Dry;
                digests++;
            }
            // Only record completion when nothing failed: transient SMTP/TOPdesk errors must retry in the next run.
            if (!anyFailed && (anySent || anyDry))
            {
                state = anySent ? state with { LastDigest = today } : state with { LastDigestPlanned = today, PlannedUnder = heldBy };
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
            nameof(AlertType.SyncFailure) or nameof(AlertType.ProxySilent) => TimeSpan.FromHours(24),
            nameof(AlertType.CertificateExpiry) => TimeSpan.FromDays(7),
            _ => TimeSpan.MaxValue,
        };
        return interval != TimeSpan.MaxValue && now - a.LastSentAt.Value >= interval;
    }
}
