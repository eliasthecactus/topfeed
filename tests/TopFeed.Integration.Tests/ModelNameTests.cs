using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>Readable names for the model numbers of Lenovo, through whole sync runs.</summary>
[Collection("pipeline")]
public sealed class ModelNameTests
{
    private const string Number = "21D8006XMZ", T14 = "ThinkPad T14 Gen 4";

    private sealed record Row(Guid Id, string? Model, string? Number, string? InTopdesk);

    /// <summary>The Lenovo devices whose number a source reports, by name.</summary>
    private static async Task<Dictionary<string, Row>> LenovosAsync(Pipeline p)
    {
        var field = (await p.Services.GetRequiredService<SettingsStore>().MappingAsync()).HardwareTemplates.SelectMany(t => t.Fields).First(f => f.FieldKey == FieldKeys.Model).TopdeskFieldId;
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).ToListAsync());
        return devices.Select(d => (Device: d, Merged: Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson) ?? []))
            .Where(d => d.Merged.GetValueOrDefault(FieldKeys.ModelNumber) is not null)
            .ToDictionary(d => d.Device.TopdeskName, d => new Row(d.Device.Id, d.Merged.GetValueOrDefault(FieldKeys.Model)?.Value, d.Merged[FieldKeys.ModelNumber].Value,
                Json.TryRead<Dictionary<string, string?>>(d.Device.TopdeskFieldsJson)?.GetValueOrDefault(field)));
    }

    private static Task<ModelNameState> StateAsync(Pipeline p) => p.Services.GetRequiredService<SettingsStore>().GetAsync<ModelNameState>(ModelNames.StateKey);

    [Fact]
    public async Task Names_are_learned_typed_and_kept()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await p.RunAsync();

        // The first run knows the names already, also for the computers without an agent.
        var lenovos = await LenovosAsync(p);
        var (nameless, unnamed) = Assert.Single(lenovos, d => d.Value.Number == Number);
        Assert.Equal(Number, unnamed.Model);
        Assert.All(lenovos.Where(d => d.Key != nameless), d => Assert.Equal(T14, d.Value.Model));
        Assert.True(lenovos.Count > 5);
        var withoutAgent = await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null
            && db.SourceRecords.Any(r => r.DeviceId == d.Id && r.Manufacturer == "LENOVO" && r.Source == "Intune") && !db.SourceRecords.Any(r => r.DeviceId == d.Id && r.Source == "PushAgent")));
        Assert.True(withoutAgent > 1, "no device proves that a name is used elsewhere");
        Assert.Equal(new Dictionary<string, string> { ["21HD"] = T14 }, (await StateAsync(p)).Learned);
        var inUse = await p.QueryAsync(db => ModelNames.InUseAsync(db, default));
        Assert.Equal(["21D8", "21HD"], inUse.Select(t => t.MachineType));
        Assert.Equal((1, Number), (inUse[0].Devices, inUse[0].Example));
        Assert.DoesNotContain("Model names", (await p.RunAsync()).Summary);

        // A typed name reaches the devices of the machine type, and only them, with the next run.
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig { ModelNames = new() { ["21D8"] = "ThinkPad P15v Gen 3" } }, "test");
        var run = await p.RunAsync();
        Assert.Contains("Model names: new or changed for 1 device(s)", run.Summary);
        Assert.Contains("Devices merged: 1", run.Summary);
        await p.RunAsync();
        unnamed = (await LenovosAsync(p))[nameless];
        Assert.Equal(("ThinkPad P15v Gen 3", Number, "ThinkPad P15v Gen 3"), (unnamed.Model, unnamed.Number, unnamed.InTopdesk));

        // Removed again, the device shows the number.
        await settings.SetAsync(SettingKeys.Fields, new FieldsConfig(), "test");
        await p.RunAsync();
        Assert.Equal(Number, (await LenovosAsync(p))[nameless].Model);

        // The rules have the names, but are not stored with them.
        var rules = await settings.RulesAsync();
        Assert.Equal(T14, rules.ModelNames.NameOf("21HD0043MZ"));
        await settings.SetAsync(SettingKeys.Rules, rules, "test");
        Assert.DoesNotContain("T14", await p.QueryAsync(db => db.Settings.Where(s => s.Key == SettingKeys.Rules).Select(s => s.ValueJson).SingleAsync()));

        // Learned names stay when no computer reports them any more.
        await p.QueryAsync(async db =>
        {
            var state = await StateAsync(p);
            var (book, marked) = await ModelNames.LearnAsync(db, rules, DateTimeOffset.UtcNow, default);
            Assert.Equal((T14, 0), (book.NameOf("21HD"), marked));
            await db.SourceRecords.Where(r => r.Source == "PushAgent").ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true));
            (book, marked) = await ModelNames.LearnAsync(db, rules, DateTimeOffset.UtcNow, default);
            Assert.Equal((T14, 0), (book.NameOf("21HD"), marked));
            return state;
        });
    }

    [Fact]
    public async Task An_unknown_device_is_shown_with_the_name_of_its_model()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // A Lenovo whose asset is not there: its records are an unknown device.
        var id = (await LenovosAsync(p)).OrderBy(d => d.Key, StringComparer.Ordinal).First(d => d.Value.Model == T14).Value.Id;
        await p.QueryAsync(async db =>
        {
            await db.SourceRecords.Where(r => r.DeviceId == id && r.Source != "Intune").ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true));
            await db.SourceRecords.Where(r => r.DeviceId == id && !r.IsDeleted).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeviceId, (Guid?)null).SetProperty(r => r.MatchOutcome, "Unmatched").SetProperty(r => r.NeedsMatch, false)
                .SetProperty(r => r.Serial, "PF0NEW01").SetProperty(r => r.LastValidatedAt, DateTimeOffset.UtcNow));
            var rules = await p.Services.GetRequiredService<SettingsStore>().RulesAsync();
            await new MatchingService(rules.ToMatchSettings(), rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), await p.Services.GetRequiredService<SettingsStore>().MappingAsync())
                .RunAsync(db, DateTimeOffset.UtcNow, default);
            var record = await db.SourceRecords.AsNoTracking().Where(r => r.Serial == "PF0NEW01").SingleAsync();
            var cluster = await db.UnknownClusters.AsNoTracking().SingleAsync(c => c.Id == record.ClusterId);
            Assert.Contains(T14, cluster.DetailsJson);
            return 0;
        });
    }
}
