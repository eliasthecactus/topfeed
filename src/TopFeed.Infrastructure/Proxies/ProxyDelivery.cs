using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TopFeed.Core.Dns;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Sources.Proxies;

namespace TopFeed.Infrastructure.Proxies;

/// <summary>
/// A delivery that a sync run applies. It is removed in the same transaction that stores its records, so it is applied exactly
/// once: a second time would count as a second confirmation that records are missing, and remove them.
/// </summary>
internal sealed class ProxyDelivery : IAsyncDisposable
{
    private readonly TopFeedDbContext db;
    private readonly IDbContextTransaction transaction;

    private ProxyDelivery(TopFeedDbContext db, IDbContextTransaction transaction, Guid id, DateTimeOffset readAt, SourceFetchResult result)
    {
        this.db = db;
        this.transaction = transaction;
        Id = id;
        ReadAt = readAt;
        Result = result;
    }

    public Guid Id { get; }
    /// <summary>When the proxy read the system.</summary>
    public DateTimeOffset ReadAt { get; }
    public SourceFetchResult Result { get; }

    /// <summary>The integrations with a delivery that waits, and whether it was held back because it is empty.</summary>
    public static async Task<Dictionary<string, bool>> WaitingAsync(TopFeedDbContext db, CancellationToken ct) =>
        (await db.ProxySnapshots.AsNoTracking().Where(s => s.CompletedAt != null).Select(s => new { s.IntegrationId, s.CompletedAt, s.Held }).ToListAsync(ct))
        .GroupBy(s => s.IntegrationId).ToDictionary(g => g.Key, g => g.MaxBy(s => s.CompletedAt)!.Held);

    /// <summary>The newest delivery of an integration, or null when there is none any more.</summary>
    public static async Task<ProxyDelivery?> OpenAsync(TopFeedDbContext db, IntegrationConfig cfg, CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var snapshot = await db.ProxySnapshots
                .FromSql($"SELECT * FROM proxy_snapshots WHERE integration_id = {cfg.Id} AND completed_at IS NOT NULL ORDER BY completed_at DESC LIMIT 1 FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (snapshot is null)
            {
                await transaction.DisposeAsync();
                return null;
            }
            var records = new List<Core.Model.SourceRecord>(snapshot.Records);
            var zones = new List<DnsZone>();
            for (var n = 0; n < snapshot.Parts; n++)
            {
                var part = await db.ProxySnapshotParts.AsNoTracking().Where(p => p.SnapshotId == snapshot.Id && p.Number == n).Select(p => p.Data).SingleAsync(ct);
                if (n >= snapshot.Parts - snapshot.DnsParts) zones.AddRange(ProxyRecords.UnpackZones(part));
                else records.AddRange(ProxyRecords.Unpack(part, cfg.SourceKind));
            }
            return new(db, transaction, snapshot.Id, snapshot.ReadAt, new(records, snapshot.IsComplete, Json.TryRead<List<string>>(snapshot.WarningsJson) ?? [])
            {
                Dns = snapshot.DnsParts == 0 ? null : new(DnsZone.Merge(zones), snapshot.DnsComplete),
            });
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <summary>The records are stored: the delivery is done.</summary>
    public async Task FinishAsync(CancellationToken ct)
    {
        await db.ProxySnapshots.Where(s => s.Id == Id).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Keeps an empty delivery that was not applied for the case that an admin accepts it.</summary>
    public async Task HoldAsync(CancellationToken ct)
    {
        await transaction.RollbackAsync(ct);
        await db.ProxySnapshots.Where(s => s.Id == Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Held, true), ct);
    }

    /// <summary>Without <see cref="FinishAsync"/> nothing of the delivery is stored, and the next run tries it again.</summary>
    public ValueTask DisposeAsync() => transaction.DisposeAsync();
}
