using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>
/// The serial number of a TOPdesk asset is kept on the device in the form it is compared, with an index, so the
/// preview of a waiting agent does not read the fields of every asset.
/// </summary>
[Collection("pipeline")]
public sealed class TopdeskSerialTests
{
    private static SourceRecord Agent(string serial) => new()
    {
        Source = SourceKind.PushAgent, RecordId = "agent-" + Guid.NewGuid().ToString("N"), IntegrationId = PushIngest.IntegrationId,
        LastSeen = DateTimeOffset.UtcNow, Ids = new Identifiers { Serial = serial, Manufacturer = "HP" },
    };

    private static async Task<MatchingService> MatchingAsync(Pipeline p)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var rules = await settings.RulesAsync();
        return new MatchingService(rules.ToMatchSettings(), rules.InUseStatuses.ToHashSet(StringComparer.OrdinalIgnoreCase), await settings.MappingAsync());
    }

    /// <summary>A pipeline where no source delivers anything: the assets are known from TOPdesk alone.</summary>
    private static async Task<(Pipeline Pipeline, FakeDevice Device, Guid DeviceId)> TopdeskOnlyAsync(bool live = false)
    {
        var p = await Pipeline.CreateAsync(live);
        foreach (var id in new[] { "push-agent", "ad", "intune", "crowdstrike", "splashtop", "vcenter-1" }) p.EmptySources.Add(id);
        await p.RunAsync();
        var device = FakeFleet.Default.Devices.First(d => d.InTopdesk && d.Serial is not null && d.Kind == FakeKind.Notebook && d.Scenario == "normal" && d.Serial.Any(char.IsLetter));
        var deviceId = await p.QueryAsync(db => db.Devices.Where(x => x.TopdeskAssetId == FakeTopdeskClient.AssetIdFor(device.Index)).Select(x => x.Id).SingleAsync());
        return (p, device, deviceId);
    }

    private static async Task<bool> FoundAsync(Pipeline p, string serial, Guid deviceId)
    {
        var matching = await MatchingAsync(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        var index = await matching.BuildPreviewIndexAsync(db, Agent(serial), DateTimeOffset.UtcNow, default);
        return index.Get(deviceId) is not null;
    }

    /// <summary>What the column must hold: the serial field of the device's template, letters and digits in upper case.</summary>
    private static async Task AssertStoredSerialsAsync(Pipeline p)
    {
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).ToListAsync());
        Assert.NotEmpty(devices);
        Assert.Contains(devices, d => d.TopdeskSerial is { Length: > 0 });
        foreach (var d in devices)
        {
            var kind = Enum.TryParse<TemplateKind>(d.TemplateKind, out var k) ? k : TemplateKind.Computer;
            var raw = Json.Read<Dictionary<string, string?>>(d.TopdeskFieldsJson).GetValueOrDefault(mapping.FieldId(d.TemplateKey, kind, FieldKeys.Serial));
            Assert.Equal(new string((raw ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()), d.TopdeskSerial);
        }
    }

    [Fact]
    public async Task The_serial_of_every_asset_read_is_stored_and_finds_the_device()
    {
        var (p, device, deviceId) = await TopdeskOnlyAsync();
        await using var _ = p;
        await AssertStoredSerialsAsync(p);
        Assert.Equal(device.Serial!.ToUpperInvariant(), await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).Select(d => d.TopdeskSerial).SingleAsync()));

        // Found through the stored value: emptying the fields of the asset in the database changes nothing.
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskFieldsJson, "{}")));
        Assert.True(await FoundAsync(p, device.Serial!.ToLowerInvariant(), deviceId));
        Assert.False(await FoundAsync(p, device.Serial![..^1], deviceId));
    }

    [Fact]
    public async Task Devices_without_a_stored_serial_are_still_found_and_the_next_read_fills_it()
    {
        var (p, device, deviceId) = await TopdeskOnlyAsync();
        await using var _ = p;
        // As after the upgrade: the column exists, no device has a value.
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskSerial, (string?)null)));
        Assert.True(await FoundAsync(p, device.Serial!, deviceId));
        Assert.False(await FoundAsync(p, device.Serial![..^1], deviceId));

        await p.RunAsync();
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.TopdeskReadAt != null && d.TopdeskSerial == null)));
        await AssertStoredSerialsAsync(p);
        Assert.True(await FoundAsync(p, device.Serial!, deviceId));
    }

    [Fact]
    public async Task A_changed_mapping_is_not_answered_from_values_computed_with_the_old_one()
    {
        var (p, device, deviceId) = await TopdeskOnlyAsync();
        await using var _ = p;
        // The stored values belong to another mapping (here: a stored value that is wrong, and a basis that differs).
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskSerial, "STALE0001")));
        await p.QueryAsync(db => db.Settings.Where(x => x.Key == TopdeskSerial.BasisKey)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ValueJson, Json.Write(new TopdeskSerial.Basis("another mapping")))));
        Assert.True(await FoundAsync(p, device.Serial!, deviceId));
        Assert.False(await FoundAsync(p, "STALE0001", deviceId));

        // The next run reads every asset with the current mapping: the stored values are right and used again.
        await p.RunAsync();
        await AssertStoredSerialsAsync(p);
        Assert.Equal(TopdeskSerial.BasisOf(await p.Services.GetRequiredService<SettingsStore>().MappingAsync()),
            Json.Read<TopdeskSerial.Basis>(await p.QueryAsync(db => db.Settings.Where(x => x.Key == TopdeskSerial.BasisKey).Select(x => x.ValueJson).SingleAsync())).Hash);
    }

    [Fact]
    public async Task The_stored_serial_follows_what_TopFeed_writes_to_the_asset()
    {
        // All sources deliver, live: TopFeed writes fields (serial numbers among them) and keeps its copy of the asset.
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        Assert.Contains(p.Topdesk.Writes, w => w.Kind == "update");
        await AssertStoredSerialsAsync(p);
    }
}
