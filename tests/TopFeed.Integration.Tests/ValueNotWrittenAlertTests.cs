using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>A value TopFeed cannot write to TOPdesk raises one alert per field and value, and it goes once the value fits.</summary>
[Collection("pipeline")]
public sealed class ValueNotWrittenAlertTests
{
    private const string Note = "activity: no dropdown option for 'Inactive'";

    /// <summary>Activity goes to the dropdown "state", whose option "Inactive" TOPdesk does not have yet.</summary>
    private static async Task<(Pipeline P, HookedTopdesk Topdesk, List<DeviceEntity> Inactive)> StartAsync()
    {
        var p = await Pipeline.CreateAsync(live: true);
        var topdesk = new HookedTopdesk(p.Topdesk);
        topdesk.HiddenOptions.Add("state-inactive");
        p.TopdeskOverride = topdesk;
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = [.. t.Fields, new Core.Reconciliation.FieldMapping(Core.Model.FieldKeys.Activity, "state", Core.Reconciliation.FieldOwnership.TopFeedOwns)],
            }).ToList(),
        }, "test");
        await p.Orchestrator.RunAsync("manual");
        await p.Orchestrator.RunAsync("manual");
        var inactive = (await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.WriteNotesJson != null).ToListAsync()))
            .Where(d => Json.TryRead<List<string>>(d.WriteNotesJson)?.Contains(Note) == true).ToList();
        return (p, topdesk, inactive);
    }

    private static Task<List<AlertEntity>> AlertsAsync(Pipeline p) =>
        p.QueryAsync(db => db.Alerts.AsNoTracking().Where(a => a.Type == nameof(AlertType.ValueNotWritten)).ToListAsync());

    [Fact]
    public async Task One_alert_names_every_device_with_the_value_and_goes_once_TOPdesk_has_the_option()
    {
        var (p, topdesk, inactive) = await StartAsync();
        await using var _ = p;
        Assert.True(inactive.Count > 1, "the demo data has several inactive devices");

        var alert = Assert.Single(await AlertsAsync(p));
        Assert.Equal("open", alert.Status);
        Assert.Equal($"Not written to TOPdesk: {Note} ({inactive.Count} devices)", alert.Title);
        Assert.Null(alert.DeviceId);
        foreach (var d in inactive.Take(20)) Assert.Contains(d.TopdeskName, alert.Details);
        Assert.Contains("Dropdown values", alert.Details);

        // The option is added in TOPdesk: the next run reads it, merges the devices again and writes the value.
        topdesk.HiddenOptions.Clear();
        await p.Orchestrator.RunAsync("manual");

        Assert.Equal("resolved", Assert.Single(await AlertsAsync(p)).Status);
        foreach (var d in inactive)
        {
            Assert.Null(await p.QueryAsync(db => db.Devices.Where(x => x.Id == d.Id).Select(x => x.WriteNotesJson).SingleAsync()));
            Assert.Equal("state-inactive", (await p.Topdesk.GetAssetAsync(d.TopdeskAssetId, default))!.Fields.GetValueOrDefault("state"));
        }
    }

    [Fact]
    public async Task A_translation_on_the_mapping_page_resolves_it_in_the_next_run()
    {
        var (p, _, inactive) = await StartAsync();
        await using var __ = p;
        Assert.NotEmpty(inactive);
        Assert.Equal("open", Assert.Single(await AlertsAsync(p)).Status);

        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with
            {
                Fields = t.Fields.Select(f => f.FieldKey != Core.Model.FieldKeys.Activity ? f
                    : f with { DropdownOptions = new Dictionary<string, string> { ["Inactive"] = "state-active" } }).ToList(),
            }).ToList(),
        }, "test");
        await p.Orchestrator.RunAsync("manual");

        Assert.Equal("resolved", Assert.Single(await AlertsAsync(p)).Status);
        Assert.Equal("state-active", (await p.Topdesk.GetAssetAsync(inactive[0].TopdeskAssetId, default))!.Fields.GetValueOrDefault("state"));
    }

    [Fact]
    public async Task Devices_whose_alerts_are_muted_are_left_out()
    {
        var (p, _, inactive) = await StartAsync();
        await using var _ = p;
        var ids = inactive.Select(d => d.Id).ToList();
        await p.QueryAsync(db => db.Devices.Where(d => ids.Contains(d.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.SuppressAlertsUntil, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30)))));
        // Set here on the device directly; in a sync it comes from the TOPdesk field "Mute alerts until".
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var (rules, notifications, mapping) = (await settings.RulesAsync(), await settings.NotificationsAsync(), await settings.MappingAsync());
        await p.QueryAsync(db => AlertService.EvaluateAsync(db, rules, notifications, mapping, DateTimeOffset.UtcNow, default));

        Assert.Equal("resolved", Assert.Single(await AlertsAsync(p)).Status);
    }
}
