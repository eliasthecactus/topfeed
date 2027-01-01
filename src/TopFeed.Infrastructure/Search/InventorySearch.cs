using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Search;

/// <summary>Which value of something a word was found in. The names are used in the SQL below.</summary>
public enum FoundIn { Name, AssetId, Hostname, Serial, VmName, PrimaryUser, LastUser, Ip, Mac, Dns, Field, Product, Publisher, Version, Title }

/// <summary>A value that a word of the search was found in.</summary>
public sealed record SearchMatch(FoundIn In, string Value);

/// <summary>The best hits, and how many there are altogether.</summary>
public sealed record SearchHits<T>(IReadOnlyList<T> Items, int Total)
{
    public static readonly SearchHits<T> None = new([], 0);
}

/// <summary>An asset in TOPdesk.</summary>
public sealed record DeviceHit(Guid Id, string Name, string? TemplateKey, string DeviceType, bool Archived, string Activity, DateTimeOffset? LastSeenAt, IReadOnlyList<SearchMatch> Matches);

/// <summary>A machine that a source reports and that has no asset in TOPdesk.</summary>
/// <param name="ClusterId">The machine on the "Not in TOPdesk" list; null for a record that is out of scope.</param>
/// <param name="RecordId">The record that is out of scope; null otherwise.</param>
public sealed record MachineHit(Guid? ClusterId, Guid? RecordId, string? Name, string Sources, DateTimeOffset? LastSeenAt, IReadOnlyList<SearchMatch> Matches);

/// <param name="Version">The version, when one was searched for that exists exactly like that.</param>
/// <param name="Devices">TOPdesk assets with the product.</param>
/// <param name="Tracked">TopFeed keeps the product in TOPdesk.</param>
public sealed record SoftwareHit(Guid Id, string Product, string? Publisher, string? Version, int Devices, bool Tracked);

public sealed record AlertHit(Guid Id, string Type, string Title, string Status, Guid? DeviceId, DateTimeOffset LastRaisedAt);

/// <summary>
/// The search over the inventory: the search box, the Devices page and AI assistants use this one, so all find the same.
/// It reads the database directly and is as fresh as the last sync run. Every word must be found, each in any value; hits where
/// a value is the word come first, then those that start with it.
/// </summary>
public static class InventorySearch
{
    /// <summary>What a device or machine is found by.</summary>
    public static IReadOnlyList<FoundIn> DeviceValues { get; } =
        [FoundIn.Name, FoundIn.AssetId, FoundIn.Hostname, FoundIn.Serial, FoundIn.VmName, FoundIn.PrimaryUser, FoundIn.LastUser, FoundIn.Ip, FoundIn.Mac, FoundIn.Dns];

    /// <summary>
    /// Also every other field: all the asset has in TOPdesk, and all its sources report. To pick one asset by whatever is known
    /// about it. The other searches leave these out, because a word like "Windows" or "HP" would find half the inventory.
    /// </summary>
    public static IReadOnlyList<FoundIn> EveryField { get; } = [.. DeviceValues, FoundIn.Field];

    /// <summary>The merged values behind <see cref="FoundIn"/>, for those a TOPdesk field can be mapped to.</summary>
    public static IReadOnlyDictionary<string, FoundIn> ByFieldKey { get; } = new Dictionary<string, FoundIn>
    {
        [FieldKeys.Hostname] = FoundIn.Hostname, [FieldKeys.Serial] = FoundIn.Serial, [FieldKeys.VmName] = FoundIn.VmName,
        [FieldKeys.PrimaryUser] = FoundIn.PrimaryUser, [FieldKeys.LastLoggedOnUser] = FoundIn.LastUser,
        [FieldKeys.IpAddress] = FoundIn.Ip, [FieldKeys.PrivateIpAddresses] = FoundIn.Ip, [FieldKeys.DnsNames] = FoundIn.Dns, [FieldKeys.DnsAliases] = FoundIn.Dns,
    };

    // Parameters: {0} words, {1} can be an IP address, {2} digits of a MAC address or "", {3} values to look in, {4} one of the
    // words is an address, {5} and {6} TOPdesk fields and what they hold, {7} limit, {8} TOPdesk fields nobody may find.
    private const string Words = """
        word as (
          select n, lower(text) as text, is_ip, nullif(mac, '') as mac
          from unnest({0}::text[], {1}::boolean[], {2}::text[]) with ordinality as w(text, is_ip, mac, n)
        )
        """;

    // The addresses are in the large JSON of each record, which is only opened when a word can be an address.
    private const string RecordAddresses = """
        cross join lateral (
          select 'Mac' as kind, a ->> 'mac' as value from jsonb_path_query(r.normalized_json, '$.adapters[*]') as a
          union all select 'Ip', split_part(ip #>> array[]::text[], '/', 1) from jsonb_path_query(r.normalized_json, '$.adapters[*].ipAddresses[*]') as ip
        ) as v
        """;

    // What has to hold for a word to be found in a value, and how good the hit is.
    private const string Matching = """
        hit as (
          select t.id, w.n, t.kind, t.value,
            case when t.kind = 'Mac' then case when m.digits = w.mac then 100 when starts_with(m.digits, w.mac) then 60 else 30 end
                 when lower(t.value) = w.text then 100
                 when starts_with(lower(t.value), w.text) then 60
                 when substr(lower(t.value), strpos(lower(t.value), w.text) - 1, 1) !~ '[[:alnum:]]' then 40
                 else 20 end
            + case t.kind when 'Name' then 9 when 'Product' then 9 when 'AssetId' then 8 when 'Hostname' then 7 when 'Serial' then 6 when 'VmName' then 5 when 'LastUser' then 3
                when 'Field' then -55 else 4 end as score   -- any field: after what names the device, unless the value is the word
          from found_in t
          cross join lateral (select case when t.kind = 'Mac' then regexp_replace(lower(t.value), '[^0-9a-f]', '', 'g') end as digits) m
          join word w on case t.kind
            when 'Mac' then w.mac is not null and strpos(m.digits, w.mac) > 0
            when 'Ip' then w.is_ip and starts_with(lower(t.value), w.text)
            when 'Version' then starts_with(lower(t.value), w.text)
            else strpos(lower(t.value), w.text) > 0 end
          where t.kind = any({3}::text[]) and t.value <> ''
        ),
        best as (select distinct on (id, n) id, n, kind, value, score from hit order by id, n, score desc, value collate "C"),
        found as (
          select id, sum(score)::int as score, array_agg(kind order by n) as kinds, array_agg(value order by n) as found_values, array_agg(score order by n) as scores
          from best group by id having count(*) = (select count(*) from word)
        )
        """;

    private const string FoundDevices = $"""
        with {Words},
        found_in as (
          select d.id, v.kind, v.value from devices d
          cross join lateral jsonb_to_record(d.merged_json) as m(hostname jsonb, serial_number jsonb, vm_name jsonb, primary_user jsonb, last_logged_on_user jsonb, ip_address jsonb, private_ip_addresses jsonb)
          cross join lateral (
            values ('Name', d.topdesk_name), ('AssetId', d.topdesk_asset_id), ('Serial', d.topdesk_serial), ('Hostname', m.hostname ->> 'value'), ('Serial', m.serial_number ->> 'value'),
              ('VmName', m.vm_name ->> 'value'), ('PrimaryUser', m.primary_user ->> 'value'), ('LastUser', m.last_logged_on_user ->> 'value')
            union all select 'Ip', ip from regexp_split_to_table(concat_ws(',', m.ip_address ->> 'value', m.private_ip_addresses ->> 'value'), '[,;\s]+') as ip
          ) as v(kind, value)
          where d.topdesk_read_at is not null
          union all
          select d.id, f.kind, e.value from devices d
          cross join lateral jsonb_each_text(d.topdesk_fields_json) as e(field, value)
          join unnest({"{5}"}::text[], {"{6}"}::text[]) as f(field, kind) on f.field = e.field
          where d.topdesk_read_at is not null
          union all
          select d.id, 'Dns', n ->> 'name' from devices d cross join lateral jsonb_array_elements(d.dns_names_json) as n
          where d.topdesk_read_at is not null
          union all
          select d.id, 'Field', coalesce(o.name, e.value) from devices d cross join lateral jsonb_each_text(d.topdesk_fields_json) as e(field, value)
          left join topdesk_options o on o.field_id = e.field and o.option_id = e.value
          where 'Field' = any({"{3}"}::text[]) and d.topdesk_read_at is not null and lower(e.field) <> all({"{8}"}::text[])
          union all
          select d.id, 'Field', e.field ->> 'value' from devices d cross join lateral jsonb_each(d.merged_json) as e(key, field)
          where 'Field' = any({"{3}"}::text[]) and d.topdesk_read_at is not null
          union all
          select r.device_id, v.kind, v.value from source_records r cross join lateral (values ('Hostname', r.hostname), ('Serial', r.serial)) as v(kind, value)
          where r.device_id is not null and not r.is_deleted and r.superseded_by is null
          union all
          select r.device_id, v.kind, v.value from source_records r {RecordAddresses}
          where {"{4}"} and r.device_id is not null and not r.is_deleted and r.superseded_by is null
        ),
        {Matching}
        """;

    // A machine on the "Not in TOPdesk" list with all its records, or a single record that is left out on purpose.
    private const string FoundMachines = $"""
        with {Words},
        record as (
          select coalesce(c.id, r.id) as id, r.hostname, r.serial, r.normalized_json from source_records r
          left join unknown_clusters c on c.id = r.cluster_id and not c.resolved
          where r.device_id is null and not r.is_deleted and r.superseded_by is null and (c.id is not null or r.match_outcome = 'OutOfScope')
        ),
        found_in as (
          select r.id, v.kind, v.value from record r
          cross join lateral jsonb_to_record(r.normalized_json -> 'fields') as m(vm_name jsonb, primary_user jsonb, last_logged_on_user jsonb, ip_address jsonb, private_ip_addresses jsonb)
          cross join lateral (
            values ('Hostname', r.hostname), ('Serial', r.serial), ('VmName', m.vm_name ->> 'value'), ('PrimaryUser', m.primary_user ->> 'value'), ('LastUser', m.last_logged_on_user ->> 'value')
            union all select 'Ip', ip from regexp_split_to_table(concat_ws(',', m.ip_address ->> 'value', m.private_ip_addresses ->> 'value'), '[,;\s]+') as ip
          ) as v(kind, value)
          union all
          select r.id, v.kind, v.value from record r {RecordAddresses} where {"{4}"}
        ),
        {Matching}
        """;

    // By name or publisher; a version narrows it down but finds nothing alone, or a number would find half the catalog.
    private const string FoundSoftware = $"""
        with {Words},
        found_in as (
          select p.id, v.kind, v.value from software_products p cross join lateral (values ('Product', p.display_name), ('Publisher', p.publisher)) as v(kind, value)
          union all select v.product_id, 'Version', v.version from software_versions v
        ),
        {Matching}
        """;

    private const string FoundAlerts = $"""
        with {Words},
        found_in as (select a.id, 'Title' as kind, a.title as value from alerts a where a.status in ('open', 'acknowledged')),
        {Matching}
        """;

    private sealed record DeviceRow(Guid Id, string Name, string? TemplateKey, string DeviceType, bool Archived, string Activity, DateTimeOffset? LastSeenAt, string[] Kinds, string[] FoundValues, int Total);
    private sealed record MachineRow(Guid? ClusterId, Guid? RecordId, string? Name, string Sources, DateTimeOffset? LastSeenAt, string[] Kinds, string[] FoundValues, int Total);
    private sealed record SoftwareRow(Guid Id, string Product, string? Publisher, bool Excluded, int Devices, string[] Kinds, string[] FoundValues, int[] Scores, int Total);
    private sealed record AlertRow(Guid Id, string Type, string Title, string Status, Guid? DeviceId, DateTimeOffset LastRaisedAt, int Total);

    /// <param name="allowed">The values to look in; null: all of them. What is left out is not named as the place of a hit either.</param>
    public static async Task<SearchHits<DeviceHit>> DevicesAsync(TopFeedDbContext db, IReadOnlyList<SearchWord> words, TopdeskMappingConfig mapping, int limit,
        IReadOnlyCollection<FoundIn>? allowed = null, CancellationToken ct = default)
    {
        if (words.Count == 0) return SearchHits<DeviceHit>.None;
        var rows = await db.Database.SqlQueryRaw<DeviceRow>(FoundDevices + """

            select d.id, d.topdesk_name as name, d.template_key, d.device_type, d.topdesk_archived as archived, d.activity_state as activity, d.last_seen_at,
              f.kinds, f.found_values, (count(*) over ())::int as total
            from found f join devices d on d.id = f.id
            order by f.score desc, d.topdesk_archived, d.last_seen_at desc nulls last, d.topdesk_name, d.id limit {7}
            """, Parameters(words, mapping, allowed, limit)).ToListAsync(ct);
        return Hits(rows, r => r.Total, r => new DeviceHit(r.Id, r.Name, r.TemplateKey, r.DeviceType, r.Archived, r.Activity, r.LastSeenAt, Matches(r.Kinds, r.FoundValues)));
    }

    /// <summary>The IDs of all devices that are found, as a part of a larger query (the list on the Devices page).</summary>
    public static IQueryable<Guid> DeviceIds(TopFeedDbContext db, IReadOnlyList<SearchWord> words, TopdeskMappingConfig mapping) =>
        db.Database.SqlQueryRaw<Guid>(FoundDevices + """

            select id as "Value" from found
            """, Parameters(words, mapping, null, 0));

    public static async Task<SearchHits<MachineHit>> MachinesAsync(TopFeedDbContext db, IReadOnlyList<SearchWord> words, int limit, IReadOnlyCollection<FoundIn>? allowed = null, CancellationToken ct = default)
    {
        if (words.Count == 0) return SearchHits<MachineHit>.None;
        var rows = await db.Database.SqlQueryRaw<MachineRow>(FoundMachines + """

            select c.id as cluster_id, r.id as record_id,
              coalesce(c.hostname, c.details_json ->> 'vmName', r.hostname, r.normalized_json -> 'fields' -> 'vm_name' ->> 'value') as name,
              coalesce(c.sources, r.source) as sources, coalesce(c.last_seen_at, r.last_seen_at) as last_seen_at, f.kinds, f.found_values, (count(*) over ())::int as total
            from found f left join unknown_clusters c on c.id = f.id left join source_records r on r.id = f.id
            order by f.score desc, (c.id is null), 5 desc nulls last, f.id limit {7}
            """, Parameters(words, null, allowed, limit)).ToListAsync(ct);
        return Hits(rows, r => r.Total, r => new MachineHit(r.ClusterId, r.RecordId, r.Name, r.Sources, r.LastSeenAt, Matches(r.Kinds, r.FoundValues)));
    }

    /// <param name="untracked">With products that TopFeed keeps out of TOPdesk.</param>
    public static async Task<SearchHits<SoftwareHit>> SoftwareAsync(TopFeedDbContext db, IReadOnlyList<SearchWord> words, int limit, bool untracked = true, CancellationToken ct = default)
    {
        if (words.Count == 0) return SearchHits<SoftwareHit>.None;
        var rows = await db.Database.SqlQueryRaw<SoftwareRow>(FoundSoftware + """
            ,
            page as (
              select p.id, p.display_name, p.publisher, p.excluded, f.kinds, f.found_values, f.scores, f.score, (count(*) over ())::int as total,
                (select count(distinct s.device_id) from device_software s join software_versions v on v.id = s.version_id where v.product_id = p.id)::int as devices
              from found f join software_products p on p.id = f.id
              where f.kinds && array['Product', 'Publisher'] and (not p.excluded or {5})
            )
            select id, display_name as product, publisher, excluded, devices, kinds, found_values, scores, total
            from page order by score desc, excluded, devices desc, display_name, id limit {7}
            """, Parameters(words, null, [FoundIn.Product, FoundIn.Publisher, FoundIn.Version], limit, untracked)).ToListAsync(ct);
        return Hits(rows, r => r.Total, r => new SoftwareHit(r.Id, r.Product, r.Publisher,
            Enumerable.Range(0, r.Kinds.Length).Where(i => r.Kinds[i] == nameof(FoundIn.Version) && r.Scores[i] >= 100).Select(i => r.FoundValues[i]).FirstOrDefault(), r.Devices, !r.Excluded));
    }

    /// <summary>Alerts that are open or being worked on, by their title.</summary>
    /// <param name="types">Only alerts of these types; null: of all.</param>
    public static async Task<SearchHits<AlertHit>> AlertsAsync(TopFeedDbContext db, IReadOnlyList<SearchWord> words, int limit, IReadOnlyCollection<string>? types = null, CancellationToken ct = default)
    {
        if (words.Count == 0) return SearchHits<AlertHit>.None;
        var rows = await db.Database.SqlQueryRaw<AlertRow>(FoundAlerts + """

            select a.id, a.type, a.title, a.status, a.device_id, a.last_raised_at, (count(*) over ())::int as total
            from found f join alerts a on a.id = f.id where ({5}::text[] is null or a.type = any({5}::text[]))
            order by f.score desc, a.last_raised_at desc, a.id limit {7}
            """, Parameters(words, null, [FoundIn.Title], limit, types?.ToArray())).ToListAsync(ct);
        return Hits(rows, r => r.Total, r => new AlertHit(r.Id, r.Type, r.Title, r.Status, r.DeviceId, r.LastRaisedAt));
    }

    /// <summary>Parameter 5 and 6 are the TOPdesk fields for devices; the other searches use 5 for a condition of their own.</summary>
    private static object[] Parameters(IReadOnlyList<SearchWord> words, TopdeskMappingConfig? mapping, IReadOnlyCollection<FoundIn>? allowed, int limit, object? own = null)
    {
        var fields = (mapping?.HardwareTemplates ?? []).SelectMany(t => t.Fields)
            .Where(f => !string.IsNullOrWhiteSpace(f.TopdeskFieldId) && ByFieldKey.ContainsKey(f.FieldKey))
            .Select(f => (Id: f.TopdeskFieldId, In: ByFieldKey[f.FieldKey].ToString())).Distinct().ToList();
        return
        [
            words.Select(w => w.Text).ToArray(), words.Select(w => w.IsIp).ToArray(), words.Select(w => w.Mac ?? "").ToArray(),
            (allowed ?? DeviceValues).Select(k => k.ToString()).ToArray(), words.Any(w => w.IsIp || w.Mac is not null),
            own ?? (mapping is null ? null! : fields.Select(f => f.Id).ToArray()), fields.Select(f => f.In).ToArray(), limit,
            // Whoever has the key of a card sees it without signing in.
            (mapping?.CardKeyFields ?? new HashSet<string>()).Select(f => f.ToLowerInvariant()).ToArray(),
        ];
    }

    private static SearchHits<THit> Hits<TRow, THit>(List<TRow> rows, Func<TRow, int> total, Func<TRow, THit> hit) =>
        rows.Count == 0 ? SearchHits<THit>.None : new(rows.Select(hit).ToList(), total(rows[0]));

    private static List<SearchMatch> Matches(string[] kinds, string[] values) =>
        kinds.Zip(values, (k, v) => new SearchMatch(Enum.Parse<FoundIn>(k), v)).Distinct().ToList();
}
