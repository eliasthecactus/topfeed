#!/usr/bin/env bash
# Entrypoint of the all-in-one image (topfeed-full): runs PostgreSQL and TopFeed in one container.
# Everything that must survive lives in /data (mount a volume there):
#   /data/postgres   database cluster
#   /data/keys       Data Protection key ring (decrypts the stored secrets and the HTTPS private key)
#   /data/backups    written by "topfeed-backup", and by TopFeed before an upgrade changes the database
# PostgreSQL listens only on a unix socket inside the container and accepts only the container's own user.
# If either process ends, the other one is stopped and the container exits, so the restart policy can act.
set -euo pipefail

DATA=${TOPFEED_DATA:-/data}
PGDATA="$DATA/postgres"
# The key ring lives next to the database unless DataProtection__KeyDirectory says otherwise (follows TOPFEED_DATA).
KEYS=${DataProtection__KeyDirectory:-$DATA/keys}
export DataProtection__KeyDirectory="$KEYS"
# The dump before an upgrade goes next to those of topfeed-backup; set it empty to do without.
export Backup__Directory="${Backup__Directory-$DATA/backups}"
SOCKET_DIR=/var/run/topfeed
DB_NAME=topfeed
DB_USER=$(id -un 2>/dev/null) || {
  echo "topfeed-full: the container user (uid $(id -u)) has no name. Run the image with its default user." >&2
  exit 1
}

log() { echo "topfeed-full: $*"; }

if ! mkdir -p "$PGDATA" "$KEYS" 2>/dev/null || [ ! -w "$DATA" ]; then
  echo "topfeed-full: $DATA is not writable for uid $(id -u). With a bind mount run: chown -R $(id -u):$(id -g) <host directory>" >&2
  exit 1
fi
chmod 700 "$PGDATA" "$KEYS"

if [ ! -s "$PGDATA/PG_VERSION" ]; then
  log "creating the database cluster in $PGDATA"
  initdb --pgdata="$PGDATA" --username="$DB_USER" --auth-local=peer --auth-host=reject \
         --encoding=UTF8 --locale=C.UTF-8 > /dev/null
elif [ "$(cat "$PGDATA/PG_VERSION")" != "$PG_MAJOR" ]; then
  echo "topfeed-full: $PGDATA was created by PostgreSQL $(cat "$PGDATA/PG_VERSION"), this image runs PostgreSQL $PG_MAJOR." >&2
  echo "topfeed-full: start the previous image, run 'topfeed-backup', then restore into a fresh volume (see the documentation)." >&2
  exit 1
fi

pg_pid=""
app_pid=""

stop() {
  trap - TERM INT
  log "stopping"
  [ -n "$app_pid" ] && kill -TERM "$app_pid" 2>/dev/null || true
  [ -n "$app_pid" ] && wait "$app_pid" 2>/dev/null || true
  [ -n "$pg_pid" ] && kill -INT "$pg_pid" 2>/dev/null || true   # INT = fast shutdown: disconnect clients, write a clean checkpoint
  [ -n "$pg_pid" ] && wait "$pg_pid" 2>/dev/null || true
}
trap 'stop; exit 0' TERM INT

postgres -D "$PGDATA" -c listen_addresses='' -c unix_socket_directories="$SOCKET_DIR" \
         -c logging_collector=off -c log_min_messages=warning &
pg_pid=$!

for _ in $(seq 1 120); do
  pg_isready --host="$SOCKET_DIR" --quiet && break
  kill -0 "$pg_pid" 2>/dev/null || { echo "topfeed-full: PostgreSQL did not start" >&2; exit 1; }
  sleep 0.5
done
pg_isready --host="$SOCKET_DIR" --quiet || { echo "topfeed-full: PostgreSQL is not ready after 60 s" >&2; kill "$pg_pid"; exit 1; }

if ! psql --host="$SOCKET_DIR" --dbname=postgres -Atc "select 1 from pg_database where datname = '$DB_NAME'" | grep -q 1; then
  log "creating database $DB_NAME"
  createdb --host="$SOCKET_DIR" "$DB_NAME"
fi

dotnet /app/TopFeed.Host.dll &
app_pid=$!

# Wait until one of the two ends.
code=0
wait -n "$pg_pid" "$app_pid" || code=$?
if kill -0 "$app_pid" 2>/dev/null; then log "PostgreSQL ended unexpectedly (exit $code)"; else log "TopFeed ended (exit $code)"; fi
stop
[ "$code" -ne 0 ] || code=1
exit "$code"
