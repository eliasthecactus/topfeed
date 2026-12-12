#!/usr/bin/env bash
# Restore inside the all-in-one image, offline: the TopFeed container must be stopped. Run it in a one-off container
# of the same image with the same /data volume (see deploy/README.md, "The all-in-one image"). The image has this
# script as topfeed-restore:
#   docker compose -f docker-compose.full.yml stop topfeed
#   docker compose -f docker-compose.full.yml run --rm --no-deps \
#     --entrypoint topfeed-restore topfeed topfeed-<timestamp>.dump [dp-keys-<timestamp>.tar.gz]
#   docker compose -f docker-compose.full.yml start topfeed
# It starts PostgreSQL alone (the application is not started, nothing else is connected), restores the dump into a
# new database and only then puts it in place of the old one, in one transaction: a restore that fails or is
# interrupted leaves the old database as it was.
#
# The dump alone is not enough: the secrets in it (integration credentials, the HTTPS private key) can only be read
# with the key ring that belonged to it. On the volume the dump came from, the key ring is still in /data/keys and the
# dump is all you give. On a new or emptied volume give the key ring archive as second argument. Without a key ring
# the script stops; --without-keys restores anyway (every stored secret must then be entered again).
# With a key ring archive the key files that are there are not deleted: they are moved to
# /data/keys.before-restore-<timestamp>.
#
# File names are looked up as given, then in /data/backups. An empty /data (new volume) gets a new database cluster.
set -euo pipefail

DATA=${TOPFEED_DATA:-/data}
PGDATA="$DATA/postgres"
KEYS=${DataProtection__KeyDirectory:-$DATA/keys}
SOCKET_DIR=/var/run/topfeed
DB_NAME=topfeed
STAGING=topfeed_restore
ts=$(date +%Y%m%d-%H%M%S)
OLD_NAME="topfeed_old_${ts//-/_}"

log() { echo "topfeed-restore: $*"; }
fail() { echo "topfeed-restore: $*" >&2; exit 1; }
usage="usage: topfeed-restore [--without-keys] <dump file> [key ring archive]"

without_keys=0
if [ "${1:-}" = "--without-keys" ]; then without_keys=1; shift; fi
case "${1:-}" in -*) fail "unknown option $1. $usage" ;; esac
dump=${1:?$usage}
keys=${2:-}
[ -f "$dump" ] || dump="$DATA/backups/$dump"
[ -f "$dump" ] || fail "dump not found: $1 (looked for it as given and in $DATA/backups)"
if [ -n "$keys" ]; then
  [ -f "$keys" ] || keys="$DATA/backups/$keys"
  [ -f "$keys" ] || fail "key ring archive not found: $2 (looked for it as given and in $DATA/backups)"
  tar -tzf "$keys" > /dev/null || fail "key ring archive is not readable: $keys"
  # A wrong archive must not take the place of the key ring: it has to contain key files.
  tar -tzf "$keys" | grep -Eq '(^|/)key-[^/]*\.xml$' || fail "$keys contains no key files (key-*.xml); it is not a key ring archive. Nothing was changed."
fi
pg_restore --list "$dump" > /dev/null || fail "dump is not readable: $dump"

# PostgreSQL of the TopFeed container keeps this file while it runs. Two servers on one data folder destroy it.
if [ -e "$PGDATA/postmaster.pid" ]; then
  fail "the database in $PGDATA is in use (or was not shut down cleanly). Stop the TopFeed container first; if it is stopped, start and stop it once, then run the restore again."
fi

mkdir -p "$PGDATA" "$KEYS"
chmod 700 "$PGDATA" "$KEYS"

# Without the key ring the restored database starts, but none of its secrets can be decrypted.
have_keys=0
for f in "$KEYS"/key-*.xml; do [ -f "$f" ] && have_keys=1 && break; done
if [ -z "$keys" ] && [ "$have_keys" = 0 ] && [ "$without_keys" = 0 ]; then
  fail "there is no key ring in $KEYS and no key ring archive was given. The secrets in the dump (integration credentials, HTTPS certificate key) can only be decrypted with the key ring that was backed up with it: give dp-keys-<timestamp>.tar.gz as second argument. To restore without it (every secret must then be entered again in TopFeed), run with --without-keys before the dump. Nothing was changed."
fi

# The archive is unpacked next to the key ring first, so a broken archive is noticed before anything is replaced.
keys_new=""
if [ -n "$keys" ]; then
  keys_new="$(dirname "$KEYS")/.keys.restore-$ts"
  rm -rf "$(dirname "$KEYS")"/.keys.restore-*   # also what an interrupted run left
  mkdir -m 700 "$keys_new"
  tar -xzf "$keys" -C "$keys_new" || { rm -rf "$keys_new"; fail "key ring archive could not be unpacked: $keys. Nothing was changed."; }
fi

if [ ! -s "$PGDATA/PG_VERSION" ]; then
  log "creating the database cluster in $PGDATA"
  initdb --pgdata="$PGDATA" --username="$(id -un)" --auth-local=peer --auth-host=reject \
         --encoding=UTF8 --locale=C.UTF-8 > /dev/null
elif [ "$(cat "$PGDATA/PG_VERSION")" != "$PG_MAJOR" ]; then
  [ -z "$keys_new" ] || rm -rf "$keys_new"
  fail "$PGDATA was created by PostgreSQL $(cat "$PGDATA/PG_VERSION"), this image runs PostgreSQL $PG_MAJOR. Restore into a new volume."
fi

postgres -D "$PGDATA" -c listen_addresses='' -c unix_socket_directories="$SOCKET_DIR" \
         -c logging_collector=off -c log_min_messages=warning &
pg_pid=$!
cleanup() {
  kill -INT "$pg_pid" 2>/dev/null || true   # fast shutdown with a clean checkpoint
  wait "$pg_pid" 2>/dev/null || true
  [ -z "$keys_new" ] || rm -rf "$keys_new"
}
trap cleanup EXIT

for _ in $(seq 1 120); do
  pg_isready --host="$SOCKET_DIR" --dbname=postgres --quiet && break
  kill -0 "$pg_pid" 2>/dev/null || fail "PostgreSQL did not start"
  sleep 0.5
done
pg_isready --host="$SOCKET_DIR" --dbname=postgres --quiet || fail "PostgreSQL is not ready after 60 s"

export PGHOST="$SOCKET_DIR"
db_exists() { [ "$(psql -d postgres -Atc "select 1 from pg_database where datname = '$1'")" = 1 ]; }

log "restoring $dump"
dropdb --if-exists "$STAGING"
createdb "$STAGING"
if ! pg_restore --dbname="$STAGING" --no-owner --exit-on-error "$dump"; then
  dropdb --if-exists "$STAGING"
  fail "the restore failed; the database '$DB_NAME' was not changed."
fi
tables=$(psql -d "$STAGING" -Atc "select count(*) from information_schema.tables where table_schema = 'public'")
[ "$tables" -gt 0 ] || { dropdb --if-exists "$STAGING"; fail "the dump contains no tables; the database '$DB_NAME' was not changed."; }

# Both renames in one transaction: at every moment there is a database '$DB_NAME', the old one or the restored one.
# (Dropping first and renaming afterwards would leave none in between; the next start would then create an empty one
# and open the first-run setup.) Nobody else is connected: this PostgreSQL listens on the container's socket only.
swap=()
if db_exists "$DB_NAME"; then swap+=(-c "alter database \"$DB_NAME\" rename to \"$OLD_NAME\""); fi
swap+=(-c "alter database \"$STAGING\" rename to \"$DB_NAME\"")
if ! psql -d postgres -q -v ON_ERROR_STOP=1 --single-transaction "${swap[@]}"; then
  dropdb --if-exists "$STAGING"
  fail "the restored database could not be put in place; the database '$DB_NAME' was not changed."
fi
log "database '$DB_NAME' restored ($tables tables)"

if [ -n "$keys_new" ]; then
  if [ "$have_keys" = 1 ]; then
    keys_old="$(dirname "$KEYS")/keys.before-restore-$ts"
    mkdir -m 700 "$keys_old"
    for f in "$KEYS"/*.xml; do [ -f "$f" ] && mv "$f" "$keys_old/"; done
    log "the key files that were in $KEYS are now in $keys_old (not deleted). Remove that folder once TopFeed shows its integrations and certificate as before."
  fi
  cp -R "$keys_new"/. "$KEYS"/
  chmod 700 "$KEYS"
  log "key ring restored from $keys"
elif [ "$have_keys" = 0 ]; then
  log "WARNING: restored without a key ring (--without-keys). TopFeed creates a new one at the next start; enter every integration secret again and install the HTTPS certificate again."
fi

# The databases earlier restores replaced (this one, and any an interrupted run left behind).
for old in $(psql -d postgres -Atc "select datname from pg_database where datname like 'topfeed\\_old\\_%'"); do
  dropdb --if-exists "$old" || log "the replaced database '$old' could not be dropped; the next restore removes it."
done
log "done. Start the TopFeed container again; it applies migrations newer than the dump."
