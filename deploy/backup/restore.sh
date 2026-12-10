#!/usr/bin/env bash
# Restore an TopFeed dump (runs in the backup container).
#   restore.sh <dump file> [target database]
# The target database is dropped and recreated. Stop the app first when restoring the live database
# (docker compose stop topfeed), otherwise its connections block DROP DATABASE.
set -euo pipefail

file=${1:?usage: restore.sh <dump file> [target database]}
target=${2:-$PGDATABASE}
[ -f "$file" ] || file="/backups/$file"
[ -f "$file" ] || { echo "dump not found: $1" >&2; exit 1; }

echo "restoring $file into database '$target' on $PGHOST"
pg_restore --list "$file" > /dev/null
dropdb --if-exists --force "$target"
createdb --owner="$PGUSER" "$target"
pg_restore --dbname="$target" --no-owner --role="$PGUSER" --exit-on-error "$file"
echo "done. tables restored: $(psql -d "$target" -Atc "select count(*) from information_schema.tables where table_schema = 'public'")"
