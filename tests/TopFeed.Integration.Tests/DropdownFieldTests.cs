using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>TOPdesk dropdown fields take only an option ID; TopFeed translates values by the option names.</summary>
[Collection("pipeline")]
public sealed class DropdownFieldTests
{
    [Fact]
    public async Task The_options_seen_on_TOPdesk_are_kept()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var options = await p.QueryAsync(db => db.TopdeskOptions.AsNoTracking().Where(o => o.FieldId == "form_factor").ToListAsync());
        Assert.Contains(options, o => o.OptionId == "notebook" && o.Name == "Notebook");
    }

    [Fact]
    public async Task A_new_asset_gets_the_option_and_a_value_without_option_is_left_empty()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var computer = mapping.HardwareTemplates.First(t => t.Kind == Core.Classification.TemplateKind.Computer && t.Fields.Any(f => f.TopdeskFieldId == "form_factor"));
        var clusters = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).Take(2).ToListAsync());
        Assert.Equal(2, clusters.Count);

        // The option name in another case: written as the option ID.
        var ok = await p.Resolution.CreateAssetForClusterAsync(clusters[0].Id, computer.Key, "NEW-01",
            new Dictionary<string, string?> { ["serial"] = "SER-NEW-01", ["form_factor"] = "NOTEBOOK" }, "test");
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal("notebook", p.Topdesk.Writes.Last(w => w.Kind == "create").Payload["form_factor"]);

        // No option for the value: the asset is created anyway, without the field, and the message says so.
        var left = await p.Resolution.CreateAssetForClusterAsync(clusters[1].Id, computer.Key, "NEW-02",
            new Dictionary<string, string?> { ["serial"] = "SER-NEW-02", ["form_factor"] = "Tablet" }, "test");
        Assert.True(left.Ok, left.Message);
        Assert.Contains("Left empty", left.Message);
        Assert.Contains("'Tablet' is not an option", left.Message);
        var created = p.Topdesk.Writes.Last(w => w.Kind == "create");
        Assert.Equal("NEW-02", created.Payload["@name"]);
        Assert.False(created.Payload.ContainsKey("form_factor"));
    }

    [Fact]
    public async Task A_value_TOPdesk_refuses_is_left_out_and_the_asset_is_still_created()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var store = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await store.MappingAsync();
        var computer = mapping.HardwareTemplates.First(t => t.Kind == Core.Classification.TemplateKind.Computer && t.Fields.Any(f => f.TopdeskFieldId == "form_factor"));
        // A translation to an option that does not exist (any more) in TOPdesk.
        await store.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t.Key != computer.Key ? t : t with
            {
                Fields = t.Fields.Select(f => f.TopdeskFieldId != "form_factor" ? f : f with { DropdownOptions = new Dictionary<string, string> { ["Tablet"] = "opt-gone" } }).ToList(),
            }).ToList(),
        }, "test");
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().FirstAsync(c => !c.Resolved));

        var r = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, computer.Key, "NEW-03",
            new Dictionary<string, string?> { ["serial"] = "SER-NEW-03", ["form_factor"] = "Tablet" }, "test");

        Assert.True(r.Ok, r.Message);
        Assert.Contains("TOPdesk refused 'opt-gone' (Drop-down-Wert ist ungültig.)", r.Message);
        var created = p.Topdesk.Writes.Last(w => w.Kind == "create");
        Assert.Equal("NEW-03", created.Payload["@name"]);
        Assert.Equal("SER-NEW-03", created.Payload["serial"]);
        Assert.False(created.Payload.ContainsKey("form_factor"));
    }
}
