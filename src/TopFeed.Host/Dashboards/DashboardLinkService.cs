using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Host.Dashboards;

/// <summary>What an admin chooses for a link.</summary>
/// <param name="Seconds">How long each dashboard stays when there are several.</param>
public sealed record DashboardLinkOptions(string Name, IReadOnlyList<Guid> DashboardIds, int Seconds, bool Dark, DateTimeOffset? ExpiresAt);

/// <summary>
/// Links that open dashboards without signing in. The token in the address is all that is needed, so it is random, only
/// its hash is stored, and a link can be taken back at any time. Format: tfd_&lt;prefix&gt;_&lt;secret&gt;.
/// </summary>
public sealed class DashboardLinkService(IDbContextFactory<TopFeedDbContext> dbFactory)
{
    public const int MinSeconds = 10, MaxSeconds = 3600, DefaultSeconds = 30;
    private const string Start = "tfd_";

    public async Task<List<DashboardLinkEntity>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.DashboardLinks.AsNoTracking().OrderByDescending(l => l.CreatedAt).ToListAsync(ct);
    }

    /// <summary>Creates the link and returns its token, which cannot be read again.</summary>
    public async Task<string> CreateAsync(DashboardLinkOptions options, string user, CancellationToken ct = default)
    {
        Check(options);
        var prefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var token = $"{Start}{prefix}_{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var link = new DashboardLinkEntity { Id = Guid.CreateVersion7(), Prefix = prefix, TokenHash = Hash(token), CreatedAt = DateTimeOffset.UtcNow, CreatedBy = user };
        Apply(link, options);
        db.DashboardLinks.Add(link);
        Audit(db, link.Name, null, $"created (prefix {prefix}, {await TextAsync(db, link, ct)})", user);
        await db.SaveChangesAsync(ct);
        return token;
    }

    /// <summary>The token stays, so a screen that shows the link follows the change by itself.</summary>
    public async Task ChangeAsync(Guid id, DashboardLinkOptions options, string user, CancellationToken ct = default)
    {
        Check(options);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var link = await db.DashboardLinks.FindAsync([id], ct) ?? throw new InvalidOperationException("This link was revoked in the meantime.");
        var before = await TextAsync(db, link, ct);
        Apply(link, options);
        Audit(db, link.Name, before, $"changed (prefix {link.Prefix}, {await TextAsync(db, link, ct)})", user);
        await db.SaveChangesAsync(ct);
    }

    public async Task RevokeAsync(Guid id, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.DashboardLinks.FindAsync([id], ct) is not { } link) return;
        db.DashboardLinks.Remove(link);
        Audit(db, link.Name, "active", $"revoked (prefix {link.Prefix})", user);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The link of a token, or null: unknown, revoked and expired ones are not told apart.</summary>
    public async Task<DashboardLinkEntity?> FindAsync(string? token, CancellationToken ct = default)
    {
        if (token is null || !token.StartsWith(Start, StringComparison.Ordinal) || token.Split('_', 3) is not [_, var prefix, _]) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var hash = Encoding.ASCII.GetBytes(Hash(token));
        var link = (await db.DashboardLinks.Where(l => l.Prefix == prefix).ToListAsync(ct))
            .FirstOrDefault(l => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(l.TokenHash), hash));
        var now = DateTimeOffset.UtcNow;
        if (link is null || link.ExpiresAt <= now) return null;
        if (link.LastUsedAt is null || now - link.LastUsedAt > TimeSpan.FromMinutes(5))
            // Not through the entity: a link revoked at this moment must not come back or fail.
            await db.DashboardLinks.Where(l => l.Id == link.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.LastUsedAt, now), ct);
        return link;
    }

    private static void Check(DashboardLinkOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.Name)) throw new InvalidOperationException("Give the link a name.");
        if (o.DashboardIds.Count == 0) throw new InvalidOperationException("Choose at least one dashboard.");
        if (o.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidOperationException("The expiry date is in the past.");
    }

    private static void Apply(DashboardLinkEntity link, DashboardLinkOptions o)
    {
        link.Name = o.Name.Trim();
        link.DashboardIds = o.DashboardIds.Distinct().ToList();
        link.Seconds = Math.Clamp(o.Seconds, MinSeconds, MaxSeconds);
        link.Dark = o.Dark;
        link.ExpiresAt = o.ExpiresAt?.ToUniversalTime();
    }

    private static async Task<string> TextAsync(TopFeedDbContext db, DashboardLinkEntity link, CancellationToken ct)
    {
        var names = await db.Dashboards.AsNoTracking().Where(d => link.DashboardIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
        return $"{string.Join(", ", link.DashboardIds.Select(id => names.GetValueOrDefault(id, "deleted dashboard")))}; {(link.ExpiresAt is { } at ? $"until {at.ToLocalTime():yyyy-MM-dd}" : "no expiry date")}";
    }

    private static void Audit(TopFeedDbContext db, string name, string? before, string after, string user) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = "dashboard_link", Key = name, OldValue = before, NewValue = after });

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
