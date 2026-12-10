using System.Collections.Concurrent;
using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Fake;

namespace TopFeed.Infrastructure.Sources;

/// <summary>Resolves the pull adapter for an integration; <see cref="IntegrationConfig.UseFake"/> yields the fake fleet adapter.</summary>
public sealed class SourceAdapterFactory(IEnumerable<ISourceAdapter> adapters) : ISourceAdapterFactory
{
    private readonly IReadOnlyDictionary<IntegrationType, ISourceAdapter> _adapters = adapters.ToDictionary(a => a.Type);
    private readonly ConcurrentDictionary<IntegrationType, FakeSourceAdapter> _fakes = new();

    /// <summary>Fleet used by fake adapters (defaults to <see cref="FakeFleet.Default"/>).</summary>
    public FakeFleet FakeFleet { get; init; } = FakeFleet.Default;

    public ISourceAdapter Get(IntegrationConfig config)
    {
        if (config.UseFake) return _fakes.GetOrAdd(config.Type, t => new FakeSourceAdapter(t, FakeFleet));
        return _adapters.TryGetValue(config.Type, out var a)
            ? a
            : throw new NotSupportedException($"No pull adapter for integration type {config.Type}.");
    }

    public IReadOnlyList<SettingDescriptor> SettingsFor(IntegrationType type) =>
        _adapters.TryGetValue(type, out var a) ? a.Settings : [];
}
