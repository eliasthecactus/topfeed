namespace TopFeed.Infrastructure.Persistence;

// JSON columns are stored as jsonb and mapped to strings; (de)serialization happens in the services.

public sealed class IntegrationEntity
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool DryRun { get; set; } = true;
    public bool UseFake { get; set; }
    public int IntervalMinutes { get; set; } = 60;
    public string SettingsJson { get; set; } = "{}";
    /// <summary>Data Protection protected JSON dictionary. Never sent to the browser.</summary>
    public string? SecretsProtected { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int? LastRecordCount { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // Only for an integration of an integration proxy. The proxy decides about everything except the dry run and the pause;
    // Enabled is worked out from both sides (IntegrationProxies.IsOn).
    public Guid? ProxyId { get; set; }
    /// <summary>Its ID in the proxy.</summary>
    public string? ProxyKey { get; set; }
    /// <summary><see cref="ProxiedState"/>: what the proxy says about it.</summary>
    public string? ProxyState { get; set; }
    /// <summary>Why TopFeed does not take it, although it is on in the proxy.</summary>
    public string? ProxyProblem { get; set; }
    /// <summary>Paused in TopFeed: the proxy sends nothing.</summary>
    public bool Paused { get; set; }
    /// <summary>Somebody asked for a read now; cleared when the proxy has read.</summary>
    public DateTimeOffset? ReadRequestedAt { get; set; }
    /// <summary>The last failed read TopFeed counted, and when it was.</summary>
    public Guid? ProxyFailureId { get; set; }
    public DateTimeOffset? ProxyFailedAt { get; set; }
    /// <summary>The last delivery TopFeed has completely, applied or not: it is not taken a second time.</summary>
    public Guid? ProxySnapshotId { get; set; }
}

/// <summary>Values of <see cref="IntegrationEntity.ProxyState"/>.</summary>
public static class ProxiedState
{
    public const string On = "on", Off = "off";
    /// <summary>The proxy does not have it any more.</summary>
    public const string Removed = "removed";
}

/// <summary>A program in another network that reads integrations there and sends the records to TopFeed.</summary>
public sealed class IntegrationProxyEntity
{
    public Guid Id { get; set; }
    /// <summary>Hash of the secret the proxy made for itself. It is the proxy's identity.</summary>
    public string SecretHash { get; set; } = "";
    /// <summary><see cref="TopFeed.Sources.Proxies.ProxyStatus"/>: pending, approved, rejected or revoked.</summary>
    public string Status { get; set; } = TopFeed.Sources.Proxies.ProxyStatus.Pending;
    public string Name { get; set; } = "";
    public string? Hostname { get; set; }
    public string? ProgramVersion { get; set; }
    public string? RemoteIp { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset LastContactAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    /// <summary>It passes on requests of push agents, which reach it under <see cref="AgentAddress"/>.</summary>
    public bool PassesOnAgents { get; set; }
    public string? AgentAddress { get; set; }
    /// <summary>How far its clock is ahead of the one of TopFeed (negative: behind).</summary>
    public int ClockAheadSeconds { get; set; }
}

/// <summary>What an integration of a proxy returned in one read, until the next sync run applied it.</summary>
public sealed class ProxySnapshotEntity
{
    /// <summary>Given by the proxy: the ID of the read.</summary>
    public Guid Id { get; set; }
    public Guid ProxyId { get; set; }
    public string IntegrationId { get; set; } = "";
    /// <summary>When the proxy read the system, on the clock of TopFeed.</summary>
    public DateTimeOffset ReadAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>All parts are there. Until then nothing is applied.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    public int Parts { get; set; }
    /// <summary>So many of the parts, the last ones, have DNS zones and no records.</summary>
    public int DnsParts { get; set; }
    public bool DnsComplete { get; set; }
    public int Records { get; set; }
    public bool IsComplete { get; set; }
    public string WarningsJson { get; set; } = "[]";
    public string? Answers { get; set; }
    /// <summary>It was empty although there were records before, so it was not applied. Only an approved review applies it.</summary>
    public bool Held { get; set; }
}

public sealed class ProxySnapshotPartEntity
{
    public Guid SnapshotId { get; set; }
    public int Number { get; set; }
    public int Records { get; set; }
    /// <summary>As it was sent (<see cref="TopFeed.Sources.Proxies.ProxyRecords"/>).</summary>
    public byte[] Data { get; set; } = [];
}

public sealed class SettingEntity
{
    public string Key { get; set; } = "";
    public string ValueJson { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class DeviceEntity
{
    public Guid Id { get; set; }
    public string TopdeskAssetId { get; set; } = "";
    public string TopdeskName { get; set; } = "";
    public string? TopdeskTemplateId { get; set; }
    public string DeviceType { get; set; } = "Computer";
    /// <summary>Key of the TOPdesk mapping template the asset is in (<see cref="Sync.AssetTemplate.Key"/>).</summary>
    public string? TemplateKey { get; set; }
    /// <summary>Template a routing rule puts the device in when that differs from <see cref="TemplateKey"/>.</summary>
    public string? SuggestedTemplateKey { get; set; }
    public string? SuggestedTemplateReason { get; set; }
    public string? TopdeskStatus { get; set; }
    public bool TopdeskArchived { get; set; }
    /// <summary>When TopFeed noticed a change of the TOPdesk status or the archived flag.</summary>
    public DateTimeOffset? TopdeskStatusChangedAt { get; set; }
    /// <summary>Hash of the sources grid last written to TOPdesk.</summary>
    public string? SourcesGridHash { get; set; }
    /// <summary>Hash of the installed software grid last written to TOPdesk.</summary>
    public string? SoftwareGridHash { get; set; }
    /// <summary>Hash of the network grid last written to TOPdesk.</summary>
    public string? NetworkGridHash { get; set; }
    /// <summary>Hash of the drives grid last written to TOPdesk.</summary>
    public string? DrivesGridHash { get; set; }
    /// <summary>Hash of the local accounts grid last written to TOPdesk.</summary>
    public string? AccountsGridHash { get; set; }
    /// <summary>
    /// When the grids of the asset are next compared with TOPdesk, where they can be changed by hand; null: as soon as
    /// possible. The hash of a grid that differed there is empty until it is written again.
    /// </summary>
    public DateTimeOffset? GridCheckAfter { get; set; }
    /// <summary>
    /// The status TopFeed itself last gave the asset (in use or inactive by what the sources show). An inactive asset
    /// is set back to in use only while it still has this status: a status someone else chose is left alone.
    /// </summary>
    public string? StatusSetByTopFeed { get; set; }
    public bool IgnoreDynamicSync { get; set; }
    public DateOnly? SuppressAlertsUntil { get; set; }
    public string TopdeskFieldsJson { get; set; } = "{}";
    /// <summary>
    /// The serial number in TOPdesk, as it is compared (<see cref="Sync.TopdeskSerial"/>): upper case, letters and digits
    /// only, taken from the serial field of the device's template. Empty when the asset has none; null when it was
    /// not computed yet (devices stored before the column existed, until the next full TOPdesk read).
    /// </summary>
    public string? TopdeskSerial { get; set; }
    public DateTimeOffset? TopdeskReadAt { get; set; }
    /// <summary>The asset came with the first ones TopFeed read from its template: it is older than <see cref="CreatedAt"/> says.</summary>
    public bool AlreadyThere { get; set; }

    public string ServerType { get; set; } = "Unknown";
    public string ServerRole { get; set; } = "Unknown";
    public string DeviceClass { get; set; } = "Unknown";
    public string ActivityState { get; set; } = "active";
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? LastStrongSeenAt { get; set; }

    /// <summary>The names in DNS that lead to this device: a list of <see cref="Core.Dns.DeviceDnsName"/>; null without any. Set by <see cref="Sync.DnsNames"/>.</summary>
    public string? DnsNamesJson { get; set; }

    /// <summary>Merged device state: { field: { value, source, recordId, sourceUpdatedAt, reason } }.</summary>
    public string MergedJson { get; set; } = "{}";
    public DateTimeOffset? MergedAt { get; set; }
    public bool Dirty { get; set; } = true;
    public string? DirtyReason { get; set; }
    /// <summary>Fields skipped in the last merge because a human changed them in TOPdesk (spec 7.2), JSON list; null when none.</summary>
    public string? ManualConflictsJson { get; set; }
    /// <summary>
    /// Values the last merge could not write to TOPdesk (no dropdown option for the value, a value TOPdesk refused),
    /// JSON list of texts; null when none. Shown on the device page.
    /// </summary>
    public string? WriteNotesJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SourceRecordEntity
{
    public Guid Id { get; set; }
    public string IntegrationId { get; set; } = "";
    public string Source { get; set; } = "";
    public string RecordId { get; set; } = "";
    public Guid? DeviceId { get; set; }
    public Guid? ClusterId { get; set; }
    public string? MatchOutcome { get; set; }
    public string? MatchMethod { get; set; }
    public int? MatchConfidence { get; set; }
    public string? MatchReason { get; set; }
    public string? MatchEvidenceJson { get; set; }
    public bool IsWeakLink { get; set; }
    public DateTimeOffset? BoundAt { get; set; }
    public string? BoundBy { get; set; }
    /// <summary>Set by a manual link or unlink: identity hash at that time. Automatic matching leaves the record alone while it is unchanged.</summary>
    public string? ManualIdentityHash { get; set; }
    public DateTimeOffset? LastValidatedAt { get; set; }
    /// <summary>Set when the record changed and must run through matching again.</summary>
    public bool NeedsMatch { get; set; } = true;
    public bool NeedsRevalidation { get; set; }
    public bool HardwareChanged { get; set; }

    public string? Hostname { get; set; }
    public string? Serial { get; set; }
    public string? Manufacturer { get; set; }
    public string? SmbiosUuid { get; set; }
    /// <summary>The normalized <c>SourceRecord</c> as JSON, without its software report (<see cref="SourceRecordSoftwareEntity"/>).</summary>
    public string NormalizedJson { get; set; } = "{}";
    /// <summary>The fields as the source sent them, when value rules changed any (null otherwise). <see cref="NormalizedJson"/> holds the result.</summary>
    public string? RawFieldsJson { get; set; }
    public string ContentHash { get; set; } = "";
    public string IdentityHistoryJson { get; set; } = "[]";

    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset LastReceivedAt { get; set; }
    public bool IsDisabled { get; set; }
    public bool IsHidden { get; set; }
    public bool IsDeleted { get; set; }
    public int MissingRuns { get; set; }
    public Guid? SupersededBy { get; set; }
    public bool IdentityUnstable { get; set; }
    public string Ownership { get; set; } = "Unknown";
}

/// <summary>
/// The software report of a source record (<c>SourceRecord.Software</c> as JSON): the column <c>software_json</c> of
/// <c>source_records</c>, mapped as an entity of its own. A report holds up to thousands of titles, and only the
/// software steps need it: nothing that loads a <see cref="SourceRecordEntity"/> reads this column.
/// </summary>
public sealed class SourceRecordSoftwareEntity
{
    /// <summary>ID of the source record.</summary>
    public Guid Id { get; set; }
    /// <summary>Null when the record has no software report.</summary>
    public string? SoftwareJson { get; set; }
}

public sealed class MacEntryEntity
{
    public string Mac { get; set; } = "";
    public Guid DeviceId { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public bool ClearedShared { get; set; }
}

public sealed class DeviceFieldHistoryEntity
{
    public long Id { get; set; }
    public Guid DeviceId { get; set; }
    public string FieldKey { get; set; } = "";
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Source { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class TopdeskPushedStateEntity
{
    public string TopdeskAssetId { get; set; } = "";
    public string FieldId { get; set; } = "";
    public string? Value { get; set; }
    public DateTimeOffset PushedAt { get; set; }
}

public sealed class SoftwareProductEntity
{
    public Guid Id { get; set; }
    public string ProductKey { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Publisher { get; set; }
    public bool Excluded { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SoftwareVersionEntity
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string Version { get; set; } = "";
    public string? TopdeskAssetId { get; set; }
    public string? GridHash { get; set; }
    /// <summary>When the "installed on" grid is next compared with TOPdesk (see <see cref="DeviceEntity.GridCheckAfter"/>).</summary>
    public DateTimeOffset? GridCheckAfter { get; set; }
    public int InstallCount { get; set; }
    public DateTimeOffset? EmptySince { get; set; }
    /// <summary>"active", "unused" (status for unused software set) or "archived" (archived in TOPdesk).</summary>
    public string Status { get; set; } = "active";
    /// <summary>The checkbox field TopFeed ticked on the asset (see <see cref="Sync.TopdeskMappingConfig.SoftwareRemovalFieldId"/>), once.</summary>
    public string? RemovalMarkField { get; set; }
    /// <summary>
    /// TopFeed did not create the asset in this database but found it in TOPdesk (same product, version and publisher): made
    /// by hand, or by TopFeed before a reset. Its removal checkbox is never ticked by TopFeed, and it is only archived or
    /// deleted while the checkbox is ticked.
    /// </summary>
    public bool Adopted { get; set; }
    /// <summary>Link type and hash of the linked devices as last written; with a date when TOPdesk refused some of them that day.</summary>
    public string? LinksHash { get; set; }
    /// <summary>When the links were last written, or compared with those in TOPdesk.</summary>
    public DateTimeOffset? LinksCheckedAt { get; set; }
    /// <summary>Sources that reported this version (titles only agents report can need several devices before creation).</summary>
    public string SourcesCsv { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DeviceSoftwareEntity
{
    public Guid DeviceId { get; set; }
    public Guid VersionId { get; set; }
    /// <summary>The source that is named, here and in TOPdesk.</summary>
    public string Source { get; set; } = "";
    /// <summary>The other sources that list this version on the device, separated by commas. Empty for a row not merged since the column exists.</summary>
    public string OtherSources { get; set; } = "";
    public DateTimeOffset? LastSeenAt { get; set; }
    /// <summary>Hysteresis (spec 11.4): first time the install was missing from a report, and how many reports in a row.</summary>
    public DateTimeOffset? MissingSince { get; set; }
    public int MissingCount { get; set; }
    /// <summary>When this version was installed or last updated, for a source that says so.</summary>
    public DateOnly? InstalledOn { get; set; }
    /// <summary>When a report first listed the product on the device. An update hands it on to the new version.</summary>
    public DateTimeOffset FirstReportedAt { get; set; }
    /// <summary>
    /// The product was in the first list TopFeed got of the device, or of this source on the device: it was installed at
    /// <see cref="FirstReportedAt"/> or at any time before.
    /// </summary>
    public bool AlreadyThere { get; set; }
    /// <summary>This version was in that first list too: it did not come later, by an installation or an update.</summary>
    public bool VersionAlreadyThere { get; set; }
}

/// <summary>
/// Software on a device that is not in TOPdesk yet (an unknown device, see UnknownClusterEntity). Rebuilt in every run
/// from the device's source records, so the catalog shows its software before the asset exists. Never written to TOPdesk:
/// the "installed on" list of a software asset can only list TOPdesk assets.
/// </summary>
public sealed class ClusterSoftwareEntity
{
    public Guid ClusterId { get; set; }
    public Guid VersionId { get; set; }
    public string Source { get; set; } = "";
    /// <summary>As <see cref="DeviceSoftwareEntity.OtherSources"/>.</summary>
    public string OtherSources { get; set; } = "";
    public DateTimeOffset? LastSeenAt { get; set; }
    /// <summary>As <see cref="DeviceSoftwareEntity.InstalledOn"/>.</summary>
    public DateOnly? InstalledOn { get; set; }
}

public sealed class DeviceRelationEntity
{
    public Guid ChildDeviceId { get; set; }
    public Guid? ParentDeviceId { get; set; }
    public string? ParentHostRecordId { get; set; }
    public string? Cluster { get; set; }
    public DateTimeOffset PlacementSince { get; set; }
    public string? LinkedParentTopdeskId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UnknownClusterEntity
{
    public Guid Id { get; set; }
    public string ClusterKey { get; set; } = "";
    public string? Hostname { get; set; }
    public string? Serial { get; set; }
    public string? SuggestedTemplate { get; set; }
    public string Sources { get; set; } = "";
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public bool Resolved { get; set; }
}

public sealed class MatchCandidateEntity
{
    public Guid Id { get; set; }
    public Guid SourceRecordEntityId { get; set; }
    public string Outcome { get; set; } = "";
    public string? Reason { get; set; }
    public string CandidatesJson { get; set; } = "[]";
    public string Status { get; set; } = "open";
    /// <summary>Identity hash of the record when the candidate was last updated; a dismissed candidate stays dismissed while it is unchanged.</summary>
    public string? IdentityHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
}

public sealed class AlertEntity
{
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public string DedupKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string Details { get; set; } = "";
    public Guid? DeviceId { get; set; }
    /// <summary>open, acknowledged, suppressed, resolved.</summary>
    public string Status { get; set; } = "open";
    public int OccurrenceCount { get; set; } = 1;
    public DateTimeOffset FirstRaisedAt { get; set; }
    public DateTimeOffset LastRaisedAt { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    /// <summary>
    /// With two channels: the channels ("Email", "TopdeskIncident") already delivered for the notification that is still
    /// being sent, so a failing channel is retried alone and the other one does not send again. Null once complete.
    /// </summary>
    public string? SentChannels { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? SuppressedUntil { get; set; }
    public string? TopdeskIncidentId { get; set; }
    /// <summary>True for items of the first run after enabling a type: reported in the baseline report, not sent individually.</summary>
    public bool Baseline { get; set; }
}

public sealed class SyncRunEntity
{
    public Guid Id { get; set; }
    public string Job { get; set; } = "";
    public string? IntegrationId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string Status { get; set; } = "running";
    public bool DryRun { get; set; }
    public int RecordsReturned { get; set; }
    public int RecordsChanged { get; set; }
    public int RecordsMissing { get; set; }
    public string? Summary { get; set; }
    public string? Error { get; set; }
}

/// <summary>How many devices (or open alerts) there were on a day, by what is counted. For reports over time.</summary>
public sealed class TrendCountEntity
{
    public DateOnly Day { get; set; }
    /// <summary>What is counted, see <see cref="Reporting.TrendRecorder"/>.</summary>
    public string Measure { get; set; } = "";
    /// <summary>For sources and alerts the kind as TopFeed stores it. Empty for the devices without a value.</summary>
    public string Value { get; set; } = "";
    /// <summary>Key of the TOPdesk template whose devices are counted. Empty for all devices together, which is what reports get.</summary>
    public string Template { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>A dashboard: which devices count and its tiles.</summary>
public sealed class DashboardEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string ConfigJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// A link that opens dashboards without signing in. Whoever has it sees them, so only a hash of its token is stored.
/// Revoking a link deletes the row; the audit log says who did it.
/// </summary>
public sealed class DashboardLinkEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>In the order they are shown.</summary>
    public List<Guid> DashboardIds { get; set; } = [];
    /// <summary>How long each dashboard stays when there are several.</summary>
    public int Seconds { get; set; }
    public bool Dark { get; set; }
    public string TokenHash { get; set; } = "";
    public string Prefix { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

/// <summary>
/// How many devices had a software version in a week. The names are stored with it: the version may be gone from the
/// catalog later.
/// </summary>
public sealed class SoftwareTrendEntity
{
    /// <summary>The Monday of the week.</summary>
    public DateOnly Week { get; set; }
    public Guid VersionId { get; set; }
    public string Product { get; set; } = "";
    public string Version { get; set; } = "";
    public int Devices { get; set; }
}

/// <summary>What Lenovo answered for a serial number, also when it does not know it, so that it is not asked in every run.</summary>
public sealed class WarrantyEntity
{
    /// <summary>Normalized as in <see cref="SourceRecordEntity.Serial"/>.</summary>
    public string Serial { get; set; } = "";
    public bool Found { get; set; }
    /// <summary>Lenovo has several devices with this serial number and TopFeed does not know which one it is.</summary>
    public bool Ambiguous { get; set; }
    public DateOnly? ShippedOn { get; set; }
    /// <summary>The warranties and contracts: a list of <see cref="Core.Model.WarrantyPeriod"/>.</summary>
    public string PeriodsJson { get; set; } = "[]";
    public DateTimeOffset CheckedAt { get; set; }

    /// <summary>The values for the device; null when Lenovo has none.</summary>
    public Core.Model.Warranty? Read() => !Found ? null : Core.Model.Warranty.Of(Json.TryRead<List<Core.Model.WarrantyPeriod>>(PeriodsJson) ?? [], ShippedOn);

    /// <summary>Takes over an answer.</summary>
    /// <returns>True when a value of the device is different now.</returns>
    public bool Set(Warranties.LenovoAnswer answer, DateTimeOffset now)
    {
        var before = Read()?.Fields().ToList() ?? [];
        CheckedAt = now;
        Ambiguous = answer.Result == Warranties.LenovoResult.Ambiguous;
        // Lenovo sometimes does not know a device it knew before. The dates it gave are still true.
        if (answer.Warranty is not { } w) return false;
        Found = true;
        ShippedOn = w.Shipped;
        PeriodsJson = Json.Write(w.Periods);
        return !before.SequenceEqual(w.Fields());
    }
}

/// <summary>A DNS zone as an integration last read it.</summary>
public sealed class DnsZoneEntity
{
    public string IntegrationId { get; set; } = "";
    public string Zone { get; set; } = "";
    /// <summary>Addresses and aliases: a list of <see cref="Core.Dns.DnsEntry"/>.</summary>
    public string EntriesJson { get; set; } = "[]";
    /// <summary>The names that came after the first reading, with the time: a <see cref="Core.Dns.DnsNews"/>; null without any.</summary>
    public string? NewsJson { get; set; }
    public DateTimeOffset ReadAt { get; set; }
}

/// <summary>
/// An option of a TOPdesk dropdown field, as seen on the template or on an asset. TOPdesk accepts only option IDs, so
/// TopFeed translates a value like "HP" into the ID of the option named "HP".
/// </summary>
public sealed class TopdeskOptionEntity
{
    public string FieldId { get; set; } = "";
    public string OptionId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>
/// A change TopFeed would make in TOPdesk and has not made yet: held back by dry run, or failed and retried. One row per
/// change (Key); each sync run replaces the rows of what it looked at (Scope), so the list is the current state, not a
/// per-run log.
/// </summary>
public sealed class PendingChangeEntity
{
    public long Id { get; set; }
    /// <summary>Unique per change, e.g. "fields:{deviceId}" or "sw-grid:{versionId}".</summary>
    public string Key { get; set; } = "";
    /// <summary>What a run recomputes as a whole, e.g. "device:{deviceId}" or "software".</summary>
    public string Scope { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? Reason { get; set; }
    public Guid? DeviceId { get; set; }
    public string? CausingIntegrations { get; set; }
    /// <summary>"Dry" (held back by dry run) or "Failed" (the write failed; retried at the next run).</summary>
    public string State { get; set; } = "Dry";
    public string? Error { get; set; }
    /// <summary>When TopFeed first found this change pending.</summary>
    public DateTimeOffset Since { get; set; }
    /// <summary>When a run last confirmed it.</summary>
    public DateTimeOffset CheckedAt { get; set; }
}

public sealed class PlannedActionEntity
{
    public long Id { get; set; }
    public Guid? RunId { get; set; }
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? Reason { get; set; }
    public Guid? DeviceId { get; set; }
    /// <summary>Planned (dry run), Executed, Failed.</summary>
    public string Status { get; set; } = "Planned";
    public string? Error { get; set; }
    public string? CausingIntegrations { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class IngestQueueEntity
{
    public Guid Id { get; set; }
    public string AgentId { get; set; } = "";
    public DateTimeOffset CollectedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

public sealed class ConfigAuditEntity
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string User { get; set; } = "";
    public string Area { get; set; } = "";
    public string Key { get; set; } = "";
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
}

public sealed class ApiKeyEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string KeyHash { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string Scope { get; set; } = "ingest";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>
/// Push agent credential (spec 8.1, per-device enrolment). The agent generates its own secret; only the SHA-256 hash is stored.
/// Status: pending (waits for an admin), approved, rejected, revoked.
/// </summary>
public sealed class AgentEnrollmentEntity
{
    public Guid Id { get; set; }
    public string AgentId { get; set; } = "";
    public string SecretHash { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string? Hostname { get; set; }
    public string? Serial { get; set; }
    public string? SmbiosUuid { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? OsName { get; set; }
    public string? AgentVersion { get; set; }
    public string? RemoteIp { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? LastContactAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecisionNote { get; set; }
    /// <summary>"manual" or "enrollment key &lt;name&gt;".</summary>
    public string? ApprovedVia { get; set; }
    /// <summary>Warning shown to the admin, e.g. the agent ID is already enrolled with another secret.</summary>
    public string? Warning { get; set; }
    /// <summary>Latest inventory received while pending; queued for processing on approval.</summary>
    public string? PendingPayloadJson { get; set; }
    /// <summary>Where the inventory would be written: { kind, deviceId, deviceName, method, text }.</summary>
    public string? PreviewJson { get; set; }
    /// <summary>Approved with "create the TOPdesk asset": the sync run creates it once the device shows up as unknown.</summary>
    public bool CreateAssetOnApproval { get; set; }
    public bool AssetCreated { get; set; }
    /// <summary>The integration proxy its last request came through; null when it reached TopFeed itself.</summary>
    public Guid? ProxyId { get; set; }
    /// <summary>Last check-in (agent 1.3 and later ask every few minutes whether a report is due).</summary>
    public DateTimeOffset? LastCheckInAt { get; set; }
    /// <summary>Last full inventory the server received from this agent.</summary>
    public DateTimeOffset? LastReportAt { get; set; }
    /// <summary>Why the server refused the agent's last inventory (HTTP 400, 413 or 422); cleared when one is accepted.</summary>
    public string? LastRefusal { get; set; }
    /// <summary>Why the agent registered, as it says itself (agent 1.6.1 and later).</summary>
    public string? RegisterReason { get; set; }
    public DateTimeOffset? LastRefusedAt { get; set; }
    /// <summary>An admin asked for a report at the next check-in; cleared when the report arrives.</summary>
    public DateTimeOffset? ReportRequestedAt { get; set; }
    public string? ReportRequestedBy { get; set; }
    /// <summary>Until then the agent reports on every check-in (for example while testing a custom.d script).</summary>
    public DateTimeOffset? FastUntil { get; set; }
    /// <summary>An admin asked the agent to update itself at the next check-in; cleared when it reports the new version.</summary>
    public DateTimeOffset? UpdateRequestedAt { get; set; }
    /// <summary>Server address the agent used for its last check-in (main address or another one, e.g. a reverse proxy).</summary>
    public string? LastServerUrl { get; set; }
    /// <summary>ID of the TopFeed signing key the agent trusts (agent 1.4 and later); null when it has none.</summary>
    public string? SigningKeyId { get; set; }
    /// <summary>
    /// How the agent can replace itself, as it reported: "signed" (checks TopFeed's signature), "tls" (only over a
    /// verified connection) or "none" (certificate check off and no TopFeed key).
    /// </summary>
    public string? UpdateMode { get; set; }
    /// <summary>"windows", "linux" or "macos", as the agent reported at check-in (agent 1.5 and later).</summary>
    public string? Platform { get; set; }
    /// <summary>The device allows updates started by TopFeed (install option -AllowUpdate); null before agent 1.5.</summary>
    public bool? AllowsUpdate { get; set; }
    /// <summary>The device runs extensions from TopFeed (install option -AllowExtensions); null before agent 1.5.</summary>
    public bool? AllowsExtensions { get; set; }
    /// <summary>
    /// Warnings and errors the agent logged since its report before, as it sent them with its last report: JSON list of
    /// <see cref="Sync.AgentNote"/>. Null for agents before 1.8, which send none; an empty list when there were none.
    /// </summary>
    public string? NotesJson { get; set; }
    /// <summary>The device allows collecting accounts and access (install option -CollectAccess); null before agent 1.8.</summary>
    public bool? CollectsAccess { get; set; }
}
