using TopFeed.Core.Classification;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class TemplateAssignmentTests
{
    private const string LegacyMapping = """
        {"templates":{"Computer":"Computer","Server":"Server","Phone":"","Tablet":"Tablet","Software":"Software"},
         "fields":{"Computer":[{"fieldKey":"serial_number","topdeskFieldId":"serial"},{"fieldKey":"hostname","topdeskFieldId":"hostname"}],
                   "Server":[{"fieldKey":"serial_number","topdeskFieldId":"srv_serial"}]},
         "ignoreFieldId":"skip_me"}
        """;

    [Fact]
    public async Task A_mapping_saved_by_0_2_becomes_a_list_of_templates()
    {
        await using var p = await Pipeline.CreateAsync();
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var e = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKeys.TopdeskMapping);
            if (e is null) db.Settings.Add(e = new SettingEntity { Key = SettingKeys.TopdeskMapping });
            e.ValueJson = LegacyMapping;
            await db.SaveChangesAsync();
        }

        var m = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();

        // A type without a template ("Phone": "") is left out, as before.
        Assert.Equal(["computer", "server", "tablet"], m.HardwareTemplates.Select(t => t.Key));
        Assert.Equal("Computer", m.Template("computer")!.Reference);
        Assert.Equal(2, m.Template("computer")!.Fields.Count);
        Assert.Equal("srv_serial", m.FieldId("server", TemplateKind.Server, FieldKeys.Serial));
        Assert.Equal("hostname", m.FieldId("server", TemplateKind.Server, FieldKeys.Hostname)); // falls back to the computer template
        Assert.Equal("Software", m.SoftwareTemplate);
        Assert.Equal("skip_me", m.IgnoreFieldId);
        Assert.Null(m.Templates);
        Assert.DoesNotContain("\"templates\"", Json.Write(m));
    }

    [Fact]
    public async Task Assignment_rules_pick_the_template_and_flag_assets_in_another_one()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        var computer = mapping.Template("computer")!;
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = [.. mapping.HardwareTemplates, computer with { Key = "nb", Name = "Notebook", Reference = "Notebook" }],
            TemplateRules = [new TemplateRule { Template = "nb", Conditions = [new RuleCondition { Field = FieldKeys.ChassisType, Operator = ConditionOperator.Is, Value = "notebook" }] }],
        }, "test");

        await p.RunAsync();

        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TemplateKey == "computer").ToListAsync());
        Assert.NotEmpty(devices);
        string? Chassis(DeviceEntity d) => (Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? []).GetValueOrDefault(FieldKeys.ChassisType)?.Value;
        var notebooks = devices.Where(d => Chassis(d) == "notebook").ToList();
        Assert.NotEmpty(notebooks);
        Assert.All(notebooks, d => Assert.Equal("nb", d.SuggestedTemplateKey));
        Assert.All(notebooks, d => Assert.Equal("assignment rule 1", d.SuggestedTemplateReason));
        Assert.All(devices.Except(notebooks), d => Assert.Null(d.SuggestedTemplateKey));

        // Every flagged asset gets an alert, unless it is archived, excluded from sync or muted.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var flagged = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.SuggestedTemplateKey != null && !d.TopdeskArchived && !d.IgnoreDynamicSync).ToListAsync());
        var expected = flagged.Where(d => d.SuppressAlertsUntil is not { } until || until < today).Select(d => (Guid?)d.Id).Order().ToList();
        var alerts = await p.QueryAsync(db => db.Alerts.Where(a => a.Type == "WrongTemplate").Select(a => a.DeviceId).ToListAsync());
        Assert.NotEmpty(alerts);
        Assert.Equal(expected, alerts.Order());

        // Unknown devices: a notebook is proposed for the notebook template, with that template's fields.
        var clusters = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).ToListAsync());
        var unknownNotebook = clusters.FirstOrDefault(c => c.SuggestedTemplate == "nb");
        Assert.NotNull(unknownNotebook);
        Assert.Contains("assignment rule 1", unknownNotebook.DetailsJson);
        var (_, template, fields) = await p.Resolution.ProposeAssetAsync(unknownNotebook.Id);
        Assert.Equal("Notebook", template?.Name);
        Assert.Contains("serial", fields.Keys);

        // Without the rule nothing is flagged any more.
        await settings.SetAsync(SettingKeys.TopdeskMapping, (await settings.MappingAsync()) with { TemplateRules = [] }, "test");
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.Devices.CountAsync(d => d.SuggestedTemplateKey != null)));
    }

    [Fact]
    public async Task Trying_the_rules_reports_what_they_would_do_without_storing_anything()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var draft = mapping with
        {
            HardwareTemplates = [.. mapping.HardwareTemplates, mapping.Template("computer")! with { Key = "nb", Name = "Notebook", Reference = "Notebook" }],
            TemplateRules = [new TemplateRule { Template = "nb", Conditions = [new RuleCondition { Field = FieldKeys.ChassisType, Operator = ConditionOperator.Is, Value = "notebook" }] }],
        };

        await using var db = await p.DbFactory.CreateDbContextAsync();
        var preview = await TemplateAssignment.PreviewAsync(db, draft, default);

        Assert.True(preview.MatchedByRule > 0);
        Assert.Equal(preview.MatchedByRule, preview.WrongTemplate.Count);
        Assert.All(preview.WrongTemplate, w => Assert.Equal("Notebook", w.Suggested));
        Assert.True(preview.UnknownBySuggestion.ContainsKey("Notebook"));
        Assert.Equal(0, await db.Devices.CountAsync(d => d.SuggestedTemplateKey != null));
    }
}
