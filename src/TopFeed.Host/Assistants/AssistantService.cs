using TopFeed.Host.Explore;
using TopFeed.Infrastructure.Assistants;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Assistants;

/// <summary>The settings for AI assistants, and the data as one of them may see it. Read again for every call: a change applies at once.</summary>
public sealed class AssistantService(ExploreService explore, SettingsStore settings)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<AssistantConfig> ConfigAsync(CancellationToken ct = default) => settings.GetAsync<AssistantConfig>(SettingKeys.Assistants, ct);

    /// <summary>What an assistant may read with these settings, or with those that are stored.</summary>
    public async Task<AssistantAccess> AccessAsync(AssistantConfig? config = null, CancellationToken ct = default) =>
        new(config ?? await ConfigAsync(ct), await settings.GetAsync<ReportingConfig>(SettingKeys.Reporting, ct), await settings.MappingAsync(ct));

    /// <summary>The data of the Explore page without the fields an assistant may not read.</summary>
    public async Task<ExploreSnapshot> DataAsync(AssistantAccess access, CancellationToken ct = default) => access.Of(await explore.GetAsync(ct: ct));

    public async Task ChangeAsync(Func<AssistantConfig, AssistantConfig> change, string user, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await settings.SetAsync(SettingKeys.Assistants, change(await ConfigAsync(ct)), user, ct); }
        finally { _gate.Release(); }
    }
}
