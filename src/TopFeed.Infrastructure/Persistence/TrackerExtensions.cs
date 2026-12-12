using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

[assembly: InternalsVisibleTo("TopFeed.Integration.Tests")]

namespace TopFeed.Infrastructure.Persistence;

/// <summary>
/// Keeps the change tracker of a long-lived context small. A sync run uses one context for all its stages; without
/// this it would track every device, source record and installation at once, and every SaveChanges would walk all of
/// them.
/// </summary>
internal static class TrackerExtensions
{
    /// <summary>
    /// Stops tracking what is saved and no longer needed. Call right after SaveChanges, at a point where nothing holds
    /// on to the entities loaded so far.
    /// <para>
    /// Entities with unsaved changes always stay, so nothing is lost. So do the few small entities that objects living
    /// for the whole run keep references to and change later: the run itself, the pending list of the
    /// <c>ActionDispatcher</c>, settings, integrations and agent enrolments.
    /// </para>
    /// </summary>
    public static void ReleaseSaved(this TopFeedDbContext db)
    {
        // Entries() detects changes first, so an entity changed since the last save counts as changed here.
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.State != EntityState.Unchanged) continue;
            if (entry.Entity is SyncRunEntity or PendingChangeEntity or SettingEntity or IntegrationEntity or AgentEnrollmentEntity) continue;
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Tracks an entity that was loaded without tracking (a catalog kept in memory across saves), so that a change made
    /// after this call is saved. An entity that is already tracked, or was just added, is left as it is.
    /// </summary>
    public static T Tracked<T>(this TopFeedDbContext db, T entity) where T : class
    {
        if (db.Entry(entity).State == EntityState.Detached) db.Attach(entity);
        return entity;
    }
}
