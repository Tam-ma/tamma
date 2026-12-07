#!/usr/bin/env bash
# Tests for the red and green checks in scripts/run-claude-code.sh (port of
# tamma-desktop #553/#574): the runner judges red and green from the tests it
# measures, compared with a baseline at the start commit.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/red-check.test.sh
#
# The project's "test runner" (run-tests.sh) reads each tests/*.test.js line
# "<name>|<word>": the test passes when src/app.js contains <word>. It writes a
# jest-shaped report. The claude shim plays the agent: FAKE_RED, FAKE_RED2 (the
# second red turn) and FAKE_GREEN name edits; it logs each turn.

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
cat > "${WORK}/bin/claude" <<'EOF'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
edit() {
  case "$1" in
    failing) echo 'adds two|two' > tests/two.test.js ;;
    passing) echo 'keeps one|one' > tests/two.test.js ;;
    guard-and-failing) printf '[guard] keeps one|one\nadds two|two\n' > tests/two.test.js ;;
    guard-only) echo '[guard] keeps one|one' > tests/two.test.js ;;
    break-old) echo 'adds two|two' > tests/two.test.js; echo 'export const nothing = 0;' > src/app.js ;;
    restore-old) echo 'export const one = 1;' > src/app.js ;;
    code) echo 'export const two = 2;' >> src/app.js ;;
    none) ;;
  esac
}
case "$prompt" in
  *"Step 1 of 2: red, again"*) step=red2; printf '%s' "$prompt" > "${FAKE_LOG}.red2"; edit "${FAKE_RED2:-none}" ;;
  *"Step 1 of 2"*) step=red; edit "${FAKE_RED:-failing}" ;;
  *"Step 2 of 2"*) step=green; edit "${FAKE_GREEN:-code}" ;;
  *) step=single ;;
esac
printf '%s\n' "$step" >> "$FAKE_LOG"
printf '{"result":"done","is_error":false,"session_id":"s1","usage":{"input_tokens":1,"output_tokens":1}}\n'
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

DEFAULT_CONFIG='{"testCommand":"bash run-tests.sh","testReport":"jest-json"}'
new_project() { # $1 = the old tests (lines), $2 = config.json (default: run-tests.sh)
  rm -rf "${WORK}/p" "${WORK}/turns" "${WORK}/turns.red2" "${WORK}/tmp/"*
  mkdir -p "${WORK}/p" && cd "${WORK}/p" || exit 1
  git init -q && git config user.name Test && git config user.email test@example.invalid
  mkdir -p src tests .tamma
  echo 'export const one = 1;' > src/app.js
  printf '%s\n' "$1" > tests/old.test.js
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
  printf '%s\n' "${2:-$DEFAULT_CONFIG}" > .tamma/config.json
  git add -A && git commit -qm base
  printf '/.tamma/\n!/.tamma/config.json\n' >> .git/info/exclude
  echo "Do the task." > .tamma/INSTRUCTIONS.md
  echo '{}' > .tamma/plan.json
  cd - >/dev/null || exit 1
}

run_agent() { # FAKE_RED FAKE_RED2 FAKE_GREEN
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    ANTHROPIC_API_KEY=test-key TAMMA_TASK=implement FAKE_RED="$1" FAKE_RED2="${2:-none}" FAKE_GREEN="${3:-code}" \
    FAKE_LOG="${WORK}/turns" bash "$RUN" >/dev/null 2>&1)
}
check() { # $1 = name, $2 = jq expression over the test check
  jq -e "$2" "${WORK}/tmp/tamma-test-check.json" >/dev/null 2>&1 \
    || fail "$1: got $(cat "${WORK}/tmp/tamma-test-check.json" 2>/dev/null)"
}
error_text() { cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null || true; }
turns() { tr '\n' ' ' < "${WORK}/turns" 2>/dev/null; }

# 1. Red writes a failing test, green makes it pass: both checks pass, and
#    red's work came back intact after the baseline run.
new_project 'keeps one|one'
run_agent failing || fail "a good red and green should pass, got: $(error_text)"
check "red and green pass" '.red.outcome == "passed" and .red.attempts == 1
  and .red.new_failing == ["tests/two.test.js > adds two"] and .red.broken == [] and .green.outcome == "passed"'
[ "$(turns)" = "red green " ] || fail "one red turn then green, got: $(turns)"
grep -q 'adds two|two' "${WORK}/p/tests/two.test.js" 2>/dev/null || fail "red's test should be back after the baseline run"
[ -z "$(git -C "${WORK}/p" stash list)" ] || fail "the baseline run should leave no stash"

# 2. Red's new test already passes: refused, one more red turn with a note;
#    the second red writes a failing test and the run passes.
new_project 'keeps one|one'
run_agent passing failing || fail "a red fixed on its second turn should pass, got: $(error_text)"
[ "$(turns)" = "red red2 green " ] || fail "red, red again, green expected, got: $(turns)"
grep -q 'already pass' "${WORK}/turns.red2" 2>/dev/null || fail "the second red prompt should say which tests already pass"
grep -q 'two.test.js > keeps one' "${WORK}/turns.red2" 2>/dev/null || fail "the second red prompt should name the test"
check "second attempt passes" '.red.outcome == "passed" and .red.attempts == 2'

# 3. Refused twice: the run fails before green, with the reason.
new_project 'keeps one|one'
run_agent passing passing
[ $? -eq 70 ] || fail "a red refused twice should exit 70"
case "$(error_text)" in "red-refused: no_failing_test, already_passing."*) ;; *) fail "the error should give the reasons, got: $(error_text)" ;; esac
[ "$(turns)" = "red red2 " ] || fail "green must not run after a refused red, got: $(turns)"
check "refused" '.red.outcome == "refused" and .red.attempts == 2 and .red.already_passing == ["tests/two.test.js > keeps one"]'

# 4. Red breaks a test that passed before: refused until it puts the code back.
new_project 'keeps one|one'
run_agent break-old restore-old || fail "a red that put the code back should pass, got: $(error_text)"
grep -q 'passed before step 1 and fail now: tests/old.test.js > keeps one' "${WORK}/turns.red2" 2>/dev/null \
  || fail "the second red prompt should name the broken test"
check "broken then fixed" '.red.outcome == "passed" and .red.attempts == 2'

# 5. A test that fails at the baseline too is an environment failure: recorded,
#    not red's fault.
new_project $'keeps one|one\nneeds network|zzz'
run_agent failing || fail "an old failure should not refuse red, got: $(error_text)"
check "environment failure" '.red.outcome == "passed" and .red.environment == ["tests/old.test.js > needs network"]'

# 6. A guard may pass at red, next to a failing test; a guard alone is not enough.
new_project 'keeps one|one'
run_agent guard-and-failing || fail "a guard and a failing test should pass, got: $(error_text)"
check "guard" '.red.outcome == "passed" and .red.guards == ["tests/two.test.js > [guard] keeps one"] and .green.outcome == "passed"'
new_project 'keeps one|one'
run_agent guard-only guard-only
[ $? -eq 70 ] || fail "a red with only a guard should be refused"
check "guard only" '.red.outcome == "refused" and .red.reasons == ["no_failing_test"]'

# 7. Green leaves red's test failing: the run fails and names it.
new_project 'keeps one|one'
run_agent failing none none
[ $? -eq 70 ] || fail "a green that did not make red's test pass should exit 70"
case "$(error_text)" in "green-tests-failing: tests/two.test.js > adds two."*) ;; *) fail "the error should name the failing test, got: $(error_text)" ;; esac
check "green failed" '.green.outcome == "failed" and .green.failing == ["tests/two.test.js > adds two"]'

# 8. No test command: nothing is measured, so both checks are unverified (never
#    passed) and the run goes on.
new_project 'keeps one|one' '{}'
run_agent passing || fail "a project with no test command should still run, got: $(error_text)"
check "unverified" '.red.outcome == "unverified" and .red.reasons == ["not_measured"] and .green.outcome == "unverified"'
[ "$(turns)" = "red green " ] || fail "an unverified red is not retried, got: $(turns)"

if [ "$failures" -ne 0 ]; then
  echo "${failures} red/green check(s) failed"
  exit 1
fi
echo "red and green checks: all checks passed"
