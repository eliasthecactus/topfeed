#!/usr/bin/env bash
# Checks what the Linux agent says about BIOS passwords, with made-up folders in the place of the kernel's
# /sys/class/firmware-attributes. Nothing is read from this computer. Runs on macOS too, without root.
set -u
agent="$(cd "$(dirname "$0")/.." && pwd)/agent/topfeed-agent.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0
check() { if [ "$2" = "$3" ]; then echo "ok      $1"; else failed=$((failed + 1)); echo "FAILED  $1 (expected $2, found $3)"; fi; }

# Only the functions that are needed, not the agent's main part.
for f in trim read_file linux_bios_password; do
    eval "$(awk -v f="$f" 'index($0, f "() {") == 1 { on = 1 } on { print } on && (/^}/ || /}$/ && index($0, f "() {") == 1) { exit }' "$agent")"
done

# entry COMPUTER DRIVER NAME ROLE IS_ENABLED MECHANISM
entry() {
    local d="$work/$1/$2/authentication/$3"
    mkdir -p "$d"
    printf '%s\n' "$4" > "$d/role"; printf '%s\n' "$5" > "$d/is_enabled"; printf '%s\n' "$6" > "$d/mechanism"
}
found() { linux_bios_password "$work/$1"; }
json() { printf '{"admin":"%s","poweron":"%s","method":"firmware_attributes"}' "$1" "$2"; }

entry dell dell-wmi-sysman Admin bios-admin 1 password
entry dell dell-wmi-sysman System power-on 0 password
check 'Dell with an administrator password' "$(json set not_set)" "$(found dell)"

entry hp hp-bioscfg 'Setup Password' bios-admin 0 password
entry hp hp-bioscfg 'Power-on Password' power-on 1 password
check 'HP that only asks at power-on, names with spaces' "$(json not_set set)" "$(found hp)"

entry lenovo thinklmi Admin bios-admin 0 password
entry lenovo thinklmi SMgt system-mgmt 1 password
entry lenovo thinklmi System power-on 0 password
entry lenovo thinklmi HDD HDD 1 password
entry lenovo thinklmi NVMe NVMe 1 password
check 'Lenovo with a system management password counts, a drive password does not' "$(json set not_set)" "$(found lenovo)"

entry certificate thinklmi Admin bios-admin 1 certificate
entry certificate thinklmi SMgt system-mgmt 0 password
entry certificate thinklmi System power-on 0 password
check 'Lenovo with a certificate in place of the password' "$(json certificate not_set)" "$(found certificate)"

entry none thinklmi Admin bios-admin 0 password
entry none thinklmi System power-on 0 password
check 'no password at all' "$(json not_set not_set)" "$(found none)"

entry half dell-wmi-sysman System power-on 1 password
check 'only one of the two is known' "$(json unknown set)" "$(found half)"

entry strange dell-wmi-sysman Admin bios-admin maybe password
check 'an answer that is neither yes nor no is no answer' null "$(found strange)"
mkdir -p "$work/drive/other/authentication"
entry drive thinklmi HDD HDD 1 password
check 'only a drive password says nothing about the BIOS' null "$(found drive)"
check 'a computer without this interface' null "$(found nothing-here)"

if [ "$failed" -gt 0 ]; then echo "$failed check(s) failed"; exit 1; fi
echo 'All checks passed'
