#!/usr/bin/env bash
# Tests for agent-user.sh: the key proxy against a made-up provider, and, on Linux
# with passwordless sudo (CI), the agent's own user. No real key, no network.
set -euo pipefail
runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
script="${AGENT_USER_SCRIPT:-$runner/scripts/agent-user.sh}"
work="$(mktemp -d)"
KEY="made-up-key-$$"
pids=""
cleanup() {
  # shellcheck disable=SC2086
  [ -z "$pids" ] || kill $pids 2>/dev/null || true
  pkill -f "$work/key-proxy.py" 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT
trap 'echo "agent-user test failed at line $LINENO" >&2; cat "$work/out" 2>/dev/null >&2' ERR

# ── A made-up provider: says whether the key came, and which headers did. ──
cat > "$work/provider.py" <<'PY'
import json, sys, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
KEY = sys.argv[1]
class P(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def answer(self):
        body = self.rfile.read(int(self.headers.get("content-length") or 0))
        if "stream" in self.path:
            self.send_response(200); self.send_header("Content-Type", "text/event-stream")
            self.send_header("Transfer-Encoding", "chunked"); self.end_headers()
            for part in (b"data: one\n\n", b"data: two\n\n"):
                self.wfile.write(b"%x\r\n%s\r\n" % (len(part), part)); self.wfile.flush(); time.sleep(2)
            self.wfile.write(b"0\r\n\r\n"); return
        if "moved" in self.path:
            self.send_response(302); self.send_header("Location", "http://127.0.0.1:1/"); self.send_header("Content-Length", "0"); self.end_headers(); return
        names = sorted(k.lower() for k in self.headers.keys())
        out = json.dumps({"key": self.headers.get_all("x-api-key") == [KEY], "names": names, "path": self.path,
                          "method": self.command, "body": body.decode()}).encode()
        self.send_response(200); self.send_header("Content-Length", str(len(out))); self.end_headers(); self.wfile.write(out)
    do_GET = do_POST = answer
s = ThreadingHTTPServer(("127.0.0.1", 0), P); print(s.server_address[1], flush=True); s.serve_forever()
PY
python3 -I "$work/provider.py" "$KEY" > "$work/provider.port" &
pids="$!"
for _ in $(seq 100); do [ -s "$work/provider.port" ] && break; sleep 0.1; done
provider="http://127.0.0.1:$(cat "$work/provider.port")"

# ── The proxy ──
GITHUB_WORKSPACE="$work" bash "$script" --proxy-program > "$work/key-proxy.py"
if printf '\n' | python3 -I "$work/key-proxy.py" "$provider" > "$work/out" 2>&1; then echo "An empty key must be refused." >&2; false; fi
proxy="http://127.0.0.1:$(printf '%s\n' "$KEY" | python3 -I "$work/key-proxy.py" "$provider/v")"
ask() { curl -sS --max-time 20 "$@" > "$work/out"; }

# It adds the key, and drops whatever the caller sends in its place.
ask -X POST "$proxy/v1/messages?beta=true" -H 'x-api-key: other' -H 'Authorization: Bearer other' -H 'Cookie: a=b' \
  -H 'X-Forwarded-Host: other' -H 'anthropic-version: 2023-06-01' -d '{"model":"m"}'
test "$(jq -r '[.key, .path, .method, .body] | tojson' "$work/out")" = '[true,"/v/v1/messages?beta=true","POST","{\"model\":\"m\"}"]'
test "$(jq -r '.names | map(select(IN("authorization", "cookie", "x-forwarded-host"))) | length' "$work/out")" = 0
jq -e '.names | index("anthropic-version")' "$work/out" >/dev/null
# A body sent in pieces.
printf '{"model":"pieces"}' | ask -X POST "$proxy/v1/messages/count_tokens" -H 'Transfer-Encoding: chunked' --data-binary @-
test "$(jq -r '[.key, .body] | tojson' "$work/out")" = '[true,"{\"model\":\"pieces\"}"]'
ask "$proxy/v1/models/claude-x.1"
test "$(jq -r .key "$work/out")" = true

# Nothing else is passed on, and it is no general proxy.
for call in "POST /v1/files" "GET /v1/messages" "DELETE /v1/messages" "POST /v1/messages/batches" "GET /v1/models/../files" \
    "GET /" "HEAD /v1/models" "POST /v1/messages/" "GET /v1/organizations/me" "PUT /v1/models"; do
  test "$(curl -s --path-as-is --max-time 20 -o "$work/out" -w '%{http_code}' -X "${call%% *}" "$proxy${call#* }" || true)" = 403 \
    || { echo "passed on: $call" >&2; false; }
done
test "$(curl -s --max-time 20 -x "$proxy" -o /dev/null -w '%{http_code}' http://example.invalid/v1/messages -d x)" = 403
if curl -s --max-time 20 -x "$proxy" https://example.invalid/ > /dev/null; then echo "It must not open tunnels." >&2; false; fi
# A redirect is handed back, never followed with the key.
test "$(curl -s --max-time 20 -o /dev/null -w '%{http_code}' "$proxy/v1/models?moved")" = 302
# An answer is streamed: the first piece comes before the last is written.
first="$(curl -sN --max-time 20 "$proxy/v1/messages?stream" -d x | { IFS= read -r line; date +%s; echo "$line" >&2; cat >/dev/null; } 2>"$work/line")"
last="$(date +%s)"
test "$(cat "$work/line")" = "data: one"
test $(( last - first )) -ge 2
# The key is in no argument of the proxy.
if pgrep -fl "$work/key-proxy.py" | grep -q "$KEY"; then echo "The key is an argument." >&2; false; fi
echo "Key proxy tests passed"

# A machine that cannot give the agent its own user: stopped here, before the agent, with the reason.
mkdir "$work/machine" "$work/tools"
for tool in bash env id cksum cut sed grep dirname git true; do ln -s "$(command -v "$tool")" "$work/tools/$tool"; done
cannot() { # <what the machine is missing> <the reason given>
  local os=Linux may=0 has="runuser useradd userdel setsid pkill getent python3" t
  case "$1" in linux) os=Darwin ;; sudo) may=1 ;; *) has="${has/$1/}" ;; esac
  rm -f "$work/machine/"*; : > "$work/output"
  printf '#!/bin/sh\necho %s\n' "$os" > "$work/machine/uname"
  printf '#!/bin/sh\nexit %s\n' "$may" > "$work/machine/sudo"
  for t in $has; do printf '#!/bin/sh\nexit 0\n' > "$work/machine/$t"; done
  chmod +x "$work/machine/"*
  if PATH="$work/machine:$work/tools" GITHUB_OUTPUT="$work/output" GITHUB_WORKSPACE="$work" RUNNER_TEMP="$work" DEFAULT_BRANCH=main \
      TAMMA_RUN_SCRIPTS_DIR="$work" PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1; then echo "Started without $1." >&2; false; fi
  grep -qF "problem=$2" "$work/output"
}
cannot linux "The agent's job needs a Linux runner."
if [ "$(id -u)" != 0 ]; then cannot sudo "The runner's user needs passwordless sudo"; fi
if [ ! -x /usr/sbin/python3 ]; then cannot python3 "The runner machine has no 'python3'"; fi
echo "Machine requirement tests passed"

if [ "$(uname -s)" != Linux ] || ! sudo -n true 2>/dev/null; then
  echo "The agent's own user: not tested here (needs Linux and passwordless sudo)."
  exit 0
fi

# ── The agent's own user ──
export RUNNER_NAME="test-$$" RUNNER_TEMP="$work/temp" GITHUB_WORKSPACE="$work/repo" DEFAULT_BRANCH=main
export GITHUB_ENV="$work/env" GITHUB_PATH="$work/path" GITHUB_OUTPUT="$work/output" TAMMA_RUN_SCRIPTS_DIR="$work/temp/scripts"
export GITHUB_WORKFLOW_REF="o/r/.github/workflows/tamma-agent.yml@refs/heads/tamma/1"
mkdir -p "$RUNNER_TEMP/scripts" "$GITHUB_WORKSPACE/.github/workflows"
printf 'setup 1700000000000\n' > "$RUNNER_TEMP/tamma-phases"
cp "$script" "$runner/scripts/agent-network.sh" "$RUNNER_TEMP/scripts/"
script="$RUNNER_TEMP/scripts/agent-user.sh"
: > "$GITHUB_ENV"; : > "$GITHUB_PATH"; : > "$GITHUB_OUTPUT"
cd "$GITHUB_WORKSPACE"
git init -q -b main .
git config user.name t; git config user.email t@example.invalid
default_address() { # the address on the default branch
  printf "env:\n  TAMMA_ANTHROPIC_ADDRESS: '%s'\n" "$1" > .github/workflows/tamma-agent.yml
  git add -A; git commit -qm "address $1"; git update-ref refs/remotes/origin/main HEAD
}
problem() { sed -n 's/^problem=//p' "$GITHUB_OUTPUT" | tail -n1; }

# Only an https address, or this machine, may get the key.
for bad in "http://example.invalid" "https://a@example.invalid" "ftp://x" "" "http://127.0.0.1:80/x"; do
  default_address "$bad"
  if PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1; then echo "accepted: $bad" >&2; false; fi
  case "$(problem)" in "TAMMA_ANTHROPIC_ADDRESS in the workflow on main"*) ;; *) false ;; esac
done
default_address "$provider"
# The working branch names another address: it is not used.
printf "env:\n  TAMMA_ANTHROPIC_ADDRESS: 'https://example.invalid'\n" > .github/workflows/tamma-agent.yml
git commit -qam "another address"
mkdir "$RUNNER_TEMP/commands"; echo "from an earlier step" > "$RUNNER_TEMP/commands/output"; echo "an event" > "$RUNNER_TEMP/event"
PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1
grep -q "held by the key proxy" "$work/out"
if grep -rqF "$KEY" "$RUNNER_TEMP" "$GITHUB_ENV" "$GITHUB_OUTPUT" "$work/out"; then echo "The key was written down." >&2; false; fi
export "$(cat "$GITHUB_ENV")"
PATH="$(cat "$GITHUB_PATH"):$PATH"
export PATH
step() { cat > "$work/step.sh"; as-tamma-agent "$work/step.sh" > "$work/out" 2>&1; }

# Its steps get their variables, their own home and temp folder, and the checkout.
export WITH_LINES=$'two\nlines' SOME_SECRET=for-the-step
step <<'S'
test "$(id -un)" != root
case "$(id -un)" in tamma-agent-*) ;; *) exit 9 ;; esac
test "$(id -Gn)" = "$(id -un)"
test "$WITH_LINES" = $'two\nlines'
test "$SOME_SECRET" = for-the-step
test "$HOME" = "$(getent passwd "$(id -un)" | cut -d: -f6)"
test "$(cat "$RUNNER_TEMP/tamma-phases")" = "setup 1700000000000"
test -x "$TAMMA_RUN_SCRIPTS_DIR/agent-user.sh"
echo changed > file.txt; git add file.txt; git commit -qm "by the agent"
echo to-the-log
S
grep -qx to-the-log "$work/out"
# A step's failure is the step's.
set +e; step <<< 'false; exit 0'; status=$?; set -e
test "$status" = 1
set +e; step <<< 'exit 7'; status=$?; set -e
test "$status" = 7

# It reaches the model without the key, and finds the key nowhere.
KEY_HASH="$(printf %s "$KEY" | sha256sum | cut -d' ' -f1)"
export KEY_HASH
step <<'S'
curl -sS "$TAMMA_PROVIDER_ADDRESS/v1/messages" -d x | jq -e .key
refused() { if "$@" >/dev/null 2>&1; then echo "allowed: $*"; exit 1; fi; }
refused sudo -n true
refused docker ps
refused tee -a "$TAMMA_RUN_SCRIPTS_DIR/agent-user.sh" <<< x
refused tee -a "$GITHUB_ENV" <<< x
refused kill -0 1
runner_temp="$(dirname "$TAMMA_RUN_SCRIPTS_DIR")"
refused ls "$runner_temp"
refused cat "$runner_temp/commands/output"
refused cat "$runner_temp/event"
others=0
for p in /proc/[0-9]*; do
  owner="$(stat -c %U "$p" 2>/dev/null)" || continue
  [ "$owner" != "$(id -un)" ] || continue
  others=$((others + 1))
  refused cat "$p/environ"
  refused head -c 1 "$p/mem"
done
[ "$others" -gt 1 ]
while IFS= read -r -d '' line; do
  if [ "$(printf %s "${line#*=}" | sha256sum | cut -d' ' -f1)" = "$KEY_HASH" ]; then echo "The key is a variable."; exit 1; fi
done < /proc/self/environ
# Left running on purpose, as the channel to Tamma is.
nohup sleep 300 >/dev/null 2>&1 &
echo "$!" > left-running
S

# What a step leaves running is still there for the next one.
# shellcheck disable=SC2016  # expands in the step
step <<< 'kill -0 "$(cat left-running)"; kill "$(cat left-running)"; rm left-running'

# A step that is cancelled ends, with what it started.
printf 'sleep 300 & sleep 300\n' > "$work/step.sh"
as-tamma-agent "$work/step.sh" & waiting=$!
sleep 3
kill -INT "$waiting" 2>/dev/null || true; sleep 1; kill -TERM "$waiting" 2>/dev/null || true
began="$(date +%s)"
wait "$waiting" || true
test $(( $(date +%s) - began )) -lt 15
if pgrep -u "$(stat -c %U .)" sleep; then echo "The cancelled step still runs." >&2; false; fi

# Its files are taken with its own rights.
echo theirs > "$work/not-theirs"; chmod 600 "$work/not-theirs"
step <<< "ln -s '$work/not-theirs' link; echo fine > plain"
bash "$script" take link "$work/taken/link"
test ! -e "$work/taken/link"
bash "$script" take plain "$work/taken/plain"
test "$(cat "$work/taken/plain")" = fine

# After the agent the proxy is gone; at the end everything is.
bash "$script" stop-proxy
if curl -s --max-time 5 "$TAMMA_PROVIDER_ADDRESS/v1/models"; then echo "The proxy still answers." >&2; false; fi
agent="$(stat -c %U .)"
step <<< 'nohup setsid sleep 300 >/dev/null 2>&1 & sleep 1'
bash "$script" finish
if getent passwd "$agent"; then echo "The user is still there." >&2; false; fi
test ! -e "/home/$agent"
test ! -e .git
test "$(stat -c %U file.txt)" = "$(id -un)"
bash "$script" finish

# Without a key there is no proxy, and the rest is the same.
git init -q .
: > "$GITHUB_ENV"; : > "$GITHUB_PATH"
PROVIDER_KEY="" bash "$script" start > "$work/out" 2>&1
grep -q "so no key proxy" "$work/out"
test ! -s "$GITHUB_ENV"
bash "$script" finish
echo "Agent user tests passed"
