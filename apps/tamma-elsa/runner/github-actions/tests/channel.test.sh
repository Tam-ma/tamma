#!/usr/bin/env bash
# Tests for scripts/tamma-channel.sh, the runner's live channel to Tamma's
# server, against a fake server (OIDC, session and WebSocket in one Node file).
# open (the run's tamma-channel job): trades the job's OIDC token for a single-use
# ticket, retrying while Tamma has not yet recorded the run, and writes it only to
# $GITHUB_OUTPUT. start/request/stop (the agent's job): the ticket opens the socket
# and the welcome's run token reconnects it, messages are answered, a lost socket
# reconnects and resends the unanswered message with the same id, an unanswered
# message is a typed timeout, a run the server has ended or a newer socket stops
# the channel, a server that never welcomes is retried, stop ends the channel even
# when it hangs, a channel that is off or refused is a typed "unreachable", and no
# token reaches the log.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/channel.test.sh

# pass() always succeeds, so `check && pass || fail` is a plain if/else here.
# shellcheck disable=SC2015

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
CHANNEL="$(cd -- "${HERE}/../scripts" && pwd)/tamma-channel.sh"
WORK="$(mktemp -d)"
SERVER_PID=""
cleanup() {
  TAMMA_CHANNEL_DIR="${WORK}/ch" bash "$CHANNEL" stop >/dev/null 2>&1 || true
  [ -z "$SERVER_PID" ] || { kill "$SERVER_PID"; wait "$SERVER_PID"; } 2>/dev/null || true
  rm -rf "$WORK"
}
trap cleanup EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }
pass() { echo "ok: $*"; }
# Running, and not just an exited process waiting to be reaped.
alive() { kill -0 "$1" 2>/dev/null && [[ "$(ps -o stat= -p "$1" 2>/dev/null)" != Z* ]]; }

if ! node -e 'process.exit(typeof WebSocket === "function" ? 0 : 1)' 2>/dev/null; then
  echo "FAIL: these tests need Node.js 22 or newer"
  exit 1
fi

# ── The fake server ────────────────────────────────────────────────────
# Message types: ping → pong; slow → no answer; drop-once → the first copy drops
# the connection, the resend is answered; kick → ack, then close 4401 (the run
# token is no longer accepted); replace → close 4409. The mode "nowelcome" never
# answers auth.
cat > "${WORK}/server.mjs" <<'JS'
import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';

const [eventsFile, portFile, refuseWith, mode] = process.argv.slice(2);
const record = (e) => fs.appendFileSync(eventsFile, `${JSON.stringify(e)}\n`);
let sessions = 0;
let runs = 0;
let notYet = 2;
const tickets = new Set();
const tokens = new Set();
const dropped = new Set();

const frame = (opcode, payload) => {
  const body = Buffer.from(payload);
  const head = body.length < 126 ? Buffer.from([0x80 | opcode, body.length])
    : Buffer.from([0x80 | opcode, 126, body.length >> 8, body.length & 0xff]);
  return Buffer.concat([head, body]);
};
const closeFrame = (code) => { const b = Buffer.alloc(2); b.writeUInt16BE(code); return frame(8, b); };

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname === '/oidc') {
    record({ kind: 'oidc', audience: url.searchParams.get('audience'), bearer: req.headers.authorization === 'bearer req-secret' });
    res.end(JSON.stringify({ value: `oidc-secret-${crypto.randomUUID()}` }));
    return;
  }
  if (url.pathname === '/api/runner/channel/session' && req.method === 'POST') {
    let body = '';
    for await (const chunk of req) body += chunk;
    const json = JSON.parse(body);
    record({ kind: 'session', tenantId: json.tenantId, sessionId: json.sessionId, oidc: json.idToken.startsWith('oidc-secret-') });
    if (refuseWith) { res.statusCode = 403; res.end(JSON.stringify({ error: refuseWith })); return; }
    if (notYet-- > 0) { res.statusCode = 404; res.end(JSON.stringify({ error: 'unknown_session' })); return; }
    const ticket = `ticket-secret-${++sessions}`;
    tickets.add(ticket);
    res.end(JSON.stringify({ ticket, expiresAt: new Date(Date.now() + 900e3).toISOString(), runId: 42, socketPath: '/api/runner/channel' }));
    return;
  }
  res.statusCode = 404;
  res.end();
});

server.on('upgrade', (req, sock) => {
  const accept = crypto.createHash('sha1').update(`${req.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest('base64');
  sock.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  let authed = null;
  let buf = Buffer.alloc(0);
  const send = (m) => sock.write(frame(1, JSON.stringify({ v: 1, id: crypto.randomUUID(), replyTo: null, data: {}, ...m })));
  sock.on('error', () => {});
  sock.on('data', (d) => {
    buf = Buffer.concat([buf, d]);
    for (;;) {
      if (buf.length < 2) return;
      const opcode = buf[0] & 0x0f;
      let len = buf[1] & 0x7f;
      let off = 2;
      if (len === 126) { if (buf.length < 4) return; len = buf.readUInt16BE(2); off = 4; }
      if (buf.length < off + 4 + len) return;
      const mask = buf.subarray(off, off + 4);
      const payload = Buffer.from(buf.subarray(off + 4, off + 4 + len)).map((b, i) => b ^ mask[i % 4]);
      buf = buf.subarray(off + 4 + len);
      if (opcode === 8) { sock.end(closeFrame(1000)); return; }
      if (opcode === 9) { sock.write(frame(10, payload)); continue; }
      if (opcode !== 1) continue;
      const m = JSON.parse(Buffer.from(payload).toString());
      if (!authed) {
        record({ kind: 'auth', by: m.data?.ticket ? 'ticket' : 'token' });
        if (mode === 'nowelcome') continue;
        if (m.data?.ticket && tickets.delete(m.data.ticket)) {
          authed = `run-secret-${++runs}`;
          tokens.add(authed);
          send({ type: 'welcome', replyTo: m.id, data: { token: authed } });
        } else if (m.data?.token && tokens.has(m.data.token)) {
          authed = m.data.token;
          send({ type: 'welcome', replyTo: m.id });
        } else { sock.end(closeFrame(4401)); return; }
        continue;
      }
      record({ kind: 'msg', type: m.type, id: m.id, token: authed });
      if (m.type === 'ping') send({ type: 'pong', replyTo: m.id });
      else if (m.type === 'drop-once') {
        if (!dropped.has(m.id)) { dropped.add(m.id); sock.destroy(); return; }
        send({ type: 'pong', replyTo: m.id });
      } else if (m.type === 'replace') {
        sock.end(closeFrame(4409));
        return;
      } else if (m.type === 'kick') {
        tokens.delete(authed);
        send({ type: 'ack', replyTo: m.id });
        sock.end(closeFrame(4401));
        return;
      }
    }
  });
});

server.listen(0, '127.0.0.1', () => fs.writeFileSync(portFile, String(server.address().port)));
JS

start_server() { # $1 = refuse code (optional), $2 = mode (optional)
  rm -f "${WORK}/events.jsonl" "${WORK}/port"
  : > "${WORK}/events.jsonl"
  node "${WORK}/server.mjs" "${WORK}/events.jsonl" "${WORK}/port" "${1:-}" "${2:-}" &
  SERVER_PID=$!
  for _ in $(seq 1 50); do [ -s "${WORK}/port" ] && break; sleep 0.1; done
  PORT="$(cat "${WORK}/port")"
}

stop_all() {
  TAMMA_CHANNEL_DIR="${WORK}/ch" bash "$CHANNEL" stop >/dev/null 2>&1 || true
  sleep 0.5
  kill "$SERVER_PID" 2>/dev/null || true
  wait "$SERVER_PID" 2>/dev/null || true
  SERVER_PID=""
  rm -rf "${WORK}/ch"
}

use_config() { # $1 = agent-config.json contents
  mkdir -p "${WORK}/run/.tamma"
  printf '%s' "$1" > "${WORK}/run/.tamma/agent-config.json"
}

TENANT="0192a8b0-7777-7abc-8def-000000000001"
open_session() { # the tamma-channel job's step; $1 = the OIDC request URL's query (default ?api-version=2.0)
  : > "${WORK}/output"
  (cd "${WORK}/run" && TAMMA_AGENT_CONFIG=.tamma/agent-config.json TAMMA_SESSION_ID=sess-1 \
    TAMMA_CHANNEL_OPEN_SECONDS=20 GITHUB_OUTPUT="${WORK}/output" \
    ACTIONS_ID_TOKEN_REQUEST_URL="http://127.0.0.1:${PORT}/oidc${1-?api-version=2.0}" ACTIONS_ID_TOKEN_REQUEST_TOKEN=req-secret \
    bash "$CHANNEL" open)
}
channel() { # the agent's job: no OIDC variables, only the ticket
  (cd "${WORK}/run" && TAMMA_DIR=.tamma TAMMA_CHANNEL_DIR="${WORK}/ch" TAMMA_CHANNEL_START_SECONDS="${START_SECONDS:-20}" \
    TAMMA_CHANNEL_TICKET="$(sed -n 's/^ticket=//p' "${WORK}/output")" \
    bash "$CHANNEL" "$@")
}
count() { jq -s "map(select($1)) | length" "${WORK}/events.jsonl"; }

# ── 1. Opens, answers, times out, resends; a run the server ends stops ──
start_server
use_config "{\"conventions\":\"x\",\"channel\":{\"url\":\"http://127.0.0.1:${PORT}/\",\"tenantId\":\"${TENANT}\",\"audience\":\"aud test\"}}"

out="$(open_session)"
[ "$out" = "Tamma channel: session opened." ] && pass "open trades the OIDC token for a ticket" || fail "open: ${out}"
grep -q '^ticket=ticket-secret-1$' "${WORK}/output" && pass "the ticket goes to the job output only" || fail "output: $(cat "${WORK}/output")"
[ "$(count '.kind == "session"')" = 3 ] && pass "an unknown session is retried until Tamma has recorded the run" \
  || fail "session posts: $(count '.kind == "session"')"
[ "$(count '.kind == "session" and .tenantId == "'"$TENANT"'" and .sessionId == "sess-1" and .oidc')" = 3 ] \
  && pass "the session carries the tenant, the session id and the OIDC token" || fail "session request body"
[ "$(count '.kind == "oidc" and .audience == "aud test" and .bearer')" = 3 ] \
  && pass "the OIDC token is requested for the channel's audience" || fail "OIDC audience"

out="$(channel start)"
[ "$out" = "Tamma channel: connected." ] && pass "start connects with the ticket" || fail "start: ${out}"
[ ! -e "${WORK}/ch/ticket" ] && pass "the channel deletes its ticket file once read" || fail "ticket file left behind"
[ "$(count '.kind == "oidc"')" = 3 ] && pass "the agent's job requests no OIDC token" || fail "start requested an OIDC token"

reply="$(channel request ping '{"n":1}')"; code=$?
[ "$code" = 0 ] && [ "$(jq -r '.reply.type' <<< "$reply")" = pong ] && pass "a message is answered" || fail "ping: ${code} ${reply}"

reply="$(channel request slow '{}' 400)"; code=$?
[ "$code" = 4 ] && [ "$(jq -r '.error' <<< "$reply")" = timeout ] && pass "an unanswered message is a typed timeout" \
  || fail "slow: ${code} ${reply}"

reply="$(channel request drop-once '{}' 15000)"; code=$?
[ "$code" = 0 ] && [ "$(jq -r '.reply.type' <<< "$reply")" = pong ] && pass "a lost socket reconnects and the message is answered" \
  || fail "drop-once: ${code} ${reply}"
[ "$(jq -s '[.[] | select(.kind == "msg" and .type == "drop-once") | .id] | (length == 2 and .[0] == .[1])' "${WORK}/events.jsonl")" = true ] \
  && pass "the resend keeps the message id, so the server answers it once" || fail "resend id"
[ "$(count '.kind == "auth" and .by == "ticket"')" = 1 ] && [ "$(count '.kind == "auth" and .by == "token"')" -ge 1 ] \
  && pass "the ticket is spent once; the reconnect uses the welcome's run token" \
  || fail "auths: ticket $(count '.kind == "auth" and .by == "ticket"'), token $(count '.kind == "auth" and .by == "token"')"

if grep -Eq 'req-secret|run-secret|oidc-secret|ticket-secret|'"$TENANT" "${WORK}/ch/log"; then
  fail "the channel log holds a token or the tenant id"
else
  pass "the log holds no token and no tenant id"
fi
[ "$(stat -c %a "${WORK}/ch" 2>/dev/null || stat -f %Lp "${WORK}/ch")" = 700 ] && pass "the channel folder is private" || fail "folder mode"

reply="$(channel request kick '{}')"; code=$?
[ "$code" = 0 ] || fail "kick: ${code} ${reply}"
reply="$(channel request ping '{}' 20000)"; code=$?
[ "$code" = 3 ] && [ "$(jq -r '.error' <<< "$reply")" = unreachable ] && pass "after the server ends the run, a request is unreachable" \
  || fail "ping after kick: ${code} ${reply}"
[ "$(cat "${WORK}/ch/state")" = "failed unauthorized" ] && pass "the channel stops after the server refuses its token" \
  || fail "state after kick: $(cat "${WORK}/ch/state")"
stop_all

# ── 2. stop ends the channel, even one that hangs; 4409 stops it ────────
start_server
use_config "{\"channel\":{\"url\":\"http://127.0.0.1:${PORT}\",\"tenantId\":\"${TENANT}\",\"audience\":\"\"}}"
open_session "" > /dev/null
[ "$(count '.kind == "oidc" and .audience == "tamma-runner-channel"')" -ge 1 ] \
  && pass "an empty audience falls back to the default, and an OIDC URL without a query works" || fail "audience fallback / URL"
channel start > /dev/null
pid="$(cat "${WORK}/ch/pid")"
channel stop
alive "$pid" && fail "stop returns while the channel still runs" || pass "stop returns once the channel has ended"
[ ! -e "${WORK}/ch/pid" ] && [ ! -e "${WORK}/ch/sock" ] && pass "stop removes the channel's files" || fail "files left: $(ls "${WORK}/ch")"
reply="$(channel request ping '{}')"; code=$?
[ "$code" = 3 ] && [ "$(jq -r '.error' <<< "$reply")" = unreachable ] && pass "after stop, a request is unreachable" || fail "after stop: ${code} ${reply}"

open_session > /dev/null
channel start > /dev/null
pid="$(cat "${WORK}/ch/pid")"
kill -STOP "$pid"
out="$(channel stop)"
alive "$pid" && fail "a hung channel survives stop" || pass "stop ends a channel that does not answer"
[[ "$out" == *"did not stop when asked"* ]] && pass "ending it is reported" || fail "stop output: ${out}"

open_session > /dev/null
channel start > /dev/null
reply="$(channel request replace '{}' 2000)"; code=$?
[ "$code" = 3 ] && pass "a newer socket (4409) makes the request unreachable" || fail "replace: ${code} ${reply}"
sleep 0.3
[ "$(cat "${WORK}/ch/state")" = "failed replaced" ] && pass "the replaced channel stops" || fail "state after 4409: $(cat "${WORK}/ch/state")"

open_session > /dev/null
channel start > /dev/null
kill "$SERVER_PID"; wait "$SERVER_PID" 2>/dev/null; SERVER_PID=""
sleep 0.3
reply="$(channel request ping '{}' 500)"; code=$?
[ "$code" = 3 ] && [ "$(jq -r '.error' <<< "$reply")" = unreachable ] \
  && pass "a request while the server is gone is unreachable (never sent), not a timeout" || fail "server gone: ${code} ${reply}"
stop_all

# ── 2b. A server that never welcomes is given up on and retried ─────────
start_server "" nowelcome
use_config "{\"channel\":{\"url\":\"http://127.0.0.1:${PORT}\",\"tenantId\":\"${TENANT}\"}}"
open_session > /dev/null
out="$(TAMMA_CHANNEL_WELCOME_MS=400 START_SECONDS=3 channel start)"
[[ "$out" == *"not connected yet"* ]] && pass "no welcome: start does not hang" || fail "nowelcome start: ${out}"
[ "$(count '.kind == "auth"')" -ge 2 ] && pass "no welcome: the channel gives up on the socket and tries again" || fail "auth tries: $(count '.kind == "auth"')"
stop_all

# ── 3. The channel is off: nothing opens, a request is unreachable ──────
start_server
use_config '{"conventions":"x"}'
out="$(open_session)"
[ "$out" = "Tamma channel: off for this run." ] && [ ! -s "${WORK}/output" ] && pass "no channel in the config: open does nothing" || fail "off open: ${out}"
out="$(channel start)"
[ "$out" = "Tamma channel: off for this run." ] && pass "no channel in the config: start does nothing" || fail "off start: ${out}"
reply="$(channel request ping '{}')"; code=$?
[ "$code" = 3 ] && [ "$(jq -r '.error' <<< "$reply")" = unreachable ] && pass "an off channel answers unreachable" || fail "off request: ${code} ${reply}"
[ "$(count 'true')" = 0 ] && pass "an off channel contacts nobody" || fail "off channel made calls"
stop_all

# ── 4. The server refuses the run: no token, requests unreachable ───────
start_server workflow_mismatch
use_config "{\"channel\":{\"url\":\"http://127.0.0.1:${PORT}\",\"tenantId\":\"${TENANT}\"}}"
out="$(open_session)"
[[ "$out" == *"refused the channel session (workflow_mismatch)"* ]] && [ ! -s "${WORK}/output" ] \
  && pass "a refused session is reported with its code" || fail "refused: ${out}"
[ "$(count '.kind == "session"')" = 1 ] && pass "a refusal is not retried" || fail "refusal retried"
out="$(channel start)"
[[ "$out" == *"has no ticket"* ]] && pass "without a ticket, start does nothing" || fail "start without ticket: ${out}"
reply="$(channel request ping '{}')"; code=$?
[ "$code" = 3 ] && pass "without a ticket, a request is unreachable" || fail "no-ticket request: ${code} ${reply}"
stop_all

# ── 5. Plain http to a remote host is refused ──────────────────────────
start_server
use_config "{\"channel\":{\"url\":\"http://tamma.example\",\"tenantId\":\"${TENANT}\"}}"
out="$(open_session)"
[[ "$out" == *"must be https"* ]] && [ "$(count 'true')" = 0 ] && pass "the channel needs https" || fail "http: ${out}"
stop_all

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "All channel tests passed."
