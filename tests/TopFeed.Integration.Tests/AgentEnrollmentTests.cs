using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class AgentEnrollmentTests
{
    private static string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static EnrollRequest Request(Guid agentId, string secret, FakeDevice? d = null) =>
        new(agentId, secret, d?.Hostname ?? "NEW-PC-01", d?.Serial, d?.SmbiosUuid, d?.Manufacturer, d?.Model, d?.OsName, "1.0.0");

    private static PushPayload Payload(Guid agentId, FakeDevice d) => new()
    {
        AgentId = agentId, AgentVersion = "1.0.0", CollectedAt = DateTimeOffset.UtcNow, Hostname = d.Hostname, SerialNumber = d.Serial,
        SmbiosUuid = d.SmbiosUuid, Manufacturer = d.Manufacturer, Model = d.Model, Os = new PushOs("Windows", d.OsName, d.OsVersion, null),
        SoftwareInventoryComplete = false,
    };

    private static FakeDevice KnownClient() =>
        FakeFleet.Default.Devices.First(d => d.InTopdesk && d.Serial is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal");

    [Fact]
    public async Task Device_without_key_waits_for_approval_and_its_inventory_is_processed_after_approval()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        await p.RunAsync(); // TOPdesk index exists, so the preview can find the asset
        var device = KnownClient();
        var agentId = Guid.NewGuid();
        var secret = NewSecret();

        var enrolled = await svc.EnrollAsync(Request(agentId, secret, device), approvedVia: null, remoteIp: "10.0.0.5");
        Assert.Equal("pending", enrolled.Status);
        Assert.Equal("pending", (await svc.EnrollAsync(Request(agentId, secret, device), null, "10.0.0.5")).Status); // idempotent
        Assert.Equal(AgentAuthStatus.Unknown, (await svc.AuthenticateAsync(agentId.ToString(), NewSecret())).Status);

        var auth = await svc.AuthenticateAsync(agentId.ToString(), secret);
        Assert.Equal(AgentAuthStatus.Pending, auth.Status);
        await svc.HoldPayloadAsync(auth.Enrollment!.Id, Payload(agentId, device));

        var held = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(e => e.AgentId == agentId.ToString()));
        Assert.NotNull(held.PendingPayloadJson);
        var preview = Json.Read<AgentPreview>(held.PreviewJson!);
        Assert.Equal("existing", preview.Kind);
        Assert.StartsWith("Updates TOPdesk asset", preview.Text);
        Assert.Equal(0, await p.QueryAsync(db => db.IngestQueue.CountAsync(q => q.AgentId == agentId.ToString())));

        await p.RunAsync();
        var alert = await p.QueryAsync(db => db.Alerts.SingleAsync(a => a.Type == "AgentApprovalPending"));
        Assert.Contains(device.Hostname, alert.Title);
        await p.RunAsync();
        Assert.Equal(1, await p.QueryAsync(db => db.Alerts.CountAsync(a => a.Type == "AgentApprovalPending"))); // not repeated

        Assert.True((await svc.ApproveAsync(held.Id, "admin", createAsset: false)).Ok);
        Assert.Equal(AgentAuthStatus.Approved, (await svc.AuthenticateAsync(agentId.ToString(), secret)).Status);
        Assert.Equal(1, await p.QueryAsync(db => db.IngestQueue.CountAsync(q => q.AgentId == agentId.ToString())));

        await p.RunAsync();
        var record = await p.QueryAsync(db => db.SourceRecords.SingleAsync(r => r.IntegrationId == PushIngest.IntegrationId && r.RecordId == agentId.ToString()));
        Assert.Equal(preview.DeviceId, record.DeviceId);
        Assert.True(await p.QueryAsync(db => db.ConfigAudit.AnyAsync(a => a.Area == "agent" && a.User == "admin")));
    }

    [Fact]
    public async Task Enrollment_key_approves_at_once_and_replaces_the_old_credential()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        var first = NewSecret();
        var second = NewSecret();

        Assert.Equal("approved", (await svc.EnrollAsync(Request(agentId, first), approvedVia: "rollout key", remoteIp: null)).Status);
        Assert.Equal(AgentAuthStatus.Approved, (await svc.AuthenticateAsync(agentId.ToString(), first)).Status);

        // Reinstall with the key: the new secret replaces the old one.
        Assert.Equal("approved", (await svc.EnrollAsync(Request(agentId, second), "rollout key", null)).Status);
        Assert.Equal(AgentAuthStatus.Revoked, (await svc.AuthenticateAsync(agentId.ToString(), first)).Status);
        Assert.Equal(AgentAuthStatus.Approved, (await svc.AuthenticateAsync(agentId.ToString(), second)).Status);

        // The same agent ID without a key needs an approval and is flagged.
        var third = NewSecret();
        Assert.Equal("pending", (await svc.EnrollAsync(Request(agentId, third), null, null)).Status);
        var flagged = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(e => e.Status == "pending"));
        Assert.NotNull(flagged.Warning);
        Assert.Equal(AgentAuthStatus.Approved, (await svc.AuthenticateAsync(agentId.ToString(), second)).Status);
    }

    [Fact]
    public async Task Rejected_and_revoked_devices_are_refused()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var device = KnownClient();

        var rejectedId = Guid.NewGuid();
        var rejectedSecret = NewSecret();
        await svc.EnrollAsync(Request(rejectedId, rejectedSecret, device), null, null);
        var auth = await svc.AuthenticateAsync(rejectedId.ToString(), rejectedSecret);
        await svc.HoldPayloadAsync(auth.Enrollment!.Id, Payload(rejectedId, device));
        Assert.True((await svc.RejectAsync(auth.Enrollment.Id, "admin")).Ok);
        Assert.Equal(AgentAuthStatus.Rejected, (await svc.AuthenticateAsync(rejectedId.ToString(), rejectedSecret)).Status);
        Assert.Null(await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == auth.Enrollment.Id).Select(e => e.PendingPayloadJson).SingleAsync()));
        Assert.False((await svc.ApproveAsync(auth.Enrollment.Id, "admin", false)).Ok); // decided once

        var revokedId = Guid.NewGuid();
        var revokedSecret = NewSecret();
        await svc.EnrollAsync(Request(revokedId, revokedSecret), "rollout key", null);
        var approved = await svc.AuthenticateAsync(revokedId.ToString(), revokedSecret);
        Assert.True((await svc.RevokeAsync(approved.Enrollment!.Id, "admin")).Ok);
        Assert.Equal(AgentAuthStatus.Revoked, (await svc.AuthenticateAsync(revokedId.ToString(), revokedSecret)).Status);
    }

    [Fact]
    public async Task Invalid_requests_and_floods_are_refused()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();

        Assert.Equal("invalid", (await svc.EnrollAsync(Request(Guid.Empty, NewSecret()), null, null)).Status);
        Assert.Equal("invalid", (await svc.EnrollAsync(Request(Guid.NewGuid(), "short"), null, null)).Status);

        for (var i = 0; i < AgentEnrollmentService.MaxPendingPerIp; i++)
            Assert.Equal("pending", (await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret()), null, "192.0.2.10")).Status);
        Assert.Equal("throttled", (await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret()), null, "192.0.2.10")).Status);
        Assert.Equal("pending", (await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret()), null, "192.0.2.11")).Status);
        Assert.Equal("approved", (await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret()), "rollout key", "192.0.2.10")).Status);
    }
}

[Collection("pipeline")]
public sealed class AgentIdentityTests
{
    private static string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static FakeDevice[] TwoClients() =>
        FakeFleet.Default.Devices.Where(d => d.InTopdesk && d.Serial is not null && d.SmbiosUuid is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal").Take(2).ToArray();

    private static EnrollRequest Request(Guid agentId, string secret, FakeDevice d) =>
        new(agentId, secret, d.Hostname, d.Serial, d.SmbiosUuid, d.Manufacturer, d.Model, d.OsName, "1.0.0");

    private static PushPayload Payload(Guid agentId, FakeDevice d) => new()
    {
        AgentId = agentId, AgentVersion = "1.0.0", CollectedAt = DateTimeOffset.UtcNow, Hostname = d.Hostname, SerialNumber = d.Serial,
        SmbiosUuid = d.SmbiosUuid, Manufacturer = d.Manufacturer, Model = d.Model, Os = new PushOs("Windows", d.OsName, d.OsVersion, null),
    };

    [Fact]
    public async Task Approved_agent_that_reports_another_machine_goes_back_to_pending()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        await p.RunAsync();
        var (own, other) = (TwoClients()[0], TwoClients()[1]);
        var agentId = Guid.NewGuid();
        var secret = NewSecret();
        await svc.EnrollAsync(Request(agentId, secret, own), approvedVia: null, remoteIp: "10.0.0.5");
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());
        Assert.True((await svc.ApproveAsync(id, "admin", createAsset: false)).Ok);

        // Same machine: accepted, also with different casing.
        Assert.Equal(AgentIdentityCheck.Ok, await svc.VerifyIdentityAsync(id, Payload(agentId, own) with { SerialNumber = own.Serial!.ToLowerInvariant() }));

        // The approved agent claims the serial number of another asset.
        Assert.Equal(AgentIdentityCheck.Changed, await svc.VerifyIdentityAsync(id, Payload(agentId, other)));
        var e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Equal("pending", e.Status);
        Assert.Contains(own.Serial!, e.Warning);
        Assert.Contains(other.Serial!, e.Warning);
        Assert.NotNull(e.PendingPayloadJson);
        Assert.Equal(AgentAuthStatus.Pending, (await svc.AuthenticateAsync(agentId.ToString(), secret)).Status);
        Assert.Equal(0, await p.QueryAsync(db => db.IngestQueue.CountAsync(q => q.AgentId == agentId.ToString() && q.Status == "pending")));

        // An administrator can approve the new identity; from then on that one is pinned.
        Assert.True((await svc.ApproveAsync(id, "admin", createAsset: false)).Ok);
        Assert.Equal(AgentIdentityCheck.Ok, await svc.VerifyIdentityAsync(id, Payload(agentId, other)));
        Assert.Equal(AgentIdentityCheck.Changed, await svc.VerifyIdentityAsync(id, Payload(agentId, own)));
    }

    [Fact]
    public async Task Identity_missing_at_approval_is_pinned_on_first_inventory()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var (own, other) = (TwoClients()[0], TwoClients()[1]);
        var agentId = Guid.NewGuid();
        await svc.EnrollAsync(new EnrollRequest(agentId, NewSecret(), own.Hostname, null, null, null, null, null, "1.0.0"), approvedVia: "enrollment key test", remoteIp: null);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());

        Assert.Equal(AgentIdentityCheck.Ok, await svc.VerifyIdentityAsync(id, Payload(agentId, own)));
        Assert.Equal(AgentIdentityCheck.Changed, await svc.VerifyIdentityAsync(id, Payload(agentId, other)));
    }

    [Fact]
    public async Task Missing_or_placeholder_identity_is_not_a_change_but_is_not_processed()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var own = TwoClients()[0];
        var agentId = Guid.NewGuid();
        await svc.EnrollAsync(Request(agentId, NewSecret(), own), approvedVia: "enrollment key test", remoteIp: null);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());

        // A run without root: no serial number, no UUID. Not processed, but the approval stays.
        Assert.Equal(AgentIdentityCheck.Incomplete, await svc.VerifyIdentityAsync(id, Payload(agentId, own) with { SerialNumber = null, SmbiosUuid = null }));
        Assert.Equal(AgentIdentityCheck.Incomplete, await svc.VerifyIdentityAsync(id, Payload(agentId, own) with { SerialNumber = "To be filled by O.E.M.", SmbiosUuid = "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF" }));
        Assert.Equal("approved", await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == id).Select(e => e.Status).SingleAsync()));
        // One confirmed value is enough.
        Assert.Equal(AgentIdentityCheck.Ok, await svc.VerifyIdentityAsync(id, Payload(agentId, own) with { SerialNumber = null }));
        Assert.Equal(AgentIdentityCheck.Ok, await svc.VerifyIdentityAsync(id, Payload(agentId, own)));
    }

    [Fact]
    public async Task Machines_with_placeholder_serial_and_uuid_are_not_the_same_machine()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        EnrollRequest Whitebox(Guid agent, string host) =>
            new(agent, NewSecret(), host, "To be filled by O.E.M.", "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF", "System manufacturer", "System Product Name", "Windows 11 Pro", "1.0.0");
        var first = Guid.NewGuid();
        await svc.EnrollAsync(Whitebox(first, "WS-0001"), approvedVia: "enrollment key test", remoteIp: null);

        // A second whitebox PC with the same placeholders: no "wiped device" warning, and approving it leaves the first alone.
        var second = Guid.NewGuid();
        await svc.EnrollAsync(Whitebox(second, "WS-0002"), approvedVia: null, remoteIp: null);
        var request = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(e => e.AgentId == second.ToString()));
        Assert.Null(request.Warning);
        Assert.True((await svc.ApproveAsync(request.Id, "admin", createAsset: false)).Ok);
        Assert.Equal("approved", await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == first.ToString()).Select(e => e.Status).SingleAsync()));
    }

    [Fact]
    public async Task Wiped_device_enrols_again_with_a_warning_and_replaces_its_old_agent_on_approval()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var device = TwoClients()[0];
        var before = Guid.NewGuid();
        await svc.EnrollAsync(Request(before, NewSecret(), device), approvedVia: "enrollment key test", remoteIp: null);

        // After the wipe the agent state is gone: new agent ID, new secret, same hardware.
        var after = Guid.NewGuid();
        Assert.Equal("pending", (await svc.EnrollAsync(Request(after, NewSecret(), device), approvedVia: null, remoteIp: "10.0.0.7")).Status);
        var request = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(e => e.AgentId == after.ToString()));
        Assert.Contains("wipe or reinstall", request.Warning);

        Assert.True((await svc.ApproveAsync(request.Id, "admin", createAsset: false)).Ok);
        Assert.Equal("revoked", await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == before.ToString()).Select(e => e.Status).SingleAsync()));
    }
}

[Collection("pipeline")]
public sealed class AgentRequestPerDeviceTests
{
    private static string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static FakeDevice[] TwoClients() =>
        FakeFleet.Default.Devices.Where(d => d.InTopdesk && d.Serial is not null && d.SmbiosUuid is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal").Take(2).ToArray();

    private static EnrollRequest Request(Guid agentId, string secret, FakeDevice d) =>
        new(agentId, secret, d.Hostname, d.Serial, d.SmbiosUuid, d.Manufacturer, d.Model, d.OsName, "1.5.0");

    private static Task<List<AgentEnrollmentEntity>> PendingAsync(Pipeline p, FakeDevice d) =>
        p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Status == "pending" && e.Serial == d.Serial).ToListAsync());

    [Fact]
    public async Task A_device_that_registers_again_keeps_one_waiting_request()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var (a, b) = (TwoClients()[0], TwoClients()[1]);

        var agentId = Guid.NewGuid();
        var oldSecret = NewSecret();
        await svc.EnrollAsync(Request(agentId, oldSecret, a), null, "10.1.0.1");
        await svc.EnrollAsync(Request(agentId, NewSecret(), a), null, "10.1.0.1");        // lost its secret
        await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret(), a), null, "10.1.0.1"); // reinstalled with a new ID
        await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret(), b), null, "10.1.0.2"); // another device stays

        var waiting = await PendingAsync(p, a);
        Assert.Single(waiting);
        Assert.Single(await PendingAsync(p, b));
        Assert.Equal(AgentAuthStatus.Revoked, (await svc.AuthenticateAsync(agentId.ToString(), oldSecret)).Status);
        Assert.Equal(2, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Serial == a.Serial && e.Status == "revoked"
            && e.DecisionNote == "replaced by a newer request from the same device")));

        // The same agent ID and secret again (restarted before it saved the answer) is not a new request.
        var lastId = Guid.NewGuid();
        var lastSecret = NewSecret();
        await svc.EnrollAsync(Request(lastId, lastSecret, a), null, "10.1.0.1");
        await svc.EnrollAsync(Request(lastId, lastSecret, a), null, "10.1.0.1");
        Assert.Equal(lastId.ToString(), (await PendingAsync(p, a)).Single().AgentId);
    }

    [Fact]
    public async Task Approving_or_rejecting_one_request_settles_the_others_of_the_device()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var (a, b) = (TwoClients()[0], TwoClients()[1]);

        // Requests from before this rule: several waiting at once.
        var first = Guid.NewGuid();
        await svc.EnrollAsync(Request(first, NewSecret(), a), null, "10.1.0.1");
        var firstId = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == first.ToString()).Select(e => e.Id).SingleAsync());
        await p.QueryAsync(async db => { db.AgentEnrollments.Add(new AgentEnrollmentEntity { Id = Guid.CreateVersion7(), AgentId = Guid.NewGuid().ToString(), SecretHash = "x", Status = "pending", RequestedAt = DateTimeOffset.UtcNow, Hostname = a.Hostname, Serial = a.Serial, SmbiosUuid = a.SmbiosUuid }); await db.SaveChangesAsync(); return 0; });
        Assert.Equal(2, (await PendingAsync(p, a)).Count);
        Assert.True((await svc.ApproveAsync(firstId, "admin", false)).Ok);
        Assert.Empty(await PendingAsync(p, a));

        await svc.EnrollAsync(Request(Guid.NewGuid(), NewSecret(), b), null, "10.1.0.2");
        var bId = (await PendingAsync(p, b)).Single().Id;
        await p.QueryAsync(async db => { db.AgentEnrollments.Add(new AgentEnrollmentEntity { Id = Guid.CreateVersion7(), AgentId = Guid.NewGuid().ToString(), SecretHash = "y", Status = "pending", RequestedAt = DateTimeOffset.UtcNow, Hostname = b.Hostname, Serial = b.Serial, SmbiosUuid = b.SmbiosUuid }); await db.SaveChangesAsync(); return 0; });
        Assert.True((await svc.RejectAsync(bId, "admin")).Ok);
        Assert.Empty(await PendingAsync(p, b));
        Assert.Equal(2, await p.QueryAsync(db => db.AgentEnrollments.CountAsync(e => e.Serial == b.Serial && e.Status == "rejected")));
    }
}

[Collection("pipeline")]
public sealed class AgentAssetOnApprovalTests
{
    [Fact]
    public async Task An_asset_planned_in_dry_run_is_created_at_the_next_run_once_live()
    {
        await using var p = await Pipeline.CreateAsync();   // global dry run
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
        Assert.True((await svc.ApproveAsync(auth.Enrollment.Id, "admin", createAsset: true)).Ok);

        await p.RunAsync();
        var e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == auth.Enrollment.Id));
        Assert.False(e.AssetCreated);
        bool Created() => p.Topdesk.Writes.Any(w => w.Kind == "create" && string.Equals(w.Payload["@name"], device.Hostname, StringComparison.OrdinalIgnoreCase));
        Assert.False(Created());
        // On the pending list, once, without a run or audit entry of its own.
        var key = PendingSlot.AgentAsset(auth.Enrollment.Id).Key;
        Assert.Equal(1, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key && x.Kind == "TopdeskAssetCreate")));
        await p.RunAsync();
        Assert.Equal(1, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key)));
        Assert.Equal(0, await p.QueryAsync(db => db.SyncRuns.CountAsync(r => r.Job == "manual: create asset")));

        // Live, but the push agent source still in dry run: still pending, nothing created.
        await p.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "admin");
        await p.RunAsync();
        Assert.False((await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == auth.Enrollment.Id))).AssetCreated);
        Assert.False(Created());
        Assert.Equal(1, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key)));

        // Everything live: created at the next run, and gone from the pending list.
        await p.QueryAsync(db => db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, false)));
        await p.RunAsync();
        e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == auth.Enrollment.Id));
        Assert.True(e.AssetCreated);
        Assert.True(Created());
        Assert.Equal(0, await p.QueryAsync(db => db.PendingChanges.CountAsync(x => x.Key == key)));
    }
}
