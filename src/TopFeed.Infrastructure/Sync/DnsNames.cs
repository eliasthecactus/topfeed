using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Classification;
using TopFeed.Core.Dns;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Sources.ActiveDirectory;
using TopFeed.Sources.Common;

namespace TopFeed.Infrastructure.Sync;

/// <param name="Names">Names in DNS that lead to a device.</param>
/// <param name="Changed">Devices whose names are others than before.</param>
public sealed record DnsNamesResult(int Names, int Devices, int Changed);

/// <summary>
/// Keeps the DNS zones the integrations read, and gives each device the names that lead to it. That is done in every run and
/// over all zones at once: addresses move without a change in DNS, and a CNAME can lead into a zone of another integration.
/// </summary>
public static class DnsNames
{
    /// <summary>The integrations that read DNS names.</summary>
    public static IReadOnlyList<string> ReadBy(IEnumerable<IntegrationConfig> configs) =>
        configs.Where(c => c.Type == IntegrationType.ActiveDirectory && c.Flag(ActiveDirectoryAdapter.ReadDns, false)).Select(c => c.Id).Order(StringComparer.Ordinal).ToList();

    /// <summary>Takes over what an integration read. A zone that is missing is only forgotten when all could be read.</summary>
    public static async Task StoreAsync(TopFeedDbContext db, string integrationId, DnsReading read, DateTimeOffset now, CancellationToken ct)
    {
        var stored = await db.DnsZones.Where(z => z.IntegrationId == integrationId).ToDictionaryAsync(z => z.Zone, ct);
        foreach (var zone in read.Zones)
        {
            if (!stored.Remove(zone.Name, out var e)) db.DnsZones.Add(e = new DnsZoneEntity { IntegrationId = integrationId, Zone = zone.Name });
            // The first reading of a zone is no news: its names were there before.
            else e.NewsJson = DnsNews.After(Json.TryRead<DnsNews>(e.NewsJson), Json.TryRead<List<DnsEntry>>(e.EntriesJson) ?? [], zone.Entries, read.IsComplete, now) is { } news ? Json.Write(news) : null;
            e.EntriesJson = Json.Write(zone.Entries);
            e.ReadAt = now;
        }
        if (read.IsComplete) db.DnsZones.RemoveRange(stored.Values);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Finds the device for each name, and marks those with other names than before to be merged.</summary>
    /// <param name="readBy">The integrations that read DNS names. Zones of others (switched off, deleted) are forgotten.</param>
    public static async Task<DnsNamesResult> AssignAsync(TopFeedDbContext db, IReadOnlyList<string> readBy, IReadOnlyList<string> ignoredRanges, CancellationToken ct)
    {
        await db.DnsZones.Where(z => !readBy.Contains(z.IntegrationId)).ExecuteDeleteAsync(ct);
        var zones = (await db.DnsZones.AsNoTracking().OrderBy(z => z.IntegrationId).ThenBy(z => z.Zone).ToListAsync(ct))
            .Select(z => new SourceZone(z.IntegrationId, new DnsZone(z.Zone, Json.TryRead<List<DnsEntry>>(z.EntriesJson) ?? []))).ToList();
        var names = zones.Count == 0 ? [] : DnsAssignment.Assign(zones, await MachinesAsync(db, ignoredRanges, ct));
        var before = (await db.Devices.AsNoTracking().Where(d => d.DnsNamesJson != null).Select(d => new { d.Id, d.DnsNamesJson }).ToListAsync(ct))
            .ToDictionary(d => d.Id, d => Json.TryRead<List<DeviceDnsName>>(d.DnsNamesJson) ?? []);
        var changed = names.Keys.Union(before.Keys).Where(id => !(names.GetValueOrDefault(id) ?? []).SequenceEqual(before.GetValueOrDefault(id) ?? [])).Order().ToList();
        foreach (var ids in changed.Chunk(250))
        {
            foreach (var d in await db.Devices.Where(d => ids.Contains(d.Id)).ToListAsync(ct))
            {
                d.DnsNamesJson = names.TryGetValue(d.Id, out var own) ? Json.Write(own) : null;
                d.Dirty = true;
                d.DirtyReason = "DNS names changed";
            }
            await db.SaveChangesAsync(ct);
            db.ReleaseSaved();
        }
        return new(names.Values.Sum(n => n.Count), names.Count, changed.Count);
    }

    private sealed record MachineRow(Guid Id, bool IsAsset, string? DeviceType, DateTimeOffset? LastSeenAt, string Json);

    private sealed class Machine
    {
        public bool IsAsset, Steady;
        public string? Hostname;
        public readonly HashSet<string> FullNames = new(StringComparer.Ordinal), Domains = new(StringComparer.Ordinal), Fixed = new(StringComparer.Ordinal);
        public readonly List<(string Address, DateTimeOffset At)> Seen = [];
    }

    /// <summary>
    /// Everything the sources report, by machine: assets, and machines that are not in TOPdesk, because those have addresses too.
    /// An archived asset is none any more, and its old address can long belong to its successor.
    /// </summary>
    private static async Task<List<DnsMachine>> MachinesAsync(TopFeedDbContext db, IReadOnlyList<string> ignoredRanges, CancellationToken ct)
    {
        var machines = new Dictionary<Guid, Machine>();
        // One after the other, and without the long lists that are not needed here: the records of a fleet do not have to fit into memory.
        await foreach (var row in db.Database.SqlQuery<MachineRow>($"""
            select coalesce(r.device_id, r.cluster_id, r.id) as id, r.device_id is not null as is_asset, d.device_type, r.last_seen_at, (r.normalized_json - 'access' - 'drives')::text as json
            from source_records r left join devices d on d.id = r.device_id
            where not r.is_deleted and r.superseded_by is null and (d.id is null or d.topdesk_read_at is not null and not d.topdesk_archived)
            order by r.id
            """).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (Json.TryRead<SourceRecord>(row.Json) is not { } r) continue;
            if (!machines.TryGetValue(row.Id, out var m)) machines[row.Id] = m = new Machine { IsAsset = row.IsAsset };
            m.Steady |= IsSteady(row.DeviceType) || IsSteady(DeviceClassifier.Classify(r).Type.ToString()) || r.Source is SourceKind.VCenter or SourceKind.Azure
                || string.Equals(r.Field(FieldKeys.IsVirtual), "true", StringComparison.OrdinalIgnoreCase);
            var raw = (r.Ids.Hostname ?? r.Field(FieldKeys.Hostname))?.Trim().TrimEnd('.').ToLowerInvariant();
            if (HostnameNormalizer.Normalize(raw) is { } hostname)
            {
                m.Hostname ??= hostname;
                // "srv01.localdomain" is what Linux says as long as nobody gave it a domain.
                if (raw!.Length > hostname.Length && !raw.EndsWith(".localdomain", StringComparison.Ordinal)) m.FullNames.Add(raw);
            }
            // Some sources say "CORP" here, which is no part of a name in DNS.
            if (r.Field(FieldKeys.Domain)?.Trim().Trim('.').ToLowerInvariant() is { } domain && domain.Contains('.')) m.Domains.Add(domain);
            foreach (var a in r.Adapters.Where(a => a.Dhcp == false)) m.Fixed.UnionWith((a.IpAddresses ?? []).Select(DnsAddress.Normalize).OfType<string>());
            var at = r.LastSeen ?? row.LastSeenAt ?? DateTimeOffset.MinValue;
            m.Seen.AddRange(r.Adapters.SelectMany(a => a.IpAddresses ?? []).Append(r.Field(FieldKeys.IpAddress)).Concat(r.Field(FieldKeys.PrivateIpAddresses)?.Split(',') ?? [])
                .Select(DnsAddress.Normalize).OfType<string>().Distinct().Where(a => !DnsAddress.IsIn(a, ignoredRanges)).Select(a => (a, at)));
        }
        return machines.Select(x =>
        {
            var m = x.Value;
            // What one source saw long before another one is no address of today.
            var newest = m.Seen.Count == 0 ? default : m.Seen.Max(s => s.At);
            return new DnsMachine(x.Key, m.IsAsset, m.Hostname, m.Hostname is null ? [] : [.. m.FullNames.Union(m.Domains.Select(d => $"{m.Hostname}.{d}"))],
                [.. m.Seen.Where(s => newest - s.At <= DnsAssignment.Outdated).GroupBy(s => s.Address).Select(g => new SeenAddress(g.Key, g.Max(s => s.At), m.Steady || m.Fixed.Contains(g.Key)))]);
        }).ToList();
    }

    /// <summary>It stays where it is and keeps its address, unlike a computer or a phone somebody carries around.</summary>
    private static bool IsSteady(string? type) => type is not (null or nameof(DeviceType.Computer) or nameof(DeviceType.Phone) or nameof(DeviceType.Tablet));
}
