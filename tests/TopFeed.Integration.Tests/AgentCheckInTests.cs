using TopFeed.Host.Agent;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

public sealed class AgentScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static AgentEnrollmentEntity Agent(TimeSpan? sinceReport) => new()
    {
        AgentId = Guid.NewGuid().ToString(), Status = "approved", AgentVersion = "1.3.0",
        LastReportAt = sinceReport is null ? null : Now - sinceReport.Value,
    };

    [Fact]
    public void First_report_requested_report_and_fast_mode_are_due_at_once()
    {
        var cfg = new AgentConfig();
        Assert.True(AgentSchedule.Decide(Agent(null), cfg, Now).Report);
        Assert.False(AgentSchedule.Decide(Agent(TimeSpan.FromMinutes(20)), cfg, Now).Report);

        var requested = Agent(TimeSpan.FromMinutes(20));
        requested.ReportRequestedAt = Now; requested.ReportRequestedBy = "admin";
        var r = AgentSchedule.Decide(requested, cfg, Now);
        Assert.True(r.Report);
        Assert.Contains("admin", r.Reason);

        var fast = Agent(TimeSpan.FromMinutes(10));
        fast.FastUntil = Now.AddHours(1);
        Assert.True(AgentSchedule.Decide(fast, cfg, Now).Report);
        fast.FastUntil = Now.AddMinutes(-1);
        Assert.False(AgentSchedule.Decide(fast, cfg, Now).Report);
    }

    [Fact]
    public void Regular_report_follows_the_interval_and_is_due_half_a_check_in_early()
    {
        var cfg = new AgentConfig { ReportIntervalHours = 2, CheckMinutes = 10 };
        Assert.False(AgentSchedule.Decide(Agent(TimeSpan.FromMinutes(110)), cfg, Now).Report);
        Assert.True(AgentSchedule.Decide(Agent(TimeSpan.FromMinutes(115)), cfg, Now).Report);
        // An invalid stored value falls back to the defaults instead of reporting constantly.
        Assert.Equal(AgentConfig.DefaultReportHours, new AgentConfig { ReportIntervalHours = 0 }.ReportHours);
        Assert.Equal(AgentConfig.DefaultCheckMinutes, new AgentConfig { CheckMinutes = 1 }.CheckEvery);
    }

    [Fact]
    public void Updates_only_for_older_agents_and_only_when_requested_or_automatic()
    {
        var old = Agent(TimeSpan.FromHours(1));
        old.AgentVersion = "1.2.0";
        Assert.False(AgentSchedule.WantsUpdate(old, new AgentConfig(), "1.3.0"));
        Assert.True(AgentSchedule.WantsUpdate(old, new AgentConfig { AutoUpdate = true }, "1.3.0"));
        old.UpdateRequestedAt = Now;
        Assert.True(AgentSchedule.WantsUpdate(old, new AgentConfig(), "1.3.0"));
        old.AgentVersion = "1.3.0";
        Assert.False(AgentSchedule.WantsUpdate(old, new AgentConfig { AutoUpdate = true }, "1.3.0"));
        old.AgentVersion = "garbage";
        Assert.False(AgentSchedule.WantsUpdate(old, new AgentConfig { AutoUpdate = true }, "1.3.0"));

        Assert.False(AgentVersions.ChecksIn("1.2.0"));
        Assert.True(AgentVersions.ChecksIn("1.3.0"));
        Assert.True(AgentVersions.IsOlder("1.2.10", "1.3.0"));
        Assert.False(AgentVersions.IsOlder("1.10.0", "1.3.0"));
        Assert.True(AgentVersions.IsOlder("1.9.0", "1.10.0"));
        Assert.True(AgentVersions.ReportsChanges("1.10.0"));
    }

    [Theory]
    [InlineData("https://topfeed.example.ch", true)]
    [InlineData("https://proxy.example.ch:8443/topfeed/", true)]
    [InlineData("http://10.0.0.5", true)]
    [InlineData("ftp://example.ch", false)]
    [InlineData("https://example.ch/?x=1", false)]
    [InlineData("https://user:pw@example.ch", false)]
    [InlineData("https://exa mple.ch", false)]
    [InlineData("https://example.ch/$(id)", false)]
    [InlineData("", false)]
    public void Addresses_are_checked_before_agents_get_them(string url, bool ok) => Assert.Equal(ok, AgentAddress.Check(url) is null);

    [Fact]
    public void Both_scripts_carry_the_same_version()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", AgentScripts.Version);
        Assert.Equal(AgentScripts.VersionOf(AgentPlatform.Windows), AgentScripts.VersionOf(AgentPlatform.Unix));
        Assert.True(AgentVersions.ChecksIn(AgentScripts.Version));
    }
}

[Collection("pipeline")]
public sealed class AgentCheckInTests
{
    private static string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task Check_in_answers_from_the_schedule_and_a_report_clears_the_request()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.Agent, new AgentConfig
        {
            ReportIntervalHours = 2, CheckMinutes = 15,
            Addresses = [new AgentAddress { Name = "Proxy", Url = "https://proxy.example.ch/", Fallback = true }, new AgentAddress { Name = "Internal only", Url = "https://other.example.ch", Fallback = false }],
        }, "admin");
        var agentId = Guid.NewGuid();
        Assert.Equal("approved", (await svc.EnrollAsync(new EnrollRequest(agentId, NewSecret(), "PC-CHECKIN", "SER-CHK-1", null, null, null, null, "1.2.0"), "enrollment key test", "10.0.0.9")).Status);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());

        var first = await svc.CheckInAsync(id, new CheckInRequest("1.3.0", "https://proxy.example.ch"), "1.3.0");
        Assert.True(first.Report);                          // nothing received yet
        Assert.Equal(15, first.CheckMinutes);
        Assert.Equal(["https://proxy.example.ch"], first.Servers);
        Assert.False(first.Update);

        await svc.ReportedAsync(id, "1.3.0");
        Assert.False((await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.3.0")).Report);

        Assert.True(await svc.RequestReportAsync(id, "admin"));
        var requested = await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.3.0");
        Assert.True(requested.Report);
        Assert.Contains("admin", requested.Reason);
        await svc.ReportedAsync(id, "1.3.0");
        Assert.False((await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.3.0")).Report);

        Assert.True(await svc.SetFastAsync(id, true, "admin"));
        Assert.True((await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.3.0")).Report);
        Assert.True(await svc.SetFastAsync(id, false, "admin"));
        Assert.False((await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.3.0")).Report);

        // An update request holds until the agent reports the new version.
        Assert.True(await svc.RequestUpdateAsync(id, true, "admin"));
        Assert.True((await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null), "1.4.0")).Update);
        Assert.False((await svc.CheckInAsync(id, new CheckInRequest("1.4.0", null), "1.4.0")).Update);

        var e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Equal("1.4.0", e.AgentVersion);
        Assert.Equal("https://proxy.example.ch", e.LastServerUrl);
        Assert.Null(e.UpdateRequestedAt);
        Assert.Null(e.ReportRequestedAt);
        Assert.NotNull(e.LastCheckInAt);
        Assert.True(await p.QueryAsync(db => db.ConfigAudit.AnyAsync(a => a.Area == "agent" && a.NewValue == "report requested")));
    }

    [Fact]
    public async Task The_reason_an_agent_gives_for_registering_is_kept_for_the_admin()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        // As the agent sends it (snake_case, the endpoint's naming).
        var request = System.Text.Json.JsonSerializer.Deserialize<EnrollRequest>($$"""
            {"agent_id":"{{agentId}}","secret":"{{NewSecret()}}","hostname":"PC-WHY","agent_version":"1.6.1",
             "reason":"TopFeed did not accept the saved credential (revoked). Running as NT AUTHORITY\\SYSTEM, agent 1.6.1."}
            """, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower })!;
        await svc.EnrollAsync(request, null, "10.0.0.6");
        // An older agent sends none.
        await svc.EnrollAsync(new EnrollRequest(Guid.NewGuid(), NewSecret(), "PC-OLD", null, null, null, null, null, "1.6.0"), null, "10.0.0.6");

        var reasons = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Hostname == "PC-WHY" || e.Hostname == "PC-OLD")
            .ToDictionaryAsync(e => e.Hostname!, e => e.RegisterReason));
        Assert.Equal(@"TopFeed did not accept the saved credential (revoked). Running as NT AUTHORITY\SYSTEM, agent 1.6.1.", reasons["PC-WHY"]);
        Assert.Null(reasons["PC-OLD"]);
    }

    [Fact]
    public async Task Rejected_agents_cannot_be_asked_for_data()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        await svc.EnrollAsync(new EnrollRequest(agentId, NewSecret(), "PC-REJ", "SER-REJ-1", null, null, null, null, "1.3.0"), null, "10.0.0.8");
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());
        Assert.True((await svc.RejectAsync(id, "admin")).Ok);
        Assert.False(await svc.RequestReportAsync(id, "admin"));
        Assert.False(await svc.SetFastAsync(id, true, "admin"));
    }
}

[Collection("pipeline")]
public sealed class AgentSigningTests
{
    private static readonly byte[] Data = "{\"report\":true}"u8.ToArray();

    [Fact]
    public async Task Key_is_created_once_and_signatures_hold_only_for_their_purpose()
    {
        await using var p = await Pipeline.CreateAsync();
        var signing = p.Services.GetRequiredService<AgentSigning>();
        var key = await signing.CurrentAsync();
        Assert.Equal(key.Id, (await signing.CurrentAsync()).Id);
        Assert.Equal(AgentSigning.IdOf(key.PublicKey), key.Id);
        Assert.Matches("^[0-9a-f]{16}$", key.Id);

        var (id, sig) = await signing.SignAsync(AgentSigning.CheckInContext, Data, null);
        Assert.Equal(key.Id, id);
        Assert.True(AgentSigning.Verify(key.PublicKey, AgentSigning.CheckInContext, Data, sig));
        Assert.False(AgentSigning.Verify(key.PublicKey, AgentSigning.ScriptContext, Data, sig));
        Assert.False(AgentSigning.Verify(key.PublicKey, AgentSigning.CheckInContext, "{\"report\":false}"u8, sig));
        Assert.False(AgentSigning.Verify(key.PublicKey, AgentSigning.CheckInContext, Data, "not base64!"));

        // A second instance (for example after a restart) reads the same key from the database.
        var again = new AgentSigning(p.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<TopFeedDbContext>>(), p.Services.GetRequiredService<SecretProtector>());
        Assert.Equal(key.Id, (await again.CurrentAsync()).Id);

        var stored = await p.QueryAsync(db => db.Settings.SingleAsync(s => s.Key == AgentSigning.SettingKey));
        Assert.DoesNotContain("PRIVATE", stored.ValueJson);
        var audit = await p.QueryAsync(db => db.ConfigAudit.Where(a => a.Area == "agent" && a.Key == "signing key").ToListAsync());
        Assert.Single(audit);
        Assert.Contains(key.Id, audit[0].NewValue);
    }

    [Fact]
    public async Task A_new_key_takes_over_and_the_old_one_still_signs_for_agents_that_trust_it()
    {
        await using var p = await Pipeline.CreateAsync();
        var signing = p.Services.GetRequiredService<AgentSigning>();
        var old = await signing.CurrentAsync();
        var created = await signing.CreateNewKeyAsync("admin");
        Assert.NotEqual(old.Id, created.Id);
        Assert.Equal(created.Id, (await signing.CurrentAsync()).Id);
        Assert.True(await signing.KnowsAsync(old.Id));
        Assert.False(await signing.KnowsAsync("0000000000000000"));

        var (withOld, sigOld) = await signing.SignAsync(AgentSigning.ScriptContext, Data, old.Id);
        Assert.Equal(old.Id, withOld);
        Assert.True(AgentSigning.Verify(old.PublicKey, AgentSigning.ScriptContext, Data, sigOld));
        // An unknown key ID gets the current key, which the agent then rejects.
        var (withUnknown, _) = await signing.SignAsync(AgentSigning.ScriptContext, Data, "0000000000000000");
        Assert.Equal(created.Id, withUnknown);

        var all = await signing.AllAsync();
        Assert.Equal([old.Id, created.Id], all.Select(k => k.Id));
        Assert.True(all[^1].Current);
    }

    [Fact]
    public async Task Check_in_records_the_key_and_update_mode_of_agents_from_1_4()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        await svc.EnrollAsync(new EnrollRequest(agentId, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), "PC-SIGN", "SER-SIGN-1", null, null, null, null, "1.4.0"), "enrollment key test", "10.0.0.7");
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());

        await svc.CheckInAsync(id, new CheckInRequest("1.4.0", null, "0123456789abcdef0123", "85690650bc63e3e7", "signed"), "1.4.0");
        var e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Equal("85690650bc63e3e7", e.SigningKeyId);
        Assert.Equal("signed", e.UpdateMode);

        // Garbage is not stored; an agent before 1.4 has neither.
        await svc.CheckInAsync(id, new CheckInRequest("1.4.0", null, "x", "NOT-A-KEY-ID", "sometimes"), "1.4.0");
        e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Null(e.SigningKeyId);
        Assert.Null(e.UpdateMode);
        await svc.CheckInAsync(id, new CheckInRequest("1.3.0", null, null, "85690650bc63e3e7", "signed"), "1.4.0");
        e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Null(e.SigningKeyId);

        Assert.Null(new CheckInRequest(null, null, "short").SafeNonce);
        Assert.Null(new CheckInRequest(null, null, "0123456789abcdef-123").SafeNonce);
        Assert.Equal("0123456789abcdef0123", new CheckInRequest(null, null, "0123456789abcdef0123").SafeNonce);
    }

    [Fact]
    public void Served_scripts_carry_the_signing_key_and_both_versions_sign()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(3072);
        var pub = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        var scripts = new AgentScripts(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        foreach (var platform in new[] { AgentPlatform.Windows, AgentPlatform.Unix })
        {
            var text = scripts.Render(platform, "https://topfeed.example.ch", pub);
            Assert.Contains(pub, text);
            Assert.DoesNotContain(AgentScripts.SigningKeyPlaceholder, text);
            Assert.Throws<ArgumentException>(() => scripts.Render(platform, "https://topfeed.example.ch", "x' ; rm -rf /"));
        }
        Assert.True(AgentVersions.Signs(AgentScripts.Version));
    }
}

public sealed class AgentAnswerJsonTests
{
    [Fact]
    public void Check_in_answers_keep_base64_readable_for_the_bash_agent()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { signing_key = "ab+/cd==", reason = "update available, regular report" }, TopFeed.Host.Api.Endpoints.AgentAnswerJson);
        Assert.Contains("\"signing_key\":\"ab+/cd==\"", json);
    }
}
