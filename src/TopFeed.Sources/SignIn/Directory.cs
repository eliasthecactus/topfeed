namespace TopFeed.Sources.SignIn;

public enum PrincipalKind { User, Group }

/// <summary>A person or group found in a directory, to choose from.</summary>
/// <param name="Id">What never changes: the SID in Active Directory, the object ID in Entra ID.</param>
/// <param name="Detail">What tells two of the same name apart: the sign-in name, or where a group is.</param>
public sealed record DirectoryHit(PrincipalKind Kind, string Id, string Name, string Detail);

/// <summary>A person as the directory knows them now.</summary>
/// <param name="Login">The name in TopFeed: in the audit log and at the top of the page.</param>
/// <param name="Enabled">False for an account that is disabled or has expired.</param>
/// <param name="Groups">IDs of all security groups, also those the person is in through another group.</param>
public sealed record DirectoryPerson(string Id, string Login, string Name, bool Enabled, IReadOnlySet<string> Groups);

/// <summary>The directory did not answer, or not in a way that can be used. The message is for an administrator.</summary>
public sealed class DirectoryException(string message, Exception? inner = null) : Exception(message, inner);

public enum PasswordCheck { Accepted, Wrong, Unknown, NotAllowed, Refused }

/// <param name="Reason">With <see cref="PasswordCheck.Refused"/>: why, for the person who signs in. The password was right.</param>
public sealed record PasswordAnswer(PasswordCheck Check, DirectoryPerson? Person = null, string? Reason = null);
