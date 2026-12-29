#!/usr/bin/env bash
# TopFeed push agent for Linux and macOS.
# Collects hardware, OS, security, identity, network and software inventory and sends it to the TopFeed server.
# Needs bash 3.2+ and curl. Run as root for full data (serial number, SMBIOS UUID and Falcon ID need root).
#
# On its first run the agent registers with a secret it generates itself. Without an enrollment key the device waits
# until an administrator approves it in TopFeed (Agent approvals); with one it is approved at once.
#
# Ways to run it:
#   1. One-liner from the server (the server fills in its own URL):
#        curl -fsSL https://topfeed.example.ch/agent/unix | sudo bash -s -- --install
#   2. Downloaded script with parameters:
#        sudo bash topfeed-agent.sh --server https://topfeed.example.ch --install
#   3. Downloaded script with the server (and optionally an enrollment key) written into the configuration block
#      below (the admin UI offers such a download), then simply:  sudo bash topfeed-agent.sh --install
#
# Schedule: the installed agent checks in with TopFeed every 10 minutes. The check-in is a small request without any
# inventory; TopFeed answers whether a full report is due (its report interval, "Request data now" or faster reports on
# the device page) and whether the agent should update itself. When TopFeed cannot be asked, the agent reports on its
# own every --interval hours.
#
# Signature: --install saves TopFeed's signing key. From then on the agent replaces itself only with a script signed
# with that key, and follows a check-in answer only when it is signed with that key and repeats the check-in's random
# value; also with --insecure, so such agents can update themselves too. Needs openssl; without it the agent behaves
# like an agent without a key.
#
# Options:
#   --server URL            Base URL of the TopFeed server
#   --enrollment-key KEY    Optional: approve this device without waiting for an admin (alias --api-key)
#   --install           Install to /usr/local/lib/topfeed and schedule runs (systemd timer, cron or launchd)
#   --uninstall         Remove the schedule and the installation
#   --update            Replace the installed script with the current one from the server, keeping the settings
#   --scheduled         Used by the schedule: check in first and report only when TopFeed says so
#   --dry-run           Collect and print the payload, send nothing
#   --interval HOURS    Report interval when TopFeed cannot be asked (default 4). Normally TopFeed sets the rhythm.
#   --no-software       Do not collect installed software. Remembered by --install.
#   --allow-update      Allow TopFeed to update the agent (device page, automatic updates). Off by default: without it
#                       only --update on the device replaces the script. Remembered by --install. --no-allow-update.
#   --allow-extensions  Run extensions from TopFeed (scripts an admin adds on TopFeed's Extensions page, run as root
#                       like the scripts in custom.d). Off by default. Remembered by --install. --no-allow-extensions.
#   --collect-access    Collect accounts and access: local accounts, members of sudo, wheel and admin, home folders, the
#                       SSH keys that may log on (fingerprints, never the keys), the SSH server and the firewall. Only
#                       sent while TopFeed takes them as well. Off by default. Remembered by --install. --no-collect-access.
#   --insecure          Accept a server certificate the device does not trust (self-signed). Alias -k.
#                       The connection is still encrypted, but the server is not verified. Remembered by --install.
#   --no-insecure       Verify the certificate again, also when the script or the installation has --insecure set.
#   --help
# Own values: put executable scripts into /etc/topfeed/custom.d (macOS: /Library/Application Support/TopFeed/custom.d),
# owned by root and writable by root only. Each one prints lines "name=value", for example "risk_score=42"; names are
# lower-case letters, digits and underscores. The agent runs them on every report as root (at most 60 seconds each)
# and sends the values; TopFeed stores them as custom fields. --dry-run shows them under custom_values.
# Extensions: with --allow-extensions the agent also runs the scripts from TopFeed's Extensions page. It takes them only
# from a check-in answer signed with TopFeed's key, checks each download against the SHA-256 in that answer and keeps
# them in /var/lib/topfeed/managed.d (macOS: /Library/Application Support/TopFeed/managed.d). Same rules as custom.d;
# for the same name the value from custom.d wins.
# Environment variables TOPFEED_SERVER, TOPFEED_ENROLLMENT_KEY, TOPFEED_INTERVAL_HOURS, TOPFEED_DRY_RUN=1,
# TOPFEED_NO_SOFTWARE=1, TOPFEED_INSECURE=1 (or 0), TOPFEED_ALLOW_UPDATE=1 (or 0), TOPFEED_ALLOW_EXTENSIONS=1 (or 0) and
# TOPFEED_COLLECT_ACCESS=1 (or 0) work as well (note: sudo drops the environment unless you use sudo -E).

# -----------------------------------------------------------------------------------------------------------------------
# Configuration. Write your server here to run the script without parameters. The enrollment key is optional:
# without it the device waits for approval by an administrator. (The admin UI download fills these in for you.)
CONFIGURED_SERVER='__TOPFEED_SERVER__'
CONFIGURED_ENROLLMENT_KEY='__TOPFEED_ENROLLMENT_KEY__'
# Set to 1 to accept a server certificate the device does not trust (same as --insecure).
CONFIGURED_INSECURE='__TOPFEED_INSECURE__'
# TopFeed's signing key (filled in by the server). --install saves it; afterwards the agent replaces itself and follows
# TopFeed's check-in answers only when they are signed with it (checked with openssl).
CONFIGURED_SIGNING_KEY='__TOPFEED_SIGNING_KEY__'
# Set to 1 to allow updates started by TopFeed (same as --allow-update) and extensions from TopFeed (--allow-extensions),
# and to collect accounts and access (--collect-access).
CONFIGURED_ALLOW_UPDATE='__TOPFEED_ALLOW_UPDATE__'
CONFIGURED_ALLOW_EXTENSIONS='__TOPFEED_ALLOW_EXTENSIONS__'
CONFIGURED_COLLECT_ACCESS='__TOPFEED_COLLECT_ACCESS__'
# -----------------------------------------------------------------------------------------------------------------------

set -u
umask 077

AGENT_VERSION="1.10.0"
SCHEMA_VERSION="1.0"
OS_KIND="$(uname -s)"
if [ "$OS_KIND" = "Darwin" ]; then
    INSTALL_DIR="/Library/Application Support/TopFeed"
    STATE_DIR="$INSTALL_DIR"
    LOG_FILE="/Library/Logs/topfeed-agent.log"
else
    INSTALL_DIR="/usr/local/lib/topfeed"
    STATE_DIR="/var/lib/topfeed"
    LOG_FILE="/var/log/topfeed-agent.log"
fi
CONFIG_FILE="/etc/topfeed/agent.conf"
CUSTOM_DIR="/etc/topfeed/custom.d"
[ "$OS_KIND" = "Darwin" ] && CONFIG_FILE="$INSTALL_DIR/agent.conf" && CUSTOM_DIR="$INSTALL_DIR/custom.d"
CUSTOM_TIMEOUT=60
# Extensions from TopFeed (only with --allow-extensions); managed by the agent, do not put own scripts here.
MANAGED_DIR="$STATE_DIR/managed.d"
AGENT_ID_FILE="$STATE_DIR/agent-id"
SECRET_FILE="$STATE_DIR/agent-secret"
# When the next check-in is due and when the last report went out (Unix seconds); used by scheduled runs.
STATE_FILE="$STATE_DIR/state"
# Warnings and errors of the installed agent, kept until a report takes them to TopFeed (agent 1.8 and later). One line
# per message: level, first time, last time, count, message (tab separated).
NOTES_FILE="$STATE_DIR/notes"
MAX_NOTES=20
NOTE_SKIP=0
NOTES_TAKEN_AT=""
LOG_MAX_BYTES=1048576
# Without root the ID and secret are kept in the user's home so repeated runs report as the same agent.
if [ "$(id -u)" != "0" ] && [ -n "${HOME:-}" ]; then
    AGENT_ID_FILE="$HOME/.topfeed-agent-id"
    SECRET_FILE="$HOME/.topfeed-agent-secret"
    STATE_FILE="$HOME/.topfeed-agent-state"
fi
CHECKIN_MINUTES=10
LAUNCHD_LABEL="ch.topfeed.agent"

SERVER=""; ENROLL_KEY=""; ACTION="run"; DRY_RUN="${TOPFEED_DRY_RUN:-0}"; INTERVAL=""; WITH_SOFTWARE=1; INSECURE=""
ALLOW_UPDATE=""; ALLOW_EXTENSIONS=""; COLLECT_ACCESS=""
# From the check-in answer: "false" when TopFeed does not take accounts and access.
ACCESS_WANTED=""
[ "${TOPFEED_NO_SOFTWARE:-0}" = 1 ] && WITH_SOFTWARE=0

# -----------------------------------------------------------------------------------------------------------------------
# Helpers
# -----------------------------------------------------------------------------------------------------------------------

log() {
    local level="$1"; shift
    local line
    line="$(date '+%Y-%m-%d %H:%M:%S') [$level] $*"
    # A scheduled run on macOS: launchd writes the error stream into the log file itself (StandardErrorPath), so the line
    # goes there once. Elsewhere the error stream is the terminal, or the journal under systemd.
    if [ "$OS_KIND" != "Darwin" ] || [ "${ACTION:-}" != "scheduled" ]; then echo "$line" >&2; fi
    if [ -w "$(dirname "$LOG_FILE")" ] && [ "$(id -u)" = "0" ]; then
        rotate_log
        echo "$line" >> "$LOG_FILE" 2>/dev/null || true
    fi
    case "$level" in WARN|ERROR) [ "$NOTE_SKIP" = 1 ] || add_note "$level" "$*" ;; esac
}

# A problem that solves itself (the server did not answer, a request is tried again): logged, but not taken to TopFeed,
# which sees from the check-ins and reports when a device does not reach it.
log_transient() { NOTE_SKIP=1; log "$@"; NOTE_SKIP=0; }

# Above 1 MB the log becomes topfeed-agent.log.1 (the one before is dropped), as on Windows.
rotate_log() {
    local size
    [ -f "$LOG_FILE" ] && [ ! -L "$LOG_FILE" ] || return 0
    size="$(wc -c < "$LOG_FILE" 2>/dev/null | tr -d ' ')"
    case "$size" in ''|*[!0-9]*) return 0 ;; esac
    if [ "$size" -gt "$LOG_MAX_BYTES" ]; then mv -f "$LOG_FILE" "$LOG_FILE.1" 2>/dev/null || true; fi
    return 0
}

# Keeps a warning or error for TopFeed. The same message again (numbers aside: sizes, attempts, times) counts up instead
# of adding a line; at most $MAX_NOTES are kept, the most recent ones. Only as root, in the agent's own folder.
add_note() {
    local level msg now tmp
    [ "$(id -u)" = "0" ] && [ -d "$STATE_DIR" ] && [ ! -L "$STATE_DIR" ] && [ ! -L "$NOTES_FILE" ] || return 0
    level="$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')"
    msg="$(printf '%s' "$2" | tr '\t\r\n' '   ' | cut -c1-500)"
    now="$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
    tmp="$(mktemp "$STATE_DIR/.notes.XXXXXX" 2>/dev/null)" || return 0
    # The message through the environment: awk -v would read backslashes in it as escapes.
    { [ -f "$NOTES_FILE" ] && cat "$NOTES_FILE"; } | NOTE_MESSAGE="$msg" LC_ALL=C awk -F '\t' -v OFS='\t' -v lv="$level" -v now="$now" '
        function key(l, t,   k) { k = t; gsub(/[0-9]+/, "#", k); return l "|" k }
        BEGIN { m = ENVIRON["NOTE_MESSAGE"]; want = key(lv, m) }
        NF >= 5 { if (!found && key($1, $5) == want) { $3 = now; $4 = $4 + 1; $5 = m; found = 1 } print }
        END { if (!found) print lv, now, now, 1, m }' | sort -t "$(printf '\t')" -k3,3r | head -n "$MAX_NOTES" > "$tmp" \
        && mv -f "$tmp" "$NOTES_FILE" || rm -f "$tmp"
    return 0
}

# The kept notes as a JSON list, or null when there are none.
notes_json() {
    local out="" level first last count msg
    [ -f "$NOTES_FILE" ] && [ ! -L "$NOTES_FILE" ] || { printf 'null'; return; }
    while IFS="$(printf '\t')" read -r level first last count msg; do
        [ -n "$msg" ] || continue
        out="${out:+$out,}{\"level\":$(js "$level"),\"message\":$(js "$msg"),\"first_at\":$(js "$first"),\"last_at\":$(js "$last"),\"count\":$(jn "$count")}"
    done < "$NOTES_FILE"
    if [ -n "$out" ]; then printf '[%s]' "$out"; else printf 'null'; fi
}

# After TopFeed accepted a report: the notes it took along are dropped, newer ones stay for the next report.
clear_notes() {
    local tmp
    [ -n "$NOTES_TAKEN_AT" ] && [ -f "$NOTES_FILE" ] && [ ! -L "$NOTES_FILE" ] || return 0
    tmp="$(mktemp "$STATE_DIR/.notes.XXXXXX" 2>/dev/null)" || return 0
    LC_ALL=C awk -F '\t' -v t="$NOTES_TAKEN_AT" '$3 > t' "$NOTES_FILE" > "$tmp"
    if [ -s "$tmp" ]; then mv -f "$tmp" "$NOTES_FILE"; else rm -f "$tmp" "$NOTES_FILE"; fi
}

die() { log ERROR "$*"; exit 1; }

have() { command -v "$1" >/dev/null 2>&1; }

# Locally administered MAC (random, virtual or bridge address): second hex digit is 2, 6, A or E.
laa() { case "$1" in ?[26AEae]:*) return 0 ;; *) return 1 ;; esac; }

placeholder() {
    # Unfilled configuration values still start with two underscores.
    case "$1" in ""|__*) echo "" ;; *) echo "$1" ;; esac
}

trim() { local s="$1"; s="${s#"${s%%[![:space:]]*}"}"; s="${s%"${s##*[![:space:]]}"}"; printf '%s' "$s"; }

# JSON string (or null for empty input). Escapes backslash, quote and control characters.
js() {
    if [ -z "${1:-}" ]; then printf 'null'; return; fi
    printf '%s' "$1" | LC_ALL=C awk 'BEGIN { ORS=""; for (i = 1; i < 32; i++) ctl[sprintf("%c", i)] = sprintf("\\u%04x", i) }
        { if (NR > 1) printf "\\n"
          n = length($0)
          for (i = 1; i <= n; i++) {
              c = substr($0, i, 1)
              if (c == "\\") printf "\\\\"
              else if (c == "\"") printf "\\\""
              else if (c == "\t") printf "\\t"
              else if (c == "\r") printf "\\r"
              else if (c in ctl) printf "%s", ctl[c]
              else printf "%s", c
          } }
        BEGIN { printf "\"" } END { printf "\"" }'
}

# JSON number or null.
jn() { case "${1:-}" in ''|*[!0-9]*) printf 'null' ;; *) printf '%s' "$1" ;; esac; }

# JSON strings of the lines on stdin, comma separated: empty lines and repeats left out, at most $1 (default 8).
js_lines() {
    local out="" line
    while IFS= read -r line; do
        [ -n "$line" ] && out="${out:+$out,}$(js "$line")"
    done <<EOF_LINES
$(awk 'NF && !seen[$0]++' | head -n "${1:-8}")
EOF_LINES
    printf '%s' "$out"
}

# JSON list of the volumes on disk $1, from lines "disk<TAB>size MiB<TAB>used MiB<TAB>encrypted<TAB>name" in $2. A value that is
# not known is "-"; "null" when no volume is known to be on the disk.
volumes_json() {
    local out="" disk size used enc name
    while IFS="$(printf '\t')" read -r disk size used enc name; do
        [ "$disk" = "$1" ] && [ -n "$name" ] || continue
        out="${out:+$out,}{\"name\":$(js "$name"),\"size_mb\":$(jn "$size"),\"used_mb\":$(jn "$used"),\"encrypted\":$(jb "$enc")}"
    done <<EOF_VOLUMES
$(printf '%s\n' "$2" | awk -F '\t' -v d="$1" '$1 == d' | head -n 32)
EOF_VOLUMES
    if [ -n "$out" ]; then printf '[%s]' "$out"; else printf 'null'; fi
}

# JSON bool from "true"/"false".
jb() { case "${1:-}" in true) printf 'true' ;; false) printf 'false' ;; *) printf 'null' ;; esac; }

read_file() { [ -r "$1" ] && trim "$(cat "$1" 2>/dev/null)"; }

# As root the agent reads its settings from, keeps its secret in and runs scripts from its own folders. A folder another
# user created there beforehand (or a symlink) would hand that user the agent's rights, so the agent uses a folder only
# when root_dir_ok holds: a real folder (no symlink) that belongs to root and is not writable by group or others, and
# every folder above it belongs to root and is not writable by everyone. "Above it" is checked twice: along the path
# as written and along the physical path, because a folder above may be a symlink (/usr/local -> /opt/local) and then
# the folders the link leads through count as well.
dir_chain_ok() {
    local p="$1"
    [ -n "$(find "$p/." -maxdepth 0 -type d -uid 0 ! -perm -020 ! -perm -002 2>/dev/null)" ] || return 1
    while [ "$p" != "/" ] && [ -n "$p" ]; do
        p="$(dirname "$p")"
        [ -n "$(find "$p/." -maxdepth 0 -type d -uid 0 ! -perm -002 2>/dev/null)" ] || return 1
    done
    return 0
}

root_dir_ok() {
    local p="$1" real
    case "$p" in /*) ;; *) return 1 ;; esac
    [ ! -L "$p" ] && [ -d "$p" ] || return 1
    real="$(cd -P "$p" 2>/dev/null && pwd -P)" || return 1
    case "$real" in /*) ;; *) return 1 ;; esac
    dir_chain_ok "$p" || return 1
    [ "$real" = "$p" ] || dir_chain_ok "$real"
}

unsafe_dir_text() {
    echo "$1 is not a folder that only root controls (it, or a folder above it, belongs to another user, is a symlink or is writable by others), so the agent does not use it. Check what is in it, then remove it or correct owner and permissions (root, not writable by group or others)."
}

# make_dir DIR: creates DIR if needed. As root it must then be a folder only root controls (someone else may have created it).
make_dir() {
    mkdir -p "$1" 2>/dev/null || return 1
    [ "$(id -u)" != "0" ] || root_dir_ok "$1"
}

# First entry below DIR that root did not create: not owned by root, a symlink, or a folder writable by group or others.
# custom.d is not looked at: the agent runs only what passes its own check there (run_value_scripts), so a file of
# another user in it is left out with a warning (custom_dir_warnings) and does not stop an installation or update.
foreign_entry() {
    find "$1" -mindepth 1 \( -path "$CUSTOM_DIR" -prune \) -o \( ! -uid 0 -o -type l -o \( -type d \( -perm -020 -o -perm -002 \) \) \) -print 2>/dev/null | head -n 1
}

# Says what in custom.d the agent will not run, and why. Nothing is changed.
custom_dir_warnings() {
    local f
    [ -e "$CUSTOM_DIR" ] || [ -L "$CUSTOM_DIR" ] || return 0
    if ! root_dir_ok "$CUSTOM_DIR"; then
        log WARN "$CUSTOM_DIR is not a folder that only root controls (a symlink, another owner or writable by group or others); the agent runs no script from it. The installation goes on."
        return 0
    fi
    while IFS= read -r f; do
        [ -n "$f" ] || continue
        log WARN "$f is ignored: it does not belong to root, is a symlink or is writable by group or others. The agent runs only files of root in $CUSTOM_DIR. The installation goes on."
    done <<EOF_FOREIGN
$(find "$CUSTOM_DIR" -mindepth 1 \( ! -uid 0 -o -type l -o -perm -020 -o -perm -002 \) -print 2>/dev/null | head -n 20)
EOF_FOREIGN
}

agent_id() {
    local id=""
    [ -r "$AGENT_ID_FILE" ] && id="$(trim "$(cat "$AGENT_ID_FILE")")"
    case "$id" in
        ????????-????-????-????-????????????) echo "$id"; return ;;
    esac
    if have uuidgen; then id="$(uuidgen | tr 'A-Z' 'a-z')"
    elif [ -r /proc/sys/kernel/random/uuid ]; then id="$(cat /proc/sys/kernel/random/uuid)"
    else id="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n' | sed 's/^\(........\)\(....\).\(...\).\(...\)\(............\).*/\1-\2-4\3-8\4-\5/')"
    fi
    make_dir "$(dirname "$AGENT_ID_FILE")" && echo "$id" > "$AGENT_ID_FILE" 2>/dev/null
    echo "$id"
}

# -----------------------------------------------------------------------------------------------------------------------
# Collection: Linux
# -----------------------------------------------------------------------------------------------------------------------

linux_chassis() {
    case "$(read_file /sys/class/dmi/id/chassis_type)" in
        8|9|10|14|31|32) echo notebook ;;
        30) echo tablet ;;
        17|23|28) echo server ;;
        3|4|5|6|7|13|15|16|24|35|36) echo desktop ;;
        *) echo "" ;;
    esac
}

# Whether the BIOS is protected by a password (admin) and whether the computer asks for one before it starts (poweron),
# from the kernel, whose drivers for HP, Dell and Lenovo tell it. Only whether one is set: the password itself cannot be
# read there, and nothing is changed. null when the computer does not say, which is not the same as "not set".
linux_bios_password() {
    local entry state admin="" poweron=""
    for entry in "${1:-/sys/class/firmware-attributes}"/*/authentication/*/; do
        case "$(read_file "${entry}is_enabled")" in
            1) state=set ;;
            0) state=not_set ;;
            *) continue ;;
        esac
        case "$(read_file "${entry}role")" in
            bios-admin|system-mgmt)
                [ "$state" = set ] && [ "$(read_file "${entry}mechanism")" = certificate ] && state=certificate
                # Lenovo has two of them: one that is set is enough.
                case "$state:$admin" in set:*|certificate:|certificate:not_set|not_set:) admin="$state" ;; esac ;;
            power-on) [ "$poweron" = set ] || poweron="$state" ;;
        esac
    done
    if [ -z "$admin$poweron" ]; then printf 'null'; return; fi
    printf '{"admin":"%s","poweron":"%s","method":"firmware_attributes"}' "${admin:-unknown}" "${poweron:-unknown}"
}

linux_collect() {
    HOSTNAME_V="$(hostname -f 2>/dev/null || hostname)"
    SERIAL="$(read_file /sys/class/dmi/id/product_serial)"
    UUID_V="$(read_file /sys/class/dmi/id/product_uuid)"
    if [ -z "$SERIAL" ] && have dmidecode && [ "$(id -u)" = "0" ]; then SERIAL="$(trim "$(dmidecode -s system-serial-number 2>/dev/null | head -1)")"; fi
    if [ -z "$UUID_V" ] && have dmidecode && [ "$(id -u)" = "0" ]; then UUID_V="$(trim "$(dmidecode -s system-uuid 2>/dev/null | head -1)")"; fi
    MANUFACTURER="$(read_file /sys/class/dmi/id/sys_vendor)"
    MODEL="$(read_file /sys/class/dmi/id/product_name)"
    case "$MANUFACTURER" in LENOVO|Lenovo) v="$(read_file /sys/class/dmi/id/product_version)"; [ -n "$v" ] && MODEL="$v" ;; esac
    CHASSIS="$(linux_chassis)"

    IS_VIRTUAL=false
    if have systemd-detect-virt; then
        v="$(systemd-detect-virt 2>/dev/null)"; [ -n "$v" ] && [ "$v" != "none" ] && IS_VIRTUAL=true
    fi
    case "$MODEL $MANUFACTURER" in *VMware*|*Virtual*|*KVM*|*QEMU*|*HVM\ domU*|*innotek*) IS_VIRTUAL=true ;; esac
    [ "$IS_VIRTUAL" = true ] && CHASSIS=virtual

    OS_NAME=""; OS_VERSION=""
    if [ -r /etc/os-release ]; then
        OS_NAME="$(. /etc/os-release; echo "${PRETTY_NAME:-${NAME:-Linux}}")"
        OS_VERSION="$(. /etc/os-release; echo "${VERSION_ID:-}")"
    fi
    OS_FAMILY=linux
    OS_BUILD="$(uname -r)"

    CPU="$(grep -m1 '^model name' /proc/cpuinfo 2>/dev/null | cut -d: -f2-)"
    [ -z "$CPU" ] && CPU="$(grep -m1 '^Hardware' /proc/cpuinfo 2>/dev/null | cut -d: -f2-)"
    if [ -z "$(trim "$CPU")" ] && have lscpu; then
        CPU="$(lscpu 2>/dev/null | sed -n 's/^Model name: *//p' | head -1)"
        [ "$CPU" = "-" ] && CPU=""
        [ -z "$CPU" ] && CPU="$(lscpu 2>/dev/null | sed -n 's/^Vendor ID: *//p' | head -1) $(uname -m)"
    fi
    CPU="$(trim "$CPU")"
    RAM_MB="$(awk '/^MemTotal:/ { printf "%d", $2 / 1024 }' /proc/meminfo 2>/dev/null)"

    DISKS_JSON=""
    local volumes; volumes="$(linux_volumes)"
    if have lsblk; then
        while read -r name size rota tran; do
            [ -z "$name" ] && continue
            case "$tran" in usb) continue ;; esac
            case "$name" in loop*|nbd*|ram*|zram*|fd*|sr*) continue ;; esac
            [ "${size:-0}" -gt 0 ] 2>/dev/null || continue
            model="$(read_file "/sys/block/$name/device/model")"
            type=""
            case "$name" in nvme*) type=nvme ;; *) [ "$rota" = "0" ] && type=ssd || type=hdd ;; esac
            gb=$(( size / 1024 / 1024 / 1024 ))
            DISKS_JSON="${DISKS_JSON:+$DISKS_JSON,}{\"name\":$(js "$name"),\"model\":$(js "$model"),\"size_gb\":$gb,\"type\":$(js "$type"),\"volumes\":$(volumes_json "$name" "$volumes")}"
        done <<EOF
$(lsblk -dbn -o NAME,SIZE,ROTA,TRAN,TYPE 2>/dev/null | awk '$NF == "disk" { print $1, $2, $3, ($5 == "" ? "-" : $4) }' | head -n 16)
EOF
    fi

    SECURE_BOOT=unsupported
    if [ -d /sys/firmware/efi ]; then
        SECURE_BOOT=disabled
        if have mokutil && mokutil --sb-state 2>/dev/null | grep -qi 'enabled'; then SECURE_BOOT=enabled
        else
            f="$(ls /sys/firmware/efi/efivars/SecureBoot-* 2>/dev/null | head -1)"
            if [ -n "$f" ] && [ "$(od -An -t u1 -j4 -N1 "$f" 2>/dev/null | tr -d ' ')" = "1" ]; then SECURE_BOOT=enabled; fi
        fi
    fi
    TPM_JSON=null
    if [ -d /sys/class/tpm/tpm0 ]; then
        ver="$(read_file /sys/class/tpm/tpm0/tpm_version_major)"
        [ -n "$ver" ] && ver="$ver.0"
        TPM_JSON="{\"present\":true,\"version\":$(js "$ver"),\"enabled\":true,\"activated\":true}"
    fi
    ENCRYPTION_JSON=null
    if have lsblk && lsblk -no FSTYPE 2>/dev/null | grep -q crypto_LUKS; then
        ENCRYPTION_JSON='{"os_volume":"on","method":"LUKS","protectors":[]}'
    fi

    BIOS_PASSWORD_JSON="$(linux_bios_password)"

    DOMAIN=""
    if have realm; then DOMAIN="$(realm list --name-only 2>/dev/null | head -1)"; fi
    FALCON_AID=""
    if [ -x /opt/CrowdStrike/falconctl ]; then
        FALCON_AID="$(/opt/CrowdStrike/falconctl -g --aid 2>/dev/null | sed -n 's/.*aid="\{0,1\}\([0-9a-fA-F]\{32\}\).*/\1/p' | tr 'A-F' 'a-f')"
    fi
    LAST_USER="$(last -w -n 20 2>/dev/null | awk '$1 != "reboot" && $1 != "wtmp" && $1 != "" { print $1; exit }')"

    ADAPTERS_JSON=""
    local phys_adapters="" virt_adapters="" phys_count=0 virt_count=0 entry
    for dev in /sys/class/net/*; do
        [ -e "$dev" ] || continue
        name="$(basename "$dev")"
        [ "$name" = "lo" ] && continue
        mac="$(read_file "$dev/address" | tr 'a-f' 'A-F')"
        # No address, or only zeros (tunnels such as gre0 or sit0 report 00:00:00:00).
        case "$mac" in *[!0:]*) ;; *) continue ;; esac
        physical=false; bus=virtual
        if [ -e "$dev/device" ]; then
            physical=true
            sub="$(basename "$(readlink -f "$dev/device/subsystem" 2>/dev/null)")"
            case "$sub" in pci) bus=pci ;; usb) bus=usb ;; *) bus="" ;; esac
        fi
        laa "$mac" && [ ! -d "$dev/wireless" ] && physical=false
        if [ -d "$dev/wireless" ] || [ -d "$dev/phy80211" ]; then type=wifi
        elif [ "$physical" = false ]; then
            case "$name" in tun*|tap*|wg*|ppp*|vpn*|ipsec*) type=vpn ;; *) type=virtual ;; esac
        elif [ "$bus" = usb ]; then type=usb_dock
        else type=ethernet
        fi
        if [ "$physical" = true ]; then
            [ "$phys_count" -ge 32 ] && continue
        else
            [ $(( phys_count + virt_count )) -ge 32 ] && continue
        fi
        desc="$name"
        [ -r "$dev/device/uevent" ] && d="$(sed -n 's/^DRIVER=//p' "$dev/device/uevent")" && [ -n "$d" ] && desc="$name ($d)"
        ips=""; gws=""; dns=""; dhcp=null
        if have ip; then
            for a in $(ip -o addr show dev "$name" 2>/dev/null | awk '{ print $4 }' | cut -d/ -f1 | grep -v '^fe80' | head -16); do
                ips="${ips:+$ips,}$(js "$a")"
            done
            gws="$( { ip route show default dev "$name" 2>/dev/null; ip -6 route show default dev "$name" 2>/dev/null; } | awk '$1 == "default" && $2 == "via" { print $3 }' | js_lines 8)"
            # An address from DHCP has a lifetime ("dynamic"); a fixed one has none.
            v4="$(ip -o -4 addr show dev "$name" 2>/dev/null)"
            if [ -n "$v4" ]; then case "$v4" in *" dynamic"*) dhcp=true ;; *) dhcp=false ;; esac; fi
        fi
        if have resolvectl; then
            dns="$(resolvectl dns "$name" 2>/dev/null | sed 's/^[^:]*://' | tr ' ' '\n' | js_lines 8)"
        fi
        if [ -z "$dns" ] && [ -n "$gws" ] && [ -r /etc/resolv.conf ]; then
            dns="$(awk '$1 == "nameserver" && $2 !~ /^127\./ && $2 != "::1" { print $2 }' /etc/resolv.conf | js_lines 8)"
        fi
        entry="{\"mac\":$(js "$mac"),\"type\":$(js "$type"),\"bus\":$(js "$bus"),\"physical\":$physical,\"description\":$(js "$desc"),\"ips\":[$ips],\"gateways\":[$gws],\"dns_servers\":[$dns],\"dhcp\":$dhcp}"
        if [ "$physical" = true ]; then
            phys_adapters="${phys_adapters:+$phys_adapters,}$entry"
            phys_count=$(( phys_count + 1 ))
        else
            virt_adapters="${virt_adapters:+$virt_adapters,}$entry"
            virt_count=$(( virt_count + 1 ))
        fi
    done
    ADAPTERS_JSON="$phys_adapters"
    if [ -n "$virt_adapters" ] && [ "$phys_count" -lt 32 ]; then
        local rem=$(( 32 - phys_count ))
        if [ "$virt_count" -le "$rem" ]; then
            ADAPTERS_JSON="${ADAPTERS_JSON:+$ADAPTERS_JSON,}$virt_adapters"
        else
            local trimmed="" n=0
            while IFS= read -r entry; do
                [ -n "$entry" ] || continue
                trimmed="${trimmed:+$trimmed,}$entry"
                n=$(( n + 1 ))
                [ "$n" -ge "$rem" ] && break
            done <<EOF_VIRT
$(printf '%s' "$virt_adapters" | sed 's/},{/}\n{/g')
EOF_VIRT
            ADAPTERS_JSON="${ADAPTERS_JSON:+$ADAPTERS_JSON,}$trimmed"
        fi
    fi
}

# The mounted file systems that lie on exactly one disk, as volumes_json reads them. One over several disks (RAID, a volume
# group, multipath) is left out: its space says nothing about a single disk. /boot is left out as well: it is small and
# never encrypted, so every encrypted computer would look partly encrypted.
linux_volumes() {
    have lsblk && have df || return 0
    local src mnt fs rest chain disks enc seen=" "
    while read -r src mnt fs rest; do
        [ "$src" = /dev/root ] && have findmnt && src="$(findmnt -n -o SOURCE "$mnt" 2>/dev/null | head -1)"
        case "$src" in /dev/loop*|/dev/sr*|/dev/fd*|/dev/zram*) continue ;; /dev/*) ;; *) continue ;; esac
        case "$fs" in squashfs|iso9660|udf) continue ;; esac
        case "$mnt" in /boot|/boot/*|/efi) continue ;; esac
        # The same file system mounted again (a btrfs subvolume, a bind mount) counts once.
        case "$seen" in *" $src "*) continue ;; esac
        seen="$seen$src "
        chain="$(lsblk -snro NAME,TYPE "$src" 2>/dev/null)"
        disks="$(printf '%s\n' "$chain" | awk '$2 == "disk" { print $1 }' | sort -u)"
        [ "$(printf '%s\n' "$disks" | grep -c .)" = 1 ] || continue
        enc=false
        printf '%s\n' "$chain" | grep -q ' crypt$' && enc=true
        # /proc/mounts writes a space as \040.
        mnt="$(printf '%b' "$(printf '%s' "$mnt" | sed 's/\\\([0-7][0-7][0-7]\)/\\0\1/g')")"
        # Size without what is reserved for root, as df counts its percentage.
        printf '%s\t%s\t%s\t%s\n' "$disks" "$(df -Pk "$mnt" 2>/dev/null | awk 'NR == 2 { printf "%d\t%d", ($3 + $4) / 1024, $3 / 1024 }' | grep . || printf -- '-\t-')" "$enc" "$mnt"
    done < "${PROC_MOUNTS:-/proc/mounts}"
}

linux_software() {
    # Prints one "name<TAB>version<TAB>publisher<TAB>day" line per package. The day (2026-11-03) is that of the installation
    # or the last update, where the package manager knows it.
    if have dpkg-query; then
        # dpkg still lists a removed package while its configuration files are there ("deinstall ok config-files"). It keeps
        # no date, but writes the list of a package's files anew with every version. The name of that list can have the
        # architecture ("libc6:amd64.list"), as the name of the package can.
        {
            find "${DPKG_INFO:-/var/lib/dpkg/info}" -maxdepth 1 -name '*.list' -printf 'day\t%f\t%TY-%Tm-%Td\n' 2>/dev/null
            dpkg-query -W -f='${Status}\t${binary:Package}\t${Version}\t${Maintainer}\n' 2>/dev/null
        } | awk -F '\t' '
            $1 == "day" { sub(/\.list$/, "", $2); day[$2] = $3; next }
            $1 !~ / (config-files|not-installed)$/ {
                own = $2; sub(/:[^:]*$/, "", own)
                print $2 "\t" $3 "\t" $4 "\t" ($2 in day ? day[$2] : day[own])
            }'
    elif have rpm; then
        # The time as a number, because rpm writes dates in the language of the run. Not every awk can turn it into a day.
        if awk 'BEGIN { exit (strftime("%Y", 86400 * 366) != "1971") }' 2>/dev/null; then
            rpm -qa --qf '%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\t%{INSTALLTIME}\n' 2>/dev/null \
                | awk -F '\t' '{ print $1 "\t" $2 "\t" $3 "\t" ($4 ~ /^[1-9][0-9]*$/ ? strftime("%Y-%m-%d", $4) : "") }'
        else
            rpm -qa --qf '%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\n' 2>/dev/null
        fi
    elif have pacman; then
        pacman -Q 2>/dev/null | awk '{ printf "%s\t%s\t\n", $1, $2 }'
    elif have apk; then
        apk info -v 2>/dev/null | sed -E 's/^(.+)-([0-9][^-]*-r[0-9]+)$/\1\t\2\t/'
    else
        return 1
    fi
    if have snap; then snap list 2>/dev/null | awk 'NR > 1 { printf "%s\t%s\t%s\n", $1, $2, $5 }'; fi
    if have flatpak; then flatpak list --app --columns=name,version,origin 2>/dev/null; fi
    return 0
}

# -----------------------------------------------------------------------------------------------------------------------
# Collection: macOS
# -----------------------------------------------------------------------------------------------------------------------

# The mounted volumes of the internal disks, as volumes_json reads them. The volumes of an APFS container share its space, so a
# container is one entry under the name of its first volume (macOS itself and its "Data" volume, say).
mac_volumes() {
    local dev info container disk total free mb_total mb_used enc name seen=" "
    info_of() { printf '%s\n' "$info" | sed -n "s/^ *$1: *//p"; }
    bytes_of() { info_of "$1" | sed -n 's/.*(\([0-9]*\) Bytes).*/\1/p' | head -1; }
    for dev in $(mount | awk '$2 == "on" && ($3 == "/" || $3 ~ /^\/Volumes\//) && $1 ~ /^\/dev\/disk/ { print $1 }'); do
        info="$(diskutil info "$dev" 2>/dev/null)"
        container="$(info_of 'APFS Container' | head -1)"
        if [ -n "$container" ]; then
            disk="$(info_of 'APFS Physical Store')"
            total="$(bytes_of 'Container Total Space')"; free="$(bytes_of 'Container Free Space')"
        else
            container="$dev"; disk="$(info_of 'Part of Whole' | head -1)"
            total="$(bytes_of 'Volume Total Space')"; free="$(bytes_of 'Volume Free Space')"
        fi
        case "$seen" in *" $container "*) continue ;; esac
        seen="$seen$container "
        # A container over two disks (Fusion Drive) has two physical stores.
        [ "$(printf '%s\n' "$disk" | grep -c .)" = 1 ] || continue
        disk="$(printf '%s' "$disk" | sed 's/s[0-9]*$//')"
        mb_total=-; mb_used=-
        if [ -n "$total" ] && [ -n "$free" ]; then mb_total=$(( total / 1048576 )); mb_used=$(( (total - free) / 1048576 )); fi
        enc=-
        case "$(info_of FileVault | head -1)" in Yes*) enc=true ;; No*) enc=false ;; esac
        name="$(info_of 'Volume Name' | head -1)"
        printf '%s\t%s\t%s\t%s\t%s\n' "$disk" "$mb_total" "$mb_used" "$enc" "${name:-$dev}"
    done
}

mac_collect() {
    local hw
    hw="$(system_profiler SPHardwareDataType 2>/dev/null)"
    field() { printf '%s\n' "$hw" | sed -n "s/^ *$1: *//p" | head -1; }
    HOSTNAME_V="$(scutil --get LocalHostName 2>/dev/null || hostname -s)"
    SERIAL="$(field 'Serial Number (system)')"
    UUID_V="$(field 'Hardware UUID')"
    MANUFACTURER="Apple"
    MODEL="$(field 'Model Name')"
    mid="$(field 'Model Identifier')"
    [ -n "$mid" ] && MODEL="$MODEL ($mid)"
    case "$MODEL" in *Book*) CHASSIS=notebook ;; *) CHASSIS=desktop ;; esac
    IS_VIRTUAL=false
    case "$mid" in VirtualMac*) IS_VIRTUAL=true; CHASSIS=virtual ;; esac
    sysctl -n kern.hv_vmm_present 2>/dev/null | grep -q '^1' && { IS_VIRTUAL=true; CHASSIS=virtual; }

    OS_FAMILY=macos
    OS_NAME="$(sw_vers -productName 2>/dev/null) $(sw_vers -productVersion 2>/dev/null)"
    OS_VERSION="$(sw_vers -productVersion 2>/dev/null)"
    OS_BUILD="$(sw_vers -buildVersion 2>/dev/null)"

    CPU="$(field 'Chip')"
    [ -z "$CPU" ] && CPU="$(field 'Processor Name')"
    [ -z "$CPU" ] && CPU="$(sysctl -n machdep.cpu.brand_string 2>/dev/null)"
    RAM_MB=$(( $(sysctl -n hw.memsize 2>/dev/null || echo 0) / 1024 / 1024 ))

    DISKS_JSON=""
    local volumes; volumes="$(mac_volumes)"
    for disk in $(diskutil list internal physical 2>/dev/null | awk '/^\/dev\/disk/ { print $1 }' | head -n 16); do
        info="$(diskutil info "$disk" 2>/dev/null)"
        bytes="$(printf '%s\n' "$info" | sed -n 's/.*Disk Size:.*(\([0-9]*\) Bytes).*/\1/p' | head -1)"
        model="$(printf '%s\n' "$info" | sed -n 's/^ *Device \/ Media Name: *//p' | head -1)"
        ssd="$(printf '%s\n' "$info" | sed -n 's/^ *Solid State: *//p' | head -1)"
        proto="$(printf '%s\n' "$info" | sed -n 's/^ *Protocol: *//p' | head -1)"
        type=""; [ "$ssd" = "Yes" ] && type=ssd; [ "$proto" = "Apple Fabric" ] || [ "$proto" = "PCI-Express" ] && [ "$ssd" = "Yes" ] && type=nvme
        gb=""; [ -n "$bytes" ] && gb=$(( bytes / 1000 / 1000 / 1000 ))
        DISKS_JSON="${DISKS_JSON:+$DISKS_JSON,}{\"name\":$(js "${disk#/dev/}"),\"model\":$(js "$model"),\"size_gb\":$(jn "$gb"),\"type\":$(js "$type"),\"volumes\":$(volumes_json "${disk#/dev/}" "$volumes")}"
    done

    SECURE_BOOT=unsupported
    TPM_JSON=null
    ENCRYPTION_JSON=null
    if have fdesetup; then
        if fdesetup status 2>/dev/null | grep -q 'FileVault is On'; then ENCRYPTION_JSON='{"os_volume":"on","method":"FileVault","protectors":[]}'
        else ENCRYPTION_JSON='{"os_volume":"off","method":"FileVault","protectors":[]}'; fi
    fi

    DOMAIN="$(dsconfigad -show 2>/dev/null | sed -n 's/^ *Active Directory Domain *= *//p')"
    FALCON_AID=""
    for f in /Applications/Falcon.app/Contents/Resources/falconctl /Library/CS/falconctl; do
        if [ -x "$f" ]; then
            FALCON_AID="$("$f" stats agent_info 2>/dev/null | sed -n 's/^ *agentID: *//p' | tr -d '-' | tr 'A-F' 'a-f' | head -1)"
            break
        fi
    done
    LAST_USER="$(stat -f '%Su' /dev/console 2>/dev/null)"
    [ "$LAST_USER" = "root" ] && LAST_USER="$(last -20 2>/dev/null | awk '$1 != "reboot" && $1 != "shutdown" && $1 != "root" && $1 != "" { print $1; exit }')"

    ADAPTERS_JSON=""
    local port="" devname="" adapter_count=0
    while IFS= read -r line; do
        case "$line" in
            "Hardware Port: "*) port="${line#Hardware Port: }" ;;
            "Device: "*) devname="${line#Device: }" ;;
            "Ethernet Address: "*)
                [ "$adapter_count" -ge 32 ] && continue
                mac="$(printf '%s' "${line#Ethernet Address: }" | tr 'a-f' 'A-F')"
                case "$mac" in ""|N/A) continue ;; esac
                case "$port" in
                    Wi-Fi|AirPort) type=wifi; bus=pci ;;
                    *Bluetooth*) type=bluetooth; bus="" ;;
                    *Thunderbolt\ Bridge*) type=virtual; bus=virtual ;;
                    *Thunderbolt*) type=ethernet; bus=thunderbolt ;;
                    *USB*|*LAN*|*Dock*) type=usb_dock; bus=usb ;;
                    *iPhone*|*iPad*) type=cellular; bus=usb ;;
                    *) type=ethernet; bus=pci ;;
                esac
                physical=true; [ "$bus" = virtual ] && physical=false
                if laa "$mac" && [ "$type" != wifi ]; then physical=false; type=virtual; bus=virtual; fi
                desc="$port ($devname)"; case "$port" in *"($devname)"*) desc="$port" ;; esac
                ips=""; dhcp=null
                a="$(ipconfig getifaddr "$devname" 2>/dev/null)"; [ -n "$a" ] && ips="$(js "$a")"
                gws="$(netstat -rn -f inet 2>/dev/null | awk -v d="$devname" '$1 == "default" && $4 == d && $2 ~ /^[0-9.]+$/ { print $2 }' | js_lines 8)"
                # The DNS servers scutil lists for this interface (scoped resolvers name it in "if_index : 6 (en0)").
                dns="$(scutil --dns 2>/dev/null | awk -v d="$devname" '/^DNS configuration \(for scoped queries\)/ { s = 1 }
                    s && /^resolver #/ { n = 0 } s && /nameserver\[[0-9]+\]/ { ns[n++] = $3 }
                    s && /if_index/ && index($0, "(" d ")") { for (i = 0; i < n; i++) print ns[i] }' | js_lines 8)"
                if [ -n "$a" ]; then
                    if ipconfig getpacket "$devname" >/dev/null 2>&1; then dhcp=true; else dhcp=false; fi
                fi
                ADAPTERS_JSON="${ADAPTERS_JSON:+$ADAPTERS_JSON,}{\"mac\":$(js "$mac"),\"type\":$(js "$type"),\"bus\":$(js "$bus"),\"physical\":$physical,\"description\":$(js "$desc"),\"ips\":[$ips],\"gateways\":[$gws],\"dns_servers\":[$dns],\"dhcp\":$dhcp}"
                adapter_count=$(( adapter_count + 1 ))
                ;;
        esac
    done <<EOF
$(networksetup -listallhardwareports 2>/dev/null)
EOF
}

mac_software() {
    # Prints one "name<TAB>version<TAB>publisher" line per application bundle. Without a day: macOS keeps none, and the dates
    # of the files are those of the maker or change on their own.
    local app plist name version bid
    find /Applications /Library/Application\ Support -maxdepth 3 -name '*.app' -type d -prune 2>/dev/null | while IFS= read -r app; do
        plist="$app/Contents/Info.plist"
        [ -r "$plist" ] || continue
        name="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleDisplayName' "$plist" 2>/dev/null || /usr/libexec/PlistBuddy -c 'Print :CFBundleName' "$plist" 2>/dev/null)"
        [ -z "$name" ] && name="$(basename "$app" .app)"
        version="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$plist" 2>/dev/null)"
        bid="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$plist" 2>/dev/null)"
        case "$bid" in com.apple.*) continue ;; esac
        printf '%s\t%s\t%s\n' "$name" "$version" "$(printf '%s' "$bid" | cut -d. -f2)"
    done
}

# -----------------------------------------------------------------------------------------------------------------------
# Payload
# -----------------------------------------------------------------------------------------------------------------------

# Own values from the scripts in $CUSTOM_DIR. They run as root, so the folder and each script must belong to root and
# be writable by root only; anything else is skipped.
# run_value_scripts DIR LABEL OUT: runs the executable scripts in DIR (owned by root, not writable by group or others)
# and appends what they print to OUT.
run_with_timeout() {
    local secs="$1" script="$2" out="$3"
    if have timeout; then
        timeout -k 5 "$secs" "$script" >> "$out" 2>/dev/null
        return $?
    fi
    # Fallback for macOS (no GNU timeout): run with a watchdog subshell. The watchdog waits for its sleep in the
    # background, so stopping the watchdog also stops the sleep (it would otherwise stay behind for the whole time).
    local pid watchdog rc=0
    "$script" >> "$out" 2>/dev/null &
    pid=$!
    (
        nap=""
        trap '[ -n "$nap" ] && kill "$nap" 2>/dev/null; exit 0' TERM
        sleep "$secs" & nap=$!; wait "$nap"
        kill -TERM "$pid" 2>/dev/null
        sleep 5 & nap=$!; wait "$nap"
        kill -KILL "$pid" 2>/dev/null
    ) >/dev/null 2>&1 &
    watchdog=$!
    wait "$pid" 2>/dev/null || rc=$?
    kill "$watchdog" 2>/dev/null || true
    wait "$watchdog" 2>/dev/null || true
    [ "$rc" = 143 ] || [ "$rc" = 137 ] && return 124
    return "$rc"
}

run_value_scripts() {
    local dir="$1" label="$2" out="$3" f rc
    if ! root_dir_ok "$dir"; then
        log WARN "$dir must be a folder (no symlink) that belongs to root and is not writable by group or others, below folders of root; its scripts were not run."
        return 0
    fi
    while IFS= read -r f; do
        [ -n "$f" ] || continue
        run_with_timeout "$CUSTOM_TIMEOUT" "$f" "$out"
        rc=$?
        printf '\n' >> "$out"
        [ "$rc" = 0 ] || log WARN "$label $f ended with exit code $rc (124: stopped after ${CUSTOM_TIMEOUT}s)."
    done <<EOF_CUSTOM
$(find "$dir" -mindepth 1 -maxdepth 1 -type f -uid 0 -perm -u+x ! -perm -g+w ! -perm -o+w 2>/dev/null | LC_ALL=C sort)
EOF_CUSTOM
}

# Own values: the extensions from TopFeed (managed.d, only with --allow-extensions), then the device's own scripts in
# custom.d, which win for the same name.
custom_values() {
    CUSTOM_JSON=null
    local out use_managed=0
    [ "$ALLOW_EXTENSIONS" = 1 ] && [ -d "$MANAGED_DIR" ] && use_managed=1
    [ -d "$CUSTOM_DIR" ] || [ "$use_managed" = 1 ] || return 0
    if [ "$(id -u)" != "0" ]; then log WARN "The scripts in custom.d and managed.d run only when the agent runs as root."; return 0; fi
    out="$(mktemp)"
    [ "$use_managed" = 1 ] && run_value_scripts "$MANAGED_DIR" "Extension" "$out"
    [ -d "$CUSTOM_DIR" ] && run_value_scripts "$CUSTOM_DIR" "Own script" "$out"
    CUSTOM_JSON="$(LC_ALL=C awk '
        function esc(v,   out, i, c, n) {
            out = ""; n = length(v)
            for (i = 1; i <= n; i++) {
                c = substr(v, i, 1)
                if (c == "\\") out = out "\\\\"
                else if (c == "\"") out = out "\\\""
                else if (c < " ") out = out " "
                else out = out c
            }
            return "\"" out "\""
        }
        {
            line = $0; sub(/\r$/, "", line)
            if (line ~ /^[ \t]*#/) next
            i = index(line, "="); if (i < 2) next
            k = tolower(substr(line, 1, i - 1)); gsub(/^[ \t]+|[ \t]+$/, "", k)
            v = substr(line, i + 1); gsub(/^[ \t]+|[ \t]+$/, "", v)
            if (k !~ /^[a-z0-9_]+$/ || length(k) > 40) next
            if (length(v) > 1000) v = substr(v, 1, 1000)
            if (!(k in val)) { if (n >= 50) next; order[++n] = k }
            val[k] = v
        }
        END {
            if (n == 0) { printf "null"; exit }
            printf "{"
            for (i = 1; i <= n; i++) printf "%s\"%s\":%s", (i > 1 ? "," : ""), order[i], esc(val[order[i]])
            printf "}"
        }' "$out")"
    rm -f "$out"
}

# -----------------------------------------------------------------------------------------------------------------------
# Accounts and access (agent 1.8 and later): only with --collect-access, and not when TopFeed's check-in answer says it
# does not take them. Of an SSH key only its type, size, fingerprint, comment and options go to TopFeed, never the key;
# no password or hash leaves the device. Each part is read on its own: what fails is named in "unread".
# -----------------------------------------------------------------------------------------------------------------------
MAX_ACCESS_ITEMS=500
MAX_KEYS_PER_USER=50
# Fields of the lists below are separated by this character: tab is whitespace for "read" and empty fields would vanish.
US="$(printf '\037')"

# ISO time (UTC) of Unix seconds $1; nothing for no number or a time before 1980.
iso_epoch() {
    case "${1:-}" in ''|*[!0-9]*) return 0 ;; esac
    [ "$1" -ge 315532800 ] || return 0
    if [ "$OS_KIND" = "Darwin" ]; then date -u -r "$1" '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null; else date -u -d "@$1" '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null; fi
    return 0
}

# JSON objects (comma separated) of the lines on stdin, fields separated by $US. $1 names the fields with their kind:
# "name:s admin:b bits:n members:l" (s text, null when empty; b true/false; n number; l texts separated by commas).
# Fields after the named ones are left out.
us_json() {
    LC_ALL=C awk -F "$US" -v spec="$1" '
        function esc(v,   out, i, c, len) {
            if (v == "") return "null"
            out = ""; len = length(v)
            for (i = 1; i <= len; i++) {
                c = substr(v, i, 1)
                if (c == "\\") out = out "\\\\"
                else if (c == "\"") out = out "\\\""
                else if (c < " ") out = out " "
                else out = out c
            }
            return "\"" out "\""
        }
        function val(v, kind,   parts, k, cnt, out) {
            if (kind == "b") return v == "true" ? "true" : v == "false" ? "false" : "null"
            if (kind == "n") return v ~ /^[0-9]+$/ ? v : "null"
            if (kind == "l") {
                cnt = split(v, parts, ","); out = ""
                for (k = 1; k <= cnt && k <= 501; k++) if (parts[k] != "") out = out (out == "" ? "" : ",") esc(parts[k])
                return "[" out "]"
            }
            return esc(v)
        }
        BEGIN { cols = split(spec, s, " "); for (i = 1; i <= cols; i++) { split(s[i], p, ":"); name[i] = p[1]; kind[i] = p[2] } }
        NF {
            line = ""
            for (i = 1; i <= cols; i++) line = line (i > 1 ? "," : "") "\"" name[i] "\":" val($i, kind[i])
            printf "%s{%s}", (count++ ? "," : ""), line
        }'
}

# Last logon per user, newest first: lines "user<US>ISO time". Linux: lastlog, then wtmp (last); dates read with GNU date.
linux_login_times() {
    local u d
    {
        have lastlog && LC_ALL=C lastlog 2>/dev/null | LC_ALL=C awk 'NR > 1 && !/\*\*/ {
            if (match($0, /[A-Z][a-z][a-z] [A-Z][a-z][a-z] +[0-9]+ [0-9:]+ [+-][0-9][0-9][0-9][0-9] [0-9][0-9][0-9][0-9]/)) print $1 "\t" substr($0, RSTART, RLENGTH) }'
        have last && LC_ALL=C last -F -w 2>/dev/null | LC_ALL=C awk '$1 !~ /^(reboot|shutdown|wtmp|btmp|runlevel)$/ && NF {
            if (match($0, /[A-Z][a-z][a-z] [A-Z][a-z][a-z] +[0-9]+ [0-9:]+ [0-9][0-9][0-9][0-9]/)) print $1 "\t" substr($0, RSTART, RLENGTH) }'
    } | awk -F '\t' 'NF == 2 && !seen[$1]++' | head -n 2000 | while IFS="$(printf '\t')" read -r u d; do
        d="$(date -u -d "$d" '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null)" && [ -n "$d" ] && printf '%s%s%s\n' "$u" "$US" "$d"
    done
    return 0
}

# Members of the groups that give administrator rights, comma separated (from the lines of access_groups in $1).
admin_members() { awk -F "$US" '$2 == "true" { print $3 }' "$1" | tr '\n' ',' | tr -s ','; }

# Groups: name, admin, members (comma separated). Linux: sudo, wheel and admin. macOS: admin, and who may use Remote
# Login and Screen Sharing when they are limited to some users.
access_groups() {
    local g line members
    if [ "$OS_KIND" = "Darwin" ]; then
        for g in admin com.apple.access_ssh com.apple.access_screensharing; do
            dscl . -read "/Groups/$g" PrimaryGroupID >/dev/null 2>&1 || continue
            members="$(dscl . -read "/Groups/$g" GroupMembership 2>/dev/null | sed -n 's/^GroupMembership: *//p' | tr -s ' ' ',')"
            printf '%s%s%s%s%s\n' "$g" "$US" "$([ "$g" = admin ] && echo true || echo false)" "$US" "$members"
        done
    else
        for g in sudo wheel admin; do
            line="$(getent group "$g" 2>/dev/null || grep "^$g:" /etc/group 2>/dev/null)" || continue
            [ -n "$line" ] || continue
            printf '%s%strue%s%s\n' "$g" "$US" "$US" "$(printf '%s' "$line" | head -n 1 | cut -d: -f4)"
        done
    fi
    return 0
}

# Local accounts that can be people: root, and Linux UID_MIN to UID_MAX (/etc/login.defs). Lines: name, full name,
# enabled, admin, last logon, password last set, password never expires, UID, home. Needs root for the password dates.
# $1: login times, $2: groups.
linux_accounts() {
    local uid_min uid_max
    uid_min="$(awk '$1 == "UID_MIN" { print $2 }' /etc/login.defs 2>/dev/null)"; case "$uid_min" in ''|*[!0-9]*) uid_min=1000 ;; esac
    uid_max="$(awk '$1 == "UID_MAX" { print $2 }' /etc/login.defs 2>/dev/null)"; case "$uid_max" in ''|*[!0-9]*) uid_max=60000 ;; esac
    {
        sed 's/^/L:/' "$1"
        [ -r /etc/shadow ] && sed 's/^/S:/' /etc/shadow
        sed 's/^/P:/' /etc/passwd
    } | LC_ALL=C awk -v us="$US" -v min="$uid_min" -v max="$uid_max" -v today="$(( $(now_s) / 86400 ))" -v admins=",$(admin_members "$2")," '
        # ISO date of a day count since 1970 (the dates in /etc/shadow).
        function iso(days,   z, era, doe, yoe, y, doy, mp, d, m) {
            z = days + 719468; era = int(z / 146097); doe = z - era * 146097
            yoe = int((doe - int(doe / 1460) + int(doe / 36524) - int(doe / 146096)) / 365)
            y = yoe + era * 400; doy = doe - (365 * yoe + int(yoe / 4) - int(yoe / 100)); mp = int((5 * doy + 2) / 153)
            d = doy - int((153 * mp + 2) / 5) + 1; m = mp < 10 ? mp + 3 : mp - 9; if (m <= 2) y++
            return sprintf("%04d-%02d-%02dT00:00:00Z", y, m, d)
        }
        { tag = substr($0, 1, 2); rest = substr($0, 3) }
        tag == "L:" { split(rest, l, us); if (!(l[1] in login)) login[l[1]] = l[2]; next }
        tag == "S:" { split(rest, s, ":"); shadowed[s[1]] = 1; lastchg[s[1]] = s[3]; maxdays[s[1]] = s[5]; expire[s[1]] = s[8]; next }
        tag == "P:" {
            split(rest, p, ":"); name = p[1]; uid = p[3]
            if (name == "" || uid !~ /^[0-9]+$/) next
            if (uid != 0 && (uid < min + 0 || uid > max + 0 || uid == 65534)) next
            full = p[5]; sub(/,.*/, "", full)
            enabled = (p[7] ~ /(nologin|false)$/) ? "false" : "true"
            set = ""; never = ""
            if (name in shadowed) {
                if (expire[name] ~ /^[0-9]+$/ && expire[name] + 0 < today + 0) enabled = "false"
                if (lastchg[name] ~ /^[0-9]+$/ && lastchg[name] + 0 > 0) set = iso(lastchg[name] + 0)
                never = (maxdays[name] == "" || maxdays[name] + 0 >= 99999 || maxdays[name] + 0 < 0) ? "true" : "false"
            }
            admin = (uid == 0 || index(admins, "," name ",") > 0) ? "true" : "false"
            print name us full us enabled us admin us login[name] us set us never us uid us p[6]
        }' | head -n $((MAX_ACCESS_ITEMS + 1))
    return 0
}

# macOS: root and the accounts from UID 500 without a leading "_" (the system's own). Same lines as linux_accounts.
mac_accounts() {
    local name uid admins admin info
    admins=",$(admin_members "$2"),"
    dscl . -list /Users UniqueID 2>/dev/null | awk '$1 !~ /^_/ && $2 ~ /^[0-9]+$/ && ($2 == 0 || $2 >= 500)' | head -n $((MAX_ACCESS_ITEMS + 1)) |
    while read -r name uid; do
        admin=false
        { [ "$uid" = 0 ] || [ "${admins#*",$name,"}" != "$admins" ]; } && admin=true
        info="$(dscl . -read "/Users/$name" RealName UserShell NFSHomeDirectory AuthenticationAuthority Password accountPolicyData 2>/dev/null)"
        printf '%s\n' "$info" | LC_ALL=C awk -v us="$US" -v name="$name" -v uid="$uid" -v admin="$admin" '
            /^RealName:/ { v = $0; sub(/^RealName: */, "", v); if (v != "") real = v; else want = "real"; next }
            want == "real" { v = $0; sub(/^ +/, "", v); real = v; want = ""; next }
            /^UserShell:/ { shell = $2 }
            /^NFSHomeDirectory:/ { home = $2 }
            /DisabledUser/ { disabled = 1 }
            /^Password: \*$/ { disabled = 1 }
            /<key>passwordLastSetTime<\/key>/ { want = "set"; next }
            /<key>lastLoginTimestamp<\/key>/ { want = "login"; next }
            want == "set" || want == "login" { v = $0; gsub(/<[^>]*>|[ \t]/, "", v); sub(/\..*/, "", v); t[want] = v; want = "" }
            END {
                enabled = (disabled || shell ~ /(false|nologin)$/) ? "false" : "true"
                print name us real us enabled us admin us t["login"] us t["set"] us "" us uid us home
            }'
    done | while IFS="$US" read -r name real enabled admin login set never uid home; do
        login="$(iso_epoch "$login")"
        [ -n "$login" ] || login="$(awk -F "$US" -v u="$name" '$1 == u { print $2; exit }' "$1")"
        printf '%s\n' "$name$US$real$US$enabled$US$admin$US$login$US$(iso_epoch "$set")$US$never$US$uid$US$home"
    done
    return 0
}

# macOS: last logon per user from "last", newest first ("user<US>ISO time"). It prints no year: a date ahead of today
# belongs to the year before.
mac_login_times() {
    local u d t now year
    have last || return 0
    now="$(now_s)"; year="$(date '+%Y')"
    LC_ALL=C last 2>/dev/null | LC_ALL=C awk '$1 !~ /^(reboot|shutdown|wtmp)$/ && NF {
        if (match($0, /[A-Z][a-z][a-z] [A-Z][a-z][a-z] +[0-9]+ [0-9][0-9]:[0-9][0-9]/)) print $1 "\t" substr($0, RSTART, RLENGTH) }' |
        awk -F '\t' 'NF == 2 && !seen[$1]++' | head -n 500 | while IFS="$(printf '\t')" read -r u d; do
        t="$(LC_ALL=C date -j -f '%a %b %d %H:%M %Y' "$d $year" '+%s' 2>/dev/null)" || continue
        [ "$t" -gt $((now + 86400)) ] && t="$(LC_ALL=C date -j -f '%a %b %d %H:%M %Y' "$d $((year - 1))" '+%s' 2>/dev/null)"
        t="$(iso_epoch "$t")" && [ -n "$t" ] && printf '%s%s%s\n' "$u" "$US" "$t"
    done
    return 0
}

# Home folders under /home (macOS: /Users): who used the device. Lines: user (the owner), folder, last logon, loaded.
access_profiles() {
    local base d owner
    base=/home; [ "$OS_KIND" = "Darwin" ] && base=/Users
    for d in "$base"/*; do
        [ -d "$d" ] && [ ! -L "$d" ] || continue
        case "${d##*/}" in Shared|Guest|.*|lost+found|"Deleted Users") continue ;; esac
        if [ "$OS_KIND" = "Darwin" ]; then owner="$(stat -f %Su "$d" 2>/dev/null)"; else owner="$(stat -c %U "$d" 2>/dev/null)"; fi
        case "$owner" in ''|UNKNOWN|*[!A-Za-z0-9._@\\-]*) owner="${d##*/}" ;; esac
        printf '%s%s%s%s%s%s\n' "$owner" "$US" "$d" "$US" "$(awk -F "$US" -v u="$owner" '$1 == u { print $2; exit }' "$1")" "$US"
    done | head -n $((MAX_ACCESS_ITEMS + 1))
    return 0
}

# The SSH server's settings as it applies them: "keyword value" in lower case (paths keep their case). sshd -T where it
# runs (root), else sshd_config with its Include files up to the first Match block, the first value of each counting.
sshd_config_lines() {
    local f="$1" depth="${2:-0}" line pat inc
    [ -r "$f" ] && [ "$depth" -lt 4 ] || return 0
    while IFS= read -r line || [ -n "$line" ]; do
        line="$(trim "$line")"
        case "$line" in
            [Ii][Nn][Cc][Ll][Uu][Dd][Ee][[:space:]]*)
                for pat in ${line#*[[:space:]]}; do
                    case "$pat" in /*) ;; *) pat="/etc/ssh/$pat" ;; esac
                    for inc in $pat; do sshd_config_lines "$inc" $((depth + 1)); done
                done ;;
            *) printf '%s\n' "$line" ;;
        esac
    done < "$f"
}
sshd_settings() {
    local bin out
    bin="$(command -v sshd 2>/dev/null)"; [ -z "$bin" ] && [ -x /usr/sbin/sshd ] && bin=/usr/sbin/sshd
    [ -n "$bin" ] || return 1
    if [ "$(id -u)" = 0 ] && out="$("$bin" -T 2>/dev/null)" && [ -n "$out" ]; then :; else
        out="$(sshd_config_lines /etc/ssh/sshd_config | awk '{ k = tolower($1) } k ~ /^#/ || k == "" { next } k == "match" { exit } { print }')"
    fi
    # "Keyword value" or "Keyword=value"; the first value of a keyword counts.
    printf '%s\n' "$out" | awk '{
        if (!match($0, /^[ \t]*[A-Za-z0-9]+/)) next
        k = tolower(substr($0, RSTART, RLENGTH)); gsub(/[ \t]/, "", k)
        v = substr($0, RSTART + RLENGTH); sub(/^[ \t]*=?[ \t]*/, "", v); sub(/[ \t]+$/, "", v)
        if (v == "" || seen[k]++) next
        if (k != "authorizedkeysfile") v = tolower(v)
        print k " " v }'
    return 0
}

# Fingerprint and size of a key ("type" "base64"): "bits<US>SHA256:..." from ssh-keygen, else computed with openssl
# (the size then only where the type tells it).
ssh_fingerprint() {
    local tmp out fp bits=""
    if have ssh-keygen; then
        tmp="$(mktemp)" && printf '%s %s\n' "$1" "$2" > "$tmp"
        out="$(ssh-keygen -l -E sha256 -f "$tmp" 2>/dev/null | head -n 1)"
        rm -f "$tmp"
        case "$out" in [0-9]*" SHA256:"*) printf '%s%s%s' "${out%% *}" "$US" "$(printf '%s' "$out" | awk '{ print $2 }')"; return 0 ;; esac
    fi
    have openssl || return 1
    fp="$(printf '%s' "$2" | openssl base64 -d -A 2>/dev/null | openssl dgst -sha256 -binary 2>/dev/null | openssl base64 -A 2>/dev/null | tr -d '=')"
    [ -n "$fp" ] || return 1
    case "$1" in *ed25519*) bits=256 ;; *nistp256*) bits=256 ;; *nistp384*) bits=384 ;; *nistp521*) bits=521 ;; esac
    printf '%s%sSHA256:%s' "$bits" "$US" "$fp"
}

# Keys of one authorized_keys file (no link, at most 1 MB): lines user, file, type, bits, fingerprint, comment, options.
read_authorized_keys() {
    local user="$1" file="$2" type b64 comment opts fp size
    [ -f "$file" ] && [ ! -L "$file" ] && [ -r "$file" ] || return 0
    size="$(wc -c < "$file" 2>/dev/null | tr -d ' ')"
    case "$size" in ''|*[!0-9]*) return 0 ;; esac
    [ "$size" -le 1048576 ] || return 0
    LC_ALL=C awk -v us="$US" '
        { sub(/\r$/, ""); line = " " $0 }
        $0 ~ /^[ \t]*#/ || NF == 0 { next }
        match(line, /[ \t](sk-)?(ssh-(rsa|dss|ed25519)|ecdsa-sha2-nistp(256|384|521))(@openssh\.com)?[ \t]+AAAA[A-Za-z0-9+\/]+=*/) {
            opts = substr(line, 2, RSTART - 1); key = substr(line, RSTART + 1, RLENGTH - 1); rest = substr(line, RSTART + RLENGTH)
            sub(/^[ \t]+/, "", opts); sub(/[ \t]+$/, "", opts); split(key, kp, /[ \t]+/)
            sub(/^[ \t]+/, "", rest); sub(/[ \t]+$/, "", rest); gsub(/[\t\037]/, " ", rest); gsub(/[\t\037]/, " ", opts)
            print kp[1] us kp[2] us substr(rest, 1, 255) us substr(opts, 1, 500)
        }' "$file" | head -n $((MAX_KEYS_PER_USER + 1)) | while IFS="$US" read -r type b64 comment opts; do
        # A pipeline runs in a subshell: a file tells access_json that fingerprints could not be made.
        fp="$(ssh_fingerprint "$type" "$b64")" || { : > "$ACCESS_DIR/no-fingerprint"; continue; }
        printf '%s\n' "$user$US$file$US$type$US${fp%%"$US"*}$US${fp#*"$US"}$US$comment$US$opts"
    done
    return 0
}

# Keys of the accounts and home folders: user<US>home lines in $1, the AuthorizedKeysFile patterns of sshd in $2.
access_keys() {
    local user home pat path seen=""
    while IFS="$US" read -r user home; do
        [ -n "$user" ] && [ -n "$home" ] && [ -d "$home" ] || continue
        case "$seen" in *"|$home|"*) continue ;; esac
        seen="$seen|$home|"
        for pat in $2; do
            [ "$pat" = none ] && continue
            path="$(printf '%s' "$pat" | sed -e "s|%h|$home|g" -e "s|%u|$user|g" -e 's|%%|%|g')"
            case "$path" in /*) ;; *) path="$home/$path" ;; esac
            read_authorized_keys "$user" "$path"
        done
    done < "$1"
    return 0
}

linux_ssh_state() {   # "running enabled" (true/false)
    local running=false enabled=false u
    if have systemctl && [ -d /run/systemd/system ]; then
        for u in ssh.service sshd.service ssh.socket sshd.socket; do
            systemctl is-active --quiet "$u" 2>/dev/null && running=true
            [ "$(systemctl is-enabled "$u" 2>/dev/null)" = enabled ] && enabled=true
        done
    fi
    if [ "$running" = false ]; then
        if have pgrep; then pgrep -x sshd >/dev/null 2>&1 && running=true
        else ps -e -o comm= 2>/dev/null | grep -qx sshd && running=true; fi
    fi
    echo "$running $enabled"
}

# Linux: firewalld or ufw active. False when one of them is installed and neither runs; unknown without them (rules
# set with nftables or iptables directly are not judged).
linux_firewall() {
    local state="" out
    if have firewall-cmd; then
        out="$(firewall-cmd --state 2>/dev/null)"
        if [ "$out" = running ]; then echo true; return; fi
        state=false
    fi
    if have ufw; then
        out="$(LC_ALL=C ufw status 2>/dev/null | head -n 1)"
        case "$out" in *"Status: active"*) echo true; return ;; *"Status: inactive"*) state=false ;; esac
    fi
    echo "$state"
}

# macOS: whether a launchd service of the system is switched on (Remote Login, Screen Sharing). Off when not listed.
mac_service_on() {
    case "$(launchctl print-disabled system 2>/dev/null | awk -v l="\"$1\"" '$1 == l { print $3 }' | head -n 1)" in
        false|enabled) echo true ;;
        *) echo false ;;
    esac
}

access_json() {
    local dir unread="" sshd ssh_running=false ssh_enabled=false password="" root="" port="" keyfiles fw="" screen="" ard=""
    dir="$(mktemp -d)" || { printf 'null'; return 0; }
    ACCESS_DIR="$dir"
    if [ "$OS_KIND" = "Darwin" ]; then mac_login_times > "$dir/logins"; else linux_login_times > "$dir/logins"; fi
    access_groups > "$dir/groups"
    if [ "$OS_KIND" = "Darwin" ]; then mac_accounts "$dir/logins" "$dir/groups" > "$dir/accounts"
    else
        linux_accounts "$dir/logins" "$dir/groups" > "$dir/accounts"
        [ -r /etc/shadow ] || unread="${unread:+$unread,}$(js "password dates and expiry: /etc/shadow needs root")"
    fi
    access_profiles "$dir/logins" > "$dir/profiles"

    sshd="$(sshd_settings)" || sshd=""
    keyfiles="$(printf '%s\n' "$sshd" | sed -n 's/^authorizedkeysfile //p')"
    [ -n "$keyfiles" ] || keyfiles=".ssh/authorized_keys .ssh/authorized_keys2"
    { awk -F "$US" '{ print $1 FS $9 }' "$dir/accounts"; awk -F "$US" '{ print $1 FS $2 }' "$dir/profiles"; } > "$dir/homes"
    access_keys "$dir/homes" "$keyfiles" | head -n $((MAX_ACCESS_ITEMS + 1)) > "$dir/keys"
    [ -e "$dir/no-fingerprint" ] && unread="${unread:+$unread,}$(js "SSH keys: no ssh-keygen or openssl for the fingerprints")"

    if [ "$OS_KIND" = "Darwin" ]; then
        ssh_enabled="$(mac_service_on com.openssh.sshd)"; ssh_running="$ssh_enabled"
        screen="$(mac_service_on com.apple.screensharing)"
        if pgrep -x ARDAgent >/dev/null 2>&1; then ard=true; else ard=false; fi
        case "$(/usr/libexec/ApplicationFirewall/socketfilterfw --getglobalstate 2>/dev/null)" in
            *"State = 0"*|*disabled*) fw=false ;; *"State = "[12]*|*enabled*) fw=true ;;
        esac
    else
        set -- $(linux_ssh_state); ssh_running="$1"; ssh_enabled="$2"
        fw="$(linux_firewall)"
    fi
    if [ -n "$sshd" ]; then
        local pw kbd pam
        pw="$(printf '%s\n' "$sshd" | sed -n 's/^passwordauthentication //p')"
        kbd="$(printf '%s\n' "$sshd" | sed -n 's/^kbdinteractiveauthentication //p;s/^challengeresponseauthentication //p' | head -n 1)"
        pam="$(printf '%s\n' "$sshd" | sed -n 's/^usepam //p')"
        # Passwords also come through keyboard-interactive when PAM asks for them. The defaults are sshd's own.
        if [ "${pw:-yes}" = yes ] || { [ "${kbd:-yes}" = yes ] && [ "${pam:-no}" = yes ]; }; then password=true; else password=false; fi
        root="$(printf '%s\n' "$sshd" | sed -n 's/^permitrootlogin //p')"; [ "$root" = without-password ] && root=prohibit-password
        port="$(printf '%s\n' "$sshd" | sed -n 's/^port //p' | head -n 1)"
        [ -n "$port" ] || port=22
        root="${root:-prohibit-password}"
    else
        ssh_running=false; ssh_enabled=false
    fi
    local server=false
    { [ "$ssh_running" = true ] || [ "$ssh_enabled" = true ]; } && server=true

    printf '{"complete":true,"unread":[%s],' "$unread"
    printf '"accounts":[%s],' "$(us_json "name:s full_name:s enabled:b admin:b last_logon:s password_last_set:s password_never_expires:b id:s" < "$dir/accounts")"
    printf '"groups":[%s],' "$(us_json "name:s admin:b members:l" < "$dir/groups")"
    printf '"profiles":[%s],' "$(us_json "user:s path:s last_used:s loaded:b" < "$dir/profiles")"
    printf '"ssh_keys":[%s],' "$(us_json "user:s file:s type:s bits:n fingerprint:s comment:s options:s" < "$dir/keys")"
    printf '"remote":{"rdp":null,"rdp_nla":null,"rdp_port":null,"ssh_server":%s,"ssh_running":%s,"ssh_password_login":%s,"ssh_root_login":%s,"ssh_port":%s,' \
        "$server" "$(jb "$ssh_running")" "$(jb "$password")" "$(js "$root")" "$(jn "$port")"
    printf '"winrm":null,"firewall_enabled":%s,"firewall_profiles_off":null,"screen_sharing":%s,"remote_management":%s}}' "$(jb "$fw")" "$(jb "$screen")" "$(jb "$ard")"
    rm -rf "$dir"
}

# The installed software in a fixed order, whatever the language settings of the run are. Of equal entries (one application
# in two folders) the one with the newest day.
software_list() {
    local tmp rc=0
    tmp="$(mktemp)" || return 1
    if [ "$OS_KIND" = "Darwin" ]; then mac_software > "$tmp" || rc=1; else linux_software > "$tmp" || rc=1; fi
    LC_ALL=C sort -u "$tmp" | LC_ALL=C awk -F '\t' '
        { entry = $1 FS $2 FS $3; if (NR > 1 && entry != last) print line; last = entry; line = $0 }
        END { if (NR) print line }'
    rm -f "$tmp"
    return "$rc"
}

# A short fingerprint of the list in the file (digits and a dot). Nothing for an empty list: that one could not be read.
# Without the days: a repair is no change, and an update from an agent before 1.10, which had none, is no change either.
software_fingerprint() {
    if grep -q . "$1"; then cut -f 1-3 < "$1" | cksum | awk '{ print $1 "." $2 }'; fi
}

# Succeeds when software was installed, updated or removed since the last report TopFeed accepted.
software_changed() {
    local before now tmp
    [ "$WITH_SOFTWARE" = 1 ] || return 1
    before="$(state_get_version SOFTWARE_SEEN)"
    [ -n "$before" ] || return 1
    tmp="$(mktemp)" || return 1
    now=""
    software_list > "$tmp" && now="$(software_fingerprint "$tmp")"
    rm -f "$tmp"
    [ -n "$now" ] && [ "$now" != "$before" ]
}

SOFTWARE_REPORTED=""   # the fingerprint of the software in the report of this run
build_payload() {
    if [ "$OS_KIND" = "Darwin" ]; then mac_collect; else linux_collect; fi

    SOFTWARE_JSON=null; SW_COMPLETE=false; SW_COUNT=0
    if [ "$WITH_SOFTWARE" = 1 ]; then
        local tmp
        tmp="$(mktemp)"
        if software_list > "$tmp"; then
            SW_COMPLETE=true
            SOFTWARE_REPORTED="$(software_fingerprint "$tmp")"
            SW_COUNT="$(grep -c . "$tmp")"
            [ "$SW_COUNT" -gt 5000 ] && SW_COMPLETE=false
            SOFTWARE_JSON="[$(head -5000 "$tmp" | LC_ALL=C awk -F '\t' '
                function esc(v,   out, i, c, n) {
                    if (v == "") return "null"
                    out = ""; n = length(v)
                    for (i = 1; i <= n; i++) {
                        c = substr(v, i, 1)
                        if (c == "\\") out = out "\\\\"
                        else if (c == "\"") out = out "\\\""
                        else if (c < " ") out = out " "
                        else out = out c
                    }
                    return "\"" out "\""
                }
                $1 != "" {
                    pub = $3; sub(/ *<[^>]*>/, "", pub); if (length(pub) <= 2) pub = ""
                    printf "%s{\"name\":%s,\"version\":%s,\"publisher\":%s,\"scope\":\"machine\",\"upgrade_code\":null,\"package_family_name\":null,\"architecture\":null,\"installed_on\":%s}", (n++ ? "," : ""), esc($1), esc($2), esc(pub), esc($4)
                }')]"
        fi
        rm -f "$tmp"
    fi

    custom_values
    ACCESS_JSON=null
    [ "$COLLECT_ACCESS" = 1 ] && [ "$ACCESS_WANTED" != false ] && ACCESS_JSON="$(access_json)"

    local now
    now="$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
    # Taken last, so the warnings of collecting this report come along as well.
    NOTES_TAKEN_AT="$now"
    cat <<JSON
{"schema_version":"$SCHEMA_VERSION","agent_id":$(js "$(agent_id)"),"agent_version":"$AGENT_VERSION","collected_at":"$now",
"hostname":$(js "$HOSTNAME_V"),"serial_number":$(js "$SERIAL"),"smbios_uuid":$(js "$UUID_V"),
"manufacturer":$(js "$MANUFACTURER"),"model":$(js "$MODEL"),"chassis_type":$(js "$CHASSIS"),"is_virtual":$(jb "$IS_VIRTUAL"),"vdi":null,
"os":{"family":$(js "$OS_FAMILY"),"name":$(js "$OS_NAME"),"version":$(js "$OS_VERSION"),"build":$(js "$OS_BUILD")},
"hardware":{"cpu":$(js "$CPU"),"ram_mb":$(jn "$RAM_MB"),"disks":[$DISKS_JSON]},
"security":{"bitlocker":$ENCRYPTION_JSON,"secure_boot":$(js "$SECURE_BOOT"),"tpm":$TPM_JSON,"bios_password":${BIOS_PASSWORD_JSON:-null}},
"identity":{"entra_device_id":null,"ad_object_guid":null,"intune_device_id":null,"falcon_aid":$(js "$FALCON_AID"),"splashtop_id":null,"domain":$(js "$DOMAIN"),"last_user_upn":$(js "$LAST_USER")},
"network_adapters":[$ADAPTERS_JSON],
"software_inventory_complete":$SW_COMPLETE,"all_user_profiles_enumerated":true,
"software":$SOFTWARE_JSON,"custom_values":$CUSTOM_JSON,"access":$ACCESS_JSON,"agent_notes":$(notes_json)}
JSON
}

# -----------------------------------------------------------------------------------------------------------------------
# Sending
# -----------------------------------------------------------------------------------------------------------------------

RESPONSE_FILE=""
RESP_STATUS=""

# POST a JSON file with retries for network errors, 429 and 5xx. Prints the HTTP code ("000" when unreachable);
# the body is in $RESPONSE_FILE. Extra arguments are curl header options.
post_json() {
    local url="$1" file="$2" attempt code wait out
    shift 2
    for attempt in 1 2 3 4; do
        # $CURL_TLS is empty or "-k" (unquoted on purpose). curl does not follow redirects here.
        out="$(curl -sS $CURL_TLS -o "$RESPONSE_FILE" -w '%{http_code} %{redirect_url}' --max-time 60 \
            -H 'Content-Type: application/json; charset=utf-8' "$@" --data-binary "@$file" "$url" 2>/dev/null)" || out="000 "
        code="${out%% *}"
        case "$code" in
            # A redirect is an answer, not an outage: trying again does not help. Said here, once.
            3??) log ERROR "$(redirect_text "$url" "${out#* }")"; echo "$code"; return ;;
            429|5??|000) ;;
            *) echo "$code"; return ;;
        esac
        wait=$(( (1 << attempt) * 15 + RANDOM % 30 ))
        [ "$wait" -gt 300 ] && wait=300
        log_transient WARN "Request to $url failed (HTTP $code); attempt $attempt of 4"
        [ "$attempt" -lt 4 ] && sleep "$wait"
    done
    echo "$code"
}

# What to tell the administrator when the server answers with a redirect. redirect_text URL LOCATION
redirect_text() {
    local url="$1" to path="" bare plain=""
    to="$(printf '%s' "${2:-}" | tr -d '[:cntrl:]' | cut -c1-300)"
    if [ -z "$to" ]; then
        echo "The server answered $url with a redirect instead of an answer. The agent does not follow redirects: use the address the server redirects to as --server."
        return
    fi
    case "$to" in http://*) plain=" That address is plain HTTP: the agent secret would be sent unencrypted." ;; esac
    # Same path as the request under another address: that address is the server to use.
    bare="${url%%\?*}"
    case "$bare" in
        */api/v1/*) path="/api/v1/${bare##*/api/v1/}" ;;
        */agent/*) path="/agent/${bare##*/agent/}" ;;
    esac
    bare="${to%%\?*}"
    if [ -n "$path" ] && [ "${bare%"$path"}" != "$bare" ] && [ -n "${bare%"$path"}" ]; then
        echo "The server answered with a redirect to ${bare%"$path"}. Use that address as --server.$plain"
    else
        echo "The server answered $url with a redirect to $to instead of an answer (a sign-in page or a proxy in front of TopFeed?). The agent does not follow redirects: use the address TopFeed itself answers on as --server.$plain"
    fi
}

# Stops at once with a clear message when the device does not trust the server certificate (curl exit 60, or 51 for
# a name mismatch on older versions). Without this the run would retry for minutes and only report "HTTP 000".
check_server_certificate() {
    local rc=0
    [ "$INSECURE" = 1 ] && return 0
    case "$SERVER" in https://*) ;; *) return 0 ;; esac
    curl -sS -o /dev/null --max-time 20 "${SERVER%/}/health/live" 2>/dev/null || rc=$?
    case "$rc" in
        60|51) die "This device does not trust the certificate of $SERVER (for example a self-signed one). Install a certificate from a trusted CA on the server, add its CA to this device, or run the agent with --insecure." ;;
    esac
    return 0
}

# "status" field of the last response.
response_status() { sed -n 's/.*"status" *: *"\([^"]*\)".*/\1/p' "$RESPONSE_FILE" 2>/dev/null | head -n 1; }

new_secret() {
    od -An -N32 -tx1 /dev/urandom | tr -d ' \n'
}

save_secret() {
    ( umask 077; make_dir "$(dirname "$SECRET_FILE")" && printf '%s\n' "$1" > "$SECRET_FILE" ) || die "Could not write $SECRET_FILE (the folder must belong to root and must not be writable by others)."
    chmod 600 "$SECRET_FILE" 2>/dev/null
}

# The enrollment key is only needed until the first successful registration; it is not kept afterwards.
forget_enrollment_key() {
    if [ -w "$CONFIG_FILE" ] && grep -q '^ENROLLMENT_KEY=' "$CONFIG_FILE"; then
        grep -v '^ENROLLMENT_KEY=' "$CONFIG_FILE" > "$CONFIG_FILE.tmp" && mv "$CONFIG_FILE.tmp" "$CONFIG_FILE"
        chmod 600 "$CONFIG_FILE"
    fi
}

enroll() {
    local agent="$1" key="$2" secret="$3" reason="$4" req code
    req="$(mktemp)"
    printf '{"agent_id":%s,"secret":%s,"hostname":%s,"serial_number":%s,"smbios_uuid":%s,"manufacturer":%s,"model":%s,"os_name":%s,"agent_version":"%s","reason":%s}' \
        "$(js "$agent")" "$(js "$secret")" "$(js "$HOSTNAME_V")" "$(js "$SERIAL")" "$(js "$UUID_V")" \
        "$(js "$MANUFACTURER")" "$(js "$MODEL")" "$(js "$OS_NAME")" "$AGENT_VERSION" "$(js "$reason")" > "$req"
    if [ -n "$key" ]; then
        code="$(post_json "${SERVER%/}/api/v1/agent/enroll" "$req" -H "X-Enrollment-Key: $key")"
    else
        code="$(post_json "${SERVER%/}/api/v1/agent/enroll" "$req")"
    fi
    rm -f "$req"
    case "$code" in 3??) log ERROR "Registration failed: the server answered with a redirect (see above)."; return 1 ;; esac
    if [ "$code" != 200 ]; then
        log ERROR "Registration failed (HTTP $code): $(head -c 500 "$RESPONSE_FILE" 2>/dev/null)"
        return 1
    fi
    save_secret "$secret"
    forget_enrollment_key
    if [ "$(response_status)" = approved ]; then log INFO "Registered and approved."
    else log INFO "Registered. An administrator has to approve this device in TopFeed (Agent approvals)."
    fi
}

# Registers if needed and sends the inventory. Succeeds when the server took it (also while waiting for approval).
send_payload() {
    local payload_file="$1" agent="$2" key="$ENROLL_KEY" round secret code kb why refused=""
    have curl || die "curl is required."
    RESPONSE_FILE="$(mktemp)"
    kb=$(( $(wc -c < "$payload_file") / 1024 ))
    for round in 1 2; do
        secret=""
        [ -r "$SECRET_FILE" ] && secret="$(trim "$(cat "$SECRET_FILE")")"
        if [ -z "$secret" ]; then
            # Said to TopFeed too: the admin sees on the Agent approvals page why the device asks again.
            if [ -n "$refused" ]; then why="$refused"
            elif [ -e "$SECRET_FILE" ]; then why="the saved credential in $SECRET_FILE is empty or cannot be read"
            else why="no saved credential in $SECRET_FILE"
            fi
            log INFO "Registering with TopFeed as agent $agent: $why."
            secret="$(new_secret)"
            enroll "$agent" "$key" "$secret" "$why. Running as $(id -un 2>/dev/null || echo unknown), agent $AGENT_VERSION." || { rm -f "$RESPONSE_FILE"; return 1; }
        fi
        code="$(post_json "${SERVER%/}/api/v1/ingest/device" "$payload_file" -H "X-Agent-Id: $agent" -H "X-Agent-Secret: $secret")"
        RESP_STATUS="$(response_status)"
        case "$code" in
            202)
                if [ "$RESP_STATUS" = pending_approval ]; then
                    log INFO "Inventory delivered (${kb} KB). Waiting for approval by an administrator."
                else
                    log INFO "Sent inventory (${kb} KB): accepted."
                    # A held inventory is replaced by the next one, so the notes stay until one is accepted.
                    clear_notes
                fi
                rm -f "$RESPONSE_FILE"; return 0 ;;
            401)
                # Unknown or revoked credential: register again (a revoked device needs a new approval).
                log WARN "Credential not accepted (${RESP_STATUS:-HTTP 401}); registering again."
                refused="TopFeed did not accept the saved credential (${RESP_STATUS:-HTTP 401})"
                rm -f "$SECRET_FILE"; key="" ;;
            403) log ERROR "This device was rejected by an administrator. No inventory is accepted."; rm -f "$RESPONSE_FILE"; return 1 ;;
            000) log_transient ERROR "Server not reachable; the next scheduled run tries again."; rm -f "$RESPONSE_FILE"; return 1 ;;
            3??) log ERROR "The inventory was not sent: the server answered with a redirect (see above)."; rm -f "$RESPONSE_FILE"; return 1 ;;
            *) log ERROR "Server rejected the inventory (HTTP $code): $(head -c 500 "$RESPONSE_FILE" 2>/dev/null)"; rm -f "$RESPONSE_FILE"; return 1 ;;
        esac
    done
    rm -f "$RESPONSE_FILE"
    return 1
}

# -----------------------------------------------------------------------------------------------------------------------
# TopFeed's signature
# -----------------------------------------------------------------------------------------------------------------------

SCRIPT_CONTEXT="topfeed-agent-script-v1"
CHECKIN_CONTEXT="topfeed-agent-checkin-v1"
SIGNING_KEY=""

# Base64, 100 to 2002 characters (checked without a regex: BSD grep allows at most 255 repetitions).
key_format_ok() {
    local k="${1:-}"
    [ "${#k}" -ge 100 ] && [ "${#k}" -le 2002 ] || return 1
    case "$k" in *[!A-Za-z0-9+/=]*) return 1 ;; esac
    return 0
}

# The key this installation uses: only with openssl at hand, otherwise the agent works as one without a key.
signing_key() { have openssl && key_format_ok "$SIGNING_KEY" && printf '%s' "$SIGNING_KEY"; }

# Same ID as TopFeed shows: the first 16 hex characters of the SHA-256 of the key.
key_id() {
    key_format_ok "${1:-}" && have openssl || return 0
    printf '%s' "$1" | openssl base64 -d -A 2>/dev/null | openssl dgst -sha256 2>/dev/null | sed 's/^.*= *//' | cut -c1-16
}

save_signing_key() {
    key_format_ok "$1" && [ -w "$CONFIG_FILE" ] || return 0
    { grep -v '^SIGNING_KEY=' "$CONFIG_FILE"; echo "SIGNING_KEY='$1'"; } > "$CONFIG_FILE.tmp" && mv "$CONFIG_FILE.tmp" "$CONFIG_FILE"
    chmod 600 "$CONFIG_FILE"
    SIGNING_KEY="$1"
}

# verify_signature KEY CONTEXT FILE SIGNATURE: succeeds when SIGNATURE (base64) is TopFeed's signature over the context
# line and FILE with KEY.
verify_signature() {
    local key="$1" context="$2" file="$3" sig="$4" dir rc=1
    key_format_ok "$key" && have openssl || return 1
    printf '%s' "$sig" | grep -Eq '^[A-Za-z0-9+/]+={0,2}$' || return 1
    dir="$(mktemp -d)" || return 1
    {
        echo "-----BEGIN PUBLIC KEY-----"
        printf '%s' "$key" | fold -w 64
        echo
        echo "-----END PUBLIC KEY-----"
    } > "$dir/key.pem"
    { printf '%s\n' "$context"; cat "$file"; } > "$dir/message"
    if printf '%s' "$sig" | openssl base64 -d -A > "$dir/sig" 2>/dev/null \
        && openssl dgst -sha256 -verify "$dir/key.pem" -signature "$dir/sig" "$dir/message" >/dev/null 2>&1; then rc=0; fi
    rm -rf "$dir"
    return $rc
}

# Signature header of a response (curl -D file); the last one counts when there were redirects.
signature_header() { grep -i '^x-topfeed-signature:' "$1" 2>/dev/null | tail -n 1 | cut -d: -f2- | tr -d ' \r\n'; }

# True only when the connection uses HTTPS with certificate verification enabled.
is_verified_https() {
    local url="${1:-$SERVER}"
    [ "$INSECURE" != 1 ] && case "$url" in https://*) return 0 ;; esac
    return 1
}

# How this installation can replace itself, reported at check-in.
update_mode() {
    local url="${1:-$SERVER}"
    if [ -n "$(signing_key)" ]; then echo signed
    elif is_verified_https "$url"; then echo tls
    else echo none
    fi
}

# -----------------------------------------------------------------------------------------------------------------------
# Check-in and update
# -----------------------------------------------------------------------------------------------------------------------

now_s() { date +%s; }

state_get() { [ -r "$STATE_FILE" ] && sed -n "s/^$1=\([0-9]*\)$/\1/p" "$STATE_FILE" | head -n 1; }
# The same for a version number (digits and dots).
state_get_version() { [ -r "$STATE_FILE" ] && sed -n "s/^$1=\([0-9.]*\)$/\1/p" "$STATE_FILE" | head -n 1; }

state_set() {
    local key="$1" value="$2" tmp
    tmp="$(mktemp)" || return 0
    { [ -r "$STATE_FILE" ] && grep -v "^$key=" "$STATE_FILE"; echo "$key=$value"; } > "$tmp" 2>/dev/null
    mv "$tmp" "$STATE_FILE" 2>/dev/null || rm -f "$tmp"
    chmod 600 "$STATE_FILE" 2>/dev/null || true
}

# Values from the check-in answer (flat JSON written by TopFeed).
json_raw() { tr -d '\n' < "$RESPONSE_FILE" | sed -n "s/.*\"$1\" *: *\([^,}]*\).*/\1/p" | head -n 1; }
json_str() { tr -d '\n' < "$RESPONSE_FILE" | sed -n "s/.*\"$1\" *: *\"\([^\"]*\)\".*/\1/p" | head -n 1; }
json_servers() {
    tr -d '\n' < "$RESPONSE_FILE" | sed -n 's/.*"servers" *: *\[\("[^"]*"\(,"[^"]*"\)*\)\].*/\1/p' | tr ',' '\n' | tr -d '" ' \
        | grep -E '^https?://[]A-Za-z0-9.:/_[-]+$' | head -n 5 | tr '\n' ' '
}

# The agent's own address first, then the other addresses TopFeed named at the last check-in (e.g. a reverse proxy).
server_list() {
    local s list="${SERVER%/}"
    for s in $FALLBACK_SERVERS; do
        case " $list " in *" ${s%/} "*) ;; *) list="$list ${s%/}" ;; esac
    done
    echo "$list"
}

save_fallback_servers() {
    local servers="$1"
    servers="$(trim "$servers")"
    [ "$servers" = "$FALLBACK_SERVERS" ] && return 0
    [ -w "$CONFIG_FILE" ] || return 0
    { grep -v '^FALLBACK_SERVERS=' "$CONFIG_FILE"; echo "FALLBACK_SERVERS='$servers'"; } > "$CONFIG_FILE.tmp" && mv "$CONFIG_FILE.tmp" "$CONFIG_FILE"
    chmod 600 "$CONFIG_FILE"
    FALLBACK_SERVERS="$servers"
}

# An automatic update that failed is not tried again at every check-in (each try is a download): the version and the
# time are remembered in the state file, and the next try for that version is 24 hours later.
update_recently_failed() {
    local version="$1" at
    [ "$(state_get_version UPDATE_FAILED_VERSION)" = "$version" ] || return 1
    at="$(state_get UPDATE_FAILED_AT)"
    [ -n "$at" ] || return 1
    [ $(( $(now_s) - at )) -ge 0 ] && [ $(( $(now_s) - at )) -lt 86400 ]
}

remember_update_failure() {
    state_set UPDATE_FAILED_VERSION "$1"
    state_set UPDATE_FAILED_AT "$(now_s)"
    log WARN "The automatic update to agent $1 failed (see the lines above); the agent tries it again in 24 hours. --update on the device tries at once."
}

own_schedule_due() {
    local last
    last="$(state_get LAST_REPORT_AT)"
    [ -z "$last" ] && return 0
    [ $(( $(now_s) - last )) -ge $(( INTERVAL * 3600 - 300 )) ]
}

# Asks TopFeed whether a report or an update is due; one attempt per address. Sets CHECKIN_CODE (000 when no address
# answered) and CHECKIN_SERVER; the answer is in $RESPONSE_FILE. With a saved TopFeed key an answer counts only when it
# is signed with that key and repeats this check-in's random value and the agent ID; otherwise the next address is tried.
CHECKIN_CODE="000"; CHECKIN_SERVER=""; CHECKIN_VERIFIED=0
platform_name() { if [ "$OS_KIND" = "Darwin" ]; then echo macos; else echo linux; fi; }
check_in() {
    local agent="$1" secret="$2" s req hdr key trust offered nonce valid out
    req="$(mktemp)"; hdr="$(mktemp)"
    key="$(signing_key)"
    for s in $(server_list); do
        nonce="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
        printf '{"agent_version":"%s","server":%s,"nonce":"%s","key_id":"%s","update_mode":"%s","platform":"%s","allow_update":%s,"allow_extensions":%s,"collect_access":%s}' \
            "$AGENT_VERSION" "$(js "$s")" "$nonce" "$(key_id "$key")" "$(update_mode "$s")" "$(platform_name)" \
            "$([ "$ALLOW_UPDATE" = 1 ] && echo true || echo false)" "$([ "$ALLOW_EXTENSIONS" = 1 ] && echo true || echo false)" \
            "$([ "$COLLECT_ACCESS" = 1 ] && echo true || echo false)" > "$req"
        out="$(curl -sS $CURL_TLS -o "$RESPONSE_FILE" -D "$hdr" -w '%{http_code} %{redirect_url}' --max-time 30 -H 'Content-Type: application/json; charset=utf-8' \
            -H "X-Agent-Id: $agent" -H "X-Agent-Secret: $secret" --data-binary "@$req" "$s/api/v1/agent/checkin" 2>/dev/null)" || out="000 "
        CHECKIN_CODE="${out%% *}"
        case "$CHECKIN_CODE" in
            3??) log WARN "Check-in at $s failed: $(redirect_text "$s/api/v1/agent/checkin" "${out#* }")"; CHECKIN_CODE="000" ;;
        esac
        [ "$CHECKIN_CODE" = "000" ] && continue
        CHECKIN_SERVER="$s"; CHECKIN_VERIFIED=0
        if [ "$CHECKIN_CODE" = 200 ]; then
            offered="$(json_str signing_key)"
            # Without a saved key, only a verified HTTPS connection may hand one over (never plain HTTP or --insecure).
            trust="$key"
            if [ -z "$trust" ] && is_verified_https "$s" && have openssl && key_format_ok "$offered"; then trust="$offered"; fi
            if [ -n "$trust" ]; then
                valid=0
                if verify_signature "$trust" "$CHECKIN_CONTEXT" "$RESPONSE_FILE" "$(signature_header "$hdr")"; then
                    if [ "$(json_str nonce)" = "$nonce" ] && [ "$(json_str agent_id)" = "$agent" ]; then valid=1
                    elif [ -n "$key" ]; then log WARN "The answer from $s is signed by TopFeed but belongs to another check-in (played again?); it was ignored."
                    fi
                elif [ -n "$key" ]; then
                    log WARN "The answer from $s is not signed with the TopFeed key this agent trusts ($(key_id "$key")); it was ignored. If TopFeed got a new key without a handover, run the install command again."
                fi
                if [ "$valid" = 0 ] && [ -n "$key" ]; then CHECKIN_CODE="000"; continue; fi
                CHECKIN_VERIFIED="$valid"
                if [ "$valid" = 1 ] && key_format_ok "$offered" && [ "$offered" != "$key" ]; then
                    save_signing_key "$offered"
                    if [ -n "$key" ]; then log INFO "TopFeed has a new signing key; the agent now trusts $(key_id "$offered")."
                    else log INFO "Saved TopFeed's signing key $(key_id "$offered")."; fi
                fi
            fi
        fi
        rm -f "$req" "$hdr"; return 0
    done
    rm -f "$req" "$hdr"
    CHECKIN_CODE="000"; CHECKIN_SERVER=""
}

# Scheduled run: check in, then decide. Exit codes: 0 report due (SERVER may now be the address that answered),
# 10 nothing due, 11 updated (the new script already reported), 1 error.
scheduled_decision() {
    local agent="$1" secret="" next minutes reason latest latest_key
    next="$(state_get NEXT_CHECK_AT)"
    # TopFeed may ask for fewer check-ins than the schedule runs; the schedule itself always runs every 10 minutes.
    if [ -n "$next" ] && [ "$(now_s)" -lt "$next" ]; then return 10; fi
    [ -r "$SECRET_FILE" ] && secret="$(trim "$(cat "$SECRET_FILE")")"
    [ -z "$secret" ] && return 0   # not registered yet: the report registers
    RESPONSE_FILE="$(mktemp)"
    check_in "$agent" "$secret"
    case "$CHECKIN_CODE" in
        200)
            minutes="$(json_raw check_minutes)"
            case "$minutes" in ''|*[!0-9]*) minutes=$CHECKIN_MINUTES ;; esac
            [ "$minutes" -lt "$CHECKIN_MINUTES" ] && minutes=$CHECKIN_MINUTES
            # Two minutes early: the schedule starts with a random delay, so a 10-minute rhythm must not skip runs.
            state_set NEXT_CHECK_AT $(( $(now_s) + minutes * 60 - 120 ))
            # Other addresses are kept (and later get the agent's secret) only from an answer TopFeed signed or that
            # came over a verified HTTPS connection, never from one anybody on the way could have written.
            if grep -q '"servers"' "$RESPONSE_FILE" && { [ "$CHECKIN_VERIFIED" = 1 ] || is_verified_https "$CHECKIN_SERVER"; }; then
                save_fallback_servers "$(json_servers)"
            fi
            if [ "$CHECKIN_SERVER" != "${SERVER%/}" ]; then
                log INFO "Reached TopFeed at $CHECKIN_SERVER ($SERVER did not answer)."
                SERVER="$CHECKIN_SERVER"
            fi
            reason="$(json_str reason)"; latest="$(json_str latest_version)"
            # An older TopFeed does not say: the device's own setting counts.
            case "$(json_raw access)" in true|false) ACCESS_WANTED="$(json_raw access)" ;; esac
            if [ "$CHECKIN_VERIFIED" = 1 ] && [ "$ALLOW_EXTENSIONS" = 1 ] && [ "$(json_raw extensions)" != null ] && grep -q '"extensions"' "$RESPONSE_FILE"; then
                sync_extensions "$agent" "$secret" "$(json_str extensions)"
            fi
            if [ "$(json_raw update)" = true ]; then
                if [ "$ALLOW_UPDATE" != 1 ]; then
                    log INFO "TopFeed offers agent $latest, but this device does not allow updates from TopFeed (--allow-update). Run --update on the device."
                elif [ "$(update_mode)" = none ]; then
                    log WARN "TopFeed offers agent $latest, but the certificate check is off and the agent has no TopFeed key (or no openssl), so it does not replace itself. Run the install command again."
                else
                    case "$latest" in ''|*[!0-9.]*) latest_key=0 ;; *) latest_key="$latest" ;; esac
                    if ! update_recently_failed "$latest_key"; then
                        if update_agent auto; then rm -f "$RESPONSE_FILE"; return 11; fi
                        remember_update_failure "$latest_key"
                    fi
                fi
            fi
            if [ "$(json_raw report)" = true ]; then
                log INFO "Report due: ${reason:-requested by TopFeed}."
            # While the device waits for approval nothing is shown in TopFeed, so a change can wait as well.
            elif [ "$(json_str status)" = ok ] && software_changed; then
                log INFO "Report due: software was installed, updated or removed since the last report."
            else
                rm -f "$RESPONSE_FILE"; return 10
            fi
            ;;
        401) log WARN "TopFeed does not know this agent (any more); registering again." ;;
        403) log ERROR "This device was rejected by an administrator. No inventory is accepted."; rm -f "$RESPONSE_FILE"; return 1 ;;
        000)
            own_schedule_due || { rm -f "$RESPONSE_FILE"; return 10; }
            log INFO "TopFeed not reachable for the check-in; reporting on the agent's own schedule (every ${INTERVAL}h)."
            ;;
        *)
            # A server before TopFeed 0.5 has no check-in (404): the agent keeps its own schedule.
            own_schedule_due || { rm -f "$RESPONSE_FILE"; return 10; }
            ;;
    esac
    rm -f "$RESPONSE_FILE"
    return 0
}

sha256_of() { openssl dgst -sha256 "$1" 2>/dev/null | sed 's/^.*= *//'; }

# sync_extensions AGENT SECRET MANIFEST: brings managed.d in line with the list in a signed check-in answer
# ("name:sha256;..."): downloads new and changed extensions, checks each against its SHA-256 from the signed list, and
# removes the ones no longer listed.
sync_extensions() {
    local agent="$1" secret="$2" manifest="$3" entry name sum path tmp f wanted=" " count=0 existed out
    local base="${CHECKIN_SERVER:-$SERVER}"
    [ "$ALLOW_EXTENSIONS" = 1 ] && have openssl || return 0
    mkdir -p "$MANAGED_DIR" && chmod 700 "$MANAGED_DIR" || return 0
    for entry in $(printf '%s' "$manifest" | tr ';' ' '); do
        case "$entry" in *[!a-z0-9_:-]*) continue ;; esac
        name="${entry%%:*}"; sum="${entry#*:}"
        printf '%s' "$name" | grep -Eq '^[a-z0-9][a-z0-9_-]{0,39}$' || continue
        printf '%s' "$sum" | grep -Eq '^[0-9a-f]{64}$' || continue
        [ "$count" -ge 50 ] && break
        count=$(( count + 1 )); wanted="$wanted$name "
        path="$MANAGED_DIR/$name"
        [ -f "$path" ] && [ "$(sha256_of "$path")" = "$sum" ] && continue
        tmp="$(mktemp "$MANAGED_DIR/.tmp.XXXXXX")" || continue
        out="$(curl -fsS $CURL_TLS --max-time 60 -w '%{http_code} %{redirect_url}' -H "X-Agent-Id: $agent" -H "X-Agent-Secret: $secret" -o "$tmp" "${base%/}/api/v1/agent/extensions/$name" 2>/dev/null)" || out="000 "
        case "${out%% *}" in
            200) ;;
            3??) log WARN "Extension $name could not be downloaded: $(redirect_text "${base%/}/api/v1/agent/extensions/$name" "${out#* }")"; rm -f "$tmp"; continue ;;
            *) log WARN "Extension $name could not be downloaded."; rm -f "$tmp"; continue ;;
        esac
        if [ "$(sha256_of "$tmp")" != "$sum" ]; then
            log WARN "Extension $name does not match the signed list from TopFeed; it was not installed."; rm -f "$tmp"; continue
        fi
        existed=0; [ -f "$path" ] && existed=1
        chmod 700 "$tmp" && mv "$tmp" "$path" || { rm -f "$tmp"; continue; }
        if [ "$existed" = 1 ]; then log INFO "Extension $name updated."; else log INFO "Extension $name installed."; fi
    done
    for f in "$MANAGED_DIR"/* "$MANAGED_DIR"/.[!.]*; do
        [ -e "$f" ] || continue
        case "$wanted" in *" $(basename "$f") "*) ;; *) rm -rf "$f"; log INFO "Extension $(basename "$f") removed." ;; esac
    done
}

# version_ge A B: succeeds when version A >= B (numeric, dot-separated).
version_ge() {
    local IFS=. i a b
    # shellcheck disable=SC2206
    a=($1); b=($2)
    for i in 0 1 2 3; do
        [ "${a[i]:-0}" -gt "${b[i]:-0}" ] 2>/dev/null && return 0
        [ "${a[i]:-0}" -lt "${b[i]:-0}" ] 2>/dev/null && return 1
    done
    return 0
}

# curl options that keep a download on HTTPS when it starts there: a redirect must not lead to plain HTTP.
curl_proto() {
    case "$1" in https://*) echo "--proto =https --proto-redir =https" ;; *) echo "--proto =http,https --proto-redir =http,https" ;; esac
}

# download_agent FILE: downloads the agent script from $SERVER to FILE and prints its version. With a TopFeed key (and
# openssl) the download must carry TopFeed's signature with that key. It must be a valid agent script (version line,
# syntax). Fails after logging why; the caller removes FILE.
download_agent() {
    local file="$1" key url hdr version probe
    key="$(signing_key)"
    url="${SERVER%/}/agent/unix"
    [ -n "$key" ] && url="$url?key=$(key_id "$key")"
    hdr="$(mktemp)" || return 1
    # $CURL_TLS and the protocol options are unquoted on purpose.
    # shellcheck disable=SC2046
    if ! curl -fsSL $CURL_TLS $(curl_proto "$url") --max-time 60 -D "$hdr" "$url" -o "$file"; then
        # A redirect that leaves HTTPS is not followed; say where the server wanted to send the agent.
        probe="$(curl -sS $CURL_TLS --max-time 20 -o /dev/null -w '%{http_code} %{redirect_url}' "$url" 2>/dev/null)" || probe=""
        case "$probe" in
            3??\ *) log ERROR "Downloading the agent from $SERVER failed: $(redirect_text "$url" "${probe#* }")" ;;
            *) log ERROR "Downloading the agent from $SERVER failed." ;;
        esac
        rm -f "$hdr"; return 1
    fi
    if [ -n "$key" ] && ! verify_signature "$key" "$SCRIPT_CONTEXT" "$file" "$(signature_header "$hdr")"; then
        log ERROR "The downloaded agent is not signed with the TopFeed key this agent trusts ($(key_id "$key")); nothing was changed."
        rm -f "$hdr"; return 1
    fi
    rm -f "$hdr"
    version="$(sed -n 's/^AGENT_VERSION="\([0-9.]*\)"$/\1/p' "$file" | head -n 1)"
    if [ -z "$version" ] || ! bash -n "$file" 2>/dev/null; then
        log ERROR "The downloaded file is not a valid TopFeed agent script; nothing was changed."; return 1
    fi
    echo "$version"
}

# Replaces the installed script with the one TopFeed hands out and installs it again with the same settings; the new
# script then sends a report. With a saved TopFeed key the download must carry TopFeed's signature with that key, and it
# must not be older than the running script ("auto": it must be newer). Succeeds when the new script is in place.
update_agent() {
    [ "$(id -u)" = "0" ] || die "Updating needs root (run with sudo)."
    [ -r "$CONFIG_FILE" ] || die "The agent is not installed on this device ($CONFIG_FILE is missing). Install it with --install."
    local target="$INSTALL_DIR/topfeed-agent.sh" new="$INSTALL_DIR/topfeed-agent.new.sh" version
    root_dir_ok "$INSTALL_DIR" || die "$(unsafe_dir_text "$INSTALL_DIR")"
    rm -f "$new"
    version="$(download_agent "$new")" || { rm -f "$new"; return 1; }
    if ! version_ge "$version" "$AGENT_VERSION" || { [ "${1:-}" = auto ] && [ "$version" = "$AGENT_VERSION" ]; }; then
        log WARN "TopFeed hands out agent $version, not newer than this one ($AGENT_VERSION); nothing was changed."; rm -f "$new"; return 1
    fi
    log INFO "Updating the agent from $AGENT_VERSION to $version."
    # The new script takes the run lock for its own report.
    if [ -n "$LOCK_DIR" ]; then rm -rf "$LOCK_DIR"; LOCK_DIR=""; fi
    local -a args=(--install --server "$INSTALLED_SERVER" --interval "${INSTALLED_INTERVAL:-4}")
    [ "$INSTALLED_INSECURE" = 1 ] && args+=(--insecure)
    if [ "$ALLOW_UPDATE" = 1 ]; then args+=(--allow-update); else args+=(--no-allow-update); fi
    if [ "$ALLOW_EXTENSIONS" = 1 ]; then args+=(--allow-extensions); else args+=(--no-allow-extensions); fi
    if [ "$COLLECT_ACCESS" = 1 ]; then args+=(--collect-access); else args+=(--no-collect-access); fi
    grep -q "^NO_SOFTWARE='1'" "$CONFIG_FILE" && args+=(--no-software)
    TOPFEED_IN_PLACE_UPDATE=1 /bin/bash "$new" "${args[@]}" || true
    rm -f "$new"
    if grep -q "^AGENT_VERSION=\"$version\"$" "$target" 2>/dev/null; then log INFO "Agent $version is installed."; return 0; fi
    log ERROR "The update did not complete; the previous script stays installed. See the lines above."
    return 1
}

acquire_lock() {
    local lock waited=0 pid
    if [ "$(id -u)" = "0" ]; then
        mkdir -p "$STATE_DIR" 2>/dev/null || true
        [ ! -e "$STATE_DIR" ] || root_dir_ok "$STATE_DIR" || die "$(unsafe_dir_text "$STATE_DIR")"
        lock="$STATE_DIR/run.lock"
    else lock="${TMPDIR:-/tmp}"; lock="${lock%/}/topfeed-agent-$(id -u).lock"; fi
    [ -w "$(dirname "$lock")" ] || { log WARN "Cannot create the run lock in $(dirname "$lock"); continuing without it."; return 0; }
    while ! mkdir "$lock" 2>/dev/null; do
        pid="$(cat "$lock/pid" 2>/dev/null || true)"
        if { [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; } || [ -n "$(find "$lock" -maxdepth 0 -mmin +30 2>/dev/null)" ]; then
            rm -rf "$lock"; continue   # left behind by a run that died
        fi
        [ "$waited" -ge 300 ] && die "Another agent run is still in progress."
        [ "$waited" -eq 0 ] && log INFO "Another agent run is in progress; waiting for it to finish."
        sleep 2; waited=$(( waited + 2 ))
    done
    echo $$ > "$lock/pid"
    LOCK_DIR="$lock"
}

# -----------------------------------------------------------------------------------------------------------------------
# Install / uninstall
# -----------------------------------------------------------------------------------------------------------------------

install_agent() {
    [ "$(id -u)" = "0" ] || die "Installing needs root (run with sudo)."
    [ -n "$SERVER" ] || die "The server is required: --server https://..."
    local target="$INSTALL_DIR/topfeed-agent.sh" self="${BASH_SOURCE[0]:-}" d bad tmp=""
    # The folders must be root's alone, and so must everything already in them: a folder or file another user put
    # there beforehand is not taken over. The exception is custom.d: what is not root's there is only left out.
    for d in "$INSTALL_DIR" "$STATE_DIR" "$(dirname "$CONFIG_FILE")"; do
        make_dir "$d" || die "$(unsafe_dir_text "$d")"
        bad="$(foreign_entry "$d")"
        [ -z "$bad" ] || die "$bad was not created by root (it belongs to another user, is a symlink or is a folder writable by others). Check and remove it, then install again."
    done
    custom_dir_warnings
    # The script is written next to its place and moved there: a running agent (an update starts this installation
    # from the old script) keeps reading its own file, and a download that fails leaves the installed script alone.
    if [ -n "$self" ] && [ -f "$self" ] && [ "$self" != "$target" ]; then
        tmp="$(mktemp "$INSTALL_DIR/.topfeed-agent.XXXXXX")" || die "Could not write to $INSTALL_DIR."
        cp "$self" "$tmp" || { rm -f "$tmp"; die "Could not copy the agent to $INSTALL_DIR."; }
    elif [ ! -f "$self" ]; then
        # Started via "curl | bash": fetch the script from the server. With the TopFeed key in this script (and openssl)
        # the download must be signed with it.
        have curl || die "curl is required."
        tmp="$(mktemp "$INSTALL_DIR/.topfeed-agent.XXXXXX")" || die "Could not write to $INSTALL_DIR."
        download_agent "$tmp" > /dev/null || { rm -f "$tmp"; die "Could not download the agent from $SERVER."; }
    fi
    if [ -n "$tmp" ]; then
        chmod 700 "$tmp" && mv -f "$tmp" "$target" || { rm -f "$tmp"; die "Could not write $target."; }
    fi
    chmod 700 "$target"
    {
        echo "# TopFeed agent configuration (readable by root only)"
        echo "SERVER='$SERVER'"
        echo "INTERVAL='$INTERVAL'"
        [ "$INSECURE" = 1 ] && echo "INSECURE='1'"
        [ "$WITH_SOFTWARE" = 0 ] && echo "NO_SOFTWARE='1'"
        # Kept only until the first registration succeeds.
        [ -n "$ENROLL_KEY" ] && [ ! -s "$SECRET_FILE" ] && echo "ENROLLMENT_KEY='$ENROLL_KEY'"
        # Learned from TopFeed at check-ins; kept so an update does not forget them.
        [ -n "$FALLBACK_SERVERS" ] && echo "FALLBACK_SERVERS='$FALLBACK_SERVERS'"
        # TopFeed's signing key: the one in this script (an update only runs a script signed with the saved key), else
        # the saved one.
        key_format_ok "$SIGNING_KEY" && echo "SIGNING_KEY='$SIGNING_KEY'"
        # Written in any case, so a later update can tell "off" from "installed before the switch existed".
        echo "ALLOW_UPDATE='$ALLOW_UPDATE'"
        echo "ALLOW_EXTENSIONS='$ALLOW_EXTENSIONS'"
        echo "COLLECT_ACCESS='$COLLECT_ACCESS'"
    } > "$CONFIG_FILE"
    chmod 600 "$CONFIG_FILE"
    agent_id > /dev/null
    log INFO "Updates started by TopFeed: $([ "$ALLOW_UPDATE" = 1 ] && echo allowed || echo 'not allowed (--allow-update)'). Extensions from TopFeed: $([ "$ALLOW_EXTENSIONS" = 1 ] && echo allowed || echo 'not allowed (--allow-extensions)'). Accounts and access: $([ "$COLLECT_ACCESS" = 1 ] && echo 'collected while TopFeed takes them' || echo 'not collected (--collect-access)')."
    [ "$ALLOW_EXTENSIONS" = 1 ] || rm -rf "$MANAGED_DIR"
    if ! key_format_ok "$SIGNING_KEY"; then
        log INFO "No TopFeed signing key in this script; the agent gets it at its first check-in over a verified connection."
    elif have openssl; then
        log INFO "The agent trusts TopFeed's signing key $(key_id "$SIGNING_KEY")."
    else
        log WARN "openssl is missing, so the agent cannot check TopFeed's signature: it replaces itself only over a verified connection."
    fi

    if [ "$OS_KIND" = "Darwin" ]; then
        local plist="/Library/LaunchDaemons/$LAUNCHD_LABEL.plist"
        local plist_tmp
        plist_tmp="$(mktemp)"
        cat > "$plist_tmp" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LAUNCHD_LABEL</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$target</string><string>--scheduled</string></array>
  <key>StartInterval</key><integer>$(( CHECKIN_MINUTES * 60 ))</integer>
  <key>RunAtLoad</key><true/>
  <key>StandardErrorPath</key><string>$LOG_FILE</string>
</dict>
</plist>
PLIST
        local plist_changed=1
        [ -f "$plist" ] && cmp -s "$plist" "$plist_tmp" && plist_changed=0
        mv "$plist_tmp" "$plist"
        chmod 644 "$plist"
        # During an automatic in-place update triggered by launchd itself, bootout would kill this process before
        # bootstrap runs. Since $target is updated in place and the plist is unchanged, keep the running job loaded.
        if [ "${TOPFEED_IN_PLACE_UPDATE:-0}" != "1" ] || [ "$plist_changed" = "1" ]; then
            launchctl bootout system "$plist" 2>/dev/null || true
            launchctl bootstrap system "$plist" || die "launchctl bootstrap failed."
        fi
        log INFO "Installed agent $AGENT_VERSION; launchd job $LAUNCHD_LABEL checks in with TopFeed every $CHECKIN_MINUTES minutes (own report interval if TopFeed cannot be asked: ${INTERVAL}h)."
    elif have systemctl && [ -d /run/systemd/system ]; then
        cat > /etc/systemd/system/topfeed-agent.service <<UNIT
[Unit]
Description=TopFeed inventory agent
Wants=network-online.target
After=network-online.target

[Service]
Type=oneshot
ExecStart=/bin/bash $target --scheduled
Nice=10
UNIT
        cat > /etc/systemd/system/topfeed-agent.timer <<UNIT
[Unit]
Description=TopFeed agent check-in every ${CHECKIN_MINUTES} minutes

[Timer]
OnBootSec=5min
OnUnitActiveSec=${CHECKIN_MINUTES}min
RandomizedDelaySec=2min

[Install]
WantedBy=timers.target
UNIT
        chmod 644 /etc/systemd/system/topfeed-agent.service /etc/systemd/system/topfeed-agent.timer
        systemctl daemon-reload
        systemctl enable --now topfeed-agent.timer >/dev/null 2>&1 || die "Could not enable the systemd timer."
        log INFO "Installed agent $AGENT_VERSION; systemd timer topfeed-agent.timer checks in with TopFeed every $CHECKIN_MINUTES minutes (own report interval if TopFeed cannot be asked: ${INTERVAL}h)."
    elif [ -d /etc/cron.d ] && { have cron || have crond || [ -x /usr/sbin/cron ] || [ -x /usr/sbin/crond ]; }; then
        local minute=$(( RANDOM % CHECKIN_MINUTES ))
        echo "$minute-59/$CHECKIN_MINUTES * * * * root /bin/bash $target --scheduled >/dev/null 2>&1" > /etc/cron.d/topfeed-agent
        chmod 644 /etc/cron.d/topfeed-agent
        log INFO "Installed agent $AGENT_VERSION; cron job /etc/cron.d/topfeed-agent checks in with TopFeed every $CHECKIN_MINUTES minutes (own report interval if TopFeed cannot be asked: ${INTERVAL}h)."
    else
        die "No scheduler found (neither systemd nor cron). Install cron, or run $target regularly yourself."
    fi
}

uninstall_agent() {
    [ "$(id -u)" = "0" ] || die "Uninstalling needs root (run with sudo)."
    if [ "$OS_KIND" = "Darwin" ]; then
        launchctl bootout system "/Library/LaunchDaemons/$LAUNCHD_LABEL.plist" 2>/dev/null || true
        rm -f "/Library/LaunchDaemons/$LAUNCHD_LABEL.plist"
    else
        if have systemctl; then
            systemctl disable --now topfeed-agent.timer >/dev/null 2>&1 || true
            rm -f /etc/systemd/system/topfeed-agent.service /etc/systemd/system/topfeed-agent.timer
            systemctl daemon-reload 2>/dev/null || true
        fi
        rm -f /etc/cron.d/topfeed-agent
        rm -rf /etc/topfeed "$STATE_DIR"
    fi
    rm -rf "$INSTALL_DIR"
    echo "TopFeed agent removed."
}

# -----------------------------------------------------------------------------------------------------------------------
# Main
# -----------------------------------------------------------------------------------------------------------------------

# The comment block at the top of the script, without the leading "# ".
usage() { awk 'NR > 1 && !/^#/ { exit } NR > 1' "${BASH_SOURCE[0]:-$0}" 2>/dev/null | sed 's/^# \{0,1\}//'; }

# An option that takes a value must have one ("shift 2" would otherwise fail and the loop never end).
need_value() { [ $# -ge 2 ] || die "Option $1 needs a value (see --help)."; }

while [ $# -gt 0 ]; do
    case "$1" in
        --server) need_value "$@"; SERVER="${2:-}"; shift 2 ;;
        --server=*) SERVER="${1#*=}"; shift ;;
        --enrollment-key|--api-key) need_value "$@"; ENROLL_KEY="${2:-}"; shift 2 ;;
        --enrollment-key=*|--api-key=*) ENROLL_KEY="${1#*=}"; shift ;;
        --install) ACTION=install; shift ;;
        --uninstall) ACTION=uninstall; shift ;;
        --update) ACTION=update; shift ;;
        --scheduled) ACTION=scheduled; shift ;;
        --dry-run) DRY_RUN=1; shift ;;
        --interval) need_value "$@"; INTERVAL="${2:-}"; shift 2 ;;
        --interval=*) INTERVAL="${1#*=}"; shift ;;
        --no-software) WITH_SOFTWARE=0; shift ;;
        --allow-update) ALLOW_UPDATE=1; shift ;;
        --no-allow-update) ALLOW_UPDATE=0; shift ;;
        --allow-extensions) ALLOW_EXTENSIONS=1; shift ;;
        --no-allow-extensions) ALLOW_EXTENSIONS=0; shift ;;
        --collect-access) COLLECT_ACCESS=1; shift ;;
        --no-collect-access) COLLECT_ACCESS=0; shift ;;
        --insecure|-k) INSECURE=1; shift ;;
        --no-insecure) INSECURE=0; shift ;;
        -h|--help) usage; exit 0 ;;
        *) die "Unknown option: $1 (see --help)" ;;
    esac
done

# As root: the agent's folders, where they exist, must be root's alone before anything is read from them (root_dir_ok).
if [ "$(id -u)" = "0" ] && [ "$ACTION" != uninstall ]; then
    for d in "$INSTALL_DIR" "$STATE_DIR" "$(dirname "$CONFIG_FILE")"; do
        if [ -e "$d" ] || [ -L "$d" ]; then root_dir_ok "$d" || die "$(unsafe_dir_text "$d")"; fi
    done
fi

# Parameters win over environment variables, then the installed config, then the configuration block above.
INSTALLED_SERVER=""; INSTALLED_KEY=""; INSTALLED_INTERVAL=""; INSTALLED_INSECURE=""; FALLBACK_SERVERS=""
INSTALLED_ALLOW_UPDATE="-"; INSTALLED_ALLOW_EXTENSIONS="-"   # "-": not in the config (installed before agent 1.5)
INSTALLED_COLLECT_ACCESS="-"   # not in the config: installed before agent 1.8
if [ -r "$CONFIG_FILE" ]; then
    grep -q '^COLLECT_ACCESS=' "$CONFIG_FILE" && INSTALLED_COLLECT_ACCESS="$(sed -n "s/^COLLECT_ACCESS='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    grep -q '^ALLOW_UPDATE=' "$CONFIG_FILE" && INSTALLED_ALLOW_UPDATE="$(sed -n "s/^ALLOW_UPDATE='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    grep -q '^ALLOW_EXTENSIONS=' "$CONFIG_FILE" && INSTALLED_ALLOW_EXTENSIONS="$(sed -n "s/^ALLOW_EXTENSIONS='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    SIGNING_KEY="$(sed -n "s/^SIGNING_KEY='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_SERVER="$(sed -n "s/^SERVER='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_KEY="$(sed -n "s/^ENROLLMENT_KEY='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_INTERVAL="$(sed -n "s/^INTERVAL='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_INSECURE="$(sed -n "s/^INSECURE='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    FALLBACK_SERVERS="$(sed -n "s/^FALLBACK_SERVERS='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    # Remembered by --install: scheduled runs start the script without options.
    [ "$ACTION" != install ] && grep -q "^NO_SOFTWARE='1'" "$CONFIG_FILE" && WITH_SOFTWARE=0
fi
[ -z "$SERVER" ] && SERVER="${TOPFEED_SERVER:-}"
[ -z "$SERVER" ] && SERVER="$INSTALLED_SERVER"
[ -z "$SERVER" ] && SERVER="$(placeholder "$CONFIGURED_SERVER")"
[ -z "$ENROLL_KEY" ] && ENROLL_KEY="${TOPFEED_ENROLLMENT_KEY:-${TOPFEED_API_KEY:-}}"
[ -z "$ENROLL_KEY" ] && ENROLL_KEY="$INSTALLED_KEY"
[ -z "$ENROLL_KEY" ] && ENROLL_KEY="$(placeholder "$CONFIGURED_ENROLLMENT_KEY")"
# An explicit --insecure / --no-insecure wins, then the environment, then the value written into the script.
[ -n "$INSECURE" ] || case "${TOPFEED_INSECURE:-}" in 1) INSECURE=1 ;; 0) INSECURE=0 ;; esac
[ -n "$INSECURE" ] || [ "$(placeholder "$CONFIGURED_INSECURE")" != 1 ] || INSECURE=1
# The installed setting only counts for scheduled runs; a new --install without --insecure switches it off again.
[ -n "$INSECURE" ] || [ "$ACTION" = install ] || [ "$INSTALLED_INSECURE" != 1 ] || INSECURE=1
[ -n "$INSECURE" ] || INSECURE=0
# --allow-update / --allow-extensions / --collect-access: an explicit option wins, then the environment, then the value written into the
# script, then the installed setting (not for --install: a new installation decides again). One exception: an update
# started by an agent before 1.5 (which does not pass the option) keeps updates allowed, because that agent allowed them.
resolve_allow() {   # resolve_allow CURRENT ENV CONFIGURED INSTALLED
    if [ -n "$1" ]; then echo "$1"; return; fi
    case "$2" in 1) echo 1; return ;; 0) echo 0; return ;; esac
    [ "$(placeholder "$3")" = 1 ] && { echo 1; return; }
    if [ "$4" != "-" ]; then
        if [ "$ACTION" != install ] && [ "$4" = 1 ]; then echo 1; else echo 0; fi
        return
    fi
    echo 0
}
ARG_ALLOW_UPDATE="$ALLOW_UPDATE"
ALLOW_UPDATE="$(resolve_allow "$ALLOW_UPDATE" "${TOPFEED_ALLOW_UPDATE:-}" "$CONFIGURED_ALLOW_UPDATE" "$INSTALLED_ALLOW_UPDATE")"
if [ "$ACTION" = install ] && [ -z "$ARG_ALLOW_UPDATE" ] && [ "$INSTALLED_ALLOW_UPDATE" = "-" ] && [ -r "$CONFIG_FILE" ] && [ "$(basename "${BASH_SOURCE[0]:-x}")" = "topfeed-agent.new.sh" ] \
    && [ -z "${TOPFEED_ALLOW_UPDATE:-}" ] && [ "$(placeholder "$CONFIGURED_ALLOW_UPDATE")" != 1 ]; then
    ALLOW_UPDATE=1
fi
ALLOW_EXTENSIONS="$(resolve_allow "$ALLOW_EXTENSIONS" "${TOPFEED_ALLOW_EXTENSIONS:-}" "$CONFIGURED_ALLOW_EXTENSIONS" "$INSTALLED_ALLOW_EXTENSIONS")"
COLLECT_ACCESS="$(resolve_allow "$COLLECT_ACCESS" "${TOPFEED_COLLECT_ACCESS:-}" "$CONFIGURED_COLLECT_ACCESS" "$INSTALLED_COLLECT_ACCESS")"
CURL_TLS=""
if [ "$INSECURE" = 1 ]; then
    CURL_TLS="-k"
    log WARN "The server certificate is not verified (--insecure). Install a trusted certificate on the server and remove this option."
fi
# A new installation (or an update, which runs the new script with --install) takes the key written into this script.
if [ "$ACTION" = install ] && key_format_ok "$(placeholder "$CONFIGURED_SIGNING_KEY")"; then SIGNING_KEY="$(placeholder "$CONFIGURED_SIGNING_KEY")"; fi
[ -z "$INTERVAL" ] && INTERVAL="${TOPFEED_INTERVAL_HOURS:-}"
[ -z "$INTERVAL" ] && INTERVAL="$INSTALLED_INTERVAL"
[ -z "$INTERVAL" ] && INTERVAL=4
case "$INTERVAL" in ''|*[!0-9]*) die "--interval must be a whole number of hours." ;; esac
[ "$INTERVAL" -ge 1 ] && [ "$INTERVAL" -le 24 ] || die "--interval must be between 1 and 24."
case "$SERVER" in ""|https://*|http://localhost*|http://127.0.0.1*) ;; http://*) log WARN "The server URL does not use HTTPS; the agent secret is sent unencrypted." ;; *) die "Server URL must start with https://" ;; esac
case "$ENROLL_KEY" in *"'"*|*'"'*|*' '*) die "The enrollment key contains invalid characters." ;; esac
# Both values end up in single quotes in agent.conf, which is sourced as shell code.
if [ -n "$SERVER" ] && ! printf '%s\n' "$SERVER" | grep -Eq '^https?://[]A-Za-z0-9.:/_[-]+$'; then
    die "The server URL contains invalid characters."
fi

PAYLOAD_FILE="$(mktemp)"
LOCK_DIR=""
trap 'rm -f "$PAYLOAD_FILE"; [ -n "$LOCK_DIR" ] && rm -rf "$LOCK_DIR"' EXIT

case "$ACTION" in
    uninstall) uninstall_agent; exit 0 ;;
    install) install_agent ;;
    update)
        [ -n "$SERVER" ] || die "The server is required: --server https://..."
        have curl || die "curl is required."
        update_agent; exit $? ;;
    scheduled)
        [ -n "$SERVER" ] || die "The server is required: --server https://..."
        have curl || die "curl is required."
        # A report still running (software inventory can take a while): this check-in is simply skipped.
        lock_pid="$(cat "$STATE_DIR/run.lock/pid" 2>/dev/null || true)"
        case "$lock_pid" in ''|*[!0-9]*) ;; *) kill -0 "$lock_pid" 2>/dev/null && exit 0 ;; esac
        acquire_lock
        rc=0; scheduled_decision "$(agent_id)" || rc=$?
        case "$rc" in
            10|11) exit 0 ;;
            0) ;;
            *) exit 1 ;;
        esac
        ;;
esac

build_payload > "$PAYLOAD_FILE" || die "Collecting the inventory failed."

if [ "$DRY_RUN" = 1 ]; then
    cat "$PAYLOAD_FILE"
    echo >&2
    log INFO "Dry run: nothing was sent. Software entries: $SW_COUNT."
    exit 0
fi
[ -n "$SERVER" ] || die "The server is required: --server https://..."
# One run at a time: after an install, launchd (RunAtLoad) or a timer can start a run while this one is still going.
# Two parallel first runs would register twice with different secrets.
check_server_certificate
[ -n "$LOCK_DIR" ] || acquire_lock
send_payload "$PAYLOAD_FILE" "$(agent_id)" || exit 1
state_set LAST_REPORT_AT "$(now_s)"
[ -z "$SOFTWARE_REPORTED" ] || state_set SOFTWARE_SEEN "$SOFTWARE_REPORTED"
