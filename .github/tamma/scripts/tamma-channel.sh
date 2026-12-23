#!/usr/bin/env bash
# tamma-runner-version: 1.26.1
#
# The runner's live channel to the tenant's Orchestrator on Tamma's server: one
# WebSocket, opened from the agent's job only (outbound), kept open for the run.
#
#   tamma-channel.sh open
#       Runs in the run's own small job "tamma-channel", which alone may request a
#       GitHub OIDC token (permissions: id-token: write) and runs no repository
#       code. It proves to Tamma that this is the run Tamma dispatched and writes
#       the single-use ticket Tamma answers with to $GITHUB_OUTPUT (ticket=...).
#       The agent and the branch's code therefore never hold an OIDC token. Needs
#       curl and jq; never prints the OIDC token or the ticket.
#   tamma-channel.sh start
#       In the agent's job: starts the channel in the background with the ticket
#       from TAMMA_CHANNEL_TICKET, and waits until it is connected. GitHub shows
#       that step's inputs in the log, so the ticket opens one socket only; the
#       socket's welcome carries the run token the channel keeps in memory to
#       reconnect.
#   tamma-channel.sh request TYPE JSON [TIMEOUT_MS]
#       Sends one message and prints the typed result as one JSON line:
#         {"ok":true,"reply":{...}}                        exit 0
#         {"ok":false,"error":"unreachable","detail":...}  exit 3 (never reached the server)
#         {"ok":false,"error":"timeout","detail":...}      exit 4 (sent, no answer in time)
#       A caller that needs an answer fails closed on 3 and 4.
#   tamma-channel.sh stop
#       Closes the channel and waits for it to end (it is stopped if it does not).
#   tamma-channel.sh guard
#       The secret-file write guard alone (runner 1.25.0+, port of tamma-desktop
#       #1021), for a run with no channel: a file edit of a secret file, links
#       resolved, is denied; anything else prints nothing. `hook` runs the same
#       guard before it asks Tamma.
#   tamma-channel.sh hook
#       Claude Code's PreToolUse hook (runner 1.20.0+): reads the tool call on
#       stdin, asks the tenant's Orchestrator over the channel (tool.approval) and
#       prints the hook's allow or deny. No answer within TAMMA_ASK_TIMEOUT_MS
#       (default 30000), no channel, or any failure of the hook is a deny: the
#       call never runs unasked. Only what Tamma reads to decide is sent (the
#       command, the git subcommand, the path); file contents never leave the
#       runner, and a field too long to check is refused here. A web read's URL
#       or query, a skill's name and a subagent's type are sent too (1.21.0).
#       From 1.23.0 the call's context is sent too (cwd, the workspace, the
#       runner's temp folder, HOME; absolute folders only), for the server's
#       shell reader.
#       The agent's question (AskUserQuestion, runner 1.22.0+) is not a tool
#       approval: it goes to the Orchestrator as agent.question, and the hook
#       writes it to TAMMA_QUESTION_FILE and stops the agent (continue: false).
#       The run then ends cleanly as waiting_on_person and the task waits for
#       the person's answer. No channel or no answer parks it the same way: the
#       question reaches Tamma in the run's result either way.
#
# The channel is off when agent-config.json has no "channel" (the server has no
# public URL set): open and start then do nothing and request answers "unreachable".
#
# Environment: TAMMA_DIR (agent-config.json; default .tamma), TAMMA_AGENT_CONFIG
# (open: the config file), TAMMA_SESSION_ID (open), TAMMA_CHANNEL_TICKET (start),
# TAMMA_CHANNEL_DIR (default $RUNNER_TEMP/tamma-channel),
# TAMMA_CHANNEL_OPEN_SECONDS (how long open retries; default 120),
# TAMMA_CHANNEL_START_SECONDS (how long start waits to connect; default 60),
# ACTIONS_ID_TOKEN_REQUEST_URL / _TOKEN (open; set by GitHub with id-token: write).
#
# The local socket and the log live in TAMMA_CHANNEL_DIR (mode 700). The log
# holds message types and ids only: no tokens, no message contents.
#
# Exit codes of request: 0 ok, 3 unreachable or too_large (never sent), 4 timeout.

set -euo pipefail

CHANNEL_DIR="${TAMMA_CHANNEL_DIR:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-channel}"
CHANNEL_JS="${CHANNEL_DIR}/channel.mjs"

# ask_the_person <call JSON>: the agent's question (AskUserQuestion). It goes to the
# Orchestrator over the channel (agent.question), which routes it; the question is
# kept in TAMMA_QUESTION_FILE as one line and the agent stops. Whatever the reply
# (none, a failure, the person), the run ends as waiting_on_person: only a person
# answers an agent's question until the Orchestrator can answer one itself.
ask_the_person() {
  local call="$1" questions text data
  questions="$(jq -c '[.tool_input.questions // [] | .[]? | objects
      | select((.question | type) == "string" and (.question | test("\\S")))
      | {question: .question[0:2000]}
        + (if (.header | type) == "string" then {header: .header[0:100]} else {} end)
        + (if (.options | type) == "array" then {options: [.options[]? | objects | select((.label | type) == "string") | {label: .label[0:200]}][0:10]} else {} end)
        + (if (.multiSelect | type) == "boolean" then {multiSelect: .multiSelect} else {} end)][0:4]' <<< "$call" 2>/dev/null || echo '[]')"
  text="$(jq -r 'map((if .header then "[\(.header)] " else "" end) + .question
      + (if (.options // []) | length > 0 then " (Options: " + ([.options[].label] | join("; ")) + ")" else "" end)) | join(" ")' <<< "$questions" 2>/dev/null || true)"
  if [ -z "$text" ]; then
    printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Question refused: it has no question text. Ask again with the question in question."}}'
    return 0
  fi
  if [ -f "$CHANNEL_JS" ]; then
    data="$(jq -cn --argjson q "$questions" '{questions: $q}')"
    # The reply is recorded on the server; the run waits on the person either way.
    TAMMA_CHANNEL_DIR="$CHANNEL_DIR" node "$CHANNEL_JS" request agent.question "$data" "${TAMMA_ASK_TIMEOUT_MS:-30000}" >/dev/null 2>&1 || true
  fi
  if [ -z "${TAMMA_QUESTION_FILE:-}" ] || ! printf '%s' "$text" > "$TAMMA_QUESTION_FILE"; then
    echo "Question refused: the runner could not keep it, so the run cannot wait for the answer (fail closed)." >&2
    exit 2
  fi
  jq -cn '{continue: false,
    stopReason: "Waiting on a person: Tamma asks them your question, and the task goes on with their answer.",
    hookSpecificOutput: {hookEventName: "PreToolUse", permissionDecision: "deny",
      permissionDecisionReason: "Tamma has sent your question to a person. Stop here: your work is kept, and the task goes on with their answer."}}'
}

# ── The secret-file write guard (port of tamma-desktop #1021) ─────────────
# The agent never writes a secret file. A file edit (Write, Edit, MultiEdit,
# NotebookEdit) is refused when any path it names, or that path with every link
# resolved (a link to .env, a folder link into .kube, a dangling link), is on the
# shared secret list (check-secret-paths.sh, secret-paths.v1.json). It runs
# before Tamma is asked and does not depend on Tamma's answer, a grant or the dial.
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SECRET_CHECK="${SCRIPT_DIR}/check-secret-paths.sh"

# resolve_links <path> <base folder>: the path with ~ expanded, made absolute and
# every link in it followed (a missing part is kept as written). Fails after 40 links.
resolve_links() {
  local path="$1" out="" part target hops=0 i=0 parts=() rest=()
  # A literal ~ from the agent, matched as written.
  # shellcheck disable=SC2088
  case "$path" in
    ("~") path="${HOME:-/}" ;;
    ("~/"*) path="${HOME:-}/${path#"~/"}" ;;
  esac
  case "$path" in (/*) : ;; (*) path="${2%/}/${path}" ;; esac
  IFS='/' read -r -d '' -a parts < <(printf '%s\0' "$path") || true
  while [ "$i" -lt "${#parts[@]}" ]; do
    part="${parts[i]}"
    i=$((i + 1))
    case "$part" in
      (""|.) continue ;;
      (..) out="${out%/*}"; continue ;;
    esac
    if [ -L "${out}/${part}" ]; then
      hops=$((hops + 1))
      [ "$hops" -le 40 ] || return 1
      target="$(readlink -- "${out}/${part}")" || return 1
      case "$target" in (/*) out="" ;; esac
      IFS='/' read -r -d '' -a rest < <(printf '%s\0' "$target") || true
      parts=(${rest[@]+"${rest[@]}"} ${parts[@]+"${parts[@]:i}"})
      i=0
    else
      out="${out}/${part}"
    fi
  done
  printf '%s' "${out:-/}"
}

# secret_write_refusal <call JSON>: prints the hook's deny when the call is a file
# edit of a secret file (or cannot be checked); prints nothing otherwise.
secret_write_refusal() {
  local call="$1" tool base root path resolved check=() paths=()
  tool="$(jq -r '.tool_name | strings | ascii_downcase' <<< "$call" 2>/dev/null)" || tool=""
  case "$tool" in (write|edit|multiedit|notebookedit) : ;; (*) return 0 ;; esac
  base="$(jq -r '.cwd | strings' <<< "$call" 2>/dev/null)" || base=""
  case "$base" in (/*) : ;; (*) base="$(pwd -P)" ;; esac
  root="${GITHUB_WORKSPACE:-}"
  [ -z "$root" ] || root="$(cd -- "$root" 2>/dev/null && pwd -P)" || root=""
  # Every path the call names: the edit's own and any a multi-path edit lists.
  while IFS= read -r -d '' path; do
    [ -n "$path" ] && paths+=("$path")
  done < <(jq -j '.tool_input | objects
      | [.file_path, .path, .notebook_path, ((.edits // []) | arrays | .[] | objects | (.file_path, .path)), ((.paths // []) | arrays | .[])]
      | .[] | strings | . + "\u0000"' <<< "$call" 2>/dev/null)
  for path in ${paths[@]+"${paths[@]}"}; do
    # Inside the checkout, a path is matched from the checkout's root: the folders above
    # it are not the agent's (a checkout under a folder named .azure is not a secret).
    if [ -n "$root" ] && [ "${path#"${root}/"}" != "$path" ]; then
      check+=("${path#"${root}/"}")
    else
      check+=("$path")
    fi
    if resolved="$(resolve_links "$path" "$base")"; then
      [ -n "$root" ] && [ "${resolved#"${root}/"}" != "$resolved" ] && resolved="${resolved#"${root}/"}"
      check+=("$resolved")
    else
      check+=(".env") # too many links to follow: refused as a secret file
    fi
  done
  [ "${#check[@]}" -gt 0 ] || return 0
  local code=0
  bash "$SECRET_CHECK" --is-secret "${check[@]}" || code=$?
  case "$code" in
    (1) return 0 ;;
    (0) printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Tool call refused: it writes a secret file (an .env file, a credential or a key, links resolved). An agent never writes one, whatever the autonomy level. Leave it to a person and continue without it."}}' ;;
    (*) printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Tool call refused: the secret-file check could not run, so the write does not run (fail closed)."}}' ;;
  esac
}

unreachable() { # $1 = detail
  jq -cn --arg d "$1" '{ok: false, error: "unreachable", detail: $d}'
  exit 3
}

write_program() {
  cat > "$CHANNEL_JS" <<'JS'
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import crypto from 'node:crypto';

const dir = process.env.TAMMA_CHANNEL_DIR;
const SOCK = path.join(dir, 'sock');
const LOG = path.join(dir, 'log');
const STATE = path.join(dir, 'state');
const EXIT = { ok: 0, unreachable: 3, too_large: 3, timeout: 4 };
// Below the server's 256 KiB message limit, so a message the server would close the
// socket over is never sent (and never resent on reconnect).
const MAX_FRAME_BYTES = 200 * 1024;
const WELCOME_MS = Number(process.env.TAMMA_CHANNEL_WELCOME_MS) || 15000;

const newId = () => crypto.randomUUID().replaceAll('-', '');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (line) => { try { fs.appendFileSync(LOG, `${new Date().toISOString()} ${line}\n`); } catch {} };
const setState = (s) => { try { fs.writeFileSync(STATE, `${s}\n`); } catch {} };

// ── request: one message through the running channel ───────────────────
async function request([type, json, timeoutArg]) {
  const done = (result) => {
    fs.writeSync(1, `${JSON.stringify(result)}\n`); // written before exit, even into a pipe
    process.exit(result.ok ? EXIT.ok : (EXIT[result.error] ?? EXIT.unreachable));
  };
  let data;
  try { data = JSON.parse(json ?? '{}'); } catch { data = null; }
  if (typeof type !== 'string' || !type || data === null || typeof data !== 'object' || Array.isArray(data)) {
    process.stderr.write('usage: tamma-channel.sh request TYPE JSON-OBJECT [TIMEOUT_MS]\n');
    process.exit(2);
  }
  const timeoutMs = Math.min(Math.max(Number(timeoutArg) || 30000, 100), 600000);
  const client = net.createConnection(SOCK);
  const guard = setTimeout(() => done({ ok: false, error: 'unreachable', detail: 'The local channel did not answer.' }), timeoutMs + 5000);
  let buffer = '';
  client.on('error', () => { clearTimeout(guard); done({ ok: false, error: 'unreachable', detail: 'The channel is not running.' }); });
  client.on('close', () => { clearTimeout(guard); done({ ok: false, error: 'unreachable', detail: 'The local channel closed without an answer.' }); });
  client.on('connect', () => client.write(`${JSON.stringify({ op: 'request', type, data, timeoutMs })}\n`));
  client.on('data', (chunk) => {
    buffer += chunk;
    const end = buffer.indexOf('\n');
    if (end < 0) return;
    clearTimeout(guard);
    let result;
    try { result = JSON.parse(buffer.slice(0, end)); } catch { result = { ok: false, error: 'unreachable', detail: 'The local channel sent a bad answer.' }; }
    done(result);
  });
}

// ── hook: Claude Code's PreToolUse permission hook ──────────────────────
// Only what Tamma reads to decide whether a call runs and shows the person: the
// command, the path, a web read's URL or query, the skill, the subagent's type.
// File contents (Write, Edit) never leave the runner.
const ASK_FIELDS = ['command', 'subcommand', 'file_path', 'path', 'notebook_path', 'url', 'query', 'skill', 'subagent_type'];
const MAX_ASK_FIELD = 64 * 1024;

const hookAnswer = (decision, reason) => {
  // Written before exit, even into a pipe: an empty answer would let the call through.
  fs.writeSync(1, `${JSON.stringify({ hookSpecificOutput: {
    hookEventName: 'PreToolUse', permissionDecision: decision, permissionDecisionReason: reason } })}\n`);
  process.exit(0);
};

async function hook() {
  try { await askAboutTheCall(hookAnswer); }
  catch { hookAnswer('deny', 'Tool call refused: the Tamma hook failed, so the call does not run (fail closed). Continue without it.'); }
}

async function askAboutTheCall(answer) {
  let input = '';
  for await (const chunk of process.stdin) input += chunk;
  let call;
  try { call = JSON.parse(input); } catch { call = null; }
  if (!call || typeof call.tool_name !== 'string') answer('deny', 'Tool call refused: the hook could not read the call.');
  // The agent's question is never a tool approval: the shell side sends it as agent.question.
  if (call.tool_name.toLowerCase() === 'askuserquestion') answer('deny', 'Question refused: it goes to the person through Tamma, not as a tool call.');
  const given = call.tool_input && typeof call.tool_input === 'object' && !Array.isArray(call.tool_input) ? call.tool_input : {};
  const toolInput = {};
  for (const field of ASK_FIELDS) {
    if (typeof given[field] !== 'string') continue;
    if (given[field].length > MAX_ASK_FIELD) {
      answer('deny', `Tool call refused: its ${field} is too long for Tamma to check (over ${MAX_ASK_FIELD} characters). Split it into smaller steps.`);
    }
    toolInput[field] = given[field];
  }
  // Where the call runs (1.23.0+), for the shell reader on the server: absolute folders only.
  const folder = (value) => (typeof value === 'string' && value.startsWith('/') && value.length <= 4096 && !/[\x00-\x1f\x7f]/.test(value) ? value : undefined);
  const context = {};
  for (const [key, value] of [['cwd', call.cwd], ['run_root', process.env.GITHUB_WORKSPACE],
    ['scratch_root', process.env.RUNNER_TEMP], ['home_dir', process.env.HOME]]) {
    if (folder(value)) context[key] = value;
  }
  const timeoutMs = Math.min(Math.max(Number(process.env.TAMMA_ASK_TIMEOUT_MS) || 30000, 100), 600000);
  const result = await new Promise((resolve) => {
    const client = net.createConnection(SOCK);
    const guard = setTimeout(() => resolve({ ok: false, error: 'unreachable' }), timeoutMs + 5000);
    let buffer = '';
    client.on('error', () => { clearTimeout(guard); resolve({ ok: false, error: 'unreachable' }); });
    client.on('close', () => { clearTimeout(guard); resolve({ ok: false, error: 'unreachable' }); });
    client.on('connect', () => client.write(`${JSON.stringify({ op: 'request', type: 'tool.approval', data: { tool: call.tool_name, input: toolInput, context }, timeoutMs })}\n`));
    client.on('data', (chunk) => {
      buffer += chunk;
      const end = buffer.indexOf('\n');
      if (end < 0) return;
      clearTimeout(guard);
      try { resolve(JSON.parse(buffer.slice(0, end))); } catch { resolve({ ok: false, error: 'unreachable' }); }
    });
  });
  if (!result.ok) {
    answer('deny', result.error === 'timeout'
      ? `Tool call refused: Tamma did not answer within ${timeoutMs} ms, so '${call.tool_name}' does not run. Try again later or continue without it.`
      : `Tool call refused: Tamma cannot be reached, so '${call.tool_name}' does not run (fail closed). Continue without it.`);
  }
  const reply = result.reply ?? {};
  if (reply.type === 'decision' && reply.data?.decision === 'allow') answer('allow', `Allowed by Tamma (${reply.data.decidedBy ?? 'orchestrator'}).`);
  answer('deny', typeof reply.data?.reason === 'string' && reply.data.reason
    ? reply.data.reason
    : `Tool call refused by Tamma: '${call.tool_name}'. Continue without it.`);
}

// ── local control: stop ─────────────────────────────────────────────────
function control(op) {
  const client = net.createConnection(SOCK);
  client.on('error', () => process.exit(0));
  client.on('connect', () => client.write(`${JSON.stringify({ op })}\n`));
  client.on('data', () => process.exit(0));
  setTimeout(() => process.exit(0), 5000);
}

// ── serve: the channel itself ───────────────────────────────────────────
async function serve() {
  // The ticket first, so it never stays on disk whatever happens next.
  const ticketFile = path.join(dir, 'ticket');
  let ticket = '';
  try { ticket = fs.readFileSync(ticketFile, 'utf8').trim(); } catch {} finally { fs.rmSync(ticketFile, { force: true }); }
  let config = null;
  try { config = JSON.parse(fs.readFileSync(process.env.TAMMA_AGENT_CONFIG, 'utf8')); } catch {}
  const channel = config && typeof config.channel === 'object' && config.channel ? config.channel : {};
  const base = String(channel.url ?? '').replace(/\/+$/, '');
  let runToken = ''; // from the first welcome; kept in memory only
  let baseUrl;
  try { baseUrl = new URL(base); } catch { baseUrl = null; }
  const loopback = baseUrl && ['127.0.0.1', 'localhost', '[::1]'].includes(baseUrl.hostname);
  if (!baseUrl || !(baseUrl.protocol === 'https:' || (baseUrl.protocol === 'http:' && loopback))) {
    setState('failed bad_url'); log('failed: the channel URL must be https'); process.exit(1);
  }
  if (!ticket) { setState('failed no_ticket'); log('failed: no ticket'); process.exit(1); }

  const pending = new Map(); // id → { message, sent, finish }
  let socket = null;         // the open, welcomed socket
  let stopping = false;

  const send = (entry) => {
    if (!socket) return;
    try { socket.send(JSON.stringify(entry.message)); entry.sent = true; log(`sent ${entry.message.type} ${entry.message.id}`); } catch {}
  };

  function connectOnce() {
    return new Promise((resolve) => {
      const url = new URL('/api/runner/channel', base);
      url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
      let welcomed = false;
      let settled = false;
      let ws;
      const settle = (code) => { if (settled) return; settled = true; clearTimeout(welcomeTimer); resolve({ code, welcomed }); };
      // A connect or welcome that never comes (a network that drops packets) is given up and retried.
      const welcomeTimer = setTimeout(() => {
        if (welcomed) return;
        log('no welcome in time');
        try { ws?.close(); } catch {}
        settle(1006);
      }, WELCOME_MS);
      try { ws = new WebSocket(url); } catch { settle(1006); return; }
      ws.onopen = () => ws.send(JSON.stringify({
        v: 1, id: newId(), type: 'auth', data: runToken ? { token: runToken } : { ticket },
      }));
      ws.onmessage = (event) => {
        let message;
        try { message = JSON.parse(String(event.data)); } catch { return; }
        if (!welcomed) {
          if (message?.type !== 'welcome') { log(`refused: ${message?.data?.code ?? message?.type}`); return; }
          if (!runToken) {
            const given = message?.data?.token;
            if (typeof given !== 'string' || !given) { log('refused: no run token in the welcome'); try { ws.close(); } catch {} return; }
            runToken = given;
          }
          clearTimeout(welcomeTimer);
          welcomed = true;
          socket = ws;
          setState('connected');
          log('connected');
          for (const entry of pending.values()) send(entry); // resent with the same id: the server answers once
          return;
        }
        const entry = message?.replyTo ? pending.get(message.replyTo) : undefined;
        if (entry) { log(`reply ${message.type} ${message.replyTo}`); entry.finish({ ok: true, reply: message }); }
        else log(`push ${message?.type}`);
      };
      ws.onerror = () => {};
      ws.onclose = (event) => {
        if (socket === ws) socket = null;
        log(`closed ${event.code}`);
        settle(event.code);
      };
    });
  }

  const server = net.createServer((client) => {
    let buffer = '';
    client.on('error', () => {});
    client.on('data', (chunk) => {
      buffer += chunk;
      let end;
      while ((end = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, end);
        buffer = buffer.slice(end + 1);
        let op;
        try { op = JSON.parse(line); } catch { op = null; }
        if (op?.op === 'stop') {
          stopping = true;
          client.end(`${JSON.stringify({ ok: true })}\n`);
          for (const entry of pending.values()) entry.finish({ ok: false, error: 'unreachable', detail: 'The channel was closed.' });
          try { socket?.close(1000, 'run finished'); } catch {}
          server.close();
          setState('stopped');
          setTimeout(() => process.exit(0), 300);
          return;
        }
        if (op?.op !== 'request' || typeof op.type !== 'string' || !op.data || typeof op.data !== 'object') {
          client.end(`${JSON.stringify({ ok: false, error: 'unreachable', detail: 'Bad local request.' })}\n`);
          return;
        }
        const message = { v: 1, id: newId(), type: op.type, data: op.data };
        if (Buffer.byteLength(JSON.stringify(message)) > MAX_FRAME_BYTES) {
          log(`too_large ${message.type} ${message.id}`);
          client.end(`${JSON.stringify({ ok: false, error: 'too_large', detail: `The message is over ${MAX_FRAME_BYTES} bytes and was not sent.` })}\n`);
          return;
        }
        const timeoutMs = Math.min(Math.max(Number(op.timeoutMs) || 30000, 100), 600000);
        const entry = { message, sent: false };
        const timer = setTimeout(() => entry.finish(entry.sent
          ? { ok: false, error: 'timeout', detail: `No answer from the server within ${timeoutMs} ms.` }
          : { ok: false, error: 'unreachable', detail: 'The server could not be reached.' }), timeoutMs);
        entry.finish = (result) => {
          if (!pending.delete(message.id)) return;
          clearTimeout(timer);
          if (!result.ok) log(`${result.error} ${message.type} ${message.id}`);
          client.end(`${JSON.stringify(result)}\n`);
        };
        pending.set(message.id, entry);
        if (stopping) entry.finish({ ok: false, error: 'unreachable', detail: 'The channel was closed.' });
        else send(entry);
      }
    });
  });
  fs.rmSync(SOCK, { force: true });
  await new Promise((r) => server.listen(SOCK, r));
  fs.chmodSync(SOCK, 0o600);
  log('listening');

  let backoff = 1000;
  let refusedInARow = 0;
  while (!stopping) {
    const { code, welcomed } = await connectOnce();
    if (stopping) break;
    if (welcomed) { backoff = 1000; refusedInARow = 0; }
    if (code === 4409) {
      setState('failed replaced');
      log('replaced by another connection');
      for (const entry of pending.values()) entry.finish({ ok: false, error: 'unreachable', detail: 'Another connection took over.' });
      break;
    }
    // 4401: the ticket or token is not valid, or the run has ended. A few tries cover a server
    // that is restarting; then the channel stops.
    if (code === 4401 && !welcomed && ++refusedInARow >= 3) {
      setState('failed unauthorized');
      log('failed: unauthorized');
      for (const entry of pending.values()) entry.finish({ ok: false, error: 'unreachable', detail: 'The server refused the run token.' });
      break;
    }
    setState('reconnecting');
    await sleep(backoff);
    backoff = Math.min(backoff * 2, 30000);
  }
  if (!stopping) {
    // A failed channel stops listening, so every later request is "unreachable" at once.
    server.close();
    fs.rmSync(SOCK, { force: true });
    process.exit(1);
  }
}

const [command, ...rest] = process.argv.slice(2);
if (command === 'serve') await serve();
else if (command === 'request') await request(rest);
else if (command === 'stop') control('stop');
else if (command === 'hook') await hook();
else { process.stderr.write('usage: channel.mjs serve|request|hook|stop\n'); process.exit(2); }
JS
}

command="${1:-}"
shift || true
case "$command" in
  open)
    config="${TAMMA_AGENT_CONFIG:?TAMMA_AGENT_CONFIG is required}"
    base="$(jq -r '.channel.url // "" | strings' "$config" 2>/dev/null || true)"
    if [ -z "$base" ]; then
      echo "Tamma channel: off for this run."
      exit 0
    fi
    base="${base%/}"
    case "$base" in
      https://*|http://127.0.0.1|http://127.0.0.1:*|http://localhost|http://localhost:*) ;;
      *) echo "::warning::The Tamma channel URL must be https; this run has no live channel."; exit 0 ;;
    esac
    tenant="$(jq -r '.channel.tenantId // "" | strings' "$config")"
    audience="$(jq -r '(.channel.audience // "" | strings) as $a | if $a == "" then "tamma-runner-channel" else $a end | @uri' "$config")"
    if [ -z "$tenant" ] || [ -z "${TAMMA_SESSION_ID:-}" ]; then
      echo "::warning::The Tamma channel has no tenant or session id; this run has no live channel."
      exit 0
    fi
    if [ -z "${ACTIONS_ID_TOKEN_REQUEST_URL:-}" ] || [ -z "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:-}" ]; then
      echo "::warning::The tamma-channel job cannot request an OIDC token (permissions: id-token: write); this run has no live channel."
      exit 0
    fi
    work="$(mktemp -d)"
    trap 'rm -rf "$work"' EXIT
    # Tokens go to curl through files (mode 600), never on a command line.
    (umask 077 && printf 'Authorization: bearer %s\n' "$ACTIONS_ID_TOKEN_REQUEST_TOKEN" > "${work}/oidc-header")
    case "$ACTIONS_ID_TOKEN_REQUEST_URL" in *\?*) sep='&' ;; *) sep='?' ;; esac
    deadline=$(( $(date +%s) + ${TAMMA_CHANNEL_OPEN_SECONDS:-120} ))
    delay=1
    code=unavailable
    while :; do
      status=000
      if curl -fsS --max-time 15 -H "@${work}/oidc-header" -o "${work}/oidc.json" \
          "${ACTIONS_ID_TOKEN_REQUEST_URL}${sep}audience=${audience}" 2>/dev/null \
        && (umask 077 && jq -c --arg t "$tenant" --arg s "$TAMMA_SESSION_ID" '{tenantId: $t, sessionId: $s, idToken: .value}' \
              "${work}/oidc.json" > "${work}/body.json") \
        && jq -e '.idToken | strings' "${work}/body.json" >/dev/null; then
        status="$(curl -sS --max-time 15 -o "${work}/answer.json" -w '%{http_code}' -H 'content-type: application/json' \
          --data-binary "@${work}/body.json" "${base}/api/runner/channel/session" 2>/dev/null)" || status=000
      fi
      rm -f "${work}/oidc.json" "${work}/body.json"
      if [ "$status" = 200 ] && ticket="$(jq -er '.ticket | strings | select(length > 0)' "${work}/answer.json" 2>/dev/null)"; then
        if ! [[ "$ticket" =~ ^[A-Za-z0-9_.-]+$ ]]; then
          echo "::warning::Tamma answered with a ticket this runner cannot use; this run has no live channel."
          exit 0
        fi
        echo "ticket=${ticket}" >> "${GITHUB_OUTPUT:?}"
        echo "Tamma channel: session opened."
        exit 0
      fi
      [ "$status" = 000 ] || code="$(jq -r '.error // empty' "${work}/answer.json" 2>/dev/null || true)"
      code="${code:-http_${status}}"
      case "$status" in
        000|404|429|5??) ;; # not recorded yet, busy or unreachable: try again
        *) echo "::warning::Tamma refused the channel session (${code}); this run has no live channel."; exit 0 ;;
      esac
      if [ $(( $(date +%s) + delay )) -ge "$deadline" ]; then
        echo "::warning::Tamma did not open the channel session in time (${code}); this run has no live channel."
        exit 0
      fi
      sleep "$delay"
      delay=$(( delay * 2 > 10 ? 10 : delay * 2 ))
    done
    ;;
  start)
    config="${TAMMA_DIR:-.tamma}/agent-config.json"
    if ! jq -e '.channel.url | strings | select(length > 0)' "$config" >/dev/null 2>&1; then
      echo "Tamma channel: off for this run."
      exit 0
    fi
    if [ -z "${TAMMA_CHANNEL_TICKET:-}" ]; then
      echo "::warning::The Tamma channel has no ticket (the tamma-channel job did not open a session); this run has no live channel."
      exit 0
    fi
    if ! command -v node >/dev/null 2>&1 \
        || ! node -e 'process.exit(typeof WebSocket === "function" ? 0 : 1)' >/dev/null 2>&1; then
      echo "::warning::The Tamma channel needs Node.js 22 or newer on the runner; this run has no live channel."
      exit 0
    fi
    mkdir -p "$CHANNEL_DIR"
    chmod 700 "$CHANNEL_DIR"
    rm -f "${CHANNEL_DIR}/state"
    write_program
    # The ticket goes to the channel in a private file it reads and deletes at once.
    (umask 077 && printf '%s' "$TAMMA_CHANNEL_TICKET" > "${CHANNEL_DIR}/ticket")
    config_path="$(cd -- "$(dirname -- "$config")" && pwd -P)/$(basename -- "$config")"
    launcher=()
    command -v setsid >/dev/null 2>&1 && launcher=(setsid)
    TAMMA_CHANNEL_DIR="$CHANNEL_DIR" TAMMA_AGENT_CONFIG="$config_path" \
      nohup ${launcher[@]+"${launcher[@]}"} node "$CHANNEL_JS" serve < /dev/null >> "${CHANNEL_DIR}/log" 2>&1 &
    echo "$!" > "${CHANNEL_DIR}/pid"
    deadline=$(( $(date +%s) + ${TAMMA_CHANNEL_START_SECONDS:-60} ))
    while [ "$(date +%s)" -lt "$deadline" ]; do
      state="$(cat "${CHANNEL_DIR}/state" 2>/dev/null || true)"
      case "$state" in
        connected) echo "Tamma channel: connected."; exit 0 ;;
        failed*) echo "::warning::The Tamma channel could not open (${state#failed }); this run has no live channel."; exit 0 ;;
      esac
      sleep 1
    done
    echo "::warning::The Tamma channel is not connected yet; it keeps trying in the background."
    ;;
  request)
    [ -f "$CHANNEL_JS" ] || unreachable "The channel is not running."
    TAMMA_CHANNEL_DIR="$CHANNEL_DIR" node "$CHANNEL_JS" request "$@"
    ;;
  hook)
    call="$(cat)"
    # A call the runner cannot read is blocked (fail closed). The name is matched in
    # any case, so the question never reaches the tool-approval path.
    if ! tool="$(jq -er '.tool_name | strings | ascii_downcase' <<< "$call" 2>/dev/null)"; then
      printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Tool call refused: the hook could not read the call (fail closed)."}}'
      exit 0
    fi
    if [ "$tool" = askuserquestion ]; then
      ask_the_person "$call"
      exit 0
    fi
    refusal="$(secret_write_refusal "$call")"
    if [ -n "$refusal" ]; then
      printf '%s\n' "$refusal"
      exit 0
    fi
    if [ ! -f "$CHANNEL_JS" ]; then
      printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Tool call refused: the channel to Tamma is not running, so nothing runs unasked (fail closed)."}}'
      exit 0
    fi
    # Any failure blocks the call: Claude Code lets a call through on a hook's other
    # exit codes, and blocks it on 2.
    TAMMA_CHANNEL_DIR="$CHANNEL_DIR" node "$CHANNEL_JS" hook <<< "$call" \
      || { echo "Tool call refused: the Tamma hook failed, so the call does not run (fail closed)." >&2; exit 2; }
    ;;
  guard)
    # The secret-file write guard on its own, for a run with no channel: a deny,
    # or nothing (the permission mode decides).
    call="$(cat)"
    if ! jq -e '.tool_name | strings' <<< "$call" >/dev/null 2>&1; then
      printf '%s\n' '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Tool call refused: the hook could not read the call (fail closed)."}}'
      exit 0
    fi
    secret_write_refusal "$call"
    ;;
  stop)
    [ -f "$CHANNEL_JS" ] || exit 0
    TAMMA_CHANNEL_DIR="$CHANNEL_DIR" node "$CHANNEL_JS" stop || true
    # Make sure the channel has ended before anything after this step runs.
    pid="$(cat "${CHANNEL_DIR}/pid" 2>/dev/null || true)"
    # Running, and not just waiting to be reaped (an exited child of another parent).
    alive() { kill -0 "$1" 2>/dev/null && [[ "$(ps -o stat= -p "$1" 2>/dev/null)" != Z* ]]; }
    if [[ "$pid" =~ ^[0-9]+$ ]]; then
      for _ in $(seq 1 50); do alive "$pid" || break; sleep 0.1; done
      if alive "$pid"; then
        kill -9 "$pid" 2>/dev/null || true
        for _ in $(seq 1 20); do alive "$pid" || break; sleep 0.1; done
        echo "::warning::The Tamma channel did not stop when asked; it was ended."
      fi
    fi
    rm -f "${CHANNEL_DIR}/ticket" "${CHANNEL_DIR}/sock" "${CHANNEL_DIR}/pid"
    echo "stopped" > "${CHANNEL_DIR}/state" 2>/dev/null || true
    ;;
  *)
    echo "usage: tamma-channel.sh open | start | request TYPE JSON [TIMEOUT_MS] | hook | guard | stop" >&2
    exit 2
    ;;
esac
