# Accounts and access

From agent 1.8 the agent can report who can use the device and how it can be reached. It is off by default, and it takes two switches, because the data says much about a device:

1. **The device** allows it with an option at install, kept until the install command runs again: `-CollectAccess` (or `TOPFEED_COLLECT_ACCESS=1`) on Windows, `--collect-access` on Linux and macOS. On the Agent deployment page, step 4, the switch "Collect accounts and access" adds it to the commands and downloads. `-CollectAccess:$false` / `--no-collect-access` switches it off with an update by hand.
2. **TopFeed** takes the data only while "Take accounts and access from the agents" is on (Agent deployment page, tab "Schedule and updates", section "Accounts and access"). The check-in answer tells the agents, so they do not even collect it otherwise, and a report that brings it anyway is stripped before it is stored. Switching it off removes the data of each device with its next report.

What the agent sends:

| Part | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Local accounts | All local accounts: enabled, full name, last logon, password last set, password never expires, SID | Accounts with UID 0 and from `UID_MIN` to `UID_MAX` of `/etc/login.defs` (not `nobody`): can log on, full name, last logon, password last set and expiry, UID | Accounts with a UID from 500 (and root): can log on, full name, last logon, password last set, UID |
| Groups that give rights | Administrators, Remote Desktop Users, Remote Management Users (found by their SID, in every language) | sudo, wheel, admin | admin, the groups that may use Remote Login and Screen Sharing |
| User profiles | Profiles of domain and Entra ID users with folder, last used and whether signed in | Folders in `/home` with their owner and the last logon | Folders in `/Users` with their owner and the last logon |
| SSH keys | `.ssh\authorized_keys` in each profile, `administrators_authorized_keys` | The files of `AuthorizedKeysFile` of each account | The files of `AuthorizedKeysFile` of each account |
| Remote access | Remote Desktop on, with Network Level Authentication, port; OpenSSH server, its port and whether it takes passwords and root; WinRM; firewall per profile | SSH server running or enabled, port, passwords, root login; firewall (firewalld or ufw) | Remote Login (SSH) with the same settings, Screen Sharing, Remote Management, the application firewall |

Of an SSH key the agent sends its type, size, SHA-256 fingerprint, comment and options (such as `from="..."`), never the key itself. No password or password hash leaves the device.

Where TopFeed shows it:

- The device page has the tab "Accounts and access" with all of it, and the "Push agent" section says whether the device collects it.
- Remote Desktop, NLA and its port, SSH server, passwords, root login and port, WinRM, firewall, Screen Sharing, Remote Management, the number of local accounts that can log on, the local administrators and the number of SSH keys are [fields](../admin/fields.md): map them to TOPdesk and filter them in [Explore](../guide/explore.md) (group "Accounts and access"). A value the agent could not tell is no value, not "no".
- The [card inside TOPdesk](../admin/topdesk-card.md#remote-access-and-firewall) shows remote access and firewall, but only when an admin switches that on. It never shows accounts, groups, profiles or SSH keys.
- Optionally a grid on the asset lists the local accounts (TOPdesk mapping page, special field "Local accounts"). It holds no last logon, so it is written only when an account, its rights or its password settings change.

Limits and notes:

- At most 500 entries per list and 50 SSH keys per account; a longer list is cut and the tab says so. Texts are cut at 255 characters.
- What the agent cannot read is listed on the tab, the rest is sent anyway. Without root on Linux, `/etc/shadow` cannot be read: the password dates and expiry are missing.
- A file of SSH keys is read only when it is a real file (no symlink or junction) of at most 1 MB.
- Linux: the sudoers files are not read, only the groups above. Other firewalls than firewalld and ufw are not recognized (no value). The SSH settings come from `sshd -T` when the agent runs as root, else from `sshd_config` and its `Include` files.
- macOS: the last logon comes from `last`, which keeps only some weeks. Password expiry is not known.
- Windows: the OpenSSH server's settings come from `%ProgramData%\ssh\sshd_config`. A domain account in Administrators is listed under its domain name (`CORP\Domain Admins`); its members are not resolved.
