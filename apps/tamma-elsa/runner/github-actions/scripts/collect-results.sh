#!/usr/bin/env bash
# tamma-runner-version: 1.28.0
#
# Tamma runner — the agent's own report (story 40-1, AC3/AC5).
#
# Runs at the end of the agent's job and writes .tamma/handover/agent-report.json:
# what the agent says about itself (its verdict or report, log, tokens, error,
# measured tests). The workflow hands it to the second job together with the
# changes. deliver-changes.sh writes result.json there, from Git, GitHub and the
# outcome of this job.
#
# Everything in this file was made on a machine the agent worked on, so the second
# job reads it as the agent's word: it can make a run fail, never make it pass.
#
# This script must SUCCEED even when everything else failed. It never calls
# `exit 1` on a missing input; it reports the gap in `error_message`.
#
# Metadata only. Never write repository source, secrets, or raw environment into
# the artifact — it leaves the customer's security boundary. The redaction pass
# before the file is written removes the value of every secret environment
# variable from the verdict, the scan report, the log tail and the error text.

set -uo pipefail
# Files written here (agent output copies, the report) are readable by the
# runner user only.
umask 077

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
HANDOVER_DIR="${TAMMA_DIR}/handover"
RESULT_PATH="${HANDOVER_DIR}/agent-report.json"
mkdir -p "$HANDOVER_DIR"

# The exact key set deliver-changes.sh reads. RunnerContractTests compares the two.
TAMMA_REPORT_KEYS="success error_message agent_log_summary tokens_used agent_version review security_scan report hygiene failure_kind phases agent_model tests test_check unavailable conflicts"

# Parser caps (AgentResultArtifactParser). Exceeding them is not an error on the
# C# side — it silently truncates — but truncating here keeps the artifact small
# and the reported values honest.
MAX_LOG_CHARS=32000

TASK="${TAMMA_TASK:-implement}"
AGENT_OUTCOME="${TAMMA_AGENT_OUTCOME:-}"
SAVE_OUTCOME="${TAMMA_SAVE_OUTCOME:-}"  # the step that writes changes.patch

# ── Phase timing ───────────────────────────────────────────────────────────
# Each workflow step writes "<phase> <epoch ms>" to $RUNNER_TEMP/tamma-phases
# when it starts (tamma-agent.yml); this step adds "collect". A phase lasts until
# the next mark; collect lasts until the report is written. The second job adds "push". Only the known phase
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
      if ($0 !~ /^(setup|prepare|agent|scan|collect) [0-9]+$/ || length($2) < 10 || length($2) > 16) { ok = 0; next }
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
# check-secret-paths.sh writes .tamma/hygiene.json before the changes are saved. It holds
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

# Blocked changes can leave a tracked secret in the worktree diff or in the
# agent's log. Suppress both, including when saving failed before a receipt.
REPORT_WORKSPACE_DETAILS=true
if [[ "$HYGIENE_OUTCOME" == "secret-staged" || "$HYGIENE_OUTCOME" == "failed" ]] ||
   [[ -z "$HYGIENE_OUTCOME" && "$SAVE_OUTCOME" == "failure" ]]; then
  REPORT_WORKSPACE_DETAILS=false
fi

# ── Verdict ────────────────────────────────────────────────────────────────
SUCCESS=false
ERROR_MESSAGE=""
if [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -f "${TAMMA_DIR}/agent-error.txt" ]; then
  # 2000 characters, not bytes: a cut never splits a character.
  if command -v jq >/dev/null 2>&1; then
    ERROR_MESSAGE="$(head -c 16000 "${TAMMA_DIR}/agent-error.txt" | jq -Rrs 'gsub("[\r\n]"; " ") | .[0:2000]' 2>/dev/null || true)"
  else
    ERROR_MESSAGE="$(head -c 2000 "${TAMMA_DIR}/agent-error.txt" | tr '\r\n' '  ')"
  fi
fi
case "$AGENT_OUTCOME" in
  success)
    if [ "$HYGIENE_OUTCOME" = "secret-staged" ]; then
      ERROR_MESSAGE="blocked-secret: ${HYGIENE_SECRETS} staged file(s) match the secret-file list, so nothing was committed or pushed."
    elif [ "$HYGIENE_OUTCOME" = "failed" ]; then
      ERROR_MESSAGE="hygiene-check failed, so nothing was committed or pushed."
    elif [ "$SAVE_OUTCOME" = "failure" ]; then
      ERROR_MESSAGE="${ERROR_MESSAGE:-The agent finished but its changes could not be saved, so nothing was pushed.}"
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
# limit (quota_exhausted, rate_limited, model_unavailable), a program the agent
# could not install (missing_tool), a question for the person (waiting_on_person)
# or anything else (agent_failed). Reported only for a run whose agent did not
# succeed, and only as one of those six words; otherwise null.
FAILURE_KIND=""
if [ "$AGENT_OUTCOME" != "success" ] && [ -f "${TAMMA_DIR}/failure-kind" ]; then
  FAILURE_KIND="$(head -c 40 "${TAMMA_DIR}/failure-kind" | tr -dc 'a-z_')"
  case "$FAILURE_KIND" in
    (quota_exhausted|rate_limited|model_unavailable|missing_tool|waiting_on_person|agent_failed) : ;;
    (*) FAILURE_KIND="" ;;
  esac
fi
# A provider-limit stop or a question hands its work over as partial; say when that failed.
case "$FAILURE_KIND" in
  (quota_exhausted|rate_limited|model_unavailable|waiting_on_person)
    if [ "$HYGIENE_OUTCOME" = "secret-staged" ]; then
      ERROR_MESSAGE="blocked-secret: ${HYGIENE_SECRETS} staged file(s) match the secret-file list, so the partial work was not committed or pushed."
    elif [ "$SAVE_OUTCOME" = "failure" ]; then
      ERROR_MESSAGE="${ERROR_MESSAGE:+${ERROR_MESSAGE} }The partial work was not pushed."
    fi
    ;;
esac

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
printf '%s' "$ERROR_MESSAGE" > "${INPUT_DIR}/error_message"
printf '%s' "$AGENT_VERSION" > "${INPUT_DIR}/agent_version"
printf '%s' "$AGENT_MODEL" > "${INPUT_DIR}/agent_model"
printf '%s' "$HYGIENE_OUTCOME" > "${INPUT_DIR}/hygiene_outcome"
printf '%s' "$FAILURE_KIND" > "${INPUT_DIR}/failure_kind"
printf '%s' "$REVIEW_JSON" > "${INPUT_DIR}/review.json"
printf '%s' "$SECURITY_SCAN_JSON" > "${INPUT_DIR}/security_scan.json"
printf '%s' "$REPORT_JSON" > "${INPUT_DIR}/report.json"
# What the agent says about each conflicted file. The second job works out itself
# which files those are.
printf '[]' > "${INPUT_DIR}/conflicts.json"
if [ "$TASK" = "resolve-conflicts" ] && [ -f "${TAMMA_DIR}/conflicts.json" ] && [ ! -L "${TAMMA_DIR}/conflicts.json" ]; then
  jq -c '[.files[]? | {path, status} | select((.path | type) == "string" and (.status | type) == "string")]' \
    "${TAMMA_DIR}/conflicts.json" > "${INPUT_DIR}/conflicts.tmp" 2>/dev/null \
    && [ -s "${INPUT_DIR}/conflicts.tmp" ] && mv "${INPUT_DIR}/conflicts.tmp" "${INPUT_DIR}/conflicts.json"
fi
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

# ── What the agent's job could not run (run-claude-code.sh) ────────────────
# $RUNNER_TEMP/tamma-unavailable.json: [{name, needs}], a test (or the test command,
# or the agent's own words) and what it needs that this job does not have. Null when
# there is nothing. Withheld with the workspace details. Advisory too.
UNAVAILABLE_FILE="${TAMMA_UNAVAILABLE_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-unavailable.json}}"
unavailable_json() {
  [ "$REPORT_WORKSPACE_DETAILS" = true ] && [ -n "$UNAVAILABLE_FILE" ] && [ -f "$UNAVAILABLE_FILE" ] && [ ! -L "$UNAVAILABLE_FILE" ] \
    || { printf 'null'; return; }
  head -c 1048576 "$UNAVAILABLE_FILE" | jq -cs '
    if length != 1 or (.[0] | type) != "array" then null else
      [ .[0][] | select(type == "object" and (.name | type) == "string" and (.needs | IN("docker", "sudo")))
        | {name: .name[0:200], needs} ][0:100] | if length == 0 then null else . end
    end'
}
UNAVAILABLE_JSON="$(unavailable_json 2>/dev/null)" || UNAVAILABLE_JSON=null
case "$UNAVAILABLE_JSON" in null|'['*']') ;; *) UNAVAILABLE_JSON=null ;; esac
printf '%s' "$UNAVAILABLE_JSON" > "${INPUT_DIR}/unavailable.json"

# ── Emit ───────────────────────────────────────────────────────────────────
if command -v jq >/dev/null 2>&1; then
  # jq owns all escaping: every text value is untrusted (agent output, branch
  # names, plan-derived paths). --slurpfile wraps a file's JSON in an array,
  # hence the [0] below.
  jq -n \
    --argjson success "$SUCCESS" \
    --rawfile error_message "${INPUT_DIR}/error_message" \
    --rawfile agent_log_summary "${INPUT_DIR}/agent_log_summary" \
    --argjson tokens_used "$TOKENS" \
    --rawfile agent_version "${INPUT_DIR}/agent_version" \
    --slurpfile review "${INPUT_DIR}/review.json" \
    --slurpfile security_scan "${INPUT_DIR}/security_scan.json" \
    --slurpfile report "${INPUT_DIR}/report.json" \
    --rawfile hygiene_outcome "${INPUT_DIR}/hygiene_outcome" \
    --argjson hygiene_secrets "$HYGIENE_SECRETS" \
    --rawfile failure_kind "${INPUT_DIR}/failure_kind" \
    --argjson phases "$PHASES_JSON" \
    --slurpfile tests "${INPUT_DIR}/tests.json" \
    --slurpfile test_check "${INPUT_DIR}/test_check.json" \
    --slurpfile unavailable "${INPUT_DIR}/unavailable.json" \
    --rawfile agent_model "${INPUT_DIR}/agent_model" \
    --slurpfile conflicts "${INPUT_DIR}/conflicts.json" \
    '{
      success: $success,
      error_message: (if $error_message == "" then null else $error_message end),
      agent_log_summary: (if $agent_log_summary == "" then null else $agent_log_summary end),
      tokens_used: $tokens_used,
      agent_version: (if $agent_version == "" then null else $agent_version end),
      review: $review[0],
      security_scan: $security_scan[0],
      report: $report[0],
      hygiene: (if $hygiene_outcome == "" then null else {
        outcome: $hygiene_outcome,
        counts: { secret: $hygiene_secrets }
      } end),
      failure_kind: (if $failure_kind == "" then null else $failure_kind end),
      phases: $phases,
      agent_model: (if $agent_model == "" then null else $agent_model end),
      tests: $tests[0],
      test_check: $test_check[0],
      unavailable: $unavailable[0],
      conflicts: $conflicts[0]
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
    jq '.success = false | .review = null | .security_scan = null | .report = null | .agent_log_summary = null | .tests = null | .test_check = null | .unavailable = null
        | .error_message = "The result could not be checked for secrets, so its verdict, report, log and test output are not sent."' \
      "${RESULT_PATH}.raw" > "$RESULT_PATH"
  fi
  rm -f "${RESULT_PATH}.raw"

  # Self-check: the emitted key set must be exactly what the second job reads.
  emitted="$(jq -r 'keys_unsorted | join(" ")' "$RESULT_PATH" | tr ' ' '\n' | sort | tr '\n' ' ')"
  expected="$(printf '%s' "$TAMMA_REPORT_KEYS" | tr ' ' '\n' | sort | tr '\n' ' ')"
  if [ "$emitted" != "$expected" ]; then
    echo "::error::agent-report.json key set drifted from what deliver-changes.sh reads."
    echo "  emitted:  ${emitted}"
    echo "  expected: ${expected}"
  fi
else
  # jq is missing (an under-provisioned self-hosted runner). Emit a minimal but
  # complete report by hand — no arbitrary text is interpolated, so
  # there is nothing to escape and nothing to get wrong.
  # FAILURE_KIND is one of six fixed words or empty (checked above).
  failure_kind_json=null
  [ -z "$FAILURE_KIND" ] || failure_kind_json="\"${FAILURE_KIND}\""
  # AGENT_MODEL passed the model-id check above: no quote or backslash in it.
  agent_model_json=null
  [ -z "$AGENT_MODEL" ] || agent_model_json="\"${AGENT_MODEL}\""
  cat > "$RESULT_PATH" <<EOF
{
  "success": false,
  "error_message": "jq is not installed on this runner, so Tamma could not assemble a full result. Install jq on the runner image.",
  "agent_log_summary": null,
  "tokens_used": ${TOKENS},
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
  "unavailable": null,
  "conflicts": []
}
EOF
fi

# The copies made for jq were only inputs; the report is what ships.
rm -rf "$INPUT_DIR"

echo "Wrote ${RESULT_PATH}."
