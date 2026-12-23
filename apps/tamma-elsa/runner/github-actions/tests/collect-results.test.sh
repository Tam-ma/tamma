#!/usr/bin/env bash
# Tests for scripts/collect-results.sh: agent output reaches jq through files,
# never argv, and the copies made for jq do not outlive the run.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/collect-results.test.sh
#
# A jq shim on PATH records every argv it is called with, then runs the real jq.

set -uo pipefail

# collect-results.sh reads RUNNER_TEMP and TAMMA_* from the environment. The test
# starts from none of them, so each case sees only what it sets, and a run inside
# a live runner job never writes to that job's $RUNNER_TEMP.
unset RUNNER_TEMP GH_TOKEN
for v in $(env | sed -n 's/^\(TAMMA_[A-Za-z0-9_]*\)=.*/\1/p'); do unset "$v"; done

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
COLLECT="$(cd -- "${HERE}/../scripts" && pwd)/collect-results.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

REAL_JQ="$(command -v jq || true)"
if [ -z "$REAL_JQ" ]; then
  echo "jq is required"
  exit 1
fi
REAL_DATE="$(command -v date)"

mkdir -p "${WORK}/bin" "${WORK}/run/.tamma"
ARGV_LOG="${WORK}/jq-argv.log"
cat > "${WORK}/bin/jq" <<EOF
#!/usr/bin/env bash
printf '%s\n' "\$@" >> '${ARGV_LOG}'
exec '${REAL_JQ}' "\$@"
EOF
chmod +x "${WORK}/bin/jq"

LOG_MARKER="LOG-TAIL-MARKER-7f3a"
ERROR_MARKER="ERROR-REPORT-MARKER-91bc"
REPORT_MARKER="TASK-REPORT-MARKER-c40e"
TAMMA_DIR="${WORK}/run/.tamma"
printf 'line one\n%s\n' "$LOG_MARKER" > "${TAMMA_DIR}/agent.log"
printf '%s' "$ERROR_MARKER" > "${TAMMA_DIR}/agent-error.txt"
printf '{"summary":"%s"}' "$REPORT_MARKER" > "${TAMMA_DIR}/report.json"

# Run 1: a successful run, so the task report is collected.
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success \
  bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (success run)"
RESULT="${TAMMA_DIR}/handover/agent-report.json"
[ "$("$REAL_JQ" -r '.report.summary' "$RESULT")" = "$REPORT_MARKER" ] \
  || fail "the task report did not reach the report"
[ "$("$REAL_JQ" -r '.agent_log_summary' "$RESULT")" = "$(printf 'line one\n%s\n' "$LOG_MARKER")" ] \
  || fail "the log tail did not reach the report"
"$REAL_JQ" -e 'has("commit_sha") or has("files_changed") or has("branch_name") or has("pr_number") | not' "$RESULT" >/dev/null \
  || fail "the report must not carry the commit, branch, files or pull request: the delivery job works them out"
[ "$("$REAL_JQ" -r '.review' "$RESULT")" = "null" ] || fail "review should be null for an implement run"

# Run 2: a failed run, so the agent's error report is collected.
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) \
  || fail "collect-results.sh exited non-zero (failed run)"
[ "$("$REAL_JQ" -r '.error_message' "$RESULT")" = "$ERROR_MARKER" ] \
  || fail "the error report did not reach the report"

# failure_kind: null for a successful run; the word from .tamma/failure-kind for
# a failed one; null for an unknown word.
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "null" ] \
  || fail "failure_kind without a failure-kind file should be null"
printf 'quota_exhausted\n' > "${TAMMA_DIR}/failure-kind"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (quota run)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "quota_exhausted" ] \
  || fail "failure_kind did not report quota_exhausted"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (success + kind)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "null" ] \
  || fail "failure_kind must be null when the agent succeeded"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure TAMMA_SAVE_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (quota + push failed)"
case "$("$REAL_JQ" -r '.error_message' "$RESULT")" in
  *"The partial work was not pushed.") : ;;
  *) fail "a failed partial push was not reported" ;;
esac
printf 'missing_tool\n' > "${TAMMA_DIR}/failure-kind"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (missing_tool)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "missing_tool" ] \
  || fail "failure_kind did not report missing_tool"
# The agent asked the person (waiting_on_person): reported, and a failed push of its work is said.
printf 'waiting_on_person\n' > "${TAMMA_DIR}/failure-kind"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure TAMMA_SAVE_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (waiting_on_person)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "waiting_on_person" ] \
  || fail "failure_kind did not report waiting_on_person"
case "$("$REAL_JQ" -r '.error_message' "$RESULT")" in
  *"The partial work was not pushed.") : ;;
  *) fail "a failed push of the work before a question was not reported" ;;
esac
# A secret staged with the work before a question: blocked-secret is said, not a bare push failure.
printf '{"outcome":"secret-staged","counts":{"secret":1}}' > "${TAMMA_DIR}/hygiene.json"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure TAMMA_SAVE_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (question + secret)"
case "$("$REAL_JQ" -r '.error_message' "$RESULT")" in
  "blocked-secret: 1 staged file(s)"*"partial work was not committed or pushed.") : ;;
  *) fail "a secret blocking the partial work was not reported as blocked-secret" ;;
esac
rm -f "${TAMMA_DIR}/hygiene.json"
# The error is cut at 2000 characters, never inside a character.
{ printf 'waiting-on-person: '; for _ in $(seq 1 2500); do printf '\xc3\xa9'; done; } > "${TAMMA_DIR}/agent-error.txt"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (long error)"
msg="$("$REAL_JQ" -r '.error_message' "$RESULT")"
[ "$(printf '%s' "$msg" | "$REAL_JQ" -Rrs 'length')" -eq 2000 ] \
  || fail "a long error should keep whole characters, got $(printf '%s' "$msg" | "$REAL_JQ" -Rrs 'length') characters"
case "$msg" in *$'\xef\xbf\xbd'*) fail "the error was cut inside a character" ;; esac
printf '%s' "$ERROR_MARKER" > "${TAMMA_DIR}/agent-error.txt"
printf 'something_else' > "${TAMMA_DIR}/failure-kind"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (unknown kind)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "null" ] \
  || fail "an unknown failure kind must be null"
rm -f "${TAMMA_DIR}/failure-kind"

# phases: each step's start mark becomes a duration; collect is added and lasts
# until the report is written. No marks file -> null; a bad line -> null.
# The script reads the clock twice: its collect mark, then the end. The test
# fixes the clock with a date shim: the first millisecond reading is CLOCK_S
# seconds, every later one is CLOCK_S seconds plus <step> ms. The durations are
# then exact, and a runner clock that steps back cannot fail the test.
PHASES="${WORK}/tamma-phases"
CLOCK_S=1700000100
clock_shim() { # <dir> <step ms>
  mkdir -p "$1"
  cat > "$1/date" <<CLOCK
#!/usr/bin/env bash
case "\$1" in
  +%s%3N) if [ -f '${WORK}/clock-read' ]; then echo \$((${CLOCK_S}000 + $2)); else : > '${WORK}/clock-read'; echo ${CLOCK_S}000; fi ;;
  +%s) echo ${CLOCK_S} ;;
  *) exec '${REAL_DATE}' "\$@" ;;
esac
CLOCK
  chmod +x "$1/date"
}
clock_shim "${WORK}/bin-clock" 250
clock_shim "${WORK}/bin-clock-back" -1 # stepped back 1 ms between the two readings
rm -f "${WORK}/clock-read"
printf 'setup %s000\nprepare %s000\nagent %s000\n' \
  "$((CLOCK_S - 100))" "$((CLOCK_S - 90))" "$((CLOCK_S - 60))" > "$PHASES"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin-clock:${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_PHASES_FILE="$PHASES" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (phases)"
[ "$("$REAL_JQ" -c '[.phases[].phase]' "$RESULT")" = '["setup","prepare","agent","collect"]' ] \
  || fail "phases did not list setup, prepare, agent, collect: $("$REAL_JQ" -c '.phases' "$RESULT")"
[ "$("$REAL_JQ" -c '[.phases[].ms]' "$RESULT")" = '[10000,30000,60000,250]' ] \
  || fail "phase durations are wrong: $("$REAL_JQ" -c '.phases' "$RESULT")"
# The clock stepped back between the collect mark and the end: phases null, the result complete.
printf 'setup %s000\nagent %s000\n' "$((CLOCK_S - 100))" "$((CLOCK_S - 5))" > "$PHASES"
rm -f "${WORK}/clock-read"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin-clock-back:${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_PHASES_FILE="$PHASES" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (clock back)"
[ "$("$REAL_JQ" -r '.phases' "$RESULT")" = "null" ] || fail "a clock stepped back must make phases null"
[ "$("$REAL_JQ" -r '.success' "$RESULT")" = "true" ] || fail "a clock stepped back must not break the result"
printf 'setup 1700000000000\nagent; rm -rf / 1700000001000\n' > "$PHASES"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_PHASES_FILE="$PHASES" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (bad phases)"
[ "$("$REAL_JQ" -r '.phases' "$RESULT")" = "null" ] || fail "a bad phase line must make phases null"
(cd "${WORK}/run" && env -u GH_TOKEN -u RUNNER_TEMP PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (no phases)"
[ "$("$REAL_JQ" -r '.phases' "$RESULT")" = "null" ] || fail "no phase marks must make phases null"
# A missing or failing awk gives phases null and a complete result.
printf 'setup 1700000000000\n' > "$PHASES"
mkdir -p "${WORK}/bin-noawk"
printf '#!/bin/sh\nexit 127\n' > "${WORK}/bin-noawk/awk"
chmod +x "${WORK}/bin-noawk/awk"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin-noawk:${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_PHASES_FILE="$PHASES" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (no awk)"
[ "$("$REAL_JQ" -r '.phases' "$RESULT")" = "null" ] || fail "a failing awk must make phases null"
[ "$("$REAL_JQ" -r '.success' "$RESULT")" = "true" ] || fail "a failing awk must not break the result"
rm -f "$PHASES"

# tests: run-claude-code.sh's measured phases pass through in a fixed shape;
# unknown phases and extra keys are dropped, names are capped, and the output
# tail is redacted with every other string. Unreadable input is null.
TESTS="${WORK}/tamma-tests.jsonl"
TESTS_MARKER="TESTS-TAIL-MARKER-2d71"
long_names="$("$REAL_JQ" -cn '[range(0; 150) | "t\(.)"]')"
{
  printf '{"phase":"red","source":"report","reason":"parser_failed","format":"jest-json","exit_code":1,"timed_out":false,"counts":{"passed":0,"failed":1,"skipped":0},"passed":[],"failed":["a > b"],"skipped":[],"tail":"key=sk-collect-secret-123 %s","extra":"dropped"}\n' "$TESTS_MARKER"
  printf '{"phase":"green","source":"made-up","reason":"rm -rf","format":"rm -rf","exit_code":0,"counts":{"passed":-3,"failed":1.5},"passed":%s,"failed":[1,"x"],"tail":7}\n' "$long_names"
  printf '{"phase":"other","source":"report"}\n'
  printf '{"phase":"baseline","source":"report","counts":"bad"}\n'
} > "$TESTS"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TESTS_FILE="$TESTS" \
  ANTHROPIC_API_KEY=sk-collect-secret-123 TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) \
  || fail "collect-results.sh exited non-zero (tests)"
# shellcheck disable=SC2016  # a jq program: $m is jq's
"$REAL_JQ" -e --arg m "$TESTS_MARKER" '.tests | length == 3 and .[0].phase == "red" and .[0].failed == ["a > b"] and (.[0] | has("extra") | not)
    and .[0].tail == "key=[redacted] \($m)" and .[0].reason == null
    and .[2].phase == "baseline" and .[2].counts == {"passed":0,"failed":0,"skipped":0}' "$RESULT" >/dev/null \
  || fail "the red phase should pass through, redacted: $("$REAL_JQ" -c '.tests[0]' "$RESULT")"
"$REAL_JQ" -e '.tests[1] | .source == "none" and .reason == null and .format == null and .counts == {"passed":0,"failed":0,"skipped":0}
    and (.passed | length) == 100 and .failed == ["x"] and .skipped == [] and .tail == ""' "$RESULT" >/dev/null \
  || fail "a malformed phase should be normalised: $("$REAL_JQ" -c '.tests[1]' "$RESULT")"
# When redaction cannot run, the measured tests (raw test output) are not sent.
mkdir -p "${WORK}/bin-noredact"
cat > "${WORK}/bin-noredact/jq" <<EOF
#!/usr/bin/env bash
for a in "\$@"; do case "\$a" in *"def redact"*) exit 5 ;; esac; done
exec '${REAL_JQ}' "\$@"
EOF
chmod +x "${WORK}/bin-noredact/jq"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin-noredact:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TESTS_FILE="$TESTS" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (no redaction)"
[ "$("$REAL_JQ" -r '.tests' "$RESULT")" = "null" ] || fail "tests must be dropped when redaction cannot run"
printf 'not json\n' > "$TESTS"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TESTS_FILE="$TESTS" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (bad tests)"
[ "$("$REAL_JQ" -r '.tests' "$RESULT")" = "null" ] || fail "unreadable tests must be null"
[ "$("$REAL_JQ" -r '.success' "$RESULT")" = "true" ] || fail "unreadable tests must not break the result"
rm -f "$TESTS"
(cd "${WORK}/run" && env -u GH_TOKEN -u RUNNER_TEMP PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (no tests)"
[ "$("$REAL_JQ" -r '.tests' "$RESULT")" = "null" ] || fail "no measured tests must be null"

# unavailable: what the job could not run, in a fixed shape, redacted.
ELSEWHERE="${WORK}/tamma-unavailable.json"
unavailable() {
  printf '%s' "$1" > "$ELSEWHERE"
  (cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_UNAVAILABLE_FILE="$ELSEWHERE" \
    ANTHROPIC_API_KEY=sk-collect-secret-123 TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) \
    || fail "collect-results.sh exited non-zero (unavailable)"
  [ "$("$REAL_JQ" -c '.unavailable' "$RESULT")" = "$2" ] || fail "unavailable: wanted $2, got $("$REAL_JQ" -c '.unavailable' "$RESULT")"
}
unavailable '[{"name":"db sk-collect-secret-123","needs":"docker","extra":1},{"name":"x","needs":"rm -rf"},{"name":1,"needs":"sudo"}]' '[{"name":"db [redacted]","needs":"docker"}]'
unavailable '[]' null
unavailable 'not json' null
rm -f "$ELSEWHERE"

# test_check: the red and green verdicts pass through in a fixed shape; unknown
# words are dropped, a side with an unknown outcome is null, names are redacted.
CHECK="${WORK}/tamma-test-check.json"
printf '{"red":{"outcome":"refused","attempts":2,"reasons":["already_passing","rm -rf",3],"new_failing":[],"broken":["b"],"environment":"x","already_passing":["k=sk-collect-secret-123"],"guards":[],"extra":1},"green":{"outcome":"meh","failing":[]}}' > "$CHECK"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TEST_CHECK_FILE="$CHECK" \
  ANTHROPIC_API_KEY=sk-collect-secret-123 TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) \
  || fail "collect-results.sh exited non-zero (test check)"
"$REAL_JQ" -e '.test_check | .red.outcome == "refused" and .red.attempts == 2 and .red.reasons == ["already_passing"]
    and .red.broken == ["b"] and .red.environment == [] and .red.already_passing == ["k=[redacted]"]
    and (.red | has("extra") | not) and .green == null' "$RESULT" >/dev/null \
  || fail "the test check should pass through in shape: $("$REAL_JQ" -c '.test_check' "$RESULT")"
# Attempts are whole numbers, repeated reasons are listed once, and a test
# check holding more than one JSON value is null (not an empty result).
printf '{"red":{"outcome":"refused","attempts":1.0,"reasons":["already_passing","already_passing"]},"green":null}' > "$CHECK"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TEST_CHECK_FILE="$CHECK" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (float attempts)"
[ "$("$REAL_JQ" -c '[.test_check.red.attempts, .test_check.red.reasons]' "$RESULT")" = '[1,["already_passing"]]' ] \
  || fail "attempts should be a whole number and reasons listed once: $("$REAL_JQ" -c '.test_check.red' "$RESULT")"
printf '{"red":{"outcome":"passed"}}\n{"red":{"outcome":"passed"}}\n' > "$CHECK"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TEST_CHECK_FILE="$CHECK" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (two checks)"
[ "$("$REAL_JQ" -r '.test_check' "$RESULT" 2>/dev/null)" = "null" ] || fail "two test checks must be null, got: $(cat "$RESULT")"
# When redaction cannot run, the test check is not sent either.
printf '{"red":{"outcome":"passed","attempts":1},"green":null}' > "$CHECK"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin-noredact:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TEST_CHECK_FILE="$CHECK" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (check, no redaction)"
[ "$("$REAL_JQ" -r '.test_check' "$RESULT")" = "null" ] || fail "the test check must be dropped when redaction cannot run"
printf '"passed"' > "$CHECK"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" TAMMA_TEST_CHECK_FILE="$CHECK" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (bad test check)"
[ "$("$REAL_JQ" -r '.test_check' "$RESULT")" = "null" ] || fail "an unreadable test check must be null"
rm -f "$CHECK"

# agent_model: the model run-claude-code.sh recorded; null when absent or not a
# model id, so the field can carry no other text.
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (no model)"
[ "$("$REAL_JQ" -r '.agent_model' "$RESULT")" = "null" ] || fail "agent_model without a recorded model should be null"
printf 'claude-opus-5-5[1m]\n' > "${TAMMA_DIR}/agent-model"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (model)"
[ "$("$REAL_JQ" -r '.agent_model' "$RESULT")" = "claude-opus-5-5[1m]" ] || fail "the recorded model did not reach the report"
printf 'opus", "success": true\n' > "${TAMMA_DIR}/agent-model"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (bad model)"
[ "$("$REAL_JQ" -r '.agent_model' "$RESULT")" = "null" ] || fail "a recorded model that is not a model id must be null"
rm -f "${TAMMA_DIR}/agent-model"

# No agent output in any jq argv, and no text passed with --arg.
for marker in "$LOG_MARKER" "$ERROR_MARKER" "$REPORT_MARKER" "$TESTS_MARKER"; do
  grep -qF -- "$marker" "$ARGV_LOG" && fail "${marker} appeared in jq's argv"
done
grep -qxF -- "--arg" "$ARGV_LOG" && fail "a value was passed to jq with --arg"

# The copies made for jq are gone, and the result is readable by its owner only.
[ -e "${TAMMA_DIR}/collect-inputs" ] && fail "collect-inputs/ was left behind"
mode="$(stat -c '%a' "$RESULT" 2>/dev/null || stat -f '%Lp' "$RESULT")"
[ "$mode" = "600" ] || fail "agent-report.json mode is ${mode}, expected 600 (umask 077)"

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "collect-results: all tests passed"
