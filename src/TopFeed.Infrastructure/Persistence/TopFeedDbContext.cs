using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Persistence;

public sealed class TopFeedDbContext(DbContextOptions<TopFeedDbContext> options) : DbContext(options)
{
    public DbSet<IntegrationEntity> Integrations => Set<IntegrationEntity>();
    public DbSet<SettingEntity> Settings => Set<SettingEntity>();
    public DbSet<DeviceEntity> Devices => Set<DeviceEntity>();
    public DbSet<SourceRecordEntity> SourceRecords => Set<SourceRecordEntity>();
    public DbSet<SourceRecordSoftwareEntity> SourceRecordSoftware => Set<SourceRecordSoftwareEntity>();
    public DbSet<MacEntryEntity> MacEntries => Set<MacEntryEntity>();
    public DbSet<DeviceFieldHistoryEntity> FieldHistory => Set<DeviceFieldHistoryEntity>();
    public DbSet<TopdeskPushedStateEntity> PushedState => Set<TopdeskPushedStateEntity>();
    public DbSet<SoftwareProductEntity> SoftwareProducts => Set<SoftwareProductEntity>();
    public DbSet<SoftwareVersionEntity> SoftwareVersions => Set<SoftwareVersionEntity>();
    public DbSet<DeviceSoftwareEntity> DeviceSoftware => Set<DeviceSoftwareEntity>();
    public DbSet<ClusterSoftwareEntity> ClusterSoftware => Set<ClusterSoftwareEntity>();
    public DbSet<DeviceRelationEntity> Relations => Set<DeviceRelationEntity>();
    public DbSet<UnknownClusterEntity> UnknownClusters => Set<UnknownClusterEntity>();
    public DbSet<MatchCandidateEntity> MatchCandidates => Set<MatchCandidateEntity>();
    public DbSet<AgentEnrollmentEntity> AgentEnrollments => Set<AgentEnrollmentEntity>();
    public DbSet<AlertEntity> Alerts => Set<AlertEntity>();
    public DbSet<SyncRunEntity> SyncRuns => Set<SyncRunEntity>();
    public DbSet<PlannedActionEntity> PlannedActions => Set<PlannedActionEntity>();
    public DbSet<PendingChangeEntity> PendingChanges => Set<PendingChangeEntity>();
    public DbSet<TopdeskOptionEntity> TopdeskOptions => Set<TopdeskOptionEntity>();
    public DbSet<IngestQueueEntity> IngestQueue => Set<IngestQueueEntity>();
    public DbSet<ConfigAuditEntity> ConfigAudit => Set<ConfigAuditEntity>();
    public DbSet<ApiKeyEntity> ApiKeys => Set<ApiKeyEntity>();
    public DbSet<TrendCountEntity> TrendCounts => Set<TrendCountEntity>();
    public DbSet<DashboardEntity> Dashboards => Set<DashboardEntity>();
    public DbSet<DashboardLinkEntity> DashboardLinks => Set<DashboardLinkEntity>();
    public DbSet<SoftwareTrendEntity> SoftwareTrends => Set<SoftwareTrendEntity>();
    public DbSet<WarrantyEntity> Warranties => Set<WarrantyEntity>();
    public DbSet<IntegrationProxyEntity> IntegrationProxies => Set<IntegrationProxyEntity>();
    public DbSet<DnsZoneEntity> DnsZones => Set<DnsZoneEntity>();
    public DbSet<ProxySnapshotEntity> ProxySnapshots => Set<ProxySnapshotEntity>();
    public DbSet<ProxySnapshotPartEntity> ProxySnapshotParts => Set<ProxySnapshotPartEntity>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        // SourceRecordSoftwareEntity shares the row of its record and has one nullable column. That a record without a
        // software report yields no instance is what is wanted, so the model warning about it says nothing new.
        options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.OptionalDependentWithoutIdentifyingPropertyWarning));

    /// <summary>Text at a path of a jsonb column (PostgreSQL's <c>jsonb_extract_path_text</c>); only in queries.</summary>
    public static string? JsonText(string json, string key) => throw new NotSupportedException();
    /// <inheritdoc cref="JsonText(string, string)"/>
    public static string? JsonText(string json, string key, string child) => throw new NotSupportedException();

    protected override void OnModelCreating(ModelBuilder b)
    {
        foreach (var types in new[] { new[] { typeof(string), typeof(string) }, [typeof(string), typeof(string), typeof(string)] })
            b.HasDbFunction(typeof(TopFeedDbContext).GetMethod(nameof(JsonText), types)!).HasName("jsonb_extract_path_text").IsBuiltIn().HasParameter("json").HasStoreType("jsonb");
        b.Entity<IntegrationEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.SettingsJson).HasColumnType("jsonb");
            e.HasIndex(x => new { x.ProxyId, x.ProxyKey }).IsUnique();
        });
        b.Entity<IntegrationProxyEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SecretHash).IsUnique();
        });
        b.Entity<ProxySnapshotEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.IntegrationId);
            e.Property(x => x.WarningsJson).HasColumnType("jsonb");
        });
        b.Entity<ProxySnapshotPartEntity>(e =>
        {
            e.HasKey(x => new { x.SnapshotId, x.Number });
            e.HasOne<ProxySnapshotEntity>().WithMany().HasForeignKey(x => x.SnapshotId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SettingEntity>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.ValueJson).HasColumnType("jsonb");
        });
        b.Entity<DeviceEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.TopdeskAssetId).IsUnique();
            e.HasIndex(x => x.Dirty).HasFilter("dirty");
            e.HasIndex(x => x.TopdeskSerial); // also finds the rows that are still null (not computed yet)
            e.Property(x => x.TopdeskFieldsJson).HasColumnType("jsonb");
            e.Property(x => x.MergedJson).HasColumnType("jsonb");
            e.Property(x => x.DnsNamesJson).HasColumnType("jsonb");
        });
        b.Entity<SourceRecordEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.IntegrationId, x.RecordId }).IsUnique();
            e.HasIndex(x => x.DeviceId);
            e.HasIndex(x => x.Serial);
            e.HasIndex(x => x.Hostname);
            e.HasIndex(x => x.NeedsMatch).HasFilter("needs_match");
            // Looked up by value in the sync run and on the review pages. Partial where most rows have no value, and
            // only on columns that rarely change (an index on a column written at every pull would cost every pull).
            e.HasIndex(x => x.ClusterId).HasFilter("cluster_id is not null");
            e.HasIndex(x => x.SmbiosUuid).HasFilter("smbios_uuid is not null");
            e.HasIndex(x => x.SupersededBy).HasFilter("superseded_by is not null");
            e.HasIndex(x => x.MatchOutcome);
            e.HasIndex(x => x.HardwareChanged).HasFilter("hardware_changed");
            // Devices and clusters are not deleted by the code (a deleted TOPdesk asset unlinks its records first), records
            // only long after their source dropped them (HistoryCleanup); the keys keep references valid, and SET NULL
            // matches what that unlinking does.
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<UnknownClusterEntity>().WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<SourceRecordEntity>().WithMany().HasForeignKey(x => x.SupersededBy).OnDelete(DeleteBehavior.SetNull);
            // No key on integration_id: deleting an integration keeps its records (soft-deleted) for the history.
            e.Property(x => x.NormalizedJson).HasColumnType("jsonb");
            e.Property(x => x.RawFieldsJson).HasColumnType("jsonb");
            e.Property(x => x.MatchEvidenceJson).HasColumnType("jsonb");
            e.Property(x => x.IdentityHistoryJson).HasColumnType("jsonb");
        });
        // The software report shares the row of its record (table splitting): a column of source_records that only
        // queries on this entity select.
        b.Entity<SourceRecordSoftwareEntity>(e =>
        {
            e.ToTable("source_records");
            e.HasKey(x => x.Id);
            e.Property(x => x.SoftwareJson).HasColumnType("jsonb");
            e.HasOne<SourceRecordEntity>().WithOne().HasForeignKey<SourceRecordSoftwareEntity>(x => x.Id);
        });
        b.Entity<MacEntryEntity>(e =>
        {
            e.HasKey(x => new { x.Mac, x.DeviceId });
            e.HasIndex(x => x.DeviceId);
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeviceFieldHistoryEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.DeviceId, x.At });
            e.HasIndex(x => x.At); // history retention deletes by age
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TopdeskPushedStateEntity>(e => e.HasKey(x => new { x.TopdeskAssetId, x.FieldId }));
        b.Entity<SoftwareProductEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ProductKey).IsUnique();
        });
        b.Entity<SoftwareVersionEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProductId, x.Version }).IsUnique();
            // A product with versions is not deleted: its versions may carry TOPdesk software assets.
            e.HasOne<SoftwareProductEntity>().WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DeviceSoftwareEntity>(e =>
        {
            e.HasKey(x => new { x.DeviceId, x.VersionId });
            e.HasIndex(x => x.VersionId);
            e.HasIndex(x => x.FirstReportedAt).HasFilter("not already_there"); // what was installed lately
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SoftwareVersionEntity>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ClusterSoftwareEntity>(e =>
        {
            e.HasKey(x => new { x.ClusterId, x.VersionId });
            e.HasIndex(x => x.VersionId);
            e.HasOne<UnknownClusterEntity>().WithMany().HasForeignKey(x => x.ClusterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SoftwareVersionEntity>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeviceRelationEntity>(e =>
        {
            e.HasKey(x => x.ChildDeviceId);
            e.HasIndex(x => x.ParentDeviceId).HasFilter("parent_device_id is not null");
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.ChildDeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.ParentDeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<UnknownClusterEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ClusterKey).IsUnique();
            e.HasIndex(x => x.Resolved).HasFilter("not resolved");
            e.Property(x => x.DetailsJson).HasColumnType("jsonb");
        });
        b.Entity<AgentEnrollmentEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.SecretHash }).IsUnique();
            e.HasIndex(x => x.Status);
            e.Property(x => x.PendingPayloadJson).HasColumnType("jsonb");
            e.Property(x => x.PreviewJson).HasColumnType("jsonb");
        });
        b.Entity<MatchCandidateEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.SourceRecordEntityId).IsUnique().HasFilter("status = 'open'");
            e.HasIndex(x => new { x.SourceRecordEntityId, x.Status }); // dismissed decisions of a record
            e.HasOne<SourceRecordEntity>().WithMany().HasForeignKey(x => x.SourceRecordEntityId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.CandidatesJson).HasColumnType("jsonb");
        });
        b.Entity<AlertEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DedupKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.Type });
            e.HasIndex(x => x.DeviceId).HasFilter("device_id is not null");
            // An alert outlives its device as history.
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<SyncRunEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.FinishedAt); // history retention deletes by age
        });
        b.Entity<PlannedActionEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RunId);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.DeviceId, x.CreatedAt }).HasFilter("device_id is not null");
            // The activity log outlives its run (history retention) and its device.
            e.HasOne<SyncRunEntity>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<TopdeskOptionEntity>(e => e.HasKey(x => new { x.FieldId, x.OptionId }));
        b.Entity<PendingChangeEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => x.Scope);
            e.HasIndex(x => x.DeviceId);
            // A pending change of a device that is gone has nothing left to change (SavePendingAsync drops those too).
            e.HasOne<DeviceEntity>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<IngestQueueEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.CollectedAt }).IsUnique();
            e.HasIndex(x => x.Status).HasFilter("status = 'pending'");
            e.Property(x => x.PayloadJson).HasColumnType("jsonb");
        });
        b.Entity<ConfigAuditEntity>(e => e.HasKey(x => x.Id));
        b.Entity<TrendCountEntity>(e =>
        {
            e.HasKey(x => new { x.Day, x.Measure, x.Value, x.Template });
            e.Property(x => x.Template).HasDefaultValue("");
        });
        b.Entity<DashboardEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.ConfigJson).HasColumnType("jsonb");
        });
        b.Entity<DashboardLinkEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Prefix);
        });
        b.Entity<SoftwareTrendEntity>(e => e.HasKey(x => new { x.Week, x.VersionId }));
        b.Entity<WarrantyEntity>(e =>
        {
            e.HasKey(x => x.Serial);
            e.Property(x => x.PeriodsJson).HasColumnType("jsonb");
        });
        b.Entity<DnsZoneEntity>(e =>
        {
            e.HasKey(x => new { x.IntegrationId, x.Zone });
            e.Property(x => x.EntriesJson).HasColumnType("jsonb");
            e.Property(x => x.NewsJson).HasColumnType("jsonb");
        });
        b.Entity<ApiKeyEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Prefix);
        });
    }
}
