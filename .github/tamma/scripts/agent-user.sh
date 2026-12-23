#!/bin/bash
# tamma-runner-version: 1.28.0
#
# Tamma runner — the agent's own user, and the key proxy (runner 1.27.0+).
#
# The model provider's key is never where the agent can read it. Two users are made
# for each run, on the machine of the agent's job:
#   the agent's user   runs the agent, the project's tests, the scan and every later
#                      step that touches their files. It has no sudo and is in no
#                      other group, so not in docker's either.
#   the proxy's user   runs one small proxy that holds the key in its memory. It
#                      listens on 127.0.0.1, adds the key to requests for the model
#                      and sends them to the provider, and to nowhere else.
# A third user runs the gate of agent-network.sh, which limits what the agent's user can
# reach (runner 1.28.0+): from the moment that user exists.
# The runner's own user keeps its rights and runs no code of the branch after that.
#
#   agent-user.sh start    before the agent. Makes the users, limits the agent's network,
#                          hands the checkout to the agent's user and starts the proxy.
#                          Writes the proxy's address to $GITHUB_ENV (TAMMA_PROVIDER_ADDRESS), and to $GITHUB_PATH
#                          the folder with `as-tamma-agent`, the shell of the agent's
#                          steps. When it cannot, it writes `problem` to $GITHUB_OUTPUT.
#                          Environment: PROVIDER_KEY (may be empty: no proxy then),
#                          DEFAULT_BRANCH, TAMMA_RUN_SCRIPTS_DIR, JOB_MINUTES (the
#                          proxy ends by itself after that long).
#   agent-user.sh stop-proxy   after the agent: nothing later may use the key. Fails
#                          when a process of the proxy's user is left.
#   agent-user.sh take FILE DEST   copies a plain file of the agent's, with the
#                          agent's rights, so a link never leads to another file.
#   agent-user.sh finish   last. Ends everything the users left running, removes
#                          them and gives the checkout back to the runner's user.
#
# What the runner's user runs must not be the agent's to change. So `start` takes other
# users' write access away from the folders programs are found in, and stops the run
# when the agent's user could still write to one. This script itself finds programs only
# in the system's own folders.
#
# Needs Linux and a runner user with passwordless sudo (GitHub's runners have it).

set -euo pipefail
STEP_PATH="$PATH"
export PATH=/usr/sbin:/usr/bin:/sbin:/bin

problem() {
  echo "::error::$1"
  if [ -n "${GITHUB_OUTPUT:-}" ]; then printf 'problem=%s\n' "$1" >> "$GITHUB_OUTPUT"; fi
  exit 1
}
as_root() { if [ "$(id -u)" = 0 ]; then "$@"; else sudo -n "$@"; fi; }
as_user() { local user="$1"; shift; as_root runuser -u "$user" -- "$@"; }

# Users of its own for each runner, so that two runners on one machine never share them.
ID="$(printf '%s' "${RUNNER_NAME:-runner} ${GITHUB_WORKSPACE:?}" | cksum | cut -d' ' -f1)"
AGENT_USER="tamma-agent-${ID}"
PROXY_USER="tamma-proxy-${ID}"
GATE_USER="tamma-net-${ID}"
AGENT_DIR="/home/${AGENT_USER}"
MARK="made by the Tamma runner"

# shellcheck disable=SC2009  # pgrep cannot leave out the ended ones
running() { ps -o stat= -u "$1" 2>/dev/null | grep -v '^ *Z' || true; }  # ended ones do not count
remove_user() {
  local entry
  entry="$(getent passwd "$1")" || return 0
  case "$entry" in *":${MARK}:"*) ;; *) problem "The machine already has a user named $1 that Tamma did not make." ;; esac
  # Until nothing is left that could start something new.
  for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15; do
    # What cron or at would start later.
    as_root find /var/spool/cron /var/spool/at -type f -user "$1" -delete 2>/dev/null || true
    as_root pkill -KILL -u "$1" || true
    [ -n "$(running "$1")" ] || break
    sleep 0.2
  done
  [ -z "$(running "$1")" ] || problem "A process of the user $1 could not be ended."
  as_root userdel "$1" >/dev/null 2>&1 || as_root userdel --force "$1" >/dev/null 2>&1 || true
  if [ "$1" = "$AGENT_USER" ]; then as_root rm -rf "$AGENT_DIR" || return 1; fi
  if getent passwd "$1" >/dev/null 2>&1; then problem "The user $1 could not be removed."; fi
}

add_user() { # <name> <lowest number> <highest> <more options>
  local name="$1" low="$2" high="$3"
  shift 3
  as_root useradd --system -K "SYS_UID_MIN=${low}" -K "SYS_UID_MAX=${high}" -K "SYS_GID_MIN=${low}" -K "SYS_GID_MAX=${high}" \
    --user-group --no-create-home --comment "$MARK" "$@" "$name" || problem "The user $name could not be made."
}

# ── What the runner's user runs or reads ──
# Every folder programs are found in (the runner's PATH and sudo's), what is in it, what
# its links lead to and every folder on the way. `close` takes other users' write access
# away; `check`, run as the agent's user, names the first one it can write to.
write_path_check() {
  cat <<'PY'
import os
import stat
import sys

mode, folders = sys.argv[1], sys.argv[2].split(":")
seen = {}     # real path -> its mode
strict = set()  # folders where a new name must not appear, also not in one like /tmp


def visit(path):
    at, parts, links = "/", path.split("/")[::-1], 0
    while True:
        try:
            seen[at] = os.lstat(at).st_mode
            while parts and parts[-1] in ("", "."):
                parts.pop()
            if not parts:
                return at
            part = parts.pop()
            if part == "..":
                at = os.path.dirname(at)
                continue
            here = os.path.join(at, part)
            if stat.S_ISLNK(os.lstat(here).st_mode):
                links += 1
                if links > 40:
                    return None
                target = os.readlink(here)
                parts.extend(target.split("/")[::-1])
                at = "/" if target.startswith("/") else at
            else:
                at = here
        except FileNotFoundError:
            strict.add(at)  # whoever can write here can make what is missing
            return None
        except OSError:
            return None  # this user cannot get there


for folder in folders:
    if not folder.startswith("/"):
        print("the current folder, which is in PATH")
        sys.exit(1)
    real = visit(folder)
    if real is None:
        continue
    strict.add(real)
    try:
        names = os.listdir(real)
    except OSError:
        continue
    for name in names:
        visit(real + "/" + name)

for path, bits in sorted(seen.items()):
    if not (stat.S_ISDIR(bits) or stat.S_ISREG(bits)):
        continue
    shared = bits & stat.S_ISVTX and path not in strict
    if mode == "close":
        if bits & 0o002 and not bits & stat.S_ISVTX:
            try:
                os.chmod(path, stat.S_IMODE(bits) & ~0o002)
            except OSError:
                pass  # the check says so
    elif not shared and os.access(path, os.W_OK):
        print(path)
        sys.exit(1)
PY
}
# The system's folders, the runner's home, its own programs, its actions and its tool cache.
runner_places() {
  local pid="$$" exe place known all=(/usr /opt /etc "${HOME:-/}")
  while [ "${pid:-0}" -gt 1 ]; do
    exe="$(readlink "/proc/${pid}/exe" 2>/dev/null)" || exe=""
    case "$exe" in */Runner.Worker) all+=("${exe%/*/*}") ;; esac
    pid="$(sed -n 's/^PPid:[[:space:]]*//p' "/proc/${pid}/status" 2>/dev/null)" || pid=0
  done
  all+=("${RUNNER_WORKSPACE:+${RUNNER_WORKSPACE%/*}}" "${RUNNER_TOOL_CACHE:-}" "${AGENT_TOOLSDIRECTORY:-}")
  PLACES=()
  for place in "${all[@]}"; do
    place="$(realpath -e -- "$place" 2>/dev/null)" && [ "$place" != / ] || continue
    for known in ${PLACES[@]+"${PLACES[@]}"}; do case "$place/" in "$known"/*) continue 2 ;; esac; done
    PLACES+=("$place")
  done
}
# GitHub's machines have some 770,000 files in /usr and /opt that everybody can write to.
# Changing each takes minutes, so there, on a machine that lives for one job, both are
# read-only from here on, for everybody.
is_read_only() { findmnt -rno OPTIONS --mountpoint "$1" | grep -qE '(^|,)ro(,|$)'; }
read_only() { # <folder>: status 1 when that is not possible here
  [ "${RUNNER_ENVIRONMENT:-}" = github-hosted ] || return 1
  case "$1" in /usr|/opt) ;; *) return 1 ;; esac
  if findmnt -rno TARGET | grep -q "^$1/"; then return 1; fi  # another disk in it stays writable
  is_read_only "$1" && return 0
  as_root mount --bind "$1" "$1" && as_root mount -o remount,bind,ro "$1" && is_read_only "$1"
}
writable_again() {
  local place
  [ "${RUNNER_ENVIRONMENT:-}" = github-hosted ] || return 0
  for place in /usr /opt; do
    if is_read_only "$place"; then as_root umount -l "$place" || return 1; fi
  done
}
close_places() {
  local place open=()
  for place in "${PLACES[@]}"; do read_only "$place" || open+=("$place"); done
  PLACES=("${open[@]}")
  as_root find "${PLACES[@]}" -path "$GITHUB_WORKSPACE" -prune -o \( -type d -o -type f \) -perm -0002 \
    -exec chmod o-w {} + 2>/dev/null || true
  write_path_check | as_root python3 -I -S - close "$SEARCHED" || true
}
check_places() { # prints the first thing the agent's user can write to
  local found
  found="$(write_path_check | as_user "$AGENT_USER" python3 -I -S - check "$SEARCHED")" \
    || { echo "${found:-a folder that could not be checked}"; return 0; }
  as_user "$AGENT_USER" find /usr /opt -maxdepth 0 -writable 2>/dev/null || true
  as_user "$AGENT_USER" find "${PLACES[@]}" -path "$GITHUB_WORKSPACE" -prune -o \( -type d -o -type f \) -writable \
    -print -quit 2>/dev/null || true
}

# The provider's address comes from the workflow file on the default branch, so a
# working branch cannot send the key elsewhere.
upstream() {
  local path="${GITHUB_WORKFLOW_REF:-}" found
  path="${path#*/*/}"
  path="${path%%@*}"
  found="$(git show "refs/remotes/origin/${DEFAULT_BRANCH:?}:${path}" 2>/dev/null \
    | sed -n "s/^  TAMMA_ANTHROPIC_ADDRESS: '\(.*\)'\$/\1/p")" || true
  if [[ "$found" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._/-]*)?$ ]] \
      || [[ "$found" =~ ^http://127\.0\.0\.1:[0-9]+$ ]]; then
    printf '%s' "${found%/}"
  else
    return 1
  fi
}

write_proxy() {
  cat <<'PY'
# Tamma's key proxy: ADDRESS MINUTES. Reads two lines from stdin: the key, and the value
# a caller must send in its place. Listens on 127.0.0.1, prints its port, goes to the
# background and ends by itself after MINUTES. Only calls to the model are passed on,
# only to ADDRESS. It logs nothing.
import hmac
import http.client
import json
import os
import re
import signal
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

UPSTREAM = urlsplit(sys.argv[1])
SECONDS = int(sys.argv[2]) * 60
KEY = sys.stdin.readline().strip()
CALLER = sys.stdin.readline().strip()
MAX_BODY = 64 * 1024 * 1024
HOP = {"connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "proxy-connection",
       "te", "trailer", "transfer-encoding", "upgrade"}
# What the caller sends for these is dropped: the proxy sets the key itself.
OWN = {"host", "content-length", "authorization", "x-api-key", "cookie", "forwarded",
       "x-forwarded-for", "x-forwarded-host", "expect"}
CALLS = {
    "POST": re.compile(r"/v1/messages(/count_tokens)?(\?[^#\s]*)?"),
    "GET": re.compile(r"/v1/models(/[A-Za-z0-9][A-Za-z0-9._-]*)?(\?[^#\s]*)?"),
}


def once(pairs):
    names = [k for k, _ in pairs]
    if len(set(names)) != len(names):
        raise ValueError  # which of the two counts is not ours to guess
    return dict(pairs)


def fetches(call):
    """Whether the provider itself would open an address the caller names."""
    def by_address(content):
        for block in content if isinstance(content, list) else []:
            if isinstance(block, dict):
                source = block.get("source")
                if isinstance(source, dict) and (source.get("type") == "url" or by_address(source.get("content"))):
                    return True
                if by_address(block.get("content")):
                    return True
        return False

    tools = call.get("tools")
    return bool(call.get("mcp_servers")) \
        or any(isinstance(t, dict) and str(t.get("type") or "").startswith("web_fetch") for t in tools or []) \
        or by_address(call.get("system")) \
        or any(isinstance(m, dict) and by_address(m.get("content")) for m in call.get("messages") or [])


class Proxy(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def refuse(self, status, text):
        body = ('{"type":"error","error":{"type":"tamma_key_proxy","message":"%s"}}' % text).encode()
        self.close_connection = True
        self.send_response_only(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def body(self):
        if "transfer-encoding" in self.headers:
            if self.headers["transfer-encoding"].strip().lower() != "chunked" or "content-length" in self.headers:
                raise ValueError
            data = b""
            while True:
                size = int(self.rfile.readline(100).split(b";")[0].strip(), 16)
                if size < 0 or len(data) + size > MAX_BODY:
                    raise ValueError
                if size == 0:
                    while self.rfile.readline(8192).strip():
                        pass
                    return data
                data += self.rfile.read(size)
                self.rfile.readline(3)
        size = int(self.headers.get("content-length") or 0)
        if not 0 <= size <= MAX_BODY:
            raise ValueError
        return self.rfile.read(size)

    def forward(self):
        if not hmac.compare_digest((self.headers.get("x-api-key") or "").encode("utf-8", "replace"), CALLER.encode()):
            return self.refuse(401, "Only this run's agent may call.")
        call = CALLS.get(self.command)
        if call is None or not call.fullmatch(self.path):
            return self.refuse(403, "Only calls to the model are passed on.")
        try:
            body = self.body()
            call = json.loads(body.decode("utf-8"), object_pairs_hook=once) if self.command == "POST" else {}
            asks = fetches(call)
        except (ValueError, TypeError, AttributeError, RecursionError):
            return self.refuse(400, "The request body cannot be read.")
        if asks:
            return self.refuse(403, "In Tamma's agent job the provider may not open addresses: web fetch tools, mcp_servers and content given by url are refused. Web search works.")
        headers = {k: v for k, v in self.headers.items() if k.lower() not in HOP | OWN}
        headers["x-api-key"] = KEY
        kind = http.client.HTTPSConnection if UPSTREAM.scheme == "https" else http.client.HTTPConnection
        link = kind(UPSTREAM.hostname, UPSTREAM.port, timeout=900)
        try:
            link.request(self.command, UPSTREAM.path + self.path, body=body or None, headers=headers)
            answer = link.getresponse()
        except (OSError, ValueError, http.client.HTTPException):
            link.close()
            return self.refuse(502, "The model provider could not be reached.")
        try:
            size = answer.getheader("content-length")
            self.send_response_only(answer.status, answer.reason)
            for k, v in answer.getheaders():
                if k.lower() not in HOP and k.lower() != "content-length":
                    self.send_header(k, v)
            if size is not None:
                self.send_header("Content-Length", size)
            else:
                self.send_header("Transfer-Encoding", "chunked")
            self.end_headers()
            # Each piece goes on as it comes: answers are streamed.
            while True:
                piece = answer.read1(65536)
                if not piece:
                    break
                self.wfile.write(piece if size is not None else b"%x\r\n%s\r\n" % (len(piece), piece))
                self.wfile.flush()
            if size is None:
                self.wfile.write(b"0\r\n\r\n")
        except (OSError, http.client.HTTPException):
            self.close_connection = True
        finally:
            link.close()

    do_GET = do_POST = do_PUT = do_DELETE = do_PATCH = do_HEAD = do_OPTIONS = do_CONNECT = forward


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def handle_error(self, request, client_address):
        pass


if not KEY or not KEY.isascii() or not KEY.isprintable():
    sys.exit("The key is empty or not one line of text.")
if len(CALLER) < 32 or SECONDS <= 0:
    sys.exit("No value for the caller, or no time to run.")
server = Server(("127.0.0.1", 0), Proxy)
print(server.server_address[1], flush=True)
if os.fork():
    os._exit(0)
signal.alarm(SECONDS)
os.setsid()
os.chdir("/")
null = os.open(os.devnull, os.O_RDWR)
for fd in (0, 1, 2):
    os.dup2(null, fd)
server.serve_forever()
PY
}

# The shell of the agent's steps. It runs as the runner's user and passes the step's
# variables on over stdin, so none of them is ever an argument.
write_shell() {
  printf '#!/bin/bash\n# as-tamma-agent SCRIPT: runs a step as the agent user.\n'
  printf "AGENT_USER='%s'\nAGENT_DIR='%s'\n" "$AGENT_USER" "$AGENT_DIR"
  cat <<'SHELL'
set -uo pipefail
# This part finds programs only in the system's folders; the step gets its own PATH back.
export TAMMA_STEP_PATH="$PATH" PATH=/usr/sbin:/usr/bin:/sbin:/bin
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
as_agent() {
  if [ "$(id -u)" = 0 ]; then runuser -u "$AGENT_USER" -- "$@"; else sudo -n runuser -u "$AGENT_USER" -- "$@"; fi
}
script="$(mktemp "${here}/step.XXXXXX")" || exit 1
trap 'rm -f "$script"' EXIT
cat -- "$1" > "$script" && chmod 644 "$script" || exit 1
group_file="${AGENT_DIR}/temp/.group-${script##*.}"
# A step that is cancelled or out of time: end what it started. The signal is sent
# with the agent's own rights, so it reaches only the agent's processes.
end_step() {
  trap '' INT TERM
  local group signal
  group="$(as_agent head -c 20 "$group_file" 2>/dev/null | tr -dc '0-9')"
  for signal in TERM KILL; do
    [ -z "$group" ] || as_agent kill "-${signal}" -- "-${group}" 2>/dev/null
    for _ in 1 2 3 4 5 6; do kill -0 "$child" 2>/dev/null || exit 130; sleep 0.5; done
  done
  exit 130
}
trap end_step INT TERM
{ env -0 | as_agent /usr/bin/env -i /usr/bin/setsid --wait /bin/bash "${here}/launch" "$script" "$group_file"; } &
child=$!
wait "$child"
SHELL
}
write_launcher() {
  cat <<'LAUNCH'
# launch SCRIPT GROUP_FILE, as the agent's user: takes the step's variables from
# stdin, then runs the script. setsid made this process the head of its own group.
printf '%s\n' "$$" > "$2"
while IFS= read -r -d '' pair; do
  case "${pair%%=*}" in
    ''|[0-9]*|*[!A-Za-z0-9_]*) continue ;;
    HOME|USER|LOGNAME|SHELL|TMPDIR|XDG_*|SUDO_*|PATH|BASH*|SHELLOPTS|_|PWD|OLDPWD|SHLVL|UID|EUID|PPID|MAIL|IFS) continue ;;
  esac
  export "${pair?}"
done
LAUNCH
  printf "export HOME='%s' USER='%s' LOGNAME='%s' SHELL=/bin/bash RUNNER_TEMP='%s'\n" \
    "$AGENT_DIR" "$AGENT_USER" "$AGENT_USER" "${AGENT_DIR}/temp"
  # Go gets a module from its source when the proxy's own storage is not reachable.
  # shellcheck disable=SC2016  # expands in the launcher
  printf 'export GOPROXY="${GOPROXY:-https://proxy.golang.org|direct}"\n'
  # shellcheck disable=SC2016  # expands in the launcher
  printf 'export PATH="$TAMMA_STEP_PATH"\nunset pair TAMMA_STEP_PATH\nexec /bin/bash --noprofile --norc -eo pipefail "$1" < /dev/null\n'
}

# What every new user of the machine gets. GitHub's machines keep over 1 GB of tools
# (rustup's) in /etc/skel, so files are linked where they can be, not copied: the agent
# reads root's files and owns the folders, and rustup's one settings file is its own.
fill_home() {
  local settings="${AGENT_DIR}/.rustup/settings.toml"
  [ -d /etc/skel ] || return 0
  as_root cp -al /etc/skel/. "${AGENT_DIR}/" 2>/dev/null || as_root cp -a /etc/skel/. "${AGENT_DIR}/"
  if as_root test -f "$settings"; then
    as_root rm -f "$settings"
    as_root install -m 644 -o "$AGENT_USER" -g "$AGENT_USER" /etc/skel/.rustup/settings.toml "$settings"
  fi
  as_root find "$AGENT_DIR" -type d -exec chown "${AGENT_USER}:${AGENT_USER}" {} +
  as_root chmod 700 "$AGENT_DIR"
}

start() {
  local bin address="" port dir tool writable caller minutes="${JOB_MINUTES:-30}" SEARCHED PLACES
  [ "$(uname -s)" = Linux ] || problem "The agent's job needs a Linux runner."
  as_root true 2>/dev/null \
    || problem "The runner's user needs passwordless sudo, to run the agent as a user of its own. See 'Self-hosted runners' in the runner README."
  for tool in runuser useradd userdel setsid pkill ps getent git python3; do
    command -v "$tool" >/dev/null 2>&1 \
      || problem "The runner machine has no '$tool' in its system folders, which the agent's job needs."
  done

  # Read before anything belongs to the agent.
  if [ -n "${PROVIDER_KEY:-}" ]; then
    address="$(upstream)" || problem "TAMMA_ANTHROPIC_ADDRESS in the workflow on ${DEFAULT_BRANCH} is not an address the key may be sent to."
  fi

  case "$minutes" in ''|0*|*[!0-9]*|?????*) minutes=30 ;; esac

  remove_user "$AGENT_USER"
  remove_user "$PROXY_USER"
  remove_user "$GATE_USER"
  took() { echo "$1: ${SECONDS} s"; SECONDS=0; }
  SECONDS=0
  SEARCHED="${STEP_PATH}:$(as_root printenv PATH)"
  runner_places
  close_places
  took "Folders closed to other users"
  # Numbers for system users, so no subordinate ones come with them, and a range for each
  # kind, so a later run's proxy never gets the number of an earlier run's agent.
  add_user "$AGENT_USER" 800 899 --home-dir "$AGENT_DIR" --shell /bin/bash
  add_user "$PROXY_USER" 700 749 --home-dir / --shell /usr/sbin/nologin
  add_user "$GATE_USER" 750 799 --home-dir / --shell /usr/sbin/nologin
  if grep -sqE "^(${AGENT_USER}|$(id -u "$AGENT_USER")):" /etc/subuid /etc/subgid; then
    problem "The agent's user has subordinate user numbers on this machine (/etc/subuid), so it could leave its own."
  fi
  # Before anything runs as the agent's user, and while the checkout is the runner's:
  # Git lists no files in a folder of somebody else.
  "${TAMMA_RUN_SCRIPTS_DIR:?}/agent-network.sh" start "$AGENT_USER" "$GATE_USER"
  took "Network limited"
  as_root install -d -m 700 -o "$AGENT_USER" -g "$AGENT_USER" "$AGENT_DIR"
  fill_home
  as_root install -d -m 700 -o "$AGENT_USER" -g "$AGENT_USER" "${AGENT_DIR}/temp"
  took "Home folder made"
  if [ "$(id -Gn "$AGENT_USER")" != "$AGENT_USER" ] || as_user "$AGENT_USER" sudo -n true >/dev/null 2>&1; then
    problem "The agent's user has more rights than it may have on this machine."
  fi
  if as_user "$AGENT_USER" /bin/bash -c '[ -w /var/run/docker.sock ]'; then
    problem "Docker on this machine takes commands from every user, so it does not keep the key from the agent."
  fi

  bin="$(mktemp -d "${RUNNER_TEMP:?}/tamma-shell.XXXXXX")"
  write_shell > "${bin}/as-tamma-agent"
  write_launcher > "${bin}/launch"
  write_proxy > "${bin}/key-proxy.py"
  chmod 755 "$bin" "${bin}/as-tamma-agent"
  chmod 644 "${bin}/launch" "${bin}/key-proxy.py"
  chmod -R a+rX "${TAMMA_RUN_SCRIPTS_DIR:?}"

  as_root chown -hR "${AGENT_USER}:${AGENT_USER}" "$GITHUB_WORKSPACE"
  # Both users must be able to walk to the folders they use, not to list them.
  for dir in "$GITHUB_WORKSPACE" "$bin" "$TAMMA_RUN_SCRIPTS_DIR"; do
    dir="$(dirname "$dir")"
    while [ "$dir" != / ]; do
      as_user "$AGENT_USER" test -x "$dir" || as_root chmod o+x "$dir"
      dir="$(dirname "$dir")"
    done
  done
  # What the runner and the steps so far left in the runner's temp folder (their outputs,
  # the event) is not the agent's to read.
  as_root find "$RUNNER_TEMP" -mindepth 1 -maxdepth 1 ! -path "$bin" ! -path "$TAMMA_RUN_SCRIPTS_DIR" -exec chmod o-rwx {} +
  as_root chmod o-r "$RUNNER_TEMP"
  if [ -f "${RUNNER_TEMP}/tamma-phases" ]; then
    as_root install -m 600 -o "$AGENT_USER" -g "$AGENT_USER" "${RUNNER_TEMP}/tamma-phases" "${AGENT_DIR}/temp/tamma-phases"
  fi

  took "Checkout handed over"
  writable="$(check_places)"
  took "Folders checked"
  [ -z "$writable" ] \
    || problem "The agent's user could change ${writable%%$'\n'*}, which the runner uses. Take other users' write access away on this machine."

  if [ -n "${PROVIDER_KEY:-}" ]; then
    # What the agent sends as its key. Good only for this run's proxy.
    caller="$(python3 -I -S -c 'import secrets; print("tamma-run-" + secrets.token_hex(32))')"
    echo "::add-mask::${caller}"
    # The key goes in over stdin: it is no argument and in no other user's variables.
    port="$(printf '%s\n%s\n' "$PROVIDER_KEY" "$caller" \
      | as_user "$PROXY_USER" /usr/bin/env -i PATH=/usr/bin:/bin python3 -I -S "${bin}/key-proxy.py" "$address" "$minutes")" || port=""
    case "$port" in
      ''|*[!0-9]*) problem "The key proxy did not start. The key must be one line of text." ;;
    esac
    printf 'TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:%s\nTAMMA_PROXY_TOKEN=%s\n' "$port" "$caller" >> "$GITHUB_ENV"
    echo "The provider key is held by the key proxy."
  else
    echo "No provider key for this run, so no key proxy."
  fi
  echo "$bin" >> "$GITHUB_PATH"
  echo "The agent runs as its own user, without sudo and without Docker."
}

case "${1:-}" in
  start) start ;;
  --proxy-program) write_proxy ;;  # for the tests
  --path-check) write_path_check ;;  # for the tests
  stop-proxy) remove_user "$PROXY_USER" ;;
  take)
    mkdir -p "$(dirname "$3")"
    # shellcheck disable=SC2016  # expands in the agent's shell
    as_user "$AGENT_USER" timeout 120 /bin/bash -c '[ -f "$1" ] && [ ! -L "$1" ] && exec cat -- "$1"' take "$2" > "$3" \
      || { rm -f "$3"; echo "There is no file $2 to take."; }
    ;;
  finish)
    if [ -z "$(getent passwd "$AGENT_USER" "$PROXY_USER" "$GATE_USER")" ] && [ -O "$GITHUB_WORKSPACE" ]; then
      "${TAMMA_RUN_SCRIPTS_DIR}/agent-network.sh" stop
      writable_again
      echo "Nothing to end."; exit 0
    fi
    # Each part runs whatever the others did. The Git settings the agent may have left go
    # first: the checkout's own last step would read them.
    failed=0
    as_root rm -rf "${GITHUB_WORKSPACE}/.git" || failed=1
    ( remove_user "$PROXY_USER" ) || failed=1
    ( remove_user "$AGENT_USER" ) || failed=1
    as_root rm -rf "${GITHUB_WORKSPACE}/.git" || failed=1  # written again meanwhile
    as_root chown -hR "$(id -u):$(id -g)" "$GITHUB_WORKSPACE" || failed=1
    "${TAMMA_RUN_SCRIPTS_DIR}/agent-network.sh" stop || failed=1  # once nothing runs that it limits
    ( remove_user "$GATE_USER" ) || failed=1
    writable_again || failed=1
    exit "$failed"
    ;;
  *) echo "usage: agent-user.sh start | stop-proxy | take FILE DEST | finish" >&2; exit 2 ;;
esac
