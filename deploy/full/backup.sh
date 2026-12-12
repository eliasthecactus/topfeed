#!/usr/bin/env bash
# Backup inside the all-in-one image:  docker exec <container> topfeed-backup
# Writes to /data/backups (or the directory given as first argument):
#   topfeed-<timestamp>.dump       pg_dump custom format (restore with pg_restore)
#   dp-keys-<timestamp>.tar.gz     Data Protection key ring; without it the secrets in the dump cannot be decrypted
# Files older than BACKUP_RETENTION_DAYS (default 14) are deleted.
set -euo pipefail

DATA=${TOPFEED_DATA:-/data}
DIR=${1:-$DATA/backups}
KEYS=${DataProtection__KeyDirectory:-$DATA/keys}
RETENTION=${BACKUP_RETENTION_DAYS:-14}
[ "$RETENTION" -ge 1 ] 2>/dev/null || RETENTION=1
ts=$(date +%Y%m%d-%H%M%S)

umask 077
mkdir -p "$DIR"
pg_dump --host=/var/run/topfeed --format=custom --compress=6 --no-owner --file="$DIR/.topfeed-$ts.dump.partial" topfeed
pg_restore --list "$DIR/.topfeed-$ts.dump.partial" > /dev/null
mv "$DIR/.topfeed-$ts.dump.partial" "$DIR/topfeed-$ts.dump"
# Same pattern as the dump: an interrupted run never leaves a file that looks complete.
tar -czf "$DIR/.dp-keys-$ts.tar.gz.partial" -C "$KEYS" .
mv "$DIR/.dp-keys-$ts.tar.gz.partial" "$DIR/dp-keys-$ts.tar.gz"
find "$DIR" -maxdepth 1 -type f -name '.*.partial' -mmin +60 -delete
find "$DIR" -maxdepth 1 -type f \( -name 'topfeed-*.dump' -o -name 'dp-keys-*.tar.gz' \) -mtime +"$((RETENTION - 1))" -delete
echo "wrote $DIR/topfeed-$ts.dump and $DIR/dp-keys-$ts.tar.gz"
