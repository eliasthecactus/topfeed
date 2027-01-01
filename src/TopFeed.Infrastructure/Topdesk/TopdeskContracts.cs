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

    /// <summary>
    /// The option ID behind <see cref="Status"/> when the status field is a dropdown (<see cref="Status"/> is then the
    /// option name). Lets a status stored as an option ID by an earlier version be recognised as the same status.
    /// </summary>
    public string? StatusOptionId { get; init; }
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
    /// <summary>
    /// Creates an asset. <paramref name="name"/> is its Asset-ID; it is left to TOPdesk's automatic numbering when the
    /// template has it, unless <paramref name="keepName"/> (a name from the admin's own pattern).
    /// </summary>
    Task<string> CreateAssetAsync(string templateId, string name, IReadOnlyDictionary<string, string?> fields, CancellationToken ct, bool keepName = false);

    /// <summary>The options of a dropdown field (ID and name); null when the field is no dropdown with options of its own.</summary>
    Task<IReadOnlyList<(string Id, string Name)>?> GetDropdownOptionsAsync(string fieldId, CancellationToken ct);
    /// <summary>The longest text a text field takes ("name" for the asset name), or null when TOPdesk does not say.</summary>
    Task<int?> GetTextFieldMaxLengthAsync(string fieldId, CancellationToken ct);
    /// <summary>The Asset-IDs of all assets, of every template and archived ones too, that contain <paramref name="fragment"/>.</summary>
    Task<IReadOnlyList<string>> GetAssetNamesAsync(string fragment, CancellationToken ct);
    /// <summary>
    /// Sets the status of an asset. "archived" archives it; any other status takes it out of the archive first. An empty
    /// status only takes it out of the archive.
    /// </summary>
    Task SetStatusAsync(string id, string status, CancellationToken ct);
    /// <summary>
    /// Deletes an asset for good. Throws when TOPdesk keeps it (an asset that others refer to may not be deleted).
    /// </summary>
    Task DeleteAssetAsync(string id, CancellationToken ct);
    /// <summary>Archives an asset with the given archiving reason, else the one of the integration's settings.</summary>
    Task ArchiveAssetAsync(string id, string? reasonId, CancellationToken ct);
    /// <summary>The archiving reasons of TOPdesk (ID and name).</summary>
    Task<IReadOnlyList<(string Id, string Name)>> GetArchivingReasonsAsync(CancellationToken ct);

    /// <summary>
    /// Makes the rows of a data grid field on an asset the given rows. A row with the same <paramref name="rowKey"/> values
    /// as one already there is updated in place; null or empty replaces changed rows. Returns the rows before and after.
    /// </summary>
    Task<GridChange> SetGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct);

    /// <summary>
    /// Compares the rows of a data grid field on an asset with the given ones, without writing. Columns the rows do not
    /// name, columns the grid does not have and the order of the rows do not count.
    /// </summary>
    Task<GridDifference> CompareGridAsync(string assetId, string gridFieldId, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<string>? rowKey, CancellationToken ct);

    /// <summary>
    /// The columns (field ID and display name) of a data grid field, as the grid on this asset has them; null when TOPdesk
    /// does not say.
    /// </summary>
    Task<IReadOnlyList<(string Id, string? Name)>?> GetGridColumnsAsync(string assetId, string gridFieldId, CancellationToken ct);

    /// <summary>Parent/child asset link (hypervisor → VM).</summary>
    Task LinkAsync(string parentId, string childId, CancellationToken ct);
    Task UnlinkAsync(string parentId, string childId, CancellationToken ct);
    /// <summary>The link types of TOPdesk that are not archived (ID and name).</summary>
    Task<IReadOnlyList<(string Id, string Name)>> GetLinkTypesAsync(CancellationToken ct);
    /// <summary>The assets an asset is linked to with this link type.</summary>
    Task<IReadOnlyList<string>> GetLinksAsync(string assetId, string linkTypeId, CancellationToken ct);
    /// <summary>
    /// Makes the given assets the only ones <paramref name="assetId"/> is linked to with this link type; links of other
    /// types stay. Returns the assets TOPdesk refused to link or unlink; the others are done.
    /// </summary>
    Task<IReadOnlyList<string>> SetLinksAsync(string assetId, string linkTypeId, IReadOnlyCollection<string> targetIds, CancellationToken ct);

    Task<string> CreateIncidentAsync(TopdeskIncidentRequest request, CancellationToken ct);
}

public interface ITopdeskClientFactory
{
    /// <summary>Client for the configured TOPdesk integration (fake in-memory TOPdesk when UseFake).</summary>
    ITopdeskClient Create(IntegrationConfig config);
}
