using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <summary>What the sync runs know about the names of Lenovo's machine types.</summary>
public sealed record ModelNameState
{
    /// <summary>Name by machine type, learned from the fleet.</summary>
    public Dictionary<string, string> Learned { get; init; } = [];
    /// <summary>The names the devices were last merged with, learned or typed. What differs now is merged again.</summary>
    public Dictionary<string, string> Used { get; init; } = [];
}

/// <param name="Devices">Computers with this machine type that the sources report.</param>
/// <param name="Example">One of their model numbers.</param>
public sealed record MachineTypeUse(string MachineType, int Devices, string Example);

/// <summary>
/// The names of Lenovo's machine types (<see cref="LenovoModels"/>): learned in every sync run from the stored records, and
/// typed on the Fields page for those no computer can teach.
/// </summary>
public static class ModelNames
{
    public const string StateKey = "model_names";

    private sealed record Reported(string? Serial, string Source, string Model);

    /// <summary>Learns names, and marks the devices whose name is another one now. Returns the names for this run.</summary>
    public static async Task<(ModelNameBook Book, int Marked)> LearnAsync(TopFeedDbContext db, RulesConfig rules, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == StateKey, ct);
        var state = Json.TryRead<ModelNameState>(row?.ValueJson) ?? new();
        var typed = Json.TryRead<FieldsConfig>(await db.Settings.AsNoTracking().Where(s => s.Key == SettingKeys.Fields).Select(s => s.ValueJson).FirstOrDefaultAsync(ct))?.ModelNames ?? [];

        var reports = (await ReportedAsync(db, ct)).Where(r => r.Serial is not null).Select(r => (r.Serial!, Enum.Parse<SourceKind>(r.Source), r.Model));
        var learned = LenovoModels.Learn(reports, rules.ToMergePolicy().For(FieldKeys.Model).Rank, state.Learned);
        var book = new ModelNameBook(learned, typed);
        var names = book.Names;

        var changed = names.Keys.Union(state.Used.Keys).Where(t => names.GetValueOrDefault(t) != state.Used.GetValueOrDefault(t)).ToHashSet(StringComparer.Ordinal);
        if (changed.Count == 0 && Same(learned, state.Learned)) return (book, 0);

        // The devices first: if the run ends in between, the next one finds the same names changed and marks them again.
        var marked = changed.Count == 0 ? 0 : await MarkAsync(db, changed, ct);
        if (row is null) db.Settings.Add(row = new SettingEntity { Key = StateKey });
        row.ValueJson = Json.Write(new ModelNameState { Learned = learned, Used = new(names) });
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return (book, marked);
    }

    /// <summary>The machine types in the stored records, for the Fields page.</summary>
    public static async Task<IReadOnlyList<MachineTypeUse>> InUseAsync(TopFeedDbContext db, CancellationToken ct) =>
        (await ReportedAsync(db, ct)).Select(r => (Report: r, Type: LenovoModels.MachineType(r.Model))).Where(r => r.Type is not null)
        .GroupBy(r => r.Type!, StringComparer.Ordinal)
        .Select(g => new MachineTypeUse(g.Key, g.Where(r => r.Report.Serial is not null).Select(r => r.Report.Serial).Distinct().Count() is > 0 and var n ? n : g.Count(),
            g.Select(r => r.Report.Model.Trim().ToUpperInvariant()).OrderByDescending(m => m.Length).ThenBy(m => m, StringComparer.Ordinal).First()))
        .OrderBy(t => t.MachineType, StringComparer.Ordinal).ToList();

    private static async Task<List<Reported>> ReportedAsync(TopFeedDbContext db, CancellationToken ct) =>
        await db.Database.SqlQuery<Reported>($"""
            select serial, source, normalized_json -> 'fields' -> 'model' ->> 'value' as model
            from source_records
            where not is_deleted and superseded_by is null and manufacturer = {LenovoModels.Manufacturer} and match_outcome is distinct from 'OutOfScope'
              and normalized_json -> 'fields' -> 'model' ->> 'value' is not null
            """).ToListAsync(ct);

    private static async Task<int> MarkAsync(TopFeedDbContext db, HashSet<string> types, CancellationToken ct)
    {
        var list = types.ToArray();
        // By the record too: a device that was not merged since the update has no model number yet.
        var ids = await db.Database.SqlQuery<Guid>($"""
            select distinct d.id as "Value" from devices d left join source_records r on r.device_id = d.id and not r.is_deleted and r.manufacturer = {LenovoModels.Manufacturer}
            where upper(left(d.merged_json -> 'model_number' ->> 'value', 4)) = any({list}) or upper(left(trim(r.normalized_json -> 'fields' -> 'model' ->> 'value'), 4)) = any({list})
            """).ToListAsync(ct);
        if (ids.Count == 0) return 0;
        var set = ids.ToHashSet();
        return await DeviceDirty.MarkAsync(db, db.Devices.Where(d => ids.Contains(d.Id)), d => set.Contains(d.Id), "model name changed", ct);
    }

    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) => a.Count == b.Count && a.All(x => b.GetValueOrDefault(x.Key) == x.Value);
}
