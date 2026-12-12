using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Topdesk;

/// <summary>A TOPdesk asset as read via /tas/api/assetmgmt. Field values are keyed by TOPdesk field ID.</summary>
public sealed record TopdeskAsset(
    string Id,
    string Name,
    string TemplateId,
    string? TemplateName,
    string? Status,
    bool Archived,
    IReadOnlyDictionary<string, string?> Fields,
    DateTimeOffset? ModifiedAt = null)
{
    /// <summary>Dropdown fields: field ID → (option ID, option name) of the value, as TOPdesk returned it.</summary>
    public IReadOnlyDictionary<string, (string Id, string Name)> Options { get; init; } = new Dictionary<string, (string, string)>();
}

public sealed record TopdeskTemplate(string Id, string Name, IReadOnlyList<TopdeskTemplateField> Fields);

public sealed record TopdeskTemplateField(string Id, string Name, string Type, IReadOnlyList<(string Id, string Name)> Options);

public sealed record TopdeskIncidentRequest(string BriefDescription, string Request, string? CallerEmail, string? Category, string? OperatorGroup);

/// <summary>TOPdesk asset management and incident API. All writes go through the dry-run dispatcher, never directly.</summary>
public interface ITopdeskClient
{
    Task<ConnectionTestResult> TestAsync(CancellationToken ct);
    Task<IReadOnlyList<TopdeskTemplate>> GetTemplatesAsync(CancellationToken ct);

    /// <summary>All assets of the given templates, including archived ones.</summary>
    IAsyncEnumerable<TopdeskAsset> GetAssetsAsync(IReadOnlyCollection<string> templateIds, DateTimeOffset? modifiedSince, CancellationToken ct);
    Task<TopdeskAsset?> GetAssetAsync(string id, CancellationToken ct);

    Task UpdateAssetAsync(string id, IReadOnlyDictionary<string, string?> fields, CancellationToken ct);
    Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct);
    Task SetStatusAsync(string id, string status, CancellationToken ct);

    /// <summary>Replaces all rows of a data grid field on an asset.</summary>
    Task SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, CancellationToken ct);

    /// <summary>Parent/child asset link (hypervisor → VM).</summary>
    Task LinkAsync(string parentId, string childId, CancellationToken ct);
    Task UnlinkAsync(string parentId, string childId, CancellationToken ct);

    Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct);
}

public interface ITopdeskClientFactory
{
    /// <summary>Client for the configured TOPdesk integration (fake in-memory TOPdesk when UseFake).</summary>
    ITopdeskClient Create(IntegrationConfig config);
}
