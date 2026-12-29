using System.Text.RegularExpressions;
using TopFeed.Core.Normalization;

namespace TopFeed.Core.Reconciliation;

/// <summary>What an admin entered on the Support links page.</summary>
public sealed record SupportLinksConfig
{
    /// <summary>Addresses that replace the built-in ones, by <see cref="ManufacturerPage.Key"/>.</summary>
    public Dictionary<string, string> Addresses { get; init; } = [];
    /// <summary>Links for manufacturers TopFeed has no address for.</summary>
    public List<OwnSupportLink> Own { get; init; } = [];
}

public sealed record OwnSupportLink(string Manufacturer, string Address);

/// <summary>A page of a manufacturer that TopFeed knows.</summary>
/// <param name="Key">Stands for the page in the settings.</param>
/// <param name="Title">What the settings page calls it.</param>
/// <param name="Name">The manufacturer, as on the button.</param>
/// <param name="Serial">What a serial number of the manufacturer looks like. Others open an error page, so they get no link.</param>
/// <param name="Help">What the page has, for the help text of the button.</param>
public sealed record ManufacturerPage(string Key, string Title, string Name, string Address, Regex Serial, string Help, bool LowerCase = false);

/// <summary>The link to the support page of one device.</summary>
public sealed record SupportPage(string Text, string Url, string Help);

/// <summary>
/// The support page of a device at its manufacturer. The address has the serial number in it, so the manufacturer gets the
/// number when someone opens the link, and only then.
/// </summary>
public static partial class SupportPages
{
    public const string SerialPlaceholder = "{serial}", ModelPlaceholder = "{model}";
    /// <summary>What an address can contain, replaced for each device.</summary>
    public static readonly IReadOnlyList<string> Placeholders = [SerialPlaceholder, ModelPlaceholder];

    private static readonly ManufacturerPage
        Apple = new("apple", "Apple", "Apple", "https://checkcoverage.apple.com/?sn={serial}", AppleSerial(),
            "Opens Apple's page about the warranty and AppleCare of this device. Apple asks you to type the characters of a picture first."),
        Dell = new("dell", "Dell", "Dell", "https://www.dell.com/support/home/en-us/product-support/servicetag/{serial}", DellServiceTag(),
            "Opens Dell's support page of this device, found by its service tag."),
        Hpe = new("hpe", "HPE", "HPE", "https://partsurfer.hpe.com/Search.aspx?SearchText={serial}", HpeSerial(),
            "Opens this device in HPE PartSurfer: the product and its spare parts."),
        Lenovo = new("lenovo", "Lenovo", "Lenovo", "https://pcsupport.lenovo.com/products/{serial}", DeviceLinks.LenovoSerial(),
            "Opens Lenovo's support page of this device: warranty, drivers and parts.", LowerCase: true),
        // Servers have a site of their own.
        LenovoServer = Lenovo with { Key = "lenovo_server", Title = "Lenovo servers", Address = "https://datacentersupport.lenovo.com/products/{serial}" };

    public static readonly IReadOnlyList<ManufacturerPage> BuiltIn = [Apple, Dell, Hpe, Lenovo, LenovoServer];

    /// <summary>The page TopFeed knows for a device of this kind, or null.</summary>
    public static ManufacturerPage? BuiltInFor(string? manufacturer, string? model, bool server) => ManufacturerNormalizer.Normalize(manufacturer) switch
    {
        "APPLE" => Apple,
        "DELL" => Dell,
        "HPE" => Hpe,
        // Older ProLiant servers still say HP. HPE looks after them, HP does not know them.
        "HP" when model?.Contains("ProLiant", StringComparison.OrdinalIgnoreCase) == true => Hpe,
        "LENOVO" => server ? LenovoServer : Lenovo,
        _ => null,
    };

    /// <summary>The support page of a device, or null when there is none for its manufacturer or a value for the address is missing.</summary>
    public static SupportPage? Of(SupportLinksConfig config, string? manufacturer, string? model, string? serial, bool server)
    {
        if (string.IsNullOrWhiteSpace(manufacturer)) return null;
        // Also for own links: a value such as "To be filled by O.E.M." is no serial number.
        var usable = SerialNormalizer.Normalize(serial);
        if (BuiltInFor(manufacturer, model, server) is { } page)
        {
            var number = usable is not null && page.Serial.IsMatch(usable) ? page.LowerCase ? usable.ToLowerInvariant() : usable : null;
            return Fill(AddressOf(config, page), number, model) is { } url ? new($"{page.Name} page", url, page.Help) : null;
        }
        return OwnFor(config, manufacturer) is { } own && Fill(own.Address, usable is null ? null : serial!.Trim(), model) is { } link
            ? new($"{own.Manufacturer.Trim()} page", link, $"Opens the page of {own.Manufacturer.Trim()} for this device.") : null;
    }

    public static string AddressOf(SupportLinksConfig config, ManufacturerPage page) =>
        config.Addresses.GetValueOrDefault(page.Key) is { } changed && !string.IsNullOrWhiteSpace(changed) ? changed : page.Address;

    /// <summary>The own link for a manufacturer. "Panasonic" also stands for "Panasonic Connect"; the longest name that fits counts.</summary>
    public static OwnSupportLink? OwnFor(SupportLinksConfig config, string? manufacturer) =>
        config.Own.Where(o => SameManufacturer(o.Manufacturer, manufacturer)).MaxBy(o => o.Manufacturer.Trim().Length);

    private static bool SameManufacturer(string own, string? reported)
    {
        if (ManufacturerNormalizer.Normalize(own) is not { } name || ManufacturerNormalizer.Normalize(reported) is not { } other) return false;
        if (name == other) return true;
        // Between known names only the same one counts: HP is not HPE.
        if (ManufacturerNormalizer.IsKnown(own) || ManufacturerNormalizer.IsKnown(reported)) return false;
        var words = Word().Matches(own).Select(m => m.Value).ToList();
        return Word().Matches(reported!).Select(m => m.Value).Take(words.Count).SequenceEqual(words, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Why the name of an own link cannot be used, or null when it can.</summary>
    public static string? ManufacturerError(string? manufacturer, IEnumerable<string> others)
    {
        if (ManufacturerNormalizer.Normalize(manufacturer) is not { } name) return "Enter the manufacturer.";
        if (BuiltIn.FirstOrDefault(b => ManufacturerNormalizer.Normalize(b.Name) == name) is { } page) return $"{page.Name} is in the table already. Change its address there.";
        return others.Any(o => ManufacturerNormalizer.Normalize(o) == name) ? "This manufacturer is in the table twice." : null;
    }

    /// <summary>
    /// Why an address cannot be used, or null when it can. People click it on every device, also inside TOPdesk, so it can
    /// only be a page on a website that is the same for all devices, never a script.
    /// </summary>
    public static string? AddressError(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return "Enter the address.";
        var link = address.Trim();
        if (DeviceLinks.TextError(link, "The address", Placeholders) is { } error) return error;
        var filled = link;
        foreach (var p in Placeholders) filled = filled.Replace(p, "0", StringComparison.Ordinal);
        if (filled.Contains('{') || filled.Contains('}')) return $"Write a placeholder like this: {string.Join(" or ", Placeholders)}.";
        return DeviceLinks.IsHttps(link, filled, out _) ? null : "The address must start with https:// and the name of a website, without a placeholder in the name.";
    }

    /// <summary>The address says nothing about the device: every device opens the same page.</summary>
    public static bool IsSameForAll(string? address) => !string.IsNullOrWhiteSpace(address) && !Placeholders.Any(p => address.Contains(p, StringComparison.Ordinal));

    private static string? Fill(string address, string? serial, string? model)
    {
        if (AddressError(address) is not null) return null;
        var link = address.Trim();
        foreach (var (placeholder, value) in new[] { (SerialPlaceholder, serial), (ModelPlaceholder, model?.Trim()) })
        {
            if (!link.Contains(placeholder, StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(value)) return null;
            link = link.Replace(placeholder, Uri.EscapeDataString(value), StringComparison.Ordinal);
        }
        return link;
    }

    // Twelve characters on older devices, ten on newer ones. Apple announced 8 to 14 for the random numbers it gives since 2021.
    [GeneratedRegex("^[A-Z0-9]{8,14}$")]
    private static partial Regex AppleSerial();

    [GeneratedRegex("^[A-Z0-9]{7}$")]
    private static partial Regex DellServiceTag();

    [GeneratedRegex("^[A-Z0-9]{10,12}$")]
    private static partial Regex HpeSerial();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();
}
