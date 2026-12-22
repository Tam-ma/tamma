#!/usr/bin/env bash
# Runs scripts/deploy/flow-relay-api-key.sh against a made-up world: `ssh` runs
# the server's script in a folder, `npx wrangler` keeps the Worker's secrets as
# files, and a local relay accepts the keys in them. Nothing leaves the machine.
set -euo pipefail
cd "$(dirname "$0")/.."

work="$(mktemp -d)"
trap 'if [ -n "${relay:-}" ]; then kill "$relay"; wait "$relay" 2>/dev/null || true; fi; rm -rf "$work"' EXIT
fail() { echo "::error::$1" >&2; exit 1; }
mkdir -p "$work/bin"

cat > "$work/bin/ssh" <<'EOF'
#!/usr/bin/env bash
[ -z "${CLOUDFLARE_API_TOKEN:-}${CLOUDFLARE_ACCOUNT_ID:-}${GH_TOKEN:-}" ] || { echo "ssh sees a token" >> "$WORLD/faults"; }
printf '%s\n' "$*" >> "$WORLD/argv"
while [ "$1" != bash ]; do shift; done
exec bash -c "$*"
EOF
cat > "$work/bin/npx" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$WORLD/argv"
[ "$CLOUDFLARE_API_TOKEN" = test-token ]
[ "$1 $2" = "--yes wrangler@4.169.1" ] && shift 2
case "$1 $2" in
"secret list")
  [ "$*" = "secret list --name tamma-brain-lite --format json" ]
  ls "$WORLD/worker" | jq -R '{name: ., type: "secret_text"}' | jq -s . ;;
"secret put")
  [ "$3 $4 $5" = "FLOW_RELAY_API_KEYS --name tamma-brain-lite" ] || { echo "wrote $3" >> "$WORLD/faults"; exit 1; }
  echo put >> "$WORLD/puts"
  [ "$(cat "$WORLD/last")" = idle ] || echo "wrote without asking for Lite deploys right before" >> "$WORLD/faults"
  echo asked-for > "$WORLD/last"
  value="$(cat)"
  if [ "$(wc -l < "$WORLD/puts")" -gt "${LOSE_PUTS:-0}" ]; then printf '%s' "$value" > "$WORLD/worker/$3"; fi ;;
*) exit 1 ;;
esac
EOF
# Each call takes the next line of $WORLD/lite: a run's status, `broken` or
# `down`. Without lines, no deploy is open.
cat > "$work/bin/gh" <<'EOF'
#!/usr/bin/env bash
[ "$*" = "api repos/Tam-ma/tamma-brain/actions/workflows/deploy-lite.yml/runs?per_page=100" ] && [ "$GH_TOKEN" = test-gh ] || exit 1
next="$(head -1 "$WORLD/lite")"
sed 1d "$WORLD/lite" > "$WORLD/lite.rest" && mv "$WORLD/lite.rest" "$WORLD/lite"
echo busy > "$WORLD/last"
case "$next" in
down) exit 1 ;;
broken) echo '{"message":"Not Found"}' ;;
"" | completed) echo idle > "$WORLD/last"; echo '{"workflow_runs":[{"status":"completed"}]}' ;;
*) echo "{\"workflow_runs\":[{\"status\":\"completed\"},{\"status\":\"$next\"}]}" ;;
esac
EOF
chmod +x "$work/bin/ssh" "$work/bin/npx" "$work/bin/gh"

# The relay checks the signature with its own code (openssl), not the probe's.
cat > "$work/relay.py" <<'EOF'
import base64, http.server, os, subprocess, sys
class Relay(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        world = open(sys.argv[1]).read().strip()
        try: keys = dict(k.split(":") for k in open(f"{world}/worker/FLOW_RELAY_API_KEYS").read().split(","))
        except (OSError, ValueError): keys = {}
        kid, ts = self.headers["x-tamma-flow-relay-kid"], self.headers["x-tamma-flow-relay-ts"]
        ok = kid in keys and self.path == "/v1/lite/flow-store/production/index.json"
        if ok:
            key = base64.urlsafe_b64decode(keys[kid] + "=").hex()
            text = f"tamma-flow-relay:v1\nGET\n{self.path}\n{ts}\n{kid}\n".encode()
            mac = subprocess.run(["openssl", "dgst", "-sha256", "-mac", "HMAC", "-macopt", f"hexkey:{key}", "-r"], input=text, capture_output=True, check=True)
            ok = mac.stdout.split()[0].decode() == self.headers["x-tamma-flow-relay-sig"]
        self.send_response(200 if ok else 401); self.end_headers()
        self.wfile.write(b'{"schema":"tamma.signed-flow-index.v1"}' if ok else b"{}")
server = http.server.HTTPServer(("127.0.0.1", 0), Relay)
with open(sys.argv[2] + ".tmp", "w") as f: f.write(str(server.server_port))
os.rename(sys.argv[2] + ".tmp", sys.argv[2])
server.serve_forever()
EOF
python3 -I "$work/relay.py" "$work/world" "$work/port" & relay=$!
for _ in $(seq 100); do [ -e "$work/port" ] && break; sleep 0.1; done

new_world() {
  export WORLD="$work/$1"
  mkdir -p "$WORLD/worker" "$WORLD/the server"
  printf 'brain-key' > "$WORLD/worker/FLOW_RELAY_KEYS"
  : > "$WORLD/faults"; : > "$WORLD/argv"; : > "$WORLD/puts"; : > "$WORLD/log"; : > "$WORLD/lite"
  echo "$WORLD" > "$work/world"
  server="$WORLD/the server"
}
run() {
  : > "$WORLD/puts"
  env PATH="$work/bin:$PATH" VPS_TARGET=user@host VPS_KEY_FILE=none VPS_DEPLOY_PATH="$server" \
    CLOUDFLARE_API_TOKEN=test-token CLOUDFLARE_ACCOUNT_ID=test-account GH_TOKEN=test-gh LITE_WAIT=30 LITE_POLL=0 \
    RELAY_URL="http://127.0.0.1:$(cat "$work/port")/v1/lite/flow-store" RELAY_WAIT=0 "$@" \
    bash scripts/deploy/flow-relay-api-key.sh >> "$WORLD/log" 2>&1
}
# The deploy's part: the rendered .env, then the key.
deploy() {
  echo 'A=1' > "$server/.env.new"
  bash -s -- "$server" env < scripts/deploy/flow-relay-api-key-server.sh 2>> "$WORLD/log"
}
checks() { # name
  [ ! -s "$WORLD/faults" ] || fail "$1: $(sort -u "$WORLD/faults")"
  [ "$(cat "$WORLD/worker/FLOW_RELAY_KEYS")" = brain-key ] || fail "$1: FLOW_RELAY_KEYS changed"
  ! grep -qE '[A-Za-z0-9_-]{43}' "$WORLD/argv" || fail "$1: a key in argv"
  ! grep -v '^::add-mask::' "$WORLD/log" | grep -qE '[A-Za-z0-9_-]{43}' || fail "$1: an unmasked key in the log"
  local file mode
  for file in "$server"/flow-relay-api-keys*; do
    mode="$(stat -c %a "$file" 2>/dev/null || stat -f %Lp "$file")"
    [ "$mode" = 600 ] || fail "$1: $file is $mode"
  done
}
worker() { tr , '\n' < "$WORLD/worker/FLOW_RELAY_API_KEYS"; }

new_world first
run || { cat "$WORLD/log"; fail "first run"; }
checks "first run"
first="$(cat "$server/flow-relay-api-keys")"
[[ "$first" =~ ^api-[0-9]{8}-[0-9]{6}-[0-9a-f]{4}:[A-Za-z0-9_-]{43}$ ]] || fail "the key's form"
[ "$(worker)" = "$first" ] || fail "the Worker does not have the server's key"
run || fail "second run"
[ "$(cat "$server/flow-relay-api-keys")" = "$first" ] || fail "a second run changed the key"
deploy || fail "deploy"
[ "$(cat "$server/.env")" = "$(printf 'A=1\nTAMMA_BRAIN_FLOWS_RELAY_KEY_ID=%s\nTAMMA_BRAIN_FLOWS_RELAY_KEY=%s' "${first%%:*}" "${first#*:}")" ] || fail "the .env"

run ROTATE=true || fail "rotation"
checks "rotation"
second="$(head -1 "$server/flow-relay-api-keys")"
[ "$second" != "$first" ] || fail "rotation kept the key"
[ "$(worker)" = "$(printf '%s\n%s' "$second" "$first")" ] || fail "the API's key stopped working before the next deploy"
if run ROTATE=true; then fail "a second rotation before a deploy would lock the API out"; fi
[ "$(worker)" = "$(printf '%s\n%s' "$second" "$first")" ] || fail "the refused rotation changed the Worker"
deploy || fail "deploy after a rotation"
run ROTATE=true || fail "rotation after a deploy"
checks "rotation after a deploy"
! worker | grep -qxF "$first" || fail "the oldest key still works"
[ "$(worker | wc -l)" -le 2 ] || fail "more than two keys"

new_world lost-once
run LOSE_PUTS=1 || fail "one lost write was not retried"
[ "$(wc -l < "$WORLD/puts")" -eq 2 ] || fail "one lost write: not two writes"
checks "one lost write"

new_world lost
if run LOSE_PUTS=2; then fail "a key the Worker never got passed"; fi
[ "$(wc -l < "$WORLD/puts")" -eq 2 ] || fail "it must try twice, then stop"
[ ! -e "$server/flow-relay-api-keys" ] || fail "an unaccepted key was kept for the API"
if deploy; then fail "a deploy without a key passed"; fi
[ ! -e "$server/.env" ] || fail "a deploy without a key wrote the .env"
made="$(cat "$server/flow-relay-api-keys.new")"
run || fail "the run after a failed one"
[ "$(cat "$server/flow-relay-api-keys")" = "$made" ] || fail "a failed run's key was not used again"
checks "after a failed run"

new_world no-worker
rm "$WORLD/worker/FLOW_RELAY_KEYS"
if run; then fail "a Worker without FLOW_RELAY_KEYS passed"; fi
[ ! -s "$WORLD/puts" ] && [ -z "$(ls -A "$server")" ] || fail "something was changed without FLOW_RELAY_KEYS"

# Lists the relay refuses: refused on the server, and by the check before the write.
k="$(printf 'A%.0s' $(seq 43))"
long="api-$(printf 'a%.0s' $(seq 29))"
new_world damaged
for list in broken "" "r-a:$k" "apix:$k" "API-A:$k" "api-a_b:$k" "$long:$k" "api-a:${k}A" "api-a:${k%A}" "api-a:${k%A}B" "api-a:${k%A}=" \
  "api-a:$k"$'\n'"api-a:$k" "api-a:$k"$'\n'"r-b:$k" "api-a:$k"$'\n'"api-b:$k"$'\n'"api-c:$k"; do
  printf '%s\n' "$list" > "$server/flow-relay-api-keys"
  cp "$server/flow-relay-api-keys" "$WORLD/before"
  if run ROTATE=true; then fail "a damaged key file passed"; fi
  cmp -s "$WORLD/before" "$server/flow-relay-api-keys" && [ ! -s "$WORLD/puts" ] && [ ! -e "$server/flow-relay-api-keys.new" ] \
    || fail "a damaged key file changed something"
  if deploy; then fail "a deploy with a damaged key file passed"; fi
  if bash scripts/deploy/flow-relay-api-key-server.sh . verify < "$WORLD/before" 2>/dev/null; then fail "verify passed a bad list"; fi
done
printf '%s\n' "${long%a}:$k" "api-b:$k" | bash scripts/deploy/flow-relay-api-key-server.sh . verify || fail "verify refused a good list"

# The check before the write is made in the job too, whatever the server prints.
new_world bad-answer
mkdir "$WORLD/bin"
printf '#!/usr/bin/env bash\ncat >/dev/null; echo "r-a:%s"\n' "$k" > "$WORLD/bin/ssh"
chmod +x "$WORLD/bin/ssh"
if run PATH="$WORLD/bin:$work/bin:$PATH"; then fail "a bad list from the server passed"; fi
[ ! -s "$WORLD/puts" ] || fail "a bad list was written"

new_world lite-busy
printf 'queued\nin_progress\ncompleted\nin_progress\ncompleted\n' > "$WORLD/lite"
run || { cat "$WORLD/log"; fail "waiting for a Lite deploy"; }
[ ! -s "$WORLD/lite" ] || fail "it did not wait for every Lite deploy"
checks "waiting for a Lite deploy"

for answer in down broken; do
  new_world "lite-$answer"
  echo "$answer" > "$WORLD/lite"
  if run; then fail "it went on without knowing the Lite deploys ($answer)"; fi
  grep -q "Could not read tamma-brain's Lite deploy runs" "$WORLD/log" || fail "no clear message ($answer)"
  [ ! -s "$WORLD/puts" ] && [ -z "$(ls -A "$server")" ] || fail "something was changed ($answer)"
done

# One that starts after the first look, and does not end in time.
new_world lite-stuck
printf 'completed\nqueued\nqueued\n' > "$WORLD/lite"
if run LITE_WAIT=0; then fail "it did not stop for a Lite deploy that goes on"; fi
grep -q "still queued or running" "$WORLD/log" || fail "no clear message for a Lite deploy that goes on"
[ ! -s "$WORLD/puts" ] || fail "it wrote during a Lite deploy"

# The signature tamma-brain's Worker and the C# reader also test against.
signed="$(python3 -I -c '
import runpy, sys, base64
probe = runpy.run_path("scripts/deploy/flow-relay-probe.py")
print(probe["sign"]("r-test", bytes(range(32)), "/v1/lite/flow-store/production/index.json", 1800000000000))')"
[ "$signed" = bc6de0133c46585a88b0ecdbb2075bf75669d864c09a787344005ed8afc7d9a8 ] || fail "the shared signature"
echo "OK: the API's relay key is made, set, checked, rotated and retried."
