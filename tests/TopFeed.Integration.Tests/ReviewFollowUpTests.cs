using TopFeed.Core.Alerts;
using TopFeed.Core.Model;
using TopFeed.Host.Agent;
using TopFeed.Infrastructure;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>Follow-ups of the code review of 0.6.2: what changed for operators must stay as documented.</summary>
[Collection("pipeline")]
public sealed class ReviewFollowUpTests
{
    [Fact]
    public async Task Software_of_a_machine_not_in_TOPdesk_is_in_the_catalog_but_not_written()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var now = DateTimeOffset.UtcNow;
        var payload = new PushPayload
        {
            AgentId = Guid.NewGuid(), CollectedAt = now.AddMinutes(-5), Hostname = "NEW-9001", SerialNumber = "NEWSER9001",
            Os = new PushOs("windows", "Windows 11 Pro", "10.0.26100", "26100.2605"),
            SoftwareInventoryComplete = true,
            Software = [new PushSoftware("Contoso Planner", "3.1", "Contoso Ltd.", "machine", null, null, null)],
        };
        await p.QueryAsync(db =>
        {
            db.IngestQueue.Add(new IngestQueueEntity
            {
                Id = Guid.CreateVersion7(), AgentId = payload.AgentId.ToString(), CollectedAt = payload.CollectedAt, ReceivedAt = now.AddMinutes(-1),
                PayloadJson = Json.Write(payload),
            });
            return db.SaveChangesAsync();
        });
        await p.RunAsync();

        var version = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking()
            .Join(db.SoftwareProducts.AsNoTracking(), v => v.ProductId, pr => pr.Id, (v, pr) => new { v.Id, v.Version, v.TopdeskAssetId, pr.DisplayName })
            .SingleAsync(x => x.DisplayName == "Contoso Planner"));
        Assert.Equal("3.1", version.Version);
        Assert.Null(version.TopdeskAssetId); // no TOPdesk asset has it: nothing is created
        var cluster = await p.QueryAsync(db => db.SourceRecords.Where(r => r.IntegrationId == PushIngest.IntegrationId && r.RecordId == payload.AgentId.ToString()).Select(r => r.ClusterId).SingleAsync());
        Assert.NotNull(cluster);
        Assert.True(await p.QueryAsync(db => db.ClusterSoftware.AnyAsync(x => x.ClusterId == cluster && x.VersionId == version.Id)));
        Assert.DoesNotContain(p.Topdesk.Writes, w => w.Kind == "create" && w.Payload.Values.Any(v => v?.Contains("Contoso Planner") == true));
    }

    [Fact]
    public async Task A_failing_channel_is_retried_alone_and_the_other_one_does_not_send_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var cfg = await settings.NotificationsAsync();
        await settings.SetAsync(SettingKeys.Notifications, cfg with
        {
            Types = Enum.GetValues<AlertType>().ToDictionary(t => t, t => cfg.TypeConfig(t) with { Channel = AlertChannel.Both, Digest = false }),
        }, "test");
        p.Email.Fail = true;

        await p.Orchestrator.RunAsync("manual"); // e-mail fails: "partial"
        var incidents = p.Topdesk.Writes.Count(w => w.Kind == "incident");
        Assert.True(incidents > 0);
        Assert.True(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.SentChannels == nameof(AlertChannel.TopdeskIncident) && a.LastSentAt == null)));

        await p.Orchestrator.RunAsync("manual"); // still failing: no second incident for the same alerts
        Assert.Equal(incidents, p.Topdesk.Writes.Count(w => w.Kind == "incident"));

        p.Email.Fail = false;
        await p.Orchestrator.RunAsync("manual"); // e-mail works again: sent once, still no new incident
        Assert.Equal(incidents, p.Topdesk.Writes.Count(w => w.Kind == "incident"));
        Assert.NotEmpty(p.Email.Sent);
        Assert.False(await p.QueryAsync(db => db.Alerts.AnyAsync(a => a.SentChannels != null)));
    }

    [Theory]
    [InlineData("windows", "10.0.26100", "26100.2605", "26100.2605")]
    [InlineData("macos", "14.5", "23F79", "14.5")]
    [InlineData("linux", "22.04", "6.8.0-45-generic", "22.04")]
    [InlineData("windows", "10.0.26100", null, "10.0.26100")]
    public void The_agents_os_version_keeps_the_windows_build(string family, string version, string? build, string expected)
    {
        var record = PushIngest.ToRecord(new PushPayload
        {
            AgentId = Guid.NewGuid(), CollectedAt = DateTimeOffset.UtcNow, Hostname = "PC-1", Os = new PushOs(family, "x", version, build),
        }, DateTimeOffset.UtcNow);
        Assert.Equal(expected, record.Field(FieldKeys.OsVersion));
        Assert.Equal(build, record.Field(FieldKeys.OsBuild));
    }

    [Fact]
    public void A_script_gets_the_address_of_the_request_only_for_a_known_host()
    {
        // Built without a host environment: the strict rule applies, as in production.
        var scripts = new AgentScripts(new ConfigurationBuilder().Build());
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        // A host the server is not known under: no address in the script.
        ctx.Request.Host = new HostString("topfeed.corp.example.ch");
        Assert.Equal("", scripts.ServerFor(ctx.Request, ["https://topfeed.example.ch"]));
        // A host from the addresses of the Agent deployment page: that address.
        ctx.Request.Host = new HostString("topfeed.example.ch");
        Assert.Equal("https://topfeed.example.ch", scripts.ServerFor(ctx.Request, ["https://topfeed.example.ch/"]));
        // A known host (localhost) keeps the address of the request, port included.
        ctx.Request.Host = new HostString("localhost:8443");
        Assert.Equal("https://localhost:8443", scripts.ServerFor(ctx.Request, ["https://topfeed.example.ch"]));
    }
}
