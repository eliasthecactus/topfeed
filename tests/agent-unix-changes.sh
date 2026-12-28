#!/usr/bin/env bash
# Checks that the Linux/macOS agent reports a change of the installed software at its next check-in, and only then.
# A small server on localhost stands in for TopFeed and made-up packages for the ones of this computer. Runs without
# root, with its own home folder; nothing is installed. Needs python3 and curl.
set -u
agent="$(cd "$(dirname "$0")/.." && pwd)/agent/topfeed-agent.sh"
work="$(mktemp -d)"
server=""
trap '[ -n "$server" ] && kill "$server" 2>/dev/null; rm -rf "$work"' EXIT
failed=0
check() { if [ "$2" = "$3" ]; then echo "ok      $1"; else failed=$((failed + 1)); echo "FAILED  $1 (expected $2, found $3)"; fi; }

mkdir -p "$work/home" "$work/bin"
# The package list of a Debian computer, also on macOS.
printf '#!/bin/sh\ncat "%s/packages"\n' "$work" > "$work/bin/dpkg-query"
printf '#!/bin/sh\ncase "$*" in -s|"") echo Linux ;; *) /usr/bin/uname "$@" ;; esac\n' > "$work/bin/uname"
printf '#!/bin/sh\nexit 0\n' > "$work/bin/snap"
cp "$work/bin/snap" "$work/bin/flatpak"
chmod +x "$work"/bin/*

cat > "$work/server.py" <<'PY'
import http.server, json, os, sys
work = sys.argv[1]
class Handler(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        read = lambda name: open(os.path.join(work, name)).read().strip()
        if self.path == "/api/v1/agent/checkin":
            code, answer = 200, {"status": read("status"), "report": read("report") == "true", "reason": "test", "check_minutes": 10,
                                 "update": False, "latest_version": "1.0.0", "servers": [], "agent_id": self.headers["X-Agent-Id"],
                                 "nonce": body["nonce"], "signing_key": None, "extensions": None, "access": False}
        else:
            with open(os.path.join(work, "reports"), "a") as f: f.write(" ".join(s["name"] + "=" + str(s["version"]) for s in body["software"] or []) + "\n")
            code, answer = int(read("code")), {"status": "accepted"}
        data = json.dumps(answer, separators=(",", ":")).encode()
        self.send_response(code); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
    def log_message(self, *args): pass
s = http.server.HTTPServer(("127.0.0.1", 0), Handler)
with open(os.path.join(work, "port.new"), "w") as f: f.write(str(s.server_port))
os.rename(os.path.join(work, "port.new"), os.path.join(work, "port"))
s.serve_forever()
PY
: > "$work/reports"
echo ok > "$work/status"; echo false > "$work/report"; echo 202 > "$work/code"
python3 "$work/server.py" "$work" & server=$!
for _ in $(seq 50); do [ -s "$work/port" ] && break; sleep 0.1; done
url="http://localhost:$(cat "$work/port")"
echo secret > "$work/home/.topfeed-agent-secret"
state="$work/home/.topfeed-agent-state"

packages() { printf 'install ok installed\t%s\t%s\tTest\n' "$@" > "$work/packages"; }
run() {   # run [OPTION]: one scheduled run whose check-in is due; sets SENT to the number of reports it sent
    local before
    [ -f "$state" ] && { grep -v '^NEXT_CHECK_AT=' "$state" > "$state.new"; mv "$state.new" "$state"; }
    before="$(grep -c '' "$work/reports")"
    HOME="$work/home" TMPDIR="$work" PATH="$work/bin:$PATH" bash "$agent" --scheduled --server "$url" "$@" > "$work/log" 2>&1
    SENT=$(( $(grep -c '' "$work/reports") - before ))
}

packages curl 8.5 zlib 1.3
run; check "without an earlier report nothing is compared" 0 "$SENT"
echo true > "$work/report"
run; check "a report TopFeed asks for goes out" 1 "$SENT"
echo false > "$work/report"
run; check "the same software is no change" 0 "$SENT"
packages zlib 1.3 curl 8.5
run; check "another order is no change" 0 "$SENT"
LC_ALL=C run; check "nor are other language settings" 0 "$SENT"
packages curl 8.6 zlib 1.3
run; check "an update is reported" 1 "$SENT"
check "with the new version" "curl=8.6 zlib=1.3" "$(tail -n 1 "$work/reports")"
check "the log says why" 1 "$(grep -c 'Report due: software was installed' "$work/log")"
run; check "but only once" 0 "$SENT"
packages curl 8.6
run; check "a removal is reported" 1 "$SENT"
packages curl 8.6 wget 1.21
run; check "a new package is reported" 1 "$SENT"
{ printf 'install ok installed\tcurl\t8.6\tTest\n'; printf 'deinstall ok config-files\twget\t1.21\tTest\n'; } > "$work/packages"
run; check "a package removed except for its configuration is reported" 1 "$SENT"
check "without that package" "curl=8.6" "$(tail -n 1 "$work/reports")"
: > "$work/packages"
run; check "a list that could not be read is no change" 0 "$SENT"
packages curl 8.6 git 2.50
echo pending_approval > "$work/status"
run; check "a device waiting for approval does not report a change" 0 "$SENT"
echo ok > "$work/status"
run --no-software; check "with --no-software nothing is compared" 0 "$SENT"
echo 400 > "$work/code"
run; check "a change is sent" 1 "$SENT"
run; check "and sent again when TopFeed did not take it" 1 "$SENT"
echo 202 > "$work/code"
run; check "until it did" 1 "$SENT"
run; check "and then no more" 0 "$SENT"

[ "$failed" = 0 ] || { echo "$failed check(s) failed"; cat "$work/log"; exit 1; }
echo "All checks passed"
