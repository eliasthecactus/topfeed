using System.Reflection;
using TopFeed.Core.Alerts;
using TopFeed.Core.Model;
using TopFeed.Core.Software;
using TopFeed.Sources.Fake;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TopFeed.Integration.Tests;

/// <summary>Findings of the independent review of the sync layer (F1 to F8).</summary>
[Collection("pipeline")]
public sealed class SyncReviewTests
{
    private sealed record Linked(Guid Id, string TopdeskAssetId, List<Guid> Records);

    /// <summary>A device of a mapped template with linked records and MAC addresses.</summary>
    private static async Task<Linked> LinkedDeviceAsync(Pipeline p)
    {
        var d = await p.QueryAsync(db => db.Devices
            .Where(d => d.TopdeskTemplateId == FakeTopdeskClient.ComputerTemplateId
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted) && db.MacEntries.Any(m => m.DeviceId == d.Id))
            .OrderBy(d => d.TopdeskAssetId).Select(d => new { d.Id, d.TopdeskAssetId }).FirstAsync());
        var records = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == d.Id && !r.IsDeleted).Select(r => r.Id).ToListAsync());
        return new Linked(d.Id, d.TopdeskAssetId, records);
    }

    private static Task<int> StillLinkedAsync(Pipeline p, Linked d) =>
        p.QueryAsync(db => db.SourceRecords.CountAsync(r => d.Records.Contains(r.Id) && r.DeviceId == d.Id));

    private static async Task<MatchingService> MatchingAsync(Pipeline p, Func<Task>? beforeFinish = null)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var rules = await settings.RulesAsync();
        return new MatchingService(rules.ToMatchSettings(), rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), await settings.MappingAsync())
        { BeforeFinish = beforeFinish };
    }

    // ---------------------------------------------------------------- F1

    [Fact]
    public async Task An_asset_moved_to_a_template_that_is_not_mapped_keeps_its_records()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await LinkedDeviceAsync(p);
        var macs = await p.QueryAsync(db => db.MacEntries.CountAsync(m => m.DeviceId == d.Id));
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        Assert.DoesNotContain(mapping.HardwareTemplates, t => t.Reference is "Notebook" or FakeTopdeskClient.NotebookTemplateId);
        Assert.True(p.Topdesk.MoveAsset(d.TopdeskAssetId, FakeTopdeskClient.NotebookTemplateId));

        await p.RunAsync();

        // Out of scope, like the assets of a template taken off the mapping page: not read, but nothing of it is gone.
        Assert.Null(await p.QueryAsync(db => db.Devices.Where(x => x.Id == d.Id).Select(x => x.TopdeskReadAt).SingleAsync()));
        Assert.Equal(d.Records.Count, await StillLinkedAsync(p, d));
        Assert.Equal(macs, await p.QueryAsync(db => db.MacEntries.CountAsync(m => m.DeviceId == d.Id)));

        // Moved back, it is the same device again, with its records.
        Assert.True(p.Topdesk.MoveAsset(d.TopdeskAssetId, FakeTopdeskClient.ComputerTemplateId));
        await p.RunAsync();
        Assert.NotNull(await p.QueryAsync(db => db.Devices.Where(x => x.Id == d.Id).Select(x => x.TopdeskReadAt).SingleAsync()));
        Assert.Equal(d.Records.Count, await StillLinkedAsync(p, d));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_asset_missing_from_the_read_that_still_exists_is_left_untouched(bool confirmationFails)
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await LinkedDeviceAsync(p);
        var before = await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(x => x.Id == d.Id));
        var macs = await p.QueryAsync(db => db.MacEntries.CountAsync(m => m.DeviceId == d.Id));
        // The list leaves the asset out (a read that returned only part of the inventory, below the guard).
        p.Topdesk.HideFromList(d.TopdeskAssetId);
        if (confirmationFails) p.Topdesk.FailGetAsset(d.TopdeskAssetId);

        await p.RunAsync();

        var after = await p.QueryAsync(db => db.Devices.AsNoTracking().SingleAsync(x => x.Id == d.Id));
        Assert.NotNull(after.TopdeskReadAt);
        Assert.Equal(before.TopdeskFieldsJson, after.TopdeskFieldsJson);
        Assert.Equal(d.Records.Count, await StillLinkedAsync(p, d));
        Assert.Equal(macs, await p.QueryAsync(db => db.MacEntries.CountAsync(m => m.DeviceId == d.Id)));

        // Really deleted (and TOPdesk says so): the records are free, the MAC addresses gone.
        p.Topdesk.FailGetAsset(d.TopdeskAssetId, false);
        Assert.True(p.Topdesk.RemoveAsset(d.TopdeskAssetId));
        await p.RunAsync();
        Assert.Null(await p.QueryAsync(db => db.Devices.Where(x => x.Id == d.Id).Select(x => x.TopdeskReadAt).SingleAsync()));
        Assert.Equal(0, await StillLinkedAsync(p, d));
        Assert.Equal(0, await p.QueryAsync(db => db.MacEntries.CountAsync(m => m.DeviceId == d.Id)));
    }

    // ---------------------------------------------------------------- F7

    [Fact]
    public async Task A_deleted_asset_also_frees_its_soft_deleted_records()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await LinkedDeviceAsync(p);
        var gone = d.Records[0];
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == gone).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true).SetProperty(r => r.NeedsMatch, false)));
        Assert.True(p.Topdesk.RemoveAsset(d.TopdeskAssetId));

        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await TopdeskReader.ReadAsync(db, p.Topdesk, mapping, DateTimeOffset.UtcNow, default);

        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == gone));
        Assert.Null(record.DeviceId);
        Assert.True(record.IsDeleted);
        // A deleted record is not matched; the others are.
        Assert.False(record.NeedsMatch);
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => d.Records.Contains(r.Id) && r.Id != gone).AllAsync(r => r.DeviceId == null && r.NeedsMatch)));
    }

    [Fact]
    public void A_status_stored_as_an_option_id_becomes_its_name_without_counting_as_a_change()
    {
        var d = new DeviceEntity { TopdeskAssetId = "a1", TopdeskStatus = "opt-2", StatusSetByTopFeed = "opt-2" };
        var a = new TopdeskAsset("a1", "NB-1", "tpl-1", null, "Inactive", false, new Dictionary<string, string?>()) { StatusOptionId = "opt-2" };

        Assert.True(TopdeskReader.SameStatus(d.TopdeskStatus, a));
        TopdeskReader.SetStatus(d, a);

        Assert.Equal("Inactive", d.TopdeskStatus);
        Assert.Equal("Inactive", d.StatusSetByTopFeed); // still recognised as the status TopFeed set
        Assert.False(TopdeskReader.SameStatus("opt-1", a));
    }

    // ---------------------------------------------------------------- F2

    [Fact]
    public async Task No_asset_is_created_for_an_approved_agent_while_a_match_candidate_is_open()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        await p.RunAsync();
        var device = FakeFleet.Default.Devices.First(d => !d.InTopdesk && d.Serial is not null && d.SmbiosUuid is not null && d.Kind == FakeKind.Notebook);
        var agentId = Guid.NewGuid();
        var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await svc.EnrollAsync(new EnrollRequest(agentId, secret, device.Hostname, device.Serial, device.SmbiosUuid, device.Manufacturer, device.Model, device.OsName, "1.5.0"), null, "10.0.0.5");
        var auth = await svc.AuthenticateAsync(agentId.ToString(), secret);
        await svc.HoldPayloadAsync(auth.Enrollment!.Id, new PushPayload
        {
            AgentId = agentId, AgentVersion = "1.5.0", CollectedAt = DateTimeOffset.UtcNow, Hostname = device.Hostname, SerialNumber = device.Serial,
            SmbiosUuid = device.SmbiosUuid, Manufacturer = device.Manufacturer, Model = device.Model,
            Os = new PushOs("Windows", device.OsName, device.OsVersion, null), SoftwareInventoryComplete = false,
        });
        bool Created() => p.Topdesk.Writes.Any(w => w.Kind == "create" && string.Equals(w.Payload["@name"], device.Hostname, StringComparison.OrdinalIgnoreCase));
        Task<AgentEnrollmentEntity> Enrollment() => p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(x => x.Id == auth.Enrollment.Id));

        // A dry run first, so the unknown device exists while the asset does not.
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = true }, "admin");
        Assert.True((await svc.ApproveAsync(auth.Enrollment.Id, "admin", createAsset: true)).Ok);
        await p.Orchestrator.RunAsync("manual");
        Assert.False(Created());
        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .SingleAsync(r => r.IntegrationId == PushIngest.IntegrationId && r.RecordId == agentId.ToString() && !r.IsDeleted));
        Assert.NotNull(record.ClusterId);
        var other = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == record.ClusterId && !r.IsDeleted)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.MatchOutcome }).FirstAsync());

        // One record of the unknown device may belong to an existing asset: the decision is open.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Candidate")));
        await settings.SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "admin");
        await p.Orchestrator.RunAsync("manual");
        Assert.True(await p.QueryAsync(db => db.SourceRecords.AnyAsync(r => r.Id == other.Id && r.MatchOutcome == "Candidate")));
        Assert.False(Created());
        Assert.False((await Enrollment()).AssetCreated);

        // Decided: the asset is created.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, other.MatchOutcome)));
        await p.Orchestrator.RunAsync("manual");
        Assert.True(Created());
        Assert.True((await Enrollment()).AssetCreated);
    }

    [Fact]
    public async Task The_candidate_stays_open_through_the_run_that_must_not_create_the_asset()
    {
        // Guards the test above: the run it relies on must leave a hand-set candidate state alone.
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var id = await p.QueryAsync(db => db.SourceRecords.Where(r => r.ClusterId != null && !r.IsDeleted).OrderBy(r => r.Id).Select(r => r.Id).FirstAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Candidate")));
        await p.RunAsync();
        Assert.Equal("Candidate", await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == id).Select(r => r.MatchOutcome).SingleAsync()));
    }

    [Fact]
    public async Task The_preview_index_finds_an_asset_by_its_hostname_field()
    {
        await using var p = await Pipeline.CreateAsync();
        foreach (var id in new[] { "push-agent", "ad", "intune", "crowdstrike", "splashtop", "vcenter-1" }) p.EmptySources.Add(id);
        var device = FakeFleet.Default.Devices.First(d => d.InTopdesk && d.Serial is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal");
        var assetId = FakeTopdeskClient.AssetIdFor(device.Index);
        // The asset is named by its inventory number; the hostname is in its own field.
        var rename = p.Topdesk.GetType().GetField("_assets", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(p.Topdesk)!;
        var asset = rename.GetType().GetProperty("Item")!.GetValue(rename, [assetId])!;
        asset.GetType().GetProperty("Name")!.SetValue(asset, "INV-004711");
        await p.RunAsync();
        var deviceId = await p.QueryAsync(db => db.Devices.Where(x => x.TopdeskAssetId == assetId).Select(x => x.Id).SingleAsync());
        Assert.Equal("INV-004711", await p.QueryAsync(db => db.Devices.Where(x => x.Id == deviceId).Select(x => x.TopdeskName).SingleAsync()));
        var matching = await MatchingAsync(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        SourceRecord Agent(string hostname) => new()
        {
            Source = SourceKind.PushAgent, RecordId = Guid.NewGuid().ToString(), IntegrationId = PushIngest.IntegrationId, LastSeen = DateTimeOffset.UtcNow,
            Ids = new Identifiers { Hostname = hostname },
        };

        var found = await matching.BuildPreviewIndexAsync(db, Agent(device.Hostname.ToUpperInvariant() + ".corp.example.ch"), DateTimeOffset.UtcNow, default);
        Assert.NotNull(found.Get(deviceId));
        Assert.Equal(1, found.DeviceCount);
        // Still data, never a pattern.
        Assert.Equal(0, (await matching.BuildPreviewIndexAsync(db, Agent("%"), DateTimeOffset.UtcNow, default)).DeviceCount);
        Assert.Equal(0, (await matching.BuildPreviewIndexAsync(db, Agent("_"), DateTimeOffset.UtcNow, default)).DeviceCount);
    }

    // ---------------------------------------------------------------- F3

    [Fact]
    public async Task A_requested_revalidation_does_not_stay_set_on_a_record_with_a_manual_decision()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var record = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .Where(r => r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null && r.MatchOutcome == "Linked").OrderBy(r => r.Id).FirstAsync());
        Assert.True((await p.Resolution.BindAsync(record.Id, record.DeviceId!.Value, "admin")).Ok);
        await p.RunAsync();
        Assert.NotNull(await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == record.Id).Select(r => r.ManualIdentityHash).SingleAsync()));

        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == record.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.NeedsRevalidation, true)));
        await p.RunAsync();

        var after = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == record.Id));
        Assert.False(after.NeedsRevalidation);
        Assert.False(after.NeedsMatch);
        Assert.Equal(record.DeviceId, after.DeviceId);
    }

    [Fact]
    public async Task A_requested_revalidation_does_not_stay_set_on_a_record_of_a_device_outside_the_index()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var d = await LinkedDeviceAsync(p);
        // The device left the scope (its template is no longer read); its records stay linked.
        Assert.True(p.Topdesk.MoveAsset(d.TopdeskAssetId, FakeTopdeskClient.NotebookTemplateId));
        await p.RunAsync();
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == d.Records[0])
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.NeedsRevalidation, true)));

        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await (await MatchingAsync(p)).RunAsync(db, DateTimeOffset.UtcNow, default);

        var after = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == d.Records[0]));
        Assert.False(after.NeedsRevalidation);
        Assert.False(after.NeedsMatch);
        Assert.Equal(d.Id, after.DeviceId);
    }

    [Fact]
    public async Task A_record_marked_while_the_matching_runs_keeps_its_mark()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var ids = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.ManualIdentityHash == null)
            .OrderBy(r => r.Id).Select(r => r.Id).Take(2).ToListAsync());
        var (taken, late) = (ids[0], ids[1]);
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == taken).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true)));

        // Someone saves the rules (or creates an asset for an unknown device) while the run is past its last pass.
        var matching = await MatchingAsync(p, () => p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == late).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true))));
        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await matching.RunAsync(db, DateTimeOffset.UtcNow, default);

        Assert.False(await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == taken).Select(r => r.NeedsMatch).SingleAsync()));
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == late).Select(r => r.NeedsMatch).SingleAsync()));
        // The next run takes it.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
            await (await MatchingAsync(p)).RunAsync(db, DateTimeOffset.UtcNow, default);
        Assert.False(await p.QueryAsync(db => db.SourceRecords.AnyAsync(r => r.NeedsMatch && !r.IsDeleted)));
    }

    // ---------------------------------------------------------------- F4

    private static async Task<List<AlertEntity>> AlertsAsync(Pipeline p, Guid deviceId)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        // The agent gap alert is off by default.
        var n = await settings.NotificationsAsync();
        n = n with { Types = new(n.Types) { [AlertType.AgentGap] = n.Types[AlertType.AgentGap] with { Enabled = true } } };
        await AlertService.EvaluateAsync(db, await settings.RulesAsync(), n, await settings.MappingAsync(), DateTimeOffset.UtcNow, default);
        await db.SaveChangesAsync();
        return await db.Alerts.AsNoTracking().Where(a => a.DeviceId == deviceId && a.Status == "open").ToListAsync();
    }

    [Fact]
    public async Task An_agent_record_in_an_open_conflict_holds_back_the_agent_gap_alert()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var now = DateTimeOffset.UtcNow;
        var protecting = new[] { nameof(SourceKind.PushAgent), nameof(SourceKind.CrowdStrike) };
        var alive = new[] { nameof(SourceKind.Intune), nameof(SourceKind.ActiveDirectory) };
        var week = now.AddDays(-6);
        // An active Windows computer with an agent, also seen by Intune or AD in the last days.
        var found = await p.QueryAsync(db => db.Devices
            .Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && d.TopdeskStatus == "in use" && d.DeviceType == "Computer" && !d.IgnoreDynamicSync
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null && r.Source == "PushAgent" && r.MatchOutcome != "Conflict")
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null && alive.Contains(r.Source) && r.LastSeenAt > week && !r.IsDisabled)
                        && !db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && (r.IsDisabled || r.IsHidden || r.MatchOutcome == "Conflict")))
            .OrderBy(d => d.TopdeskAssetId).Select(d => new { d.Id, d.MergedJson }).ToListAsync());
        var deviceId = found.First(d => d.MergedJson.Contains("windows", StringComparison.OrdinalIgnoreCase)).Id;
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.CreatedAt, now.AddDays(-60))));
        Assert.DoesNotContain(await AlertsAsync(p, deviceId), a => a.Type == nameof(AlertType.AgentGap));

        // The agent records are in an open conflict: whether the device has an agent is not known. No alert.
        var agents = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == deviceId && protecting.Contains(r.Source)).Select(r => r.Id).ToListAsync());
        await p.QueryAsync(db => db.SourceRecords.Where(r => agents.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        Assert.DoesNotContain(await AlertsAsync(p, deviceId), a => a.Type == nameof(AlertType.AgentGap));

        // Decided against the device (the records are unlinked): now the gap is real.
        await p.QueryAsync(db => db.SourceRecords.Where(r => agents.Contains(r.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, (Guid?)null).SetProperty(r => r.MatchOutcome, "Unmatched")));
        Assert.Contains(await AlertsAsync(p, deviceId), a => a.Type == nameof(AlertType.AgentGap));
    }

    [Fact]
    public async Task A_device_listed_in_Intune_through_a_record_in_conflict_is_not_expected_in_AD()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        // A device with an Intune record that is not hybrid joined and an AD record, no push agent (it would report the domain).
        var candidates = await p.QueryAsync(db => db.Devices
            .Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && d.TopdeskStatus == "in use"
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null && r.Source == "Intune")
                        && db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && r.SupersededBy == null && r.Source == "ActiveDirectory")
                        && !db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted && (r.Source == "PushAgent" || r.IsDisabled || r.IsHidden || r.MatchOutcome == "Conflict")))
            .OrderBy(d => d.TopdeskAssetId).Select(d => d.Id).ToListAsync());
        Guid deviceId = default;
        foreach (var id in candidates)
        {
            var intune = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == id && r.Source == "Intune" && !r.IsDeleted).Select(r => r.NormalizedJson).ToListAsync());
            if (intune.Any(j => Json.Read<SourceRecord>(j).Field("join_type") is { } jt && jt.Contains("hybrid", StringComparison.OrdinalIgnoreCase))) continue;
            deviceId = id;
            break;
        }
        Assert.NotEqual(Guid.Empty, deviceId);
        // AD reports the computer account as disabled.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == deviceId && r.Source == "ActiveDirectory").ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDisabled, true)));
        async Task<string> StateAsync()
        {
            await using var db = await p.DbFactory.CreateDbContextAsync();
            await AlertService.EvaluateAsync(db, await settings.RulesAsync(), await settings.NotificationsAsync(), await settings.MappingAsync(), DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
            return (await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.ActivityState).SingleAsync())!;
        }
        // Listed in Intune, not hybrid: the AD account says nothing about the device.
        var listed = await StateAsync();
        Assert.NotEqual("inactive", listed);

        // The Intune record is in an open conflict: the device is still listed in Intune.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == deviceId && r.Source == "Intune").ExecuteUpdateAsync(s => s.SetProperty(r => r.MatchOutcome, "Conflict")));
        Assert.Equal(listed, await StateAsync());

        // Not in Intune at all: the disabled AD account counts.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == deviceId && r.Source == "Intune")
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, (Guid?)null).SetProperty(r => r.MatchOutcome, "Unmatched")));
        Assert.Equal("inactive", await StateAsync());
    }

    // ---------------------------------------------------------------- F5

    /// <summary>Forwards to the fake client; runs a hook before a call by method name.</summary>
    public class TopdeskProxy : DispatchProxy
    {
        public ITopdeskClient Inner { get; set; } = null!;
        public Action<string>? Before { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Before?.Invoke(targetMethod!.Name);
            return targetMethod!.Invoke(Inner, args);
        }

        public static (ITopdeskClient Client, TopdeskProxy Proxy) For(ITopdeskClient inner)
        {
            var client = Create<ITopdeskClient, TopdeskProxy>();
            var proxy = (TopdeskProxy)(object)client;
            proxy.Inner = inner;
            return (client, proxy);
        }
    }

    private static async Task<(UnknownClusterEntity Cluster, string Template, string Name, Dictionary<string, string?> Fields)> UnknownDeviceAsync(Pipeline p)
    {
        var clusters = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved && c.Hostname != null).OrderBy(c => c.ClusterKey).ToListAsync());
        foreach (var c in clusters)
        {
            var (name, template, fields) = await p.Resolution.ProposeAssetAsync(c.Id);
            if (template is not null && !string.IsNullOrWhiteSpace(name)) return (c, template.Key, name, fields);
        }
        throw new InvalidOperationException("No unknown device with a proposal.");
    }

    [Fact]
    public async Task A_new_asset_gets_the_serial_and_hostname_as_the_sources_report_them_not_the_matching_form()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var checkedAny = false;
        var clusters = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).ToListAsync());
        foreach (var c in clusters)
        {
            var records = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.ClusterId == c.Id && !r.IsDeleted).Select(r => r.NormalizedJson).ToListAsync());
            var parsed = records.Select(Json.Read<SourceRecord>).ToList();
            var hostnames = parsed.Select(r => r.Field(FieldKeys.Hostname)).OfType<string>().ToList();
            var serials = parsed.Select(r => r.Field(FieldKeys.Serial)).OfType<string>().ToList();
            // Only devices whose sources report another form than the matching key (a domain, lower or mixed case).
            if (!hostnames.Any(h => h != c.Hostname) && !serials.Any(s => s != c.Serial)) continue;
            var (_, _, fields) = await p.Resolution.ProposeAssetAsync(c.Id);
            if (c.Hostname is not null && hostnames.Count > 0) Assert.Contains(fields.Values, v => hostnames.Contains(v!));
            if (c.Serial is not null && serials.Count > 0) Assert.Contains(fields.Values, v => serials.Contains(v!));
            checkedAny = true;
        }
        Assert.True(checkedAny, "The demo data has no unknown device whose sources report another form than the matching key.");
    }

    [Fact]
    public async Task A_failure_before_TOPdesk_is_asked_releases_the_claim_on_the_unknown_device()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var (cluster, template, name, fields) = await UnknownDeviceAsync(p);
        var claim = ClusterClaim.Key(cluster.Id);
        var writes = p.Topdesk.Writes.Count;

        // The step between the claim and the TOPdesk call fails (it reads the known dropdown options).
        await p.QueryAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE topdesk_options RENAME TO topdesk_options_away"));
        await Assert.ThrowsAnyAsync<Exception>(() => p.Resolution.CreateAssetForClusterAsync(cluster.Id, template, name, fields, "admin"));
        await p.QueryAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE topdesk_options_away RENAME TO topdesk_options"));

        Assert.Equal(writes, p.Topdesk.Writes.Count);
        Assert.False(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
        Assert.False(await p.QueryAsync(db => db.Settings.AnyAsync(s => s.Key == claim)));

        // The admin can try again at once.
        var again = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template, name, fields, "admin");
        Assert.True(again.Ok, again.Message);
        Assert.True(again.Executed);
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
    }

    [Fact]
    public async Task A_request_cancelled_while_TOPdesk_creates_the_asset_still_finishes()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var (cluster, template, name, fields) = await UnknownDeviceAsync(p);
        using var cts = new CancellationTokenSource();
        var (client, proxy) = TopdeskProxy.For(p.Topdesk);
        // The browser tab is closed the moment TOPdesk is asked.
        proxy.Before = method => { if (method == nameof(ITopdeskClient.CreateAssetAsync)) cts.Cancel(); };
        p.TopdeskOverride = client;
        var writes = p.Topdesk.Writes.Count;

        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template, name, fields, "admin", cts.Token);

        Assert.True(result.Ok, result.Message);
        Assert.True(result.Executed);
        Assert.Single(p.Topdesk.Writes.Skip(writes), w => w.Kind == "create");
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
        // What follows the creation happened too: the records are matched in the next run, the run is closed.
        Assert.True(await p.QueryAsync(db => db.SourceRecords.Where(r => r.ClusterId == cluster.Id).AllAsync(r => r.NeedsMatch)));
        Assert.False(await p.QueryAsync(db => db.SyncRuns.AnyAsync(r => r.Job == "manual: create asset" && r.Status == "running")));
    }

    [Fact]
    public async Task A_planned_creation_is_not_reported_as_executed()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var (cluster, template, name, fields) = await UnknownDeviceAsync(p);
        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, template, name, fields, "admin");
        Assert.True(result.Ok, result.Message);
        Assert.False(result.Executed);
        Assert.False(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
    }

    // ---------------------------------------------------------------- F6

    private static async Task<Guid> AddInstallAsync(Pipeline p, Guid deviceId, string source, DateTimeOffset? missingSince)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var product = new SoftwareProductEntity { Id = Guid.CreateVersion7(), ProductKey = "name:test|ghost tool " + Guid.NewGuid().ToString("N"), DisplayName = $"Ghost Tool of {source}", CreatedAt = now };
        var version = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = product.Id, Version = "1.0", SourcesCsv = source, CreatedAt = now };
        db.SoftwareProducts.Add(product);
        db.SoftwareVersions.Add(version);
        db.DeviceSoftware.Add(new DeviceSoftwareEntity
        {
            DeviceId = deviceId, VersionId = version.Id, Source = source, LastSeenAt = now.AddDays(-30),
            MissingSince = missingSince, MissingCount = missingSince is null ? 0 : 1,
        });
        await db.SaveChangesAsync();
        return version.Id;
    }

    [Fact]
    public async Task A_missing_installation_is_counted_only_for_a_report_of_its_own_source()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A device with a complete software report of the push agent.
        var agent = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .Where(r => r.Source == "PushAgent" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null && !r.IdentityUnstable && r.LastSeenAt != null
                        && db.DeviceSoftware.Any(s => s.DeviceId == r.DeviceId))
            .OrderByDescending(r => r.LastSeenAt).FirstAsync());
        var deviceId = agent.DeviceId!.Value;
        var agentAt = Json.Read<SourceRecord>(agent.NormalizedJson).LastSeen!.Value;
        // A second source with a complete list of its own, reported two days before the push agent's. Its record is
        // stored directly: the demo sources report everything at the same moment, and a pull would bring that back.
        var present = await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == deviceId).Select(r => r.Source).Distinct().ToListAsync());
        var kind = new[] { SourceKind.VCenter, SourceKind.Splashtop, SourceKind.CrowdStrike, SourceKind.ActiveDirectory }.First(k => !present.Contains(k.ToString()));
        var otherAt = agentAt.AddDays(-2);
        var other = agent;
        other.Id = Guid.CreateVersion7();
        other.Source = kind.ToString();
        other.IntegrationId = "review-extra";
        other.RecordId = "review-" + Guid.NewGuid().ToString("N");
        other.NeedsMatch = false;
        other.LastSeenAt = otherAt;
        other.NormalizedJson = Json.Write(Json.Read<SourceRecord>(agent.NormalizedJson) with
        {
            Source = kind, IntegrationId = other.IntegrationId, RecordId = other.RecordId, LastSeen = otherAt, Software = null,
        });
        await p.QueryAsync(async db => { db.SourceRecords.Add(other); return await db.SaveChangesAsync(); });
        var report = Json.Write(new SoftwareReport([new SoftwareItem("Company Portal", "1.0", "Microsoft", SoftwareScope.Machine)], true));
        await p.QueryAsync(db => db.Database.ExecuteSqlAsync($"UPDATE source_records SET software_json = {report}::jsonb WHERE id = {other.Id}"));
        // An installation reported by that source was first missed a day after its report; the push agent has reported since.
        var since = agentAt.AddDays(-1);
        var versionId = await AddInstallAsync(p, deviceId, kind.ToString(), since);
        var otherVersion = await AddInstallAsync(p, deviceId, "PushAgent", agentAt.AddDays(-30));
        Task<DeviceSoftwareEntity?> Row(Guid v) => p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceId == deviceId && s.VersionId == v));

        await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();

        // No newer report of its own source: still one report. The complete list of the other source does not count.
        var row = await Row(versionId);
        Assert.NotNull(row);
        Assert.Equal(1, row.MissingCount);
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == other.Id));
        Assert.True(stored is { IsDeleted: false, SupersededBy: null, IsWeakLink: false } && stored.DeviceId == deviceId);
        Assert.Contains(await p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().Where(s => s.DeviceId == deviceId && s.Source == kind.ToString()).ToListAsync()), s => s.MissingCount == 0);
        // The row of the source that has reported since is counted (and, long enough missing, removed).
        Assert.Null(await Row(otherVersion));
    }

    [Fact]
    public async Task A_first_miss_is_never_dated_before_the_report_that_missed_it()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var agent = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .Where(r => r.Source == "PushAgent" && r.DeviceId != null && !r.IsDeleted && !r.IsWeakLink && r.SupersededBy == null && r.LastSeenAt != null
                        && db.DeviceSoftware.Any(s => s.DeviceId == r.DeviceId))
            .OrderByDescending(r => r.LastSeenAt).FirstAsync());
        var deviceId = agent.DeviceId!.Value;
        var versionId = await AddInstallAsync(p, deviceId, "PushAgent", null);
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await p.RunAsync();
        var row = await p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().SingleAsync(s => s.DeviceId == deviceId && s.VersionId == versionId));
        var reportedAt = Json.Read<SourceRecord>((await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == agent.Id))).NormalizedJson).LastSeen!.Value;
        Assert.Equal(1, row.MissingCount);
        Assert.True(row.MissingSince >= before);
        Assert.True(row.MissingSince >= reportedAt);
    }

    // ---------------------------------------------------------------- F8

    private sealed class CountingLogger : ILogger<AgentSigning>
    {
        public int Errors;
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Interlocked.Increment(ref Errors);
            else if (logLevel == LogLevel.Warning) Interlocked.Increment(ref Warnings);
        }
    }

    private sealed class FlakyFactory(IDbContextFactory<TopFeedDbContext> inner) : IDbContextFactory<TopFeedDbContext>
    {
        public bool Fail { get; set; }
        public TopFeedDbContext CreateDbContext() => Fail ? throw new InvalidOperationException("database not reachable") : inner.CreateDbContext();
    }

    [Fact]
    public async Task A_stored_signing_key_that_cannot_be_read_is_reported_once_not_at_every_look()
    {
        await using var p = await Pipeline.CreateAsync();
        var protector = p.Services.GetRequiredService<SecretProtector>();
        var first = new AgentSigning(p.DbFactory, protector);
        var data = "hello"u8.ToArray();
        var (keyId, _) = await first.SignAsync(AgentSigning.CheckInContext, data, null);
        // An older key of another instance (other Data Protection keys) is stored before the current one.
        await p.QueryAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Key == AgentSigning.SettingKey);
            var state = Json.Read<AgentSigningState>(row.ValueJson);
            state.Keys.Insert(0, state.Keys[0] with { Id = "0123456789abcdef", PrivateKeyProtected = "not readable here" });
            row.ValueJson = Json.Write(state);
            return await db.SaveChangesAsync();
        });

        var log = new CountingLogger();
        var signing = new AgentSigning(p.DbFactory, protector, log) { RefreshInterval = TimeSpan.Zero };
        for (var i = 0; i < 5; i++)
            Assert.Equal(keyId, (await signing.SignAsync(AgentSigning.CheckInContext, data, null)).KeyId);
        Assert.Equal(1, log.Errors);

        // A change of the stored keys is still taken over.
        var created = await first.CreateNewKeyAsync("admin");
        Assert.Equal(created.Id, (await signing.SignAsync(AgentSigning.CheckInContext, data, null)).KeyId);
    }

    [Fact]
    public async Task Signing_goes_on_with_the_keys_in_memory_when_the_stored_keys_cannot_be_read()
    {
        await using var p = await Pipeline.CreateAsync();
        var factory = new FlakyFactory(p.DbFactory);
        var log = new CountingLogger();
        var signing = new AgentSigning(factory, p.Services.GetRequiredService<SecretProtector>(), log) { RefreshInterval = TimeSpan.Zero };
        var data = "hello"u8.ToArray();
        var (keyId, _) = await signing.SignAsync(AgentSigning.CheckInContext, data, null);

        factory.Fail = true;
        Assert.Equal(keyId, (await signing.SignAsync(AgentSigning.CheckInContext, data, null)).KeyId);
        Assert.Equal(1, log.Warnings);
        factory.Fail = false;
        Assert.Equal(keyId, (await signing.SignAsync(AgentSigning.CheckInContext, data, null)).KeyId);
    }

    [Fact]
    public async Task Older_requests_of_the_same_machine_are_found_newest_first()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var uuid = Guid.NewGuid().ToString();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var agentId = Guid.NewGuid();
            ids.Add(agentId);
            var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            await svc.EnrollAsync(new EnrollRequest(agentId, secret, "review-host", "REVIEWSN0001", uuid, "Lenovo", "T14", "Windows 11", "1.5.0"), null, "10.0.0.5");
        }
        // The same machine enrolled three times: only the newest request is still pending.
        var pending = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().Where(e => e.Status == "pending" && e.Hostname == "review-host").ToListAsync());
        Assert.Equal(ids[^1].ToString(), Assert.Single(pending).AgentId);
    }
}
