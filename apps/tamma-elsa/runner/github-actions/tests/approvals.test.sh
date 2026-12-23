#!/usr/bin/env bash
# Tests for the agent's tool approvals over the channel (runner 1.20.0+):
# run-claude-code.sh runs the agent with Tamma's PreToolUse hook instead of
# bypassPermissions when the run has a channel, stops a run whose channel is not
# connected, and keeps the old mode when Tamma sent no channel. The hook
# (tamma-channel.sh hook) asks over the channel and allows only on Tamma's allow;
# a deny, no answer, no channel or any failure of the hook is a deny with the
# reason. Only the fields Tamma reads are sent; file contents never are.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/approvals.test.sh

# pass() always succeeds, so `check && pass || fail` is a plain if/else here.
# shellcheck disable=SC2015

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SCRIPTS="$(cd -- "${HERE}/../scripts" && pwd)"
WORK="$(mktemp -d)"
SERVER_PID=""
cleanup() {
  TAMMA_CHANNEL_DIR="${WORK}/tmp/tamma-channel" bash "${SCRIPTS}/tamma-channel.sh" stop >/dev/null 2>&1 || true
  [ -z "$SERVER_PID" ] || { kill "$SERVER_PID"; wait "$SERVER_PID"; } 2>/dev/null || true
  rm -rf "$WORK"
}
trap cleanup EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }
pass() { echo "ok: $*"; }

# ── A fake Tamma: auth, then tool.approval → allow Read, deny Bash with a reason, never answer Slow.
cat > "${WORK}/server.mjs" <<'JS'
import http from 'node:http';
import crypto from 'node:crypto';
import fs from 'node:fs';

const [eventsFile, portFile] = process.argv.slice(2);
const record = (e) => fs.appendFileSync(eventsFile, `${JSON.stringify(e)}\n`);
const frame = (opcode, payload) => {
  const body = Buffer.from(payload);
  const head = body.length < 126 ? Buffer.from([0x80 | opcode, body.length])
    : Buffer.from([0x80 | opcode, 126, body.length >> 8, body.length & 0xff]);
  return Buffer.concat([head, body]);
};
const server = http.createServer((req, res) => { res.statusCode = 404; res.end(); });
server.on('upgrade', (req, sock) => {
  const accept = crypto.createHash('sha1').update(`${req.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest('base64');
  sock.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  let authed = false;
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
      if (opcode === 8) { sock.end(); return; }
      if (opcode !== 1) continue;
      const m = JSON.parse(Buffer.from(payload).toString());
      if (!authed) { authed = true; send({ type: 'welcome', replyTo: m.id, data: { token: 'run-token' } }); continue; }
      record({ type: m.type, tool: m.data?.tool, input: m.data?.input, questions: m.data?.questions, context: m.data?.context });
      if (m.type !== 'tool.approval') { send({ type: 'ack', replyTo: m.id }); continue; }
      if (m.data.tool === 'Read' || m.data.tool === 'Write') send({ type: 'decision', replyTo: m.id, data: { decision: 'allow', decidedBy: 'rules' } });
      else if (m.data.tool === 'Bash') send({ type: 'decision', replyTo: m.id, data: { decision: 'deny', decidedBy: 'asked', reason: 'A person has been asked.' } });
    }
  });
});
server.listen(0, '127.0.0.1', () => fs.writeFileSync(portFile, String(server.address().port)));
JS
: > "${WORK}/events.jsonl"
node "${WORK}/server.mjs" "${WORK}/events.jsonl" "${WORK}/port" &
SERVER_PID=$!
for _ in $(seq 1 50); do [ -s "${WORK}/port" ] && break; sleep 0.1; done
PORT="$(cat "${WORK}/port")"

mkdir -p "${WORK}/bin" "${WORK}/tmp" "${WORK}/p/.tamma"
CHANNEL_DIR="${WORK}/tmp/tamma-channel"
printf '{"channel":{"url":"http://127.0.0.1:%s","tenantId":"t-1"}}' "$PORT" > "${WORK}/p/.tamma/agent-config.json"

hook() { # $1 = the tool call as Claude Code sends it on stdin
  TAMMA_CHANNEL_DIR="$CHANNEL_DIR" TAMMA_ASK_TIMEOUT_MS=700 bash "${SCRIPTS}/tamma-channel.sh" hook <<< "$1"
}

# ── 1. No channel running: every call is refused ───────────────────────
out="$(hook '{"tool_name":"Read","tool_input":{"file_path":"a"}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && pass "without a channel, the hook refuses (fail closed)" || fail "no channel: ${out}"

# The agent's question (runner 1.22.0): with no channel it is still kept and the agent stops,
# so the run ends waiting on the person and the question reaches Tamma in the result.
QUESTION='{"tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Redis or Postgres for the session cache?","header":"Cache","options":[{"label":"Redis","description":"fast"},{"label":"Postgres"}],"multiSelect":false}]}}'
ask() { TAMMA_QUESTION_FILE="${WORK}/question.txt" hook "$1"; }
rm -f "${WORK}/question.txt"
out="$(ask "$QUESTION")"
[ "$(jq -r '.continue' <<< "$out")" = false ] && [ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && pass "without a channel, a question stops the agent" || fail "question, no channel: ${out}"
[ "$(cat "${WORK}/question.txt" 2>/dev/null)" = "[Cache] Redis or Postgres for the session cache? (Options: Redis; Postgres)" ] \
  && pass "the question is kept as one line with its options" || fail "question file: $(cat "${WORK}/question.txt" 2>/dev/null)"

# ── 2. With the channel: Tamma's answer decides ────────────────────────
(cd "${WORK}/p" && TAMMA_DIR=.tamma TAMMA_CHANNEL_DIR="$CHANNEL_DIR" TAMMA_CHANNEL_TICKET=ticket bash "${SCRIPTS}/tamma-channel.sh" start) >/dev/null
out="$(hook '{"tool_name":"Read","tool_input":{"file_path":"src/a.js"}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = allow ] && pass "Tamma's allow lets the call run" || fail "allow: ${out}"
[ "$(jq -r '.hookSpecificOutput.hookEventName' <<< "$out")" = PreToolUse ] && pass "the answer is a PreToolUse hook answer" || fail "event name: ${out}"
jq -se 'map(select(.type == "tool.approval" and .tool == "Read" and .input.file_path == "src/a.js")) | length == 1' "${WORK}/events.jsonl" >/dev/null \
  && pass "the hook sends the tool and its input" || fail "sent: $(cat "${WORK}/events.jsonl")"

out="$(GITHUB_WORKSPACE=/home/runner/work/app/app RUNNER_TEMP=/home/runner/work/_temp HOME=/home/runner \
  hook '{"tool_name":"Bash","cwd":"/home/runner/work/app/app/src","tool_input":{"command":"rm -rf build"}}')"
# Runner 1.23.0: the shell reader on the server reads the command against the run's folders.
jq -se 'map(select(.tool == "Bash"))[-1].context == {"cwd":"/home/runner/work/app/app/src","run_root":"/home/runner/work/app/app","scratch_root":"/home/runner/work/_temp","home_dir":"/home/runner"}' "${WORK}/events.jsonl" >/dev/null \
  && pass "the hook sends where the call runs" || fail "context: $(tail -n 1 "${WORK}/events.jsonl")"
out2="$(GITHUB_WORKSPACE=relative/path RUNNER_TEMP='' HOME=/home/runner hook '{"tool_name":"Bash","cwd":7,"tool_input":{"command":"ls"}}')"
jq -se 'map(select(.tool == "Bash"))[-1].context == {"home_dir":"/home/runner"}' "${WORK}/events.jsonl" >/dev/null \
  && pass "only absolute folders are sent" || fail "context filter: $(tail -n 1 "${WORK}/events.jsonl") ${out2}"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && [ "$(jq -r '.hookSpecificOutput.permissionDecisionReason' <<< "$out")" = "A person has been asked." ] \
  && pass "Tamma's deny refuses the call with Tamma's reason" || fail "deny: ${out}"

out="$(hook '{"tool_name":"Slow","tool_input":{}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && [[ "$(jq -r '.hookSpecificOutput.permissionDecisionReason' <<< "$out")" == *"did not answer within 700 ms"* ]] \
  && pass "no answer in time refuses the call" || fail "timeout: ${out}"

rm -f "${WORK}/question.txt"
out="$(ask "$QUESTION")"
[ "$(jq -r '.continue' <<< "$out")" = false ] && [ -s "${WORK}/question.txt" ] \
  && pass "with the channel, a question stops the agent and is kept" || fail "question: ${out}"
jq -se 'map(select(.type == "agent.question")) | length == 1
    and .[0].questions == [{"question": "Redis or Postgres for the session cache?", "header": "Cache", "options": [{"label": "Redis"}, {"label": "Postgres"}], "multiSelect": false}]' "${WORK}/events.jsonl" >/dev/null \
  && pass "the question goes to the Orchestrator over the channel" || fail "sent: $(grep agent.question "${WORK}/events.jsonl")"
jq -se 'map(select(.tool == "AskUserQuestion")) | length == 0' "${WORK}/events.jsonl" >/dev/null \
  && pass "a question is not a tool approval" || fail "sent as a tool approval"
TAMMA_CHANNEL_DIR="$CHANNEL_DIR" node "${CHANNEL_DIR}/channel.mjs" hook <<< '{"tool_name":"ASKUSERQUESTION","tool_input":{}}' > "${WORK}/direct.json"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' "${WORK}/direct.json")" = deny ] \
  && jq -se 'map(select((.tool // "") | ascii_downcase == "askuserquestion")) | length == 0' "${WORK}/events.jsonl" >/dev/null \
  && pass "the approval path refuses a question in any case and never sends it" || fail "direct question: $(cat "${WORK}/direct.json")"
rm -f "${WORK}/question.txt"
out="$(ask '{"tool_name":"AskUserQuestion","tool_input":{"questions":[{"header":"x"}]}}')"
[ "$(jq -r '.continue' <<< "$out")" != false ] && [ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] && [ ! -e "${WORK}/question.txt" ] \
  && pass "a question with no text is refused and the agent goes on" || fail "empty question: ${out}"
rm -f "${WORK}/question.txt"
out="$(ask '{"tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"  \t "}]}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] && [ ! -e "${WORK}/question.txt" ] \
  && pass "a question of only spaces is refused" || fail "blank question: ${out}"
out="$(ask "$(jq -c '.tool_name = "askuserquestion"' <<< "$QUESTION")")"
[ "$(jq -r '.continue' <<< "$out")" = false ] && [ -s "${WORK}/question.txt" ] \
  && pass "the question is matched in any case" || fail "lower-case question: ${out}"
out="$(ask '{"tool_name":"AskUserQuestion","tool_input":')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && pass "a call the runner cannot read is refused, not let through" || fail "unreadable call: ${out}"
out="$(TAMMA_QUESTION_FILE="${WORK}/no-such-dir/q.txt" hook "$QUESTION" 2>/dev/null)"; code=$?
[ "$code" = 2 ] && pass "a question the runner cannot keep blocks the call" || fail "unkept question: ${code} ${out}"
out="$(hook '{"tool_name":"WebFetch","tool_input":{"url":"https://example.com/docs","prompt":"summarize"}}')"
jq -se 'map(select(.tool == "WebFetch")) | length == 1 and (.[0].input == {"url": "https://example.com/docs"})' "${WORK}/events.jsonl" >/dev/null \
  && pass "a web read sends its URL, so Tamma can show it; the prompt stays on the runner" || fail "web read sent: $(grep WebFetch "${WORK}/events.jsonl")"
out="$(hook '{"tool_name":"Skill","tool_input":{"skill":"deploy","args":"--prod"}}')"
jq -se 'map(select(.tool == "Skill")) | length == 1 and (.[0].input == {"skill": "deploy"})' "${WORK}/events.jsonl" >/dev/null \
  && pass "a skill sends its name" || fail "skill sent: $(grep Skill "${WORK}/events.jsonl")"

out="$(hook 'not json')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] && pass "a call the hook cannot read is refused" || fail "bad input: ${out}"

out="$(hook '{"tool_name":"Write","tool_input":{"file_path":"src/b.js","content":"const secret = 1;\n"}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = allow ] \
  && jq -se 'map(select(.tool == "Write")) | length == 1 and (.[0].input == {"file_path": "src/b.js"})' "${WORK}/events.jsonl" >/dev/null \
  && pass "a file's contents never leave the runner; its path does" || fail "write sent: $(grep Write "${WORK}/events.jsonl")"

long="$(head -c 70000 /dev/zero | tr '\0' 'a')"
out="$(hook "$(jq -cn --arg c "echo ${long}" '{tool_name: "Bash", tool_input: {command: $c}}')")"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && [[ "$(jq -r '.hookSpecificOutput.permissionDecisionReason' <<< "$out")" == *"too long for Tamma to check"* ]] \
  && [ "$(jq -s 'map(select(.tool == "Bash")) | length' "${WORK}/events.jsonl")" = 2 ] \
  && pass "a command too long to check is refused on the runner and never sent" || fail "long command: ${out:0:300}"

# The local channel closes without answering: refused at once, not at the timeout.
mkdir -p "${WORK}/closing" && chmod 700 "${WORK}/closing" && cp "${CHANNEL_DIR}/channel.mjs" "${WORK}/closing/"
node -e "require('net').createServer((c) => c.destroy()).listen(process.argv[1])" "${WORK}/closing/sock" &
CLOSER_PID=$!
for _ in $(seq 1 50); do [ -S "${WORK}/closing/sock" ] && break; sleep 0.1; done
started=$SECONDS
out="$(TAMMA_CHANNEL_DIR="${WORK}/closing" TAMMA_ASK_TIMEOUT_MS=20000 bash "${SCRIPTS}/tamma-channel.sh" hook <<< '{"tool_name":"Read","tool_input":{}}')"
kill "$CLOSER_PID" 2>/dev/null; wait "$CLOSER_PID" 2>/dev/null
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] && [ $((SECONDS - started)) -lt 10 ] \
  && pass "a channel that closes without an answer refuses the call at once" || fail "closed: ${out} after $((SECONDS - started)) s"

# node itself fails: the hook exits 2, which blocks the call.
mkdir -p "${WORK}/badnode" && printf '#!/bin/sh\nexit 1\n' > "${WORK}/badnode/node" && chmod +x "${WORK}/badnode/node"
err="$(env PATH="${WORK}/badnode:${PATH}" TAMMA_CHANNEL_DIR="$CHANNEL_DIR" bash "${SCRIPTS}/tamma-channel.sh" hook <<< '{"tool_name":"Read","tool_input":{}}' 2>&1 >/dev/null)"; code=$?
[ "$code" = 2 ] && [[ "$err" == *"fail closed"* ]] && pass "a hook that fails exits 2, which blocks the call" || fail "failing hook: ${code} ${err}"

# ── 3. run-claude-code.sh picks the permission mode ────────────────────
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
cat > "${WORK}/bin/claude" <<'EOS'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
printf '%s\n' "$@" > "$FAKE_ARGS"
cat > /dev/null
jq -cn '{result: "done", is_error: false, session_id: "s1", usage: {input_tokens: 1, output_tokens: 1}}'
EOS
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"
(cd "${WORK}/p" && git init -q && git config user.name T && git config user.email t@example.invalid \
  && echo x > a.txt && git add a.txt && git commit -qm base && printf '/.tamma/\n' >> .git/info/exclude \
  && echo "Do the task." > .tamma/INSTRUCTIONS.md && echo '{}' > .tamma/plan.json)
run_agent() { # $1 = task
  rm -f "${WORK}/args"
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 \
    TAMMA_TASK="$1" FAKE_ARGS="${WORK}/args" bash "${SCRIPTS}/run-claude-code.sh" >/dev/null 2>&1)
}
arg_after() { awk -v k="$1" 'found { print; exit } $0 == k { found = 1 }' "${WORK}/args"; }

run_agent investigate
[ "$(arg_after --permission-mode)" = default ] && pass "with a channel, the agent runs in the default permission mode" \
  || fail "mode with a channel: $(arg_after --permission-mode)"
grep -qx bypassPermissions "${WORK}/args" && fail "bypassPermissions is still passed with a channel" || pass "bypassPermissions is gone with a channel"
settings="$(arg_after --settings)"
[ "$(jq -r '.hooks.PreToolUse[0].matcher' <<< "$settings")" = '*' ] \
  && [[ "$(jq -r '.hooks.PreToolUse[0].hooks[0].command' <<< "$settings")" == "bash '"*"/tamma-channel.sh' hook || "* ]] \
  && pass "every tool call goes through Tamma's hook" || fail "settings: ${settings}"
# Every Claude Code tool maps to a Tamma action and goes to the hook, the agent's question too.
[ "$(jq -c '.permissions.deny' <<< "$settings")" = '[]' ] \
  && pass "no tool is turned off; every one goes to Tamma" || fail "deny: ${settings}"
[ "$(jq -r '.skipWebFetchPreflight' <<< "$settings")" = true ] \
  && pass "the agent's own web fetch does not need claude.ai" || fail "web fetch: ${settings}"
[ "$(jq -r '.disableAllHooks' <<< "$settings")" = false ] \
  && pass "the repository's settings cannot switch the hook off" || fail "disableAllHooks: ${settings}"
[ "$(jq -r '.hooks.PreToolUse[0].hooks[0].timeout' <<< "$settings")" = 60 ] \
  && pass "the hook's timeout is past its own 30 s deny" || fail "timeout: ${settings}"
# The command as Claude Code runs it, with /bin/sh: no channel here, so a deny.
cmd="$(jq -r '.hooks.PreToolUse[0].hooks[0].command' <<< "$settings")"
out="$(TAMMA_CHANNEL_DIR="${WORK}/none" sh -c "$cmd" <<< '{"tool_name":"Read","tool_input":{}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && pass "the hook command runs under /bin/sh" || fail "sh hook: ${out}"
sh -c "${cmd//tamma-channel.sh/missing.sh}" < /dev/null 2>/dev/null; code=$?
[ "$code" = 2 ] && pass "a hook script that cannot run blocks the call" || fail "missing script: ${code}"

TAMMA_ASK_TIMEOUT_MS=0 run_agent investigate
[ "$(jq -r '.hooks.PreToolUse[0].hooks[0].timeout' <<< "$(arg_after --settings)")" = 60 ] \
  && pass "a zero ask timeout is the default, never a hook timeout shorter than the wait" || fail "zero timeout: $(arg_after --settings)"

TAMMA_CLAUDE_EXTRA_ARGS="--setting-sources project" run_agent investigate; code=$?
[ "$code" = 64 ] && pass "the repo variable cannot choose which settings load" || fail "setting sources: ${code}"

run_agent review
settings="$(arg_after --settings)"
[ "$(jq -r '.permissions.blockReadsOutsideWorkingDirectories' <<< "$settings")" = true ] \
  && [ "$(jq -r '.hooks.PreToolUse | length' <<< "$settings")" = 1 ] \
  && pass "a review keeps its read limits and gets the hook" || fail "review settings: ${settings}"
# A review goes through the hook too, which allows some tools at the tenant's dial: every
# tool that writes, runs, fetches, starts a subagent or switches mode stays off for it.
for tool in Bash BashOutput KillShell TaskOutput TaskStop Edit Write MultiEdit NotebookEdit WebFetch WebSearch Task Agent Skill SlashCommand EnterPlanMode ExitPlanMode AskUserQuestion; do
  [[ ",$(arg_after --disallowedTools)," == *",${tool},"* ]] || fail "a review should not get ${tool}: $(arg_after --disallowedTools)"
done

TAMMA_CHANNEL_DIR="$CHANNEL_DIR" bash "${SCRIPTS}/tamma-channel.sh" stop >/dev/null
run_agent investigate; code=$?
[ "$code" = 70 ] && grep -q "channel is not connected (stopped)" "${WORK}/p/.tamma/agent-error.txt" \
  && pass "a channel that is not connected stops the run before the agent" || fail "not connected: ${code} $(cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null)"
[ -f "${WORK}/args" ] && fail "the agent ran without a connected channel" || pass "the agent never ran"

echo '{}' > "${WORK}/p/.tamma/agent-config.json"
run_agent investigate
[ "$(arg_after --permission-mode)" = bypassPermissions ] && pass "without a channel, the mode is unchanged" \
  || fail "mode without a channel: $(arg_after --permission-mode)"

settings="$(arg_after --settings)"
[ "$(jq -c '[.hooks.PreToolUse[].matcher]' <<< "$settings")" = '["AskUserQuestion","Write|Edit|MultiEdit|NotebookEdit"]' ] \
  && [ "$(jq -r '.disableAllHooks' <<< "$settings")" = false ] \
  && pass "without a channel, the agent's question and the secret-file guard go through hooks" || fail "no-channel settings: ${settings}"
guard_cmd="$(jq -r '.hooks.PreToolUse[1].hooks[0].command' <<< "$settings")"
out="$(TAMMA_CHANNEL_DIR="${WORK}/none" sh -c "$guard_cmd" <<< '{"tool_name":"Write","tool_input":{"file_path":".env"}}')"
[ "$(jq -r '.hookSpecificOutput.permissionDecision' <<< "$out")" = deny ] \
  && pass "without a channel, a write to .env is still refused" || fail "no-channel .env write: ${out}"
out="$(TAMMA_CHANNEL_DIR="${WORK}/none" sh -c "$guard_cmd" <<< '{"tool_name":"Write","tool_input":{"file_path":"src/a.ts"}}')"
[ -z "$out" ] && pass "without a channel, an ordinary write keeps the mode" || fail "no-channel write: ${out}"
cmd="$(jq -r '.hooks.PreToolUse[0].hooks[0].command' <<< "$settings")"
rm -f "${WORK}/question.txt"
out="$(TAMMA_CHANNEL_DIR="${WORK}/none" TAMMA_QUESTION_FILE="${WORK}/question.txt" sh -c "$cmd" <<< "$QUESTION")"
[ "$(jq -r '.continue' <<< "$out")" = false ] && [ -s "${WORK}/question.txt" ] \
  && pass "without a channel, the question stops the agent and is kept" || fail "no-channel question: ${out}"
run_agent review
[ "$(jq -r '.hooks // {} | length' <<< "$(arg_after --settings)")" = 0 ] \
  && pass "without a channel, a review gets no hook (it never asks)" || fail "no-channel review: $(arg_after --settings)"

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "All approval tests passed."
