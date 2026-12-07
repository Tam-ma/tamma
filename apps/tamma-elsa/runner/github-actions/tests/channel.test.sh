#!/usr/bin/env bash
# Tests for scripts/tamma-channel.sh, the runner's live channel to Tamma's
# server, against a fake server (OIDC, session and WebSocket in one Node file).
# open (the run's tamma-channel job): trades the job's OIDC token for a run token,
# retrying while Tamma has not yet recorded the run, and writes it only to
# $GITHUB_OUTPUT. start/request/stop (the agent's job): messages are answered, a
# lost socket reconnects and resends the unanswered message with the same id, an
# unanswered message is a typed timeout, a run the server has ended stops the
# channel, a channel that is off or refused is a typed "unreachable", and no token
# reaches the log.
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
  [ -z "$SERVER_PID" ] || kill "$SERVER_PID" 2>/dev/null || true
  rm -rf "$WORK"
}
trap cleanup EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }
pass() { echo "ok: $*"; }

if ! node -e 'process.exit(typeof WebSocket === "function" ? 0 : 1)' 2>/dev/null; then
  echo "FAIL: these tests need Node.js 22 or newer"
  exit 1
fi

# ── The fake server ────────────────────────────────────────────────────
# Message types: ping → pong; slow → no answer; drop-once → the first copy drops
# the connection, the resend is answered; kick → ack, then close 4401.
cat > "${WORK}/server.mjs" <<'JS'
import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';

const [eventsFile, portFile, refuseWith] = process.argv.slice(2);
const record = (e) => fs.appendFileSync(eventsFile, `${JSON.stringify(e)}\n`);
let sessions = 0;
let notYet = 2;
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
    const token = `run-secret-${++sessions}`;
    tokens.add(token);
    res.end(JSON.stringify({ token, expiresAt: new Date(Date.now() + 3600e3).toISOString(), runId: 42, socketPath: '/api/runner/channel' }));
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
        record({ kind: 'auth', token: m.data?.token });
        if (!tokens.has(m.data?.token)) { sock.end(closeFrame(4401)); return; }
        authed = m.data.token;
        send({ type: 'welcome', replyTo: m.id });
        continue;
      }
      record({ kind: 'msg', type: m.type, id: m.id, token: authed });
      if (m.type === 'ping') send({ type: 'pong', replyTo: m.id });
      else if (m.type === 'drop-once') {
        if (!dropped.has(m.id)) { dropped.add(m.id); sock.destroy(); return; }
        send({ type: 'pong', replyTo: m.id });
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

start_server() { # $1 = refuse code (optional)
  rm -f "${WORK}/events.jsonl" "${WORK}/port"
  : > "${WORK}/events.jsonl"
  node "${WORK}/server.mjs" "${WORK}/events.jsonl" "${WORK}/port" "${1:-}" &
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
open_session() { # the tamma-channel job's step
  : > "${WORK}/output"
  (cd "${WORK}/run" && TAMMA_AGENT_CONFIG=.tamma/agent-config.json TAMMA_SESSION_ID=sess-1 \
    TAMMA_CHANNEL_OPEN_SECONDS=20 GITHUB_OUTPUT="${WORK}/output" \
    ACTIONS_ID_TOKEN_REQUEST_URL="http://127.0.0.1:${PORT}/oidc?api-version=2.0" ACTIONS_ID_TOKEN_REQUEST_TOKEN=req-secret \
    bash "$CHANNEL" open)
}
channel() { # the agent's job: no OIDC variables, only the run token
  (cd "${WORK}/run" && TAMMA_DIR=.tamma TAMMA_CHANNEL_DIR="${WORK}/ch" TAMMA_CHANNEL_START_SECONDS=20 \
    TAMMA_CHANNEL_TOKEN="$(sed -n 's/^token=//p' "${WORK}/output")" \
    bash "$CHANNEL" "$@")
}
count() { jq -s "map(select($1)) | length" "${WORK}/events.jsonl"; }

# ── 1. Opens, answers, times out, resends; a run the server ends stops ──
start_server
use_config "{\"conventions\":\"x\",\"channel\":{\"url\":\"http://127.0.0.1:${PORT}/\",\"tenantId\":\"${TENANT}\",\"audience\":\"aud test\"}}"

out="$(open_session)"
[ "$out" = "Tamma channel: session opened." ] && pass "open trades the OIDC token for a run token" || fail "open: ${out}"
grep -q '^token=run-secret-1$' "${WORK}/output" && pass "the run token goes to the job output only" || fail "output: $(cat "${WORK}/output")"
[ "$(count '.kind == "session"')" = 3 ] && pass "an unknown session is retried until Tamma has recorded the run" \
  || fail "session posts: $(count '.kind == "session"')"
[ "$(count '.kind == "session" and .tenantId == "'"$TENANT"'" and .sessionId == "sess-1" and .oidc')" = 3 ] \
  && pass "the session carries the tenant, the session id and the OIDC token" || fail "session request body"
[ "$(count '.kind == "oidc" and .audience == "aud test" and .bearer')" = 3 ] \
  && pass "the OIDC token is requested for the channel's audience" || fail "OIDC audience"

out="$(channel start)"
[ "$out" = "Tamma channel: connected." ] && pass "start connects with the run token" || fail "start: ${out}"
[ ! -e "${WORK}/ch/token" ] && pass "the channel deletes its token file once read" || fail "token file left behind"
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

if grep -Eq 'req-secret|run-secret|oidc-secret|'"$TENANT" "${WORK}/ch/log"; then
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

# ── 2. stop ends the channel ───────────────────────────────────────────
start_server
use_config "{\"channel\":{\"url\":\"http://127.0.0.1:${PORT}\",\"tenantId\":\"${TENANT}\"}}"
open_session > /dev/null
channel start > /dev/null
pid="$(cat "${WORK}/ch/pid")"
channel stop
sleep 0.5
kill -0 "$pid" 2>/dev/null && fail "stop leaves the channel running" || pass "stop ends the channel"
reply="$(channel request ping '{}')"; code=$?
[ "$code" = 3 ] && [ "$(jq -r '.error' <<< "$reply")" = unreachable ] && pass "after stop, a request is unreachable" || fail "after stop: ${code} ${reply}"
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
[[ "$out" == *"has no run token"* ]] && pass "without a run token, start does nothing" || fail "start without token: ${out}"
reply="$(channel request ping '{}')"; code=$?
[ "$code" = 3 ] && pass "without a run token, a request is unreachable" || fail "no-token request: ${code} ${reply}"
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
