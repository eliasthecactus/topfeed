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
# Options:
#   --server URL            Base URL of the TopFeed server
#   --enrollment-key KEY    Optional: approve this device without waiting for an admin (alias --api-key)
#   --install           Install to /usr/local/lib/topfeed and schedule runs (systemd timer, cron or launchd)
#   --uninstall         Remove the schedule and the installation
#   --dry-run           Collect and print the payload, send nothing
#   --interval HOURS    Report interval when installed (default 4)
#   --no-software       Do not collect installed software. Remembered by --install.
#   --insecure          Accept a server certificate the device does not trust (self-signed). Alias -k.
#                       The connection is still encrypted, but the server is not verified. Remembered by --install.
#   --no-insecure       Verify the certificate again, also when the script or the installation has --insecure set.
#   --help
# Own values: put executable scripts into /etc/topfeed/custom.d (macOS: /Library/Application Support/TopFeed/custom.d),
# owned by root and writable by root only. Each one prints lines "name=value", for example "risk_score=42"; names are
# lower-case letters, digits and underscores. The agent runs them on every report as root (at most 60 seconds each)
# and sends the values; TopFeed stores them as custom fields. --dry-run shows them under custom_values.
# Environment variables TOPFEED_SERVER, TOPFEED_ENROLLMENT_KEY, TOPFEED_INTERVAL_HOURS, TOPFEED_DRY_RUN=1,
# TOPFEED_NO_SOFTWARE=1 and TOPFEED_INSECURE=1 (or 0)
# work as well (note: sudo drops the environment unless you use sudo -E).

# -----------------------------------------------------------------------------------------------------------------------
# Configuration. Write your server here to run the script without parameters. The enrollment key is optional:
# without it the device waits for approval by an administrator. (The admin UI download fills these in for you.)
CONFIGURED_SERVER='__TOPFEED_SERVER__'
CONFIGURED_ENROLLMENT_KEY='__TOPFEED_ENROLLMENT_KEY__'
# Set to 1 to accept a server certificate the device does not trust (same as --insecure).
CONFIGURED_INSECURE='__TOPFEED_INSECURE__'
# -----------------------------------------------------------------------------------------------------------------------

set -u
umask 077

AGENT_VERSION="1.2.0"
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
AGENT_ID_FILE="$STATE_DIR/agent-id"
SECRET_FILE="$STATE_DIR/agent-secret"
# Without root the ID and secret are kept in the user's home so repeated runs report as the same agent.
if [ "$(id -u)" != "0" ] && [ -n "${HOME:-}" ]; then
    AGENT_ID_FILE="$HOME/.topfeed-agent-id"
    SECRET_FILE="$HOME/.topfeed-agent-secret"
fi
LAUNCHD_LABEL="ch.topfeed.agent"

SERVER=""; ENROLL_KEY=""; ACTION="run"; DRY_RUN="${TOPFEED_DRY_RUN:-0}"; INTERVAL=""; WITH_SOFTWARE=1; INSECURE=""
[ "${TOPFEED_NO_SOFTWARE:-0}" = 1 ] && WITH_SOFTWARE=0

# -----------------------------------------------------------------------------------------------------------------------
# Helpers
# -----------------------------------------------------------------------------------------------------------------------

log() {
    local level="$1"; shift
    local line
    line="$(date '+%Y-%m-%d %H:%M:%S') [$level] $*"
    echo "$line" >&2
    if [ -w "$(dirname "$LOG_FILE")" ] && [ "$(id -u)" = "0" ]; then echo "$line" >> "$LOG_FILE" 2>/dev/null || true; fi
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

# JSON bool from "true"/"false".
jb() { case "${1:-}" in true) printf 'true' ;; false) printf 'false' ;; *) printf 'null' ;; esac; }

read_file() { [ -r "$1" ] && trim "$(cat "$1" 2>/dev/null)"; }

agent_id() {
    local id=""
    [ -r "$AGENT_ID_FILE" ] && id="$(trim "$(cat "$AGENT_ID_FILE")")"
    case "$id" in
        ????????-????-????-????-????????????) echo "$id"; return ;;
    esac
    if have uuidgen; then id="$(uuidgen | tr 'A-Z' 'a-z')"
    elif [ -r /proc/sys/kernel/random/uuid ]; then id="$(cat /proc/sys/kernel/random/uuid)"
    else id="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n' | sed 's/\(........\)\(....\)\(....\)\(....\)\(............\)/\1-\2-4\3-\4-\5/' | cut -c1-36)"
    fi
    mkdir -p "$(dirname "$AGENT_ID_FILE")" 2>/dev/null && echo "$id" > "$AGENT_ID_FILE" 2>/dev/null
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
            DISKS_JSON="${DISKS_JSON:+$DISKS_JSON,}{\"model\":$(js "$model"),\"size_gb\":$gb,\"type\":$(js "$type")}"
        done <<EOF
$(lsblk -dbn -o NAME,SIZE,ROTA,TRAN,TYPE 2>/dev/null | awk '$NF == "disk" { print $1, $2, $3, ($5 == "" ? "-" : $4) }')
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

    DOMAIN=""
    if have realm; then DOMAIN="$(realm list --name-only 2>/dev/null | head -1)"; fi
    FALCON_AID=""
    if [ -x /opt/CrowdStrike/falconctl ]; then
        FALCON_AID="$(/opt/CrowdStrike/falconctl -g --aid 2>/dev/null | sed -n 's/.*aid="\{0,1\}\([0-9a-fA-F]\{32\}\).*/\1/p' | tr 'A-F' 'a-f')"
    fi
    LAST_USER="$(last -w -n 20 2>/dev/null | awk '$1 != "reboot" && $1 != "wtmp" && $1 != "" { print $1; exit }')"

    ADAPTERS_JSON=""
    for dev in /sys/class/net/*; do
        [ -e "$dev" ] || continue
        name="$(basename "$dev")"
        [ "$name" = "lo" ] && continue
        mac="$(read_file "$dev/address" | tr 'a-f' 'A-F')"
        case "$mac" in ""|00:00:00:00:00:00) continue ;; esac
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
        desc="$name"
        [ -r "$dev/device/uevent" ] && d="$(sed -n 's/^DRIVER=//p' "$dev/device/uevent")" && [ -n "$d" ] && desc="$name ($d)"
        ips=""
        if have ip; then
            for a in $(ip -o addr show dev "$name" 2>/dev/null | awk '{ print $4 }' | cut -d/ -f1 | grep -v '^fe80' | head -16); do
                ips="${ips:+$ips,}$(js "$a")"
            done
        fi
        ADAPTERS_JSON="${ADAPTERS_JSON:+$ADAPTERS_JSON,}{\"mac\":$(js "$mac"),\"type\":$(js "$type"),\"bus\":$(js "$bus"),\"physical\":$physical,\"description\":$(js "$desc"),\"ips\":[$ips]}"
    done
}

linux_software() {
    # Prints one "name<TAB>version<TAB>publisher" line per package.
    if have dpkg-query; then
        dpkg-query -W -f='${binary:Package}\t${Version}\t${Maintainer}\n' 2>/dev/null
    elif have rpm; then
        rpm -qa --qf '%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\n' 2>/dev/null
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
    for disk in $(diskutil list internal physical 2>/dev/null | awk '/^\/dev\/disk/ { print $1 }'); do
        info="$(diskutil info "$disk" 2>/dev/null)"
        bytes="$(printf '%s\n' "$info" | sed -n 's/.*Disk Size:.*(\([0-9]*\) Bytes).*/\1/p' | head -1)"
        model="$(printf '%s\n' "$info" | sed -n 's/^ *Device \/ Media Name: *//p' | head -1)"
        ssd="$(printf '%s\n' "$info" | sed -n 's/^ *Solid State: *//p' | head -1)"
        proto="$(printf '%s\n' "$info" | sed -n 's/^ *Protocol: *//p' | head -1)"
        type=""; [ "$ssd" = "Yes" ] && type=ssd; [ "$proto" = "Apple Fabric" ] || [ "$proto" = "PCI-Express" ] && [ "$ssd" = "Yes" ] && type=nvme
        gb=""; [ -n "$bytes" ] && gb=$(( bytes / 1000 / 1000 / 1000 ))
        DISKS_JSON="${DISKS_JSON:+$DISKS_JSON,}{\"model\":$(js "$model"),\"size_gb\":$(jn "$gb"),\"type\":$(js "$type")}"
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
    local port="" devname=""
    while IFS= read -r line; do
        case "$line" in
            "Hardware Port: "*) port="${line#Hardware Port: }" ;;
            "Device: "*) devname="${line#Device: }" ;;
            "Ethernet Address: "*)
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
                ips=""
                a="$(ipconfig getifaddr "$devname" 2>/dev/null)"; [ -n "$a" ] && ips="$(js "$a")"
                ADAPTERS_JSON="${ADAPTERS_JSON:+$ADAPTERS_JSON,}{\"mac\":$(js "$mac"),\"type\":$(js "$type"),\"bus\":$(js "$bus"),\"physical\":$physical,\"description\":$(js "$desc"),\"ips\":[$ips]}"
                ;;
        esac
    done <<EOF
$(networksetup -listallhardwareports 2>/dev/null)
EOF
}

mac_software() {
    # Prints one "name<TAB>version<TAB>publisher" line per application bundle.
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
custom_values() {
    CUSTOM_JSON=null
    [ -d "$CUSTOM_DIR" ] || return 0
    if [ "$(id -u)" != "0" ]; then log WARN "The scripts in $CUSTOM_DIR run only when the agent runs as root."; return 0; fi
    if [ -z "$(find "$CUSTOM_DIR" -maxdepth 0 -user root ! -perm -g+w ! -perm -o+w 2>/dev/null)" ]; then
        log WARN "$CUSTOM_DIR must belong to root and must not be writable by group or others; its scripts were not run."
        return 0
    fi
    local out f rc
    out="$(mktemp)"
    while IFS= read -r f; do
        [ -n "$f" ] || continue
        if have timeout; then timeout "$CUSTOM_TIMEOUT" "$f" >> "$out" 2>/dev/null; else "$f" >> "$out" 2>/dev/null; fi
        rc=$?
        printf '\n' >> "$out"
        [ "$rc" = 0 ] || log WARN "Own script $f ended with exit code $rc (124: stopped after ${CUSTOM_TIMEOUT}s)."
    done <<EOF_CUSTOM
$(find "$CUSTOM_DIR" -mindepth 1 -maxdepth 1 -type f -user root -perm -u+x ! -perm -g+w ! -perm -o+w 2>/dev/null | LC_ALL=C sort)
EOF_CUSTOM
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

build_payload() {
    if [ "$OS_KIND" = "Darwin" ]; then mac_collect; else linux_collect; fi

    SOFTWARE_JSON=null; SW_COMPLETE=false; SW_COUNT=0
    if [ "$WITH_SOFTWARE" = 1 ]; then
        local tmp
        tmp="$(mktemp)"
        if { if [ "$OS_KIND" = "Darwin" ]; then mac_software; else linux_software; fi; } > "$tmp"; then
            SW_COMPLETE=true
            SW_COUNT="$(sort -u "$tmp" | grep -c .)"
            [ "$SW_COUNT" -gt 5000 ] && SW_COMPLETE=false
            SOFTWARE_JSON="[$(sort -u "$tmp" | head -5000 | LC_ALL=C awk -F '\t' '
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
                    printf "%s{\"name\":%s,\"version\":%s,\"publisher\":%s,\"scope\":\"machine\",\"upgrade_code\":null,\"package_family_name\":null,\"architecture\":null}", (n++ ? "," : ""), esc($1), esc($2), esc(pub)
                }')]"
        fi
        rm -f "$tmp"
    fi

    custom_values

    local now
    now="$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
    cat <<JSON
{"schema_version":"$SCHEMA_VERSION","agent_id":$(js "$(agent_id)"),"agent_version":"$AGENT_VERSION","collected_at":"$now",
"hostname":$(js "$HOSTNAME_V"),"serial_number":$(js "$SERIAL"),"smbios_uuid":$(js "$UUID_V"),
"manufacturer":$(js "$MANUFACTURER"),"model":$(js "$MODEL"),"chassis_type":$(js "$CHASSIS"),"is_virtual":$(jb "$IS_VIRTUAL"),"vdi":null,
"os":{"family":$(js "$OS_FAMILY"),"name":$(js "$OS_NAME"),"version":$(js "$OS_VERSION"),"build":$(js "$OS_BUILD")},
"hardware":{"cpu":$(js "$CPU"),"ram_mb":$(jn "$RAM_MB"),"disks":[$DISKS_JSON]},
"security":{"bitlocker":$ENCRYPTION_JSON,"secure_boot":$(js "$SECURE_BOOT"),"tpm":$TPM_JSON,"bios_password":null},
"identity":{"entra_device_id":null,"ad_object_guid":null,"intune_device_id":null,"falcon_aid":$(js "$FALCON_AID"),"splashtop_id":null,"domain":$(js "$DOMAIN"),"last_user_upn":$(js "$LAST_USER")},
"network_adapters":[$ADAPTERS_JSON],
"software_inventory_complete":$SW_COMPLETE,"all_user_profiles_enumerated":true,
"software":$SOFTWARE_JSON,"custom_values":$CUSTOM_JSON}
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
    local url="$1" file="$2" attempt code wait
    shift 2
    for attempt in 1 2 3 4; do
        # $CURL_TLS is empty or "-k" (unquoted on purpose).
        code="$(curl -sS $CURL_TLS -o "$RESPONSE_FILE" -w '%{http_code}' --max-time 60 \
            -H 'Content-Type: application/json; charset=utf-8' "$@" --data-binary "@$file" "$url" 2>/dev/null)" || code="000"
        case "$code" in 429|5??|000) ;; *) echo "$code"; return ;; esac
        wait=$(( (1 << attempt) * 15 + RANDOM % 30 ))
        [ "$wait" -gt 300 ] && wait=300
        log WARN "Request to $url failed (HTTP $code); attempt $attempt of 4"
        [ "$attempt" -lt 4 ] && sleep "$wait"
    done
    echo "$code"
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
    ( umask 077; mkdir -p "$(dirname "$SECRET_FILE")" && printf '%s\n' "$1" > "$SECRET_FILE" ) || die "Could not write $SECRET_FILE."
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
    local agent="$1" key="$2" secret="$3" req code
    req="$(mktemp)"
    printf '{"agent_id":%s,"secret":%s,"hostname":%s,"serial_number":%s,"smbios_uuid":%s,"manufacturer":%s,"model":%s,"os_name":%s,"agent_version":"%s"}' \
        "$(js "$agent")" "$(js "$secret")" "$(js "$HOSTNAME_V")" "$(js "$SERIAL")" "$(js "$UUID_V")" \
        "$(js "$MANUFACTURER")" "$(js "$MODEL")" "$(js "$OS_NAME")" "$AGENT_VERSION" > "$req"
    if [ -n "$key" ]; then
        code="$(post_json "${SERVER%/}/api/v1/agent/enroll" "$req" -H "X-Enrollment-Key: $key")"
    else
        code="$(post_json "${SERVER%/}/api/v1/agent/enroll" "$req")"
    fi
    rm -f "$req"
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
    local payload_file="$1" agent="$2" key="$ENROLL_KEY" round secret code kb
    have curl || die "curl is required."
    RESPONSE_FILE="$(mktemp)"
    kb=$(( $(wc -c < "$payload_file") / 1024 ))
    for round in 1 2; do
        secret=""
        [ -r "$SECRET_FILE" ] && secret="$(trim "$(cat "$SECRET_FILE")")"
        if [ -z "$secret" ]; then
            secret="$(new_secret)"
            enroll "$agent" "$key" "$secret" || { rm -f "$RESPONSE_FILE"; return 1; }
        fi
        code="$(post_json "${SERVER%/}/api/v1/ingest/device" "$payload_file" -H "X-Agent-Id: $agent" -H "X-Agent-Secret: $secret")"
        RESP_STATUS="$(response_status)"
        case "$code" in
            202)
                if [ "$RESP_STATUS" = pending_approval ]; then
                    log INFO "Inventory delivered (${kb} KB). Waiting for approval by an administrator."
                else
                    log INFO "Sent inventory (${kb} KB): accepted."
                fi
                rm -f "$RESPONSE_FILE"; return 0 ;;
            401)
                # Unknown or revoked credential: register again (a revoked device needs a new approval).
                log WARN "Credential not accepted (${RESP_STATUS:-HTTP 401}); registering again."
                rm -f "$SECRET_FILE"; key="" ;;
            403) log ERROR "This device was rejected by an administrator. No inventory is accepted."; rm -f "$RESPONSE_FILE"; return 1 ;;
            000) log ERROR "Server not reachable; the next scheduled run tries again."; rm -f "$RESPONSE_FILE"; return 1 ;;
            *) log ERROR "Server rejected the inventory (HTTP $code): $(head -c 500 "$RESPONSE_FILE" 2>/dev/null)"; rm -f "$RESPONSE_FILE"; return 1 ;;
        esac
    done
    rm -f "$RESPONSE_FILE"
    return 1
}

acquire_lock() {
    local lock waited=0 pid
    if [ "$(id -u)" = "0" ]; then mkdir -p "$STATE_DIR" 2>/dev/null || true; lock="$STATE_DIR/run.lock"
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
    local target="$INSTALL_DIR/topfeed-agent.sh" self="${BASH_SOURCE[0]:-}"
    mkdir -p "$INSTALL_DIR" "$STATE_DIR" "$(dirname "$CONFIG_FILE")"
    if [ -n "$self" ] && [ -f "$self" ] && [ "$self" != "$target" ]; then
        cp "$self" "$target"
    elif [ ! -f "$self" ]; then
        # Started via "curl | bash": fetch the script from the server.
        curl -fsSL $CURL_TLS "${SERVER%/}/agent/unix" -o "$target" || die "Could not download the agent from $SERVER."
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
    } > "$CONFIG_FILE"
    chmod 600 "$CONFIG_FILE"
    agent_id > /dev/null

    if [ "$OS_KIND" = "Darwin" ]; then
        local plist="/Library/LaunchDaemons/$LAUNCHD_LABEL.plist"
        cat > "$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>$LAUNCHD_LABEL</string>
  <key>ProgramArguments</key><array><string>/bin/bash</string><string>$target</string></array>
  <key>StartInterval</key><integer>$(( INTERVAL * 3600 ))</integer>
  <key>RunAtLoad</key><true/>
  <key>StandardErrorPath</key><string>$LOG_FILE</string>
</dict>
</plist>
PLIST
        chmod 644 "$plist"
        launchctl bootout system "$plist" 2>/dev/null || true
        launchctl bootstrap system "$plist" || die "launchctl bootstrap failed."
        log INFO "Installed; launchd job $LAUNCHD_LABEL runs every ${INTERVAL}h."
    elif have systemctl && [ -d /run/systemd/system ]; then
        cat > /etc/systemd/system/topfeed-agent.service <<UNIT
[Unit]
Description=TopFeed inventory agent
Wants=network-online.target
After=network-online.target

[Service]
Type=oneshot
ExecStart=/bin/bash $target
Nice=10
UNIT
        cat > /etc/systemd/system/topfeed-agent.timer <<UNIT
[Unit]
Description=Run the TopFeed inventory agent every ${INTERVAL}h

[Timer]
OnBootSec=10min
OnUnitActiveSec=${INTERVAL}h
RandomizedDelaySec=30min
Persistent=true

[Install]
WantedBy=timers.target
UNIT
        systemctl daemon-reload
        systemctl enable --now topfeed-agent.timer >/dev/null 2>&1 || die "Could not enable the systemd timer."
        log INFO "Installed; systemd timer topfeed-agent.timer runs every ${INTERVAL}h."
    elif [ -d /etc/cron.d ] && { have cron || have crond || [ -x /usr/sbin/cron ] || [ -x /usr/sbin/crond ]; }; then
        local minute=$(( RANDOM % 60 ))
        echo "$minute */$INTERVAL * * * root /bin/bash $target >/dev/null 2>&1" > /etc/cron.d/topfeed-agent
        chmod 644 /etc/cron.d/topfeed-agent
        log INFO "Installed; cron job /etc/cron.d/topfeed-agent runs every ${INTERVAL}h."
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

usage() { sed -n '2,30p' "${BASH_SOURCE[0]:-$0}" 2>/dev/null | sed 's/^# \{0,1\}//'; }

while [ $# -gt 0 ]; do
    case "$1" in
        --server) SERVER="${2:-}"; shift 2 ;;
        --server=*) SERVER="${1#*=}"; shift ;;
        --enrollment-key|--api-key) ENROLL_KEY="${2:-}"; shift 2 ;;
        --enrollment-key=*|--api-key=*) ENROLL_KEY="${1#*=}"; shift ;;
        --install) ACTION=install; shift ;;
        --uninstall) ACTION=uninstall; shift ;;
        --dry-run) DRY_RUN=1; shift ;;
        --interval) INTERVAL="${2:-}"; shift 2 ;;
        --interval=*) INTERVAL="${1#*=}"; shift ;;
        --no-software) WITH_SOFTWARE=0; shift ;;
        --insecure|-k) INSECURE=1; shift ;;
        --no-insecure) INSECURE=0; shift ;;
        -h|--help) usage; exit 0 ;;
        *) die "Unknown option: $1 (see --help)" ;;
    esac
done

# Parameters win over environment variables, then the installed config, then the configuration block above.
INSTALLED_SERVER=""; INSTALLED_KEY=""; INSTALLED_INTERVAL=""; INSTALLED_INSECURE=""
if [ -r "$CONFIG_FILE" ]; then
    INSTALLED_SERVER="$(sed -n "s/^SERVER='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_KEY="$(sed -n "s/^ENROLLMENT_KEY='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_INTERVAL="$(sed -n "s/^INTERVAL='\(.*\)'$/\1/p" "$CONFIG_FILE")"
    INSTALLED_INSECURE="$(sed -n "s/^INSECURE='\(.*\)'$/\1/p" "$CONFIG_FILE")"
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
CURL_TLS=""
if [ "$INSECURE" = 1 ]; then
    CURL_TLS="-k"
    log WARN "The server certificate is not verified (--insecure). Install a trusted certificate on the server and remove this option."
fi
[ -z "$INTERVAL" ] && INTERVAL="${TOPFEED_INTERVAL_HOURS:-}"
[ -z "$INTERVAL" ] && INTERVAL="$INSTALLED_INTERVAL"
[ -z "$INTERVAL" ] && INTERVAL=4
case "$INTERVAL" in ''|*[!0-9]*) die "--interval must be a whole number of hours." ;; esac
[ "$INTERVAL" -ge 1 ] && [ "$INTERVAL" -le 24 ] || die "--interval must be between 1 and 24."
case "$SERVER" in ""|https://*|http://localhost*|http://127.0.0.1*) ;; http://*) log WARN "The server URL does not use HTTPS; the agent secret is sent unencrypted." ;; *) die "Server URL must start with https://" ;; esac
case "$ENROLL_KEY" in *"'"*|*'"'*|*' '*) die "The enrollment key contains invalid characters." ;; esac
# Both values end up in single quotes in agent.conf, which is sourced as shell code.
case "$SERVER" in *"'"*|*'"'*|*' '*|*'`'*|*'$'*|*'\'*) die "The server URL contains invalid characters." ;; esac

case "$ACTION" in
    uninstall) uninstall_agent; exit 0 ;;
    install) install_agent ;;
esac

PAYLOAD_FILE="$(mktemp)"
LOCK_DIR=""
trap 'rm -f "$PAYLOAD_FILE"; [ -n "$LOCK_DIR" ] && rm -rf "$LOCK_DIR"' EXIT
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
acquire_lock
send_payload "$PAYLOAD_FILE" "$(agent_id)"
