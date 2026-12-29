using TopFeed.Core.Classification;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sources.Splashtop;

namespace TopFeed.Infrastructure.Integrations;

/// <summary>A link from a device to another system.</summary>
/// <param name="StartsApp">Opens an app on the computer of the person who clicks, instead of a page.</param>
public sealed record DeviceLink(string Text, string Url, string Help, bool StartsApp = false);

/// <summary>The links of a device, the same on its page and on the card in TOPdesk.</summary>
public static class DeviceLinkList
{
    /// <param name="value">The merged values of the device.</param>
    /// <param name="records">Its records with their stored row.</param>
    /// <param name="support">The addresses from the Support links page.</param>
    public static IReadOnlyList<DeviceLink> Of(DeviceEntity device, Func<string, string?> value, IEnumerable<(SourceRecordEntity Entity, SourceRecord? Record)> records,
        IReadOnlyList<IntegrationConfig> integrations, SupportLinksConfig support)
    {
        var links = new List<DeviceLink>();
        // Only a computer that is certainly this device: a session with another one is worse than no button.
        var computer = records.Where(r => r.Record is not null && r.Entity.Source == nameof(SourceKind.Splashtop) && !r.Entity.IsDeleted
                && r.Entity.SupersededBy is null && !r.Entity.IsWeakLink && r.Entity.MatchOutcome != "Conflict")
            .OrderByDescending(r => r.Entity.LastSeenAt).FirstOrDefault();
        if (computer.Record is { } splashtop && integrations.FirstOrDefault(i => i.Id == computer.Entity.IntegrationId) is { Type: IntegrationType.Splashtop } config)
        {
            if (SplashtopLinks.Session(config.Setting, splashtop) is { } session)
                links.Add(new("Start session", session, "Starts a remote session with this computer in Splashtop. The Splashtop app must be installed on your computer, unless the link leads to the web console.",
                    !session.StartsWith("https:", StringComparison.OrdinalIgnoreCase)));
            if (SplashtopLinks.Console(config.Setting) is { } console)
                links.Add(new("Splashtop web console", console, $"Opens the web console of Splashtop. This computer is called {splashtop.Ids.Hostname ?? splashtop.RecordId} there."));
        }
        if (!IsVirtual(device.DeviceClass, device.ServerType)
            && SupportPages.Of(support, value(FieldKeys.Manufacturer), value(FieldKeys.Model), value(FieldKeys.Serial), device.DeviceType == nameof(DeviceType.Server)) is { } page)
            links.Add(new(page.Text, page.Url, page.Help));
        return links;
    }

    /// <summary>No manufacturer has a page for a virtual machine, also not Microsoft, which Hyper-V and Azure name.</summary>
    public static bool IsVirtual(string? deviceClass, string? serverType) =>
        deviceClass is nameof(DeviceClass.Virtual) or nameof(DeviceClass.VdiPersistent) || serverType == nameof(ServerType.Virtual);
}
