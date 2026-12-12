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
[ "$RETENTION" -ge 1 ] 2>/dev/null || RETENTION=1
AT=${BACKUP_TIME:-03:30}

log() { echo "$(date -Iseconds) backup: $*"; }

# Compute the next epoch timestamp for HH:MM, safely handling spring DST gaps where a local wall-clock time does not exist.
next_run_epoch() {
  local now next hour min fallback_at
  now=$(date +%s)
  if next=$(date -d "today $AT" +%s 2>/dev/null) && [ "$next" -gt "$now" ]; then
    echo "$next"; return 0
  fi
  if next=$(date -d "tomorrow $AT" +%s 2>/dev/null); then
    echo "$next"; return 0
  fi
  # Spring DST gap (e.g. 02:30 in Europe/Zurich): shift forward by 1 hour.
  hour=${AT%%:*}; min=${AT#*:}
  fallback_at=$(printf '%02d:%s' $(( (10#$hour + 1) % 24 )) "$min")
  if next=$(date -d "today $fallback_at" +%s 2>/dev/null) && [ "$next" -gt "$now" ]; then
    echo "$next"; return 0
  fi
  date -d "tomorrow $fallback_at" +%s
}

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
    stop=0
    sleep_pid=""
    trap 'stop=1; [ -n "$sleep_pid" ] && kill "$sleep_pid" 2>/dev/null || true' TERM INT
    log "daily backup at $AT, retention $RETENTION days, target $BACKUP_DIR"
    while [ "$stop" = 0 ]; do
      now=$(date +%s)
      next=$(next_run_epoch)
      log "next backup $(date -d "@$next" -Iseconds)"
      delay=$((next - now))
      [ "$delay" -lt 1 ] && delay=1
      sleep "$delay" &
      sleep_pid=$!
      wait "$sleep_pid" 2>/dev/null || true
      sleep_pid=""
      [ "$stop" = 0 ] || break
      # Invoke in a fresh bash process so set -e stays active inside run_backup (a function in || disables errexit).
      if ! bash "$0" once; then
        log "ERROR: backup failed (exit $?)"
      fi
    done
    log "stopping"
    ;;
  *)
    echo "usage: backup.sh once|daemon" >&2
    exit 2
    ;;
esac
