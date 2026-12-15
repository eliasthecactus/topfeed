using TopFeed.Core.Model;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.ActiveDirectory;

/// <summary>Plain view of one computer object, decoupled from the LDAP library.</summary>
public sealed record AdComputer(
    string DistinguishedName,
    byte[]? ObjectGuid,
    string? Cn,
    string? DnsHostName,
    string? OperatingSystem,
    string? OperatingSystemVersion,
    string? LastLogonTimestamp,
    string? PwdLastSet,
    string? UserAccountControl,
    string? WhenChanged,
    string? Description = null);

public static class AdMapper
{
    /// <summary>The only attributes requested. LAPS (ms-Mcs-AdmPwd, msLAPS-*) and BitLocker objects are never read.</summary>
    public static readonly string[] Attributes =
    [
        "objectGUID", "cn", "dNSHostName", "operatingSystem", "operatingSystemVersion",
        "lastLogonTimestamp", "pwdLastSet", "userAccountControl", "distinguishedName", "whenChanged", "description",
    ];

    public static SourceRecord? Map(string integrationId, AdComputer c)
    {
        var guid = AdConvert.ObjectGuid(c.ObjectGuid);
        if (guid is null) return null;
        var lastSeen = AdConvert.Max(AdConvert.FileTime(c.LastLogonTimestamp), AdConvert.FileTime(c.PwdLastSet));
        var hostname = c.DnsHostName ?? c.Cn;
        var fields = new FieldBag(lastSeen)
            .Set(FieldKeys.Hostname, hostname)
            .Set(FieldKeys.OsName, c.OperatingSystem)
            .Set(FieldKeys.OsVersion, c.OperatingSystemVersion)
            .Set(FieldKeys.OuPath, AdConvert.OuPath(c.DistinguishedName))
            .Set(FieldKeys.Domain, AdConvert.Domain(c.DistinguishedName))
            .SetText(FieldKeys.Description, c.Description);
        return new SourceRecord
        {
            Source = SourceKind.ActiveDirectory,
            IntegrationId = integrationId,
            RecordId = guid,
            LastSeen = lastSeen,
            Ids = new Identifiers { AdObjectGuid = guid, Hostname = hostname },
            Fields = fields.Build(),
            Disabled = AdConvert.IsDisabled(c.UserAccountControl)
                ? new DisableSignal("computer account disabled in AD", AdConvert.GeneralizedTime(c.WhenChanged))
                : null,
        };
    }
}
