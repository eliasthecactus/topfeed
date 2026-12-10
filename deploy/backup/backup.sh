#!/usr/bin/env bash
# TopFeed backup job (runs in the postgres:17 image, see docker-compose.yml service "backup").
#   backup.sh once     one backup now, then exit
#   backup.sh daemon   one backup every day at BACKUP_TIME (HH:MM, container TZ)
# Each backup writes:
#   /backups/topfeed-<timestamp>.dump    pg_dump custom format (restore with restore.sh / pg_restore)
#   /backups/dp-keys-<timestamp>.tar.gz     Data Protection key ring; without it encrypted integration secrets
#                                           in the dump cannot be decrypted
# Files older than BACKUP_RETENTION_DAYS are deleted.
set -euo pipefail

BACKUP_DIR=${BACKUP_DIR:-/backups}
RETENTION=${BACKUP_RETENTION_DAYS:-14}
AT=${BACKUP_TIME:-02:30}

log() { echo "$(date -Iseconds) backup: $*"; }

run_backup() {
  local ts tmp
  ts=$(date +%Y%m%d-%H%M%S)
  umask 077
  mkdir -p "$BACKUP_DIR"
  tmp="$BACKUP_DIR/.topfeed-$ts.dump.partial"
  log "dumping database '$PGDATABASE' on $PGHOST"
  pg_dump --format=custom --compress=6 --no-owner --file="$tmp"
  pg_restore --list "$tmp" > /dev/null   # sanity check: archive is readable
  mv "$tmp" "$BACKUP_DIR/topfeed-$ts.dump"
  if [ -d /keys ] && [ -n "$(ls -A /keys 2>/dev/null)" ]; then
    tar -czf "$BACKUP_DIR/.dp-keys-$ts.tar.gz.partial" -C /keys .
    mv "$BACKUP_DIR/.dp-keys-$ts.tar.gz.partial" "$BACKUP_DIR/dp-keys-$ts.tar.gz"
  else
    log "warning: no Data Protection keys found in /keys"
  fi
  log "wrote topfeed-$ts.dump ($(du -h "$BACKUP_DIR/topfeed-$ts.dump" | cut -f1))"
  find "$BACKUP_DIR" -maxdepth 1 -type f \( -name 'topfeed-*.dump' -o -name 'dp-keys-*.tar.gz' \) \
    -mtime +"$((RETENTION - 1))" -print -delete | sed 's/^/  removed /'
  find "$BACKUP_DIR" -maxdepth 1 -type f -name '.*.partial' -mmin +60 -delete
}

case "${1:-daemon}" in
  once)
    run_backup
    ;;
  daemon)
    log "daily backup at $AT, retention $RETENTION days, target $BACKUP_DIR"
    while true; do
      now=$(date +%s)
      next=$(date -d "today $AT" +%s)
      [ "$next" -le "$now" ] && next=$(date -d "tomorrow $AT" +%s)
      log "next backup $(date -d "@$next" -Iseconds)"
      sleep $((next - now))
      run_backup || log "ERROR: backup failed (exit $?)"
    done
    ;;
  *)
    echo "usage: backup.sh once|daemon" >&2
    exit 2
    ;;
esac
