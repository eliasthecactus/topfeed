using System.Security.Cryptography;
using System.Text;
using TopFeed.Core.Model;

namespace TopFeed.Core.Reconciliation;

/// <summary>One row of the "local accounts" grid on a hardware asset, as the texts TOPdesk shows.</summary>
public sealed record AccountRow(string Account, string? FullName, string? CanLogOn, string? Administrator, string? PasswordNeverExpires, string? PasswordSet);

/// <summary>
/// Builds the grid that lists the local accounts of a device on its asset, from the push agent's accounts and access.
/// The last logon is left out: it changes with every logon, and the grid would be written each time. The device page
/// shows it.
/// </summary>
public static class AccountsGrid
{
    /// <summary>The columns that tell the rows apart: a row whose other values change is updated, not replaced.</summary>
    public static readonly IReadOnlyList<string> RowKey = ["account"];

    /// <summary>Administrators first, then by name.</summary>
    public static IReadOnlyList<AccountRow> Rows(AccessReport? access) =>
        access is null ? [] : access.Accounts.OrderByDescending(a => a.Admin).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AccountRow(a.Name, a.FullName, YesNo(a.Enabled), a.Admin ? "Yes" : "No", YesNo(a.PasswordNeverExpires),
                a.PasswordLastSet?.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))).ToList();

    private static string? YesNo(bool? v) => v switch { true => "Yes", false => "No", null => null };

    public static IReadOnlyDictionary<string, string?> ToTopdesk(AccountRow r) => new Dictionary<string, string?>
    {
        ["account"] = r.Account, ["full_name"] = r.FullName, ["can_log_on"] = r.CanLogOn, ["administrator"] = r.Administrator,
        ["password_never_expires"] = r.PasswordNeverExpires, ["password_set"] = r.PasswordSet,
    };

    public static string Hash(string gridFieldId, IReadOnlyList<AccountRow> rows)
    {
        var text = gridFieldId + "\n" + string.Join("\n", rows.Select(r => string.Join("\u001f", r.Account, r.FullName, r.CanLogOn, r.Administrator, r.PasswordNeverExpires, r.PasswordSet)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}
