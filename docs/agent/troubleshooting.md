# Push agent troubleshooting

| Symptom in the agent log | Meaning | What to do |
| --- | --- | --- |
| "Registered. An administrator has to approve this device" | The device waits on the Agent approvals page. | Approve it, or use an enrollment key. |
| "Inventory delivered. Waiting for approval" | The data was received and is held. | Approve the device. The held data is processed in the next run, and the agent sends fresh data at its next check-in. |
| "Credential not accepted; registering again" | The server does not know the secret, or the agent was revoked. | The agent registers again by itself and needs a new approval. |
| "This device was rejected by an administrator" | The request was rejected. | Nothing is accepted from this agent ID. Uninstall and reinstall the agent to get a new ID, then approve it. |
| The same, but the device is approved | The page [Network access](../admin/network-access.md) does not let the address of the device in. | Look for the address in the table "Refused" there and allow it under "Push agents". The agent reports again by itself. |
| "Server not reachable" | Network or DNS problem. | The next scheduled run tries again. |
| "Server rejected the inventory (HTTP 400): invalid JSON ... `$.identity.intune_device_id`" | Agents up to 1.5.5 on Windows PowerShell 5.1 sent the Intune ID of an enrolled device as an object. TopFeed before 0.12 refused that. | Update TopFeed: from 0.12 it reads that form, and agent 1.6 sends plain text. Nothing to do on the device. |
| "Server rejected the inventory (HTTP 400)" with another reason | The inventory breaks a [limit](./schedule-and-check-in.md#limits-on-the-server-side). | The Agent approvals page and the server log show the reason as well ("Last inventory refused"). |
| A device asks for approval again and again | Windows agents before 1.6.2 could not read their saved credential back ("Cannot find an overload for FromBase64String"), so every run registered anew. Update the agent to 1.6.2 (approve the waiting request once more, or run the install command again). Otherwise: the agent lost its credential and registered anew. Each registration needs a new approval (an enrollment key is only used for the first one). | From agent 1.6.1 the request on the Agent approvals page says why ("Why the agent registered"): no saved credential, one it cannot read (folder copied from another machine, cloned VM), or one TopFeed did not accept (revoked, for example because another request of the device was approved), with the account the agent ran as. Older agents write it to their log only. |
| "Server rejected the inventory (HTTP 400): invalid JSON ..." | Windows PowerShell 5.1 wrote a value as an object. | From TopFeed 0.12.2 such a text field is read as empty and the rest of the inventory counts; agent 1.6.1 sends plain values only. Other JSON errors name the field. |
| "The server ... answered with a redirect to ..." | The address answers with a redirect (HTTP 301, 302, 307, 308), for example from `http` to `https`, to another host name or to a sign-in page of a proxy. The agent does not follow it. | Use the address named in the message as server address (install again with it). If it is a sign-in page, exclude `/api/v1/` and `/agent/` from the proxy's sign-in. |
| "Not taken over into the new ..." (Windows) | The installation left out files that SYSTEM and Administrators do not control alone. | Check the named files in `TopFeed.old-<id>`. To keep one, copy it into `%ProgramData%\TopFeed` as administrator. |
| "... is ignored: it does not belong to root" (Linux, macOS) | A file in `custom.d` is not root's. It is not run. | `chown root` and `chmod 700` the file, or remove it. |
| "... could not be replaced by the new folder, because it is in use" (Windows) | A program stands in `%ProgramData%\TopFeed` or has a file open there. Nothing was changed. | Close it and install or update again. |
| "THE TASK WAS REMOVED" (Windows, also in the Application event log) | The installation failed and the folder is not under the sole control of SYSTEM and Administrators. The device no longer reports. | Check the folder, run `-Uninstall`, install again. |
| "The automatic update to agent ... failed; the agent tries it again in 24 hours" | See the lines before it for the reason. | Fix the cause, or run the update by hand on the device. |
| "TopFeed not reachable for the check-in; reporting on the agent's own schedule" | No address answered the check-in. | The agent reports on its own interval until TopFeed answers again. Check the network, or add another address (see [Several server addresses](./server-address.md#several-server-addresses)). |
| "Reached TopFeed at ... (... did not answer)" | The agent's own address did not answer, another one did. | Nothing, if that is expected (for example a notebook outside the office). |
| "TopFeed offers agent ..., but the certificate check is off and the agent has no TopFeed key" | An update is available, but the agent can check neither the server nor the script. | Run the install command on the device again. |
| "The answer from ... is not signed with the TopFeed key this agent trusts" | The check-in answer had no valid signature: something changed it on the way, or TopFeed has a different key (for example a new database). The agent ignores it and reports on its own schedule. | Check the device page, "Replaces itself". With a key TopFeed does not have, run the install command again. |
| "The answer from ... belongs to another check-in" | A correctly signed but old answer came back (played again). The agent ignores it. | Check what is between the device and TopFeed. |
| "The downloaded agent is not signed with the TopFeed key this agent trusts" | The update download had no valid signature. Nothing was changed. | As above. |
| "TopFeed has a new signing key; the agent now trusts ..." | An admin created a new key; the agent took it over. | Nothing. |
| "The downloaded file is not a valid TopFeed agent script" | The update download was not the agent script (for example a proxy login page). | Nothing was changed. Check the address, then update by hand. |
| "This device does not trust the certificate of ..." | The server still uses its self-signed certificate, or one from an authority this device does not know. The run stops at once. | Install a trusted certificate on the server, or see [Untrusted server certificate](./server-address.md#untrusted-server-certificate). |
| HTTP 422 `identity_missing` | The device is approved, but the report has no serial number or UUID (Linux and macOS: run without root). It is not processed; the approval stays. | Run the agent as root or administrator. The installed schedule does that already. |
| HTTP 429 | The rate limit was reached. | Do not run the agent more often than the limit allows. |

## Warnings and errors in TopFeed

From agent 1.8 an installed agent keeps the warnings and errors it writes to its log and sends them with its next report. An accepted report clears them on the device, so each report brings what happened since the one before.

- The device page shows them in the "Push agent" section, under "Warnings and errors from the last report", with how often each came and when last. A waiting registration shows them on the Agent approvals page.
- An error raises the alert [Push agent reports errors](../guide/alerts.md) (administrators). It resolves with the next report that brings no error. Warnings only show on the device page.
- The same message with other numbers counts as one (for example an exit code). The agent keeps at most 20, the newest, each cut to 500 characters. TopFeed keeps them only from the last report.
- Left out: problems that solve themselves in the same run, such as a request that worked on the next attempt, and "Server not reachable", which TopFeed sees itself from the missing report.
- Only the installed agent run as administrator or root keeps them. A run by hand without these rights writes to its log only.
- An agent before 1.8 sends none: the device page says so.

TopFeed's audit log records what admins do in TopFeed; it does not hold the agent's messages.
