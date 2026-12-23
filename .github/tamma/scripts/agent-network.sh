#!/usr/bin/env bash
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
#                 80. TLS goes through unopened.
#   This machine: 127.0.0.1 is open: dev servers, test databases and the key proxy.
#   All else:     UDP, IPv6 and connections to a bare address are refused, unless the
#                 list has that address.
#
# The list: GitHub, the package registries of the project's own package files, Tamma's
# server when the run has a channel, and what the repository or organization variable
# TAMMA_ALLOWED_HOSTS adds. The model provider is reached through the key proxy.
#
#   agent-network.sh start AGENT_USER   before the agent, called by agent-user.sh
#   agent-network.sh report             after it: the refused addresses, in the run's
#                                       summary and as the output `blocked`
#   agent-network.sh stop               last, called by agent-user.sh
#   agent-network.sh list               prints the list (also for the tests)
#
# Environment: TAMMA_ALLOWED_HOSTS, TAMMA_TASK, TAMMA_SCAN_NPM_REGISTRY, and GitHub's
# own GITHUB_WORKSPACE, GITHUB_EVENT_PATH, GITHUB_SERVER_URL, GITHUB_OUTPUT.

set -euo pipefail

problem() {
  echo "::error::$1"
  if [ -n "${GITHUB_OUTPUT:-}" ]; then printf 'problem=%s\n' "$1" >> "$GITHUB_OUTPUT"; fi
  exit 1
}
as_root() { if [ "$(id -u)" = 0 ]; then "$@"; else sudo -n "$@"; fi; }

ID="$(printf '%s' "${RUNNER_NAME:-runner} ${GITHUB_WORKSPACE:?}" | cksum | cut -d' ' -f1)"
GATE_USER="tamma-net-${ID}"
CHAIN="TAMMA-${ID}"
STATE="${RUNNER_TEMP:?}/tamma-network"
MARK="made by the Tamma runner"
RESOLVE_SOCKETS="/run/dbus/system_bus_socket /run/systemd/resolve/io.systemd.Resolve"

# ── The list ──────────────────────────────────────────────────────────────
has() { [ -n "$(git -C "$GITHUB_WORKSPACE" ls-files -- "$@" 2>/dev/null | head -n1)" ]; }
address_of() { # https://name[:port]/path → name[:port]
  printf '%s\n' "$1" | sed -nE 's#^https?://([A-Za-z0-9.-]+(:[0-9]+)?)(/.*)?$#\1#p'
}
allowed() {
  # GitHub. Release files and packages come from *.githubusercontent.com.
  echo "github.com api.github.com codeload.github.com *.githubusercontent.com ghcr.io *.pkg.github.com"
  address_of "${GITHUB_SERVER_URL:-https://github.com}"
  # npm always: the agent's CLI comes from there.
  echo "registry.npmjs.org registry.yarnpkg.com"
  if has '*.csproj' '*.fsproj' '*.vbproj' '*.sln' '*.slnx' '*nuget.config' '*NuGet.Config'; then
    echo "api.nuget.org globalcdn.nuget.org www.nuget.org"
  fi
  if has '*requirements*.txt' '*pyproject.toml' '*setup.py' '*Pipfile' '*uv.lock'; then echo "pypi.org files.pythonhosted.org"; fi
  if has '*Cargo.toml'; then echo "crates.io index.crates.io static.crates.io static.rust-lang.org"; fi
  if has '*go.mod'; then echo "proxy.golang.org sum.golang.org storage.googleapis.com"; fi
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
  local entry
  while IFS= read -r entry; do
    if ! [[ "$entry" =~ ^(\*\.)?[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?$ ]]; then
      problem "TAMMA_ALLOWED_HOSTS has an entry that is no address: '${entry//[^A-Za-z0-9.:*\/_-]/?}'. Write name, name:port or *.name."
    fi
    printf '%s\n' "$entry" | tr '[:upper:]' '[:lower:]'
  done < <(allowed | tr -s ' \t\r\n' '\n\n\n\n' | sed '/^$/d') | sort -u
}

# ── The gate ──────────────────────────────────────────────────────────────
write_gate() {
  cat <<'PY'
# Tamma's network gate: answers the agent's name look-ups and passes on its allowed
# connections. Arguments: the file for refused addresses. The list comes on stdin.
import os
import re
import socket
import struct
import sys
import threading

BLOCKED = sys.argv[1]
RULES = [line.strip() for line in sys.stdin if line.strip()]
BASE = struct.unpack("!I", socket.inet_aton("198.18.0.0"))[0]  # set aside for tests, never real
SIZE = 1 << 17
SO_ORIGINAL_DST = 80
names, numbers, blocked = {}, {}, {}
lock = threading.Lock()


def allowed(host, port):
    for rule in RULES:
        name, _, only = rule.partition(":")
        if port not in ((int(only),) if only else (443, 80)):
            continue
        if host == name or (name.startswith("*.") and host.endswith(name[1:])):
            return True
    return False


def refused(host, port):
    key = "%s:%d" % (re.sub(r"[^A-Za-z0-9._-]", "?", host)[:200], port)
    with lock:
        if key not in blocked and len(blocked) >= 200:
            return
        blocked[key] = blocked.get(key, 0) + 1
        text = "".join("%d %s\n" % (n, k) for k, n in blocked.items())
        with open(BLOCKED + ".new", "w") as out:
            out.write(text)
        os.replace(BLOCKED + ".new", BLOCKED)


def number_for(host):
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


def reach(host, port):
    """Connects to an allowed address, but never to this machine or its cloud's own services."""
    error = OSError("no address")
    for family, kind, proto, _, where in socket.getaddrinfo(host, port, type=socket.SOCK_STREAM):
        if re.match(r"(127\.|0\.|169\.254\.|168\.63\.129\.16$|::1?$|::ffff:|fe80:)", where[0].lower()):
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
    link = None
    try:
        _, port, number = struct.unpack("!HHI8x", client.getsockopt(socket.SOL_IP, SO_ORIGINAL_DST, 16))
        host = names.get(number) or socket.inet_ntoa(struct.pack("!I", number))
        if allowed(host, port):
            link = reach(host, port)
        else:
            refused(host, port)
    except (OSError, struct.error, UnicodeError):
        pass
    if link is None:
        # Ends at once with a reset, as a closed port does.
        client.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
        client.close()
        return
    for end in (client, link):
        end.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
    back = threading.Thread(target=copy, args=(link, client), daemon=True)
    back.start()
    copy(client, link)
    back.join()
    client.close()
    link.close()


def main():
    dns = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    dns.bind(("127.0.0.1", 0))
    gate = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    gate.bind(("127.0.0.1", 0))
    gate.listen(512)
    open(BLOCKED, "w").close()
    print(dns.getsockname()[1], gate.getsockname()[1], flush=True)
    if os.fork():
        os._exit(0)
    os.setsid()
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
rules_off() {
  local tool table user
  user="$(cat "${STATE}/agent-uid" 2>/dev/null || true)"
  for tool in iptables ip6tables; do
    for table in nat filter; do
      [ -z "$user" ] || as_root "$tool" -w -t "$table" -D OUTPUT -m owner --uid-owner "$user" -j "$CHAIN" 2>/dev/null || true
      as_root "$tool" -w -t "$table" -F "$CHAIN" 2>/dev/null || true
      as_root "$tool" -w -t "$table" -X "$CHAIN" 2>/dev/null || true
    done
  done
}
rules_on() { # USER_ID DNS_PORT GATE_PORT
  as_root iptables -w -t nat -N "$CHAIN" &&
  as_root iptables -w -t nat -A "$CHAIN" -p udp --dport 53 -j REDIRECT --to-ports "$2" &&
  as_root iptables -w -t nat -A "$CHAIN" -d 127.0.0.0/8 -j RETURN &&
  as_root iptables -w -t nat -A "$CHAIN" -p tcp -j REDIRECT --to-ports "$3" &&
  as_root iptables -w -t filter -N "$CHAIN" &&
  as_root iptables -w -t filter -A "$CHAIN" -p tcp --dport 53 -j REJECT --reject-with tcp-reset &&
  as_root iptables -w -t filter -A "$CHAIN" -d 127.0.0.0/8 -j ACCEPT &&
  as_root iptables -w -t filter -A "$CHAIN" -j REJECT &&
  as_root iptables -w -t filter -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN" &&
  as_root iptables -w -t nat -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN" || return 1
  [ -e /proc/net/if_inet6 ] || return 0
  as_root ip6tables -w -t filter -N "$CHAIN" &&
  as_root ip6tables -w -t filter -A "$CHAIN" -d ::1 -j ACCEPT &&
  as_root ip6tables -w -t filter -A "$CHAIN" -j REJECT &&
  as_root ip6tables -w -t filter -I OUTPUT -m owner --uid-owner "$1" -j "$CHAIN"
}

remove_gate_user() {
  local entry
  entry="$(getent passwd "$GATE_USER")" || return 0
  case "$entry" in *":${MARK}:"*) ;; *) problem "The machine already has a user named ${GATE_USER} that Tamma did not make." ;; esac
  for _ in 1 2 3 4 5; do as_root pkill -KILL -u "$GATE_USER" || break; sleep 0.2; done
  as_root userdel "$GATE_USER" >/dev/null 2>&1 || as_root userdel --force "$GATE_USER" >/dev/null 2>&1 || true
}

start() {
  local agent="$1" uid ports tool socket
  uid="$(id -u "$agent")"
  for tool in iptables python3; do
    command -v "$tool" >/dev/null 2>&1 || [ -x "/usr/sbin/$tool" ] \
      || problem "The runner machine has no '$tool', which limits the agent's network."
  done
  list > "${RUNNER_TEMP}/tamma-allowed" || exit 1
  stop
  mkdir -p "$STATE"
  printf '%s\n' "$uid" > "${STATE}/agent-uid"
  mv "${RUNNER_TEMP}/tamma-allowed" "${STATE}/allowed"
  write_gate > "${STATE}/gate.py"
  as_root useradd --user-group --no-create-home --home-dir / --shell /usr/sbin/nologin --comment "$MARK" "$GATE_USER"
  as_root install -d -m 755 -o "$GATE_USER" -g "$GATE_USER" "${STATE}/seen"
  chmod 755 "$STATE"; chmod 644 "${STATE}/gate.py"
  ports="$(as_root runuser -u "$GATE_USER" -- /usr/bin/env -i PATH=/usr/bin:/bin python3 -I "${STATE}/gate.py" "${STATE}/seen/blocked" < "${STATE}/allowed")" || ports=""
  [[ "$ports" =~ ^[0-9]+\ [0-9]+$ ]] || problem "The gate that limits the agent's network did not start."
  # shellcheck disable=SC2086  # two numbers
  rules_on "$uid" $ports || { rules_off; problem "The machine's firewall (iptables) refused the rules that limit the agent's network."; }
  # systemd looks names up for anyone who asks it over these: not for the agent.
  for socket in $RESOLVE_SOCKETS; do
    [ -S "$socket" ] || continue
    as_root setfacl -m "u:${uid}:---" "$socket" 2>/dev/null \
      || problem "The runner machine needs 'setfacl' (package acl) to limit the agent's name look-ups."
  done
  echo "The agent's network: $(tr '\n' ' ' < "${STATE}/allowed")"
}

stop() {
  local uid socket
  uid="$(cat "${STATE}/agent-uid" 2>/dev/null || true)"
  rules_off
  for socket in $RESOLVE_SOCKETS; do
    [ -z "$uid" ] || [ ! -S "$socket" ] || as_root setfacl -x "u:${uid}" "$socket" 2>/dev/null || true
  done
  remove_gate_user
  as_root rm -rf "$STATE"
}

report() {
  local lines
  [ -s "${STATE}/seen/blocked" ] || { echo "No connection was refused."; return 0; }
  # Written by the gate, from names the agent chose: only these characters go on.
  lines="$(head -n 200 "${STATE}/seen/blocked" | tr -cd 'A-Za-z0-9._:? \n-' | sort -rn)"
  echo "::warning::Connections the agent's job was not allowed to make: $(printf '%s\n' "$lines" | awk '{printf "%s%s", (NR > 1 ? ", " : ""), $2}'). To allow one, add it to the repository variable TAMMA_ALLOWED_HOSTS."
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    {
      echo "### Refused connections"
      echo
      echo "The agent's job may only reach the addresses on its list. To allow one of these, add it to the repository or organization variable \`TAMMA_ALLOWED_HOSTS\`."
      echo
      echo "| Address | Tries |"
      echo "|---|---|"
      printf '%s\n' "$lines" | awk '{printf "| `%s` | %d |\n", $2, $1}'
    } >> "$GITHUB_STEP_SUMMARY"
  fi
  if [ -n "${GITHUB_OUTPUT:-}" ]; then
    echo "blocked=$(printf '%s\n' "$lines" | head -n 10 | awk '{printf "%s%s", (NR > 1 ? ", " : ""), $2}')" >> "$GITHUB_OUTPUT"
  fi
}

case "${1:-}" in
  start) start "$2" ;;
  stop) stop ;;
  report) report ;;
  list) list ;;
  --gate-program) write_gate ;;  # for the tests
  *) echo "usage: agent-network.sh start AGENT_USER | report | stop | list" >&2; exit 2 ;;
esac
