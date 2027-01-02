# Sign-in

Path `/sign-in`. How people sign in to TopFeed, and which people and groups may do so with which role. Everything is set up on this page; a restart is not needed.

There are three ways in, and they work side by side:

| Way in | Password | Second factor | For |
| --- | --- | --- | --- |
| [Local users](#local-users) | In TopFeed | No | The administrator, and people without an account elsewhere |
| Active Directory | The one of Windows, entered on TopFeed's sign-in page | No | People with an account in your domain |
| Entra ID | At Microsoft | As your organisation requires it | People with a Microsoft 365 or Entra ID account |

> [!WARNING]
> **Not tested with a real directory**
>
> Both are tested against stand-ins, not against a domain controller or Microsoft. Try them with an account of each role, and keep the local administrator.

## Local users

The list at the top of the page shows everybody whose password is kept in TopFeed: the built-in administrator and the users you add. Changes in this list apply at once, without **Save**.

1. Select **Add local user**.
2. Enter a user name and a password of at least 12 characters, and select **Add user**.
3. Give the password to the person in a safe way. They can change it on their own [Account page](../install/first-sign-in.md#the-account-page).

A local user you add is a viewer: sees every page and changes nothing. To give someone else administrator rights, use Active Directory or Entra ID. There can be at most 200.

**New password** sets another password, for example when it was forgotten. **Remove** ends the account. Both sign the user out within a minute.

### The administrator stays

The built-in administrator always signs in with the password kept in TopFeed. Its name and password are checked there and never sent to Active Directory or Microsoft, also when somebody there has the same name. Its password is changed on the Account page, by the administrator only. Nothing on this page can switch it off. So there is a way in when a domain controller does not answer, a secret has expired or somebody removed the wrong group.

The same goes for the other local users: a name that exists locally is only checked locally. Somebody in Active Directory with the same short name signs in with the full one, for example `admin@corp.example.ch`.

## Active Directory

1. Create a user for TopFeed, for example `svc-topfeed`, member of Domain Users only. If you read computers from Active Directory already, **Use the connection of ...** takes over the server, the search base, the account and its password from that integration.
2. Switch on **Sign in with Active Directory** and enter one or more domain controllers, the search base (the domain, or the OU with the people and the groups) and the account with its password.
3. Select **Test connection**. TopFeed signs in to every domain controller in the list.
4. Add the people and groups [below](#who-may-sign-in) and save.

On the sign-in page people enter their user name as in Windows: `anna`, `CORP\anna` or `anna@corp.example.ch`.

- **The connection is always encrypted**, with LDAPS (port 636) or StartTLS (port 389), because passwords go over it. The certificate must name the domain controller as you enter it. If it comes from your company CA, upload the root certificate on the [Certificates](./certificates.md) page.
- **TopFeed needs a direct connection** to the domain controller. Sign-in does not go through an [integration proxy](./integration-proxies.md).
- **All domain controllers of the list belong to one domain.** The next one is asked when one does not answer. People of other domains are not found.
- **The password goes to Active Directory and nowhere else.** TopFeed does not store it, and only sends it for people who may sign in. So nobody can use the sign-in page to try the passwords of the whole domain.
- **Wrong passwords** lock the client address for 5 minutes after 5 attempts, as with local accounts. After 4 wrong passwords for one person, from wherever they come, TopFeed does not ask Active Directory about this person for 15 minutes. That keeps a stranger from locking the account there.
- An expired password, or one that has to be changed first, is refused with that reason. Change it in Windows.

## Entra ID

[Entra ID sign-in](../install/entra-id.md) describes the app registration step by step. In short: register an app, enter its tenant ID and client ID here, save.

The client secret is optional. With it you can search people and groups by name, TopFeed asks Microsoft for the groups at the sign-in, and it notices within minutes when somebody leaves a group or is blocked. Without it you enter people and groups by their object ID, and groups only count if Entra ID puts them into the token. Signing in itself never needs the secret: when it expires, people who are in the list themselves still get in.

If `AzureAd__ClientId` is set in the configuration, the page shows those values. They count until you change and save them here.

## Who may sign in

The list names people and groups, each with a role:

| Role | Can do |
| --- | --- |
| Viewer | See every page and change nothing |
| Administrator | Everything, this page included |

1. Under **Add people and groups**, enter a part of the name and select **Search**. In Entra ID the name has to begin with it.
2. Select **Viewer** or **Administrator** next to the person or group.
3. **Save.**

- Groups inside groups count. In Active Directory only security groups do.
- If several entries fit, the higher role counts.
- Entries are kept by their ID, so a renamed person or group stays allowed. The list goes on to show the name as it was.
- **Check a person** says which role somebody gets with the list as it is on the page, and through which group. Use it before you save.
- Whoever is not in the list is refused. In Entra ID, the [app roles](../install/entra-id.md#app-roles-instead-of-the-list) `TopFeed.Admin` and `TopFeed.Viewer` count too.

If a change takes away your own access, the page asks before it saves.

## When a change takes effect

| Change | Effect |
| --- | --- |
| Somebody is removed from the list, or gets another role | At once; open pages notice within a minute |
| Active Directory or Entra ID is switched off | At once; its people are signed out, open pages within a minute |
| Somebody leaves a group, or the account is disabled | After about 5 minutes. For Entra ID only with a client secret, otherwise when the session ends |
| A password is changed or expires in Active Directory | At the next sign-in |

A session lasts 12 hours. In Active Directory it is extended while in use; with Entra ID it ends 12 hours after the sign-in in any case, and signing in again usually needs no password. If a domain controller does not answer, open sessions go on for up to 12 hours.

Changes to this page are in the [audit log](./audit-log.md), without the passwords. Sign-ins and refused attempts are in the log of TopFeed, with the reason.

## When somebody cannot sign in

The sign-in page says the same for a wrong password, an unknown name and a person who is not in the list. Otherwise a stranger could find out who has access. The log of TopFeed says what it was, for example:

- `anna@corp.example.ch tried to sign in with Active Directory, but neither the account nor one of its groups is on the page Sign-in`: add them, or look with **Check a person** which groups TopFeed sees.
- `Wrong password for anna@corp.example.ch`
- `Nobody can sign in with Active Directory right now`, with the reason: select **Test connection**.

If nobody gets in any more, use the local administrator. If its password is lost too, see [I forgot the administrator password](../install/troubleshooting.md#i-forgot-the-administrator-password).
