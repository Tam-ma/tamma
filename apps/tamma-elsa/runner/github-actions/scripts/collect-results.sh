#!/usr/bin/env bash
# tamma-runner-version: 1.17.0
#
# Tamma runner — result collection (story 40-1, AC3/AC5).
#
# Writes .tamma/result.json: the ONLY thing Tamma reads back from a run. The
# workflow uploads it as the `tamma-result` artifact and
# AgentResultArtifactParser.ParseResultJson decodes it. Every key below is read
# by that parser; the key set is pinned from the C# side by RunnerContractTests,
# so adding or renaming one here without changing the parser fails Tamma's build.
#
# This script must SUCCEED even when everything else failed — a run with no
# result.json is indistinguishable, from Tamma's side, from a lost run. It never
# calls `exit 1` on a missing input; it reports the gap in `error_message`.
#
# Metadata only. Never write repository source, secrets, or raw environment into
# the artifact — it leaves the customer's security boundary. The redaction pass
# before the file is written removes the value of every secret environment
# variable from the verdict, the scan report, the log tail and the error text.

set -uo pipefail
# Files written here (agent output copies, result.json) are readable by the
# runner user only.
umask 077

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
RESULT_PATH="${TAMMA_DIR}/result.json"
mkdir -p "$TAMMA_DIR"

# tamma-result-keys: the exact key set AgentResultArtifactParser reads. Keep in
# lockstep with result.schema.json — RunnerContractTests asserts all three agree.
TAMMA_RESULT_KEYS="success task issue_number branch_name tamma_session_id files_changed pr_number commit_sha error_message agent_log_summary tokens_used duration_seconds agent_provider agent_version review security_scan report hygiene failure_kind phases agent_model tests test_check exact_check"

# Parser caps (AgentResultArtifactParser). Exceeding them is not an error on the
# C# side — it silently truncates — but truncating here keeps the artifact small
# and the reported values honest.
MAX_LOG_CHARS=32000
MAX_FILES=2000

TASK="${TAMMA_TASK:-implement}"
BRANCH="${TAMMA_BRANCH_NAME:-}"
SESSION="${TAMMA_SESSION_ID:-}"
PROVIDER="${TAMMA_AGENT_PROVIDER:-claude-code}"
AGENT_OUTCOME="${TAMMA_AGENT_OUTCOME:-}"
PUSH_OUTCOME="${TAMMA_PUSH_OUTCOME:-}"

ISSUE_NUMBER="${TAMMA_ISSUE_NUMBER:-0}"
case "$ISSUE_NUMBER" in (''|*[!0-9]*) ISSUE_NUMBER=0 ;; esac

# ── Duration ───────────────────────────────────────────────────────────────
NOW="$(date +%s)"
START="$NOW"
[ -f "${TAMMA_DIR}/start-epoch" ] && START="$(tr -dc '0-9' < "${TAMMA_DIR}/start-epoch")"
[ -n "$START" ] || START="$NOW"
DURATION=$(( NOW - START ))
[ "$DURATION" -ge 0 ] || DURATION=0

# ── Phase timing ───────────────────────────────────────────────────────────
# Each workflow step writes "<phase> <epoch ms>" to $RUNNER_TEMP/tamma-phases
# when it starts (tamma-agent.yml); this step adds "collect". A phase lasts until
# the next mark; collect lasts until the result is written. Only the known phase
# names, in order, with growing times are reported; anything else is null. The
# agent can write $RUNNER_TEMP, so the timings are advisory, never trusted.
now_ms() {
  local d
  d="$(date +%s%3N)"
  case "$d" in *[!0-9]*) d="$(date +%s)000" ;; esac
  printf '%s' "$d"
}
PHASES_FILE="${TAMMA_PHASES_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-phases}}"
if [ -n "$PHASES_FILE" ] && [ -f "$PHASES_FILE" ] && [ ! -L "$PHASES_FILE" ]; then
  printf 'collect %s\n' "$(now_ms)" >> "$PHASES_FILE" 2>/dev/null || true
fi
phases_json() {
  [ -n "$PHASES_FILE" ] && [ -f "$PHASES_FILE" ] && [ ! -L "$PHASES_FILE" ] || { printf 'null'; return; }
  head -c 4096 "$PHASES_FILE" | awk -v end="$1" '
    BEGIN { n = 0; ok = 1 }
    {
      if ($0 !~ /^(setup|prepare|agent|exact|scan|push|collect) [0-9]+$/ || length($2) < 10 || length($2) > 16) { ok = 0; next }
      n++; name[n] = $1; at[n] = $2 + 0
      if (n > 1 && at[n] < at[n - 1]) ok = 0
    }
    END {
      if (!ok || n == 0 || end + 0 < at[n]) { printf "null"; exit }
      printf "["
      for (i = 1; i <= n; i++) {
        stop = (i < n) ? at[i + 1] : end + 0
        printf "%s{\"phase\":\"%s\",\"ms\":%.0f}", (i > 1 ? "," : ""), name[i], stop - at[i]
      }
      printf "]"
    }'
}

# ── Tokens ─────────────────────────────────────────────────────────────────
TOKENS=0
[ -f "${TAMMA_DIR}/tokens" ] && TOKENS="$(tr -dc '0-9' < "${TAMMA_DIR}/tokens")"
[ -n "$TOKENS" ] || TOKENS=0

# ── Agent version ──────────────────────────────────────────────────────────
AGENT_VERSION=""
[ -f "${TAMMA_DIR}/agent-version" ] && AGENT_VERSION="$(head -c 200 "${TAMMA_DIR}/agent-version" | tr -d '\r\n')"

# ── Agent model ────────────────────────────────────────────────────────────
# run-claude-code.sh writes the model that did the work. Anything that is not a
# model id is dropped (null), so the field can never carry other text.
AGENT_MODEL=""
[ -f "${TAMMA_DIR}/agent-model" ] && AGENT_MODEL="$(head -c 200 "${TAMMA_DIR}/agent-model" | tr -d '\r\n')"
[[ "$AGENT_MODEL" =~ ^[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}(\[[0-9A-Za-z]{1,16}\])?$ ]] || AGENT_MODEL=""

# ── Hygiene check (repo-hygiene contract, git-commit-push) ───────────────
# check-secret-paths.sh writes .tamma/hygiene.json in the commit step. It holds
# step ids, outcomes and counts only — never paths. Absent → the check never
# ran (nothing to commit, a review/scan, or the agent failed first) and
# `hygiene` is null.
HYGIENE_OUTCOME=""
HYGIENE_SECRETS=0
if [ -f "${TAMMA_DIR}/hygiene.json" ] && command -v jq >/dev/null 2>&1; then
  HYGIENE_OUTCOME="$(jq -r '.outcome // ""' "${TAMMA_DIR}/hygiene.json" 2>/dev/null || echo failed)"
  HYGIENE_SECRETS="$(jq -r '.counts.secret // 0' "${TAMMA_DIR}/hygiene.json" 2>/dev/null | tr -dc '0-9')"
  [ -n "$HYGIENE_SECRETS" ] || HYGIENE_SECRETS=0
  case "$HYGIENE_OUTCOME" in (clean|secret-staged) : ;; (*) HYGIENE_OUTCOME=failed ;; esac
fi

# A blocked commit can leave a tracked secret in the worktree diff or in the
# agent's log. Suppress both, including when the commit failed before a receipt.
REPORT_WORKSPACE_DETAILS=true
if [[ "$HYGIENE_OUTCOME" == "secret-staged" || "$HYGIENE_OUTCOME" == "failed" ]] ||
   [[ -z "$HYGIENE_OUTCOME" && "$PUSH_OUTCOME" == "failure" ]]; then
  REPORT_WORKSPACE_DETAILS=false
fi

# ── Git state ──────────────────────────────────────────────────────────────
# files_changed is what THIS run added on top of the branch point, so a re-run
# on an already-implemented task reports [] instead of the whole branch.
COMMIT_SHA=""
FILES_FILE="${TAMMA_DIR}/files-changed.txt"
: > "$FILES_FILE"
if command -v git >/dev/null 2>&1 && git rev-parse --git-dir >/dev/null 2>&1; then
  COMMIT_SHA="$(git rev-parse HEAD 2>/dev/null || echo '')"
  if [ "$REPORT_WORKSPACE_DETAILS" = true ]; then
    BASE_SHA=""
    [ -f "${TAMMA_DIR}/base-sha" ] && BASE_SHA="$(tr -dc '0-9a-f' < "${TAMMA_DIR}/base-sha")"
    if [ -n "$BASE_SHA" ] && [ "$BASE_SHA" != "$COMMIT_SHA" ]; then
      git diff --name-only "${BASE_SHA}" HEAD 2>/dev/null | head -n "$MAX_FILES" > "$FILES_FILE" || true
    fi
    # Uncommitted edits mean the agent ran but the push step did not (failure or
    # cancellation) — still report them, they are what the agent touched.
    git diff --name-only 2>/dev/null | head -n "$MAX_FILES" >> "$FILES_FILE" || true
    sort -u -o "$FILES_FILE" "$FILES_FILE" 2>/dev/null || true
  fi
fi

# ── PR number (optional) ───────────────────────────────────────────────────
# The Tamma cycle opens the PR before the task loop, so this is a convenience:
# null is a valid answer and the collector falls back to its own PR lookup.
PR_NUMBER="null"
if [ -n "$BRANCH" ] && command -v gh >/dev/null 2>&1 && [ -n "${GH_TOKEN:-}" ]; then
  found="$(gh pr list --head "$BRANCH" --state open --json number --jq '.[0].number' 2>/dev/null || echo '')"
  case "$found" in (''|*[!0-9]*) : ;; (*) PR_NUMBER="$found" ;; esac
fi

# ── Verdict ────────────────────────────────────────────────────────────────
SUCCESS=false
ERROR_MESSAGE=""
if [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -f "${TAMMA_DIR}/agent-error.txt" ]; then
  ERROR_MESSAGE="$(head -c 2000 "${TAMMA_DIR}/agent-error.txt" | tr '\r\n' '  ')"
fi
case "$AGENT_OUTCOME" in
  success)
    if [ "$HYGIENE_OUTCOME" = "secret-staged" ]; then
      ERROR_MESSAGE="blocked-secret: ${HYGIENE_SECRETS} staged file(s) match the secret-file list, so nothing was committed or pushed."
    elif [ "$HYGIENE_OUTCOME" = "failed" ]; then
      ERROR_MESSAGE="hygiene-check failed, so nothing was committed or pushed."
    elif [ "$PUSH_OUTCOME" = "failure" ]; then
      ERROR_MESSAGE="${ERROR_MESSAGE:-Agent succeeded but pushing to ${BRANCH} failed.}"
    else
      SUCCESS=true
      ERROR_MESSAGE=""
    fi
    ;;
  cancelled)
    ERROR_MESSAGE="${ERROR_MESSAGE:-Agent step was cancelled (job timeout or manual cancellation).}"
    ;;
  '')
    ERROR_MESSAGE="${ERROR_MESSAGE:-Agent step did not run — an earlier step failed.}"
    ;;
  *)
    ERROR_MESSAGE="${ERROR_MESSAGE:-Agent step outcome: ${AGENT_OUTCOME}.}"
    ;;
esac

# ── Failure kind ─────────────────────────────────────────────────────────
# run-claude-code.sh writes .tamma/failure-kind when the agent stops: a provider
# limit (quota_exhausted, rate_limited, model_unavailable) or anything else
# (agent_failed). Reported only for a run whose agent did not succeed, and only
# as one of those four words; otherwise null.
FAILURE_KIND=""
if [ "$AGENT_OUTCOME" != "success" ] && [ -f "${TAMMA_DIR}/failure-kind" ]; then
  FAILURE_KIND="$(head -c 40 "${TAMMA_DIR}/failure-kind" | tr -dc 'a-z_')"
  case "$FAILURE_KIND" in
    (quota_exhausted|rate_limited|model_unavailable|agent_failed) : ;;
    (*) FAILURE_KIND="" ;;
  esac
fi
# A provider-limit stop tries to push its work as partial; say when that push failed.
case "$FAILURE_KIND" in
  (quota_exhausted|rate_limited|model_unavailable)
    if [ "$PUSH_OUTCOME" = "failure" ]; then
      ERROR_MESSAGE="${ERROR_MESSAGE:+${ERROR_MESSAGE} }The partial work was not pushed."
    fi
    ;;
esac

# remote_head_unchanged <what> <result-word>: a review's verdict and a scan's
# report are for one commit. The branch head on the remote must still be the
# commit this run checked out, or the result is for a branch that no longer
# exists in that form. Unverifiable or moved → SUCCESS=false with the reason.
remote_head_unchanged() {
  local started="" remote=""
  [ -f "${TAMMA_DIR}/base-sha" ] && started="$(tr -dc '0-9a-f' < "${TAMMA_DIR}/base-sha")"
  if [ -n "$BRANCH" ] && [ -n "${GH_REPO:-}" ] && [ -n "${GH_TOKEN:-}" ] && command -v gh >/dev/null 2>&1; then
    remote="$(gh api "repos/${GH_REPO}/git/ref/heads/${BRANCH}" --jq '.object.sha' 2>/dev/null | tr -dc '0-9a-f' || true)"
  fi
  if [ -z "$started" ] || [ -z "$remote" ]; then
    SUCCESS=false
    ERROR_MESSAGE="Could not confirm that ${BRANCH} is still at the commit the $1 ran on, so the $2 is not used."
  elif [ "$remote" != "$started" ]; then
    SUCCESS=false
    ERROR_MESSAGE="${BRANCH} moved on the remote during the $1 (${started:0:12} → ${remote:0:12}); the $2 is not used."
  fi
}

# ── Review verdict (task=review only) ────────────────────────────────────
# run-claude-code.sh writes .tamma/review.json only for a valid verdict from a
# read-only run. A review without one is a failed run, never an approval.
REVIEW_JSON="null"
if [ "$TASK" = "review" ]; then
  if [ -s "${TAMMA_DIR}/review.json" ] && command -v jq >/dev/null 2>&1 && jq -e . "${TAMMA_DIR}/review.json" >/dev/null 2>&1; then
    REVIEW_JSON="$(jq -c . "${TAMMA_DIR}/review.json")"
  elif [ "$SUCCESS" = true ]; then
    SUCCESS=false
    ERROR_MESSAGE="The review run produced no verdict."
  fi
  # Read-only also means nothing reached the remote: the branch head must still
  # be the commit the review started from. Unverifiable → failed, never passed.
  if [ "$SUCCESS" = true ]; then
    remote_head_unchanged "review" "verdict"
  fi
  [ "$SUCCESS" = true ] || REVIEW_JSON="null"
fi

# ── Security scan report (task=security-scan only) ───────────────────────
# run-security-scan.sh writes .tamma/security-scan.json. A scan run without a
# readable report is a failed run: Tamma records the scan as unavailable, never
# as passed.
SECURITY_SCAN_JSON="null"
if [ "$TASK" = "security-scan" ]; then
  if [ -s "${TAMMA_DIR}/security-scan.json" ] && command -v jq >/dev/null 2>&1 \
      && jq -e '(.scanners | type) == "array"' "${TAMMA_DIR}/security-scan.json" >/dev/null 2>&1; then
    SECURITY_SCAN_JSON="$(jq -c . "${TAMMA_DIR}/security-scan.json")"
  elif [ "$SUCCESS" = true ]; then
    SUCCESS=false
    ERROR_MESSAGE="The security scan produced no report."
  fi
  # The report is for one commit: the one this run checked out. It must name
  # that commit, and the branch must still be there on the remote.
  if [ "$SUCCESS" = true ]; then
    SCAN_STARTED_SHA=""
    [ -f "${TAMMA_DIR}/base-sha" ] && SCAN_STARTED_SHA="$(tr -dc '0-9a-f' < "${TAMMA_DIR}/base-sha")"
    SCANNED_SHA="$(jq -r '.head_sha // ""' "${TAMMA_DIR}/security-scan.json" 2>/dev/null | tr -dc '0-9a-f')"
    if [ -z "$SCANNED_SHA" ] || [ "$SCANNED_SHA" != "$SCAN_STARTED_SHA" ]; then
      SUCCESS=false
      ERROR_MESSAGE="The security scan report is not for the commit this run checked out, so the report is not used."
    else
      remote_head_unchanged "security scan" "report"
    fi
  fi
  [ "$SUCCESS" = true ] || SECURITY_SCAN_JSON="null"
fi

# ── Task report (any task) ─────────────────────────────────────────────────
# A plan can ask the agent for a structured report at .tamma/report.json (the
# dependency-updates flow does). It is passed back only from a successful run,
# and only when it is one JSON object of at most 64 KB. Anything else is null,
# and the flow that asked for it treats a missing report as a failed run.
REPORT_JSON="null"
REPORT_FILE="${TAMMA_DIR}/report.json"
if [ "$SUCCESS" = true ] && [ -f "$REPORT_FILE" ] && [ ! -L "$REPORT_FILE" ] && command -v jq >/dev/null 2>&1; then
  # One pass: exactly one JSON object, compacted; the 64 KB cap applies to the compact form.
  REPORT_COMPACT="$(jq -c -s 'if length == 1 and (.[0] | type) == "object" then .[0] else empty end' "$REPORT_FILE" 2>/dev/null || true)"
  if [ -n "$REPORT_COMPACT" ] && [ "${#REPORT_COMPACT}" -le 65536 ]; then
    REPORT_JSON="$REPORT_COMPACT"
  fi
fi

# ── jq inputs ──────────────────────────────────────────────────────────────
# Every text and JSON value reaches jq through a file, never argv: argv is
# visible to every process on the runner, and these values are agent output,
# reports and verdicts. printf (a shell builtin) and tail write the files, so
# the values sit in no process's argv. Only numbers and booleans stay in argv.
INPUT_DIR="${TAMMA_DIR}/collect-inputs"
rm -rf "$INPUT_DIR"
mkdir -p "$INPUT_DIR"
printf '%s' "$TASK" > "${INPUT_DIR}/task"
printf '%s' "$BRANCH" > "${INPUT_DIR}/branch_name"
printf '%s' "$SESSION" > "${INPUT_DIR}/tamma_session_id"
printf '%s' "$COMMIT_SHA" > "${INPUT_DIR}/commit_sha"
printf '%s' "$ERROR_MESSAGE" > "${INPUT_DIR}/error_message"
printf '%s' "$PROVIDER" > "${INPUT_DIR}/agent_provider"
printf '%s' "$AGENT_VERSION" > "${INPUT_DIR}/agent_version"
printf '%s' "$AGENT_MODEL" > "${INPUT_DIR}/agent_model"
printf '%s' "$HYGIENE_OUTCOME" > "${INPUT_DIR}/hygiene_outcome"
printf '%s' "$PUSH_OUTCOME" > "${INPUT_DIR}/push_outcome"
printf '%s' "$FAILURE_KIND" > "${INPUT_DIR}/failure_kind"
printf '%s' "$REVIEW_JSON" > "${INPUT_DIR}/review.json"
printf '%s' "$SECURITY_SCAN_JSON" > "${INPUT_DIR}/security_scan.json"
printf '%s' "$REPORT_JSON" > "${INPUT_DIR}/report.json"
# Log summary: the agent log's tail, straight from file to file.
: > "${INPUT_DIR}/agent_log_summary"
if [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -f "${TAMMA_DIR}/agent.log" ]; then
  tail -c "$MAX_LOG_CHARS" "${TAMMA_DIR}/agent.log" > "${INPUT_DIR}/agent_log_summary"
fi

# ── Phases, last: collect ends here, just before the result is assembled. ──
# Only "null" or a list built by phases_json is passed on; a missing or failing
# awk gives null, never a broken result.
PHASES_JSON="$(phases_json "$(now_ms)" 2>/dev/null)" || PHASES_JSON=null
case "$PHASES_JSON" in null|'['*']') ;; *) PHASES_JSON=null ;; esac

# ── Measured tests (run-claude-code.sh, red/green runs) ───────────────────
# One JSON line per phase in $RUNNER_TEMP/tamma-tests.jsonl. Only the known
# shape gets through: known phase, source and format words, whole counts, at
# most 100 names of at most 200 characters per list, and a 2000-character
# output tail (redacted below with every other string). Anything unreadable is
# null. Like the log, it is not sent when the workspace details are withheld.
# The agent can write $RUNNER_TEMP, so the measurement is advisory.
TESTS_FILE="${TAMMA_TESTS_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-tests.jsonl}}"
tests_json() {
  [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -n "$TESTS_FILE" ] && [ -f "$TESTS_FILE" ] && [ ! -L "$TESTS_FILE" ] \
    || { printf 'null'; return; }
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  head -c 1048576 "$TESTS_FILE" | jq -cs '
    def names: if type == "array" then [.[] | strings | .[0:200]][0:100] else [] end;
    def count: if type == "number" and . >= 0 and . == floor then . else 0 end;
    def word($allowed): . as $v | if type == "string" and any($allowed[]; . == $v) then . else null end;
    [ .[] | select(type == "object" and (.phase | word(["baseline", "red", "green"])) != null)
      | ((.source | word(["report", "lines", "none"])) // "none") as $source
      | { phase,
          source: $source,
          reason: (if $source == "none" then (.reason | word(["no_test_command", "parser_unavailable", "parser_failed", "nothing_readable"])) else null end),
          format: (.format | word(["jest-json", "junit-xml", "trx", "go-json", "libtest-json", "lines"])),
          exit_code: (if (.exit_code | type) == "number" then (.exit_code | floor) else null end),
          timed_out: (.timed_out == true),
          counts: ((if (.counts | type) == "object" then .counts else {} end)
                   | { passed: (.passed | count), failed: (.failed | count), skipped: (.skipped | count) }),
          passed: (.passed | names), failed: (.failed | names), skipped: (.skipped | names),
          tail: (if (.tail | type) == "string" then .tail[-2000:] else "" end) } ]
    | .[0:4] | if length == 0 then null else . end'
}
TESTS_JSON="$(tests_json 2>/dev/null)" || TESTS_JSON=null
case "$TESTS_JSON" in null|'['*']') ;; *) TESTS_JSON=null ;; esac
printf '%s' "$TESTS_JSON" > "${INPUT_DIR}/tests.json"

# ── Red and green checks (run-claude-code.sh) ─────────────────────────────
# $RUNNER_TEMP/tamma-test-check.json: {red, green}, each an outcome word and
# lists of test names. Only the known words and at most 100 names of at most
# 200 characters per list get through; anything else is null. Withheld with
# the workspace details. Advisory, like the measurements it is built from.
TEST_CHECK_FILE="${TAMMA_TEST_CHECK_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-test-check.json}}"
test_check_json() {
  [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -n "$TEST_CHECK_FILE" ] && [ -f "$TEST_CHECK_FILE" ] && [ ! -L "$TEST_CHECK_FILE" ] \
    || { printf 'null'; return; }
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  head -c 1048576 "$TEST_CHECK_FILE" | jq -cs '
    def names: if type == "array" then [.[] | strings | .[0:200]][0:100] else [] end;
    def word($allowed): . as $v | if type == "string" and any($allowed[]; . == $v) then . else null end;
    if length != 1 or (.[0] | type) != "object" then null else .[0] |
      { red: (if (.red | type) == "object" then (.red | {
            outcome: (.outcome | word(["passed", "refused", "unverified"])),
            attempts: (if .attempts == 1 then 1 elif .attempts == 2 then 2 else null end),
            reasons: ([(.reasons // [])[]? | word(["not_measured", "no_failing_test", "broke_old_tests", "already_passing"]) | select(. != null)]
                      | reduce .[] as $w ([]; if any(.[]; . == $w) then . else . + [$w] end)),
            new_failing: (.new_failing | names), broken: (.broken | names), environment: (.environment | names),
            already_passing: (.already_passing | names), guards: (.guards | names) }
            | if .outcome == null then null else . end) else null end),
        green: (if (.green | type) == "object" then (.green | {
            outcome: (.outcome | word(["passed", "failed", "unverified"])), failing: (.failing | names) }
            | if .outcome == null then null else . end) else null end) }
      | if .red == null and .green == null then null else . end
    end'
}
TEST_CHECK_JSON="$(test_check_json 2>/dev/null)" || TEST_CHECK_JSON=null
case "$TEST_CHECK_JSON" in null|'{'*'}') ;; *) TEST_CHECK_JSON=null ;; esac
printf '%s' "$TEST_CHECK_JSON" > "${INPUT_DIR}/test_check.json"

# ── Exact strings (run-claude-code.sh --exact-check, review runs) ─────────
# $RUNNER_TEMP/tamma-exact-check.json: one entry per string id, with its
# outcome word and the runs that changed it, the string's hash, the files that
# hold it (with their hashes) and whether the verdict was kept from the last
# check. Only the known words, ids shaped like AC-1.1, hex hashes, at most 3
# places, 9 runs, 50 files and 20 names of at most 200 characters per run get
# through; anything else is null. Withheld with the
# workspace details. The tests run the branch's code, so it is advisory.
EXACT_CHECK_FILE="${TAMMA_EXACT_CHECK_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-exact-check.json}}"
exact_check_json() {
  [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -n "$EXACT_CHECK_FILE" ] && [ -f "$EXACT_CHECK_FILE" ] && [ ! -L "$EXACT_CHECK_FILE" ] \
    || { printf 'null'; return; }
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  head -c 1048576 "$EXACT_CHECK_FILE" | jq -cs '
    def count($max): if type == "number" and . >= 0 and . <= $max and . == floor then . else 0 end;
    def word($allowed): . as $v | if type == "string" and any($allowed[]; . == $v) then . else null end;
    if length != 1 or (.[0] | type) != "array" then null else
      [ .[0][] | select(type == "object" and (.id | type) == "string" and (.id | test("^[A-Za-z]{1,16}-[0-9]{1,6}[.][0-9]{1,4}$")))
        | ((.outcome | word(["proven", "not_proven", "no_literal", "baseline_failing", "not_measured"])) // "not_measured") as $outcome
        | { id, outcome: $outcome, places: (.places | count(3)), cap_hit: (.cap_hit == true),
            runs: [ (if (.runs | type) == "array" then .runs else [] end)[] | select(type == "object")
              | { place: (.place | count(3)), point: (.point | word(["first", "last", "inner"])),
                  caught: (.caught == true), failing_count: (.failing_count | count(1000000)),
                  failing: (if (.failing | type) == "array" then [.failing[] | strings | .[0:200]][0:20] else [] end),
                  ms: (.ms | count(86400000)) } ][0:9],
            text_sha256: (if (.text_sha256 | type) == "string" and (.text_sha256 | test("^[0-9a-f]{64}$")) then .text_sha256 else null end),
            files: [ (if (.files | type) == "array" then .files else [] end)[]
              | select(type == "object" and (.path | type) == "string" and (.path | length) <= 512
                       and (.sha256 | type) == "string" and (.sha256 | test("^[0-9a-f]{64}$")))
              | {path, sha256} ][0:50],
            reused: (.reused == true) } ]
      | .[0:50]
    end'
}
EXACT_CHECK_JSON="$(exact_check_json 2>/dev/null)" || EXACT_CHECK_JSON=null
case "$EXACT_CHECK_JSON" in null|'['*']') ;; *) EXACT_CHECK_JSON=null ;; esac
printf '%s' "$EXACT_CHECK_JSON" > "${INPUT_DIR}/exact_check.json"

# ── Emit ───────────────────────────────────────────────────────────────────
if command -v jq >/dev/null 2>&1; then
  # jq owns all escaping: every text value is untrusted (agent output, branch
  # names, plan-derived paths). --slurpfile wraps a file's JSON in an array,
  # hence the [0] below.
  jq -n \
    --argjson success "$SUCCESS" \
    --rawfile task "${INPUT_DIR}/task" \
    --argjson issue_number "$ISSUE_NUMBER" \
    --rawfile branch_name "${INPUT_DIR}/branch_name" \
    --rawfile tamma_session_id "${INPUT_DIR}/tamma_session_id" \
    --rawfile files_raw "$FILES_FILE" \
    --argjson pr_number "$PR_NUMBER" \
    --rawfile commit_sha "${INPUT_DIR}/commit_sha" \
    --rawfile error_message "${INPUT_DIR}/error_message" \
    --rawfile agent_log_summary "${INPUT_DIR}/agent_log_summary" \
    --argjson tokens_used "$TOKENS" \
    --argjson duration_seconds "$DURATION" \
    --rawfile agent_provider "${INPUT_DIR}/agent_provider" \
    --rawfile agent_version "${INPUT_DIR}/agent_version" \
    --slurpfile review "${INPUT_DIR}/review.json" \
    --slurpfile security_scan "${INPUT_DIR}/security_scan.json" \
    --slurpfile report "${INPUT_DIR}/report.json" \
    --rawfile hygiene_outcome "${INPUT_DIR}/hygiene_outcome" \
    --argjson hygiene_secrets "$HYGIENE_SECRETS" \
    --rawfile push_outcome "${INPUT_DIR}/push_outcome" \
    --rawfile failure_kind "${INPUT_DIR}/failure_kind" \
    --argjson phases "$PHASES_JSON" \
    --slurpfile tests "${INPUT_DIR}/tests.json" \
    --slurpfile test_check "${INPUT_DIR}/test_check.json" \
    --slurpfile exact_check "${INPUT_DIR}/exact_check.json" \
    --rawfile agent_model "${INPUT_DIR}/agent_model" \
    '{
      success: $success,
      task: $task,
      issue_number: $issue_number,
      branch_name: $branch_name,
      tamma_session_id: $tamma_session_id,
      files_changed: ($files_raw | split("\n") | map(select(length > 0))),
      pr_number: $pr_number,
      commit_sha: $commit_sha,
      error_message: (if $error_message == "" then null else $error_message end),
      agent_log_summary: (if $agent_log_summary == "" then null else $agent_log_summary end),
      tokens_used: $tokens_used,
      duration_seconds: $duration_seconds,
      agent_provider: $agent_provider,
      agent_version: (if $agent_version == "" then null else $agent_version end),
      review: $review[0],
      security_scan: $security_scan[0],
      report: $report[0],
      hygiene: (if $hygiene_outcome == "" then null else {
        workflow_id: "git-commit-push",
        step_id: "hygiene-check",
        outcome: $hygiene_outcome,
        workflow_outcome: (
          if $hygiene_outcome == "secret-staged" then "blocked-secret"
          elif $hygiene_outcome == "failed" then "failed"
          elif $push_outcome == "success" then "pushed"
          else "failed" end),
        counts: { secret: $hygiene_secrets }
      } end),
      failure_kind: (if $failure_kind == "" then null else $failure_kind end),
      phases: $phases,
      agent_model: (if $agent_model == "" then null else $agent_model end),
      tests: $tests[0],
      test_check: $test_check[0],
      exact_check: $exact_check[0]
    }' > "${RESULT_PATH}.raw"

  # ── Redaction ────────────────────────────────────────────────────────────
  # Nothing leaves the runner with a secret in it. Every environment variable
  # of this step whose name says it is a secret (KEY, TOKEN, SECRET, PASSWORD,
  # PASSWD, CREDENTIAL) and whose value is 8 characters or longer is removed
  # from every string of the result: whole, line by line, and base64-encoded.
  # The workflow passes the agent keys to this step for this purpose only.
  # A connection-string value (scheme://user:password@host, or password=...)
  # also has its password part removed on its own.
  # A review that quoted a secret is never an approval: the reviewed branch
  # got the model to read a key, so the verdict becomes request_changes.
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  if ! jq '
      ([$ENV | to_entries[]
        | select(.key | test("KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL"; "i"))
        | .value | select(type == "string")
        | ., (split("\n")[] | gsub("^\\s+|\\s+$"; "")),
            (capture("://[^:/@\\s]*:(?<p>[^@\\s]+)@")? | .p),
            (capture("(?i)password=(?<p>[^;&\\s]+)")? | .p)
        | select(length >= 8)
        | ., @base64] | unique | sort_by(-length)) as $secrets
      | def redact: reduce $secrets[] as $s (.; split($s) | join("[redacted]"));
      # A report that holds a secret anywhere, keys included, is dropped whole.
      (if .report != null and ((.report | tojson) as $r | any($secrets[]; . as $s | $r | contains($s)))
         then .report = null else . end)
      | . as $raw
      | walk(if type == "string" then redact else . end)
      | if .review != $raw.review and (.review | type) == "object" then
          .review.decision = "request_changes"
          | .review.summary = ("A secret from the runner environment appeared in this review and was removed before it left the runner. Treat that secret as exposed and rotate it. " + (.review.summary // ""))
        else . end
    ' "${RESULT_PATH}.raw" > "$RESULT_PATH" 2>/dev/null || [ ! -s "$RESULT_PATH" ]; then
    # Redaction could not run, so the free text is not sent at all.
    jq '.success = false | .review = null | .security_scan = null | .report = null | .agent_log_summary = null | .tests = null | .test_check = null | .exact_check = null
        | .error_message = "The result could not be checked for secrets, so its verdict, report, log and test output are not sent."' \
      "${RESULT_PATH}.raw" > "$RESULT_PATH"
  fi
  rm -f "${RESULT_PATH}.raw"

  # Self-check: the emitted key set must be exactly the contract. A drift here
  # is caught in the customer's own run, not only in Tamma's build.
  emitted="$(jq -r 'keys_unsorted | join(" ")' "$RESULT_PATH" | tr ' ' '\n' | sort | tr '\n' ' ')"
  expected="$(printf '%s' "$TAMMA_RESULT_KEYS" | tr ' ' '\n' | sort | tr '\n' ' ')"
  if [ "$emitted" != "$expected" ]; then
    echo "::error::result.json key set drifted from the Tamma contract."
    echo "  emitted:  ${emitted}"
    echo "  expected: ${expected}"
  fi
else
  # jq is missing (an under-provisioned self-hosted runner). Emit a minimal but
  # SCHEMA-COMPLETE artifact by hand — no arbitrary text is interpolated, so
  # there is nothing to escape and nothing to get wrong.
  safe_branch="$(printf '%s' "$BRANCH" | tr -cd 'A-Za-z0-9._/-')"
  safe_session="$(printf '%s' "$SESSION" | tr -cd 'A-Za-z0-9._-')"
  safe_task="$(printf '%s' "$TASK" | tr -cd 'A-Za-z0-9._-')"
  safe_provider="$(printf '%s' "$PROVIDER" | tr -cd 'A-Za-z0-9._-')"
  safe_sha="$(printf '%s' "$COMMIT_SHA" | tr -cd '0-9a-f')"
  # FAILURE_KIND is one of four fixed words or empty (checked above).
  failure_kind_json=null
  [ -z "$FAILURE_KIND" ] || failure_kind_json="\"${FAILURE_KIND}\""
  # AGENT_MODEL passed the model-id check above: no quote or backslash in it.
  agent_model_json=null
  [ -z "$AGENT_MODEL" ] || agent_model_json="\"${AGENT_MODEL}\""
  cat > "$RESULT_PATH" <<EOF
{
  "success": false,
  "task": "${safe_task}",
  "issue_number": ${ISSUE_NUMBER},
  "branch_name": "${safe_branch}",
  "tamma_session_id": "${safe_session}",
  "files_changed": [],
  "pr_number": null,
  "commit_sha": "${safe_sha}",
  "error_message": "jq is not installed on this runner, so Tamma could not assemble a full result. Install jq on the runner image.",
  "agent_log_summary": null,
  "tokens_used": ${TOKENS},
  "duration_seconds": ${DURATION},
  "agent_provider": "${safe_provider}",
  "agent_version": null,
  "review": null,
  "security_scan": null,
  "report": null,
  "hygiene": null,
  "failure_kind": ${failure_kind_json},
  "phases": ${PHASES_JSON},
  "agent_model": ${agent_model_json},
  "tests": null,
  "test_check": null,
  "exact_check": null
}
EOF
fi

# The copies made for jq were only inputs; result.json is what ships.
rm -rf "$INPUT_DIR"

echo "Wrote ${RESULT_PATH}."
