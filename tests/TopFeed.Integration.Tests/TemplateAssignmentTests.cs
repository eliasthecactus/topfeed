using TopFeed.Core.Classification;
using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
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
        Assert.Equal("srv_serial", m.FieldId("server", FieldKeys.Serial));
        Assert.Equal("hostname", m.FieldId("server", FieldKeys.Hostname)); // falls back to the fallback template, Computer
        // The types became routing and a fallback: where assets go did not change.
        Assert.Equal("computer", m.FallbackTemplate);
        Assert.Equal(["server:server", "tablet:tablet"], m.TemplateRules.Select(r => $"{r.Conditions.Single().Value}:{r.Template}"));
        Assert.All(m.TemplateRules, r => Assert.False(r.Flag));
        Assert.All(m.HardwareTemplates, t => Assert.Null(t.Kind));
        Assert.Equal("Software", m.SoftwareTemplate);
        Assert.Equal("skip_me", m.IgnoreFieldId);
        Assert.Null(m.Templates);
        Assert.DoesNotContain("\"templates\"", Json.Write(m));
    }

    /// <summary>An iPad and a Samsung tablet, as Intune reports them, filed as phones by the version before.</summary>
    [Fact]
    public async Task Tablets_are_recognised_by_their_model_and_no_longer_flagged_after_the_update()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with { TemplateRules = [.. mapping.TemplateRules.Select(r => r with { Flag = true })] }, "test");
        await p.RunAsync();

        Task<List<string>> TabletsAsync() => p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TemplateKey == "tablet")
            .OrderBy(d => d.TopdeskName).Select(d => d.TopdeskName + ": " + d.DeviceType + ", " + (d.SuggestedTemplateKey ?? "-")).ToListAsync());
        Task<int> AlertsAsync() => p.QueryAsync(db => db.Alerts.CountAsync(a => a.Type == "WrongTemplate" && (a.Status == "open" || a.Status == "acknowledged")));
        string[] right = ["USER003_TAB: Tablet, -", "USER005_IPAD: Tablet, -"];
        Assert.Equal(right, await TabletsAsync());
        Assert.Equal(0, await AlertsAsync());

        // As the version before left them, with a merge an hour ago by its rules.
        await p.QueryAsync(async db =>
        {
            foreach (var d in await db.Devices.Where(d => d.TemplateKey == "tablet").ToListAsync())
                (d.DeviceType, d.SuggestedTemplateKey, d.SuggestedTemplateReason) = (nameof(DeviceType.Phone), "phone", "routing rule 2");
            var s = await db.Settings.SingleAsync(x => x.Key == SyncOrchestrator.RemergeStateKey);
            s.ValueJson = Json.Write(new { LastRemerge = DateTimeOffset.UtcNow.AddHours(-1), Rules = 2 });
            return await db.SaveChangesAsync();
        });
        Assert.Contains("Merge after the update", (await p.RunAsync()).Summary);
        Assert.Equal(right, await TabletsAsync());
        Assert.Equal(0, await AlertsAsync());
    }

    /// <summary>Intune, where phones and tablets come from, gives no family: it follows from the name of the system.</summary>
    [Fact]
    public async Task Phones_and_tablets_get_the_family_of_their_operating_system()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        // A text field that is empty on every demo asset, so that the value has to be written.
        const string field = "risk_level";
        AssetTemplate WithFamily(AssetTemplate t) => t.Key is not ("phone" or "tablet") ? t
            : t with { Fields = [.. t.Fields, new FieldMapping(FieldKeys.OsFamily, field)] };
        var rule = new TemplateRule { Template = "phone", Conditions = [new RuleCondition { Field = FieldKeys.OsFamily, Operator = ConditionOperator.Is, Value = "iOS" }] };
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with { HardwareTemplates = [.. mapping.HardwareTemplates.Select(WithFamily)], TemplateRules = [rule, .. mapping.TemplateRules] }, "test");
        // One of the phones is not in TOPdesk yet.
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            await RecordStore.UpsertAsync(db, "intune-extra",
                [new SourceRecord
                {
                    Source = SourceKind.Intune, RecordId = "new-phone", LastSeen = now, Ids = new Identifiers { Serial = "NEWPHONE01", Manufacturer = "Apple" },
                    Fields = new Dictionary<string, FieldValue> { [FieldKeys.OsName] = new("iOS", now), [FieldKeys.OsVersion] = new("18.2", now) },
                }], true, true, new MatchSettings(), now, default);
            await db.SaveChangesAsync();
        }
        await p.RunAsync();

        var mobile = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => (d.TemplateKey == "phone" || d.TemplateKey == "tablet") && db.SourceRecords.Any(r => r.DeviceId == d.Id)).ToListAsync());
        Assert.NotEmpty(mobile);
        foreach (var d in mobile)
        {
            var family = Json.Read<Dictionary<string, MergedField>>(d.MergedJson).GetValueOrDefault(FieldKeys.OsFamily)?.Value;
            Assert.True(family is "iOS" or "Android", $"{d.TopdeskName}: {family}");
            Assert.Contains(p.Topdesk.Writes, w => w.Kind == "update" && w.Target == d.TopdeskAssetId && w.Payload.GetValueOrDefault(field) == family);
        }

        // A rule for the family holds for the phone that has no asset yet, and the asset gets the value from the start.
        var unknown = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Serial == "NEWPHONE01"));
        Assert.Contains("routing rule 1", unknown.DetailsJson);
        Assert.Equal("iOS", (await p.Resolution.ProposeAssetAsync(unknown.Id)).Fields[field]);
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
        Assert.All(notebooks, d => Assert.Equal("routing rule 1", d.SuggestedTemplateReason));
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
        Assert.Contains("routing rule 1", unknownNotebook.DetailsJson);
        var (_, template, fields) = await p.Resolution.ProposeAssetAsync(unknownNotebook.Id);
        Assert.Equal("Notebook", template?.Name);
        Assert.Contains("serial", fields.Keys);

        // The same rule without flagging: it still routes new assets, but flags nothing.
        var withRule = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, withRule with { TemplateRules = [.. withRule.TemplateRules.Select(r => r with { Flag = false })] }, "test");
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.Devices.CountAsync(d => d.SuggestedTemplateKey != null)));
        Assert.Contains(await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().Where(c => !c.Resolved).Select(c => c.SuggestedTemplate).ToListAsync()), k => k == "nb");

        // Without the rule nothing is flagged any more.
        await settings.SetAsync(SettingKeys.TopdeskMapping, (await settings.MappingAsync()) with { TemplateRules = [] }, "test");
        await p.RunAsync();
        Assert.Equal(0, await p.QueryAsync(db => db.Devices.CountAsync(d => d.SuggestedTemplateKey != null)));
    }

    [Fact]
    public async Task The_type_of_a_device_comes_from_its_data()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && db.SourceRecords.Any(r => r.DeviceId == d.Id)).ToListAsync());
        Assert.Contains(devices, d => d.DeviceType == nameof(DeviceType.Server));
        Assert.Contains(devices, d => d.DeviceType == nameof(DeviceType.Computer));
        foreach (var d in devices)
        {
            var merged = new MergedDevice(Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [], null);
            Assert.Equal(DeviceClassifier.Classify(merged).Type.ToString(), d.DeviceType);
        }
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

        // "Or" with a group in it, saved and read again: the notebooks as before, and the desktops of one manufacturer.
        string? Value(DeviceEntity d, string key) => (Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? []).GetValueOrDefault(key)?.Value;
        var devices = await db.Devices.AsNoTracking().Where(d => !d.TopdeskArchived && d.TemplateKey != null).ToListAsync();
        var maker = devices.Where(d => Value(d, FieldKeys.ChassisType) == "desktop").Select(d => Value(d, FieldKeys.Manufacturer)).First(m => m is not null)!;
        var grouped = draft with
        {
            TemplateRules = [draft.TemplateRules[0] with
            {
                Mode = ConditionMode.Any,
                Groups = [new ConditionGroup { Conditions = [new RuleCondition { Field = FieldKeys.ChassisType, Value = "desktop" }, new RuleCondition { Field = FieldKeys.Manufacturer, Value = maker }] }],
            }],
        };
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, grouped, "test");
        var both = await TemplateAssignment.PreviewAsync(db, await settings.MappingAsync(), default);
        var expected = devices.Count(d => Value(d, FieldKeys.ChassisType) == "notebook"
            || Value(d, FieldKeys.ChassisType) == "desktop" && string.Equals(Value(d, FieldKeys.Manufacturer), maker, StringComparison.OrdinalIgnoreCase));
        Assert.True(expected > preview.MatchedByRule);
        Assert.Equal(expected, both.MatchedByRule);
    }
}

public sealed class TemplateRoutingTests
{
    // A mapping as 0.12 stored it: every template with a type, and one rule of the user.
    private const string Typed = """
        {"hardwareTemplates":[
            {"key":"nb","name":"Notebook","kind":"Computer","reference":"Notebook","fields":[{"fieldKey":"serial_number","topdeskFieldId":"nb_serial"}]},
            {"key":"pc","name":"Desktop","kind":"Computer","reference":"Desktop","fields":[]},
            {"key":"srv","name":"Server","kind":"Server","reference":"Server","fields":[{"fieldKey":"serial_number","topdeskFieldId":"srv_serial"}]},
            {"key":"mob","name":"Mobile","kind":"Phone","reference":"Mobile","fields":[]}],
         "templateRules":[{"template":"pc","conditions":[{"field":"chassis_type","operator":"Is","value":"desktop"}]}]}
        """;

    private static Classification Is(DeviceType t) => new(t, ServerType.Unknown, ServerRole.Unknown, "test");
    private static IReadOnlyList<string> None(string _) => [];

    [Fact]
    public void Template_types_of_0_12_become_routing_after_the_users_rules_and_assets_go_where_they_went()
    {
        var m = Json.Read<TopdeskMappingConfig>(Typed).Upgraded();

        Assert.Equal("nb", m.FallbackTemplate);
        Assert.Equal(["pc", "srv", "mob"], m.TemplateRules.Select(r => r.Template));
        Assert.True(m.TemplateRules[0].Flag); // the user's rule flags as before
        Assert.All(m.TemplateRules.Skip(1), r => Assert.False(r.Flag)); // the type never flagged
        Assert.All(m.HardwareTemplates, t => Assert.Null(t.Kind));
        Assert.DoesNotContain("\"kind\"", Json.Write(m));

        Assert.Equal("srv", m.Choose(None, Is(DeviceType.Server)).Template!.Key);
        Assert.Equal("mob", m.Choose(None, Is(DeviceType.Phone)).Template!.Key);
        // No tablet template: the fallback, as the first template was before.
        Assert.Equal("nb", m.Choose(None, Is(DeviceType.Tablet)).Template!.Key);
        var computer = m.Choose(None, Is(DeviceType.Computer));
        Assert.Equal(("nb", false, false), (computer.Template!.Key, computer.ByRule, computer.Flag));
        Assert.Equal("pc", m.Choose(k => k == FieldKeys.ChassisType ? ["desktop"] : [], Is(DeviceType.Computer)).Template!.Key);

        // Rules up to 0.18 are plain lists: all conditions must hold, as before.
        Assert.All(m.TemplateRules, r => Assert.Equal((ConditionMode.All, 0), (r.Mode, r.Groups.Count)));

        // Read again after saving: nothing changes any more.
        Assert.Equal(Json.Write(m), Json.Write(Json.Read<TopdeskMappingConfig>(Json.Write(m)).Upgraded()));
    }

    [Fact]
    public void A_template_without_a_field_uses_the_field_of_the_fallback_template()
    {
        var m = Json.Read<TopdeskMappingConfig>(Typed).Upgraded();
        Assert.Equal("srv_serial", m.FieldId("srv", FieldKeys.Serial));
        Assert.Equal("nb_serial", m.FieldId("pc", FieldKeys.Serial));
        Assert.Equal("nb_serial", m.FieldId("gone", FieldKeys.Serial));
        Assert.Equal("hostname", m.FieldId("srv", FieldKeys.Hostname));
        // The fallback template removed: the first template takes its place.
        Assert.Equal("nb", (m with { FallbackTemplate = "gone" }).Fallback()!.Key);
    }

    [Fact]
    public void A_new_mapping_routes_by_type_without_flagging()
    {
        var m = new TopdeskMappingConfig().Upgraded();
        Assert.Equal("computer", m.FallbackTemplate);
        Assert.Equal(["server", "phone", "tablet"], m.TemplateRules.Select(r => r.Template));
        Assert.All(m.TemplateRules, r => Assert.False(r.Flag));
        foreach (var t in Enum.GetValues<DeviceType>())
            // OT, network and IoT devices have no template of their own until the admin adds one.
            Assert.Equal(t is DeviceType.Ot or DeviceType.Network or DeviceType.Iot ? "computer" : t.ToString().ToLowerInvariant(), m.Choose(None, Is(t)).Template!.Key);
    }

    [Fact]
    public void The_inactivity_threshold_follows_what_the_device_is()
    {
        var s = new Core.Alerts.InactivitySettings { Computer = TimeSpan.FromDays(60), BareMetalServer = TimeSpan.FromDays(7), VirtualServer = TimeSpan.FromDays(30), Mobile = TimeSpan.FromDays(45) };
        Core.Alerts.DeviceActivity A(DeviceType t, ServerType st = ServerType.Unknown) => new() { DeviceId = Guid.NewGuid(), Name = "x", Type = t, ServerType = st };
        Assert.Equal(7, Core.Alerts.AlertRules.ThresholdFor(A(DeviceType.Server, ServerType.BareMetal), s).TotalDays);
        Assert.Equal(30, Core.Alerts.AlertRules.ThresholdFor(A(DeviceType.Server, ServerType.Virtual), s).TotalDays);
        Assert.Equal(60, Core.Alerts.AlertRules.ThresholdFor(A(DeviceType.Computer), s).TotalDays);
    }
}
