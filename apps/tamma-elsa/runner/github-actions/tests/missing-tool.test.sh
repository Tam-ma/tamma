#!/usr/bin/env bash
# Tests for the missing-program stop in scripts/run-claude-code.sh (port of
# tamma-desktop #538): the agent is told to install a missing program into the
# checkout first and, only when it cannot, to end its reply with
# "MISSING_TOOL: <program> — <why>". The runner then stops the run with failure
# kind missing_tool, and Tamma asks the person once. The person's answer comes
# back in plan.json (missingTool) and is put in the agent's instructions.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/missing-tool.test.sh

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
# The agent: logs each prompt; red, green and single turns answer FAKE_RED,
# FAKE_GREEN and FAKE_RESULT (red writes a failing test so red passes).
cat > "${WORK}/bin/claude" <<'EOS'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
case "$prompt" in
  *"Step 1 of 2"*) step=red; result="${FAKE_RED:-done}"; echo 'adds two|two' > tests/two.test.js ;;
  *"Step 2 of 2"*) step=green; result="${FAKE_GREEN:-done}"; echo 'export const two = 2;' >> src/app.js ;;
  *) step=single; result="${FAKE_RESULT:-done}" ;;
esac
printf '%s\n' "$step" >> "$FAKE_LOG"
printf '%s' "$prompt" > "${FAKE_LOG}.${step}"
jq -cn --arg r "$result" '{result: $r, is_error: false, session_id: "s1", usage: {input_tokens: 1, output_tokens: 1}}'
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

run_agent() { # $1 = task, then FAKE_RESULT / FAKE_RED / FAKE_GREEN
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK="$1" FAKE_RESULT="${2:-done}" FAKE_RED="${3:-done}" FAKE_GREEN="${4:-done}" \
    FAKE_LOG="${WORK}/turns" bash "$RUN" >/dev/null 2>&1)
}
error_text() { cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null || true; }
kind() { cat "${WORK}/p/.tamma/failure-kind" 2>/dev/null || true; }
prompt() { cat "${WORK}/turns.$1" 2>/dev/null || true; }

# 1. The last line names a missing program: the run stops as missing_tool, and
#    the error carries the program and why, for Tamma to ask the person.
new_project
run_agent investigate $'I could not run the dev server.\n\nMISSING_TOOL: npx wrangler dev — npm install --no-save failed: no network\n'
[ $? -eq 70 ] || fail "a missing program should stop the run with 70"
[ "$(kind)" = missing_tool ] || fail "the failure kind should be missing_tool, got: $(kind)"
[ "$(error_text)" = "missing-tool: npx wrangler dev — npm install --no-save failed: no network" ] \
  || fail "the error should name the program and why, got: $(error_text)"

# 2. The line only counts as the reply's last line: one quoted earlier is not a stop.
new_project
run_agent investigate $'MISSING_TOOL: wrangler — none\nThen I installed it into the checkout and ran it.' \
  || fail "a MISSING_TOOL line before the end is not a stop, got: $(error_text)"
[ -z "$(kind)" ] || fail "no failure kind for a finished run, got: $(kind)"

# 3. The agent is told to install into the checkout first, and how to stop.
grep -q 'npm install --no-save --ignore-scripts' "${WORK}/turns.single" || fail "the prompt should say how to install into the checkout"
grep -q 'MISSING_TOOL: <program> — <why' "${WORK}/turns.single" || fail "the prompt should say how to report a missing program"

# 4. Control characters in the line never reach the error (each becomes a space).
new_project
run_agent investigate $'MISSING_TOOL: wrangler — no\001 network\033[31m'
[ "$(error_text)" = "missing-tool: wrangler — no network [31m" ] || fail "control characters should become spaces, got: $(error_text)"

# 5. The person chose to skip: the next run is told to report those checks as
#    not applicable and not to look for the program again.
new_project '{"missingTool":{"program":"wrangler","answer":"skip","note":null}}'
run_agent investigate ok || fail "a run with the answer should run, got: $(error_text)"
grep -q 'The person chose to skip the checks that need wrangler' "${WORK}/turns.single" || fail "the skip should reach the prompt"
grep -q 'do not run, install or look for wrangler again' "${WORK}/turns.single" || fail "the skip should say not to look again"

# 6. An alternative reaches the prompt in the person's words, on one line.
new_project '{"missingTool":{"program":"wrangler","answer":"alternative","note":"Use miniflare\nfrom devDependencies."}}'
run_agent investigate ok || fail "a run with the answer should run, got: $(error_text)"
grep -q 'The person.s answer about wrangler: Use miniflare from devDependencies.' "${WORK}/turns.single" \
  || fail "the alternative should reach the prompt on one line, got: $(grep -i wrangler "${WORK}/turns.single")"

# 7. No answer, no answer section.
new_project
run_agent investigate ok
grep -q "answer about\|chose to skip" "${WORK}/turns.single" && fail "no answer section without an answer"

# 8. Red stops on a missing program: green never runs, nothing else is judged.
new_project
run_agent implement ok $'MISSING_TOOL: wrangler — global installs are refused'
[ $? -eq 70 ] || fail "red's missing program should stop the run"
[ "$(kind)" = missing_tool ] || fail "red's stop should be missing_tool, got: $(kind)"
[ "$(tr '\n' ' ' < "${WORK}/turns")" = "red " ] || fail "green must not run, got: $(tr '\n' ' ' < "${WORK}/turns")"
grep -q 'MISSING_TOOL: <program>' "${WORK}/turns.red" || fail "red's prompt should carry the missing-program section"

# 8b. Docker and sudo cannot be had in this job, whoever is asked: the run goes on.
new_project
run_agent investigate $'MISSING_TOOL: Docker — permission denied' || fail "Docker should not stop the run, got: $(error_text)"
grep -q "it needs Docker — permission denied. That is not available in the agent's job; CI runs" "${WORK}/p/.tamma/agent.log" || fail "the log should say the agent asked for Docker"
[ "$(jq -c . "${WORK}/tmp/tamma-unavailable.json" 2>/dev/null)" = '[{"name":"the agent'"'"'s work: Docker — permission denied","needs":"docker"}]' ] \
  || fail "the result should say what the agent asked for, got: $(cat "${WORK}/tmp/tamma-unavailable.json" 2>/dev/null)"

# 9. Green stops on a missing program after red: missing_tool too.
new_project
run_agent implement ok ok $'MISSING_TOOL: wrangler — global installs are refused'
[ $? -eq 70 ] || fail "green's missing program should stop the run"
[ "$(kind)" = missing_tool ] || fail "green's stop should be missing_tool, got: $(kind)"

# 10. A review only reads: a MISSING_TOOL line in its reply (quoted from the
#     reviewed branch, say) is not a stop, and it gets no install section (review of #679).
new_project
git -C "${WORK}/p" rev-parse HEAD > "${WORK}/p/.tamma/base-sha"
run_agent review $'MISSING_TOOL: wrangler — none'
[ "$(kind)" != missing_tool ] || fail "a review should never stop as missing_tool"
case "$(error_text)" in missing-tool:*) fail "a review should not report a missing program, got: $(error_text)" ;; esac
grep -q 'MISSING_TOOL: <program>' "${WORK}/turns.single" 2>/dev/null && fail "a review should get no missing-program section"

# 11. The line inside a closing code fence still counts (review of #679).
new_project
run_agent investigate $'Stopped.\n```\nMISSING_TOOL: wrangler — no network`\n```\n'
[ "$(kind)" = missing_tool ] || fail "a fenced MISSING_TOOL line should stop the run, got: $(kind)"
[ "$(error_text)" = "missing-tool: wrangler — no network" ] || fail "the fenced line should be read, got: $(error_text)"

# 12. A re-run with no words: the next run is told the person asked to try again.
new_project '{"missingTool":{"program":"wrangler","answer":"alternative","note":null}}'
run_agent investigate ok || fail "a run with the answer should run, got: $(error_text)"
grep -q 'The person asked to try again.' "${WORK}/turns.single" || fail "a plain re-run should say try again"

# 13. A very long line stops the run like any other, capped, and never cuts a
#     character in two (review of #679).
new_project
long="MISSING_TOOL: wrangler — $(printf 'é%.0s' $(seq 1 60000))"
run_agent investigate "$long"
[ "$(kind)" = missing_tool ] || fail "a long MISSING_TOOL line should still stop the run, got: $(kind)"
[ "$(jq -Rrs 'length' "${WORK}/p/.tamma/agent-error.txt")" -le 520 ] || fail "the error should be capped to 500 characters"
iconv -f UTF-8 -t UTF-8 "${WORK}/p/.tamma/agent-error.txt" >/dev/null 2>&1 || fail "the capped error should be valid UTF-8"

if [ "$failures" -gt 0 ]; then
  echo "$failures missing-tool check(s) failed"
  exit 1
fi
echo "All missing-tool checks passed."
