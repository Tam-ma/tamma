#!/usr/bin/env bash
# Tests for the agent's question to a person in scripts/run-claude-code.sh (port of
# tamma-desktop #578, runner 1.22.0+). The agent asks with AskUserQuestion; the
# PreToolUse hook sends the question to the Orchestrator over the run's channel,
# writes it to TAMMA_QUESTION_FILE and stops the agent. The runner then ends the
# run cleanly with failure kind waiting_on_person and the question in the error
# ("waiting-on-person: <question>"); the workflow pushes the work, and the task
# waits for the person. The answers come back in plan.json (agentAnswers) and are
# put in the agent's instructions.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/agent-question.test.sh

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
# The agent: logs each prompt; FAKE_ASK makes a turn ask (as the hook does, it writes
# the question file), in the turn named by FAKE_ASK_STEP (default: any).
cat > "${WORK}/bin/claude" <<'EOS'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
case "$prompt" in
  *"Step 1 of 2"*) step=red; echo 'adds two|two' > tests/two.test.js ;;
  *"Step 2 of 2"*) step=green; echo 'export const two = 2;' >> src/app.js ;;
  *) step=single ;;
esac
printf '%s\n' "$step" >> "$FAKE_LOG"
printf '%s' "$prompt" > "${FAKE_LOG}.${step}"
if [ -n "${FAKE_ASK:-}" ] && { [ -z "${FAKE_ASK_STEP:-}" ] || [ "$FAKE_ASK_STEP" = "$step" ]; }; then
  [ -n "${TAMMA_QUESTION_FILE:-}" ] && printf '%s' "$FAKE_ASK" > "$TAMMA_QUESTION_FILE"
  # Stopped by the hook (continue: false): not an error result.
  jq -cn '{result: "", is_error: false, session_id: "s1", usage: {input_tokens: 1, output_tokens: 1}}'
  exit 0
fi
jq -cn '{result: "done", is_error: false, session_id: "s1", usage: {input_tokens: 1, output_tokens: 1}}'
EOS
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

new_project() { # $1 = plan.json
  rm -rf "${WORK}/p" "${WORK}/turns"* "${WORK}/tmp/"*
  mkdir -p "${WORK}/p" && cd "${WORK}/p" || exit 1
  git init -q && git config user.name Test && git config user.email test@example.invalid
  mkdir -p src tests .tamma
  echo 'export const one = 1;' > src/app.js
  echo 'keeps one|one' > tests/old.test.js
  cat > run-tests.sh <<'EOS'
rows=""
for f in tests/*.test.js; do
  while IFS='|' read -r name word; do
    [ -n "$name" ] || continue
    if grep -q -- "$word" src/app.js; then st=passed; else st=failed; fi
    rows="${rows}${f}	${name}	${st}"$'\n'
  done < "$f"
done
printf '%s' "$rows" | jq -R -s 'split("\n") | map(select(length > 0) | split("\t"))
  | group_by(.[0]) | {testResults: map({name: .[0][0], assertionResults: map({fullName: .[1], status: .[2]})})}' > "$TAMMA_TEST_REPORT"
EOS
  echo '{"testCommand":"bash run-tests.sh","testReport":"jest-json"}' > .tamma/config.json
  git add -A && git commit -qm base
  printf '/.tamma/\n!/.tamma/config.json\n' >> .git/info/exclude
  echo "Do the task." > .tamma/INSTRUCTIONS.md
  printf '%s\n' "${1:-{\}}" > .tamma/plan.json
  cd - >/dev/null || exit 1
}

run_agent() { # $1 = task; FAKE_ASK / FAKE_ASK_STEP from the caller's environment
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK="$1" FAKE_LOG="${WORK}/turns" bash "$RUN" >/dev/null 2>&1)
}
error_text() { cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null || true; }
kind() { cat "${WORK}/p/.tamma/failure-kind" 2>/dev/null || true; }

# 1. The agent asked: the run stops as waiting_on_person with the question.
new_project
FAKE_ASK='[Cache] Redis or Postgres for the session cache? (Options: Redis; Postgres)' run_agent investigate
[ $? -eq 70 ] || fail "a question should end the run with 70"
[ "$(kind)" = waiting_on_person ] || fail "the failure kind should be waiting_on_person, got: $(kind)"
[ "$(error_text)" = "waiting-on-person: [Cache] Redis or Postgres for the session cache? (Options: Redis; Postgres)" ] \
  || fail "the error should carry the question, got: $(error_text)"

# 2. The question is one line of at most 1900 characters (the error stays under 2000); control characters become spaces.
new_project
FAKE_ASK="$(printf 'Which one?\n\033[31m%s' "$(head -c 3000 /dev/zero | tr '\0' 'q')")" run_agent investigate
text="$(error_text)"
[ "${text:0:31}" = "waiting-on-person: Which one? [" ] || fail "the question should be one line, got: ${text:0:60}"
[ "${#text}" -le 1919 ] || fail "the question should be at most 1900 characters, got ${#text}"

# 3. No question, no stop.
new_project
run_agent investigate || fail "a run without a question should finish, got: $(error_text)"
[ -z "$(kind)" ] || fail "no failure kind for a finished run, got: $(kind)"

# 4. The agent is told how to ask, and that its work is kept.
grep -q 'AskUserQuestion' "${WORK}/turns.single" || fail "the prompt should say how to ask the person"

# 5. Red asks: green never runs, and the run waits on the person.
new_project
FAKE_ASK='Which table?' FAKE_ASK_STEP=red run_agent implement
[ $? -eq 70 ] || fail "red's question should end the run"
[ "$(kind)" = waiting_on_person ] || fail "red's question should be waiting_on_person, got: $(kind)"
[ "$(tr '\n' ' ' < "${WORK}/turns")" = "red " ] || fail "green must not run, got: $(tr '\n' ' ' < "${WORK}/turns")"

# 6. The person's answers reach the next run's prompt, each on one line, in order.
new_project '{"agentAnswers":[{"question":"Redis or Postgres?","answer":"Postgres,\nwe already run it."},{"question":"Which table?","answer":"sessions"}]}'
run_agent investigate || fail "a run with answers should run, got: $(error_text)"
grep -q "## The person's answers to your questions" "${WORK}/turns.single" || fail "the answers section should be in the prompt"
grep -q 'You asked: Redis or Postgres?' "${WORK}/turns.single" || fail "the first question should be in the prompt"
grep -q 'The person answered: Postgres, we already run it.' "${WORK}/turns.single" || fail "the first answer should be on one line"
grep -q 'The person answered: sessions' "${WORK}/turns.single" || fail "the second answer should be in the prompt"

# 7. No answers, no answers section.
new_project
run_agent investigate
grep -q "answers to your questions" "${WORK}/turns.single" && fail "no answers section without answers"

# 8. A review only reads and never asks: no question section, and AskUserQuestion is off for it.
new_project
git -C "${WORK}/p" rev-parse HEAD > "${WORK}/p/.tamma/base-sha"
FAKE_ASK='Should I?' run_agent review
[ "$(kind)" != waiting_on_person ] || fail "a review should never wait on a person"
grep -q 'AskUserQuestion' "${WORK}/turns.single" 2>/dev/null && fail "a review should get no question section"

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "All agent question tests passed."
