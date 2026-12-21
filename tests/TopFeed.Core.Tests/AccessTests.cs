using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;

namespace TopFeed.Core.Tests;

/// <summary>Accounts and access of a device (push agent 1.8): what is kept, which fields it gives, the grid in TOPdesk.</summary>
public class AccessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

    private static LocalAccount Account(string name, bool? enabled = true, bool admin = false, DateTimeOffset? logon = null) =>
        new(name, null, enabled, admin, logon, null, null, null);

    private static AccessReport Report(RemoteAccess remote, IReadOnlyList<LocalAccount>? accounts = null, IReadOnlyList<LocalGroup>? groups = null) =>
        AccessReport.Clean(new AccessReport(accounts ?? [], groups ?? [], [], [], remote));

    [Fact]
    public void Lists_are_cut_at_their_limits_and_then_not_complete()
    {
        var keys = Enumerable.Range(0, AccessReport.MaxKeysPerUser + 3).Select(i => new SshKey("alice", null, "ssh-ed25519", 256, $"SHA256:{i}", null, null))
            .Append(new SshKey(" bob ", null, "", null, "SHA256:bob", null, null)).Append(new SshKey("carol", null, "ssh-rsa", 2048, "  ", null, null));
        var many = Enumerable.Range(0, AccessReport.MaxItems + 1).Select(i => Account($"user{i}"));
        var r = AccessReport.Clean(new AccessReport([.. many, Account("  ")], [new LocalGroup("sudo", true, ["alice", "ALICE", " ", "bob"])], [], [.. keys], new RemoteAccess(),
            Unread: ["local accounts: access denied", "local accounts: access denied", " "]));

        Assert.False(r.Complete);
        Assert.Equal(AccessReport.MaxItems, r.Accounts.Count);
        Assert.Equal(["alice", "bob"], r.Groups[0].Members);
        Assert.Equal(AccessReport.MaxKeysPerUser, r.SshKeys.Count(k => k.User == "alice"));
        // Without a fingerprint a key is left out; without a type it is "unknown"; names are trimmed.
        Assert.Equal(("bob", "unknown"), r.SshKeys.Where(k => k.User == "bob").Select(k => (k.User, k.Type)).Single());
        Assert.DoesNotContain(r.SshKeys, k => k.User == "carol");
        Assert.Equal(["local accounts: access denied"], r.Unread);

        var small = AccessReport.Clean(new AccessReport([Account("root")], [], [], [], new RemoteAccess()));
        Assert.True(small.Complete);
        Assert.Null(small.Unread);
    }

    [Fact]
    public void Remote_access_gives_fields_and_the_details_only_of_what_is_on()
    {
        static Dictionary<string, string> Fields(AccessReport r) => r.Fields().ToDictionary(f => f.Key, f => f.Value);

        var windows = Fields(Report(new RemoteAccess(Rdp: true, RdpNla: false, RdpPort: 3390, SshServer: false, SshPasswordLogin: true, SshPort: 22, Winrm: true, FirewallEnabled: false),
            [Account("Administrator", enabled: false, admin: true), Account("support", admin: true), Account("Guest", enabled: false)],
            [new LocalGroup("Administrators", true, ["PC01\\support", "CORP\\Domain Admins", "PC01\\Administrator"]), new LocalGroup("Remote Desktop Users", false, ["CORP\\helpdesk"])]));
        Assert.Equal(new Dictionary<string, string>
        {
            [FieldKeys.RdpEnabled] = "true", [FieldKeys.RdpNla] = "false", [FieldKeys.RdpPort] = "3390", [FieldKeys.SshServer] = "false",
            [FieldKeys.WinrmEnabled] = "true", [FieldKeys.FirewallEnabled] = "false", [FieldKeys.LocalAccounts] = "1",
            [FieldKeys.LocalAdmins] = "CORP\\Domain Admins, PC01\\Administrator, PC01\\support", [FieldKeys.SshKeys] = "0",
        }, windows);

        // Remote Desktop off: no NLA or port. SSH on: its settings. What the agent could not tell is no field.
        var linux = Fields(Report(new RemoteAccess(Rdp: false, RdpNla: true, RdpPort: 3389, SshServer: true, SshPasswordLogin: false, SshRootLogin: "prohibit-password", SshPort: 2222)));
        Assert.Equal(new Dictionary<string, string>
        {
            [FieldKeys.RdpEnabled] = "false", [FieldKeys.SshServer] = "true", [FieldKeys.SshPasswordLogin] = "false",
            [FieldKeys.SshRootLogin] = "prohibit-password", [FieldKeys.SshPort] = "2222", [FieldKeys.SshKeys] = "0",
        }, linux);
    }

    [Fact]
    public void A_long_list_of_administrators_is_cut_between_two_names()
    {
        var members = Enumerable.Range(0, 200).Select(i => $"CORP\\administrator-{i:000}").ToList();
        var admins = Report(new RemoteAccess(), groups: [new LocalGroup("Administrators", true, members), new LocalGroup("Users", false, ["CORP\\someone"])]).Admins();
        Assert.True(admins.Length <= AccessReport.MaxFieldText);
        Assert.Matches(@"administrator-\d{3}, \.\.\.$", admins); // a whole name, then the mark
        Assert.StartsWith("CORP\\administrator-000, CORP\\administrator-001", admins);
        Assert.DoesNotContain("someone", admins);
        Assert.Equal("", Report(new RemoteAccess()).Admins());
    }

    [Fact]
    public void The_accounts_grid_lists_administrators_first_and_a_logon_changes_nothing()
    {
        var before = Report(new RemoteAccess(), [Account("zoe", logon: Now), Account("Guest", enabled: false), new LocalAccount("admin", "Local Admin", true, true, Now, Now.AddDays(-40), true, "500")]);
        var rows = AccountsGrid.Rows(before);
        Assert.Equal(["admin", "Guest", "zoe"], rows.Select(r => r.Account));
        Assert.Equal(new Dictionary<string, string?>
        {
            ["account"] = "admin", ["full_name"] = "Local Admin", ["can_log_on"] = "Yes", ["administrator"] = "Yes", ["password_never_expires"] = "Yes", ["password_set"] = "2026-11-11",
        }, AccountsGrid.ToTopdesk(rows[0]));
        Assert.Equal((("No"), (string?)null), (AccountsGrid.ToTopdesk(rows[1])["can_log_on"], AccountsGrid.ToTopdesk(rows[1])["password_never_expires"]));

        var later = before with { Accounts = before.Accounts.Select(a => a with { LastLogon = Now.AddDays(3) }).ToList() };
        Assert.Equal(AccountsGrid.Hash("grid", rows), AccountsGrid.Hash("grid", AccountsGrid.Rows(later)));
        var promoted = before with { Accounts = before.Accounts.Select(a => a.Name == "zoe" ? a with { Admin = true } : a).ToList() };
        Assert.NotEqual(AccountsGrid.Hash("grid", rows), AccountsGrid.Hash("grid", AccountsGrid.Rows(promoted)));
        Assert.Empty(AccountsGrid.Rows(null));
    }
}
