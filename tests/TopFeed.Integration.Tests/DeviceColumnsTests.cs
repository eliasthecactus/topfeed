using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Integration.Tests;

/// <summary>The device list: hostname and added columns are sorted and searched in the database.</summary>
[Collection("pipeline")]
public sealed class DeviceColumnsTests
{
    private static DeviceEntity Device(string name, string? host, string? topdeskHost = null, string? ram = null)
    {
        var merged = new Dictionary<string, MergedField>();
        if (host is not null) merged[FieldKeys.Hostname] = new(host, SourceKind.Intune, "r", null, "");
        if (ram is not null) merged[FieldKeys.RamMb] = new(ram, SourceKind.Intune, "r", null, "");
        return new DeviceEntity
        {
            Id = Guid.CreateVersion7(), TopdeskAssetId = "columns-" + name, TopdeskName = name, MergedJson = Json.Write(merged),
            TopdeskFieldsJson = Json.Write(new Dictionary<string, string?> { ["host-a"] = "", ["host-b"] = topdeskHost }),
        };
    }

    [Fact]
    public async Task Hostname_and_values_sort_and_search_in_the_database()
    {
        await using var p = await Pipeline.CreateAsync();
        string[] fields = ["host-a", "host-b"];
        await p.QueryAsync(async db =>
        {
            db.Devices.AddRange(
                Device("A1", "nb-20", ram: "16384"), Device("A2", "NB-10", "ignored", ram: "8192"), Device("A3", null, "nb-15"),
                Device("A4", null), Device("A5", "1045", ram: "16 GB"), Device("A6", "900"));
            return await db.SaveChangesAsync();
        });
        var host = DeviceValue.Hostname(fields);
        Task<List<string>> Names(Func<IQueryable<DeviceEntity>, IQueryable<DeviceEntity>> q) =>
            p.QueryAsync(db => q(db.Devices.AsNoTracking().Where(d => d.TopdeskAssetId.StartsWith("columns-"))).Select(d => d.TopdeskName).ToListAsync());

        Assert.Equal(["A6", "A5", "A2", "A3", "A1", "A4"], await Names(q => DeviceValue.Sort(q, host, true)));
        Assert.Equal("A4", (await Names(q => DeviceValue.Sort(q, host, false))).Last());
        Assert.Equal(["A2", "A1", "A5"], (await Names(q => DeviceValue.Sort(q, DeviceValue.Merged(FieldKeys.RamMb), true))).Take(3));

        System.Linq.Expressions.Expression<Func<DeviceEntity, bool>> named = d => d.TopdeskName == "A4";
        Assert.Equal(["A3", "A4"], (await Names(q => q.Where(named.Or(host, h => EF.Functions.ILike(h!, "%B-15%"))))).Order());

        // What is shown is what was sorted by.
        var shown = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskAssetId.StartsWith("columns-")).ToListAsync());
        var byName = shown.ToDictionary(d => d.TopdeskName, d => DeviceValue.HostnameOf(d, Json.TryRead<Dictionary<string, MergedField>>(d.MergedJson)!, fields));
        Assert.Equal(("NB-10", (SourceKind?)SourceKind.Intune), byName["A2"]);
        Assert.Equal(("nb-15", (SourceKind?)null), byName["A3"]);
        Assert.Equal(((string?)null, (SourceKind?)null), byName["A4"]);
    }

    [Fact]
    public async Task The_chosen_columns_are_kept_per_user_and_can_be_reset()
    {
        await using var p = await Pipeline.CreateAsync();
        Task<List<string>?> Load(string user) => p.QueryAsync(async db => (await DeviceColumnChoice.LoadAsync(db, user)).Columns);
        Task Save(string user, List<string>? columns) => p.QueryAsync(async db => { await DeviceColumnChoice.SaveAsync(db, user, columns); return 0; });

        Assert.Null(await Load("Anna"));
        await Save("Anna", ["hostname"]);
        await Save("anna", ["hostname", FieldKeys.Serial]);
        Assert.Equal(["hostname", FieldKeys.Serial], await Load("ANNA"));
        Assert.Null(await Load("Ben"));
        Assert.False(await p.QueryAsync(db => db.ConfigAudit.AnyAsync(a => a.Key.StartsWith("device_columns"))));
        await Save("Anna", null);
        Assert.Null(await Load("Anna"));
    }
}
