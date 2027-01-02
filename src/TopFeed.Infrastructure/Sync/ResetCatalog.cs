using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <summary>What a reset clears together. <see cref="Data"/> always; the others when chosen; <see cref="Kept"/> only with "Everything".</summary>
public enum ResetGroup { Data, Topdesk, Sources, Rules, Notifications, Agents, Kept }

/// <summary>
/// The one list that says for every table and every stored setting which <see cref="ResetGroup"/> it belongs to. A new table
/// or setting must be added here: a test fails otherwise.
/// </summary>
public static class ResetCatalog
{
    /// <summary>Tables that belong to one group as a whole. The tables in <see cref="ByRow"/> hold rows of several.</summary>
    public static readonly IReadOnlyDictionary<Type, ResetGroup> Tables = new Dictionary<Type, ResetGroup>
    {
        [typeof(DeviceEntity)] = ResetGroup.Data,
        [typeof(SourceRecordEntity)] = ResetGroup.Data,
        [typeof(SourceRecordSoftwareEntity)] = ResetGroup.Data,   // shares the table of the records
        [typeof(MacEntryEntity)] = ResetGroup.Data,
        [typeof(DeviceFieldHistoryEntity)] = ResetGroup.Data,
        [typeof(TopdeskPushedStateEntity)] = ResetGroup.Data,
        [typeof(SoftwareVersionEntity)] = ResetGroup.Data,
        [typeof(DeviceSoftwareEntity)] = ResetGroup.Data,
        [typeof(ClusterSoftwareEntity)] = ResetGroup.Data,
        [typeof(DeviceRelationEntity)] = ResetGroup.Data,
        [typeof(UnknownClusterEntity)] = ResetGroup.Data,
        [typeof(MatchCandidateEntity)] = ResetGroup.Data,
        [typeof(AlertEntity)] = ResetGroup.Data,
        [typeof(SyncRunEntity)] = ResetGroup.Data,
        [typeof(PlannedActionEntity)] = ResetGroup.Data,
        [typeof(PendingChangeEntity)] = ResetGroup.Data,
        [typeof(TopdeskOptionEntity)] = ResetGroup.Data,
        [typeof(TrendCountEntity)] = ResetGroup.Data,
        [typeof(SoftwareTrendEntity)] = ResetGroup.Data,
        [typeof(WarrantyEntity)] = ResetGroup.Data,
        [typeof(DnsZoneEntity)] = ResetGroup.Data,
        [typeof(IngestQueueEntity)] = ResetGroup.Data,
        [typeof(ProxySnapshotEntity)] = ResetGroup.Data,
        [typeof(ProxySnapshotPartEntity)] = ResetGroup.Data,
        [typeof(AgentEnrollmentEntity)] = ResetGroup.Agents,
        // Its integrations go with it. The proxy registers again and waits for an admin.
        [typeof(IntegrationProxyEntity)] = ResetGroup.Sources,
        [typeof(ConfigAuditEntity)] = ResetGroup.Kept,
        // A screen in the office keeps its link; its dashboards fill again with the next sync runs.
        [typeof(DashboardEntity)] = ResetGroup.Kept,
        [typeof(DashboardLinkEntity)] = ResetGroup.Kept,
    };

    /// <summary>Tables whose rows belong to different groups; <see cref="ResetService"/> says which.</summary>
    public static readonly IReadOnlyDictionary<Type, string> ByRow = new Dictionary<Type, string>
    {
        [typeof(SettingEntity)] = "by key, see Settings",
        [typeof(IntegrationEntity)] = "TOPdesk: Topdesk; the others: Sources. Kept ones are switched off",
        [typeof(ApiKeyEntity)] = "enrollment keys: Agents; the others: Kept",
        [typeof(SoftwareProductEntity)] = "Data; products that are not tracked: Rules, the choice is a setting",
    };

    /// <summary>Stored settings by key. A key that ends with ':' stands for all keys that start with it.</summary>
    public static readonly IReadOnlyDictionary<string, ResetGroup> Settings = new Dictionary<string, ResetGroup>(StringComparer.Ordinal)
    {
        [NotificationDispatcher.StateKey] = ResetGroup.Data,
        [WriteReview.Setting] = ResetGroup.Data,
        [SyncOrchestrator.RemergeStateKey] = ResetGroup.Data,
        [SyncOrchestrator.StepSecondsKey] = ResetGroup.Data,
        [ModelNames.StateKey] = ResetGroup.Data,
        [TopdeskSerial.BasisKey] = ResetGroup.Data,
        [TopdeskReader.CursorKey] = ResetGroup.Data,
        [GridColumnWatch.SettingKey] = ResetGroup.Data,
        [ClusterClaim.KeyPrefix] = ResetGroup.Data,

        [SettingKeys.TopdeskMapping] = ResetGroup.Topdesk,
        // Numbers already given in TOPdesk: kept with the data, so a deleted asset's number is not given again.
        [AssetIdNumbering.Setting] = ResetGroup.Topdesk,
        [SettingKeys.TopdeskCard] = ResetGroup.Topdesk,
        [AssetCardKeys.SettingKey] = ResetGroup.Topdesk,

        [SettingKeys.Rules] = ResetGroup.Rules,
        [SettingKeys.Fields] = ResetGroup.Rules,
        [SettingKeys.SupportLinks] = ResetGroup.Rules,
        [SettingKeys.Notifications] = ResetGroup.Notifications,
        [SettingKeys.Agent] = ResetGroup.Agents,
        [SettingKeys.AgentExtensions] = ResetGroup.Agents,

        // Switched on by every reset, its other choices stay.
        [SettingKeys.DryRun] = ResetGroup.Kept,
        [SettingKeys.ReverseProxy] = ResetGroup.Kept,
        [SettingKeys.NetworkAccess] = ResetGroup.Kept,
        [SettingKeys.SignIn] = ResetGroup.Kept,
        // Forwarding of the audit log: a reset is still sent to the syslog server.
        [SettingKeys.Syslog] = ResetGroup.Kept,
        [CertificateAlerts.ServerCertificateKey] = ResetGroup.Kept,
        [CertificateAlerts.TrustedCasKey] = ResetGroup.Kept,
        [LocalAdminKey] = ResetGroup.Kept,
        [LocalViewersKey] = ResetGroup.Kept,
        // Installed agents trust this key.
        [AgentSigning.SettingKey] = ResetGroup.Kept,
        [Explore.ExploreSavedViews.Setting] = ResetGroup.Kept,
        [DeviceColumnChoice.KeyPrefix] = ResetGroup.Kept,
        // Column names and types of the feed for Excel and Power BI: reports already built rely on them.
        [SettingKeys.Reporting] = ResetGroup.Kept,
        [SettingKeys.Assistants] = ResetGroup.Kept,
    };

    /// <summary>Owned by the host project (LocalAdminService); a test compares the two.</summary>
    public const string LocalAdminKey = "local_admin";
    /// <inheritdoc cref="LocalAdminKey"/>
    public const string LocalViewersKey = "local_viewers";

    /// <summary>The group of a stored setting; null when it is not in the list.</summary>
    public static ResetGroup? GroupOf(string settingKey) =>
        Settings.TryGetValue(settingKey, out var group) ? group
        : Settings.Where(s => s.Key.EndsWith(':') && settingKey.StartsWith(s.Key, StringComparison.Ordinal)).Select(s => (ResetGroup?)s.Value).FirstOrDefault();
}
