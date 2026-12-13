using Microsoft.EntityFrameworkCore;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Host.Components.Shared;

/// <summary>
/// The names of TOPdesk dropdown options, for display. TOPdesk stores and returns a dropdown value as the ID of its option;
/// the sync keeps the names it sees (TopdeskOptions). Read at most once a minute.
/// </summary>
public sealed class OptionNames(IDbContextFactory<TopFeedDbContext> dbFactory)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
    private volatile Lookup? _current;

    public async Task<Lookup> GetAsync(CancellationToken ct = default)
    {
        if (_current is { } c && DateTimeOffset.UtcNow - c.LoadedAt < MaxAge) return c;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TopdeskOptions.AsNoTracking().Select(o => new { o.FieldId, o.OptionId, o.Name }).ToListAsync(ct);
        var map = new Dictionary<(string, string), string>(new KeyComparer());
        foreach (var r in rows) map.TryAdd((r.FieldId, r.OptionId), r.Name);
        return _current = new Lookup(map, DateTimeOffset.UtcNow);
    }

    public sealed class Lookup(IReadOnlyDictionary<(string, string), string> map, DateTimeOffset loadedAt)
    {
        public static readonly Lookup Empty = new(new Dictionary<(string, string), string>(), DateTimeOffset.MinValue);
        public DateTimeOffset LoadedAt { get; } = loadedAt;

        /// <summary>The option's name when <paramref name="value"/> is the ID of an option of the field, else the value.</summary>
        public string? Text(string? fieldId, string? value) =>
            fieldId is null || string.IsNullOrWhiteSpace(value) ? value
            : map.TryGetValue((fieldId.Trim(), value.Trim()), out var name) ? name : value;

        /// <summary>Whether <paramref name="value"/> is the ID of a known option of the field.</summary>
        public bool IsOption(string? fieldId, string? value) =>
            fieldId is not null && !string.IsNullOrWhiteSpace(value) && map.ContainsKey((fieldId.Trim(), value.Trim()));
    }

    private sealed class KeyComparer : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) a, (string, string) b) =>
            string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string, string) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item1), StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item2));
    }
}
