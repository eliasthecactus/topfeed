using TopFeed.Core.Software;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Finds the software asset TOPdesk already has for a product and version, so TopFeed uses it instead of creating a second
/// one: after a reset, with a new database, or when someone made the asset by hand. Compared are the product, version and
/// publisher fields, without regard to case and with the length TopFeed writes. An asset with the same spelling of the
/// publisher comes first, then one whose publisher the rules take for the same ("TE-SYSTEMS GmbH" and "TE-SYSTEMS"). A
/// publisher that is missing on one side does not speak against the asset; a different one does.
/// </summary>
internal sealed class SoftwareAssetFinder(TopdeskMappingConfig mapping, SoftwareRules rules)
{
    /// <param name="PublisherKey">The publisher as the rules compare it.</param>
    internal sealed record Asset(string Id, string Name, string? Publisher, string PublisherKey, bool Archived);

    private readonly Dictionary<(string Product, string Version), List<Asset>> _assets = [];
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _product = mapping.SoftwareProductFieldId.Trim(), _version = mapping.SoftwareVersionFieldId.Trim(), _publisher = mapping.SoftwarePublisherFieldId.Trim();

    private static string Key(string? value, int max) => (SoftwarePublisher.Sanitize(value, max) ?? "").Trim().ToUpperInvariant();

    public void Add(TopdeskAsset a)
    {
        // Without a product and a version field nothing says what an asset is.
        if (_product.Length == 0 || _version.Length == 0) return;
        var product = Key(Value(a, _product), 200);
        if (product.Length == 0) return;
        var key = (product, Key(Value(a, _version), 100));
        if (!_assets.TryGetValue(key, out var list)) _assets[key] = list = [];
        var publisher = _publisher.Length == 0 ? null : Value(a, _publisher);
        list.Add(new Asset(a.Id, a.Name, publisher is null ? null : Key(publisher, 200), RuleKey(publisher), a.Archived));
    }

    private string RuleKey(string? publisher) => SoftwareNormalizer.PublisherKey(SoftwareNormalizer.CanonicalPublisher(publisher, rules));

    /// <summary>The asset belongs to a version: it is not offered to another one.</summary>
    public void Take(string assetId) => _taken.Add(assetId);

    /// <summary>The assets that fit; more than one when TOPdesk has the same software several times. Archived ones only count when there is no other.</summary>
    public IReadOnlyList<Asset> Find(string product, string version, string? publisher)
    {
        if (!_assets.TryGetValue((Key(product, 200), Key(version, 100)), out var all)) return [];
        var free = all.Where(a => !_taken.Contains(a.Id)).ToList();
        var wanted = Key(publisher, 200);
        var fits = free.Where(a => (a.Publisher ?? "") == wanted).ToList();
        if (fits.Count == 0 && RuleKey(publisher) is { Length: > 0 } same) fits = free.Where(a => a.PublisherKey == same).ToList();
        if (fits.Count == 0) fits = free.Where(a => wanted.Length == 0 || string.IsNullOrEmpty(a.Publisher)).ToList();
        var active = fits.Where(a => !a.Archived).ToList();
        return active.Count > 0 ? active : fits;
    }

    /// <summary>A dropdown holds the ID of its option: the name counts.</summary>
    private static string? Value(TopdeskAsset a, string field) =>
        a.Options.TryGetValue(field, out var option) ? option.Name : a.Fields.GetValueOrDefault(field);
}
