namespace TopFeed.Web.Components;

/// <summary>Names and explanations of the integration types.</summary>
public static class IntegrationText
{
    public static string Name(IntegrationType t) => t switch
    {
        IntegrationType.PushAgent => "Push agent",
        IntegrationType.ActiveDirectory => "Active Directory",
        IntegrationType.Intune => "Intune",
        IntegrationType.CrowdStrike => "CrowdStrike Falcon",
        IntegrationType.Splashtop => "Splashtop",
        IntegrationType.VCenter => "vCenter",
        IntegrationType.Azure => "Azure",
        IntegrationType.SentinelOne => "SentinelOne",
        IntegrationType.TenableOt => "Tenable OT Security",
        IntegrationType.Lenovo => "Lenovo warranty",
        IntegrationType.Topdesk => "TOPdesk",
        _ => t.ToString(),
    };

    public static string Name(string? t) =>
        string.IsNullOrEmpty(t) ? "-" : Enum.TryParse<IntegrationType>(t, true, out var k) ? Name(k) : t;

    public static string Help(IntegrationType t) => t switch
    {
        IntegrationType.PushAgent => "Devices report themselves with the push agent script. Each agent registers with its own secret; an admin approves new devices.",
        IntegrationType.ActiveDirectory => "Reads computer accounts over LDAP and, if you want, the names in DNS.",
        IntegrationType.Intune => "Reads managed devices from Microsoft Graph.",
        IntegrationType.CrowdStrike => "Reads hosts from the CrowdStrike Falcon API.",
        IntegrationType.Splashtop => "Reads computers from a Splashtop On-Prem gateway or the Splashtop cloud: whether they are still online, and from the gateway's inventory their serial numbers and hardware.",
        IntegrationType.VCenter => "Reads virtual machines and hosts from vCenter. Add one per vCenter.",
        IntegrationType.Azure => "Reads virtual machines from Microsoft Azure. Add one per tenant.",
        IntegrationType.SentinelOne => "Reads agents from the SentinelOne management console.",
        IntegrationType.TenableOt => "Reads assets of the industrial network from Tenable OT Security (formerly Tenable.ot).",
        IntegrationType.Lenovo => "Looks up the warranty of Lenovo devices by their serial number. It finds no devices of its own: it adds the warranty to those the sources report.",
        IntegrationType.Topdesk => "The asset register that TopFeed reads from and writes to.",
        _ => "",
    };
}
