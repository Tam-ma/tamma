#!/bin/bash
# tamma-runner-version: 1.28.0
#
# Tamma runner — the network of the agent's job (runner 1.28.0+).
#
# Every connection of the agent's user (agent-user.sh) goes through one small program,
# the gate, which a user of its own runs. The gate connects it when the address is on
# the list, and otherwise ends it and writes the address down. Nothing in the project
# has to know about it: the machine's firewall (iptables) sends the agent's
# connections there, and only the agent's.
#
#   Names:        the gate answers the agent's name look-ups itself, with an address
#                 that stands for the name. It asks no name server until a connection
#                 to that name is allowed, so a look-up tells nobody anything.
#   Connections:  TCP to a listed name and port. An entry without a port means 443 and
#                 80. A connection must also ask for the name that was looked up: the
#                 server name of TLS on 443, the Host of HTTP on 80, and either of them
#                 when it is used on another port. TLS goes through unopened.
#   This machine: open, by all its own addresses: dev servers, test databases and the
#                 key proxy.
#   All else:     UDP, IPv6 and connections to a bare address are refused, unless the
#                 list has that address.
#
# The list: GitHub, the package registries of the project's own package files, Tamma's
# server when the run has a channel, and what the repository or organization variable
# TAMMA_ALLOWED_HOSTS adds. The model provider is reached through the key proxy.
#
#   agent-network.sh start AGENT_USER GATE_USER   as soon as the two users are made,
#                                       called by agent-user.sh
#   agent-network.sh report             after the agent: the refused addresses, in the
#                                       run's summary and as the output `refused`
#   agent-network.sh stop               last, called by agent-user.sh. Goes by the name
#                                       of its firewall chain and needs no file of the
#                                       run, so it also ends what a killed job left.
#   agent-network.sh list               prints the list (also for the tests)
#
# Environment: TAMMA_ALLOWED_HOSTS, TAMMA_TASK, TAMMA_SCAN_NPM_REGISTRY, and GitHub's
# own GITHUB_WORKSPACE, GITHUB_EVENT_PATH, GITHUB_SERVER_URL, GITHUB_OUTPUT.

set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin

problem() {
  echo "::error::$1" >&2
  if [ -n "${GITHUB_OUTPUT:-}" ]; then printf 'problem=%s\n' "$1" >> "$GITHUB_OUTPUT"; fi
  exit 1
}
as_root() { if [ "$(id -u)" = 0 ]; then "$@"; else sudo -n "$@"; fi; }

ID="$(printf '%s' "${RUNNER_NAME:-runner} ${GITHUB_WORKSPACE:?}" | cksum | cut -d' ' -f1)"
CHAIN="TAMMA-${ID}"
STATE="${RUNNER_TEMP:?}/tamma-network"
RESOLVE_SOCKETS="/run/dbus/system_bus_socket /run/systemd/resolve/io.systemd.Resolve"

# ── The list ──────────────────────────────────────────────────────────────
has() { [ -n "$(git -C "$GITHUB_WORKSPACE" ls-files -- "$@" | head -n1)" ]; }
address_of() { # https://name[:port]/path → name[:port]
  printf '%s\n' "$1" | sed -nE 's#^https?://([A-Za-z0-9.-]+(:[0-9]+)?)(/.*)?$#\1#p'
}
allowed() {
  # GitHub. Release files and packages come from *.githubusercontent.com.
  echo "github.com api.github.com codeload.github.com *.githubusercontent.com ghcr.io *.pkg.github.com"
  address_of "${GITHUB_SERVER_URL:-https://github.com}"
  # Always: the agent's CLI comes from npm, and tools of many projects from these.
  echo "registry.npmjs.org registry.yarnpkg.com repo.yarnpkg.com nodejs.org"
  if has '*package.json'; then
    echo "cdn.playwright.dev playwright.download.prss.microsoft.com download.cypress.io cdn.cypress.io"
  fi
  if has '*.csproj' '*.fsproj' '*.vbproj' '*.sln' '*.slnx' '*nuget.config' '*NuGet.Config'; then
    echo "api.nuget.org globalcdn.nuget.org www.nuget.org"
  fi
  if has '*requirements*.txt' '*pyproject.toml' '*setup.py' '*Pipfile' '*uv.lock'; then echo "pypi.org files.pythonhosted.org"; fi
  if has '*Cargo.toml'; then echo "crates.io index.crates.io static.crates.io static.rust-lang.org"; fi
  # proxy.golang.org sends large modules from storage.googleapis.com, where anybody can
  # keep files, so that is not listed: Go then gets them from their source (GOPROXY in
  # agent-user.sh), Google's own from the last five.
  if has '*go.mod'; then echo "proxy.golang.org sum.golang.org golang.org google.golang.org go.dev dl.google.com go.googlesource.com"; fi
  if has '*pom.xml' '*build.gradle' '*build.gradle.kts' '*build.sbt'; then
    echo "repo.maven.apache.org repo1.maven.org plugins.gradle.org plugins-artifacts.gradle.org services.gradle.org downloads.gradle.org"
  fi
  if has '*Gemfile' '*.gemspec'; then echo "rubygems.org index.rubygems.org"; fi
  if has '*composer.json'; then echo "packagist.org repo.packagist.org"; fi
  if has '*pubspec.yaml'; then echo "pub.dev"; fi
  if has '*mix.exs'; then echo "hex.pm repo.hex.pm builds.hex.pm"; fi
  if [ "${TAMMA_TASK:-}" = "security-scan" ]; then
    echo "semgrep.dev"
    address_of "${TAMMA_SCAN_NPM_REGISTRY:-}"
  else
    # Tamma's server, for the run's live channel.
    address_of "$(jq -r '(.inputs.agent_config_json // "{}" | fromjson? // {}) | .channel.url? // "" | strings' "${GITHUB_EVENT_PATH:-/dev/null}" 2>/dev/null || true)"
  fi
  printf '%s\n' "${TAMMA_ALLOWED_HOSTS:-}" | tr ',;' '  '
}
# One entry a line, lower case. A bad entry of the customer's stops the run with its name.
list() {
  local entry shown
  git -C "$GITHUB_WORKSPACE" ls-files >/dev/null \
    || problem "The checkout's files could not be listed, so the project's package registries are not known."
  while IFS= read -r entry; do
    shown="${entry//[^A-Za-z0-9.:*\/_-]/?}"
    if ! [[ "$entry" =~ ^(\*\.)?[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?$ ]]; then
      problem "TAMMA_ALLOWED_HOSTS has an entry that is no address: '${shown}'. Write name, name:port or *.name."
    fi
    entry="$(printf '%s' "$entry" | tr '[:upper:]' '[:lower:]')"
    if [[ "$entry" =~ ^(localhost|(127|0)\.[0-9]+\.[0-9]+\.[0-9]+)(:|$) ]]; then
      problem "TAMMA_ALLOWED_HOSTS has the entry '${shown}', which is the runner machine itself. That is always open to the agent's job: remove the entry."
    fi
    printf '%s\n' "$entry"
  done < <(allowed | tr -s '[:space:]' '\n' | sed '/^$/d') | sort -u
}

# ── The gate ──────────────────────────────────────────────────────────────
write_gate() {
  cat <<'PY'
# Tamma's network gate: answers the agent's name look-ups and passes on its allowed
# connections. The list comes on stdin. Prints its two ports and goes to the background.
# The refused addresses are written to what stderr is: a file of the runner's user.
import os
import re
import socket
import struct
import sys
import threading

RULES = [line.strip() for line in sys.stdin if line.strip()]
BASE = struct.unpack("!I", socket.inet_aton("198.18.0.0"))[0]  # set aside for tests, never real
SIZE = 1 << 17
SO_ORIGINAL_DST = 80
MOST = 65536  # bytes read to find out which site a connection asks for
HERE = socket.gethostname().lower().split(".")[0]
names, numbers, blocked = {}, {}, {}
lock = threading.Lock()
record = os.dup(2)


def allowed(host, port):
    for rule in RULES:
        name, _, only = rule.partition(":")
        if port not in ((int(only),) if only else (443, 80)):
            continue
        if host == name or (name.startswith("*.") and host.endswith(name[1:])):
            return True
    return False


def shown(host):
    """What is published of a refused name, which is the agent's own text: its last
    three parts and at most 60 characters."""
    host = re.sub(r"[^A-Za-z0-9._-]", "?", host)
    parts = host.split(".")
    if len(parts) > 3 and not re.fullmatch(r"(\d{1,3}\.){3}\d{1,3}", host):
        host = "*." + ".".join(parts[-3:])
    return host[-60:]


def refused(host, port):
    key = "%s:%d" % (shown(host), port)
    with lock:
        if key not in blocked and len(blocked) >= 200:
            return
        blocked[key] = blocked.get(key, 0) + 1
        text = "".join("%d %s\n" % (n, k) for k, n in blocked.items()).encode()
        os.pwrite(record, text, 0)


def number_for(host):
    # This machine by name, also with its network's domain after it.
    if host.split(".")[0] == HERE or host.split(".")[-1] == "localhost":
        return socket.inet_aton("127.0.0.1")
    with lock:
        if host not in numbers:
            if len(numbers) >= SIZE - 2:
                return None
            numbers[host] = BASE + len(numbers) + 1
            names[numbers[host]] = host
        return struct.pack("!I", numbers[host])


def answer(query):
    """The reply to one DNS question: an address for A, nothing for any other type."""
    if len(query) < 17 or query[2] & 0x80 or query[4:6] != b"\0\1":
        return None
    labels, at = [], 12
    while query[at]:
        size = query[at]
        if size > 63 or at + 1 + size >= len(query):
            return None
        labels.append(query[at + 1:at + 1 + size])
        at += 1 + size
    kind = struct.unpack("!H", query[at + 1:at + 3])[0]
    question = query[12:at + 5]
    host = b".".join(labels).decode("ascii", "replace").lower()
    found = number_for(host) if kind == 1 and host else None
    head = query[:2] + bytes([0x80 | (query[2] & 0x79), 0x80]) + struct.pack("!HHHH", 1, 1 if found else 0, 0, 0)
    return head + question + (b"\xc0\x0c" + struct.pack("!HHIH", 1, 1, 60, 4) + found if found else b"")


def serve_names(server):
    while True:
        try:
            query, sender = server.recvfrom(4096)
            reply = answer(query)
            if reply:
                server.sendto(reply, sender)
        except (OSError, IndexError, struct.error):
            pass


def tls_name(data):
    """The server name in the first message of a TLS connection. None: more bytes are
    needed. Empty: there is no single one, or it is hidden (encrypted client hello)."""
    def size_at(at):
        return struct.unpack("!H", hello[at:at + 2])[0]

    hello, at = b"", 0
    while len(hello) < 4 or len(hello) < 4 + int.from_bytes(hello[1:4], "big"):
        if data[at:at + 1] not in (b"", b"\x16"):
            return ""
        if len(data) < at + 5:
            return None
        size = struct.unpack("!H", data[at + 3:at + 5])[0]
        if not size:
            return ""
        if len(data) < at + 5 + size:
            return None
        hello += data[at + 5:at + 5 + size]
        at += 5 + size
    if hello[0] != 1:
        return ""
    at = 4 + 34
    at += 1 + hello[at]
    at += 2 + size_at(at)
    at += 1 + hello[at]
    end = at + 2 + size_at(at)
    at += 2
    found = []
    while at < end:
        kind, size = size_at(at), size_at(at + 2)
        if kind == 0xFE0D:
            return ""
        if kind == 0:
            found.append(hello[at + 4:at + 4 + size])
        at += 4 + size
    if len(found) != 1 or found[0][2] != 0 or struct.unpack("!H", found[0][3:5])[0] != len(found[0]) - 5:
        return ""
    return found[0][5:].decode("ascii")


def http_name(data):
    """The Host of an HTTP request and the request to send on, or None: more bytes are
    needed. The request asks for one answer only, so that no second one with another
    Host follows on the same connection."""
    end = data.find(b"\r\n\r\n")
    if end < 0:
        return None
    first, *lines = data[:end].split(b"\r\n")
    fields = [re.fullmatch(rb"([!#$%&'*+.^_`|~0-9A-Za-z-]+):[ \t]*([^\r\n\0]*)", line) for line in lines]
    if not re.fullmatch(rb"[A-Z]+ /[!-~]* HTTP/1\.[01]", first) or not all(fields):
        return "", b""
    hosts = [f[2] for f in fields if f[1].lower() == b"host"]
    if len(hosts) != 1:
        return "", b""
    kept = [f[0] for f in fields if f[1].lower() not in (b"connection", b"keep-alive", b"proxy-connection", b"upgrade", b"http2-settings")]
    return re.sub(rb":\d+$", b"", hosts[0].strip()).decode("ascii"), b"\r\n".join([first, *kept, b"Connection: close"]) + data[end:]


def asks_for(port, data):
    """Which site a connection's first bytes ask for, and what to send on. None: more
    bytes are needed. A port of its own may carry anything (a database): name None."""
    try:
        if port == 443 or (port != 80 and data[:1] == b"\x16"):
            name = tls_name(data)
            return None if name is None else (name.lower().rstrip("."), data)
        if port == 80 or re.match(rb"[\r\n]*[A-Z]+ [^\n]* HTTP/1", data):
            found = http_name(data)
            return None if found is None else (found[0].lower().rstrip("."), found[1])
        if re.fullmatch(rb"[\r\n]*[A-Z]{0,20}( [^\n]*)?", data):
            return None  # may become an HTTP request
        return None, data
    except (IndexError, struct.error, UnicodeDecodeError):
        return "", b""


def opening(client, host, port):
    """The first bytes to send on, or None when they do not ask for the name that was looked up."""
    data = b""
    client.settimeout(60 if port in (443, 80) else None)
    while len(data) < MOST:
        piece = client.recv(MOST)
        if not piece and not data:
            return None  # opened and closed: nothing was asked for
        data += piece
        said = asks_for(port, data)
        if said is None and piece:
            continue
        name, first = said or ("", b"")
        if name is None or name == host:
            client.settimeout(None)
            return first
        refused(name or host, port)
        return None
    refused(host, port)
    return None


def reach(host, port):
    """Connects to an allowed address, but never to this machine or its cloud's own services."""
    error = OSError("no address")
    for family, kind, proto, _, where in socket.getaddrinfo(host, port, type=socket.SOCK_STREAM):
        if re.match(r"(127\.|0\.|169\.254\.|168\.63\.129\.16$|::1?$|::ffff:|fe80:|fd00:ec2::254$|fd20:ce::254$)", where[0].lower()):
            continue
        link = socket.socket(family, kind, proto)
        try:
            link.settimeout(20)
            link.connect(where)
            link.settimeout(None)
            return link
        except OSError as e:
            link.close()
            error = e
    raise error


def copy(source, target):
    try:
        while True:
            data = source.recv(65536)
            if not data:
                break
            target.sendall(data)
        target.shutdown(socket.SHUT_WR)
    except OSError:
        for end in (source, target):
            try:
                end.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


def pass_on(client):
    link = back = None
    try:
        _, port, number = struct.unpack("!HHI8x", client.getsockopt(socket.SOL_IP, SO_ORIGINAL_DST, 16))
        named = names.get(number)
        host = named or socket.inet_ntoa(struct.pack("!I", number))
        first = b""
        if not allowed(host, port):
            refused(host, port)
            first = None
        elif named and port in (443, 80):
            first = opening(client, host, port)
        if first is not None:
            link = reach(host, port)
            for end in (client, link):
                end.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
            back = threading.Thread(target=copy, args=(link, client), daemon=True)
            back.start()
            if named and port not in (443, 80):  # here the server may speak first
                first = opening(client, host, port)
        if first is not None:
            link.sendall(first)
            copy(client, link)
            back.join()
            client.close()
            link.close()
            return
    except (OSError, struct.error, UnicodeError):
        pass
    if link:
        try:
            link.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        if back:
            back.join()
        link.close()
    # Ends at once with a reset, as a closed port does.
    client.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
    client.close()


def main():
    dns = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    dns.bind(("127.0.0.1", 0))
    gate = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    gate.bind(("127.0.0.1", 0))
    gate.listen(512)
    print(dns.getsockname()[1], gate.getsockname()[1], flush=True)
    if os.fork():
        os._exit(0)
    os.setsid()
    os.chdir("/")
    null = os.open(os.devnull, os.O_RDWR)
    for fd in (0, 1, 2):
        os.dup2(null, fd)
    threading.Thread(target=serve_names, args=(dns,), daemon=True).start()
    while True:
        try:
            client, _ = gate.accept()
            threading.Thread(target=pass_on, args=(client,), daemon=True).start()
        except (OSError, RuntimeError):
            pass


if __name__ == "__main__":
    main()
PY
}

# ── The firewall: only the agent's user, only in chains of our own ─────────
rules_off() { # fails when a rule stays
  local tool table left=0
  local -a rule
  for tool in iptables ip6tables; do
    for table in nat filter; do
      while read -r -a rule; do
        rule[0]=-D
        as_root "$tool" -w -t "$table" "${rule[@]}" </dev/null || left=1
      done < <(as_root "$tool" -w -t "$table" -S OUTPUT 2>/dev/null | grep -- " -j ${CHAIN}\$")
      as_root "$tool" -w -t "$table" -F "$CHAIN" 2>/dev/null || true
      as_root "$tool" -w -t "$table" -X "$CHAIN" 2>/dev/null || true
    done
  done
  return "$left"
}
rules_on() { # USER_ID DNS_PORT GATE_PORT
  local tool
  as_root iptables -w -t nat -N "$CHAIN" &&
  as_root iptables -w -t nat -A "$CHAIN" -p udp --dport 53 -j REDIRECT --to-ports "$2" &&
  as_root iptables -w -t nat -A "$CHAIN" -m addrtype --dst-type LOCAL -j RETURN &&
  as_root iptables -w -t nat -A "$CHAIN" -p tcp -j REDIRECT --to-ports "$3" &&
  as_root iptables -w -t filter -N "$CHAIN" &&
  as_root iptables -w -t filter -A "$CHAIN" -p tcp --dport 53 -j REJECT --reject-with tcp-reset &&
  as_root iptables -w -t filter -A "$CHAIN" -m addrtype --dst-type LOCAL -j ACCEPT &&
  as_root iptables -w -t filter -A "$CHAIN" -j REJECT &&
  as_root iptables -w -t filter -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN" &&
  as_root iptables -w -t nat -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN" || return 1
  [ -e /proc/net/if_inet6 ] || return 0
  # The machine's own name servers may listen here too, and they ask others.
  as_root ip6tables -w -t filter -N "$CHAIN" &&
  as_root ip6tables -w -t filter -A "$CHAIN" -p udp --dport 53 -j REJECT &&
  as_root ip6tables -w -t filter -A "$CHAIN" -p tcp --dport 53 -j REJECT &&
  as_root ip6tables -w -t filter -A "$CHAIN" -m addrtype --dst-type LOCAL -j ACCEPT &&
  as_root ip6tables -w -t filter -A "$CHAIN" -j REJECT &&
  as_root ip6tables -w -t filter -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN"
}

start() {
  local agent="$1" gate="$2" uid ports tool socket names
  for tool in iptables python3 setfacl getfacl jq git; do
    command -v "$tool" >/dev/null 2>&1 \
      || problem "The runner machine has no '$tool' in its system folders, which limiting the agent's network needs."
  done
  names="$(list)" || exit 1
  stop || problem "The firewall rules of an earlier run could not be removed."
  uid="$(id -u "$agent")"
  mkdir -m 700 "$STATE"
  ports="$(printf '%s\n' "$names" | as_root runuser -u "$gate" -- /usr/bin/env -i PATH=/usr/bin:/bin python3 -I -c "$(write_gate)" 2> "${STATE}/refused")" || ports=""
  [[ "$ports" =~ ^[0-9]+\ [0-9]+$ ]] || problem "The gate that limits the agent's network did not start."
  # shellcheck disable=SC2086  # two numbers
  rules_on "$uid" $ports || { rules_off || true; problem "The machine's firewall (iptables) refused the rules that limit the agent's network."; }
  # systemd looks names up for anyone who asks it over these: not for the agent.
  for socket in $RESOLVE_SOCKETS; do
    [ -S "$socket" ] || continue
    as_root setfacl -m "u:${uid}:---" "$socket" \
      || problem "The access list of ${socket} could not be changed, which limiting the agent's name look-ups needs."
  done
  echo "The agent's network: ${names//$'\n'/ }"
}

stop() {
  local uid socket
  rules_off || return 1
  # Our entries whose user is gone. Another runner on this machine keeps its own.
  for socket in $RESOLVE_SOCKETS; do
    [ -S "$socket" ] || continue
    for uid in $(as_root getfacl -npc "$socket" 2>/dev/null | sed -n 's/^user:\(8[0-9][0-9]\):---.*$/\1/p'); do
      getent passwd "$uid" >/dev/null || as_root setfacl -x "u:${uid}" "$socket" || return 1
    done
  done
  rm -rf "$STATE"
}

report() {
  local lines names
  # Written by the gate, from names the agent chose: only lines of this shape go on.
  lines="$({ grep -xE '[0-9]{1,9} [A-Za-z0-9._?*-]{1,60}:[0-9]{1,5}' "${STATE}/refused" 2>/dev/null || true; } | sort -rn | head -n 20)"
  [ -n "$lines" ] || { echo "No connection was refused."; return 0; }
  names="$(printf '%s\n' "$lines" | cut -d' ' -f2)"
  echo "::warning::Connections the agent's job was not allowed to make: ${names//$'\n'/, }. To allow one, add it to the repository variable TAMMA_ALLOWED_HOSTS."
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    {
      echo "### Refused connections"
      echo
      echo "The agent's job may only reach the addresses on its list. To allow one of these, add it to the repository or organization variable \`TAMMA_ALLOWED_HOSTS\`. An address that is on the list is here when a connection to it asked for no name, or for one that is hidden."
      echo
      echo "| Address | Tries |"
      echo "|---|---|"
      printf '%s\n' "$lines" | awk '{printf "| `%s` | %d |\n", $2, $1}'
    } >> "$GITHUB_STEP_SUMMARY"
  fi
  if [ -n "${GITHUB_OUTPUT:-}" ]; then
    echo "refused=$(printf '%s\n' "$names" | jq -Rnc '[inputs]')" >> "$GITHUB_OUTPUT"
  fi
}

case "${1:-}" in
  start) start "$2" "$3" ;;
  stop) stop ;;
  report) report ;;
  list) list ;;
  --gate-program) write_gate ;;  # for the tests
  *) echo "usage: agent-network.sh start AGENT_USER GATE_USER | report | stop | list" >&2; exit 2 ;;
esac
