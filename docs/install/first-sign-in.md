# First sign-in and administrator

TopFeed has one local administrator. You choose the user name and password at the first start. Further people sign in through [Entra ID](./entra-id.md).

## First start: the administrator

A fresh installation has no user. The first person who opens the address chooses the password of the local administrator.

1. Start the container.
2. Open `https://<server>/` within **5 minutes**. Every page leads to the setup form, which shows the time left.
3. Choose a user name (default `admin`) and a password of at least 12 characters. You are signed in right away.

If the 5 minutes pass without that, the setup page says so and no longer accepts a password. Restart the container (`docker restart topfeed`) to get a new 5 minutes. The log shows the deadline at start.

> [!CAUTION]
> **Start it on a network you trust**
>
> During the setup time, anyone who can reach the port can claim the administrator. Start a fresh installation on a trusted network and do the setup at once. The time limit exists so that a forgotten, never set up installation cannot be taken over later.

| Task | How |
| --- | --- |
| Change the password | Select your user name in the header, then "Change password". |
| Sign out | Same page. |
| Forgotten password | Start once with `LocalAdmin__Reset=true`. The account is removed and the setup form opens again. Remove the setting afterwards, or every start removes the account. |
| Other setup time | `LocalAdmin__SetupWindowMinutes` (1 to 60, default 5). |
| Create the administrator without a browser | Set `LocalAdmin__Password` (at least 12 characters), or `LocalAdmin__PasswordFile` with the path of a container secret, and optionally `LocalAdmin__Username` (default `admin`). The account is created at the first start and the setup page is not needed. The setting is ignored once an administrator exists. Change the password after the first sign-in and remove the setting. |

After 5 failed sign-ins in a row from one client address, sign-in from that address is locked for 5 minutes. Changing the password ends all sessions of the account, including your own: sign in again with the new password.

## The sign-in page

- **First start.** While no administrator exists, every address leads to the setup form at `/setup`. Choose the user name and the password there within 5 minutes after the start.
- **Sign-in** is at `/login` with the user name and password of the local administrator. If Entra ID is configured, the page also offers "Sign in with Microsoft".
- After 5 failed attempts in a row, sign-in is locked for 5 minutes.

## The Account page

Path `/account`, reached through the user name in the header.

- **Change password** for the local administrator: current password, new password twice, at least 12 characters. The change ends all sessions of the account, including this one: the page goes to the sign-in form. Users signed in through Entra ID change their password there.
- **Sign out.** For an Entra ID user this also signs out at Microsoft.
