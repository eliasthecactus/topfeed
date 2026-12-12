#!/usr/bin/env bash
# Restore inside the all-in-one image, offline: the TopFeed container must be stopped. Run it in a one-off container
# of the same image with the same /data volume (see deploy/README.md, "The all-in-one image"). The image has this
# script as topfeed-restore:
#   docker compose -f docker-compose.full.yml stop topfeed
#   docker compose -f docker-compose.full.yml run --rm --no-deps \
#     --entrypoint topfeed-restore topfeed topfeed-<timestamp>.dump [dp-keys-<timestamp>.tar.gz]
#   docker compose -f docker-compose.full.yml start topfeed
# It starts PostgreSQL alone (the application is not started, nothing else is connected), restores the dump into a
# new database and only then puts it in place of the old one: a restore that fails leaves the old database as it was.
# With a key ring archive as second argument the key ring is replaced as well (only needed when it was lost).
# File names are looked up in /data/backups. An empty /data (new volume) gets a new database cluster first.
set -euo pipefail

DATA=${TOPFEED_DATA:-/data}
PGDATA="$DATA/postgres"
KEYS=${DataProtection__KeyDirectory:-$DATA/keys}
SOCKET_DIR=/var/run/topfeed
DB_NAME=topfeed
STAGING=topfeed_restore

log() { echo "topfeed-restore: $*"; }
fail() { echo "topfeed-restore: $*" >&2; exit 1; }

dump=${1:?usage: topfeed-restore <dump file> [key ring archive]}
keys=${2:-}
[ -f "$dump" ] || dump="$DATA/backups/$dump"
[ -f "$dump" ] || fail "dump not found: $1"
if [ -n "$keys" ]; then
  [ -f "$keys" ] || keys="$DATA/backups/$keys"
  [ -f "$keys" ] || fail "key ring archive not found: $2"
  tar -tzf "$keys" > /dev/null || fail "key ring archive is not readable: $keys"
fi
pg_restore --list "$dump" > /dev/null || fail "dump is not readable: $dump"

# PostgreSQL of the TopFeed container keeps this file while it runs. Two servers on one data folder destroy it.
if [ -e "$PGDATA/postmaster.pid" ]; then
  fail "the database in $PGDATA is in use (or was not shut down cleanly). Stop the TopFeed container first; if it is stopped, start and stop it once, then run the restore again."
fi

mkdir -p "$PGDATA" "$KEYS"
chmod 700 "$PGDATA" "$KEYS"
if [ ! -s "$PGDATA/PG_VERSION" ]; then
  log "creating the database cluster in $PGDATA"
  initdb --pgdata="$PGDATA" --username="$(id -un)" --auth-local=peer --auth-host=reject \
         --encoding=UTF8 --locale=C.UTF-8 > /dev/null
elif [ "$(cat "$PGDATA/PG_VERSION")" != "$PG_MAJOR" ]; then
  fail "$PGDATA was created by PostgreSQL $(cat "$PGDATA/PG_VERSION"), this image runs PostgreSQL $PG_MAJOR. Restore into a new volume."
fi

postgres -D "$PGDATA" -c listen_addresses='' -c unix_socket_directories="$SOCKET_DIR" \
         -c logging_collector=off -c log_min_messages=warning &
pg_pid=$!
stop_postgres() {
  kill -INT "$pg_pid" 2>/dev/null || true   # fast shutdown with a clean checkpoint
  wait "$pg_pid" 2>/dev/null || true
}
trap stop_postgres EXIT

for _ in $(seq 1 120); do
  pg_isready --host="$SOCKET_DIR" --dbname=postgres --quiet && break
  kill -0 "$pg_pid" 2>/dev/null || fail "PostgreSQL did not start"
  sleep 0.5
done
pg_isready --host="$SOCKET_DIR" --dbname=postgres --quiet || fail "PostgreSQL is not ready after 60 s"

export PGHOST="$SOCKET_DIR"
log "restoring $dump"
dropdb --if-exists "$STAGING"
createdb "$STAGING"
if ! pg_restore --dbname="$STAGING" --no-owner --exit-on-error "$dump"; then
  dropdb --if-exists "$STAGING"
  fail "the restore failed; the database '$DB_NAME' was not changed."
fi
tables=$(psql -d "$STAGING" -Atc "select count(*) from information_schema.tables where table_schema = 'public'")
[ "$tables" -gt 0 ] || { dropdb --if-exists "$STAGING"; fail "the dump contains no tables; the database '$DB_NAME' was not changed."; }

dropdb --if-exists "$DB_NAME"
psql -d postgres -qAtc "alter database \"$STAGING\" rename to \"$DB_NAME\""
log "database '$DB_NAME' restored ($tables tables)"

if [ -n "$keys" ]; then
  rm -f "$KEYS"/*.xml
  tar -xzf "$keys" -C "$KEYS"
  chmod 700 "$KEYS"
  log "key ring restored from $keys"
fi
log "done. Start the TopFeed container again; it applies migrations newer than the dump."
