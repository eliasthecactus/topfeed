using System.Text.Json;
using TopFeed.Core.Matching;
using TopFeed.Core.Model;
using TopFeed.Host.Agent;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LocalAccount = TopFeed.Core.Model.LocalAccount;

namespace TopFeed.Integration.Tests;

/// <summary>Accounts and access from the push agent (1.8): payload, switches, fields, the grid in TOPdesk and Explore.</summary>
[Collection("pipeline")]
public sealed class AccessTests
{
    private static readonly JsonSerializerOptions AgentJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };

    private static PushPayload Payload(string access) => JsonSerializer.Deserialize<PushPayload>($$"""
        {"schema_version":"1.0","agent_id":"{{Guid.NewGuid()}}","collected_at":"{{DateTimeOffset.UtcNow.AddMinutes(-5):O}}","hostname":"ACC-01","access":{{access}} }
        """, AgentJson)!;

    [Fact]
    public void Odd_values_are_read_as_unknown_and_never_cost_the_inventory()
    {
        var keys = string.Join(",", Enumerable.Range(0, 55).Select(i => $$"""{"user":"deploy","type":"ssh-ed25519","bits":256,"fingerprint":"SHA256:k{{i}}"}"""));
        var payload = Payload($$"""
            {"accounts":[{"name":"root","enabled":"yes","admin":1,"id":"0","last_logon":"1970-01-01T00:00:00Z","password_last_set":"2026-11-01T00:00:00Z"},
                         {"name":"","enabled":true},{"full_name":"no name"},"not an object",null,
                         {"name":"bob","enabled":"maybe","admin":"no","last_logon":"not a time","password_never_expires":0}],
             "groups":[{"name":"sudo","admin":true,"members":["bob",7,null,"bob"]}],
             "profiles":[{"path":"/home/bob","last_used":"2099-01-01T00:00:00Z"}],
             "ssh_keys":[{{keys}},{"user":"bob","type":"ssh-rsa","bits":"4096","fingerprint":"SHA256:bob","options":"from=\"192.0.2.0/24\""}],
             "remote":{"rdp":"0","rdp_port":3389,"ssh_server":true,"ssh_password_login":"no","ssh_root_login":"without-password","ssh_port":70000,"firewall_profiles_off":[]},
             "unread":["password dates and expiry: /etc/shadow needs root"]}
            """);
        Assert.Empty(PushIngest.Validate(payload));
        var record = PushIngest.ToRecord(payload, DateTimeOffset.UtcNow);
        var a = record.Access!;

        Assert.Equal(["root", "bob"], a.Accounts.Select(x => x.Name));
        var (root, bob) = (a.Accounts[0], a.Accounts[1]);
        Assert.Equal((true, true, (DateTimeOffset?)null), (root.Enabled, root.Admin, root.LastLogon));  // 1970 is no logon
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), root.PasswordLastSet);
        Assert.Equal(((bool?)null, false, (DateTimeOffset?)null, (bool?)false), (bob.Enabled, bob.Admin, bob.LastLogon, bob.PasswordNeverExpires));
        Assert.Equal(["bob"], a.Groups.Single().Members);
        Assert.Equal(("/home/bob", (DateTimeOffset?)null), (a.Profiles.Single().User, a.Profiles.Single().LastUsed)); // a time in the future is unknown
        Assert.False(a.Complete); // 55 keys of one account: 50 are kept
        Assert.Equal(AccessReport.MaxKeysPerUser, a.SshKeys.Count(k => k.User == "deploy"));
        Assert.Equal(((int?)4096, "from=\"192.0.2.0/24\""), a.SshKeys.Where(k => k.User == "bob").Select(k => (k.Bits, k.Options)).Single());
        Assert.Equal(new RemoteAccess(Rdp: false, RdpPort: 3389, SshServer: true, SshPasswordLogin: false, SshRootLogin: "prohibit-password"), a.Remote);
        Assert.Single(a.Unread!);

        Assert.Equal("false", record.Field(FieldKeys.RdpEnabled));
        Assert.Null(record.Field(FieldKeys.RdpPort));
        Assert.Equal(("false", "prohibit-password", null), (record.Field(FieldKeys.SshPasswordLogin), record.Field(FieldKeys.SshRootLogin), record.Field(FieldKeys.SshPort)));
        // bob counts: an account that is not known to be disabled may log on.
        Assert.Equal(("2", "bob", "51"), (record.Field(FieldKeys.LocalAccounts), record.Field(FieldKeys.LocalAdmins), record.Field(FieldKeys.SshKeys)));

        // No access part, or one that is not an object: nothing collected, no fields.
        foreach (var none in new[] { "null", "\"garbage\"", "[1,2]" })
        {
            var r = PushIngest.ToRecord(Payload(none), DateTimeOffset.UtcNow);
            Assert.Null(r.Access);
            Assert.Null(r.Field(FieldKeys.SshKeys));
        }
    }

    [Fact]
    public async Task Stored_access_survives_the_round_trip_and_a_new_logon_is_no_change()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<(AccessReport? Access, int Changed)> StoreAsync(DateTimeOffset logon, bool admin)
        {
            var access = AccessReport.Clean(new AccessReport([new LocalAccount("deploy", null, true, admin, logon, null, false, "1001")], [], [], [], new RemoteAccess(SshServer: true)));
            var r = new SourceRecord
            {
                Source = SourceKind.PushAgent, RecordId = "acc-agent", LastSeen = now, Ids = new Identifiers { Hostname = "acc-host" }, Access = access,
                Fields = access.Fields().Aggregate(new Dictionary<string, FieldValue>(), (d, f) => { d[f.Key] = new FieldValue(f.Value, now); return d; }),
            };
            var stats = await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "push-x", [r], true, true, new MatchSettings(), now, default));
            var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(x => x.IntegrationId == "push-x").Select(x => x.NormalizedJson).SingleAsync());
            return (Json.Read<SourceRecord>(json).Access, stats.Changed);
        }
        var first = await StoreAsync(now.AddHours(-2), admin: false);
        Assert.Equal(("deploy", true), (first.Access!.Accounts.Single().Name, first.Access.Remote.SshServer));
        var later = await StoreAsync(now, admin: false);
        Assert.Equal((now, 0), (later.Access!.Accounts.Single().LastLogon!.Value, later.Changed)); // kept, but no change to merge
        Assert.Equal(1, (await StoreAsync(now, admin: true)).Changed);
    }

    [Fact]
    public async Task The_device_tells_whether_it_collects_and_the_answer_says_whether_TopFeed_takes_them()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var agentId = Guid.NewGuid();
        Assert.Equal("approved", (await svc.EnrollAsync(new EnrollRequest(agentId, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            "PC-ACCESS", "SER-ACCESS-1", null, null, null, null, "1.8.0"), "enrollment key test", "10.0.0.8")).Status);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());
        Task<AgentEnrollmentEntity> Entity() => p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.Id == id));

        var answer = await svc.CheckInAsync(id, new CheckInRequest("1.8.0", null, CollectAccess: true), "1.8.0");
        Assert.False(answer.Access); // off in TopFeed by default
        var e = await Entity();
        Assert.True(e.CollectsAccess);
        Assert.Equal("Allowed by the device, but TopFeed does not take them (Agent deployment page, Schedule and updates)", AgentCard.Access(e, new AgentConfig()));

        await settings.SetAsync(SettingKeys.Agent, await settings.AgentAsync() with { CollectAccess = true }, "admin");
        Assert.True((await svc.CheckInAsync(id, new CheckInRequest("1.8.0", null, CollectAccess: true), "1.8.0")).Access);
        Assert.Equal("Collected (Accounts and access tab)", AgentCard.Access(await Entity(), await settings.AgentAsync()));

        await svc.CheckInAsync(id, new CheckInRequest("1.8.0", null, CollectAccess: false), "1.8.0");
        Assert.StartsWith("Not allowed by the device", AgentCard.Access(await Entity(), await settings.AgentAsync()));
        // An agent before 1.8 does not know the switch.
        await svc.CheckInAsync(id, new CheckInRequest("1.7.0", null), "1.8.0");
        e = await Entity();
        Assert.Null(e.CollectsAccess);
        Assert.Equal("Not supported (agent before 1.8)", AgentCard.Access(e, await settings.AgentAsync()));
        Assert.Contains("\"collectAccess\":true", await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Key == SettingKeys.Agent).OrderByDescending(a => a.Id).Select(a => a.NewValue).FirstAsync()));
    }

    [Fact]
    public async Task Local_accounts_are_listed_on_the_asset_and_written_again_only_when_an_account_changes()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { AccountsGridFieldId = FakeTopdeskClient.AccountsGridField }, "test");
        await p.RunAsync();

        Task<int> WritesAsync() => p.QueryAsync(db => db.PlannedActions.CountAsync(a => a.Kind == "TopdeskAccountsGrid" && a.Status == "Executed"));
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.AccountsGridHash != null).OrderBy(d => d.Id).ToListAsync());
        Assert.NotEmpty(devices);
        Assert.Equal(devices.Count, await WritesAsync());
        // Administrators first; the Windows demo devices have the built-in accounts.
        var windows = devices.First(d => p.Topdesk.GetGrid(d.TopdeskAssetId, FakeTopdeskClient.AccountsGridField).Any(r => r["account"] == "Guest"));
        var rows = p.Topdesk.GetGrid(windows.TopdeskAssetId, FakeTopdeskClient.AccountsGridField);
        Assert.Equal("Administrator", rows[0]["account"]);
        Assert.Equal(("Guest", "No", "No"), rows.Where(r => r["account"] == "Guest").Select(r => (r["account"]!, r["can_log_on"]!, r["administrator"]!)).Single());

        var written = await WritesAsync();
        await p.RunAsync();
        Assert.Equal(written, await WritesAsync());

        // The agent reports again: first only a new logon, then an account that became an administrator.
        await p.QueryAsync(db => db.Integrations.Where(i => i.Id == "push-agent").ExecuteUpdateAsync(x => x.SetProperty(i => i.Enabled, false)));
        async Task ReportAsync(Func<LocalAccount, LocalAccount> change)
        {
            await p.QueryAsync(async db =>
            {
                var e = await db.SourceRecords.AsNoTracking().SingleAsync(r => r.DeviceId == windows.Id && r.Source == "PushAgent" && !r.IsDeleted && r.SupersededBy == null);
                var r = SourceRecordJson.Read(e.NormalizedJson, await db.SourceRecordSoftware.Where(s => s.Id == e.Id).Select(s => s.SoftwareJson).FirstOrDefaultAsync());
                r = r with { Access = r.Access! with { Accounts = r.Access.Accounts.Select(change).ToList() } };
                return await RecordStore.UpsertAsync(db, e.IntegrationId, [r], false, true, new MatchSettings(), DateTimeOffset.UtcNow, default);
            });
            await p.RunAsync();
        }
        await ReportAsync(a => a with { LastLogon = DateTimeOffset.UtcNow });
        Assert.Equal(written, await WritesAsync());
        await ReportAsync(a => a.Name == "Guest" ? a with { Admin = true, Enabled = true } : a);
        Assert.Equal(written + 1, await WritesAsync());
        Assert.Equal(("Yes", "Yes"), p.Topdesk.GetGrid(windows.TopdeskAssetId, FakeTopdeskClient.AccountsGridField).Where(r => r["account"] == "Guest").Select(r => (r["can_log_on"]!, r["administrator"]!)).Single());
    }

    [Fact]
    public async Task Explore_finds_devices_by_how_they_can_be_reached()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var data = await p.QueryAsync(db => ExploreLoader.LoadAsync(db, mapping, new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, CancellationToken.None));
        List<ExploreDevice> Find(string field, ExploreOp op, string value) =>
            ExploreEngine.Run(data, new ExploreQuery { Filters = [new ExploreFilter(field, op, [value])] }, DateTimeOffset.UtcNow).Rows.Select(r => data.Devices.Single(d => d.Id == r.DeviceId)).ToList();

        Assert.Contains(data.Fields, f => f.Key == ExploreFields.AccessPrefix + FieldKeys.RdpNla && f.Group == "Accounts and access" && f.Kind == ExploreKind.Bool);
        var withoutNla = Find(ExploreFields.AccessPrefix + FieldKeys.RdpNla, ExploreOp.Is, "no");
        Assert.NotEmpty(withoutNla);
        Assert.All(withoutNla, d => Assert.Equal("yes", ExploreEngine.DeviceValue(d, ExploreFields.AccessPrefix + FieldKeys.RdpEnabled)));
        var passwords = Find(ExploreFields.AccessPrefix + FieldKeys.SshPasswordLogin, ExploreOp.Is, "yes");
        Assert.NotEmpty(passwords);
        Assert.All(passwords, d => Assert.Equal("yes", ExploreEngine.DeviceValue(d, ExploreFields.AccessPrefix + FieldKeys.SshRootLogin)));
        var support = Find(ExploreFields.AccessPrefix + ExploreFields.AccessAccountNames, ExploreOp.Contains, "support");
        Assert.NotEmpty(support);
        Assert.All(support, d => Assert.Contains("\\support", ExploreEngine.DeviceValue(d, ExploreFields.AccessPrefix + FieldKeys.LocalAdmins)));
        // Devices whose agent does not collect them have no values: not the same as "no".
        Assert.Contains(data.Devices, d => d.Access.Count == 0);
    }
}
