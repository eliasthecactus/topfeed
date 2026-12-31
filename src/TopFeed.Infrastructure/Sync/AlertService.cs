using TopFeed.Core.Matching;
using TopFeed.Core.Alerts;
using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

public sealed record AlertStats(int Open, int New, int Resolved, IReadOnlyList<AlertType> SuppressedByCircuitBreaker)
{
    /// <summary>Statuses to set in TOPdesk (Rules, Inactivity, "Set the status in TOPdesk"); written by <see cref="AssetStatusWriter"/>.</summary>
    public IReadOnlyList<StatusChange> StatusChanges { get; init; } = [];
}

/// <summary>A status TopFeed sets on a hardware asset because of what the sources show.</summary>
/// <param name="FromArchive">The asset is archived in TOPdesk: it is taken out of the archive and gets <paramref name="To"/>.</param>
public sealed record StatusChange(Guid DeviceId, string AssetId, string Name, string From, string To, bool ToInactive, string Reason, IReadOnlyList<string> Causing,
    bool FromArchive = false);

/// <summary>
/// For <see cref="AlertService.EvaluateAsync"/>: the statuses TopFeed sets, and whether a change for a device with
/// these causing integrations is really written in this run. When it is, the alerts are evaluated against the new
/// status, so a device TopFeed sets inactive does not also raise "Inactive device".
/// </summary>
public sealed record StatusPlan(StatusWrites Writes, Func<IReadOnlyList<string>, bool> IsWritten);

/// <summary>
/// Evaluates alert conditions and stores them (spec 9, 10). Sending is done by the notification step.
/// Informational changes never produce alerts.
/// </summary>
public static class AlertService
{
    public static async Task<AlertStats> EvaluateAsync(TopFeedDbContext db, RulesConfig rules, NotificationConfig notifications, TopdeskMappingConfig mapping,
        DateTimeOffset now, CancellationToken ct, StatusPlan? statusPlan = null)
    {
        var candidates = new List<AlertCandidate>();
        var statusChanges = new List<StatusChange>();
        var inactivity = rules.ToInactivity();
        var mergePolicy = rules.ToMergePolicy();

        // Device rules (inactivity, TOPdesk only, ghost)
        var devices = await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).ToListAsync(ct);
        // A record in an open identity conflict is still linked: it counts for "is the device in a source" and for how
        // long it has been in one, so the device does not look abandoned while the decision is open. Nothing else of
        // it counts: it may belong to another device, so what it says (disabled, last seen, join type, encryption) is
        // not taken for this one.
        var records = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.SupersededBy == null)
            .Select(r => new { r.Id, r.DeviceId, r.IntegrationId, r.Source, r.LastSeenAt, r.FirstSeenAt, r.IsDisabled, r.IsHidden, r.IsWeakLink, InConflict = r.MatchOutcome == "Conflict", r.NormalizedJson }).ToListAsync(ct);
        // Records of a source this version no longer knows are left out instead of stopping the alert step.
        var byDevice = records.Where(r => Enum.TryParse<SourceKind>(r.Source, out _)).GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        // Last delivery per device, deleted records included: tells how long a device has been in no source.
        var lastContact = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null)
            .GroupBy(r => r.DeviceId!.Value).Select(g => new { Id = g.Key, At = g.Max(r => r.LastReceivedAt) })
            .ToDictionaryAsync(x => x.Id, x => x.At, ct);
        var stateChanges = new Dictionary<string, List<Guid>>();
        // Values the last merge could not write to TOPdesk, with the devices that have each.
        var notWritten = new Dictionary<string, List<(Guid Id, string Name)>>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            var recs = byDevice.GetValueOrDefault(d.Id) ?? [];
            // Everything below that reads what a record says uses these; `recs` only tells where the device is listed.
            var trusted = recs.Where(r => !r.InConflict).ToList();
            // Each record is read at most once per device, and only when a rule needs its values.
            var read = new Dictionary<Guid, SourceRecord>();
            SourceRecord Parsed(Guid id, string json) => read.TryGetValue(id, out var rec) ? rec : read[id] = Json.Read<SourceRecord>(json);
            var signals = trusted.Where(r => r.IsDisabled || r.IsHidden)
                .Select(r => (Enum.Parse<SourceKind>(r.Source), Parsed(r.Id, r.NormalizedJson).Disabled ?? new DisableSignal(r.IsHidden ? "hidden" : "disabled", null)))
                .ToList();
            var expectedAdJoined = trusted.Any(r => r.Source == nameof(SourceKind.PushAgent) && Parsed(r.Id, r.NormalizedJson).Field(FieldKeys.Domain) is not null)
                                   || trusted.Any(r => r.Source == nameof(SourceKind.Intune) && Parsed(r.Id, r.NormalizedJson).Field("join_type") is { } jt && jt.Contains("hybrid", StringComparison.OrdinalIgnoreCase))
                                   // "Is it listed in Intune" is a question of where the device is listed: a record in
                                   // an open conflict counts, although what it says does not.
                                   || !recs.Any(r => r.Source == nameof(SourceKind.Intune));
            var merged = Json.TryRead<Dictionary<string, Core.Merging.MergedField>>(d.MergedJson) ?? new();
            // Only strong links count for posture: a weak link may belong to another device.
            string? Reported(SourceKind source, string key) => trusted.Where(r => r.Source == source.ToString() && !r.IsWeakLink)
                .OrderByDescending(r => r.LastSeenAt).Select(r => Parsed(r.Id, r.NormalizedJson).Field(key)).FirstOrDefault(v => v is not null);
            DateTimeOffset? LastSeen(SourceKind source) => trusted.Where(r => r.Source == source.ToString() && !r.IsWeakLink).Max(r => r.LastSeenAt);
            var activity = new DeviceActivity
            {
                DeviceId = d.Id,
                Name = d.TopdeskName,
                Type = Enum.TryParse<DeviceType>(d.DeviceType, out var tk) ? tk : DeviceType.Computer,
                ServerType = Enum.TryParse<ServerType>(d.ServerType, out var st) ? st : ServerType.Unknown,
                IsMobile = d.DeviceClass == nameof(DeviceClass.Mobile),
                IgnoreDynamicSync = d.IgnoreDynamicSync,
                SuppressAlertsUntil = d.SuppressAlertsUntil,
                TopdeskStatus = d.TopdeskArchived ? "archived" : d.TopdeskStatus,
                TopdeskStatusChangedAt = d.TopdeskStatusChangedAt,
                LastStrongSeen = d.LastStrongSeenAt,
                DisableSignals = signals,
                ExpectedAdJoined = expectedAdJoined,
                LastSeenBySource = trusted.Where(r => r.LastSeenAt is not null)
                    .GroupBy(r => Enum.Parse<SourceKind>(r.Source))
                    .ToDictionary(g => g.Key, g => g.Max(r => r.LastSeenAt!.Value)),
                // Only CrowdStrike, SentinelOne, vCenter, Azure and the push agent report an OS family; AD and Intune report the OS name.
                IsWindows = merged.GetValueOrDefault(FieldKeys.OsFamily)?.Value?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
                            || Core.Normalization.OsNormalizer.Family(merged.GetValueOrDefault(FieldKeys.OsName)?.Value) == OsFamily.Windows,
                KnownSince = d.CreatedAt,
                LinkedSources = recs.Select(r => Enum.Parse<SourceKind>(r.Source)).ToHashSet(),
                FirstLinkedAt = recs.Count == 0 ? null : recs.Min(r => r.FirstSeenAt),
                LastSourceContact = lastContact.TryGetValue(d.Id, out var lc) ? lc : null,
            };
            // A push agent or security sensor record in an open conflict: the device may well have its agent, nobody knows
            // until the decision is made. No agent gap is reported meanwhile.
            var agentUnknown = recs.Any(r => r.InConflict && r.Source is nameof(SourceKind.PushAgent) or nameof(SourceKind.CrowdStrike) or nameof(SourceKind.SentinelOne));
            var seen = AlertRules.Seen(activity, now, inactivity);
            if (statusPlan is not null && !d.TopdeskArchived
                && AlertRules.StatusToSet(seen, d.TopdeskStatus, d.TopdeskArchived, d.IgnoreDynamicSync, d.StatusSetByTopFeed, inactivity, statusPlan.Writes) is { } to)
            {
                var causing = recs.Select(r => r.IntegrationId).Distinct().ToList();
                var why = seen == SeenState.Inactive
                    ? $"the sources show it as inactive: {AlertRules.InactiveReason(activity, now, inactivity)}"
                    : $"a source sees it again ({(activity.LastStrongSeen is { } ls2 ? Core.TimeText.Minute(ls2) : "recently")}) after TopFeed set it to {d.TopdeskStatus}";
                statusChanges.Add(new StatusChange(d.Id, d.TopdeskAssetId, d.TopdeskName, d.TopdeskStatus!, to, seen == SeenState.Inactive, why, causing));
                // Written in this run: the alerts see the asset as it will be.
                if (statusPlan.IsWritten(causing)) activity = activity with { TopdeskStatus = to, TopdeskStatusChangedAt = now };
            }
            // Archived in TOPdesk, yet a source reported the device within its inactivity threshold: it is still in use, so
            // it comes out of the archive with the status for in use. Being linked recently is not enough, a report is.
            else if (statusPlan is not null && d.TopdeskArchived && !d.IgnoreDynamicSync && seen == SeenState.Active
                     && activity.LastStrongSeen is { } strong && now - strong <= AlertRules.ThresholdFor(activity, inactivity))
            {
                var causing = recs.Select(r => r.IntegrationId).Distinct().ToList();
                var reporters = string.Join(", ", activity.LastSeenBySource.Where(x => now - x.Value <= AlertRules.ThresholdFor(activity, inactivity)).Select(x => x.Key.ToString()).Order());
                statusChanges.Add(new StatusChange(d.Id, d.TopdeskAssetId, d.TopdeskName, "archived", statusPlan.Writes.InUse, false,
                    $"archived in TOPdesk, but {(reporters.Length > 0 ? reporters : "a source")} reported it on {Core.TimeText.Minute(strong)}", causing, FromArchive: true));
                if (statusPlan.IsWritten(causing)) activity = activity with { TopdeskStatus = statusPlan.Writes.InUse, TopdeskStatusChangedAt = now };
            }
            candidates.AddRange(AlertRules.Evaluate(activity, now, inactivity, LocalTime.Today(now)).Where(c => !(agentUnknown && c.Type == AlertType.AgentGap)));
            var state = seen switch { SeenState.NoSource => "orphan", SeenState.Inactive => "inactive", _ => "active" };
            if (state != d.ActivityState) (stateChanges.TryGetValue(state, out var ids) ? ids : stateChanges[state] = []).Add(d.Id);

            // Security posture (spec 5.3): agent-reported encryption vs. Intune. Same exclusions as the device rules.
            var alertsSuppressed = d.IgnoreDynamicSync || d.SuppressAlertsUntil is { } until && LocalTime.Today(now) <= until;
            // Both reports must be current: a device Intune last saw months ago says nothing about today's encryption.
            var agentSeen = LastSeen(SourceKind.PushAgent);
            var intuneSeen = LastSeen(SourceKind.Intune);
            var postureCurrent = agentSeen is not null && intuneSeen is not null
                                 && now - agentSeen.Value <= mergePolicy.TimeoutFor(SourceKind.PushAgent)
                                 && now - intuneSeen.Value <= mergePolicy.TimeoutFor(SourceKind.Intune);
            if (!alertsSuppressed && postureCurrent
                && AlertRules.EvaluatePosture(d.Id, d.TopdeskName, Reported(SourceKind.PushAgent, FieldKeys.BitLocker), Reported(SourceKind.Intune, FieldKeys.IsEncrypted)) is { } posture)
                candidates.Add(posture);

            // Template routing puts the device in another template. TopFeed never moves an asset, it only reports it.
            if (!alertsSuppressed && !d.TopdeskArchived && mapping.Template(d.SuggestedTemplateKey) is { } should)
                candidates.Add(new AlertCandidate(AlertType.WrongTemplate, $"template:{d.Id}:{should.Key}",
                    $"{d.TopdeskName} belongs in the template {should.Name}",
                    $"TOPdesk has it in {mapping.Template(d.TemplateKey)?.Name ?? "a template that is not mapped"}, but {d.SuggestedTemplateReason ?? "a routing rule"} on the TOPdesk mapping page "
                    + $"puts it in {should.Name}. TopFeed does not change templates: correct the asset in TOPdesk, or adjust the rule.", d.Id));

            // Manual change conflicts (spec 7.2): fields a human changed in TOPdesk that TopFeed would overwrite.
            if (!alertsSuppressed)
                foreach (var c in Json.TryRead<List<Core.Reconciliation.ManualChangeConflict>>(d.ManualConflictsJson) ?? [])
                    candidates.Add(new AlertCandidate(AlertType.ManualChangeConflict, $"manual:{d.Id}:{c.FieldKey}",
                        $"{d.TopdeskName}: {c.FieldKey} was changed in TOPdesk",
                        $"TOPdesk has '{c.TopdeskValue ?? "(empty)"}', TopFeed last wrote '{c.LastPushed ?? "(empty)"}' and would now write '{c.Desired}'. "
                        + "The field is skipped. To let TopFeed write it again, clear it in TOPdesk, or set it to 'TopFeed always wins' on the TOPdesk mapping page.", d.Id));

            if (!alertsSuppressed)
                foreach (var note in (Json.TryRead<List<string>>(d.WriteNotesJson) ?? []).Distinct(StringComparer.Ordinal))
                    (notWritten.TryGetValue(note, out var list) ? list : notWritten[note] = []).Add((d.Id, d.TopdeskName));
        }

        // One alert per field and value: a missing dropdown option usually concerns many devices (every VM has the same
        // manufacturer), and one alert per device would flood the list. Resolves once no device has the note any more.
        foreach (var (note, list) in notWritten)
        {
            var holders = list.Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
            candidates.Add(new AlertCandidate(AlertType.ValueNotWritten, $"notwritten:{(note.Length <= 200 ? note : WriteReview.Hash(note))}",
                $"Not written to TOPdesk: {note} ({(list.Count == 1 ? holders[0] : $"{list.Count} devices")})",
                $"{(list.Count == 1 ? "Device" : $"{list.Count} devices")}: {string.Join(", ", holders.Take(20))}{(holders.Count > 20 ? $" and {holders.Count - 20} more" : "")}. "
                + "The other fields of these assets are written. For a dropdown field, add the option in TOPdesk (TopFeed reads the options at every sync) "
                + "or translate the value under Dropdown values on the TOPdesk mapping page.",
                list.Count == 1 ? list[0].Id : null));
        }

        // What the sources show (active, inactive, no source) is kept on the device for the inventory.
        // With "Activity" mapped to a TOPdesk field, the device is merged again in the next run so the field follows.
        var activityMapped = mapping.HardwareTemplates.Any(t => t.Fields.Any(f => f.FieldKey == FieldKeys.Activity));
        foreach (var (state, ids) in stateChanges)
            await db.Devices.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.ActivityState, state)
                .SetProperty(x => x.DirtyReason, x => x.Dirty || !activityMapped ? x.DirtyReason : "activity changed")
                .SetProperty(x => x.Dirty, x => x.Dirty || activityMapped), ct);

        // Unknown devices (clusters) with grace period: seen ≥ N days, active within 7 days
        var clusters = await db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).ToListAsync(ct);
        // AD updates lastLogonTimestamp only every 9 to 14 days, so a group known only to AD gets a longer window.
        static TimeSpan ActiveWindow(UnknownClusterEntity c) =>
            TimeSpan.FromDays(c.Sources == nameof(SourceKind.ActiveDirectory) ? 21 : 7);
        foreach (var c in clusters.Where(c => now - c.FirstSeenAt >= TimeSpan.FromDays(rules.UnknownDeviceGraceDays) && now - c.LastSeenAt <= ActiveWindow(c)))
        {
            candidates.Add(new AlertCandidate(AlertType.UnknownDevice, $"unknown:{c.ClusterKey}",
                $"Unknown device {c.Hostname ?? Json.TryRead<DeviceData>(c.DetailsJson)?.VmName ?? c.Serial ?? c.ClusterKey}",
                $"Not found in TOPdesk. Sources: {c.Sources}. Serial: {c.Serial ?? "-"}. Suggested template: {MatchResolutionService.SuggestedTemplate(mapping, c.SuggestedTemplate)?.Name ?? "-"}. {DeviceText(c.DetailsJson)}"));
        }

        // Matching conflicts, hostname candidates, hardware changes
        var open = await db.MatchCandidates.AsNoTracking().Where(m => m.Status == "open").ToListAsync(ct);
        var recIds = open.Select(o => o.SourceRecordEntityId).ToList();
        var recInfo = await db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted && recIds.Contains(r.Id))
            .Select(r => new { r.Id, r.IntegrationId, r.Source, r.RecordId, r.Hostname, r.Serial, r.LastSeenAt, r.DeviceId }).ToDictionaryAsync(r => r.Id, ct);
        var vmNames = await VmNames.OfAsync(db.SourceRecords.Where(r => !r.IsDeleted && r.Hostname == null && recIds.Contains(r.Id)), ct);
        var matches = open.ToDictionary(m => m.Id, m => Json.TryRead<MatchData>(m.CandidatesJson) ?? new MatchData(null, null, null));
        var named = matches.Values.SelectMany(m => (m.ConflictingDevices ?? []).Concat((m.Candidates ?? []).Select(c => c.DeviceId))).Distinct().ToList();
        var names = await db.Devices.AsNoTracking().Where(d => named.Contains(d.Id)).Select(d => new { d.Id, d.TopdeskName }).ToDictionaryAsync(d => d.Id, d => d.TopdeskName, ct);
        string MatchDetails(MatchCandidateEntity m) => MatchText.Describe(m.Reason, matches[m.Id].Candidates ?? [], matches[m.Id].ConflictingDevices ?? [], matches[m.Id].Hints ?? [],
            id => names.GetValueOrDefault(id) ?? "an asset that no longer exists");
        foreach (var m in open)
        {
            if (!recInfo.TryGetValue(m.SourceRecordEntityId, out var r)) continue;
            var label = r.Hostname ?? vmNames.GetValueOrDefault(r.Id) ?? r.Serial ?? r.RecordId;
            if (m.Outcome == "Conflict")
                candidates.Add(new AlertCandidate(AlertType.MatchConflict, $"conflict:{r.IntegrationId}:{r.RecordId}", $"Matching conflict: {label} ({r.Source})", MatchDetails(m), r.DeviceId));
            else if (r.LastSeenAt is { } seen && now - seen <= TimeSpan.FromDays(14))
                candidates.Add(new AlertCandidate(AlertType.HostnameUncorroborated, $"hostname:{r.IntegrationId}:{r.RecordId}", $"Only the name matches: {label} ({r.Source})", MatchDetails(m), r.DeviceId));
        }
        // Hardware change: open until the serial number in TOPdesk is the one the record reports (as the alert advises).
        var hw = await db.SourceRecords.AsNoTracking().Where(r => r.HardwareChanged && r.MatchOutcome != "Conflict" && r.DeviceId != null && !r.IsDeleted)
            .Join(db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null), r => r.DeviceId, d => d.Id, (r, d) => new { r.Id, r.IntegrationId, r.Source, r.RecordId, r.Serial, r.DeviceId, d.DeviceType, d.TemplateKey, d.TopdeskFieldsJson })
            .ToListAsync(ct);
        var serialBlocklist = rules.ToMatchSettings().SerialBlocklist;
        var settled = new List<Guid>();
        foreach (var h in hw)
        {
            var tdSerial = (Json.TryRead<Dictionary<string, string?>>(h.TopdeskFieldsJson) ?? []).GetValueOrDefault(mapping.FieldId(h.TemplateKey, FieldKeys.Serial));
            var reported = SerialNormalizer.Normalize(h.Serial, serialBlocklist);
            // Settled when TOPdesk has the reported serial, or when there is no usable serial to put there (none reported,
            // or one on the blocklist, for example after "Ignore this serial number").
            if (reported is null || SerialNormalizer.Normalize(tdSerial, serialBlocklist) == reported) { settled.Add(h.Id); continue; }
            candidates.Add(new AlertCandidate(AlertType.HardwareChange, $"hardware:{h.IntegrationId}:{h.RecordId}:{h.Serial}", $"Hardware change detected ({h.Source})",
                $"Record {h.RecordId} kept its identity but reports serial {h.Serial ?? "-"}. Update the serial in TOPdesk if correct.", h.DeviceId));
        }
        if (settled.Count > 0)
            await db.SourceRecords.Where(r => settled.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.HardwareChanged, false), ct);

        // Several Splashtop computers with one serial number: a leftover of a reinstallation, or a copied machine.
        var splashtop = await db.SourceRecords.AsNoTracking().Where(r => r.Source == nameof(SourceKind.Splashtop) && !r.IsDeleted && r.Serial != null)
            .Select(r => new { r.IntegrationId, r.RecordId, r.Serial, r.Hostname, r.LastSeenAt, r.DeviceId, r.SupersededBy }).ToListAsync(ct);
        var muted = devices.Where(d => d.IgnoreDynamicSync || d.SuppressAlertsUntil is { } until && LocalTime.Today(now) <= until).Select(d => d.Id).ToHashSet();
        foreach (var g in splashtop.GroupBy(r => (r.IntegrationId, r.Serial)).Where(g => g.Count() > 1))
        {
            var inUse = g.Where(r => r.DeviceId != null && r.SupersededBy == null).ToList();
            if (inUse.Any(r => muted.Contains(r.DeviceId!.Value))) continue;
            candidates.Add(new AlertCandidate(AlertType.DuplicateSerial, $"duplicate:{g.Key.IntegrationId}:{g.Key.Serial}",
                $"{g.Count()} Splashtop computers with serial number {g.Key.Serial}",
                string.Join("; ", g.OrderBy(r => r.RecordId, StringComparer.Ordinal).Select(r => $"{r.Hostname ?? "no name"} (ID {r.RecordId}, "
                    + (r.LastSeenAt is { } at ? $"last seen {Core.TimeText.Minute(at)}" : "never seen") + (inUse.Contains(r) ? ", used by TopFeed)" : ")")))
                + ". Delete the computers in Splashtop that no longer exist. If all of them exist, one was copied from the other or reports a wrong serial number.",
                inUse.Select(r => r.DeviceId).FirstOrDefault()));
        }

        // Errors the push agent logged on the device, as it sent them with its last report (agent 1.8 and later). Warnings
        // only show on the device page: they include what solves itself or is known (certificate check off).
        var reporting = await db.AgentEnrollments.AsNoTracking().Where(e => e.Status == "approved" && e.NotesJson != null && e.NotesJson.Contains("\"error\""))
            .Select(e => new { e.Id, e.AgentId, e.Hostname, e.NotesJson }).ToListAsync(ct);
        if (reporting.Count > 0)
        {
            var agentIds = reporting.Select(a => a.AgentId).ToList();
            var deviceOf = (await db.SourceRecords.AsNoTracking()
                    .Where(r => r.Source == nameof(SourceKind.PushAgent) && !r.IsDeleted && r.DeviceId != null && agentIds.Contains(r.RecordId))
                    .Select(r => new { r.RecordId, r.DeviceId }).ToListAsync(ct))
                .GroupBy(r => r.RecordId).ToDictionary(g => g.Key, g => g.First().DeviceId);
            foreach (var a in reporting)
            {
                var errors = (Json.TryRead<List<AgentNote>>(a.NotesJson) ?? []).Where(n => n.IsError).ToList();
                var device = deviceOf.GetValueOrDefault(a.AgentId);
                if (errors.Count == 0 || device is { } id && muted.Contains(id)) continue;
                candidates.Add(new AlertCandidate(AlertType.AgentErrors, $"agent_errors:{a.Id}",
                    $"{a.Hostname ?? "A device"}: the push agent reports {(errors.Count == 1 ? "an error" : $"{errors.Count} errors")}",
                    string.Join("\n", errors.Select(n => $"- {n.Message}" + (n.Count > 1 ? $" ({n.Count} times, last {n.LastAt?.UtcDateTime:yyyy-MM-dd HH:mm} UTC)" : n.LastAt is { } at ? $" ({at.UtcDateTime:yyyy-MM-dd HH:mm} UTC)" : "")))
                    + "\nResolves with the next report that brings no error. The agent's log on the device has the lines around it.", device));
            }
        }

        // Sync failures
        var integrations = await db.Integrations.AsNoTracking().Where(i => i.Enabled).ToListAsync(ct);
        foreach (var i in integrations.Where(i => i.ConsecutiveFailures >= 3))
            candidates.Add(new AlertCandidate(AlertType.SyncFailure, $"sync:{i.Id}", $"Integration {i.Name} failing", $"{i.ConsecutiveFailures} failed runs in a row. Last error: {i.LastError}"));

        // A write review is waiting: automatic writes stay paused until an administrator approves it.
        var review = Json.TryRead<WriteReview>(await db.Settings.AsNoTracking().Where(s => s.Key == WriteReview.Setting).Select(s => s.ValueJson).FirstOrDefaultAsync(ct));
        if (review is { Key: not (null or "dry") } && !(review.ApprovedUntil > now))
            candidates.Add(new AlertCandidate(AlertType.SyncFailure, "review:writes", "Automatic writes to TOPdesk are paused",
                $"A sync run planned unusually large changes and holds them back for review: {review.Summary} Check and approve them on the Changes page or on Home."));

        // Agents waiting for approval: one alert per batch of new requests (a new request starts a new alert, so the
        // admins are told again; the previous one resolves). Approving the newest request keeps the current open alert
        // key instead of regressing to an older resolved timestamp and firing a duplicate notification.
        var pendingAgents = await db.AgentEnrollments.AsNoTracking().Where(e => e.Status == "pending")
            .OrderByDescending(e => e.RequestedAt).Select(e => new { e.Hostname, e.Serial, e.RemoteIp, e.RequestedAt, e.PreviewJson, e.Warning }).ToListAsync(ct);
        if (pendingAgents.Count > 0)
        {
            var candidateKey = $"agent_pending:{pendingAgents[0].RequestedAt:yyyyMMddHHmmss}";
            // An acknowledged alert is current as well: without it, approving the newest request would raise a new
            // alert under the older timestamp, and the admins who acknowledged the batch would be told again.
            var latestOpenPendingKey = await db.Alerts.AsNoTracking()
                .Where(a => a.Type == nameof(AlertType.AgentApprovalPending) && a.Status != "resolved")
                .Select(a => a.DedupKey)
                .OrderByDescending(k => k)
                .FirstOrDefaultAsync(ct);
            var key = latestOpenPendingKey is not null && string.CompareOrdinal(latestOpenPendingKey, candidateKey) >= 0
                ? latestOpenPendingKey
                : candidateKey;
            var lines = pendingAgents.Take(50).Select(e =>
            {
                var preview = Json.TryRead<AgentPreview>(e.PreviewJson);
                return $"- {e.Hostname ?? "?"} (serial {e.Serial ?? "-"}, from {e.RemoteIp ?? "-"}): {preview?.Text ?? "no inventory received yet"}"
                       + (e.Warning is null ? "" : $" WARNING: {e.Warning}");
            });
            candidates.Add(new AlertCandidate(AlertType.AgentApprovalPending, key,
                pendingAgents.Count == 1 ? $"Device waiting for approval: {pendingAgents[0].Hostname}" : $"{pendingAgents.Count} devices waiting for approval",
                "Approve or reject them in TopFeed under Agent approvals.\n" + string.Join("\n", lines)
                + (pendingAgents.Count > 50 ? $"\n... and {pendingAgents.Count - 50} more" : "")));
        }

        // Certificates an administrator uploaded (the self-signed one renews itself). Never part of the baseline.
        candidates.AddRange(ProxyAlerts.Evaluate(await db.IntegrationProxies.AsNoTracking().ToListAsync(ct), integrations, now));
        candidates.AddRange(CertificateAlerts.Evaluate(
            Json.TryRead<StoredServerCertificate>((await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == CertificateAlerts.ServerCertificateKey, ct))?.ValueJson),
            Json.TryRead<TopFeed.Sources.Security.TrustedCaConfig>((await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == CertificateAlerts.TrustedCasKey, ct))?.ValueJson)?.Items ?? [],
            now));

        // Only enabled types
        candidates = candidates.Where(c => notifications.TypeConfig(c.Type).Enabled)
            .GroupBy(c => c.DedupKey).Select(g => g.First()).ToList();

        // Upsert: load only active alerts and alerts matching current dedup keys (never the entire historical archive).
        var candidateKeys = candidates.Select(c => c.DedupKey).ToHashSet(StringComparer.Ordinal);
        var typesSeenBefore = (await db.Alerts.AsNoTracking().Select(a => a.Type).Distinct().ToListAsync(ct)).ToHashSet();
        var existing = await db.Alerts
            .Where(a => a.Status != "resolved" || candidateKeys.Contains(a.DedupKey))
            .ToDictionaryAsync(a => a.DedupKey, ct);
        var newByType = new Dictionary<AlertType, List<AlertEntity>>();
        var burstByType = new Dictionary<AlertType, List<AlertEntity>>();
        var current = new HashSet<string>();
        foreach (var c in candidates)
        {
            current.Add(c.DedupKey);
            if (existing.TryGetValue(c.DedupKey, out var a))
            {
                a.LastRaisedAt = now;
                a.DeviceId = c.DeviceId;
                a.Title = c.Title;
                a.Details = c.Details;
                if (a.Status == "resolved")
                {
                    a.Status = "open"; a.OccurrenceCount++; a.ResolvedAt = null; a.LastSentAt = null; a.SentChannels = null; a.Baseline = false;
                    (burstByType.TryGetValue(c.Type, out var bl) ? bl : burstByType[c.Type] = []).Add(a);
                }
                // The suppression has run out: the alert shows up now. It was counted when it was raised, so it does not
                // count toward a new burst (otherwise a lasting burst would be suppressed again every day).
                else if (a.Status == "suppressed" && a.SuppressedUntil is { } until && until < now) a.Status = "open";
                continue;
            }
            // Operational/immediate alert types are never absorbed into a one-time baseline cleanup report.
            var baselineEligible = c.Type is not (AlertType.AgentApprovalPending or AlertType.ProxyApprovalPending or AlertType.ProxySilent or AlertType.CertificateExpiry or AlertType.SyncFailure or AlertType.Anomaly);
            a = new AlertEntity
            {
                Id = Guid.CreateVersion7(), Type = c.Type.ToString(), DedupKey = c.DedupKey, Title = c.Title, Details = c.Details, DeviceId = c.DeviceId,
                FirstRaisedAt = now, LastRaisedAt = now,
                // First evaluation of an inventory-backlog type: goes into the baseline report, no individual mails (spec 9.2).
                Baseline = baselineEligible && !typesSeenBefore.Contains(c.Type.ToString()),
            };
            db.Alerts.Add(a);
            existing[c.DedupKey] = a;
            (newByType.TryGetValue(c.Type, out var l) ? l : newByType[c.Type] = []).Add(a);
            (burstByType.TryGetValue(c.Type, out var bl2) ? bl2 : burstByType[c.Type] = []).Add(a);
        }

        // Circuit breaker (baseline items are exempt: they are reported once as a list). Counts new and reopened alerts.
        var suppressed = new List<AlertType>();
        foreach (var (type, list) in burstByType)
        {
            var nonBaseline = list.Where(a => !a.Baseline).ToList();
            if (!AlertRules.ExceedsCircuitBreaker(nonBaseline.Count, devices.Count)) continue;
            foreach (var a in nonBaseline) { a.Status = "suppressed"; a.SuppressedUntil = now.AddDays(1); }
            suppressed.Add(type);
            var key = $"anomaly:{type}:{now:yyyyMMdd}";
            if (!existing.ContainsKey(key) && !await db.Alerts.AnyAsync(a => a.DedupKey == key, ct))
                db.Alerts.Add(new AlertEntity
                {
                    Id = Guid.CreateVersion7(), Type = nameof(AlertType.Anomaly), DedupKey = key, Title = $"Anomaly: {nonBaseline.Count} new '{type}' alerts in one run",
                    Details = "Sending was suppressed. This usually indicates a source or mapping problem, not real events.", FirstRaisedAt = now, LastRaisedAt = now,
                });
        }

        // Resolve alerts whose condition is gone, muted ones included (they would otherwise stay muted forever)
        var resolved = 0;
        foreach (var a in existing.Values.Where(a => a.Status is "open" or "acknowledged" or "suppressed" && !current.Contains(a.DedupKey) && a.Type != nameof(AlertType.Anomaly)))
        {
            a.Status = "resolved";
            a.ResolvedAt = now;
            resolved++;
        }
        await db.SaveChangesAsync(ct);
        return new AlertStats(existing.Values.Count(a => a.Status == "open"), newByType.Values.Sum(l => l.Count), resolved, suppressed) { StatusChanges = statusChanges };
    }

    /// <summary>What matching stored for an open decision (<see cref="MatchCandidateEntity.CandidatesJson"/>).</summary>
    internal sealed record MatchData(List<Guid>? ConflictingDevices, List<CandidateScore>? Candidates, List<string>? Hints);
    private sealed record DeviceData(string? Model, string? Manufacturer, string? Os, string? User, string? VmName = null);

    private static string DeviceText(string? json)
    {
        if (Json.TryRead<DeviceData>(json) is not { } d) return "";
        return string.Join(" ", new[] { ("VM name", d.VmName), ("Manufacturer", d.Manufacturer), ("Model", d.Model), ("Operating system", d.Os), ("User", d.User) }
            .Where(x => !string.IsNullOrWhiteSpace(x.Item2)).Select(x => $"{x.Item1}: {x.Item2}."));
    }
}
