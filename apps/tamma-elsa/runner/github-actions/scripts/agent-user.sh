#!/usr/bin/env bash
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
# What the agent's user can reach is limited by agent-network.sh (runner 1.28.0+).
# The runner's own user keeps its rights and runs no code of the branch after that.
#
#   agent-user.sh start    before the agent. Makes the users, hands the checkout to the
#                          agent's user and starts the proxy. Writes the proxy's address
#                          to $GITHUB_ENV (TAMMA_PROVIDER_ADDRESS), and to $GITHUB_PATH
#                          the folder with `as-tamma-agent`, the shell of the agent's
#                          steps. When it cannot, it writes `problem` to $GITHUB_OUTPUT.
#                          Environment: PROVIDER_KEY (may be empty: no proxy then),
#                          DEFAULT_BRANCH, TAMMA_RUN_SCRIPTS_DIR.
#   agent-user.sh stop-proxy   after the agent: nothing later may use the key.
#   agent-user.sh take FILE DEST   copies a plain file of the agent's, with the
#                          agent's rights, so a link never leads to another file.
#   agent-user.sh finish   last. Ends everything the two users left running, removes
#                          them and gives the checkout back to the runner's user.
#
# Needs Linux and a runner user with passwordless sudo (GitHub's runners have it).

set -euo pipefail

problem() {
  echo "::error::$1"
  if [ -n "${GITHUB_OUTPUT:-}" ]; then printf 'problem=%s\n' "$1" >> "$GITHUB_OUTPUT"; fi
  exit 1
}
as_root() { if [ "$(id -u)" = 0 ]; then "$@"; else sudo -n "$@"; fi; }
as_user() { local user="$1"; shift; as_root runuser -u "$user" -- "$@"; }

# One pair of users per runner, so that two runners on one machine never share them.
ID="$(printf '%s' "${RUNNER_NAME:-runner} ${GITHUB_WORKSPACE:?}" | cksum | cut -d' ' -f1)"
AGENT_USER="tamma-agent-${ID}"
PROXY_USER="tamma-proxy-${ID}"
AGENT_DIR="/home/${AGENT_USER}"
MARK="made by the Tamma runner"

remove_user() {
  local entry
  entry="$(getent passwd "$1")" || return 0
  case "$entry" in *":${MARK}:"*) ;; *) problem "The machine already has a user named $1 that Tamma did not make." ;; esac
  # Until nothing is left that could start something new.
  for _ in 1 2 3 4 5 6 7 8 9 10; do
    as_root pkill -KILL -u "$1" || break
    sleep 0.2
  done
  as_root userdel "$1" >/dev/null 2>&1 || as_root userdel --force "$1" >/dev/null 2>&1 || true
  if [ "$1" = "$AGENT_USER" ]; then as_root rm -rf "$AGENT_DIR"; fi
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
# Tamma's key proxy. Reads the key from stdin, listens on 127.0.0.1, prints its port
# and goes to the background. Only calls to the model are passed on, only to the
# address it was started with. It logs nothing.
import http.client
import os
import re
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

UPSTREAM = urlsplit(sys.argv[1])
KEY = sys.stdin.readline().strip()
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
        call = CALLS.get(self.command)
        if call is None or not call.fullmatch(self.path):
            return self.refuse(403, "Only calls to the model are passed on.")
        try:
            body = self.body()
        except ValueError:
            return self.refuse(400, "The request body cannot be read.")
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
server = Server(("127.0.0.1", 0), Proxy)
print(server.server_address[1], flush=True)
if os.fork():
    os._exit(0)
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
  printf '#!/usr/bin/env bash\n# as-tamma-agent SCRIPT: runs a step as the agent user.\n'
  printf "AGENT_USER='%s'\nAGENT_DIR='%s'\n" "$AGENT_USER" "$AGENT_DIR"
  cat <<'SHELL'
set -uo pipefail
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
    HOME|USER|LOGNAME|SHELL|TMPDIR|XDG_*|SUDO_*|BASH*|SHELLOPTS|_|PWD|OLDPWD|SHLVL|UID|EUID|PPID|MAIL|IFS) continue ;;
  esac
  export "${pair?}"
done
LAUNCH
  printf "export HOME='%s' USER='%s' LOGNAME='%s' SHELL=/bin/bash RUNNER_TEMP='%s'\n" \
    "$AGENT_DIR" "$AGENT_USER" "$AGENT_USER" "${AGENT_DIR}/temp"
  # shellcheck disable=SC2016  # expands in the launcher
  printf 'unset pair\nexec /bin/bash --noprofile --norc -eo pipefail "$1" < /dev/null\n'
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
  local bin address="" port dir tool
  [ "$(uname -s)" = Linux ] || problem "The agent's job needs a Linux runner."
  as_root true 2>/dev/null \
    || problem "The runner's user needs passwordless sudo, to run the agent as a user of its own. See 'Self-hosted runners' in the runner README."
  for tool in runuser useradd userdel setsid pkill getent git; do
    command -v "$tool" >/dev/null 2>&1 || [ -x "/usr/sbin/$tool" ] \
      || problem "The runner machine has no '$tool', which the agent's job needs."
  done

  # Read before anything belongs to the agent.
  if [ -n "${PROVIDER_KEY:-}" ]; then
    address="$(upstream)" || problem "TAMMA_ANTHROPIC_ADDRESS in the workflow on ${DEFAULT_BRANCH} is not an address the key may be sent to."
  fi

  remove_user "$AGENT_USER"
  remove_user "$PROXY_USER"
  as_root useradd --user-group --no-create-home --home-dir "$AGENT_DIR" --shell /bin/bash --comment "$MARK" "$AGENT_USER"
  as_root useradd --user-group --no-create-home --home-dir / --shell /usr/sbin/nologin --comment "$MARK" "$PROXY_USER"
  as_root install -d -m 700 -o "$AGENT_USER" -g "$AGENT_USER" "$AGENT_DIR"
  fill_home
  as_root install -d -m 700 -o "$AGENT_USER" -g "$AGENT_USER" "${AGENT_DIR}/temp"
  if [ "$(id -Gn "$AGENT_USER")" != "$AGENT_USER" ] || as_user "$AGENT_USER" sudo -n true >/dev/null 2>&1; then
    problem "The agent's user has more rights than it may have on this machine."
  fi
  if as_user "$AGENT_USER" test -w /var/run/docker.sock; then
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

  if [ -n "${PROVIDER_KEY:-}" ]; then
    # The key goes in over stdin: it is no argument and in no other user's variables.
    port="$(printf '%s\n' "$PROVIDER_KEY" \
      | as_user "$PROXY_USER" /usr/bin/env -i PATH=/usr/bin:/bin python3 -I "${bin}/key-proxy.py" "$address")" || port=""
    case "$port" in
      ''|*[!0-9]*) problem "The key proxy did not start. It needs python3, and a key that is one line of text." ;;
    esac
    echo "TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:${port}" >> "$GITHUB_ENV"
    echo "The provider key is held by the key proxy."
  else
    echo "No provider key for this run, so no key proxy."
  fi
  "${TAMMA_RUN_SCRIPTS_DIR}/agent-network.sh" start "$AGENT_USER"
  echo "$bin" >> "$GITHUB_PATH"
  echo "The agent runs as its own user, without sudo and without Docker."
}

case "${1:-}" in
  start) start ;;
  --proxy-program) write_proxy ;;  # for the tests
  stop-proxy) if getent passwd "$PROXY_USER" >/dev/null 2>&1; then remove_user "$PROXY_USER"; fi ;;
  take)
    mkdir -p "$(dirname "$3")"
    # shellcheck disable=SC2016  # expands in the agent's shell
    as_user "$AGENT_USER" timeout 120 /bin/bash -c '[ -f "$1" ] && [ ! -L "$1" ] && exec cat -- "$1"' take "$2" > "$3" \
      || { rm -f "$3"; echo "There is no file $2 to take."; }
    ;;
  finish)
    if ! getent passwd "$AGENT_USER" >/dev/null 2>&1; then echo "Nothing to end."; exit 0; fi
    remove_user "$PROXY_USER"
    remove_user "$AGENT_USER"
    "${TAMMA_RUN_SCRIPTS_DIR}/agent-network.sh" stop
    # The runner's own last steps read no Git settings the agent may have left.
    as_root rm -rf "${GITHUB_WORKSPACE}/.git"
    as_root chown -hR "$(id -u):$(id -g)" "$GITHUB_WORKSPACE"
    ;;
  *) echo "usage: agent-user.sh start | stop-proxy | take FILE DEST | finish" >&2; exit 2 ;;
esac
