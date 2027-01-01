using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Sources.Fake;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace TopFeed.Integration.Tests;

/// <summary>Findings of the external review in matching, record storage and the agent services (E1 to E9).</summary>
[Collection("pipeline")]
public sealed class ExternalReviewMatchingTests
{
    private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static async Task<MatchingService> MatchingAsync(Pipeline p)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var rules = await settings.RulesAsync();
        return new MatchingService(rules.ToMatchSettings(), rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), await settings.MappingAsync());
    }

    private static async Task<MatchSettings> MatchSettingsAsync(Pipeline p) =>
        (await p.Services.GetRequiredService<SettingsStore>().RulesAsync()).ToMatchSettings();

    /// <summary>Normal clients that are in TOPdesk with a serial number of their own.</summary>
    private static List<FakeDevice> KnownClients() => FakeFleet.Default.Devices
        .Where(d => d.InTopdesk && d.Serial is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal").ToList();

    private static Task<Guid> DeviceIdAsync(Pipeline p, FakeDevice d) =>
        p.QueryAsync(db => db.Devices.Where(x => x.TopdeskAssetId == FakeTopdeskClient.AssetIdFor(d.Index)).Select(x => x.Id).SingleAsync());

    // ------------------------------------------------------------------ Two assets with one serial number

    [Theory]
    [InlineData("deleted")]
    [InlineData("deleted earlier")] // an earlier version took note of the deletion and left the decision open
    [InlineData("deleted earlier, still linked")] // it left the inventory without its records being released
    [InlineData("corrected")]
    public async Task A_decision_between_two_assets_is_settled_when_one_of_them_goes_or_is_corrected_in_TOPdesk(string what)
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var known = KnownClients()[0];
        var original = (await p.Topdesk.GetAssetAsync(FakeTopdeskClient.AssetIdFor(known.Index), default))!;
        var fields = original.Fields.Where(f => f.Key is "serial" or "manufacturer").ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal(known.Serial, fields["serial"]);
        var twin = await p.Topdesk.CreateAssetAsync(original.TemplateId, "TWIN-0001", fields, default);
        Task<List<SourceRecordEntity>> RecordsAsync() => p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Serial == known.Serial && !r.IsDeleted && r.ManualIdentityHash == null).OrderBy(r => r.Id).ToListAsync());
        Task<int> OpenAsync(List<Guid> ids) => p.QueryAsync(db => db.MatchCandidates.CountAsync(c => c.Status == "open" && ids.Contains(c.SourceRecordEntityId)));

        await p.RunAsync();
        var waiting = (await RecordsAsync()).Where(r => r is { MatchOutcome: "Conflict", DeviceId: null }).Select(r => r.Id).ToList();
        Assert.NotEmpty(waiting);
        Assert.Equal(waiting.Count, await OpenAsync(waiting));
        // One of them was linked before the second asset came up: the link stays while the decision is open.
        var device = await DeviceIdAsync(p, known);
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == waiting[0]).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, device)));

        if (what.StartsWith("deleted")) await p.Topdesk.DeleteAssetAsync(twin, default);
        if (what == "deleted earlier, still linked")
            await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == waiting[1]).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, db.Devices.Where(d => d.TopdeskAssetId == twin).Select(d => (Guid?)d.Id).Single())));
        if (what.StartsWith("deleted earlier")) await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId == twin).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskReadAt, (DateTimeOffset?)null)));
        if (what == "corrected") await p.Topdesk.UpdateAssetAsync(twin, new Dictionary<string, string?> { ["serial"] = "TWINSERIAL01" }, default);
        await p.RunAsync();

        Assert.All((await RecordsAsync()).Where(r => waiting.Contains(r.Id)), r => Assert.Equal(("Linked", device), (r.MatchOutcome, r.DeviceId)));
        Assert.Equal(0, await OpenAsync(waiting));
    }

    [Fact]
    public async Task A_decision_is_made_again_once_without_the_deleted_asset_and_then_waits()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var known = KnownClients()[0];
        var original = (await p.Topdesk.GetAssetAsync(FakeTopdeskClient.AssetIdFor(known.Index), default))!;
        var fields = original.Fields.Where(f => f.Key is "serial" or "manufacturer").ToDictionary(f => f.Key, f => f.Value);
        await p.Topdesk.CreateAssetAsync(original.TemplateId, "TWIN-0001", fields, default);
        var third = await p.Topdesk.CreateAssetAsync(original.TemplateId, "TWIN-0002", fields, default);
        Task<List<(Guid Id, DateTimeOffset? At, string Named)>> DecisionsAsync() => p.QueryAsync(async db => (await db.MatchCandidates.Where(c => c.Status == "open")
            .Join(db.SourceRecords.Where(r => r.Serial == known.Serial), c => c.SourceRecordEntityId, r => r.Id, (c, r) => new { r.Id, r.LastValidatedAt, c.CandidatesJson }).OrderBy(x => x.Id).ToListAsync())
            .Select(x => (x.Id, x.LastValidatedAt, x.CandidatesJson)).ToList());

        await p.RunAsync();
        var before = await DecisionsAsync();
        var gone = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId == third).Select(d => d.Id).SingleAsync());
        Assert.NotEmpty(before);
        Assert.All(before, d => Assert.Contains(gone.ToString(), d.Named));

        await p.Topdesk.DeleteAssetAsync(third, default);
        await p.RunAsync();
        var after = await DecisionsAsync();
        Assert.Equal(before.Select(d => d.Id), after.Select(d => d.Id)); // two assets still have the serial number
        Assert.All(after, d => Assert.DoesNotContain(gone.ToString(), d.Named));

        await p.RunAsync();
        Assert.Equal(after, await DecisionsAsync());
    }

    // ------------------------------------------------------------------ E1

    private static SourceRecord NotJoined(string serial, string manufacturer, string host) => new()
    {
        Source = SourceKind.Intune, RecordId = Guid.NewGuid().ToString(), IntegrationId = "intune", LastSeen = DateTimeOffset.UtcNow,
        Ownership = Ownership.Corporate,
        // Graph reports the all-zero GUID as azureADDeviceId of a device that is not Entra joined.
        Ids = new Identifiers { Serial = serial, Manufacturer = manufacturer, Hostname = host, EntraDeviceId = ZeroGuid },
    };

    [Fact]
    public async Task Devices_with_the_all_zero_entra_id_link_to_their_own_asset_and_stay_separate_when_unknown()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var known = KnownClients().Take(3).ToList();
        var matching = await MatchingAsync(p);
        var settings = await MatchSettingsAsync(p);
        var now = DateTimeOffset.UtcNow;

        // Two not-joined devices are linked first; their records are then part of the match index.
        var first = known.Take(2).Select(d => NotJoined(d.Serial!, d.Manufacturer, "zero-" + d.Index)).ToList();
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, "intune", first, isFullSnapshot: false, isComplete: true, settings, now, default);
            await matching.RunAsync(db, now, default);
        }
        // A third one, and two that are not in TOPdesk.
        var third = NotJoined(known[2].Serial!, known[2].Manufacturer, "zero-" + known[2].Index);
        var unknownA = NotJoined("ZEROJOIN0001", "HP", "zero-unknown-a");
        var unknownB = NotJoined("ZEROJOIN0002", "HP", "zero-unknown-b");
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, "intune", [third, unknownA, unknownB], isFullSnapshot: false, isComplete: true, settings, now, default);
            await matching.RunAsync(db, now, default);
        }

        var ids = first.Append(third).Append(unknownA).Append(unknownB).Select(r => r.RecordId).ToList();
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => ids.Contains(r.RecordId)).ToDictionaryAsync(r => r.RecordId));
        foreach (var (rec, device) in first.Append(third).Zip(known))
        {
            var e = stored[rec.RecordId];
            Assert.Equal("Linked", e.MatchOutcome);
            Assert.Equal(nameof(MatchMethod.Serial), e.MatchMethod);
            Assert.Equal(await DeviceIdAsync(p, device), e.DeviceId);
        }
        // Unknown devices: one cluster each, not one cluster for every device that is not Entra joined.
        var (a, b) = (stored[unknownA.RecordId], stored[unknownB.RecordId]);
        Assert.Null(a.DeviceId);
        Assert.Null(b.DeviceId);
        Assert.NotNull(a.ClusterId);
        Assert.NotNull(b.ClusterId);
        Assert.NotEqual(a.ClusterId, b.ClusterId);
        Assert.DoesNotContain(stored.Values, e => e.MatchOutcome == "Conflict");
    }

    // ------------------------------------------------------------------ E2

    /// <summary>
    /// TOPdesk as it really answers for dropdown fields: manufacturer and model are dropdowns whose option IDs are
    /// UUIDs. The asset carries the option ID as field value and the option (ID and name) next to it.
    /// </summary>
    private sealed class DropdownTopdesk(FakeTopdeskClient inner) : ITopdeskClient
    {
        public static readonly string[] Fields = ["manufacturer", "model"];

        public static string OptionId(string field, string name) =>
            new Guid(MD5.HashData(Encoding.UTF8.GetBytes(field + "\n" + name))).ToString();

        private readonly Dictionary<string, List<(string Id, string Name)>> _options = Fields.ToDictionary(f => f, f => FakeFleet.Default.Devices
            .Select(d => f == "manufacturer" ? d.Manufacturer : d.Model).Where(v => !string.IsNullOrEmpty(v)).Distinct()
            .Select(v => (OptionId(f, v), v)).ToList());

        private TopdeskAsset Translate(TopdeskAsset a)
        {
            var fields = new Dictionary<string, string?>(a.Fields);
            var options = new Dictionary<string, (string Id, string Name)>(a.Options);
            foreach (var f in Fields)
            {
                if (!fields.TryGetValue(f, out var name) || string.IsNullOrEmpty(name)) continue;
                fields[f] = OptionId(f, name);
                options[f] = (OptionId(f, name), name);
            }
            return a with { Fields = fields, Options = options };
        }

        public async Task<IReadOnlyList<TopdeskTemplate>> GetTemplatesAsync(CancellationToken ct) =>
            (await inner.GetTemplatesAsync(ct)).Select(t => t with
            {
                Fields = t.Fields.Select(f => _options.TryGetValue(f.Id, out var o) ? f with { Type = "dropdown", Options = o } : f).ToList(),
            }).ToList();

        public async IAsyncEnumerable<TopdeskAsset> GetAssetsAsync(IReadOnlyCollection<string> templateIds, DateTimeOffset? modifiedSince, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var a in inner.GetAssetsAsync(templateIds, modifiedSince, ct)) yield return Translate(a);
        }

        public async Task<TopdeskAsset?> GetAssetAsync(string id, CancellationToken ct) => await inner.GetAssetAsync(id, ct) is { } a ? Translate(a) : null;
        public Task<ConnectionTestResult> TestAsync(CancellationToken ct) => inner.TestAsync(ct);
        public Task UpdateAssetAsync(string id, IReadOnlyDictionary<string, string?> fields, CancellationToken ct) => inner.UpdateAssetAsync(id, fields, ct);
        public Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct, bool keepName = false) => inner.CreateAssetAsync(templateId, name, fields, ct, keepName);
        public Task SetStatusAsync(string id, string status, CancellationToken ct) => inner.SetStatusAsync(id, status, ct);
        public Task DeleteAssetAsync(string id, CancellationToken ct) => inner.DeleteAssetAsync(id, ct);
        public Task ArchiveAssetAsync(string id, string? reasonId, CancellationToken ct) => inner.ArchiveAssetAsync(id, reasonId, ct);
        public Task<IReadOnlyList<(string Id, string Name)>> GetArchivingReasonsAsync(CancellationToken ct) => inner.GetArchivingReasonsAsync(ct);
        public Task<IReadOnlyList<(string Id, string Name)>?> GetDropdownOptionsAsync(string fieldId, CancellationToken ct) => inner.GetDropdownOptionsAsync(fieldId, ct);
        public Task<GridChange> SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct) => inner.SetGridAsync(assetId, gridFieldId, rows, rowKey, ct);
        public Task<GridDifference> CompareGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct) => inner.CompareGridAsync(assetId, gridFieldId, rows, rowKey, ct);
        public Task<IReadOnlyList<(string Id, string? Name)>?> GetGridColumnsAsync(string assetId, string gridFieldId, CancellationToken ct) => inner.GetGridColumnsAsync(assetId, gridFieldId, ct);
        public Task<int?> GetTextFieldMaxLengthAsync(string fieldId, CancellationToken ct) => inner.GetTextFieldMaxLengthAsync(fieldId, ct);
        public Task<IReadOnlyList<string>> GetAssetNamesAsync(string fragment, CancellationToken ct) => inner.GetAssetNamesAsync(fragment, ct);
        public Task LinkAsync(string parentId, string childId, CancellationToken ct) => inner.LinkAsync(parentId, childId, ct);
        public Task UnlinkAsync(string parentId, string childId, CancellationToken ct) => inner.UnlinkAsync(parentId, childId, ct);
        public Task<IReadOnlyList<(string Id, string Name)>> GetLinkTypesAsync(CancellationToken ct) => inner.GetLinkTypesAsync(ct);
        public Task<IReadOnlyList<string>> GetLinksAsync(string assetId, string linkTypeId, CancellationToken ct) => inner.GetLinksAsync(assetId, linkTypeId, ct);
    public Task<IReadOnlyList<string>> SetLinksAsync(string assetId, string linkTypeId, IReadOnlyCollection<string> targetIds, CancellationToken ct) => inner.SetLinksAsync(assetId, linkTypeId, targetIds, ct);
        public Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct) => inner.CreateIncidentAsync(request, ct);
    }

    private static Task<Dictionary<string, int>> OutcomesAsync(Pipeline p) => p.QueryAsync(async db =>
        (await db.SourceRecords.AsNoTracking().Where(r => !r.IsDeleted).GroupBy(r => r.MatchOutcome ?? "").Select(g => new { g.Key, Count = g.Count() }).ToListAsync())
        .ToDictionary(x => x.Key, x => x.Count));

    [Fact]
    public async Task Dropdown_manufacturer_and_model_with_uuid_option_ids_match_like_text_fields()
    {
        await using var text = await Pipeline.CreateAsync();
        await text.RunAsync();
        var expected = await OutcomesAsync(text);

        await using var p = await Pipeline.CreateAsync();
        p.TopdeskOverride = new DropdownTopdesk(p.Topdesk);
        await p.RunAsync();

        // The setup is the real thing: the stored TOPdesk value is the option ID, its name is in topdesk_options.
        var device = KnownClients()[0];
        var deviceId = await DeviceIdAsync(p, device);
        var fieldsJson = await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).Select(d => d.TopdeskFieldsJson).SingleAsync());
        var optionId = DropdownTopdesk.OptionId("manufacturer", device.Manufacturer);
        Assert.Contains(optionId, fieldsJson);
        Assert.Equal(device.Manufacturer, await p.QueryAsync(db => db.TopdeskOptions.Where(o => o.FieldId == "manufacturer" && o.OptionId == optionId).Select(o => o.Name).SingleAsync()));

        var reasons = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.MatchReason != null).Select(r => r.MatchReason!).Distinct().ToListAsync());
        Assert.DoesNotContain(reasons, r => r.Contains("manufacturer differs"));
        Assert.DoesNotContain(reasons, r => r.Contains(MatchText.RuledOut("manufacturer")));
        Assert.Equal(expected.OrderBy(x => x.Key), (await OutcomesAsync(p)).OrderBy(x => x.Key));

        // The records of the device are linked to it by serial number.
        var linked = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.DeviceId == deviceId && r.MatchMethod == "Serial").CountAsync());
        Assert.True(linked > 0);

        // The preview of a waiting agent reads the same fields: a new agent on that machine finds the asset by serial.
        var matching = await MatchingAsync(p);
        var incoming = new SourceRecord
        {
            Source = SourceKind.PushAgent, RecordId = Guid.NewGuid().ToString(), IntegrationId = PushIngest.IntegrationId, LastSeen = DateTimeOffset.UtcNow,
            Ids = new Identifiers { Serial = device.Serial, Manufacturer = device.Manufacturer, Hostname = "some-new-name" },
        };
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var index = await matching.BuildPreviewIndexAsync(db, incoming, DateTimeOffset.UtcNow, default);
        var result = new DeviceMatcher(await MatchSettingsAsync(p)).Match(incoming, index, new MatchContext { Now = DateTimeOffset.UtcNow });
        Assert.Equal(MatchOutcome.Linked, result.Outcome);
        Assert.Equal(deviceId, result.DeviceId);
    }

    // ------------------------------------------------------------------ E3

    private static SourceRecord Agent(string? hostname, string? serial = null) => new()
    {
        Source = SourceKind.PushAgent, RecordId = Guid.NewGuid().ToString(), IntegrationId = PushIngest.IntegrationId, LastSeen = DateTimeOffset.UtcNow,
        Ids = new Identifiers { Hostname = hostname, Serial = serial },
    };

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("%%%%%%%%%%%%%%%")]
    [InlineData("n")]
    [InlineData("\\")]
    public async Task A_pending_agent_cannot_load_the_fleet_with_a_pattern_as_hostname(string hostname)
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var matching = await MatchingAsync(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var index = await matching.BuildPreviewIndexAsync(db, Agent(hostname), DateTimeOffset.UtcNow, default);
        Assert.Equal(0, index.DeviceCount);
    }

    [Fact]
    public async Task The_preview_index_finds_an_asset_by_its_name_and_by_the_serial_number_in_TOPdesk()
    {
        await using var p = await Pipeline.CreateAsync();
        // No source delivers anything: the assets are known from TOPdesk alone.
        foreach (var id in new[] { "push-agent", "ad", "intune", "crowdstrike", "splashtop", "vcenter-1" }) p.EmptySources.Add(id);
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.DeviceId != null)));
        var device = KnownClients().First(d => d.Serial!.Any(char.IsLetter));
        var deviceId = await DeviceIdAsync(p, device);
        var matching = await MatchingAsync(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();

        // By name, in any case and with a domain; one device, not every device with the same first letters.
        var byName = await matching.BuildPreviewIndexAsync(db, Agent(device.Hostname.ToLowerInvariant() + ".corp.example.ch"), DateTimeOffset.UtcNow, default);
        Assert.NotNull(byName.Get(deviceId));
        Assert.Equal(1, byName.DeviceCount);

        // By serial number, written differently than in TOPdesk (the matcher compares letters and digits only).
        var spaced = string.Join(' ', device.Serial!.ToLowerInvariant().Chunk(3).Select(c => new string(c)));
        var bySerial = await matching.BuildPreviewIndexAsync(db, Agent(null, spaced), DateTimeOffset.UtcNow, default);
        Assert.NotNull(bySerial.Get(deviceId));
        Assert.Equal(1, bySerial.DeviceCount);

        // A part of a serial number is no serial number.
        var part = await matching.BuildPreviewIndexAsync(db, Agent(null, device.Serial![..^1]), DateTimeOffset.UtcNow, default);
        Assert.Null(part.Get(deviceId));
    }

    // ------------------------------------------------------------------ E4

    private static EnrollRequest Enrol(Guid agentId, string secret, FakeDevice d, string? uuid = null) =>
        new(agentId, secret, d.Hostname, d.Serial, uuid ?? d.SmbiosUuid, d.Manufacturer, d.Model, d.OsName, "1.5.0");

    private static PushPayload Payload(Guid agentId, FakeDevice d) => new()
    {
        AgentId = agentId, AgentVersion = "1.5.0", CollectedAt = DateTimeOffset.UtcNow, Hostname = d.Hostname, SerialNumber = d.Serial,
        SmbiosUuid = d.SmbiosUuid, Manufacturer = d.Manufacturer, Model = d.Model, Os = new PushOs("Windows", d.OsName, d.OsVersion, null),
    };

    [Fact]
    public async Task An_enrolment_without_key_from_another_address_does_not_replace_a_waiting_request()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var device = KnownClients()[0];

        var agentId = Guid.NewGuid();
        var secret = NewSecret();
        Assert.Equal("pending", (await svc.EnrollAsync(Enrol(agentId, secret, device), null, "10.1.0.1")).Status);
        var real = (await svc.AuthenticateAsync(agentId.ToString(), secret)).Enrollment!;
        await svc.HoldPayloadAsync(real.Id, Payload(agentId, device));

        // Someone else who knows the agent ID, and someone who knows serial number and UUID.
        Assert.Equal("pending", (await svc.EnrollAsync(Enrol(agentId, NewSecret(), device), null, "203.0.113.7")).Status);
        Assert.Equal("pending", (await svc.EnrollAsync(Enrol(Guid.NewGuid(), NewSecret(), device), null, "203.0.113.8")).Status);
        // And one whose address is not known.
        Assert.Equal("pending", (await svc.EnrollAsync(Enrol(Guid.NewGuid(), NewSecret(), device), null, null)).Status);

        var rows = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().Where(e => e.Serial == device.Serial).ToListAsync());
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal("pending", r.Status));
        Assert.All(rows, r => Assert.Contains("different address", r.Warning));
        var kept = rows.Single(r => r.Id == real.Id);
        Assert.NotNull(kept.PendingPayloadJson);
        Assert.Equal(AgentAuthStatus.Pending, (await svc.AuthenticateAsync(agentId.ToString(), secret)).Status);

        // The admin's decision on the real one settles the others, as before.
        Assert.True((await svc.ApproveAsync(real.Id, "admin", false)).Ok);
        Assert.Equal(0, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Serial == device.Serial && e.Status == "pending")));
        Assert.Equal(AgentAuthStatus.Approved, (await svc.AuthenticateAsync(agentId.ToString(), secret)).Status);
    }

    [Fact]
    public async Task Replaced_waiting_requests_are_removed_when_they_expire()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var (a, b) = (KnownClients()[0], KnownClients()[1]);

        // The same device registers three times from its address: two requests are replaced.
        var agentId = Guid.NewGuid();
        for (var i = 0; i < 3; i++) await svc.EnrollAsync(Enrol(agentId, NewSecret(), a), null, "10.1.0.1");
        Assert.Equal(2, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Status == "revoked")));
        // A credential an admin revoked is history, not a replaced request.
        var approved = Guid.NewGuid();
        await svc.EnrollAsync(Enrol(approved, NewSecret(), b), "enrollment key test", "10.1.0.2");
        var approvedId = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == approved.ToString()).Select(e => e.Id).SingleAsync());
        Assert.True((await svc.RevokeAsync(approvedId, "admin")).Ok);

        // Nothing is old enough yet.
        await svc.ExpireAsync(TimeSpan.FromDays(30));
        Assert.Equal(3, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Status == "revoked")));

        var old = DateTimeOffset.UtcNow.AddDays(-31);
        await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Status == "revoked").ExecuteUpdateAsync(s => s.SetProperty(e => e.DecidedAt, old)));
        Assert.Equal(0, await svc.ExpireAsync(TimeSpan.FromDays(30))); // counts the waiting requests, as before
        var left = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().ToListAsync());
        Assert.Equal(approvedId, Assert.Single(left, e => e.Status == "revoked").Id);
        Assert.Single(left, e => e.Status == "pending");
    }

    [Fact]
    public async Task The_same_machine_is_found_in_the_database_however_its_uuid_is_written()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var (a, b) = (KnownClients()[0], KnownClients()[1]);
        await svc.EnrollAsync(Enrol(Guid.NewGuid(), NewSecret(), a), "enrollment key test", null);
        await svc.EnrollAsync(Enrol(Guid.NewGuid(), NewSecret(), b), "enrollment key test", null);

        // After a wipe: another agent ID; the UUID in upper case and in braces, as another tool prints it.
        var again = Guid.NewGuid();
        await svc.EnrollAsync(Enrol(again, NewSecret(), a, "{" + a.SmbiosUuid.ToUpperInvariant() + "}"), null, "10.0.0.7");
        var request = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(e => e.AgentId == again.ToString()));
        Assert.Contains("Another approved agent already reports this serial number and UUID", request.Warning);

        // The same UUID with another serial number is another machine (cloned UUIDs exist).
        var other = Guid.NewGuid();
        await svc.EnrollAsync(Enrol(other, NewSecret(), a with { Serial = "OTHERSERIAL01" }), null, "10.0.0.8");
        Assert.Null(await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == other.ToString()).Select(e => e.Warning).SingleAsync()));

        Assert.True((await svc.ApproveAsync(request.Id, "admin", false)).Ok);
        var approved = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().Where(e => e.Status == "approved").Select(e => e.Serial).ToListAsync());
        Assert.Equal(new[] { a.Serial, b.Serial }.Order(), approved.Order());
        Assert.Equal(1, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Serial == a.Serial && e.Status == "revoked")));
    }

    // ------------------------------------------------------------------ E5

    [Fact]
    public async Task A_push_batch_keeps_a_requested_revalidation_and_loads_only_its_own_records()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var settings = await MatchSettingsAsync(p);
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking()
            .Where(r => r.IntegrationId == PushIngest.IntegrationId && r.DeviceId != null && r.Serial != null && !r.NeedsRevalidation).OrderBy(r => r.RecordId).FirstAsync());
        Assert.True(await p.QueryAsync(db => db.SourceRecords.CountAsync(r => r.IntegrationId == PushIngest.IntegrationId)) > 1);
        // Asked for by "ignore this serial number", or by an earlier batch of the same run.
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.Id == stored.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsRevalidation, true)));

        // The next inventory changes the identity (new name), but not the hardware.
        var record = Json.Read<SourceRecord>(stored.NormalizedJson);
        var renamed = record with { Ids = record.Ids with { Hostname = "renamed-" + record.Ids.Hostname } };
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            // The record store lets go of the records once they are saved, so what it loaded is taken from the tracker's events.
            var loaded = new List<Guid>();
            db.ChangeTracker.Tracked += (_, e) => { if (e.FromQuery && e.Entry.Entity is SourceRecordEntity r) loaded.Add(r.Id); };
            await RecordStore.UpsertAsync(db, PushIngest.IntegrationId, [renamed], isFullSnapshot: false, isComplete: true, settings, DateTimeOffset.UtcNow, default);
            Assert.Equal(stored.Id, Assert.Single(loaded));
            Assert.Empty(db.ChangeTracker.Entries<SourceRecordEntity>());
        }

        var after = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == stored.Id));
        Assert.True(after.NeedsMatch);
        Assert.True(after.NeedsRevalidation);
        Assert.StartsWith("renamed-", after.Hostname);
    }

    // ------------------------------------------------------------------ E6

    [Fact]
    public async Task Matching_processes_a_record_once_when_it_was_marked_behind_the_change_tracker()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var matching = await MatchingAsync(p);
        var now = DateTimeOffset.UtcNow;
        await using (var settle = await p.DbFactory.CreateDbContextAsync()) await matching.RunAsync(settle, now, default);

        var known = KnownClients();
        var (deviceA, deviceB) = (await DeviceIdAsync(p, known[0]), await DeviceIdAsync(p, known[1]));
        await using var db = await p.DbFactory.CreateDbContextAsync();
        // Record A is tracked by the context, as after the source read of a sync run.
        var a = await db.SourceRecords.FirstAsync(r => r.DeviceId == deviceA && r.MatchMethod == "Serial" && r.ManualIdentityHash == null);
        Assert.False(a.NeedsMatch);
        var bId = await db.SourceRecords.Where(r => r.DeviceId == deviceB && r.MatchMethod == "Serial" && r.ManualIdentityHash == null).Select(r => r.Id).FirstAsync();
        // Both are marked with bulk updates, as the TOPdesk read and the daily re-match do. B lost its link, so the
        // pass links it again and a second pass follows.
        await db.SourceRecords.Where(r => r.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true));
        await db.SourceRecords.Where(r => r.Id == bId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.DeviceId, (Guid?)null).SetProperty(r => r.MatchMethod, (string?)null).SetProperty(r => r.MatchOutcome, "Unmatched"));

        var stats = await matching.RunAsync(db, now, default);

        Assert.Equal(2, stats.Processed);
        Assert.Equal(2, stats.Linked);
        // The tracked copy and the database agree, so a later change of the flag is saved.
        Assert.False(a.NeedsMatch);
        Assert.Equal(EntityState.Unchanged, db.Entry(a).State);
        Assert.Equal(0, await p.QueryAsync(x => x.SourceRecords.CountAsync(r => r.NeedsMatch)));
        Assert.Equal(deviceB, await p.QueryAsync(x => x.SourceRecords.Where(r => r.Id == bId).Select(r => r.DeviceId).SingleAsync()));
        a.NeedsMatch = true;
        await db.SaveChangesAsync();
        Assert.True(await p.QueryAsync(x => x.SourceRecords.Where(r => r.Id == a.Id).Select(r => r.NeedsMatch).SingleAsync()));
    }

    [Fact]
    public async Task Matching_sees_a_revalidation_requested_behind_the_change_tracker()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var matching = await MatchingAsync(p);
        var now = DateTimeOffset.UtcNow;
        var deviceA = await DeviceIdAsync(p, KnownClients()[0]);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var a = await db.SourceRecords.FirstAsync(r => r.DeviceId == deviceA && r.MatchMethod == "Serial" && r.ManualIdentityHash == null);
        await db.SourceRecords.Where(r => r.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.NeedsMatch, true).SetProperty(r => r.NeedsRevalidation, true));

        await matching.RunAsync(db, now, default);

        // Matched anew (by serial number) instead of kept as "existing link" from the stale tracked copy.
        var after = await p.QueryAsync(x => x.SourceRecords.AsNoTracking().SingleAsync(r => r.Id == a.Id));
        Assert.False(after.NeedsRevalidation);
        Assert.False(after.NeedsMatch);
        Assert.Equal(deviceA, after.DeviceId);
        Assert.Equal(now.ToUnixTimeSeconds(), after.LastValidatedAt!.Value.ToUnixTimeSeconds());
    }

    // ------------------------------------------------------------------ E7

    [Fact]
    public async Task A_sync_run_that_read_TOPdesk_before_the_asset_existed_does_not_open_the_unknown_device_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var computer = mapping.Template("computer")!;
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved && c.Serial != null).OrderBy(c => c.ClusterKey).FirstAsync());
        var members = await p.QueryAsync(db => db.SourceRecords.Where(r => r.ClusterId == cluster.Id).Select(r => r.Id).ToListAsync());
        Assert.NotEmpty(members);
        var matching = await MatchingAsync(p);

        // A sync run is under way: it has read TOPdesk and is about to match.
        var runStarted = DateTimeOffset.UtcNow;
        var created = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, computer.Key, "NEW-RACE-01",
            new Dictionary<string, string?> { ["serial"] = cluster.Serial }, "admin");
        Assert.True(created.Ok, created.Message);
        Assert.Single(await p.QueryAsync(db => db.Settings.Where(s => s.Key.StartsWith(ClusterClaim.KeyPrefix)).ToListAsync()));

        // It matches without the new asset: the records are still unknown.
        await using (var db = await p.DbFactory.CreateDbContextAsync()) await matching.RunAsync(db, runStarted, default);

        var after = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Id == cluster.Id));
        Assert.True(after.Resolved);
        // The records stay with the cluster; no second unknown device appears for the same machine.
        Assert.Equal(members.Count, await p.QueryAsync(db => db.SourceRecords.CountAsync(r => members.Contains(r.Id) && r.ClusterId == cluster.Id)));
        var again = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, computer.Key, "NEW-RACE-01",
            new Dictionary<string, string?> { ["serial"] = cluster.Serial }, "admin");
        Assert.False(again.Ok);
        Assert.Single(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload["@name"] == "NEW-RACE-01");

        // The next run reads the asset: the records link to it and the claim is gone.
        await p.RunAsync();
        var devices = await p.QueryAsync(db => db.SourceRecords.Where(r => members.Contains(r.Id)).Select(r => r.DeviceId).Distinct().ToListAsync());
        Assert.NotNull(Assert.Single(devices));
        Assert.True(await p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync()));
        Assert.Empty(await p.QueryAsync(db => db.Settings.Where(s => s.Key.StartsWith(ClusterClaim.KeyPrefix)).ToListAsync()));
        Assert.Single(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload["@name"] == "NEW-RACE-01");
    }

    [Fact]
    public async Task A_claim_whose_asset_never_appears_does_not_hide_the_unknown_device_for_good()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).OrderBy(c => c.ClusterKey).FirstAsync());
        var matching = await MatchingAsync(p);

        // The process stopped during the TOPdesk call: claimed, never finished.
        async Task ClaimAsync(DateTimeOffset startedAt) => await p.QueryAsync(async db =>
        {
            await db.Settings.Where(s => s.Key == ClusterClaim.Key(cluster.Id)).ExecuteDeleteAsync();
            db.Settings.Add(new SettingEntity { Key = ClusterClaim.Key(cluster.Id), ValueJson = Json.Write(new ClusterClaim(startedAt, null)), UpdatedAt = startedAt });
            await db.SaveChangesAsync();
            return await db.UnknownClusters.Where(c => c.Id == cluster.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Resolved, true));
        });
        Task<bool> ResolvedAsync() => p.QueryAsync(db => db.UnknownClusters.Where(c => c.Id == cluster.Id).Select(c => c.Resolved).SingleAsync());

        await ClaimAsync(DateTimeOffset.UtcNow);
        await using (var db = await p.DbFactory.CreateDbContextAsync()) await matching.RunAsync(db, DateTimeOffset.UtcNow, default);
        Assert.True(await ResolvedAsync());

        await ClaimAsync(DateTimeOffset.UtcNow - ClusterClaim.InProgressTimeout - TimeSpan.FromMinutes(1));
        await using (var db = await p.DbFactory.CreateDbContextAsync()) await matching.RunAsync(db, DateTimeOffset.UtcNow, default);
        Assert.False(await ResolvedAsync());
        Assert.Empty(await p.QueryAsync(db => db.Settings.Where(s => s.Key.StartsWith(ClusterClaim.KeyPrefix)).ToListAsync()));
    }

    // ------------------------------------------------------------------ E8

    [Fact]
    public async Task A_machine_with_a_default_hostname_and_a_valid_serial_becomes_an_unknown_device()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var matching = await MatchingAsync(p);
        var settings = await MatchSettingsAsync(p);
        var now = DateTimeOffset.UtcNow;
        var withSerial = Agent("DESKTOP-AB12CD3", "DEFAULTNAME0001") with { Ids = new Identifiers { Hostname = "DESKTOP-AB12CD3", Serial = "DEFAULTNAME0001", Manufacturer = "HP" } };
        var other = Agent("DESKTOP-AB12CD3", "DEFAULTNAME0002");
        var nameOnly = Agent("DESKTOP-ZZ99ZZ9");
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            await RecordStore.UpsertAsync(db, PushIngest.IntegrationId, [withSerial, other, nameOnly], isFullSnapshot: false, isComplete: true, settings, now, default);
            await matching.RunAsync(db, now, default);
        }

        var ids = new[] { withSerial.RecordId, other.RecordId, nameOnly.RecordId };
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => ids.Contains(r.RecordId)).ToDictionaryAsync(r => r.RecordId));
        Assert.Equal("Unmatched", stored[withSerial.RecordId].MatchOutcome);
        Assert.NotNull(stored[withSerial.RecordId].ClusterId);
        // Two machines with the same default name are two unknown devices.
        Assert.NotNull(stored[other.RecordId].ClusterId);
        Assert.NotEqual(stored[withSerial.RecordId].ClusterId, stored[other.RecordId].ClusterId);
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Id == stored[withSerial.RecordId].ClusterId));
        Assert.False(cluster.Resolved);
        Assert.Equal("DEFAULTNAME0001", cluster.Serial);
        // Nothing but a default name: out of scope, as before.
        Assert.Equal("OutOfScope", stored[nameOnly.RecordId].MatchOutcome);
        Assert.Null(stored[nameOnly.RecordId].ClusterId);
    }

    // ------------------------------------------------------------------ E9

    [Fact]
    public async Task A_signing_key_changed_on_another_instance_is_picked_up()
    {
        await using var p = await Pipeline.CreateAsync();
        AgentSigning Instance(TimeSpan refresh) => new(p.DbFactory, p.Services.GetRequiredService<SecretProtector>()) { RefreshInterval = refresh };
        var (one, two, slow) = (Instance(TimeSpan.Zero), Instance(TimeSpan.Zero), Instance(TimeSpan.FromHours(1)));
        var first = await one.CurrentAsync();
        Assert.Equal(first.Id, (await two.CurrentAsync()).Id);
        Assert.Equal(first.Id, (await slow.CurrentAsync()).Id);

        var rotated = await one.CreateNewKeyAsync("admin");
        Assert.Equal(rotated.Id, (await two.CurrentAsync()).Id);
        Assert.True(await two.KnowsAsync(first.Id));
        var (keyId, signature) = await two.SignAsync(AgentSigning.CheckInContext, "{}"u8.ToArray(), null);
        Assert.Equal(rotated.Id, keyId);
        Assert.True(AgentSigning.Verify(rotated.PublicKey, AgentSigning.CheckInContext, "{}"u8, signature));
        // Within the interval the keys in memory are used.
        Assert.Equal(first.Id, (await slow.CurrentAsync()).Id);

        // A key revoked on one instance no longer signs on the other.
        Assert.True(await one.RevokeOldKeyAsync(first.Id, "admin"));
        Assert.False(await two.KnowsAsync(first.Id));
        Assert.Equal(rotated.Id, (await two.SignAsync(AgentSigning.CheckInContext, "{}"u8.ToArray(), first.Id)).KeyId);

        // Looking again creates nothing: still one current key and two audit entries for creating keys.
        Assert.Equal(rotated.Id, (await one.CurrentAsync()).Id);
        Assert.Single(await two.AllAsync());
        Assert.Equal(2, await p.QueryAsync(db => db.ConfigAudit.CountAsync(a => a.Area == "agent" && a.Key == "signing key" && a.NewValue!.Contains("signing key") && !a.NewValue.StartsWith("revoked"))));
    }

    [Fact]
    public async Task Check_in_of_a_removed_enrolment_is_answered_and_a_waiting_agent_gets_no_update()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        await p.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.Agent, new AgentConfig { AutoUpdate = true }, "admin");
        var device = KnownClients()[0];
        var agentId = Guid.NewGuid();
        await svc.EnrollAsync(Enrol(agentId, NewSecret(), device), null, "10.1.0.1");
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());
        var request = new CheckInRequest("1.5.0", null, Platform: "windows", AllowUpdate: true);

        // Waiting for approval: anyone can register, so no instruction to replace the script.
        var waiting = await svc.CheckInAsync(id, request, "1.6.0");
        Assert.False(waiting.Update);
        Assert.True(waiting.Report);

        Assert.True((await svc.ApproveAsync(id, "admin", false)).Ok);
        Assert.True((await svc.CheckInAsync(id, request, "1.6.0")).Update);

        // The enrolment disappeared between authentication and check-in (expired request): an answer, no exception.
        await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == id).ExecuteDeleteAsync());
        var gone = await svc.CheckInAsync(id, request, "1.6.0");
        Assert.False(gone.Report);
        Assert.False(gone.Update);
        Assert.Null(gone.Extensions);
    }
}
