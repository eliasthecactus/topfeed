using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The status field moved from the TOPdesk integration to the TOPdesk mapping (migration StatusFieldOnMapping).</summary>
[Collection("pipeline")]
public sealed class StatusFieldMigrationTests
{
    private static async Task BackAndForthAsync(Pipeline p, string integrationValue, string? mappingJson)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var migrations = db.Database.GetMigrations().ToList();
        var own = migrations.Single(m => m.EndsWith("_StatusFieldOnMapping", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(migrations[migrations.IndexOf(own) - 1]);
        await db.Database.ExecuteSqlAsync($"""update integrations set settings_json = settings_json || jsonb_build_object('statusFieldId', {integrationValue}::text) where type = 'Topdesk'""");
        await db.Database.ExecuteSqlAsync($"delete from settings where key = 'topdesk_mapping'");
        if (mappingJson is not null)
            await db.Database.ExecuteSqlAsync($"insert into settings (key, value_json, updated_at) values ('topdesk_mapping', {mappingJson}::jsonb, now())");
        await db.Database.MigrateAsync();
    }

    private static Task<int> LeftOnIntegrationAsync(Pipeline p) => p.QueryAsync(db => db.Database
        .SqlQuery<int>($"""select count(*)::int as "Value" from integrations where settings_json ? 'statusFieldId'""").SingleAsync());

    [Fact]
    public async Task The_field_of_the_integration_moves_to_the_mapping_and_one_chosen_there_stays()
    {
        await using var p = await Pipeline.CreateAsync();
        Assert.True(await p.QueryAsync(db => db.Integrations.AnyAsync(i => i.Type == nameof(IntegrationType.Topdesk))));
        var store = p.Services.GetRequiredService<SettingsStore>();

        // No mapping stored yet: one is created with the field; the rest keeps its defaults.
        await BackAndForthAsync(p, "lifecycle", null);
        var mapping = await store.MappingAsync();
        Assert.Equal("lifecycle", mapping.StatusFieldId);
        Assert.Equal(new TopdeskMappingConfig().IgnoreFieldId, mapping.IgnoreFieldId);
        Assert.Equal(0, await LeftOnIntegrationAsync(p));

        // A stored mapping keeps its other fields and gets the status field.
        await BackAndForthAsync(p, "lifecycle", """{"networkGridFieldId":"net"}""");
        mapping = await store.MappingAsync();
        Assert.Equal(("lifecycle", "net"), (mapping.StatusFieldId, mapping.NetworkGridFieldId));

        // A field already chosen on the mapping stays; TOPdesk's own @status is no choice to carry over.
        await BackAndForthAsync(p, "other", """{"statusFieldId":"chosen"}""");
        Assert.Equal("chosen", (await store.MappingAsync()).StatusFieldId);
        await BackAndForthAsync(p, "@status", null);
        Assert.Equal("", (await store.MappingAsync()).StatusFieldId);
        Assert.Equal(0, await LeftOnIntegrationAsync(p));
    }

    [Fact]
    public void The_client_gets_the_field_of_the_mapping_never_an_old_one_of_the_integration()
    {
        var cfg = new IntegrationConfig
        {
            Id = "td", Type = IntegrationType.Topdesk, Name = "TOPdesk",
            Settings = new Dictionary<string, string> { ["baseUrl"] = "https://td.example", [TopdeskStatusField.Setting] = "old" },
        };

        Assert.Equal("lifecycle", cfg.WithStatusField(" lifecycle ").Setting(TopdeskStatusField.Setting));
        Assert.Null(cfg.WithStatusField("").Setting(TopdeskStatusField.Setting));
        Assert.Equal("https://td.example", cfg.WithStatusField(null).Setting("baseUrl"));
    }
}
