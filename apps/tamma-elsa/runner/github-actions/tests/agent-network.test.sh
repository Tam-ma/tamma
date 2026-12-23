#!/usr/bin/env bash
# Tests for agent-network.sh: the list of addresses and the gate's name look-ups
# anywhere; and, on Linux with passwordless sudo (CI), what the agent's user can
# reach, against github.com, registry.npmjs.org and example.com.
set -Eeuo pipefail  # -E: a failure inside a function names its line too
runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work" 2>/dev/null || true' EXIT
trap 'echo "agent-network test failed at line $LINENO" >&2; tail -n 30 "$work/out" 2>/dev/null >&2' ERR

export RUNNER_NAME="net-$$" RUNNER_TEMP="$work/temp" GITHUB_WORKSPACE="$work/repo" DEFAULT_BRANCH=main
export GITHUB_ENV="$work/env" GITHUB_PATH="$work/path" GITHUB_OUTPUT="$work/output" GITHUB_STEP_SUMMARY="$work/summary"
export TAMMA_RUN_SCRIPTS_DIR="$work/temp/scripts" GITHUB_EVENT_PATH="$work/event.json" TAMMA_TASK=implement
unset GITHUB_SERVER_URL TAMMA_SCAN_NPM_REGISTRY TAMMA_ALLOWED_HOSTS
mkdir -p "$RUNNER_TEMP/scripts" "$GITHUB_WORKSPACE"
cp "$runner/scripts/"agent-*.sh "$RUNNER_TEMP/scripts/"
net="$RUNNER_TEMP/scripts/agent-network.sh"
for f in "$GITHUB_ENV" "$GITHUB_PATH" "$GITHUB_OUTPUT" "$GITHUB_STEP_SUMMARY"; do : > "$f"; done
jq -n '{inputs: {agent_config_json: ({channel: {url: "https://Tamma.example.test:8443/x"}} | tojson)}}' > "$GITHUB_EVENT_PATH"
cd "$GITHUB_WORKSPACE"
git init -q .
listed() { bash "$net" list > "$work/out" && grep -qxF -- "$1" "$work/out"; }

# ── The list ──
listed github.com; listed registry.npmjs.org; listed tamma.example.test:8443
if listed pypi.org || listed api.nuget.org; then echo "A registry the project does not use is listed." >&2; false; fi
mkdir -p src/app; touch src/app/App.csproj pyproject.toml Cargo.toml; git add -A
listed api.nuget.org; listed pypi.org; listed index.crates.io
TAMMA_ALLOWED_HOSTS=$'db.example.test:5432, *.Example.org\n10.0.0.5:6379' bash "$net" list > "$work/out"
for entry in db.example.test:5432 '*.example.org' 10.0.0.5:6379; do grep -qxF -- "$entry" "$work/out"; done
TAMMA_TASK=security-scan TAMMA_SCAN_NPM_REGISTRY=https://npm.example.test/x/ bash "$net" list > "$work/out"
grep -qx npm.example.test "$work/out"; grep -qx semgrep.dev "$work/out"
if grep -q tamma.example "$work/out"; then echo "A scan has no channel." >&2; false; fi
for bad in '*' '*.*.org' 'https://x.org' 'x.org:port' 'x.org/path' '-x.org' "x'y.org"; do
  if TAMMA_ALLOWED_HOSTS="$bad" bash "$net" list > "$work/out" 2>&1; then echo "accepted: $bad" >&2; false; fi
  grep -q "TAMMA_ALLOWED_HOSTS has an entry that is no address" "$work/out"
done

# ── The gate: rules and name look-ups ──
bash "$net" --gate-program > "$work/gate.py"
python3 -I - "$work" <<'PY'
import importlib.util, io, struct, sys
work = sys.argv[1]
sys.argv = ["gate", work + "/blocked"]
sys.stdin = io.StringIO("github.com\n*.pkg.github.com\ndb.test:5432\n")
spec = importlib.util.spec_from_file_location("gate", work + "/gate.py")
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)
yes = [("github.com", 443), ("github.com", 80), ("npm.pkg.github.com", 443), ("db.test", 5432)]
no = [("github.com", 22), ("agithub.com", 443), ("github.com.evil.test", 443), ("pkg.github.com", 443),
      ("xpkg.github.com", 443), ("db.test", 443), ("", 443), ("198.18.0.1", 443)]
assert all(gate.allowed(*a) for a in yes), yes
assert not any(gate.allowed(*a) for a in no), no

def ask(name, kind):
    q = b"\x12\x34\x01\x00\0\1\0\0\0\0\0\0" + b"".join(bytes([len(p)]) + p.encode() for p in name.split(".")) + b"\0" + struct.pack("!HH", kind, 1)
    return gate.answer(q)
a = ask("GitHub.com", 1)
assert a[:2] == b"\x12\x34" and a[6:8] == b"\0\1", a
number = struct.unpack("!I", a[-4:])[0]
assert gate.names[number] == "github.com" and a[-4:-2] == b"\xc6\x12"
assert ask("github.com", 1)[-4:] == a[-4:] and ask("other.test", 1)[-4:] != a[-4:]
for kind in (28, 16, 15, 255):  # AAAA, TXT, MX, ANY: an empty answer
    assert ask("github.com", kind)[6:8] == b"\0\0"
for bad in (b"", b"\0" * 12, b"\0" * 5 + b"\1" + b"\0" * 6 + b"\x3fshort"):
    try:
        assert gate.answer(bad) is None
    except IndexError:
        pass
gate.refused("a.test\n`x`", 443); gate.refused("b.test", 1); gate.refused("b.test", 1)
assert open(work + "/blocked").read() == "1 a.test??x?:443\n2 b.test:1\n"
PY
mkdir -p "$RUNNER_TEMP/tamma-network/seen"; cp "$work/blocked" "$RUNNER_TEMP/tamma-network/seen/blocked"
bash "$net" report > "$work/out"
grep -q '::warning::Connections the agent.s job was not allowed to make: b.test:1, a.test??x?:443\. .*TAMMA_ALLOWED_HOSTS' "$work/out"
# shellcheck disable=SC2016  # Markdown
grep -qF '| `b.test:1` | 2 |' "$GITHUB_STEP_SUMMARY"
grep -qx 'blocked=b.test:1, a.test??x?:443' "$GITHUB_OUTPUT"
rm -rf "$RUNNER_TEMP/tamma-network"
bash "$net" report | grep -qx "No connection was refused."
echo "Network list and gate tests passed"

if [ "$(uname -s)" != Linux ] || ! sudo -n true 2>/dev/null; then
  echo "The agent's network: not tested here (needs Linux and passwordless sudo)."
  exit 0
fi

# ── What the agent's user can reach ──
git -c user.name=t -c user.email=t@example.invalid commit -qm start
PROVIDER_KEY="" bash "$RUNNER_TEMP/scripts/agent-user.sh" start > "$work/out" 2>&1
PATH="$(cat "$GITHUB_PATH"):$PATH"; export PATH
step() { cat > "$work/step.sh"; as-tamma-agent "$work/step.sh" > "$work/out" 2>&1; }
step <<'S'
get() { curl -sS -o /dev/null --max-time 20 "$@"; }
refused() { if "$@" >/dev/null 2>&1; then echo "allowed: $*"; exit 1; fi; }
get https://github.com/
get https://registry.npmjs.org/is-number
get http://github.com/
git ls-remote https://github.com/actions/checkout HEAD | grep -q HEAD
python3 -c 'import urllib.request as u; u.urlopen("https://registry.npmjs.org/is-number", timeout=20).read(1)'
refused get https://example.com/
refused get http://example.com:8080/
refused get -H 'Host: github.com' http://example.com/
refused get --connect-to github.com:443:example.com:443 https://github.com/
refused get --resolve github.com:443:1.1.1.1 https://github.com/
refused get https://1.1.1.1/
refused get --noproxy '*' http://169.254.169.254/metadata/instance
refused get http://168.63.129.16/
refused get -6 https://github.com/
refused get telnet://github.com:22
# Name look-ups never leave the machine, however they are asked.
python3 - <<'PY'
import socket, struct
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.settimeout(5)
q = b"\0\1\1\0\0\1\0\0\0\0\0\0\6secret\7example\3com\0\0\1\0\1"
s.sendto(q, ("8.8.8.8", 53)); assert s.recv(512)[-4:-2] == b"\xc6\x12"
for port in (123, 443, 5353):
    try:
        s.sendto(b"x", ("8.8.8.8", port)); s.recv(10); raise SystemExit("UDP went out")
    except OSError:
        pass
# The gate takes the connection and ends it: nothing ever comes back.
try:
    link = socket.create_connection(("8.8.8.8", 53), 5)
    link.sendall(struct.pack("!H", len(q)) + q)
    answer = link.recv(10)
except OSError:
    answer = b""
if answer:
    raise SystemExit("TCP 53 went out")
PY
if command -v resolvectl >/dev/null; then refused timeout 10 resolvectl query example.org; fi
# This machine stays open: a dev server.
python3 -m http.server 18765 --bind 127.0.0.1 >/dev/null 2>&1 & server=$!; sleep 1
get http://127.0.0.1:18765/; get http://localhost:18765/; kill "$server"
refused sudo -n iptables -F
refused iptables -F
S
# Only the agent's user is limited.
curl -sS -o /dev/null --max-time 20 https://example.com/
bash "$net" report > "$work/out"
for address in example.com:443 example.com:8080 1.1.1.1:443 169.254.169.254:80 github.com:22; do grep -qF "$address" "$work/out"; done
bash "$RUNNER_TEMP/scripts/agent-user.sh" finish
if sudo -n iptables-save | grep -q "TAMMA-"; then echo "Rules are left." >&2; false; fi
if getent passwd | grep -q "^tamma-net-"; then echo "The gate's user is left." >&2; false; fi
if command -v getfacl >/dev/null && getfacl -n /run/dbus/system_bus_socket 2>/dev/null | grep -q "^user:[0-9]"; then echo "An access rule is left." >&2; false; fi

# A list with a bad entry stops the run before the agent, and leaves nothing.
git init -q .; : > "$GITHUB_OUTPUT"
if TAMMA_ALLOWED_HOSTS='https://x.org/' PROVIDER_KEY="" bash "$RUNNER_TEMP/scripts/agent-user.sh" start > "$work/out" 2>&1; then echo "A bad entry was accepted." >&2; false; fi
grep -q "^problem=TAMMA_ALLOWED_HOSTS has an entry" "$GITHUB_OUTPUT"
bash "$RUNNER_TEMP/scripts/agent-user.sh" finish
echo "Agent network tests passed"
