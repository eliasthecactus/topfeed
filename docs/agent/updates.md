# Updating the agent

The Agent deployment page shows which script version the server hands out and how many agents run an older one. There are three ways to update:

| Way | How |
| --- | --- |
| By hand on the device | Windows (elevated): `& "$env:ProgramData\TopFeed\topfeed-agent.ps1" -Update`, or the install command again. Linux: `sudo bash /usr/local/lib/topfeed/topfeed-agent.sh --update`. macOS: `sudo bash '/Library/Application Support/TopFeed/topfeed-agent.sh' --update`. |
| For one device from TopFeed | Device page, "Update the agent". The agent updates itself at its next check-in. Only devices that allow it (see below). |
| For all devices | Agent deployment page, "Update older agents automatically". Every agent older than the server's script that allows it updates itself at its next check-in. |

An automatic update that fails is not tried again at every check-in. The agent remembers the version and tries it again 24 hours later; the reason is in the agent's log on the device (the check-in has no field for it, so TopFeed does not show it). An update by hand tries at once.

## Allowing updates from TopFeed

From agent 1.5 the device decides whether TopFeed may start an update. It is off by default; install with `-AllowUpdate` / `--allow-update` (or `TOPFEED_ALLOW_UPDATE=1`, or the switch "Allow updates started by TopFeed" on the Agent deployment page, step 4) to allow it. Without it the agent tells in its log that a newer version is available, and only the update command on the device replaces it. The device page shows the setting under "Updates from TopFeed".

The setting is part of the installation: `-Install` / `--install` writes it, and only the next install changes it. An update keeps it. Agents installed before 1.5 allowed updates from TopFeed; when one of them updates itself to 1.5, updates stay allowed and the configuration now says so. To switch off, run the install command without the option, or update by hand with `-AllowUpdate:$false` / `--no-allow-update`.

The update downloads the script from the address the agent uses and checks it: TopFeed's signature (agents from 1.4, see below), a valid TopFeed agent script (version line, syntax) and a version that is not older than the running one. Then it installs the script again with the same settings: server, report interval, certificate setting and software option. The registration, the `custom.d` folder and the other addresses stay. The new script then sends a full report at once, so TopFeed shows the new version right away.

The device page shows under "Replaces itself" whether an agent can update itself and how it checks the download.

> [!WARNING]
> **Agents before 1.4 that skip the certificate check**
>
> An agent before 1.4 installed with `-Insecure` / `--insecure` never replaces itself on its own: without TopFeed's signature it cannot tell the real server from someone pretending to be it, and the script runs as SYSTEM or root. Run the install command on those devices once more; from 1.4 on they update themselves.

Agents before 1.3 do not know `-Update` / `--update`. Run the install command from the Agent deployment page on the device again: it replaces the script and keeps the registration.

> [!WARNING]
> **Windows agents 1.5 to 1.6.2 without extensions allowed**
>
> On Windows these agents cannot update themselves: the update stops with "The update did not complete; the previous script stays installed" and nothing above it. The old script started the new one with `-AllowExtensions:$false` (or `-AllowUpdate:$false`), which Windows PowerShell 5.1 does not pass on to a script. Run the install command from the Agent deployment page on the device once (as administrator): it installs the current agent and keeps the registration. From 1.6.3 on, updates work, and a failed update shows what the installation said, on the screen and as the reason on the device page.

## Signed updates and answers

TopFeed has its own signing key (RSA 3072, created on the first start). It signs every agent script it hands out and every check-in answer. Agents from 1.4 save the public key when they are installed and from then on:

- install an update only when the script carries TopFeed's signature with that key,
- follow a check-in answer (report due, update, other addresses, check-in interval) only when it is signed with that key and repeats the random value and the agent ID the agent sent. An old answer played again does not count.

From agent 1.5.2 the install command checks the same way: started from the one-line command, the script fetches the copy it installs from the server once more, and installs it only when it carries TopFeed's signature with the key in the running script and is a valid agent script. An agent without a key keeps the other addresses from a check-in answer only when the answer came over a verified HTTPS connection. Downloads that start on HTTPS do not follow a redirect to plain HTTP, and on Windows the agent follows no redirect at all for an HTTPS address. When the server answers with a redirect, the agent does not try again: it logs where the redirect points, so you can use that address as server address (from agent 1.5.3).

This holds also for agents that skip the certificate check, so they update themselves as well. It also protects against anything between the agent and TopFeed that could change traffic, for example a reverse proxy.

```mermaid
sequenceDiagram
    participant A as Agent (key K saved)
    participant T as TopFeed
    A->>T: check-in (random value, key ID of K)
    T-->>A: answer, signed with K
    Note over A: wrong signature or wrong random value: ignore, try the next address, else own schedule
    A->>T: GET /agent/windows?key=ID of K
    T-->>A: script, signed with K
    Note over A: install only with a valid signature and a newer version
```

Where the key comes from:

| Case | The agent gets the key |
| --- | --- |
| Install command or downloaded script | Written into the script by TopFeed; `-Install` / `--install` saves it. |
| Update from 1.3 to 1.4 | The 1.3 agent updates only over a verified connection; the new script saves the key. |
| Agent without a key that checks the certificate | From its next check-in answer. |
| Agent without a key that skips the certificate check | Not from a check-in. Run the install command again. |

The **Agent deployment** page shows the key ID, its fingerprint and how many agents trust it.

**Creating a new key.** "Create a new key" on that page makes a new current key. TopFeed keeps the older keys: an agent with an older key receives the new one in its next check-in answer, signed with the key it trusts, and saves it. Agents that are offline for a while switch when they come back. A new key does not help if the private key was stolen, because whoever has it can sign a handover as well. Then run the install command on the devices again.

**Limits.**

- The first installation trusts what it downloads. If someone can change the traffic during an installation that skips the certificate check, they can hand over a script with their own key. Install over a verified connection where you can.
- The signature does not encrypt. With the certificate check off, the inventory and the agent secret can be read on the way. A certificate the devices trust stays the proper fix.
- The private key is stored in the database, protected with the server's Data Protection keys. Back up both together (see [Installation](../install/installation.md)). If TopFeed loses the key, it creates a new one, and the agents reject its answers until the install command runs on them again. The device page says so.
- Linux and macOS need `openssl` to check the signature. Without it the agent works like an agent without a key: it updates only over a verified connection.
