using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// Notices when the columns of a data grid change in TOPdesk (a column for the gateway added, say). TopFeed writes a grid
/// only when its own rows change, so a new column would stay empty: when the columns differ from those of the last run,
/// every asset gets its grid written again in this run (hardware assets, and the device lists of software assets). Asked once per grid and run, on one asset that has the grid.
/// </summary>
public static class GridColumnWatch
{
    public const string SettingKey = "grid_columns";

    public static async Task CheckAsync(TopFeedDbContext db, ITopdeskClient topdesk, TopdeskMappingConfig mapping, DateTimeOffset now,
        ILogger? log, CancellationToken ct)
    {
        var grids = new (string FieldId, string Kind)[]
        {
            (mapping.SourcesGridFieldId.Trim(), "sources"),
            (mapping.InstalledSoftwareGridFieldId.Trim(), "software"),
            (mapping.NetworkGridFieldId.Trim(), "network"),
            (mapping.DrivesGridFieldId.Trim(), "drives"),
            (mapping.AccountsGridFieldId.Trim(), "accounts"),
            (mapping.SoftwareGridFieldId.Trim(), "versions"),
        }.Where(g => g.FieldId.Length > 0).ToList();
        if (grids.Count == 0) return;

        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
        var known = Json.TryRead<Dictionary<string, string>>(row?.ValueJson) ?? [];
        var changed = false;
        foreach (var (fieldId, kind) in grids)
        {
            // An asset this grid was written to: its grid has the columns of the template.
            var devices = db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && d.TopdeskAssetId != "");
            var versions = db.SoftwareVersions.Where(v => v.GridHash != null && v.TopdeskAssetId != null && v.Status != "archived");
            var sample = kind == "versions" ? await versions.OrderBy(v => v.Id).Select(v => v.TopdeskAssetId).FirstOrDefaultAsync(ct) : await (kind switch
            {
                "sources" => devices.Where(d => d.SourcesGridHash != null),
                "software" => devices.Where(d => d.SoftwareGridHash != null),
                "drives" => devices.Where(d => d.DrivesGridHash != null),
                "accounts" => devices.Where(d => d.AccountsGridHash != null),
                _ => devices.Where(d => d.NetworkGridHash != null),
            }).OrderBy(d => d.Id).Select(d => d.TopdeskAssetId).FirstOrDefaultAsync(ct);
            if (sample is null) continue;

            IReadOnlyList<(string Id, string? Name)>? columns;
            try { columns = await topdesk.GetGridColumnsAsync(sample, fieldId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log?.LogWarning("The columns of the grid {Grid} could not be read from TOPdesk: {Error}", fieldId, ex.Message);
                continue;
            }
            if (columns is null) continue;
            var signature = string.Join("\n", columns.Select(c => $"{c.Id}|{c.Name}".ToLowerInvariant()).Order(StringComparer.Ordinal));
            if (known.TryGetValue(fieldId, out var before) && before == signature) continue;
            known[fieldId] = signature;
            changed = true;
            // Looked at for the first time after an update of TopFeed: the hourly comparison with TOPdesk fills a column
            // that is new, without writing every software asset at once.
            if (kind == "versions" && before is null) continue;

            var reason = $"the columns of the TOPdesk grid '{fieldId}' changed";
            var written = kind switch
            {
                "sources" => await db.Devices.Where(d => d.SourcesGridHash != null).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.SourcesGridHash, (string?)null).SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct),
                "software" => await db.Devices.Where(d => d.SoftwareGridHash != null).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.SoftwareGridHash, (string?)null).SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct),
                "drives" => await db.Devices.Where(d => d.DrivesGridHash != null).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.DrivesGridHash, (string?)null).SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct),
                "accounts" => await db.Devices.Where(d => d.AccountsGridHash != null).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.AccountsGridHash, (string?)null).SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct),
                "versions" => await versions.ExecuteUpdateAsync(s => s.SetProperty(v => v.GridHash, ""), ct),
                _ => await db.Devices.Where(d => d.NetworkGridHash != null).ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.NetworkGridHash, (string?)null).SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, reason), ct),
            };
            log?.LogInformation("The columns of the grid {Grid} differ from the last run; it is written again on {Count} asset(s).", fieldId, written);
        }
        if (!changed) return;
        if (row is null) db.Settings.Add(row = new SettingEntity { Key = SettingKey });
        row.ValueJson = Json.Write(known);
        row.UpdatedAt = now;
        row.UpdatedBy = "sync";
        await db.SaveChangesAsync(ct);
    }
}
