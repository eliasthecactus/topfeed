using TopFeed.Sources.SignIn;

namespace TopFeed.Infrastructure.Sync;

public enum SignInSource { ActiveDirectory, EntraId }

/// <summary>In order: with several that fit, the highest counts.</summary>
public enum SignInRole { Viewer, Admin }

/// <summary>
/// Who may sign in beside the local accounts (page Sign-in): the connection to Active Directory, the app registration in
/// Entra ID, and the people and groups with their role. The local administrator is not part of it and cannot be switched off here.
/// </summary>
public sealed record SignInConfig
{
    public const int MaxAllowed = 500;
    public ActiveDirectorySignInConfig ActiveDirectory { get; init; } = new();
    /// <summary>Null as long as nobody saved the page: then what the configuration says (AzureAd:TenantId, AzureAd:ClientId) counts.</summary>
    public EntraSignInConfig? EntraId { get; init; }
    public List<AllowedPrincipal> Allowed { get; init; } = [];

    /// <summary>The role somebody has through the list, themselves or through one of their groups. Null: none.</summary>
    public SignInRole? RoleOf(SignInSource source, DirectoryPerson person) => Allowed
        .Where(a => a.Source == source && (a.Kind == PrincipalKind.User ? string.Equals(a.Id, person.Id, StringComparison.OrdinalIgnoreCase) : person.Groups.Contains(a.Id)))
        .Max(a => (SignInRole?)a.Role);
}

public sealed record ActiveDirectorySignInConfig
{
    public bool Enabled { get; init; }
    /// <summary>Domain controllers of one domain. The next one is asked when one does not answer.</summary>
    public List<string> Servers { get; init; } = [];
    /// <summary>StartTLS instead of LDAPS. Without encryption is not possible: the passwords of people go over the connection.</summary>
    public bool StartTls { get; init; }
    /// <summary>0: the standard port.</summary>
    public int Port { get; init; }
    public string BaseDn { get; init; } = "";
    public string BindDn { get; init; } = "";
    /// <summary>Protected with Data Protection; never returned to the browser.</summary>
    public string? PasswordProtected { get; init; }
}

public sealed record EntraSignInConfig
{
    public bool Enabled { get; init; }
    public string TenantId { get; init; } = "";
    public string ClientId { get; init; } = "";
    /// <summary>Only to choose people and groups in TopFeed. Protected with Data Protection; never returned to the browser.</summary>
    public string? SecretProtected { get; init; }
}

/// <summary>Somebody who may sign in, or a group of people.</summary>
public sealed record AllowedPrincipal
{
    public SignInSource Source { get; init; }
    public PrincipalKind Kind { get; init; }
    /// <summary>SID in Active Directory, object ID in Entra ID: renaming changes nothing.</summary>
    public string Id { get; init; } = "";
    /// <summary>Name and detail as they were when the entry was added, for the page.</summary>
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public SignInRole Role { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public string AddedBy { get; init; } = "";
}
