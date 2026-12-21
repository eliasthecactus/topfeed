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

**Rollback.** Migrations are not reversed automatically. To go back, start the previous image version **and** restore the database backup you took before the upgrade.

> [!WARNING]
> **One application container only**
>
> Never run two application containers against the same database, also not for a moment during an upgrade.
