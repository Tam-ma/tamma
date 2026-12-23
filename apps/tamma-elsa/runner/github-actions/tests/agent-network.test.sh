#!/usr/bin/env bash
# Tests for agent-network.sh: the list of addresses, what the gate reads and passes on,
# the report, and starting and stopping on a made-up machine, anywhere; and, on Linux
# with passwordless sudo (CI), what the agent's user can reach, against github.com,
# registry.npmjs.org, example.com and a second machine made of a network namespace.
set -Eeuo pipefail  # -E: a failure inside a function names its line too
runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap '[ -n "${KEEP:-}" ] || rm -rf "$work" 2>/dev/null || true' EXIT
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
no() { if "$@"; then echo "Should have failed: $*" >&2; return 1; fi; }
problem() { sed -n 's/^problem=//p' "$GITHUB_OUTPUT" | tail -n1; }
said() { case "$(problem)" in *"$1"*) ;; *) echo "Wanted: $1. Got: $(problem)" >&2; return 1 ;; esac; }

# ── The list ──
# A folder whose files cannot be listed stops the run; the registries are never silently left out.
no bash "$net" list > "$work/out" 2>/dev/null
test ! -s "$work/out"
said "files could not be listed"
git init -q .
listed() { bash "$net" list > "$work/out" && grep -qxF -- "$1" "$work/out"; }
for entry in github.com registry.npmjs.org nodejs.org repo.yarnpkg.com tamma.example.test:8443; do listed "$entry"; done
for entry in pypi.org api.nuget.org cdn.playwright.dev proxy.golang.org; do no listed "$entry"; done
mkdir -p src/app; touch src/app/App.csproj pyproject.toml Cargo.toml src/app/package.json go.mod; git add -A
for entry in api.nuget.org pypi.org index.crates.io cdn.playwright.dev playwright.download.prss.microsoft.com \
  download.cypress.io cdn.cypress.io proxy.golang.org sum.golang.org dl.google.com; do listed "$entry"; done
no listed storage.googleapis.com
TAMMA_ALLOWED_HOSTS=$'db.example.test:5432, *.Example.org\n10.0.0.5:6379' bash "$net" list > "$work/out"
for entry in db.example.test:5432 '*.example.org' 10.0.0.5:6379; do grep -qxF -- "$entry" "$work/out"; done
TAMMA_TASK=security-scan TAMMA_SCAN_NPM_REGISTRY=https://npm.example.test/x/ bash "$net" list > "$work/out"
grep -qx npm.example.test "$work/out"; grep -qx semgrep.dev "$work/out"
no grep -q tamma.example "$work/out"  # a scan has no channel
# The reason for a bad entry is said, and never lands in the list.
for bad in '*' '*.*.org' 'https://x.org' 'x.org:port' 'x.org/path' '-x.org' "x'y.org"; do
  no env TAMMA_ALLOWED_HOSTS="$bad" bash "$net" list > "$work/out" 2> "$work/err"
  grep -q "^::error::TAMMA_ALLOWED_HOSTS has an entry that is no address" "$work/err"
  no grep -q "::error" "$work/out"
done
for here in 0.0.0.0 0.0.0.0:8080 127.0.0.1:5432 127.9.9.9 LocalHost:3000; do
  no env TAMMA_ALLOWED_HOSTS="$here" bash "$net" list > "$work/out" 2> "$work/err"
  said "'$here', which is the runner machine itself"
done
TAMMA_ALLOWED_HOSTS='localhost.example.test 10.127.0.1' bash "$net" list > "$work/out"
echo "Network list tests passed"

# ── The gate ──
bash "$net" --gate-program > "$work/gate.py"
python3 -I - "$work" <<'PY'
import importlib.util, io, os, socket, ssl, struct, sys
work = sys.argv[1]
sys.stdin = io.StringIO("github.com\n*.pkg.github.com\ndb.test:5432\n")
real, record = os.dup(2), os.open(work + "/refused", os.O_RDWR | os.O_CREAT | os.O_TRUNC, 0o600)
os.dup2(record, 2)
spec = importlib.util.spec_from_file_location("gate", work + "/gate.py")
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)
os.dup2(real, 2)
yes = [("github.com", 443), ("github.com", 80), ("npm.pkg.github.com", 443), ("db.test", 5432)]
no = [("github.com", 22), ("agithub.com", 443), ("github.com.evil.test", 443), ("pkg.github.com", 443),
      ("xpkg.github.com", 443), ("db.test", 443), ("", 443), ("198.18.0.1", 443)]
assert all(gate.allowed(*a) for a in yes), yes
assert not any(gate.allowed(*a) for a in no), no

# Name look-ups.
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
for here in ("localhost", "app.localhost", gate.HERE, gate.HERE + ".internal.test"):
    assert ask(here, 1)[-4:] == b"\x7f\0\0\1", here
for bad in (b"", b"\0" * 12, b"\0" * 5 + b"\1" + b"\0" * 6 + b"\x3fshort"):
    try:
        assert gate.answer(bad) is None
    except IndexError:
        pass

# What a connection asks for. TLS as Python really sends it, and with parts of our own.
def real_hello(name):
    context = ssl.create_default_context()
    context.check_hostname = False
    sent = ssl.MemoryBIO()
    try:
        context.wrap_bio(ssl.MemoryBIO(), sent, server_hostname=name).do_handshake()
    except ssl.SSLWantReadError:
        return sent.read()
def part(kind, value):
    return struct.pack("!HH", kind, len(value)) + value
def server_name(name, kind=0):
    return part(0, struct.pack("!HBH", len(name) + 3, kind, len(name)) + name)
def hello(*parts, pieces=1, kind=1):
    body = b"\3\3" + b"r" * 32 + b"\0" + b"\0\2\x13\1" + b"\1\0" + struct.pack("!H", len(b"".join(parts))) + b"".join(parts)
    message = bytes([kind]) + len(body).to_bytes(3, "big") + body
    step = -(-len(message) // pieces)
    return b"".join(b"\x16\3\1" + struct.pack("!H", len(message[i:i + step])) + message[i:i + step] for i in range(0, len(message), step))
whole = real_hello("GitHub.com")
for data in (whole, hello(part(10, b"xx"), server_name(b"github.com")), hello(server_name(b"github.com"), pieces=3), hello(server_name(b"github.com."))):
    for port in (443, 8443):
        assert gate.asks_for(port, data + b"more") == ("github.com", data + b"more")
        assert all(gate.asks_for(port, data[:n]) is None for n in range(1, len(data))), "it did not wait for the rest"
for data in (real_hello(None), hello(), hello(server_name(b"github.com"), server_name(b"other.test")),
             hello(server_name(b"github.com"), part(0xFE0D, b"hidden")), hello(server_name(b"github.com", kind=1)),
             hello(server_name(b"github.com"), kind=2), b"GET / HTTP/1.1\r\nHost: github.com\r\n\r\n", b"\x16\3\1\0\0" + whole,
             hello(server_name(b"g\xff")), hello(part(0, b"\0")), b"SSH-2.0-x\r\n"):
    assert gate.asks_for(443, data)[0] == "", data

def http(*lines, body=b""):
    return "\r\n".join(lines).encode() + b"\r\n\r\n" + body
request = http("GET /a?b=c HTTP/1.1", "Host: GitHub.com:80", "Connection: keep-alive, x", "Keep-Alive: 5", "Upgrade: h2c", "Accept: */*", body=b"rest")
for port in (80, 8080):
    assert gate.asks_for(port, request) == ("github.com", http("GET /a?b=c HTTP/1.1", "Host: GitHub.com:80", "Accept: */*", "Connection: close", body=b"rest"))
    assert all(gate.asks_for(port, request[:n]) is None for n in range(1, request.index(b"\r\n\r\n") + 3))
for lines in (["GET / HTTP/1.1"], ["GET / HTTP/1.1", "Host: github.com", "host: other.test"], ["GET http://other.test/ HTTP/1.1", "Host: github.com"],
              ["GET / HTTP/1.1", "Host : github.com"], ["GET / HTTP/1.1", "Host: github.com", " folded"], ["GET / HTTP/1.1", "Host: github.com\nHost: other.test"],
              ["", "GET / HTTP/1.1", "Host: github.com"], ["GET / HTTP/1.1", "X: a\rHost: other.test", "Host: github.com"]):
    assert gate.asks_for(80, http(*lines))[0] == "", lines
assert gate.asks_for(80, b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")[0] == ""
assert gate.asks_for(8080, http("", "GET / HTTP/1.1", "Host: other.test"))[0] == ""
# A port of its own may carry anything else.
for data in (b"\0\0\0\x08\x04\xd2\x16\x2f", b"*1\r\n$4\r\nPING\r\n", b"EHLO x\r\n", b"SSH-2.0-x\r\n", b"A\0\0\0", b"\x10\x1a"):
    assert gate.asks_for(5432, data) == (None, data), data

# A connection is read only until it says which site it wants. Another one is refused and written down.
def opened(port, *pieces):
    client, gates = socket.socketpair()
    for size in (socket.SO_SNDBUF, socket.SO_RCVBUF):
        client.setsockopt(socket.SOL_SOCKET, size, 1 << 18), gates.setsockopt(socket.SOL_SOCKET, size, 1 << 18)
    for piece in pieces:
        client.sendall(piece)
    client.shutdown(socket.SHUT_WR)
    return gate.opening(gates, "github.com", port)
assert opened(443, whole[:7], whole[7:]) == whole
assert opened(443, real_hello("a.b.c.other.test")) is None
assert opened(443, real_hello(None)) is None and opened(443, whole[:50]) is None and opened(80, b"x" * 70000) is None
assert opened(80, http("GET / HTTP/1.1", "Host: other.test")) is None
assert opened(443) is None  # opened and closed again: nothing to write down
text = open(work + "/refused").read()
assert text == "1 *.c.other.test:443\n2 github.com:443\n1 github.com:80\n1 other.test:80\n", text

# What is written down of a name: its last three parts, 60 characters, no other characters.
for name, seen in (("a.b.c.d.test", "*.c.d.test"), ("c.d.test", "c.d.test"), ("10.20.30.40", "10.20.30.40"), ("1.2.3.4.5.6", "*.4.5.6"),
                   ("x\n`y`.test", "x??y?.test"), ("s3cret" * 20 + ".test", ("s3cret" * 20 + ".test")[-60:])):
    assert gate.shown(name) == seen and len(gate.shown(name)) <= 60, gate.shown(name)
for n in range(500):
    gate.refused("n%d.test" % n, 443)
assert len(open(work + "/refused").readlines()) == 200

# An allowed name never leads to this machine or its cloud's own services.
class Link:
    tried = []
    def __init__(self, *a): pass
    def settimeout(self, s): pass
    def close(self): pass
    def connect(self, where): self.tried.append(where[0])
def leads_to(*addresses):
    gate.socket.getaddrinfo = lambda host, port, type: [(0, 0, 0, "", (a, port)) for a in addresses]
    try:
        gate.reach("github.com", 443)
        return True
    except OSError:
        return False
gate.socket.socket = Link
for never in ("127.0.0.1", "127.8.8.8", "0.0.0.0", "169.254.169.254", "168.63.129.16", "::1", "::", "::ffff:169.254.169.254",
              "FE80::1", "fd00:ec2::254", "fd20:ce::254"):
    assert not leads_to(never), never
assert Link.tried == []
assert leads_to("169.254.169.254", "140.82.112.3", "10.0.0.5") and leads_to("168.63.129.161") and leads_to("fd00:ec2::2541")
assert Link.tried == ["140.82.112.3", "168.63.129.161", "fd00:ec2::2541"], Link.tried
PY
echo "Network gate tests passed"

# ── The report: only lines of the gate's own shape, the most tried first, 20 at most ──
mkdir -p "$RUNNER_TEMP/tamma-network"
{
  # shellcheck disable=SC2016  # not a command
  printf '3 b.test:1\n1 *.a.test:443\n9 `x`.test:1\n9 @someone:1\n9 c.test:1 [x](http://y)\n9 %061d:1\nTraceback x\n9 d.test\n' 0
  for n in $(seq 30); do echo "2 n$n.test:443"; done
} > "$RUNNER_TEMP/tamma-network/refused"
: > "$GITHUB_OUTPUT"
bash "$net" report > "$work/out"
grep -q '^::warning::Connections the agent.s job was not allowed to make: b.test:1, n[0-9]*.test:443, .*TAMMA_ALLOWED_HOSTS' "$work/out"
# shellcheck disable=SC2016  # Markdown
grep -qF '| `b.test:1` | 3 |' "$GITHUB_STEP_SUMMARY"
# shellcheck disable=SC2016
test "$(grep -c '^| `' "$GITHUB_STEP_SUMMARY")" = 20
sed -n 's/^refused=//p' "$GITHUB_OUTPUT" | jq -e 'length == 20 and .[0] == "b.test:1" and all(.[]; test("^(b.test:1|n[0-9]+.test:443)$"))' > /dev/null
no grep -hE 'someone|http://y|Traceback|0000|x`|d\.test' "$work/out" "$GITHUB_STEP_SUMMARY" "$GITHUB_OUTPUT"
printf '1 *.a.test:443\n' > "$RUNNER_TEMP/tamma-network/refused"
bash "$net" report > "$work/out"
grep -qxF 'refused=["*.a.test:443"]' "$GITHUB_OUTPUT"
rm -rf "${RUNNER_TEMP:?}/tamma-network"
bash "$net" report | grep -qx "No connection was refused."
echo "Network report tests passed"

# ── Starting and stopping on a made-up machine ──
# The script looks only in the system's folders; this copy looks in made-up ones.
fakes="$work/fakes" bus="$work/bus"
mkdir "$work/tools"
python3 -c 'import socket, sys; socket.socket(socket.AF_UNIX).bind(sys.argv[1])' "$bus"
sed "s|^export PATH=.*|export PATH='$fakes:$work/tools'|; s|^RESOLVE_SOCKETS=.*|RESOLVE_SOCKETS='$bus'|" "$net" > "$work/here.sh"
test "$(grep -c "$work" "$work/here.sh")" = 2
for tool in bash env cksum cut sed grep head sort tr rm mkdir git jq python3 cat; do ln -s "$(command -v "$tool")" "$work/tools/$tool"; done
machine() { # <what does not work>
  mkdir -p "$fakes"
  : > "$work/calls"; : > "$GITHUB_OUTPUT"
  cat > "$fakes/sudo" <<< $'#!/bin/sh\nshift\nexec "$@"'
  cat > "$fakes/id" <<< $'#!/bin/sh\n[ $# = 1 ] && echo 1000 || echo 812'
  cat > "$fakes/iptables" <<F
#!/bin/sh
name="\${0##*/}"
echo "\$name \$*" >> "$work/calls"
if [ "\$4" = -S ]; then cat "$work/\$name.\$3" 2>/dev/null; exit 0; fi
case "\$*" in *"${1:-nothing}"*) exit 1 ;; esac
F
  cp "$fakes/iptables" "$fakes/ip6tables"
  cat > "$fakes/runuser" <<F
#!/bin/sh
echo "gate \$2" >> "$work/calls"
cat > "$work/got"
[ "${1:-}" = gate ] || echo 1111 2222
F
  cat > "$fakes/setfacl" <<F
#!/bin/sh
echo "setfacl \$*" >> "$work/calls"
[ "${1:-}" != setfacl ]
F
  cat > "$fakes/getfacl" <<< $'#!/bin/sh\ncat "'"$work"$'/acl" 2>/dev/null'
  cat > "$fakes/getent" <<< $'#!/bin/sh\n[ "$2" = 877 ]'
  chmod +x "$fakes"/*
}
start_here() { bash "$work/here.sh" start tamma-agent-1 tamma-net-1 > "$work/out" 2>&1; }
chain="TAMMA-$(printf '%s' "$RUNNER_NAME $GITHUB_WORKSPACE" | cksum | cut -d' ' -f1)"

machine; start_here
grep -q "^gate tamma-net-1$" "$work/calls"
grep -qx nodejs.org "$work/got"
# The chains are complete before anything is sent through them.
grep "^iptables " "$work/calls" | grep -E -- "-[AI] " > "$work/order"
test "$(grep -c "$chain" "$work/order")" = 8
tail -n 2 "$work/order" > "$work/last"
diff "$work/last" - <<F
iptables -w -t filter -I OUTPUT -m owner --uid-owner 812 -j $chain
iptables -w -t nat -I OUTPUT -m owner --uid-owner 812 -j $chain
F
grep -qx "setfacl -m u:812:--- $bus" "$work/calls"
bash "$work/here.sh" stop

# What does not work stops the run, with the reason.
for tool in iptables setfacl; do
  machine; mv "$fakes/$tool" "$work/away"; no start_here; said "has no '$tool'"
done
machine gate; no start_here; said "gate that limits the agent's network did not start"
for step in "REDIRECT --to-ports 1111" "REDIRECT --to-ports 2222" "-j REJECT" "filter -I OUTPUT" "nat -I OUTPUT"; do
  machine "$step"; no start_here; said "(iptables) refused the rules"
  tail -n 1 "$work/calls" | grep -qxF -- "ip6tables -w -t filter -X $chain"  # nothing half made stays
done
machine setfacl; no start_here; said "look-ups needs"
machine; no env TAMMA_ALLOWED_HOSTS='x/' bash "$work/here.sh" start tamma-agent-1 tamma-net-1 > "$work/out" 2>&1
said "no address: 'x/'"; no grep -q "^gate" "$work/calls"

# What a killed job left goes by the chain's name, without any file of that run. Other rules stay.
machine
for table in iptables.nat iptables.filter ip6tables.filter; do
  printf -- '-P OUTPUT ACCEPT\n-A OUTPUT -m owner --uid-owner 899 -j %s\n-A OUTPUT -m owner --uid-owner 899 -j %s9\n-A OUTPUT -j DOCKER\n-A OUTPUT -m owner --uid-owner 898 -j %s\n' "$chain" "$chain" "$chain" > "$work/$table"
done
# Entries of a user that is gone; one of a user that is there (877), and others' own.
printf 'user::rw-\nuser:899:---\nuser:877:---\nuser:120:---\nuser:850:rw-\ngroup::rw-\n' > "$work/acl"
bash "$work/here.sh" stop
grep -- " -D " "$work/calls" > "$work/gone"
test "$(grep -c "" "$work/gone")" = 6
test "$(grep -cE -- "^ip6?tables -w -t (nat|filter) -D OUTPUT -m owner --uid-owner 89[89] -j $chain\$" "$work/gone")" = 6
test "$(grep "^setfacl" "$work/calls")" = "setfacl -x u:899 $bus"
machine "-D OUTPUT"; no bash "$work/here.sh" stop  # a rule that stays is said
no start_here; said "earlier run could not be removed"
echo "Network start and stop tests passed"

if [ "$(uname -s)" != Linux ] || ! sudo -n true 2>/dev/null; then
  echo "The agent's network: not tested here (needs Linux and passwordless sudo)."
  exit 0
fi

# ── What the agent's user can reach ──
git config user.name t; git config user.email t@example.invalid
git commit -qm start
user="$RUNNER_TEMP/scripts/agent-user.sh"
# Without the limit there is no agent: its shell is not there, and nothing ran as it.
mkdir "$work/no-limit"; cp "$user" "$work/no-limit/"
# shellcheck disable=SC2016  # expands in that script
printf '#!/bin/bash\necho "$*" > "%s/asked"; ls -d "/home/$2" > "%s/home" 2>&1; exit 1\n' "$work" "$work" > "$work/no-limit/agent-network.sh"
chmod +x "$work/no-limit/agent-network.sh"
: > "$GITHUB_PATH"
no env TAMMA_RUN_SCRIPTS_DIR="$work/no-limit" PROVIDER_KEY="" bash "$user" start > "$work/out" 2>&1
grep -q "^start tamma-agent-[0-9]* tamma-net-[0-9]*$" "$work/asked"
grep -q "No such file" "$work/home"
test ! -s "$GITHUB_PATH"
bash "$user" finish; git init -q .; git add -A

# A second machine, which answers everything: what is refused below would really be answered.
other=10.213.77.2
sudo ip netns add tamma-test
trap 'sudo ip netns del tamma-test 2>/dev/null || true; rm -rf "$work" 2>/dev/null || true' EXIT
sudo ip link add tamma-t0 type veth peer name tamma-t1 netns tamma-test
sudo ip addr add 10.213.77.1/24 dev tamma-t0; sudo ip link set tamma-t0 up
sudo ip netns exec tamma-test ip addr add "$other/24" dev tamma-t1
sudo ip netns exec tamma-test ip link set tamma-t1 up
cat > "$work/answers.py" <<'PY'
import socket, sys, threading
def udp(address, port):
    s = socket.socket(socket.AF_INET6 if ":" in address else socket.AF_INET, socket.SOCK_DGRAM)
    s.bind((address, port))
    while True:
        data, sender = s.recvfrom(999)
        s.sendto(b"answer", sender)
def tcp(address, port):
    s = socket.create_server((address, port))
    while True:
        s.accept()[0].sendall(b"answer")
for spec in sys.argv[1:]:
    kind, address, port = spec.split("/")
    threading.Thread(target=dict(udp=udp, tcp=tcp)[kind], args=(address, int(port))).start()
PY
sudo ip netns exec tamma-test python3 "$work/answers.py" "udp/$other/9" "udp/$other/53" "tcp/$other/9" "tcp/$other/7" &
sudo python3 "$work/answers.py" udp/::1/53 &
sleep 2
cat > "$work/ask.py" <<'PY'
import socket, sys
kind, address, port = sys.argv[1].split("/")
s = socket.socket(socket.AF_INET6 if ":" in address else socket.AF_INET, socket.SOCK_DGRAM if kind == "udp" else socket.SOCK_STREAM)
s.settimeout(4)
s.connect((address, int(port)))
if kind == "udp":
    s.send(b"ask")
sys.exit(s.recv(9) != b"answer")
PY
chmod 755 "$work"; chmod 644 "$work/ask.py"
for ask in "udp/$other/9" "tcp/$other/9" "tcp/$other/7" udp/::1/53; do python3 "$work/ask.py" "$ask"; done
ping -c 1 -W 4 "$other" > /dev/null

export TAMMA_ALLOWED_HOSTS="$other:7 gist.github.com:22" ASK="$work/ask.py" OTHER="$other"
PROVIDER_KEY="" bash "$user" start > "$work/out" 2>&1
grep -q "The agent's network: .* cdn.playwright.dev" "$work/out"  # read before the checkout was handed over
AGENT="$(stat -c %U .)" GATE="$(getent passwd | sed -n 's/^\(tamma-net-[0-9]*\):.*/\1/p')"
test "$(id -u "$GATE")" -ge 750; test "$(id -u "$GATE")" -lt 800
PATH="$(tail -n 1 "$GITHUB_PATH"):$PATH"; export PATH
step() { cat > "$work/step.sh"; as-tamma-agent "$work/step.sh" > "$work/out" 2>&1; }
step <<'S'
get() { curl -sS -o /dev/null --max-time 20 "$@"; }
refused() { if "$@" >/dev/null 2>&1; then echo "allowed: $*"; exit 1; fi; }
get https://github.com/
get https://registry.npmjs.org/is-number
get http://github.com/
git ls-remote https://github.com/actions/checkout HEAD | grep -q HEAD
python3 -c 'import urllib.request as u; u.urlopen("https://registry.npmjs.org/is-number", timeout=20).read(1)'
if command -v node >/dev/null; then node -e 'fetch("https://registry.npmjs.org/is-number").then(r => r.text()).catch(e => { console.log(e); process.exit(1) })'; fi
refused get https://example.com/
refused get http://example.com:8080/
refused get --resolve github.com:443:1.1.1.1 https://github.com/
refused get https://1.1.1.1/
refused get --noproxy '*' http://169.254.169.254/metadata/instance
refused get http://168.63.129.16/
refused get -6 https://github.com/
refused get telnet://github.com:22
# A connection must ask for the name that was looked up.
refused get -k --connect-to one.workers.dev:443:registry.npmjs.org:443 https://one.workers.dev/
refused get --connect-to github.com:443:registry.npmjs.org:443 https://github.com/
refused get --connect-to github.com:443:example.com:443 https://github.com/
refused get -k --connect-to npmjs.example:22:gist.github.com:22 https://npmjs.example:22/
refused get -H 'Host: two.workers.dev' http://registry.npmjs.org/
refused get -H 'Host: github.com' http://example.com/
if openssl s_client -noservername -connect registry.npmjs.org:443 < /dev/null 2>/dev/null | grep -q "BEGIN CERTIFICATE"; then echo "No name was let through."; exit 1; fi
python3 - <<'PY'
import socket
link = socket.create_connection(("github.com", 80), 20)
link.sendall(b"GET / HTTP/1.1\r\nHost: github.com\r\n\r\nGET / HTTP/1.1\r\nHost: three.workers.dev\r\n\r\n")
answers = b""
while True:
    try:
        piece = link.recv(9999)
    except OSError:
        break
    if not piece:
        break
    answers += piece
assert answers.count(b"HTTP/1.1 ") == 1, answers[:300]
# On a port of its own the server may speak first.
link = socket.create_connection(("gist.github.com", 22), 20)
assert link.recv(4) == b"SSH-"
PY
# Of the other machine only the listed port; no UDP, no ping.
python3 "$ASK" "tcp/$OTHER/7"
for ask in "tcp/$OTHER/9" "udp/$OTHER/9" udp/::1/53; do refused python3 "$ASK" "$ask"; done
refused ping -c 1 -W 4 "$OTHER"
# Name look-ups never leave the machine, however they are asked.
python3 - "$OTHER" <<'PY'
import socket, struct, sys
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.settimeout(5)
q = b"\0\1\1\0\0\1\0\0\0\0\0\0\6secret\7example\3com\0\0\1\0\1"
s.sendto(q, (sys.argv[1], 53)); assert s.recv(512)[-4:-2] == b"\xc6\x12"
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
# This machine stays open, by every address and name of its own.
python3 -m http.server 18765 --bind 0.0.0.0 >/dev/null 2>&1 & server=$!
python3 -m http.server 18766 --bind ::1 >/dev/null 2>&1 & server6=$!
sleep 1
for address in 127.0.0.1 localhost app.localhost 0.0.0.0 "$(hostname)" $(hostname -I | tr ' ' '\n' | grep -v :); do
  get "http://$address:18765/" || { echo "not reached: $address"; exit 1; }
done
get 'http://[::1]:18766/'
kill "$server" "$server6"
refused sudo -n iptables -F
refused iptables -F
S
# Only the agent's user is limited.
curl -sS -o /dev/null --max-time 20 https://example.com/
: > "$GITHUB_OUTPUT"
bash "$net" report > "$work/out"
for address in example.com:443 example.com:8080 1.1.1.1:443 169.254.169.254:80 github.com:22 one.workers.dev:443 github.com:443 \
  npmjs.example:22 two.workers.dev:80 registry.npmjs.org:443 "$other:9"; do
  grep -qF "$address" "$work/out" || { echo "Not in the report: $address" >&2; false; }
done

# A job that was killed: GitHub empties the temp folder, and the next run starts as usual.
rules() { sudo iptables-save | grep -c -- "-A OUTPUT .*-j TAMMA-" || true; }
test "$(rules)" = 2
rm -rf "${RUNNER_TEMP:?}/tamma-network"
awk '$0 == "      - name: Clean up after an ended run" { on = 1; next } on && /^        run: \|$/ { shell = 1; next }
  shell && /^          / { print substr($0, 11); next } shell && NF { exit }' "$runner/tamma-agent.yml" > "$work/clean-up"
bash -e "$work/clean-up" > "$work/out" 2>&1
no getent passwd "$AGENT" "$GATE"
git init -q .; git add -A
PROVIDER_KEY="" bash "$user" start > "$work/out" 2>&1
PATH="$(tail -n 1 "$GITHUB_PATH"):$PATH"
test "$(rules)" = 2
step <<< 'curl -sS -o /dev/null https://github.com/; ! curl -s --max-time 9 https://example.com/'

# What the agent would start later goes with it.
step <<< 'if command -v crontab >/dev/null; then echo "0 0 1 1 * true" | crontab -; fi'
left() { sudo find /var/spool/cron /var/spool/at -type f \( -user "$1" -o -nouser \) 2>/dev/null || true; }
if command -v crontab > /dev/null; then test -n "$(left "$AGENT")"; fi
if [ -d /var/spool/cron/atjobs ]; then sudo install -m 700 -o "$AGENT" /dev/null /var/spool/cron/atjobs/a00001; fi
number="$(id -u "$AGENT")"
bash "$user" finish
test -z "$(left "$number")"
no grep -q "TAMMA-" <(sudo iptables-save; sudo ip6tables-save)
no getent passwd "$AGENT" "$GATE"
if command -v getfacl >/dev/null; then no grep -q "^user:8[0-9][0-9]:---" <(getfacl -npc /run/dbus/system_bus_socket 2>/dev/null); fi

# A list with a bad entry stops the run before the agent, and leaves nothing.
git init -q .; : > "$GITHUB_OUTPUT"; : > "$GITHUB_PATH"
no env TAMMA_ALLOWED_HOSTS='https://x.org/' PROVIDER_KEY="" bash "$user" start > "$work/out" 2>&1
said "TAMMA_ALLOWED_HOSTS has an entry"
test ! -s "$GITHUB_PATH"
bash "$user" finish
sudo ip netns del tamma-test
sudo pkill -f "$work/answers.py" || true
echo "Agent network tests passed"
