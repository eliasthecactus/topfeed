# Reset

Path `/reset`, for admins (viewers only see what is stored). It starts TopFeed again. Nothing is changed or deleted in TOPdesk. A reset cannot be undone, so take the backup the page shows first. It asks you to type `RESET`, waits for a running sync, and happens completely or not at all. The audit log says who did it.

**Reset the data.** TopFeed forgets what it collected and keeps its settings.

| | |
| --- | --- |
| Cleared | Devices, source records and all links between them (also the ones you confirmed or removed by hand), software versions, alerts, sync runs, changes, history, the trends for Excel and Power BI, waiting agent reports |
| Kept | Integrations with their passwords, TOPdesk mapping, rules, fields, the TOPdesk card, notifications, software that is not tracked, approved agents, enrollment and API keys, extensions, certificates, the administrator and the viewers, the page [Sign-in](./sign-in.md), saved views, the choice of fields for Excel and Power BI and for AI assistants, the rules for network access, syslog forwarding, the audit log |
| Afterwards | All integrations are off and dry run is on. Check the settings, switch the integrations on, start a sync, look at the planned changes, then go live. |

TOPdesk assets are found again by serial number, MAC address and name as at the first sync, and existing software assets are [used again](../guide/software.md#software-assets-in-topdesk). Agents from version 1.3 send everything again at their next check-in, older ones with their next report.

You can tick more to reset at the same time:

| Choice | What else goes |
| --- | --- |
| TOPdesk connection and mapping | The TOPdesk integration, templates and fields, the TOPdesk card and its keys, the Asset-ID counters and the archiving reason. For [moving to another TOPdesk](#move-to-another-topdesk). |
| Other integrations | All other integrations with addresses and passwords, the push agent integration included |
| Rules and fields | Rules, software settings, own fields and value rules, and support links go back to the defaults; software that is not tracked is tracked again |
| Notifications | Mail server, recipients and templates |
| Agents and enrollment keys | Approvals, enrollment keys, extensions and agent settings. Installed agents register again and wait for approval. Monitoring keys stay. |

**Reset everything.** Empties the whole database: also every setting, the certificates with the private key, the administrator and the viewers, the page Sign-in with its people and groups, the key that signs agent updates and the audit log. What stays is outside the database: the settings in the compose file or `.env`, and the backup files. TopFeed then stops, and the restart policy of the container starts it again (without one, start it by hand). The rules for network access are gone as well, so every address can reach it. Open it at once: as after the installation, whoever comes first chooses the administrator password, within 5 minutes. Run the install command on the devices again, because the installed agents trust the old certificate and key.

## Start again from scratch

On the **Reset** page under System. "Reset the data" forgets the devices, links, software and alerts and keeps the settings; "Reset everything" also clears the settings. You need not delete the data folder. Nothing is deleted in TOPdesk, and assets that exist there are found again instead of created twice.

## Move to another TOPdesk

Do not just replace the integration: TopFeed would look for the assets of the old TOPdesk in the new one. Instead:

1. Take a backup.
2. On the **Reset** page, tick "TOPdesk connection and mapping" and reset the data.
3. Add the new TOPdesk under Integrations and set up the TOPdesk mapping.
4. Check the statuses under Rules and the incident settings under Notifications: they name values of the old TOPdesk.
5. Switch the integrations on, start a sync in dry run, look at the Changes page, then go live.

Removing the integration and adding the same TOPdesk again needs no reset: TopFeed finds everything as before.
