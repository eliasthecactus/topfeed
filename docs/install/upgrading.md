# Upgrading

Compose stack: take a backup, set the new version in `.env`, pull and restart.

```bash
docker compose run --rm backup once
# .env: TOPFEED_IMAGE=ghcr.io/eliasthecactus/topfeed:<new version>
docker compose pull topfeed
docker compose up -d topfeed
docker compose logs -f topfeed
curl -fsS http://127.0.0.1:8080/health/ready
```

All-in-one container: run `docker exec topfeed topfeed-backup`, copy the two files out of `/data/backups`, then remove the container and start it again with the new image tag and the same volume.

Database migrations are applied when the new container starts. The local administrator, the certificate and all settings are in the database and stay.

With [integration proxies](../admin/integration-proxies.md#update): update TopFeed first, then the proxies. They go on working with the older version meanwhile.

## The backup before an upgrade

When a new version changes the database, TopFeed saves it first, as `topfeed-<yyyyMMdd-HHmmss>-before-upgrade.dump`. The log says so ("This version changes the database ... Writing a backup to"). It is a safety net for a forgotten backup, not a replacement: it does not contain the key ring, and it lies on the same host.

| | Where |
| --- | --- |
| All-in-one image | `/data/backups` |
| Compose stack in `deploy/` | Volume `upgrade-backups`, `/backups` in the `topfeed` container and `/upgrade-backups` in the `backup` container |
| Other setups | Only when `Backup__Directory` names a folder the container can write (UID 1654). Without it the log has a warning and the upgrade goes on. |

- The three newest are kept. `topfeed-backup` in the all-in-one image also deletes them when they are older than `BACKUP_RETENTION_DAYS`.
- If the backup fails (disk full, folder not writable), **the upgrade does not start and the database stays as it is**. The container stops with the reason in its log. Solve that, or make a backup yourself and start once with `Backup__BeforeMigration=false`.
- `pg_dump` must not be older than the server. The images contain version 17; with a newer server of your own, set `Backup__BeforeMigration=false` and make the backup yourself.

## Rollback

Migrations are not reversed automatically. To go back, stop TopFeed, restore the database backup from before the upgrade, **and** start the previous image version. The dump above works like any other:

```bash
# all-in-one image
docker stop topfeed
docker run --rm -v topfeed-data:/data --entrypoint topfeed-restore \
  ghcr.io/eliasthecactus/topfeed-full:<previous version> topfeed-<timestamp>-before-upgrade.dump

# compose stack
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh /upgrade-backups/topfeed-<timestamp>-before-upgrade.dump
```

## History that is no longer kept

Versions after 0.16.0 delete old history by default: sync runs after 90 days, field changes after 180, source records that were deleted after 365, trends after 3 years. The first scheduled run after the upgrade does it. To keep everything as before, set `Safety__HistoryDays`, `Safety__FieldHistoryDays`, `Safety__DeletedRecordDays` and `Safety__TrendDays` to `0` **before** you upgrade. A `.env` file that already has `Safety__HistoryDays=0` keeps runs and field changes. See [Configuration](./configuration.md).

## One name for each operating system

Versions after 0.21.1 write the operating system in [one spelling](../guide/merging.md#operating-system): "Windows 11 Enterprise" instead of "Microsoft Windows 11 Enterprise". The first sync run after the upgrade merges every device again and writes the new name to TOPdesk, once per asset, so it takes longer than usual. With dry run on, the changes are only listed as pending. A field someone changed in TOPdesk is left alone, as always.

Dropdown options, value translations and routing rules with the old names go on working. Selections and reports of your own, in TOPdesk, Excel or Power BI, that look for an old name need the new one. So do filters on the operating system in saved Explore views.

## Since when software is installed

Versions after 0.21.1 keep [when a report first listed a product](../guide/software.md#since-when-a-product-is-installed) on a device. For the software they find at the upgrade nobody knows it: it shows "Before" and the day of the upgrade. The day of installation appears once the push agent is on 1.10, or with the next sync of CrowdStrike or SentinelOne when their software import is on.

## Fields cleared in TOPdesk

Versions after 0.22.0 fill a field again that someone [cleared in TOPdesk](../guide/merging.md#protection-of-manual-changes). Until then it stayed empty with "Respect manual edits". So fields that were cleared in the past, also those meant to stay empty, get their value within a day of the upgrade. With dry run on, they are listed as pending changes first.

## Tablets recognised by their model

Versions after 0.22.0 recognise iPads and Samsung tablets [by their model](../admin/topdesk-mapping.md#phones-and-tablets). Until then those from Intune counted as phones. The first sync run after the upgrade merges every device again, so it takes longer than usual, and corrects their type. If your routing rules flag assets, "Wrong template" closes for tablets that are in the template for tablets, and opens for tablets that someone filed as phones. A rule you made for these tablets by their model can stay.

## Operating system family for every device

Versions after 0.22.0 fill the [operating system family](../guide/merging.md#operating-system) (`os_family`) from the name of the operating system when no source names it. Until then it stayed empty for phones, tablets and all other devices known only from Intune, Active Directory or as a VM in vCenter. If the field is on your TOPdesk mapping page, the first sync run after the upgrade writes it to these assets. With dry run on, it is listed as pending changes first.

## Links and warranty on the devices

Versions after 0.22.0 show links to Splashtop and Lenovo on the device page and on the TOPdesk card. You do not have to set up anything for them. The button that starts a session and the warranty stay off until you [enter a link](../sources/splashtop.md#a-button-that-starts-a-session) and [add the Lenovo integration](../sources/lenovo.md).

A TOPdesk date field that is mapped is now compared by its day. TOPdesk returns such a field with a time, which looked like a change made by a person.

## Several DNS suffixes

Versions after 0.23.0 remove the longest [DNS suffix](../guide/merging.md#hostname-with-a-domain) that fits from the hostname. Until then it was the first one in the list: `.ext.net` above `.lab.ext.net` left `nb-1042.lab` of `nb-1042.lab.ext.net`. The first sync run after the upgrade merges every device again, so it takes longer than usual, and corrects such hostnames in TOPdesk. With dry run on, they are listed as pending changes first. The name of the asset itself does not change.

## Names for the models of Lenovo

Versions after 0.24.0 show the [name of a Lenovo model](../admin/fields.md#model-names) ("ThinkPad P15v Gen 3") where a source only reports the number (`21D8006XMZ`). The first sync run after the upgrade merges every device again, so it takes longer than usual, and writes the names to TOPdesk. With dry run on, they are listed as pending changes first.

- To keep the number in TOPdesk, map the field **Model number** after the upgrade. No number is lost: TopFeed keeps it on the device.
- If the model is a dropdown field in TOPdesk, it needs the names as options.
- Selections and reports of your own that look for a number in the model need the name, or the new field.

## Links to more manufacturers

Versions after 0.24.0 also show a link to the manufacturer on devices from Dell, HPE and Apple, on the device page and on the TOPdesk card. You do not have to set up anything for them. The new page [Support links](../admin/support-links.md) changes the addresses and adds other manufacturers.

> [!WARNING]
> **One application container only**
>
> Never run two application containers against the same database, also not for a moment during an upgrade.
