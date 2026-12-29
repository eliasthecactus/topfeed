using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Persistence;

namespace TopFeed.Infrastructure.Sync;

/// <summary>The columns a user chose for the device list, by key and in order.</summary>
public sealed record DeviceColumnChoice
{
    /// <summary>Null: the default columns.</summary>
    public List<string>? Columns { get; init; }

    public const string KeyPrefix = "device_columns:";
    private static string Key(string user) => KeyPrefix + user.Trim().ToLowerInvariant();

    public static async Task<DeviceColumnChoice> LoadAsync(TopFeedDbContext db, string user, CancellationToken ct = default)
    {
        var key = Key(user);
        return Json.TryRead<DeviceColumnChoice>(await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.ValueJson).FirstOrDefaultAsync(ct)) ?? new();
    }

    /// <summary>A preference of one person, not configuration: it is not in the audit log. Null removes it.</summary>
    public static async Task SaveAsync(TopFeedDbContext db, string user, List<string>? columns, CancellationToken ct = default)
    {
        var key = Key(user);
        if (columns is null)
        {
            await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(ct);
            return;
        }
        var json = Json.Write(new DeviceColumnChoice { Columns = columns });
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO settings (key, value_json, updated_at, updated_by) VALUES ({key}, {json}::jsonb, {now}, {user})
            ON CONFLICT (key) DO UPDATE SET value_json = {json}::jsonb, updated_at = {now}, updated_by = {user}
            """, ct);
    }
}

/// <summary>The merged values of a device as expressions the database can sort by.</summary>
public static class DeviceValue
{
    /// <summary>A merged value; null when the device has none.</summary>
    public static Expression<Func<DeviceEntity, string?>> Merged(string field) => d => TopFeedDbContext.JsonText(d.MergedJson, field, "value");

    /// <summary>
    /// The merged hostname, else the one in TOPdesk (an asset that no source reports). <see cref="HostnameOf"/> gives
    /// the same value in memory.
    /// </summary>
    public static Expression<Func<DeviceEntity, string?>> Hostname(IReadOnlyList<string> topdeskFields)
    {
        var value = Merged(FieldKeys.Hostname);
        foreach (var field in topdeskFields)
        {
            Expression<Func<DeviceEntity, string?>> next = d => TopFeedDbContext.JsonText(d.TopdeskFieldsJson, field) == "" ? null : TopFeedDbContext.JsonText(d.TopdeskFieldsJson, field);
            value = Expression.Lambda<Func<DeviceEntity, string?>>(Expression.Coalesce(value.Body, On(next, value.Parameters[0])), value.Parameters);
        }
        return value;
    }

    /// <summary>The hostname as <see cref="Hostname"/>, else the name of the asset in TOPdesk.</summary>
    public static Expression<Func<DeviceEntity, string>> HostnameOrName(IReadOnlyList<string> topdeskFields)
    {
        var hostname = Hostname(topdeskFields);
        Expression<Func<DeviceEntity, string>> name = d => d.TopdeskName;
        return Expression.Lambda<Func<DeviceEntity, string>>(Expression.Coalesce(hostname.Body, On(name, hostname.Parameters[0])), hostname.Parameters);
    }

    /// <summary>The TOPdesk fields the hostname is mapped to, in any template.</summary>
    public static IReadOnlyList<string> HostnameFields(TopdeskMappingConfig mapping) =>
        mapping.HardwareTemplates.SelectMany(t => t.Fields).Where(f => f.FieldKey == FieldKeys.Hostname && !string.IsNullOrWhiteSpace(f.TopdeskFieldId))
            .Select(f => f.TopdeskFieldId).Distinct().ToList();

    /// <summary>The hostname and the source it comes from (null: TOPdesk).</summary>
    public static (string? Name, SourceKind? Source) HostnameOf(DeviceEntity d, IReadOnlyDictionary<string, MergedField> merged, IReadOnlyList<string> topdeskFields)
    {
        if (merged.GetValueOrDefault(FieldKeys.Hostname) is { } m) return (m.Value, m.Source);
        var fields = Json.TryRead<Dictionary<string, string?>>(d.TopdeskFieldsJson) ?? [];
        return (topdeskFields.Select(f => fields.GetValueOrDefault(f)).FirstOrDefault(v => !string.IsNullOrEmpty(v)), null);
    }

    /// <summary>Numbers by size, then text ignoring case. Devices without a value come last in both directions.</summary>
    public static IQueryable<DeviceEntity> Sort(IQueryable<DeviceEntity> q, Expression<Func<DeviceEntity, string?>> value, bool ascending)
    {
        Expression<Func<string?, bool>> missing = v => v == null;
        Expression<Func<string?, double?>> number = v => Regex.IsMatch(v!, @"^[0-9]{1,15}(\.[0-9]{1,6})?$") ? Convert.ToDouble(v) : null;
        Expression<Func<string?, string?>> text = v => v!.ToLower();
        var first = q.OrderBy(Of(value, missing));
        return (ascending ? first.ThenBy(Of(value, number)).ThenBy(Of(value, text)) : first.ThenByDescending(Of(value, number)).ThenByDescending(Of(value, text)))
            .ThenBy(d => d.TopdeskName);
    }

    private static Expression<Func<DeviceEntity, T>> Of<T>(Expression<Func<DeviceEntity, string?>> value, Expression<Func<string?, T>> then) =>
        Expression.Lambda<Func<DeviceEntity, T>>(new Replace(then.Parameters[0], value.Body).Visit(then.Body)!, value.Parameters);

    private static Expression On(LambdaExpression e, ParameterExpression p) => new Replace(e.Parameters[0], p).Visit(e.Body)!;

    private sealed class Replace(Expression from, Expression to) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node) => node == from ? to : base.Visit(node);
    }
}
