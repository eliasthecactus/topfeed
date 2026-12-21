namespace TopFeed.Core.Model;

/// <summary>
/// Who can use a device and how it can be reached: local accounts, the members of the groups that give rights, the
/// user profiles, the SSH keys that may log on and the remote access settings. Collected by the push agent (1.8 and
/// later) when the device and TopFeed both allow it.
/// </summary>
/// <param name="Complete">False when a list was cut at its limit (<see cref="AccessReport.MaxItems"/>).</param>
/// <param name="Unread">What the agent could not read, in its own words (for example "local accounts: access denied").</param>
public sealed record AccessReport(
    IReadOnlyList<LocalAccount> Accounts,
    IReadOnlyList<LocalGroup> Groups,
    IReadOnlyList<UserProfile> Profiles,
    IReadOnlyList<SshKey> SshKeys,
    RemoteAccess Remote,
    bool Complete = true,
    IReadOnlyList<string>? Unread = null)
{
    public const int MaxItems = 500, MaxKeysPerUser = 50, MaxText = 255, MaxOptions = 500, MaxUnread = 20;
    /// <summary>The longest list of names a field holds (<see cref="FieldKeys.LocalAdmins"/>).</summary>
    public const int MaxFieldText = 1000;

    /// <summary>
    /// The report as it is kept: texts trimmed and cut, empty names left out, lists cut at their limits (then not
    /// complete), at most <see cref="MaxKeysPerUser"/> keys per account.
    /// </summary>
    public static AccessReport Clean(AccessReport r)
    {
        var complete = r.Complete;
        List<T> Cap<T>(IEnumerable<T> items)
        {
            var list = items.Take(MaxItems + 1).ToList();
            if (list.Count <= MaxItems) return list;
            complete = false;
            return list.Take(MaxItems).ToList();
        }
        var accounts = Cap((r.Accounts ?? []).Where(a => Text(a?.Name) is not null).Select(a => a with
        {
            Name = Text(a.Name)!, FullName = Text(a.FullName), Id = Text(a.Id, 100),
        }));
        var groups = Cap((r.Groups ?? []).Where(g => Text(g?.Name) is not null).Select(g => g with
        {
            Name = Text(g.Name)!, Members = Cap((g.Members ?? []).Select(m => Text(m)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)),
        }));
        var profiles = Cap((r.Profiles ?? []).Where(p => Text(p?.User) is not null || Text(p?.Path) is not null).Select(p => p with
        {
            User = Text(p.User) ?? Text(p.Path)!, Path = Text(p.Path, 260),
        }));
        var keys = new List<SshKey>();
        foreach (var byUser in (r.SshKeys ?? []).Where(k => Text(k?.Fingerprint) is not null).GroupBy(k => Text(k.User) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var mine = byUser.ToList();
            if (mine.Count > MaxKeysPerUser) complete = false;
            keys.AddRange(mine.Take(MaxKeysPerUser).Select(k => k with
            {
                User = byUser.Key, File = Text(k.File, 260), Type = Text(k.Type, 60) ?? "unknown", Fingerprint = Text(k.Fingerprint, 100)!,
                Comment = Text(k.Comment), Options = Text(k.Options, MaxOptions),
            }));
        }
        var unread = (r.Unread ?? []).Select(u => Text(u, 300)).OfType<string>().Distinct().Take(MaxUnread).ToList();
        return new AccessReport(accounts, groups, profiles, Cap(keys), r.Remote ?? new RemoteAccess(), complete, unread.Count == 0 ? null : unread);
    }

    /// <summary>
    /// The values that are fields of the device, so they can be mapped to TOPdesk and filtered in Explore. A value the
    /// agent could not read is left out.
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> Fields()
    {
        var x = Remote;
        static string B(bool b) => b ? "true" : "false";
        if (x.Rdp is { } rdp) yield return new(FieldKeys.RdpEnabled, B(rdp));
        if (x.Rdp == true && x.RdpNla is { } nla) yield return new(FieldKeys.RdpNla, B(nla));
        if (x.Rdp == true && x.RdpPort is { } rdpPort) yield return new(FieldKeys.RdpPort, rdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (x.SshServer is { } ssh) yield return new(FieldKeys.SshServer, B(ssh));
        if (x.SshServer == true)
        {
            if (x.SshPasswordLogin is { } pw) yield return new(FieldKeys.SshPasswordLogin, B(pw));
            if (x.SshRootLogin is { } root) yield return new(FieldKeys.SshRootLogin, root);
            if (x.SshPort is { } sshPort) yield return new(FieldKeys.SshPort, sshPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (x.Winrm is { } winrm) yield return new(FieldKeys.WinrmEnabled, B(winrm));
        if (x.FirewallEnabled is { } fw) yield return new(FieldKeys.FirewallEnabled, B(fw));
        if (x.ScreenSharing is { } screen) yield return new(FieldKeys.ScreenSharing, B(screen));
        if (x.RemoteManagement is { } ard) yield return new(FieldKeys.RemoteManagement, B(ard));
        if (Accounts.Count > 0) yield return new(FieldKeys.LocalAccounts, Accounts.Count(a => a.Enabled != false).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (Admins() is { Length: > 0 } admins) yield return new(FieldKeys.LocalAdmins, admins);
        yield return new(FieldKeys.SshKeys, SshKeys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The members of the groups that make an administrator as the device names them, sorted, comma-separated, cut at
    /// <see cref="MaxFieldText"/>. Root, an administrator on every Linux and macOS device, is only named where a group lists it.
    /// </summary>
    public string Admins()
    {
        var names = Groups.Where(g => g.Admin).SelectMany(g => g.Members)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var text = string.Join(", ", names);
        if (text.Length <= MaxFieldText) return text;
        var cut = text.LastIndexOf(", ", MaxFieldText - 5, StringComparison.Ordinal);
        return text[..(cut > 0 ? cut : MaxFieldText - 5)] + ", ...";
    }

    private static string? Text(string? s, int max = MaxText)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        return t.Length <= max ? t : t[..max];
    }
}

/// <param name="Admin">Has administrator rights: member of Administrators (Windows), of sudo, wheel or admin, or UID 0.</param>
/// <param name="Enabled">Can log on. Windows: the account is enabled. Linux and macOS: not expired or disabled, and its shell is not nologin or false.</param>
/// <param name="PasswordNeverExpires">Null when unknown, for example on macOS.</param>
/// <param name="Id">SID on Windows, UID on Linux and macOS.</param>
public sealed record LocalAccount(string Name, string? FullName, bool? Enabled, bool Admin, DateTimeOffset? LastLogon,
    DateTimeOffset? PasswordLastSet, bool? PasswordNeverExpires, string? Id);

/// <param name="Admin">Its members have administrator rights.</param>
/// <param name="Members">As the device names them: "PC01\admin", "CONTOSO\Domain Admins", a SID that no longer resolves.</param>
public sealed record LocalGroup(string Name, bool Admin, IReadOnlyList<string> Members);

/// <summary>A user profile on the device: someone who logged on to it.</summary>
/// <param name="Loaded">Signed in at the time of the report (Windows).</param>
public sealed record UserProfile(string User, string? Path, DateTimeOffset? LastUsed, bool? Loaded = null);

/// <summary>A public key that may log on over SSH. TopFeed gets its fingerprint, never the key itself.</summary>
/// <param name="User">The account whose file lists it; "administrators" for administrators_authorized_keys on Windows.</param>
/// <param name="Options">What stands before the key in the file, such as from="..." or command="...".</param>
public sealed record SshKey(string User, string? File, string Type, int? Bits, string Fingerprint, string? Comment, string? Options);

/// <summary>How the device can be reached. Null wherever the agent could not tell or the platform has no such thing.</summary>
/// <param name="SshServer">An SSH server runs or starts with the device (Remote Login on macOS).</param>
/// <param name="SshPasswordLogin">The SSH server accepts passwords (also through keyboard-interactive with PAM).</param>
/// <param name="SshRootLogin">PermitRootLogin as the SSH server applies it: yes, no, prohibit-password, forced-commands-only.</param>
/// <param name="FirewallEnabled">Windows: on in every profile. macOS: the application firewall. Linux: firewalld or ufw active.</param>
/// <param name="FirewallProfilesOff">Windows: the profiles in which the firewall is off.</param>
public sealed record RemoteAccess(
    bool? Rdp = null, bool? RdpNla = null, int? RdpPort = null,
    bool? SshServer = null, bool? SshRunning = null, bool? SshPasswordLogin = null, string? SshRootLogin = null, int? SshPort = null,
    bool? Winrm = null, bool? FirewallEnabled = null, IReadOnlyList<string>? FirewallProfilesOff = null,
    bool? ScreenSharing = null, bool? RemoteManagement = null);
