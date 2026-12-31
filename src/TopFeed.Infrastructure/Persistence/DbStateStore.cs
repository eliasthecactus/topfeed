using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TopFeed.Infrastructure.Persistence;

/// <summary>The settings table as <see cref="IStateStore"/>.</summary>
public sealed class DbStateStore(IDbContextFactory<TopFeedDbContext> dbFactory) : IStateStore
{
    public async Task<string?> ReadAsync(string key, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await Value(db, key).FirstOrDefaultAsync(ct);
    }

    public string? Read(string key)
    {
        using var db = dbFactory.CreateDbContext();
        return Value(db, key).FirstOrDefault();
    }

    private static IQueryable<string> Value(TopFeedDbContext db, string key) => db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.ValueJson);

    public async Task ChangeAsync(string key, Func<string?, StateChange?> change, CancellationToken ct = default)
    {
        for (var again = false; ; again = true)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Row lock: two administrators, or two instances, must not overwrite each other's change.
            var row = await db.Settings.FromSql($"SELECT * FROM settings WHERE key = {key} FOR UPDATE").SingleOrDefaultAsync(ct);
            if (change(row?.ValueJson) is not { } next) return;
            var now = DateTimeOffset.UtcNow;
            var isNew = row is null;
            if (next.Value is null)
            {
                if (row is not null) db.Settings.Remove(row);
            }
            else
            {
                if (row is null) db.Settings.Add(row = new SettingEntity { Key = key });
                row.ValueJson = next.Value;
                if (next.By is not null || isNew)
                {
                    row.UpdatedAt = now;
                    row.UpdatedBy = next.By;
                }
            }
            foreach (var note in next.Notes) db.ConfigAudit.Add(Entry(note, now));
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return;
            }
            // There was no row to lock, and somebody else created it in the meantime.
            catch (DbUpdateException ex) when (isNew && !again && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { }
        }
    }

    public async Task AuditAsync(AuditNote note, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.ConfigAudit.Add(Entry(note, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    private static ConfigAuditEntity Entry(AuditNote note, DateTimeOffset at) =>
        new() { At = at, User = note.User, Area = note.Area, Key = note.Key, OldValue = note.OldValue, NewValue = note.NewValue };
}
