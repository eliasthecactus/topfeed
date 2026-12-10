using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

internal static class DeviceDirty
{
    /// <summary>
    /// Marks devices for re-merge in one UPDATE and brings devices already tracked by <paramref name="db"/> in line.
    /// ExecuteUpdate bypasses the change tracker: a tracked device would otherwise keep Dirty=false as current and
    /// original value, and the processor's later "Dirty=false" would look unchanged and never reach the database.
    /// </summary>
    public static async Task<int> MarkAsync(TopFeedDbContext db, IQueryable<DeviceEntity> devices, Func<DeviceEntity, bool> sameFilter, string reason, CancellationToken ct)
    {
        var marked = await devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct);
        foreach (var e in db.ChangeTracker.Entries<DeviceEntity>().Where(e => e.State != EntityState.Added && sameFilter(e.Entity)))
        {
            e.Entity.Dirty = true;
            e.Entity.DirtyReason = reason;
            e.Property(x => x.Dirty).OriginalValue = true;
            e.Property(x => x.DirtyReason).OriginalValue = reason;
        }
        return marked;
    }
}
