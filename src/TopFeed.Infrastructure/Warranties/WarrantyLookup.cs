using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Warranties;

/// <param name="Known">Devices whose warranty TopFeed has.</param>
/// <param name="Asked">Serial numbers looked up in this run.</param>
/// <param name="Left">Serial numbers left for the next runs.</param>
public sealed record WarrantyLookupResult(int Known, int Asked, int Found, int Changed, int Left);

/// <summary>
/// Looks up the warranty of the Lenovo devices that are in TOPdesk. Only their serial numbers leave TopFeed (and the machine
/// type, when Lenovo asks for it). A device is asked for once and then again after some weeks, so most runs ask for nothing.
/// </summary>
public sealed class WarrantyLookup(LenovoClient lenovo)
{
    public const int DefaultRefreshDays = 30;
    /// <summary>A new device can be missing at Lenovo for a while, so it is asked for again sooner.</summary>
    private const int NotFoundDays = 7;
    /// <summary>Serial numbers per run. A large fleet is spread over the first runs.</summary>
    internal static int MaxPerRun { get; set; } = 1000;

    private sealed record Candidate(string Serial, string? Manufacturer, string? Model);

    public async Task<WarrantyLookupResult> RunAsync(TopFeedDbContext db, IntegrationConfig config, DateTimeOffset now, Action<int>? expect, Action? advance, CancellationToken ct)
    {
        var refresh = int.TryParse(config.Setting("refreshDays"), NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? Math.Clamp(days, 1, 365) : DefaultRefreshDays;
        // Records linked to an asset: what is not in TOPdesk, or is a private device, is none of Lenovo's business.
        var reported = await db.Database.SqlQuery<Candidate>($"""
            select r.serial, r.manufacturer, r.normalized_json -> 'fields' -> 'model' ->> 'value' as model
            from source_records r join devices d on d.id = r.device_id
            where not r.is_deleted and r.superseded_by is null and r.serial is not null and r.manufacturer is not null
              and d.topdesk_read_at is not null and not d.topdesk_archived
            """).ToListAsync(ct);
        var devices = reported.Where(r => DeviceLinks.IsLenovo(r.Manufacturer, r.Serial))
            .GroupBy(r => SerialNormalizer.Normalize(r.Serial)!, StringComparer.Ordinal)
            .Select(g => new LenovoDevice(g.Key, g.Select(r => LenovoModels.MachineType(r.Model)).FirstOrDefault(m => m is not null)))
            .OrderBy(d => d.Serial, StringComparer.Ordinal).ToList();
        var stored = await db.Warranties.ToDictionaryAsync(w => w.Serial, StringComparer.Ordinal, ct);

        bool Due(LenovoDevice d) => !stored.TryGetValue(d.Serial, out var w) || now - w.CheckedAt >= TimeSpan.FromDays(w.Found ? refresh : Math.Min(refresh, NotFoundDays));
        // New devices first, then those not asked for the longest.
        var due = devices.Where(Due).OrderBy(d => stored.GetValueOrDefault(d.Serial)?.CheckedAt ?? DateTimeOffset.MinValue).ToList();
        var ask = due.Take(MaxPerRun).ToList();
        expect?.Invoke(ask.Count);
        int found = 0, changed = 0;
        foreach (var batch in ask.Chunk(LenovoClient.BatchSize))
        {
            var answers = await lenovo.LookUpAsync(config, batch, ct);
            var different = new List<string>();
            foreach (var a in answers)
            {
                if (!stored.TryGetValue(a.Serial, out var w)) db.Warranties.Add(stored[a.Serial] = w = new WarrantyEntity { Serial = a.Serial });
                if (a.Result == LenovoResult.Found) found++;
                if (w.Set(a, now)) different.Add(a.Serial);
                advance?.Invoke();
            }
            // Saved batch by batch: what was answered stays when a later request fails.
            await db.SaveChangesAsync(ct);
            changed += different.Count;
            if (different.Count > 0) await MarkDevicesAsync(db, different, "warranty changed", ct);
        }
        return new(devices.Count(d => stored.TryGetValue(d.Serial, out var w) && w.Found), ask.Count, found, changed, due.Count - ask.Count);
    }

    /// <summary>Everything looked up goes with the integration, and the values leave the devices at the next merge.</summary>
    internal static async Task ForgetAsync(TopFeedDbContext db, CancellationToken ct)
    {
        await MarkDevicesAsync(db, await db.Warranties.Where(w => w.Found).Select(w => w.Serial).ToListAsync(ct), "integration deleted", ct);
        await db.Warranties.ExecuteDeleteAsync(ct);
    }

    private static async Task MarkDevicesAsync(TopFeedDbContext db, List<string> serials, string reason, CancellationToken ct)
    {
        if (serials.Count == 0) return;
        var ids = await db.SourceRecords.AsNoTracking().Where(r => r.DeviceId != null && !r.IsDeleted && r.Serial != null && serials.Contains(r.Serial))
            .Select(r => r.DeviceId!.Value).Distinct().ToHashSetAsync(ct);
        if (ids.Count > 0) await DeviceDirty.MarkAsync(db, db.Devices.Where(d => ids.Contains(d.Id) && !d.Dirty), d => ids.Contains(d.Id) && !d.Dirty, reason, ct);
    }
}
