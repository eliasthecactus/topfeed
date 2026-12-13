using System.Text;
using Microsoft.EntityFrameworkCore;
using TopFeed.Host.Components.Shared;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Host.Explore;

/// <summary>
/// Keeps the data of the Explore page in memory: TopFeed's copy of TOPdesk, loaded again when a sync run finished
/// since (it read TOPdesk) or after five minutes. The names and types of the TOPdesk fields come from the templates
/// and are asked again every 30 minutes; without TOPdesk the field IDs are shown.
/// </summary>
public sealed class ExploreService(IDbContextFactory<TopFeedDbContext> dbFactory, SettingsStore settings, IntegrationStore integrations,
    ITopdeskClientFactory topdeskFactory, ILogger<ExploreService> log)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FieldsMaxAge = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile ExploreSnapshot? _snapshot;
    private DateTimeOffset? _snapshotRun;
    private IReadOnlyDictionary<string, (string Name, string Type)> _fields = new Dictionary<string, (string, string)>();
    private DateTimeOffset _fieldsAt = DateTimeOffset.MinValue;

    public async Task<ExploreSnapshot> GetAsync(bool reload = false, CancellationToken ct = default)
    {
        var lastRun = await LastRunAsync(ct);
        if (!reload && _snapshot is { } s && DateTimeOffset.UtcNow - s.LoadedAt < MaxAge && lastRun == _snapshotRun) return s;
        await _gate.WaitAsync(ct);
        try
        {
            if (!reload && _snapshot is { } again && DateTimeOffset.UtcNow - again.LoadedAt < MaxAge && lastRun == _snapshotRun) return again;
            var mapping = await settings.MappingAsync(ct);
            await RefreshFieldsAsync(mapping, ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var snapshot = await ExploreLoader.LoadAsync(db, mapping, _fields, Display.Source, DateTimeOffset.UtcNow, ct);
            _snapshotRun = lastRun;
            return _snapshot = snapshot;
        }
        finally { _gate.Release(); }
    }

    private async Task<DateTimeOffset?> LastRunAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SyncRuns.AsNoTracking().Where(r => r.FinishedAt != null).MaxAsync(r => r.FinishedAt, ct);
    }

    private async Task RefreshFieldsAsync(TopdeskMappingConfig mapping, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _fieldsAt < FieldsMaxAge) return;
        _fieldsAt = DateTimeOffset.UtcNow;
        try
        {
            var cfg = (await integrations.GetConfigsAsync(ct)).Active(IntegrationType.Topdesk);
            if (cfg is null) return;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var templates = await topdeskFactory.Create(cfg).GetTemplatesAsync(cts.Token);
            var refs = mapping.HardwareTemplates.Select(t => t.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fields = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            // Fields of the mapped templates first: their names win when two templates name a field differently.
            foreach (var t in templates.OrderByDescending(t => refs.Contains(t.Id) || refs.Contains(t.Name)))
                foreach (var f in t.Fields) fields.TryAdd(f.Id, (f.Name, f.Type));
            _fields = fields;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Field IDs are shown instead of names until TOPdesk answers again; asked again in five minutes.
            _fieldsAt = DateTimeOffset.UtcNow - FieldsMaxAge + TimeSpan.FromMinutes(5);
            log.LogWarning(ex, "The TOPdesk field names for the Explore page could not be read");
        }
    }

    public async Task<List<ExploreSavedView>> SavedViewsAsync(CancellationToken ct = default) =>
        (await settings.GetAsync<ExploreSavedViews>(ExploreSavedViews.Setting, ct)).Views.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task SaveViewAsync(string name, ExploreQuery query, string user, CancellationToken ct = default)
    {
        var views = await settings.GetAsync<ExploreSavedViews>(ExploreSavedViews.Setting, ct);
        views.Views.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        views.Views.Add(new ExploreSavedView(name.Trim(), query, user, DateTimeOffset.UtcNow));
        await settings.SetAsync(ExploreSavedViews.Setting, views, user, ct);
    }

    public async Task DeleteViewAsync(string name, string user, CancellationToken ct = default)
    {
        var views = await settings.GetAsync<ExploreSavedViews>(ExploreSavedViews.Setting, ct);
        views.Views.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        await settings.SetAsync(ExploreSavedViews.Setting, views, user, ct);
    }

    /// <summary>The query as a short text for the URL (base64url of its JSON), and back.</summary>
    public static string Encode(ExploreQuery q) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(Json.Write(q))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static ExploreQuery? Decode(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try
        {
            var b64 = s.Replace('-', '+').Replace('_', '/');
            b64 += new string('=', (4 - b64.Length % 4) % 4);
            return Json.TryRead<ExploreQuery>(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        }
        catch (FormatException) { return null; }
    }
}
