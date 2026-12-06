#!/usr/bin/env bash
# Tests for scripts/collect-results.sh: agent output reaches jq through files,
# never argv, and the copies made for jq do not outlive the run.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/collect-results.test.sh
#
# A jq shim on PATH records every argv it is called with, then runs the real jq.

set -uo pipefail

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
SESSION_MARKER="SESSION-MARKER-55de"
TAMMA_DIR="${WORK}/run/.tamma"
printf 'line one\n%s\n' "$LOG_MARKER" > "${TAMMA_DIR}/agent.log"
printf '%s' "$ERROR_MARKER" > "${TAMMA_DIR}/agent-error.txt"
printf '{"summary":"%s"}' "$REPORT_MARKER" > "${TAMMA_DIR}/report.json"

# Run 1: a successful run, so the task report is collected.
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=success TAMMA_SESSION_ID="$SESSION_MARKER" \
  bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (success run)"
RESULT="${TAMMA_DIR}/result.json"
[ "$("$REAL_JQ" -r '.report.summary' "$RESULT")" = "$REPORT_MARKER" ] \
  || fail "the task report did not reach result.json"
[ "$("$REAL_JQ" -r '.agent_log_summary' "$RESULT")" = "$(printf 'line one\n%s\n' "$LOG_MARKER")" ] \
  || fail "the log tail did not reach result.json"
[ "$("$REAL_JQ" -r '.tamma_session_id' "$RESULT")" = "$SESSION_MARKER" ] \
  || fail "the session id did not reach result.json"
[ "$("$REAL_JQ" -r '.review' "$RESULT")" = "null" ] || fail "review should be null for an implement run"

# Run 2: a failed run, so the agent's error report is collected.
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) \
  || fail "collect-results.sh exited non-zero (failed run)"
[ "$("$REAL_JQ" -r '.error_message' "$RESULT")" = "$ERROR_MARKER" ] \
  || fail "the error report did not reach result.json"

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
  TAMMA_AGENT_OUTCOME=failure TAMMA_PUSH_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (quota + push failed)"
case "$("$REAL_JQ" -r '.error_message' "$RESULT")" in
  *"The partial work was not pushed.") : ;;
  *) fail "a failed partial push was not reported" ;;
esac
printf 'something_else' > "${TAMMA_DIR}/failure-kind"
(cd "${WORK}/run" && env -u GH_TOKEN PATH="${WORK}/bin:${PATH}" TAMMA_DIR="$TAMMA_DIR" \
  TAMMA_AGENT_OUTCOME=failure bash "$COLLECT" >/dev/null 2>&1) || fail "collect-results.sh exited non-zero (unknown kind)"
[ "$("$REAL_JQ" -r '.failure_kind' "$RESULT")" = "null" ] \
  || fail "an unknown failure kind must be null"
rm -f "${TAMMA_DIR}/failure-kind"

# No agent output in any jq argv, and no text passed with --arg.
for marker in "$LOG_MARKER" "$ERROR_MARKER" "$REPORT_MARKER" "$SESSION_MARKER"; do
  grep -qF -- "$marker" "$ARGV_LOG" && fail "${marker} appeared in jq's argv"
done
grep -qxF -- "--arg" "$ARGV_LOG" && fail "a value was passed to jq with --arg"

# The copies made for jq are gone, and the result is readable by its owner only.
[ -e "${TAMMA_DIR}/collect-inputs" ] && fail "collect-inputs/ was left behind"
mode="$(stat -c '%a' "$RESULT" 2>/dev/null || stat -f '%Lp' "$RESULT")"
[ "$mode" = "600" ] || fail "result.json mode is ${mode}, expected 600 (umask 077)"

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "collect-results: all tests passed"
