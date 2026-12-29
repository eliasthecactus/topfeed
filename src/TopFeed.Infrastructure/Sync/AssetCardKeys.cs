using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// The card TopFeed shows inside TOPdesk (Web content widget of an asset template). Off by default: while it is off, no
/// page of TopFeed can be shown in a frame and no card key is written.
/// </summary>
public sealed partial record TopdeskCardConfig
{
    public bool Enabled { get; init; }

    /// <summary>The TOPdesk addresses that may show the card, as <c>https://host[:port]</c> (see <see cref="Origin"/>).</summary>
    public List<string> Origins { get; init; } = [];

    /// <summary>
    /// The card of a device also has its remote access and firewall. Off by default: the card opens without signing in, and
    /// this tells where a device can be attacked.
    /// </summary>
    public bool ShowRemoteAccess { get; init; }

    /// <summary>
    /// <see cref="Origins"/> as they may stand in a response header. Checked again here, not only where they are entered:
    /// a value from a restored or hand-edited database must not add anything to the header.
    /// </summary>
    public IReadOnlyList<string> AllowedOrigins(bool allowLocalHttp) =>
        Origins.Select(o => Origin(o, allowLocalHttp)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The address reduced to scheme, host and port, or null when it is none that can be allowed: only https, no wildcard,
    /// no user name. <paramref name="allowLocalHttp"/> (development) also takes http on this computer.
    /// </summary>
    public static string? Origin(string? address, bool allowLocalHttp = false)
    {
        var text = address?.Trim() ?? "";
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0) return null;
        var local = allowLocalHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !local) return null;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        if (!HostName().IsMatch(host)) return null;
        return $"{uri.Scheme}://{host.ToLowerInvariant()}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}";
    }

    [GeneratedRegex(@"^(?:[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?|\[[0-9A-Fa-f:.]+\])$")]
    private static partial Regex HostName();
}

/// <summary>The secret the card keys are made with, protected with Data Protection. It never leaves the server.</summary>
public sealed record AssetCardSecret
{
    public string? SecretProtected { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore]
    public bool Exists => !string.IsNullOrEmpty(SecretProtected);
}

/// <summary>
/// Makes and checks card keys with one secret: <c>assetId.signature</c>, the signature being the first 128 bits of an
/// HMAC-SHA256 over the asset ID. Whoever has a key sees the card of this one asset; no key can be worked out from
/// another one or from the ID of an asset.
/// </summary>
public sealed partial class AssetCardSigner(byte[] secret)
{
    private const string Context = "topfeed-asset-card-v1\n";
    private const int SignatureBytes = 16;
    /// <summary>16 bytes as base64url without padding.</summary>
    private const int SignatureLength = 22;
    /// <summary>TOPdesk's IDs are UUIDs (36 characters); anything much longer is no key.</summary>
    private const int MaxIdLength = 100;

    /// <summary>The key of an asset; null for an ID that could not stand in an address as it is.</summary>
    public string? KeyFor(string? assetId) =>
        assetId is { Length: > 0 and <= MaxIdLength } && AssetId().IsMatch(assetId) ? $"{assetId}.{Sign(assetId)}" : null;

    /// <summary>The asset a key belongs to; null when it is no key, or one made with another secret.</summary>
    public string? AssetIdOf(string? key)
    {
        if (key is null || key.Length is <= SignatureLength + 1 or > MaxIdLength + SignatureLength + 1) return null;
        var dot = key.Length - SignatureLength - 1;
        if (key[dot] != '.') return null;
        var id = key[..dot];
        if (!AssetId().IsMatch(id)) return null;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(id)), Encoding.UTF8.GetBytes(key[(dot + 1)..])) ? id : null;
    }

    private string Sign(string assetId) =>
        Convert.ToBase64String(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(Context + assetId)).AsSpan(0, SignatureBytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z")]
    private static partial Regex AssetId();
}

/// <summary>Assets that have a working card key, and all that get one.</summary>
public sealed record AssetCardProgress(int Hardware, int HardwareAll, int Software, int SoftwareAll);

/// <summary>
/// Keeps the secret of the card keys. Nothing is stored per asset: a key is checked by making it again. A new secret makes
/// all keys useless at once, and the next sync run writes the new ones.
/// </summary>
public sealed class AssetCardKeys(IDbContextFactory<TopFeedDbContext> dbFactory, SecretProtector protector, ILogger<AssetCardKeys>? log = null)
{
    /// <summary>Apart from <see cref="SettingKeys.TopdeskCard"/>, so that the secret is in no audit entry, not even protected.</summary>
    public const string SettingKey = "topdesk_card_secret";
    /// <summary>
    /// The name of the value on the Changes page and in the pending changes. Not a value of a device: with the space it can
    /// never be the key of a field someone adds.
    /// </summary>
    public const string FieldKey = "card key";
    private const int SecretBytes = 32;

    /// <summary>The signer with the stored secret; null when there is none yet or it cannot be read.</summary>
    public async Task<AssetCardSigner?> CurrentAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct);
        return Read(json);
    }

    /// <summary>When the current secret was made; null when there is none.</summary>
    public async Task<DateTimeOffset?> CreatedAtAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return Json.TryRead<AssetCardSecret>(await db.Settings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(ct))?.CreatedAt;
    }

    /// <summary>The signer; its secret is made on first use, and again when the stored one cannot be read any more.</summary>
    public async Task<AssetCardSigner> EnsureAsync(string user, CancellationToken ct = default) =>
        await CurrentAsync(ct) ?? await StoreAsync(user, replace: false, ct);

    /// <summary>A new secret: every key written so far stops working, and the next sync run writes the new ones.</summary>
    public Task<AssetCardSigner> ReplaceAsync(string user, CancellationToken ct = default) => StoreAsync(user, replace: true, ct);

    /// <summary>How many assets have the key that works now, of those TopFeed writes one to. A field that is not mapped counts none.</summary>
    public async Task<AssetCardProgress> ProgressAsync(TopdeskMappingConfig mapping, CancellationToken ct = default)
    {
        var signer = await CurrentAsync(ct);
        string hardwareField = mapping.CardKeyFieldId.Trim(), softwareField = mapping.SoftwareCardKeyFieldId.Trim();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var hardware = hardwareField.Length == 0 ? [] : await db.Devices.AsNoTracking()
            .Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && !d.IgnoreDynamicSync)
            .Select(d => new { d.TopdeskAssetId, Key = TopFeedDbContext.JsonText(d.TopdeskFieldsJson, hardwareField) }).ToListAsync(ct);
        var software = softwareField.Length == 0 ? [] : await db.SoftwareVersions.AsNoTracking()
            .Where(v => v.TopdeskAssetId != null && v.Status != "archived" && !db.SoftwareProducts.Any(p => p.Id == v.ProductId && p.Excluded))
            .Select(v => new { TopdeskAssetId = v.TopdeskAssetId!, Key = db.PushedState.Where(p => p.TopdeskAssetId == v.TopdeskAssetId && p.FieldId == softwareField).Select(p => p.Value).FirstOrDefault() })
            .ToListAsync(ct);
        return new AssetCardProgress(
            hardware.Count(d => signer?.KeyFor(d.TopdeskAssetId) is { } key && key == d.Key?.Trim()), hardware.Count,
            software.Count(v => signer?.KeyFor(v.TopdeskAssetId) is { } key && key == v.Key), software.Count);
    }

    private async Task<AssetCardSigner> StoreAsync(string user, bool replace, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        // The row is made first and then locked, so two callers at the same time end with the same secret.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO settings (key, value_json, updated_at, updated_by) VALUES ({SettingKey}, '{{}}'::jsonb, {now}, {user}) ON CONFLICT (key) DO NOTHING", ct);
        var entity = await db.Settings.FromSql($"SELECT * FROM settings WHERE key = {SettingKey} FOR UPDATE").SingleAsync(ct);
        var existed = Json.TryRead<AssetCardSecret>(entity.ValueJson)?.Exists == true;
        if (!replace && Read(entity.ValueJson) is { } other) return other;

        var secret = RandomNumberGenerator.GetBytes(SecretBytes);
        entity.ValueJson = Json.Write(new AssetCardSecret { SecretProtected = protector.Protect(Convert.ToBase64String(secret)), CreatedAt = now });
        entity.UpdatedAt = now;
        entity.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity
        {
            At = now, User = user, Area = "settings", Key = "topdesk_card",
            NewValue = !existed ? "card keys created" : replace ? "new card keys; the old ones no longer work" : "the stored secret could not be read; new card keys",
        });
        await db.SaveChangesAsync(ct);
        await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "new card keys"), ct);
        await tx.CommitAsync(ct);
        return new AssetCardSigner(secret);
    }

    private AssetCardSigner? Read(string? json)
    {
        if (Json.TryRead<AssetCardSecret>(json) is not { Exists: true } stored) return null;
        try { return new AssetCardSigner(Convert.FromBase64String(protector.Unprotect(stored.SecretProtected)!)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentNullException)
        {
            log?.LogError(ex, "The secret of the TOPdesk card keys cannot be read (Data Protection keys changed?)");
            return null;
        }
    }
}
