using System.Text.Json;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class ValueRuleIntegrationTests
{
    private static readonly ValueRule BuildFromVersion = new()
    {
        Name = "Build from version", Source = SourceKind.PushAgent, Field = FieldKeys.OsVersion, Target = FieldKeys.OsBuild,
        Steps = [new ValueStep { Kind = ValueStepKind.Extract, Pattern = @"^\d+\.\d+\.(\d+)" }],
    };

    private static Dictionary<string, MergedField> Merged(DeviceEntity d) => Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? [];

    [Fact]
    public async Task Rules_change_the_values_keep_the_original_and_are_undone_when_removed()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await p.RunAsync();

        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig
        {
            CustomFields = [new CustomField { Key = "risk_score", Name = "Risk score" }],
            ValueRules = [BuildFromVersion],
        }, "test");

        // Saving re-applies the rules to the stored records at once; the original stays.
        var agentRecords = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.Source == "PushAgent" && !r.IsDeleted).ToListAsync());
        var windows = agentRecords.Where(r => Json.Read<SourceRecord>(r.NormalizedJson).Field(FieldKeys.OsVersion)?.StartsWith("10.0.26100") == true).ToList();
        Assert.NotEmpty(windows);
        Assert.All(windows, r =>
        {
            Assert.Equal("26100", Json.Read<SourceRecord>(r.NormalizedJson).Field(FieldKeys.OsBuild));
            Assert.NotNull(r.RawFieldsJson);
            Assert.False(Json.Read<Dictionary<string, FieldValue>>(r.RawFieldsJson!).ContainsKey(FieldKeys.OsBuild));
        });
        Assert.True(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty && d.DirtyReason == "value rules changed")));

        // The next sync merges the new value and keeps the agent's own value (custom_risk_score) as a custom field.
        await p.RunAsync();
        // A record that belongs to a device (some agents report machines that are not in TOPdesk), and that device as it
        // is now: a run can merge the device it had before into another one.
        var linked = await p.QueryAsync(db => db.SourceRecords.Where(r => windows.Select(w => w.Id).Contains(r.Id) && r.DeviceId != null).OrderBy(r => r.Id).FirstAsync());
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking().FirstAsync(d => d.Id == db.SourceRecords.Where(r => r.Id == linked.Id).Select(r => r.DeviceId).First()));
        var merged = Merged(device);
        Assert.Equal("26100", merged[FieldKeys.OsBuild].Value);
        Assert.Equal(SourceKind.PushAgent, merged[FieldKeys.OsBuild].Source);
        Assert.True(merged.ContainsKey("custom_risk_score"));

        // A record received again goes through the rules too.
        await p.RunAsync();
        Assert.All(await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => windows.Select(w => w.Id).Contains(r.Id)).ToListAsync()),
            r => Assert.Equal("26100", Json.Read<SourceRecord>(r.NormalizedJson).Field(FieldKeys.OsBuild)));

        // Without the rule the records are as the source sent them again.
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig { CustomFields = [new CustomField { Key = "risk_score", Name = "Risk score" }] }, "test");
        Assert.All(await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => windows.Select(w => w.Id).Contains(r.Id)).ToListAsync()), r =>
        {
            Assert.Null(r.RawFieldsJson);
            Assert.Null(Json.Read<SourceRecord>(r.NormalizedJson).Field(FieldKeys.OsBuild));
        });
        await p.RunAsync();
        device = await p.QueryAsync(db => db.Devices.AsNoTracking().FirstAsync(d => d.Id == db.SourceRecords.Where(r => r.Id == linked.Id).Select(r => r.DeviceId).First()));
        Assert.False(Merged(device).ContainsKey(FieldKeys.OsBuild));
    }

    [Fact]
    public async Task A_custom_field_mapped_to_TOPdesk_is_written()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig { CustomFields = [new CustomField { Key = "risk_score", Name = "Risk score" }] }, "test");
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t.Key == "computer"
                ? t with { Fields = [.. t.Fields, new Core.Reconciliation.FieldMapping("custom_risk_score", "risk")] } : t).ToList(),
        }, "test");

        await p.RunAsync();

        var planned = await p.QueryAsync(db => db.PlannedActions.AsNoTracking().Where(a => a.Summary.Contains("custom_risk_score")).ToListAsync());
        Assert.NotEmpty(planned);
        Assert.Contains(planned, a => a.After != null && a.After.Contains("\"risk\""));
    }

    [Fact]
    public async Task Trying_the_rules_stores_nothing_and_lists_the_values_agents_send()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var before = await db.SourceRecords.AsNoTracking().Select(r => r.NormalizedJson).ToListAsync();

        var preview = await ValueRuleService.PreviewAsync(db, [BuildFromVersion], default);

        Assert.True(preview.RecordsChanged > 0);
        Assert.Equal(preview.RecordsChanged, preview.ChangedPerRule[0]);
        Assert.Contains(preview.Samples, s => s.Field == FieldKeys.OsBuild && s.Before == null && s.After == "26100");
        Assert.Equal(before, await db.SourceRecords.AsNoTracking().Select(r => r.NormalizedJson).ToListAsync());

        var keys = await ValueRuleService.CustomKeysAsync(db, default);
        Assert.Contains(keys, k => k.Key == "risk_score" && k.Records > 0);
    }

    [Fact]
    public void Agent_values_are_checked_and_stored_as_custom_fields()
    {
        JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
        var payload = new PushPayload
        {
            AgentId = Guid.NewGuid(), CollectedAt = DateTimeOffset.UtcNow, Hostname = "PC-1",
            CustomValues = new() { ["risk_score"] = J("42"), ["patched"] = J("true"), ["owner"] = J("\"Team A\"") },
        };
        Assert.Empty(PushIngest.Validate(payload));
        var record = PushIngest.ToRecord(payload, DateTimeOffset.UtcNow);
        Assert.Equal("42", record.Field("custom_risk_score"));
        Assert.Equal("true", record.Field("custom_patched"));
        Assert.Equal("Team A", record.Field("custom_owner"));

        var bad = payload with { CustomValues = new() { ["Bad Key"] = J("1"), ["nested"] = J("{\"a\":1}"), ["long"] = J($"\"{new string('x', 1001)}\"") } };
        var errors = PushIngest.Validate(bad);
        Assert.Contains("CustomValues.Bad Key", errors.Keys);
        Assert.Contains("CustomValues.nested", errors.Keys);
        Assert.Contains("CustomValues.long", errors.Keys);
    }
}
