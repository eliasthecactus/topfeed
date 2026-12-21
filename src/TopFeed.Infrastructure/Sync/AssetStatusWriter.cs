using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Sets hardware assets to in use or inactive (Rules, Inactivity, "Set the status in TOPdesk"), and takes an archived
/// asset that the sources still report out of the archive, with the status for in use. Each change goes
/// through the dispatcher (write kind <see cref="WriteKind.TopdeskAssetStatus"/>): in dry run it is only planned. Right
/// before the write the asset is read again; when its status is no longer the one the decision rests on, or it was
/// archived meanwhile, nothing is written.
/// </summary>
public static class AssetStatusWriter
{
    public sealed record Result(int Inactive, int InUse, int Planned, int Unarchived = 0);

    public static async Task<Result> ApplyAsync(TopFeedDbContext db, ITopdeskClient topdesk, ActionDispatcher actions,
        IReadOnlyList<StatusChange> changes, DateTimeOffset now, CancellationToken ct)
    {
        // Every status decision is made again in each run: what is no longer planned leaves the pending list.
        actions.Cover(PendingSlot.StatusScope);
        int inactive = 0, inUse = 0, planned = 0, unarchived = 0;
        foreach (var c in changes)
        {
            var written = await actions.RunAsync(new PlannedAction(
                    WriteKind.TopdeskAssetStatus, c.AssetId,
                    c.FromArchive ? $"Take {c.Name} out of the archive, status {c.To}" : $"Status of {c.Name}: {c.From} to {c.To}",
                    Json.Write(new { status = c.From }), Json.Write(new { status = c.To }), c.Reason, c.DeviceId, c.Causing),
                async () =>
                {
                    var asset = await topdesk.GetAssetAsync(c.AssetId, ct)
                                ?? throw new InvalidOperationException($"{c.Name} is no longer in TOPdesk; the status was not set.");
                    if (c.FromArchive)
                    {
                        if (!asset.Archived) throw new InvalidOperationException($"{c.Name} was taken out of the archive in TOPdesk meanwhile; the status was not set.");
                        // Takes it out of the archive, then sets the status.
                        await topdesk.SetStatusAsync(c.AssetId, c.To, ct);
                        return;
                    }
                    if (asset.Archived) throw new InvalidOperationException($"{c.Name} was archived meanwhile; the status was not set.");
                    // The single-asset response may come without a status: then the one just read with the list counts.
                    if (asset.Status is { } now2 && !string.Equals(now2.Trim(), c.From.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"The status of {c.Name} changed in TOPdesk to {now2} since it was read; the status was not set.");
                    await topdesk.SetStatusAsync(c.AssetId, c.To, ct);
                },
                PendingSlot.Status(c.DeviceId), ct);
            if (!written)
            {
                if (actions.IsDry(WriteKind.TopdeskAssetStatus, c.Causing)) planned++;
                continue;
            }
            await db.Devices.Where(d => d.Id == c.DeviceId).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.TopdeskStatus, c.To)
                .SetProperty(d => d.TopdeskStatusChangedAt, now)
                .SetProperty(d => d.StatusSetByTopFeed, c.To)
                .SetProperty(d => d.TopdeskArchived, d => c.FromArchive ? false : d.TopdeskArchived)
                // Out of the archive: its fields were not written while it was archived, they are in the next run.
                .SetProperty(d => d.Dirty, d => c.FromArchive || d.Dirty)
                .SetProperty(d => d.DirtyReason, d => c.FromArchive ? "taken out of the archive" : d.DirtyReason), ct);
            if (c.FromArchive) unarchived++;
            else if (c.ToInactive) inactive++; else inUse++;
        }
        await actions.SavePendingAsync(ct);
        return new Result(inactive, inUse, planned, unarchived);
    }
}
