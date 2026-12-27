#!/usr/bin/env bash
# Runs one part of the integration tests, so that several parts can run at the same time:
#
#   tests/integration-part.sh 1 6      the first of six parts
#   tests/integration-part.sh list 6   which test classes are in which part, without running them
#
# The test classes are taken from the built tests, so a new class is never left out. They are spread by their number of
# tests. TOPFEED_TEST_PG names the PostgreSQL server, see README. Build first; CONFIGURATION is Debug unless it is set.
set -euo pipefail

part="${1:?which part: a number, or list}"
parts="${2:?how many parts}"
cd "$(dirname "$0")/.."
project=(--project tests/TopFeed.Integration.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-ansi --no-progress)

tests="$(dotnet test "${project[@]}" --list-tests)"
# Lines like "  TopFeed.Integration.Tests.ResetTests.Name(argument: 1)": count per class, the largest class first into the
# part that has the fewest tests so far.
plan="$(printf '%s\n' "$tests" | sed -nE 's/^ +(TopFeed\.Integration\.Tests\.[A-Za-z0-9_]+)\..*/\1/p' | sort | uniq -c | sort -k1,1nr -k2,2 \
  | awk -v parts="$parts" '{ p = 1; for (i = 2; i <= parts; i++) if (n[i] + 0 < n[p] + 0) p = i; n[p] += $1; print p, $2, $1 }')"

# A changed output format must not look like a part without tests.
found="$(printf '%s\n' "$plan" | awk '{ n += $3 } END { print n + 0 }')"
total="$(printf '%s\n' "$tests" | sed -nE 's/^Discovered ([0-9]+) tests\.$/\1/p')"
if [ "$found" = 0 ] || [ "$found" != "$total" ]; then
  echo "Found $found tests in classes, but the project has ${total:-an unknown number of} tests." >&2
  exit 1
fi

if [ "$part" = list ]; then
  printf '%s\n' "$plan" | sort -k1,1n -k3,3nr
  exit 0
fi

classes=()
while read -r p class _; do [ "$p" = "$part" ] && classes+=("$class"); done <<< "$plan"
if [ "${#classes[@]}" = 0 ]; then echo "There is no part $part of $parts." >&2; exit 1; fi
echo "Part $part of $parts: ${#classes[@]} of $(printf '%s\n' "$plan" | wc -l | tr -d ' ') classes, $found tests in all parts"
exec dotnet test "${project[@]}" --filter-class "${classes[@]}"
