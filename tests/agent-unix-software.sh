#!/usr/bin/env bash
# Checks the software list of the Linux agent: the day of installation, equal entries, and that a day alone is no change.
# Stand-ins take the place of the package managers. Nothing is read from this computer. Runs on macOS too, without root;
# what needs the find or awk of Linux is left out there.
set -u
agent="$(cd "$(dirname "$0")/.." && pwd)/agent/topfeed-agent.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0
check() { if [ "$2" = "$3" ]; then echo "ok      $1"; else failed=$((failed + 1)); echo "FAILED  $1"; echo "expected:"; echo "$2"; echo "found:"; echo "$3"; fi; }

# Only the functions that are needed, not the agent's main part.
for f in linux_software software_list; do eval "$(awk -v f="$f" 'index($0, f "() {") == 1 { on = 1 } on { print } on && /^}/ { exit }' "$agent")"; done
eval "$(sed -n '/^software_fingerprint() {/,/^}/p' "$agent")"
OS_KIND=Linux
have() { [ "$1" = "$manager" ]; }   # the computer has only this package manager
fields() { tr '\t' '|'; }

# --- dpkg ---
manager=dpkg-query
DPKG_INFO="$work/info"; mkdir -p "$DPKG_INFO"
touch -t 202611031200 "$DPKG_INFO/curl.list"
touch -t 202605011200 "$DPKG_INFO/libc6:amd64.list"
touch -t 202401021200 "$DPKG_INFO/curl.md5sums"
dpkg-query() {
    printf 'install ok installed\tcurl\t8.6\tDebian\n'
    printf 'install ok installed\tlibc6:amd64\t2.41\tDebian\n'
    printf 'install ok installed\tnodate\t1.0\tDebian\n'
    printf 'deinstall ok config-files\twget\t1.21\tDebian\n'
}
if find "$work" -maxdepth 0 -printf '' 2>/dev/null; then
    check 'dpkg: the day the list of files was written' "$(printf 'curl|8.6|Debian|2026-11-03\nlibc6:amd64|2.41|Debian|2026-05-01\nnodate|1.0|Debian|')" "$(software_list | fields)"
else
    check 'dpkg: without the find of Linux no day, but every package' "$(printf 'curl|8.6|Debian|\nlibc6:amd64|2.41|Debian|\nnodate|1.0|Debian|')" "$(software_list | fields)"
fi
software_list > "$work/before"
touch -t 202611101200 "$DPKG_INFO/curl.list"
software_list > "$work/after"
check 'installing the same version again is no change' "$(software_fingerprint "$work/before")" "$(software_fingerprint "$work/after")"
printf 'curl\t8.6\tDebian\nlibc6:amd64\t2.41\tDebian\nnodate\t1.0\tDebian\n' > "$work/old"
check 'nor is the update from an agent without days' "$(cksum < "$work/old" | awk '{ print $1 "." $2 }')" "$(software_fingerprint "$work/after")"

# --- rpm ---
manager=rpm
rpm() {
    case "$*" in
        *INSTALLTIME*) printf 'bash\t5.2-1\tRocky\t1793707200\nodd\t1.0-1\tRocky\t(none)\n' ;;
        *) printf 'bash\t5.2-1\tRocky\nodd\t1.0-1\tRocky\n' ;;
    esac
}
if awk 'BEGIN { exit (strftime("%Y", 86400 * 366) != "1971") }' 2>/dev/null; then
    check 'rpm: the time of installation as a day' "$(printf 'bash|5.2-1|Rocky|2026-11-03\nodd|1.0-1|Rocky|')" "$(TZ=UTC software_list | fields)"
fi
awk() { case "$*" in *strftime*) return 2 ;; *) command awk "$@" ;; esac; }
check 'rpm with an awk that knows no dates: every package, no day' "$(printf 'bash|5.2-1|Rocky\nodd|1.0-1|Rocky')" "$(software_list | fields)"
unset -f awk

# --- the same application in two folders ---
OS_KIND=Darwin
mac_software() { printf 'App\t1.0\tvendor\t2026-01-01\nApp\t1.0\tvendor\t2026-11-03\nApp\t1.0\tvendor\nApp\t2.0\tvendor\nApp\t1.0\tvendor two\n'; }
check 'equal entries are one, with the newest day' "$(printf 'App|1.0|vendor|2026-11-03\nApp|1.0|vendor two\nApp|2.0|vendor')" "$(software_list | fields)"

[ "$failed" = 0 ] || { echo "$failed check(s) failed"; exit 1; }
