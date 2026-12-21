#!/usr/bin/env bash
# Restore an TopFeed dump (runs in the backup container).
#   restore.sh <dump file> [target database]
# The dump is restored into a new database first; only when that worked does it take the place of the target, in one
# transaction. A failed restore leaves the target as it was. Stop the app first when restoring the live database
# (docker compose stop topfeed): while anything is connected to the target, the script stops before replacing it.
set -euo pipefail

file=${1:?usage: restore.sh <dump file> [target database]}
target=${2:-$PGDATABASE}
[ -f "$file" ] || file="/backups/$file"
[ -f "$file" ] || { echo "dump not found: $1" >&2; exit 1; }
case "$target" in *[!a-zA-Z0-9_]*|'') echo "invalid database name: $target" >&2; exit 1;; esac

ts=$(date +%Y%m%d_%H%M%S)
staging="${target}_restore"
old="${target}_old_${ts}"
fail() { echo "$*" >&2; exit 1; }
sql() { psql -d postgres -Atq -v ON_ERROR_STOP=1 "$@"; }

echo "restoring $file into database '$target' on $PGHOST"
pg_restore --list "$file" > /dev/null || fail "dump is not readable: $file"

dropdb --if-exists "$staging"
createdb --owner="$PGUSER" "$staging"
if ! pg_restore --dbname="$staging" --no-owner --role="$PGUSER" --exit-on-error "$file"; then
  dropdb --if-exists "$staging"
  fail "the restore failed; the database '$target' was not changed."
fi
tables=$(psql -d "$staging" -Atc "select count(*) from information_schema.tables where table_schema = 'public'")
[ "$tables" -gt 0 ] || { dropdb --if-exists "$staging"; fail "the dump contains no tables; the database '$target' was not changed."; }

# A database can only be renamed while nobody is connected to it. Connections are not ended here: TopFeed would only
# connect again and work on the database that is being replaced.
users=$(sql -c "select count(*) from pg_stat_activity where datname = '$target' and pid <> pg_backend_pid()")
if [ "$users" -gt 0 ]; then
  dropdb --if-exists "$staging"
  fail "$users connection(s) to '$target' are open. Stop TopFeed first (docker compose stop topfeed); the database '$target' was not changed."
fi

# Both renames in one transaction: at every moment there is a database '$target', the old one or the restored one.
swap=()
if [ "$(sql -c "select 1 from pg_database where datname = '$target'")" = 1 ]; then swap+=(-c "alter database \"$target\" rename to \"$old\""); fi
swap+=(-c "alter database \"$staging\" rename to \"$target\"")
if ! psql -d postgres -q -v ON_ERROR_STOP=1 --single-transaction "${swap[@]}"; then
  dropdb --if-exists "$staging"
  fail "the restored database could not be put in place; the database '$target' was not changed."
fi
echo "database '$target' restored ($tables tables)"

# The database it replaced, and any an interrupted run left behind.
for db in $(sql -c "select datname from pg_database where datname like '${target}\\_old\\_%'"); do
  dropdb --if-exists "$db" || echo "the replaced database '$db' could not be dropped; the next restore removes it." >&2
done
echo "done."
