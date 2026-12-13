using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// The number for {counter} in an Asset-ID pattern. A counter counts per form: "PC-{counter:5}" has one, and
/// "{manufacturer[2]|upper}-{counter:4}" one per manufacturer ("HP-0001", "DE-0001"). The next number is one above the
/// highest that TOPdesk has in that form (all templates, archived assets too) and the highest TopFeed ever gave, so a
/// number of a deleted asset is not given again. Should TOPdesk still refuse the Asset-ID (an asset created in the
/// meantime), the next number is tried. One instance serves one sync run or one action.
/// </summary>
public sealed class AssetIdNumbering(TopFeedDbContext db, ITopdeskClient? client, ILogger? log = null)
{
    public const string Setting = "asset_id_counters";
    private const int Tries = 5;
    private readonly Dictionary<string, long> _highest = new(StringComparer.OrdinalIgnoreCase);
    private bool _searchRefused;

    /// <summary>The Asset-ID the pattern gives next, without taking the number (for a proposal). Null as for <see cref="AssetIdPattern.Expand"/>.</summary>
    public async Task<string?> PeekAsync(string? pattern, Func<string, string?> value, int? maxLength, CancellationToken ct)
    {
        if (!AssetIdPattern.HasCounter(pattern)) return AssetIdPattern.Expand(pattern, value, null, maxLength);
        var form = AssetIdPattern.CounterForm(pattern, value);
        if (form is null) return null;
        var n = await NextAsync(form.Value, 0, ct);
        return AssetIdPattern.Expand(pattern, value, n, maxLength);
    }

    /// <summary>
    /// Creates the asset with the Asset-ID from the pattern: <paramref name="create"/> gets the name. With {counter} the
    /// number is taken once TOPdesk accepted it, and a refused Asset-ID is tried with the next number. Null when the
    /// pattern gives no Asset-ID for these values: the caller uses its default name.
    /// </summary>
    public async Task<string?> CreateAsync(string? pattern, Func<string, string?> value, int? maxLength, Func<string, Task<string>> create, CancellationToken ct)
    {
        if (!AssetIdPattern.HasCounter(pattern))
            return AssetIdPattern.Expand(pattern, value, null, maxLength) is { } plain ? await create(plain) : null;
        var form = AssetIdPattern.CounterForm(pattern, value);
        if (form is null) return null;
        long after = 0;
        for (var attempt = 1; ; attempt++)
        {
            var n = await NextAsync(form.Value, after, ct);
            var name = AssetIdPattern.Expand(pattern, value, n, maxLength)!;
            try
            {
                var id = await create(name);
                await TakeAsync(form.Value, n, ct);
                return id;
            }
            catch (TopdeskApiException ex) when (attempt < Tries && ex.FieldErrors().Any(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase)))
            {
                log?.LogWarning("TOPdesk refused the Asset-ID {Name} ({Message}); trying the next number.", name,
                    ex.FieldErrors().First(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase)).Message);
                after = n;
                _highest[Key(form.Value)] = Math.Max(_highest.GetValueOrDefault(Key(form.Value)), n);
            }
        }
    }

    /// <summary>True when TOPdesk refused the Asset-ID itself (taken, too long).</summary>
    public static bool NameRefused(TopdeskApiException ex) =>
        ex.FieldErrors().Any(e => string.Equals(e.Field, "name", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the name is one the pattern gives with {counter} for these values.</summary>
    public static bool OfForm(string? pattern, Func<string, string?> value, string name) =>
        AssetIdPattern.HasCounter(pattern) && AssetIdPattern.CounterForm(pattern, value) is { } form && form.Match.IsMatch(name);

    /// <summary>
    /// Takes the number of an Asset-ID that was created by another way (a name proposed earlier and confirmed on the
    /// Devices page), so it is not given again. Does nothing when the name is not of the pattern's form.
    /// </summary>
    public async Task TakeIfOfFormAsync(string? pattern, Func<string, string?> value, string name, CancellationToken ct)
    {
        if (!AssetIdPattern.HasCounter(pattern) || AssetIdPattern.CounterForm(pattern, value) is not { } form) return;
        var m = form.Match.Match(name);
        if (m.Success && long.TryParse(m.Groups[1].Value, out var n)) await TakeAsync(form, n, ct);
    }

    private static string Key((string Prefix, string Suffix, Regex Match) form) => $"{form.Prefix}#{form.Suffix}".ToLowerInvariant();

    private async Task<long> NextAsync((string Prefix, string Suffix, Regex Match) form, long after, CancellationToken ct)
    {
        var key = Key(form);
        if (!_highest.TryGetValue(key, out var top))
        {
            top = Highest(await NamesAsync(form, ct), form.Match);
            _highest[key] = top;
        }
        var given = (await StoredAsync(ct)).GetValueOrDefault(key);
        return Math.Max(Math.Max(top, given), after) + 1;
    }

    private static long Highest(IEnumerable<string> names, Regex match) =>
        names.Select(n => match.Match(n.Trim())).Where(m => m.Success && m.Groups[1].Value.Length <= 18)
            .Select(m => long.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();

    /// <summary>The Asset-IDs that may be of the form: from TOPdesk's search, and those TopFeed has read.</summary>
    private async Task<IEnumerable<string>> NamesAsync((string Prefix, string Suffix, Regex Match) form, CancellationToken ct)
    {
        var fragment = (form.Prefix.Trim().Length >= form.Suffix.Trim().Length ? form.Prefix : form.Suffix).Trim();
        var known = await db.Devices.AsNoTracking().Where(d => d.TopdeskName != null).Select(d => d.TopdeskName!).ToListAsync(ct);
        if (_searchRefused || client is null) return known;
        try { return known.Concat(await client.GetAssetNamesAsync(fragment, ct)); }
        catch (TopdeskApiException ex)
        {
            // Without the search only the assets TopFeed reads count; a name taken elsewhere is refused and skipped.
            _searchRefused = true;
            log?.LogWarning("TOPdesk did not answer the search for Asset-IDs ({Message}); the counter only knows the assets TopFeed reads.", ex.Message);
            return known;
        }
    }

    private async Task<Dictionary<string, long>> StoredAsync(CancellationToken ct)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == Setting).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return new Dictionary<string, long>(Json.TryRead<Dictionary<string, long>>(json) ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private async Task TakeAsync((string Prefix, string Suffix, Regex Match) form, long n, CancellationToken ct)
    {
        var key = Key(form);
        _highest[key] = Math.Max(_highest.GetValueOrDefault(key), n);
        // One statement: the highest number per form, also when two actions take a number at the same time.
        var entry = Json.Write(new Dictionary<string, long> { [key] = n });
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO settings (key, value_json, updated_at, updated_by) VALUES ({Setting}, {entry}::jsonb, {now}, 'asset-id counter')
            ON CONFLICT (key) DO UPDATE SET
              value_json = settings.value_json || jsonb_build_object({key}::text,
                GREATEST(COALESCE((settings.value_json ->> {key}::text)::bigint, 0), {n})),
              updated_at = {now}, updated_by = 'asset-id counter'
            """, ct);
    }
}
