# Backup and restore

This section is for the compose stack. For the all-in-one container see [Quick start](./installation.md#quick-start-one-container).

The `backup` service writes two files every day at `BACKUP_TIME` (02:30 by default, container time zone) into `BACKUP_DIR` (`./backups` by default):

| File | Content |
| --- | --- |
| `topfeed-<yyyyMMdd-HHmmss>.dump` | Database dump in `pg_dump` custom format |
| `dp-keys-<yyyyMMdd-HHmmss>.tar.gz` | The key ring |

Files older than `BACKUP_RETENTION_DAYS` (14) are deleted.

> [!CAUTION]
> **Back up both files together**
>
> Without the key ring, the encrypted secrets in a database dump cannot be decrypted. You would have to enter every integration password again and install the HTTPS certificate again. Copy `BACKUP_DIR` to another system, and protect it: whoever has both files has your integration credentials.

An [integration proxy](../admin/integration-proxies.md#move-or-reinstall-a-proxy) has its own data folder, which is not part of this backup.

Before an upgrade that changes the database, TopFeed makes one more by itself: see [Upgrading](./upgrading.md#the-backup-before-an-upgrade).

Run a backup now:

```bash
docker compose run --rm backup once
```

## Test a restore

Restore into a separate database, check, and drop it:

```bash
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump topfeed_restoretest
docker compose exec db psql -U topfeed -d topfeed_restoretest -c 'select count(*) from devices'
docker compose exec db dropdb -U topfeed topfeed_restoretest
```

## Restore the live database

The restore puts the dump into a new database and only then swaps it in for the target, so a failed restore changes nothing. Stop the application first: while it is connected, the restore stops before replacing anything.

```bash
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump
docker compose start topfeed
```

## Restore the key ring

```bash
docker run --rm -v topfeed_dp-keys:/keys -v "$PWD/backups:/restore:ro" postgres:17 \
  bash -c 'mkdir -p /keys/before-restore && (mv /keys/*.xml /keys/before-restore/ 2>/dev/null || true) && tar -xzf /restore/dp-keys-<timestamp>.tar.gz -C /keys && chown -R 1654:1654 /keys && chmod 700 /keys'
```
