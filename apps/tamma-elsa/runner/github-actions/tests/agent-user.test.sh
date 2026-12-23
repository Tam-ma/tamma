#!/usr/bin/env bash
# Tests for agent-user.sh: the key proxy against a made-up provider, and, on Linux
# with passwordless sudo (CI), the agent's own user. No real key, no network.
set -euo pipefail
runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
script="${AGENT_USER_SCRIPT:-$runner/scripts/agent-user.sh}"
work="$(mktemp -d)"
KEY="made-up-key-$$"
CALLER="made-up-caller-$$-0123456789abcdef0123456789"
pids=""
cleanup() {
  local status=$?
  [ "$status" = 0 ] || { echo "The tests ended with $status. The last output:"; tail -n 20 "$work/out"; } >&2 2>/dev/null || true
  # shellcheck disable=SC2086
  [ -z "$pids" ] || kill $pids 2>/dev/null || true
  pkill -f "$work/key-proxy.py" 2>/dev/null || true
  if [ -n "${OPENED:-}" ]; then bash "$script" finish >/dev/null 2>&1; sudo -n rm -rf "$OPENED"; fi
  rm -rf "$work" 2>/dev/null || sudo -n rm -rf "$work"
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
        out = json.dumps({"key": self.headers.get_all("x-api-key") == [KEY], "names": names, "path": self.path, "host": self.headers.get_all("host"),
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
started() { printf '%s\n%s\n' "$1" "$2" | python3 -I -S "${4:-$work/key-proxy.py}" "$3" 5; }
if started "" "$CALLER" "$provider" > "$work/out" 2>&1; then echo "An empty key must be refused." >&2; false; fi
if started "$KEY" short "$provider" > "$work/out" 2>&1; then echo "No value for the caller must be refused." >&2; false; fi
port="$(started "$KEY" "$CALLER" "$provider/v")"
proxy="http://127.0.0.1:$port"
ask() { curl -sS --max-time 20 -H "x-api-key: $CALLER" "$@" > "$work/out"; }
code() { curl -s --path-as-is --max-time 20 -o "$work/out" -w '%{http_code}' -H "x-api-key: $CALLER" "$@" || true; }

# It adds the key, and drops whatever the caller sends in its place.
ask -X POST "$proxy/v1/messages?beta=true" -H 'Authorization: Bearer other' -H 'Cookie: a=b' -H 'Host: other.invalid' \
  -H 'X-Forwarded-Host: other' -H 'anthropic-version: 2023-06-01' -d '{"model":"m"}'
test "$(jq -r '[.key, .path, .method, .body] | tojson' "$work/out")" = '[true,"/v/v1/messages?beta=true","POST","{\"model\":\"m\"}"]'
test "$(jq -r '.names | map(select(IN("authorization", "cookie", "x-forwarded-host"))) | length' "$work/out")" = 0
jq -e '.names | index("anthropic-version")' "$work/out" >/dev/null
test "$(jq -c .host "$work/out")" = "[\"${provider#http://}\"]"
# A body sent in pieces.
printf '{"model":"pieces"}' | ask -X POST "$proxy/v1/messages/count_tokens" -H 'Transfer-Encoding: chunked' --data-binary @-
test "$(jq -r '[.key, .body] | tojson' "$work/out")" = '[true,"{\"model\":\"pieces\"}"]'
ask "$proxy/v1/models/claude-x.1"
test "$(jq -r .key "$work/out")" = true

# Only this run's agent may call, and only on this machine.
for value in "" "x-api-key: " "x-api-key: other" "x-api-key: ${CALLER}x" "Authorization: Bearer $CALLER"; do
  test "$(curl -s --max-time 20 -o "$work/out" -w '%{http_code}' ${value:+-H "$value"} "$proxy/v1/models")" = 401 || { echo "accepted: $value" >&2; false; }
done
python3 -I - "$port" <<'PY'
import socket, sys
port = int(sys.argv[1])
own = set()
try:
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); probe.connect(("192.0.2.1", 9)); own.add(probe.getsockname()[0])
except OSError:
    pass
for address in own - {"127.0.0.1"}:
    try:
        socket.create_connection((address, port), 3).close()
    except OSError:
        continue
    sys.exit("The proxy listens on " + address)
PY

# Nothing else is passed on, and it is no general proxy.
for call in "POST /v1/files" "GET /v1/messages" "DELETE /v1/messages" "POST /v1/messages/batches" "GET /v1/models/../files" \
    "GET /" "HEAD /v1/models" "POST /v1/messages/" "GET /v1/organizations/me" "PUT /v1/models"; do
  test "$(code -X "${call%% *}" "$proxy${call#* }")" = 403 || { echo "passed on: $call" >&2; false; }
done
test "$(code -x "$proxy" http://example.invalid/v1/messages -d '{}')" = 403
if curl -s --max-time 20 -x "$proxy" https://example.invalid/ > /dev/null; then echo "It must not open tunnels." >&2; false; fi

# The provider opens no address for the agent. Its search does work.
for body in '{"mcp_servers":[{"type":"url","url":"https://example.invalid"}]}' '{"tools":[{"type":"web_fetch_20250910","name":"web_fetch"}]}' \
    '{"messages":[{"role":"user","content":[{"type":"image","source":{"type":"url","url":"https://example.invalid/a.png"}}]}]}' \
    '{"messages":[{"role":"user","content":[{"type":"tool_result","content":[{"type":"document","source":{"type":"url","url":"https://example.invalid"}}]}]}]}'; do
  for path in /v1/messages /v1/messages/count_tokens; do
    test "$(code "$proxy$path" -d "$body")" = 403 || { echo "passed on: $body" >&2; false; }
    grep -q "may not open addresses" "$work/out"
  done
done
for body in 'x' '[]' '{"tools":[],"tools":[{"type":"web_fetch_20250910"}]}' '{"tools":7}'; do
  test "$(code "$proxy/v1/messages" -d "$body")" = 400 || { echo "passed on: $body" >&2; false; }
done
test "$(code "$proxy/v1/messages" -d '{"tools":[{"type":"web_search_20250305","name":"web_search"},{"name":"WebFetch","input_schema":{}}],"messages":[{"role":"user","content":"see https://example.invalid"}]}')" = 200

# A body that is too long, or whose length is said twice, is not passed on.
test "$(code "$proxy/v1/messages" -H "Content-Length: $((64 * 1024 * 1024 + 1))" -d '{}')" = 400
test "$(code "$proxy/v1/messages" -H 'Transfer-Encoding: chunked' -H 'Content-Length: 2' -d '{}')" = 400
printf 'POST /v1/messages HTTP/1.1\r\nHost: a\r\nx-api-key: %s\r\nTransfer-Encoding: chunked\r\n\r\n4000001\r\n' "$CALLER" > "$work/long"
python3 -I -c 'import socket, sys; s = socket.create_connection(("127.0.0.1", int(sys.argv[1])), 10); s.sendall(open(sys.argv[2], "rb").read()); sys.stdout.write(s.recv(99).decode())' \
  "$port" "$work/long" | grep -q '^HTTP/1.1 400 '

# A redirect is handed back, never followed with the key.
test "$(code "$proxy/v1/models?moved")" = 302
# A provider that cannot be reached: said without the key.
away="http://127.0.0.1:$(started "$KEY" "$CALLER" http://127.0.0.1:1)"
test "$(curl -s --max-time 20 -o "$work/out" -w '%{http_code}' -D "$work/headers" -H "x-api-key: $CALLER" "$away/v1/models")" = 502
if grep -qF "$KEY" "$work/out" "$work/headers"; then echo "The key is in the error." >&2; false; fi
# An answer is streamed: the first piece comes before the last is written.
first="$(curl -sN --max-time 20 -H "x-api-key: $CALLER" "$proxy/v1/messages?stream" -d '{}' | { IFS= read -r line; date +%s; echo "$line" >&2; cat >/dev/null; } 2>"$work/line")"
last="$(date +%s)"
test "$(cat "$work/line")" = "data: one"
test $(( last - first )) -ge 2
# Neither value is in an argument of the proxy.
if pgrep -fl "$work/key-proxy.py" | grep -qe "$KEY" -e "$CALLER"; then echo "A value is an argument." >&2; false; fi
# It ends by itself.
sed 's/int(sys.argv\[2\]) \* 60/2/' "$work/key-proxy.py" > "$work/short-key-proxy.py"
short="http://127.0.0.1:$(started "$KEY" "$CALLER" "$provider" "$work/short-key-proxy.py")"
test "$(code "$short/v1/models")" = 200
sleep 3
test "$(code "$short/v1/models")" = 000
echo "Key proxy tests passed"

# ── The folders programs are found in ──
GITHUB_WORKSPACE="$work" bash "$script" --path-check > "$work/path-check.py"
open="$work/open"
mkdir -p "$open/parent/bin" "$open/else" "$open/fine"
touch "$open/parent/bin/tool" "$open/else/program" "$open/fine/tool"
ln -s ../../else/program "$open/parent/bin/linked"; ln -s "$open/parent" "$open/way"
chmod 777 "$open/parent" "$open/parent/bin" "$open/else" "$open/fine"; chmod 666 "$open/parent/bin/tool" "$open/else/program"
chmod 1777 "$open"
mode() { python3 -c 'import os, sys; print("%o" % (os.stat(sys.argv[1]).st_mode & 0o7777))' "$1"; }
python3 -I -S "$work/path-check.py" close "$open/way/bin:$open/nothing/here"
for path in parent parent/bin parent/bin/tool else else/program; do
  case "$(mode "$open/$path")" in *[2367]) echo "Others can still write: $path" >&2; false ;; esac
done
test "$(mode "$open")" = 1777
test "$(mode "$open/fine")" = 777
# Whoever can write where a folder is missing, or to the current folder, can add a program.
if [ "$(id -u)" != 0 ]; then
  if python3 -I -S "$work/path-check.py" check "$open/parent/nothing" > "$work/out"; then echo "A missing folder was not seen." >&2; false; fi
  grep -q "^/" "$work/out"
fi
if python3 -I -S "$work/path-check.py" check ":/usr/bin" > "$work/out"; then echo "An empty entry was not seen." >&2; false; fi
echo "Folder tests passed"

# A machine that cannot give the agent its own user: stopped here, before the agent, with the reason.
# The script looks only in the system's folders; this copy looks in made-up ones.
mkdir "$work/machine" "$work/tools"
sed "s|^export PATH=.*|export PATH='$work/machine:$work/tools'|" "$script" > "$work/on-this-machine.sh"
grep -q "^export PATH='$work" "$work/on-this-machine.sh"
for tool in bash env id cksum cut sed grep dirname git true; do ln -s "$(command -v "$tool")" "$work/tools/$tool"; done
cannot() { # <what the machine is missing> <the reason given>
  local os=Linux may=0 has="runuser useradd userdel setsid pkill ps getent python3" t
  case "$1" in linux) os=Darwin ;; sudo) may=1 ;; *) has="${has/$1/}" ;; esac
  rm -f "$work/machine/"*; : > "$work/output"
  printf '#!/bin/sh\necho %s\n' "$os" > "$work/machine/uname"
  printf '#!/bin/sh\nexit %s\n' "$may" > "$work/machine/sudo"
  for t in $has; do printf '#!/bin/sh\nexit 0\n' > "$work/machine/$t"; done
  chmod +x "$work/machine/"*
  if GITHUB_OUTPUT="$work/output" GITHUB_WORKSPACE="$work" RUNNER_TEMP="$work" DEFAULT_BRANCH=main \
      TAMMA_RUN_SCRIPTS_DIR="$work" PROVIDER_KEY="$KEY" bash "$work/on-this-machine.sh" start > "$work/out" 2>&1; then echo "Started without $1." >&2; false; fi
  grep -qF "problem=$2" "$work/output"
}
cannot linux "The agent's job needs a Linux runner."
if [ "$(id -u)" != 0 ]; then cannot sudo "The runner's user needs passwordless sudo"; fi
cannot python3 "The runner machine has no 'python3' in its system folders"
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
# Folders everybody can write to are closed, with what is in them.
sudo mkdir -p "/usr/local/tamma-test-$$/bin"; sudo touch "/usr/local/tamma-test-$$/bin/rm"; sudo chmod -R 777 "/usr/local/tamma-test-$$"
mkdir -p "$work/tools-here/bin"; ln -s "$work/elsewhere" "$work/tools-here/bin/git"; touch "$work/elsewhere"
chmod 777 "$work/tools-here" "$work/tools-here/bin"; chmod 666 "$work/elsewhere"
PATH="$work/tools-here/bin:$PATH"

# The working branch names another address: it is not used.
printf "env:\n  TAMMA_ANTHROPIC_ADDRESS: 'https://example.invalid'\n" > .github/workflows/tamma-agent.yml
git commit -qam "another address"
refuses() { # <what the reason says>: start stops, with that reason
  if PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1; then echo "Started although: $1" >&2; false; fi
  case "$(problem)" in *"$1"*) ;; *) echo "Wanted: $1" >&2; false ;; esac
}
ID="$(printf '%s' "$RUNNER_NAME $GITHUB_WORKSPACE" | cksum | cut -d' ' -f1)"
AGENT="tamma-agent-$ID" PROXY="tamma-proxy-$ID"
# An agent's user with more rights than it may have: the run stops.
printf '%s ALL=(ALL) NOPASSWD: ALL\n' "$AGENT" | sudo tee "/etc/sudoers.d/tamma-test-$$" > /dev/null
refuses "more rights than it may have"
sudo rm "/etc/sudoers.d/tamma-test-$$"
sudo userdel "$AGENT"  # with it goes its line in that file
echo "$AGENT:900000:65536" | sudo tee -a /etc/subuid > /dev/null
refuses "subordinate user numbers"
sudo sed -i "/^$AGENT:/d" /etc/subuid
if [ -S /var/run/docker.sock ]; then
  docker_mode="$(stat -Lc %a /var/run/docker.sock)"
  sudo chmod o+rw /var/run/docker.sock
  refuses "Docker on this machine takes commands from every user"
  sudo chmod "$docker_mode" /var/run/docker.sock
fi
mkdir "$RUNNER_TEMP/commands"; echo "from an earlier step" > "$RUNNER_TEMP/commands/output"; echo "an event" > "$RUNNER_TEMP/event"
PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1
grep -q "held by the key proxy" "$work/out"
grep ' s$' "$work/out"  # how long each part took
if grep -rqF "$KEY" "$RUNNER_TEMP" "$GITHUB_ENV" "$GITHUB_OUTPUT" "$work/out"; then echo "The key was written down." >&2; false; fi
test "$(ps -o user:64= -p "$(pgrep -f key-proxy.py -u "$PROXY")")" = "$PROXY"
grep -qx "::add-mask::$(sed -n 's/^TAMMA_PROXY_TOKEN=//p' "$GITHUB_ENV")" "$work/out"
test "$(id -u "$PROXY")" -lt 750; test "$(id -u "$AGENT")" -ge 800; test "$(id -u "$AGENT")" -lt 900
while IFS= read -r pair; do export "${pair?}"; done < "$GITHUB_ENV"
PATH="$(cat "$GITHUB_PATH"):$PATH"
export PATH
step() { cat > "$work/step.sh"; as-tamma-agent "$work/step.sh" > "$work/out" 2>&1; }

# Its steps get their variables, their own home and temp folder, and the checkout.
export WITH_LINES=$'two\nlines' SOME_SECRET=for-the-step STEP_PATH="$PATH" SUDO_COMMAND=mine LD_PRELOAD="" TOOLS="$work/tools-here" OPENED="/usr/local/tamma-test-$$"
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
# Its own PATH, and nothing sudo adds.
test "$PATH" = "$STEP_PATH"
if env | grep '^SUDO_'; then exit 9; fi
# It can put no program where the runner looks for one.
for folder in ${PATH//:/ } "$TOOLS" "$OPENED/bin" /usr/local/bin /usr/local/sbin /opt /opt/pipx_bin /usr/bin "$OPENED"; do
  for name in rm bash cksum sudo git pkill; do
    if [ -e "$folder/$name" ]; then ! [ -w "$folder/$name" ]; fi
    if { echo x >> "$folder/$name"; } 2>/dev/null; then echo "wrote $folder/$name"; exit 1; fi
  done
done
S
grep -qx to-the-log "$work/out"
# A step's failure is the step's.
status=0; step <<< 'false; exit 0' || status=$?
test "$status" = 1
status=0; step <<< 'exit 7' || status=$?
test "$status" = 7

# It reaches the model without the key, and finds the key nowhere.
KEY_HASH="$(printf %s "$KEY" | sha256sum | cut -d' ' -f1)"
export KEY_HASH
step <<'S'
curl -sS "$TAMMA_PROVIDER_ADDRESS/v1/messages" -H "x-api-key: $TAMMA_PROXY_TOKEN" -d '{}' | jq -e .key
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
mkdir -m 700 "$work/runner-only"; echo theirs > "$work/runner-only/file"
step <<< "ln -s '$work/not-theirs' link; ln -s '$work/runner-only' folder; echo fine > plain"
bash "$script" take link "$work/taken/link"
test ! -e "$work/taken/link"
bash "$script" take folder/file "$work/taken/link"
test ! -e "$work/taken/link"
bash "$script" take plain "$work/taken/plain"
test "$(cat "$work/taken/plain")" = fine

# After the agent the proxy is gone; at the end everything is.
bash "$script" stop-proxy
if curl -s --max-time 5 "$TAMMA_PROVIDER_ADDRESS/v1/models"; then echo "The proxy still answers." >&2; false; fi
agent="$(stat -c %U .)" number="$(id -u "$AGENT")"
step <<< 'nohup setsid sleep 300 >/dev/null 2>&1 & sleep 1'
bash "$script" finish
if pgrep -u "$number"; then echo "Something of the agent still runs." >&2; false; fi
if getent passwd "$agent"; then echo "The user is still there." >&2; false; fi
test ! -e "/home/$agent"
test ! -e .git
test "$(stat -c %U file.txt)" = "$(id -un)"
bash "$script" finish

start_again() { # the clean-up removed .git
  git init -q -b main .
  git config user.name t; git config user.email t@example.invalid
  default_address "$provider"
  PROVIDER_KEY="$KEY" bash "$script" start > "$work/out" 2>&1
  PATH="$(tail -n1 "$GITHUB_PATH"):$PATH"
}
# One part of the clean-up that cannot be done does not stop the others, and is said.
start_again
sed "s|^export PATH=.*|&; userdel() { return 1; }; as_root() { case \"\$1 \$2\" in userdel*) return 1 ;; esac; sudo -n \"\$@\"; }|; /^as_root() /d" "$script" > "$work/cannot-remove.sh"
if bash "$work/cannot-remove.sh" finish > "$work/out" 2>&1; then echo "A user that stays must be said." >&2; false; fi
grep -q "could not be removed" "$work/out"
test ! -e .git
test "$(stat -c %U file.txt)" = "$(id -un)"
bash "$script" finish

# A job that was killed: the next one's first step puts the machine back in order.
start_again
step <<< 'nohup setsid sleep 300 >/dev/null 2>&1 & echo left > left; sleep 1'
number="$(id -u "$AGENT")"
awk '$0 == "      - name: Clean up after an ended run" { on = 1; next } on && /^        run: \|$/ { shell = 1; next }
  shell && /^          / { print substr($0, 11); next } shell && NF { exit }' "$runner/tamma-agent.yml" > "$work/clean-up"
test -s "$work/clean-up"
bash -e "$work/clean-up" > "$work/out" 2>&1
if getent passwd "$AGENT" "$PROXY"; then echo "A user is still there." >&2; false; fi
if pgrep -u "$number"; then echo "Something still runs." >&2; false; fi
test "$(stat -c %U left)" = "$(id -un)"
test ! -e .git
# With nothing left behind it changes nothing.
git init -q .
bash -e "$work/clean-up" > "$work/out" 2>&1
test ! -s "$work/out"; test -d .git

# Without a key there is no proxy, and the rest is the same.
git init -q .
: > "$GITHUB_ENV"; : > "$GITHUB_PATH"
PROVIDER_KEY="" bash "$script" start > "$work/out" 2>&1
grep -q "so no key proxy" "$work/out"
test ! -s "$GITHUB_ENV"
bash "$script" finish
echo "Agent user tests passed"
