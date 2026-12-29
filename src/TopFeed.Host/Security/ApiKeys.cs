using System.Security.Cryptography;
using System.Text;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Host.Security;

/// <summary>
/// API keys. Scope "ingest": enrollment key, a push agent that presents it at enrolment is approved without an admin
/// (mass rollout via Intune/GPO). Scope "monitoring": details of /api/v1/health.
/// Scope "reporting": the read-only feed for Excel and Power BI. Scope "assistant": read-only access for AI assistants. Format: tf_&lt;prefix&gt;_&lt;secret&gt;.
/// Only a SHA-256 hash is stored. Agents send inventory with their own per-device credential, never with these keys.
/// </summary>
public sealed class ApiKeyService(IDbContextFactory<TopFeedDbContext> dbFactory)
{
    /// <summary>Purpose of the keys that open the feed for Excel and Power BI, and nothing else.</summary>
    public const string Reporting = "reporting";
    /// <summary>Purpose of the keys for AI assistants (MCP), and nothing else.</summary>
    public const string Assistant = "assistant";

    public async Task<string> CreateAsync(string name, string scope, CancellationToken ct = default)
    {
        var prefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var key = $"tf_{prefix}_{secret}";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.ApiKeys.Add(new ApiKeyEntity { Id = Guid.CreateVersion7(), Name = name, Scope = scope, Prefix = prefix, KeyHash = Hash(key), CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return key;
    }

    public async Task<bool> ValidateAsync(string? presented, string scope, CancellationToken ct = default) =>
        await FindAsync(presented, scope, ct) is not null;

    /// <summary>Name of the matching active key, or null.</summary>
    public async Task<string?> FindAsync(string? presented, string scope, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(presented) || !presented.StartsWith("tf_", StringComparison.Ordinal)) return null;
        var parts = presented.Split('_', 3);
        if (parts.Length != 3) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidates = await db.ApiKeys.Where(k => k.Prefix == parts[1] && !k.Revoked && k.Scope == scope).ToListAsync(ct);
        var hash = Encoding.ASCII.GetBytes(Hash(presented));
        var match = candidates.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(k.KeyHash), hash));
        if (match is null) return null;
        if (match.LastUsedAt is null || DateTimeOffset.UtcNow - match.LastUsedAt > TimeSpan.FromMinutes(5))
        {
            match.LastUsedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return match.Name;
    }

    public async Task RevokeAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.ApiKeys.Where(k => k.Id == id).ExecuteUpdateAsync(s => s.SetProperty(k => k.Revoked, true), ct);
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
