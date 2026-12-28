using System.Text.RegularExpressions;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

internal sealed record VCenterSettings(Uri BaseUri, string User, string Password, bool ValidateCertificate, bool HostHardwareViaSoap, bool IncludeNotes, Regex? ExcludeVmName, int Parallelism)
{
    public const string DefaultExclude = "^vCLS";

    public static IReadOnlyList<SettingDescriptor> Descriptors { get; } =
    [
        new("baseUrl", "vCenter URL", Placeholder: "https://vcenter.corp.example.ch"),
        new("username", "User (read-only role)", Placeholder: "svc-topfeed@vsphere.local"),
        new("password", "Password", IsSecret: true),
        new("validateCertificate", "Validate TLS certificate", Required: false, Placeholder: "true"),
        new("hostHardwareViaSoap", "Read ESXi serial/vendor/model via SOAP (vim25)", Required: false, Placeholder: "false"),
        new("includeNotes", "Import notes of virtual machines as description", Required: false,
            Help: "The notes from the summary page of the VM. If \"Description\" is mapped to TOPdesk, they can replace the text from Active Directory there; map \"Descriptions of all sources\" to have both. Read through SOAP (vim25) with the same user.",
            Options: [new("false", "Off"), new("true", "On")]),
        new("excludeVmNameRegex", "Exclude VMs by name (regex)", Required: false, Placeholder: DefaultExclude),
        new("parallelism", "Parallel VM requests", Required: false, Placeholder: "4"),
    ];

    public static VCenterSettings From(IntegrationConfig c)
    {
        var exclude = c.Settings.TryGetValue("excludeVmNameRegex", out var e) ? e : DefaultExclude;
        return new VCenterSettings(
            SettingsExtensions.BaseUri(c.RequiredSetting("baseUrl")),
            c.RequiredSetting("username"),
            c.RequiredSecret("password"),
            c.Flag("validateCertificate", true),
            c.Flag("hostHardwareViaSoap", false),
            c.Flag("includeNotes", false),
            string.IsNullOrWhiteSpace(exclude) ? null : new Regex(exclude, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)),
            Math.Clamp(c.Int("parallelism", 4), 1, 16));
    }
}
