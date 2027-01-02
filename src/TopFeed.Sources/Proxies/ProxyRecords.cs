using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using TopFeed.Core.Dns;
using TopFeed.Core.Model;
using TopFeed.Sources.Storage;

namespace TopFeed.Sources.Proxies;

/// <summary>A record on its way from a proxy to TopFeed.</summary>
/// <param name="Unread"><see cref="SourceRecord.UnreadFields"/>, which is not part of the record's own JSON.</param>
public sealed record ProxyRecord(SourceRecord Record, IReadOnlyList<string>? Unread = null);

/// <summary>The records of a delivery in compressed parts.</summary>
public static class ProxyRecords
{
    /// <summary>A part is closed when it has so many bytes before the compression.</summary>
    public const int PartSize = 4 * 1024 * 1024;
    /// <summary>The most a part may have after it was unpacked: one record with a very long software list can be larger than a part.</summary>
    public const int MaxPartSize = 32 * 1024 * 1024;

    public static List<byte[]> Pack(IReadOnlyList<SourceRecord> records, int partSize = PartSize) =>
        Pack(records.Select(r => new ProxyRecord(r, r.UnreadFields.Count == 0 ? null : [.. r.UnreadFields])), partSize);

    /// <summary>A large zone is cut into pieces with the same name.</summary>
    public static List<byte[]> PackZones(IReadOnlyList<DnsZone> zones, int partSize = PartSize) =>
        Pack(zones.SelectMany(z => z.Entries.Count == 0 ? [z] : z.Entries.Chunk(1000).Select((c, n) => new DnsZone(z.Name, c) { Unreadable = n == 0 ? z.Unreadable : 0 })), partSize);

    private static List<byte[]> Pack<T>(IEnumerable<T> items, int partSize)
    {
        var parts = new List<byte[]>();
        var raw = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(raw);
        var open = false;
        foreach (var item in items)
        {
            if (!open) writer.WriteStartArray();
            open = true;
            JsonSerializer.Serialize(writer, item, Json.Options);
            writer.Flush();
            if (raw.WrittenCount >= partSize) Close();
        }
        if (open) Close();
        return parts;

        void Close()
        {
            writer.WriteEndArray();
            writer.Flush();
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(raw.WrittenSpan);
            parts.Add(packed.ToArray());
            raw.ResetWrittenCount();
            writer.Reset(raw);
            open = false;
        }
    }

    /// <summary>
    /// The records of a part. What comes from a proxy is checked before anything uses it: records of another kind of source,
    /// and values that are missing where the rest of TopFeed relies on them, would otherwise stop whole sync runs.
    /// </summary>
    /// <exception cref="InvalidDataException">The part cannot be used, with a reason for people.</exception>
    public static List<SourceRecord> Unpack(ReadOnlyMemory<byte> part, SourceKind kind) => [.. Unpack<ProxyRecord>(part).Select(r => Clean(r, kind))];

    /// <summary>The DNS zones of a part.</summary>
    /// <exception cref="InvalidDataException"><inheritdoc cref="Unpack(ReadOnlyMemory{byte}, SourceKind)" path="/exception"/></exception>
    public static List<DnsZone> UnpackZones(ReadOnlyMemory<byte> part)
    {
        static bool IsName(string? name) => name is { Length: > 0 and <= 255 };
        return [.. Unpack<DnsZone>(part).Select(z => z is { Entries: { } entries } && IsName(z.Name)
            ? z with { Unreadable = Math.Clamp(z.Unreadable, 0, 10_000_000), Entries = [.. entries.Where(e => e is not null && IsName(e.Name) && IsName(e.Value) && (e.Type == DnsType.CNAME || DnsAddress.Normalize(e.Value) == e.Value))] }
            : throw new InvalidDataException("a DNS zone has no name or no entries"))];
    }

    private static List<T?> Unpack<T>(ReadOnlyMemory<byte> part)
    {
        try
        {
            using var unpacked = new MemoryStream();
            using (var gzip = new GZipStream(new MemoryStream(part.ToArray(), writable: false), CompressionMode.Decompress))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = gzip.Read(buffer)) > 0)
                {
                    if (unpacked.Length + n > MaxPartSize) throw new InvalidDataException("a part is too large");
                    unpacked.Write(buffer, 0, n);
                }
            }
            return JsonSerializer.Deserialize<List<T?>>(unpacked.GetBuffer().AsSpan(0, (int)unpacked.Length), ProxyProtocol.JsonOptions) ?? [];
        }
        catch (JsonException ex) { throw new InvalidDataException($"a record cannot be read ({ex.Message})", ex); }
    }

    private static SourceRecord Clean(ProxyRecord? sent, SourceKind kind)
    {
        if (sent?.Record is not { } r) throw new InvalidDataException("a record is empty");
        if (r.Source != kind) throw new InvalidDataException($"a record is from {r.Source}, but the integration reads {kind}");
        if (string.IsNullOrWhiteSpace(r.RecordId) || r.RecordId.Length > 1000) throw new InvalidDataException("a record has no usable ID");
        return r with
        {
            IntegrationId = "",
            Ids = r.Ids with { Imeis = [.. r.Ids.Imeis.Where(i => i is not null)] },
            Fields = r.Fields.Where(f => f.Value is not null).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
            Adapters = [.. r.Adapters.Where(a => !string.IsNullOrWhiteSpace(a?.Mac)).Select(a => a with { IpAddresses = Clean(a.IpAddresses), Gateways = Clean(a.Gateways), DnsServers = Clean(a.DnsServers) })],
            Drives = r.Drives is null ? null : [.. r.Drives.Where(d => d?.Name is not null).Select(d => d with { Volumes = d.Volumes is null ? null : [.. d.Volumes.Where(v => v?.Name is not null)] })],
            Software = r.Software is { Items: { } items } software ? software with { Items = [.. items.Where(i => !string.IsNullOrWhiteSpace(i?.Name))] } : null,
            Disabled = r.Disabled is { } d ? d with { Reason = d.Reason ?? "disabled" } : null,
            // Only push agents collect these, and they send them to TopFeed themselves.
            Access = null,
            UnreadFields = [.. (sent.Unread ?? []).Where(f => f is not null)],
        };
    }

    private static List<string>? Clean(IReadOnlyList<string>? values) => values is null ? null : [.. values.Where(v => v is not null)];
}
