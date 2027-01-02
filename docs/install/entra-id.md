# Entra ID sign-in

With Entra ID the sign-in page also shows "Sign in with Microsoft". People sign in there with the second factor and the rules your organisation requires. Local accounts go on to work.

> [!WARNING]
> **Not tested with a real tenant**
>
> Sign-in, groups, roles and sign-out are tested against a stand-in for Entra ID, not against Microsoft. Verify them in your environment, and keep the local administrator.

## The app registration

In the [Microsoft Entra admin center](https://entra.microsoft.com), as at least a Cloud Application Administrator:

1. **Entra ID > App registrations > New registration**. Name: for example `TopFeed`. Supported account types: **Accounts in this organizational directory only**.
2. Redirect URI: platform **Web**, `https://<domain>/signin-oidc`. The page Sign-in in TopFeed shows the address to copy.
3. Under **Authentication**, "Implicit grant and hybrid flows", tick **ID tokens**. Leave "Access tokens" off. Without it Microsoft refuses the sign-in with the error AADSTS700054.
4. Copy the directory (tenant) ID and the application (client) ID from the **Overview**.

To search people and groups by name in TopFeed (recommended):

5. **API permissions > Add a permission > Microsoft Graph > Application permissions**: `User.Read.All` and `GroupMember.Read.All`. Then **Grant admin consent**. TopFeed only reads names, whether an account is enabled, and who is in which group.
6. **Certificates & secrets > New client secret**. Copy its **Value**, not its ID. Note when it expires: after that, people who are allowed through a group cannot sign in with Microsoft any more until you enter a new one.

## In TopFeed

1. Open **Sign-in** under System, as the local administrator.
2. Switch on **Sign in with Microsoft (Entra ID)**, enter the tenant ID, the client ID and the client secret, and select **Test**.
3. Add people and groups with their role, see [Who may sign in](../admin/sign-in.md#who-may-sign-in). **Save.**
4. Sign in with Microsoft in a private browser window. Your own window stays signed in meanwhile.

If a sign-in is cancelled or refused by Microsoft, TopFeed shows the page "Sign-in failed" and writes the reason to its log. If Microsoft knows the person but TopFeed has no role for them, it says "Access denied".

Signing out of TopFeed also ends the session at Microsoft. A sign-out in another Microsoft application does not end the one in TopFeed, so a front-channel logout URL has no effect.

## Without a client secret

Signing in works without one. Two things are different:

- You add people and groups by their object ID. It is on the overview page of the user or group in Entra ID.
- Groups only count if Entra ID puts them into the token: in the app registration, **Token configuration > Add groups claim > Security groups**. For somebody in more than 200 groups Microsoft leaves them out. Then use a client secret or an app role.

A group somebody leaves, or an account you block, then counts when the session ends, at most 12 hours after the sign-in.

## App roles instead of the list

If you prefer to give access in Entra ID itself, use app roles. They work next to the list, and the higher role counts.

1. In the app registration, under **App roles**, create two roles for users and groups with the values `TopFeed.Admin` and `TopFeed.Viewer`.
2. In the **enterprise application**, assign users or groups to the roles. Nested groups are not resolved here: assign the group that contains the users directly.

"Assignment required" in the enterprise application keeps everybody else out at Microsoft already. People from the list in TopFeed then need an assignment too.

TopFeed reads app roles only at the sign-in, so one you take away counts when the session ends.

## In the configuration

An installation that has set `AzureAd__TenantId` and `AzureAd__ClientId` goes on to work without a change. The page Sign-in shows these values, and once you change and save them there, the saved ones count.

To switch the local accounts off, set `LocalAdmin__Enabled=false`. This is only possible in the configuration, and there is then no way in when Entra ID or Active Directory does not work. TopFeed does not start with it unless one of the two is set up.

## Looking at demo data

To look at the application with demo data, set these and start:

```ini
ASPNETCORE_ENVIRONMENT=Development
Seed__Demo=true
```

In Development every visitor is signed in as an admin without a password, and built-in HTTPS is off: the application listens on plain HTTP only, so open `http://127.0.0.1:8080` on the host. **Never expose such an instance to a network you do not control**, and switch back to `Production` and `Seed__Demo=false` afterwards.
