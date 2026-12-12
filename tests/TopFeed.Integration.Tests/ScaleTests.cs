using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>
/// The sync run works in rounds (records per source, devices to merge, software versions to publish) and lets go of
/// what a round loaded. Where a round ends must not change what TopFeed plans or writes.
/// </summary>
[Collection("pipeline")]
public sealed class ScaleTests
{
    private sealed record Outcome(List<string> Pending, List<string> PlannedDry, List<string> Writes, List<string> PendingAfterLive,
        List<string> Devices, List<string> Installations, List<string> Versions, int WritesOfQuietRun);

    [Fact]
    public async Task Small_rounds_plan_and_write_the_same_as_the_default_rounds()
    {
        var expected = await RunAsync();
        var (devices, records, versions) = (DeviceProcessor.ChunkSize, RecordStore.BatchSize, SoftwarePublisher.BatchSize);
        Outcome actual;
        try
        {
            (DeviceProcessor.ChunkSize, RecordStore.BatchSize, SoftwarePublisher.BatchSize) = (3, 2, 2);
            actual = await RunAsync();
        }
        finally
        {
            (DeviceProcessor.ChunkSize, RecordStore.BatchSize, SoftwarePublisher.BatchSize) = (devices, records, versions);
        }

        Assert.NotEmpty(expected.Pending);
        Assert.NotEmpty(expected.Writes);
        Same(expected.Pending, actual.Pending);
        Same(expected.PlannedDry, actual.PlannedDry);
        Same(expected.Writes, actual.Writes);
        Same(expected.PendingAfterLive, actual.PendingAfterLive);
        Same(expected.Devices, actual.Devices);
        Same(expected.Installations, actual.Installations);
        Same(expected.Versions, actual.Versions);
        Assert.Equal(0, expected.WritesOfQuietRun);
        Assert.Equal(0, actual.WritesOfQuietRun);
    }

    /// <summary>A dry run, then the same pipeline live (with the preview of the first live run), then a quiet run.</summary>
    private static async Task<Outcome> RunAsync()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        // Keys carry the IDs TopFeed generates, which differ per database: compare what a change says.
        var pending = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().ToListAsync());
        var planned = await p.QueryAsync(db => db.PlannedActions.AsNoTracking().ToListAsync());

        await p.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.DryRun, new DryRunConfig { Global = false }, "admin");
        await p.QueryAsync(db => db.Integrations.ExecuteUpdateAsync(s => s.SetProperty(i => i.DryRun, false)));
        await p.RunAsync();
        var writes = p.Topdesk.Writes;
        var left = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().ToListAsync());
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().ToListAsync());
        var names = devices.ToDictionary(d => d.Id, d => d.TopdeskAssetId);
        var versions = await p.QueryAsync(db => db.SoftwareVersions.AsNoTracking()
            .Join(db.SoftwareProducts, v => v.ProductId, x => x.Id, (v, x) => new { v.Id, x.ProductKey, v.Version, v.InstallCount, v.Status, v.SourcesCsv, Created = v.TopdeskAssetId != null, Grid = v.GridHash != null })
            .ToListAsync());
        var versionNames = versions.ToDictionary(v => v.Id, v => $"{v.ProductKey} {v.Version}");
        var installs = await p.QueryAsync(db => db.DeviceSoftware.AsNoTracking().ToListAsync());

        // The fake TOPdesk numbers new assets in the order they are created, and versions first seen in the same
        // millisecond have no fixed order: a created asset is compared by its name.
        var created = writes.Where(w => w.Kind == "create").ToDictionary(w => w.Target, w => w.Payload["@name"]!);
        string Named(string target) => created.TryGetValue(target.Split('/')[0], out var name) ? name + target[target.Split('/')[0].Length..] : target;

        await p.RunAsync();
        return new Outcome(
            Sorted(pending.Select(x => $"{x.Kind}|{x.Target}|{x.Summary}|{x.Before}|{x.After}|{x.Reason}|{x.State}|{x.CausingIntegrations}")),
            // The text of an e-mail or incident names devices by the generated IDs: only that it was planned is compared.
            Sorted(planned.Select(x => x.Kind is nameof(WriteKind.Email) or nameof(WriteKind.TopdeskIncident)
                ? $"{x.Kind}|{x.Target}|{x.Summary}|{x.Status}"
                : $"{x.Kind}|{x.Target}|{x.Summary}|{x.Before}|{x.After}|{x.Reason}|{x.Status}|{x.CausingIntegrations}")),
            Sorted(writes.Select(w => $"{w.Kind}|{Named(w.Target)}|{string.Join(";", w.Payload.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))}")),
            Sorted(left.Select(x => $"{x.Kind}|{x.Target}|{x.Summary}|{x.State}")),
            Sorted(devices.Select(d => $"{d.TopdeskAssetId}|{d.Dirty}|{d.DeviceClass}|{d.ServerType}|{d.ServerRole}|{d.ActivityState}|{d.SourcesGridHash != null}|{Canonical(d.TopdeskFieldsJson)}")),
            Sorted(installs.Select(i => $"{names[i.DeviceId]}|{versionNames[i.VersionId]}|{i.Source}|{i.MissingCount}")),
            Sorted(versions.Select(v => $"{v.ProductKey}|{v.Version}|{v.InstallCount}|{v.Status}|{v.SourcesCsv}|{v.Created}|{v.Grid}")),
            p.Topdesk.Writes.Count - writes.Count);
    }

    /// <summary>Same rows; a difference is reported with the rows themselves, not with their position.</summary>
    private static void Same(List<string> expected, List<string> actual)
    {
        var (missing, extra) = (expected.Except(actual).Take(3).ToList(), actual.Except(expected).Take(3).ToList());
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"Only with the default rounds:\n{string.Join("\n", missing)}\nOnly with small rounds:\n{string.Join("\n", extra)}");
        Assert.Equal(expected.Count, actual.Count);
    }

    private static List<string> Sorted(IEnumerable<string> rows) => rows.Order(StringComparer.Ordinal).ToList();

    /// <summary>jsonb does not keep the order of keys.</summary>
    private static string Canonical(string json) => string.Join(";",
        Json.Read<Dictionary<string, string?>>(json).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
}
