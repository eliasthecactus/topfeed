using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// The names virtual machines have in vCenter and Azure. They name a machine for people when no source reports a hostname
/// (vCenter knows it only from VMware Tools), and are proposed as the name of its new asset. A record is not matched by
/// them: they need not be the hostname.
/// </summary>
public static class VmNames
{
    private static readonly string[] Sources = [nameof(SourceKind.VCenter), nameof(SourceKind.Azure)];

    private sealed record Details(string? VmName);

    /// <summary>The name of an unknown machine, as its last sync run put it into the details.</summary>
    public static string? Of(UnknownClusterEntity cluster) => Json.TryRead<Details>(cluster.DetailsJson)?.VmName;

    /// <summary>By record. Records without such a name are left out.</summary>
    public static async Task<Dictionary<Guid, string>> OfAsync(IQueryable<SourceRecordEntity> records, CancellationToken ct = default) =>
        (await records.AsNoTracking().Where(r => Sources.Contains(r.Source)).Select(r => new { r.Id, r.NormalizedJson }).ToListAsync(ct))
        .Select(r => (r.Id, Name: Json.TryRead<SourceRecord>(r.NormalizedJson)?.Field(FieldKeys.VmName)))
        .Where(r => !string.IsNullOrWhiteSpace(r.Name)).ToDictionary(r => r.Id, r => r.Name!);
}
