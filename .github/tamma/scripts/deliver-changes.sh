#!/usr/bin/env bash
# tamma-runner-version: 1.26.0
#
# Tamma runner — delivery (the tamma-deliver job).
#
# The agent's job can only read the repository. It hands over two files:
#   changes.patch      what the working tree changed since the commit it started from
#   agent-report.json  what the agent says about itself (collect-results.sh)
# This script runs in the second job, on a clean checkout of the runner's own
# scripts, and does the rest: it commits and pushes the patch and writes
# result.json, the only thing Tamma reads back from a run.
#
# Facts come from GitHub, Git and this job: the task, whether the agent's job and
# step succeeded, the commit the run started from, the files the commit changes,
# the pushed commit and the open pull request. The agent's report can make a run
# fail; it can never make one pass.
#
# Nothing of the patch runs here. It is applied to the index of a repository with
# no working tree and no hooks, so no file of the branch is ever written to disk
# under its own name, and no filter, hook or script of it is started.
#
# It always writes a result.json and always exits 0; the workflow's last step
# fails the run when the result is not a success.

set -uo pipefail
umask 077

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${TAMMA_OUT_DIR:?}"          # result.json is written here
HANDOVER="${TAMMA_HANDOVER_DIR:?}"    # the agent job's artifact
mkdir -p "$OUT_DIR"
RESULT_PATH="${OUT_DIR}/result.json"
WORK="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-deliver.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

# tamma-result-keys: the exact key set AgentResultArtifactParser reads. Keep in
# lockstep with result.schema.json — RunnerContractTests asserts all three agree.
TAMMA_RESULT_KEYS="success task issue_number branch_name tamma_session_id files_changed pr_number commit_sha error_message agent_log_summary tokens_used duration_seconds agent_provider agent_version review security_scan report hygiene failure_kind phases agent_model tests test_check"

MAX_FILES=2000
MAX_REPORT_BYTES=4194304

TASK="${TAMMA_TASK:-}"
BRANCH="${TAMMA_BRANCH_NAME:-}"
SESSION="${TAMMA_SESSION_ID:-}"
PROVIDER="${TAMMA_AGENT_PROVIDER:-}"
JOB_RESULT="${TAMMA_JOB_RESULT:-}"          # needs.tamma-agent.result
AGENT_OUTCOME="${TAMMA_AGENT_OUTCOME:-}"    # the agent (or scan) step's outcome
BASE_SHA="$(printf '%s' "${TAMMA_BASE_SHA:-}" | tr -dc '0-9a-f')"
ISSUE_NUMBER="${TAMMA_ISSUE_NUMBER:-0}"
case "$ISSUE_NUMBER" in (''|*[!0-9]*) ISSUE_NUMBER=0 ;; esac

now_ms() {
  local d
  d="$(date +%s%3N)"
  case "$d" in *[!0-9]*) d="$(date +%s)000" ;; esac
  printf '%s' "$d"
}
PUSH_STARTED="$(now_ms)"
NOW="$(date +%s)"
START="$(printf '%s' "${TAMMA_STARTED_AT:-}" | tr -dc '0-9')"
[ -n "$START" ] || START="$NOW"
DURATION=$(( NOW - START ))
[ "$DURATION" -ge 0 ] || DURATION=0

SUCCESS=false
ERROR=""
COMMIT_SHA="$BASE_SHA"
HYGIENE=""
HYGIENE_SECRETS=0
PUSHED=false
# False when a file of the commit may hold a secret, or nobody could tell: then
# the agent's log, error and test output are not sent either.
SEND_DETAILS=true
FILES="${WORK}/files"
: > "$FILES"

fail() { ERROR="$1"; echo "::error::$1"; }

# ── The tasks that commit. Decided by the dispatched task, never by the agent. ──
case "$TASK" in
  review|security-scan|deps-scan|investigate|review-migration|db-read|db-dry-run|db-write|db-apply) COMMITS=false ;;
  *) COMMITS=true ;;
esac

# ── The agent's report. ──
REPORT="${WORK}/report.json"
printf '{}' > "$REPORT"
HAVE_REPORT=false
if ! command -v jq >/dev/null 2>&1; then
  fail "jq is not installed on this runner, so Tamma could not assemble a full result. Install jq on the runner image."
  # No text from outside is written here, so there is nothing to escape.
  safe() { printf '%s' "$1" | tr -cd 'A-Za-z0-9._/-'; }
  cat > "$RESULT_PATH" <<EOF
{
  "success": false, "task": "$(safe "$TASK")", "issue_number": ${ISSUE_NUMBER}, "branch_name": "$(safe "$BRANCH")",
  "tamma_session_id": "$(safe "$SESSION")", "files_changed": [], "pr_number": null, "commit_sha": "${BASE_SHA}",
  "error_message": "${ERROR}",
  "agent_log_summary": null, "tokens_used": 0, "duration_seconds": ${DURATION}, "agent_provider": "$(safe "$PROVIDER")",
  "agent_version": null, "review": null, "security_scan": null, "report": null, "hygiene": null,
  "failure_kind": null, "phases": null, "agent_model": null, "tests": null, "test_check": null
}
EOF
  exit 0
fi
file="${HANDOVER}/agent-report.json"
if [ -f "$file" ] && [ ! -L "$file" ] && [ "$(wc -c < "$file")" -le "$MAX_REPORT_BYTES" ] \
    && jq -e -s 'length == 1 and (.[0] | type) == "object"' "$file" >/dev/null 2>&1; then
  jq -c . "$file" > "$REPORT" && HAVE_REPORT=true
fi
said() { jq -r "$1 | strings" "$REPORT" 2>/dev/null; }

# A stop the agent's job names. Only one of these words; only for a failed step.
FAILURE_KIND=""
if [ "$AGENT_OUTCOME" = "failure" ]; then
  FAILURE_KIND="$(said '.failure_kind')"
  case "$FAILURE_KIND" in
    (quota_exhausted|rate_limited|model_unavailable|missing_tool|waiting_on_person|agent_failed) : ;;
    (*) FAILURE_KIND="" ;;
  esac
fi

# ── Did the agent's job do its work? ──
AGENT_OK=false
REPORT_ERROR="$(said '.error_message')"
if [ "$JOB_RESULT" = "cancelled" ] || [ "$AGENT_OUTCOME" = "cancelled" ]; then
  ERROR="${REPORT_ERROR:-The agent job was cancelled or ran out of time.}"
elif [ -z "$AGENT_OUTCOME" ] || [ "$AGENT_OUTCOME" = "skipped" ]; then
  ERROR="${REPORT_ERROR:-The agent did not run: an earlier step of its job failed. See the run log.}"
elif [ "$AGENT_OUTCOME" != "success" ]; then
  ERROR="${REPORT_ERROR:-Agent step outcome: ${AGENT_OUTCOME}.}"
elif [ "$JOB_RESULT" != "success" ]; then
  ERROR="${REPORT_ERROR:-The agent job did not finish its last steps. See the run log.}"
elif [ "$HAVE_REPORT" != true ]; then
  ERROR="The agent's job handed over no readable report."
elif [ "$(jq -r '.success' "$REPORT")" != "true" ]; then
  ERROR="${REPORT_ERROR:-The agent job reported a failure.}"
elif [ -z "$BASE_SHA" ]; then
  ERROR="The agent's job did not say which commit it started from."
else
  AGENT_OK=true
fi

# Work of an agent that stopped at a provider limit or to ask a person is kept as
# a partial commit, and the next run goes on from it. Never for a merge.
PARTIAL=""
if [ "$AGENT_OUTCOME" = "failure" ] && [ "$JOB_RESULT" = "success" ] && [ "$HAVE_REPORT" = true ] \
    && [ -n "$BASE_SHA" ] && [ "$TASK" != "resolve-conflicts" ]; then
  case "$FAILURE_KIND" in (quota_exhausted|rate_limited|model_unavailable|waiting_on_person) PARTIAL="$FAILURE_KIND" ;; esac
fi

# ── Git, without a working tree, hooks or anybody's configuration. ──
REPO="${WORK}/repo.git"
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 GIT_ATTR_NOSYSTEM=1
export GIT_AUTHOR_NAME="tamma-agent[bot]" GIT_AUTHOR_EMAIL="tamma-agent[bot]@users.noreply.github.com"
export GIT_COMMITTER_NAME="$GIT_AUTHOR_NAME" GIT_COMMITTER_EMAIL="$GIT_AUTHOR_EMAIL"
in_repo() { git --git-dir="$REPO" -c core.hooksPath=/dev/null "$@"; }
remote() {
  # The credential helper runs only for this call and reads the step's token.
  # shellcheck disable=SC2016
  in_repo -c credential.helper= \
    -c 'credential.helper=!f() { printf "username=x-access-token\npassword=%s\n" "$GH_TOKEN"; }; f' "$@"
}
open_repo() {
  [ -n "${TAMMA_REMOTE_URL:-}" ] && git check-ref-format "refs/heads/${BRANCH}" || return 1
  [ -d "$REPO" ] || { git init -q --bare "$REPO" && in_repo remote add origin "$TAMMA_REMOTE_URL"; } >/dev/null 2>&1
}
fetch_branch() {
  # $1 = the base commit to merge, or empty. A merge needs the history of both
  # sides; a plain commit needs the files of one commit only.
  open_repo || return 1
  if [ -n "${1:-}" ]; then
    remote fetch -q --no-tags origin "+refs/heads/${BRANCH}:refs/tamma/branch" "$1" >/dev/null 2>&1
  else
    remote fetch -q --no-tags --depth=1 origin "+refs/heads/${BRANCH}:refs/tamma/branch" >/dev/null 2>&1
  fi
}

# still_there <head> <what> <result-word>: the branch must still be at the commit
# the run started from, or its work, verdict or report is for something else.
still_there() {
  if [ -z "$1" ]; then
    fail "Could not confirm that ${BRANCH} is still at the commit the $2 ran on, so the $3 is not used."
  elif [ "$1" != "$BASE_SHA" ]; then
    fail "${BRANCH} moved on the remote during the $2 (${BASE_SHA:0:12} → ${1:0:12}); the $3 is not used."
  else
    return 0
  fi
  return 1
}

# The regression test a debugging fix must keep, from the dispatched plan.
removed_regression_test() {
  local plan f
  plan="$(jq -r '.inputs.plan_json // "" | strings' "${GITHUB_EVENT_PATH:-/dev/null}" 2>/dev/null)" || return 1
  [ "$(jq -r 'objects | .kind // ""' <<< "$plan" 2>/dev/null)" = "debug-fix" ] || return 1
  while IFS= read -r f; do
    [ -n "$f" ] || continue
    [ -n "$(in_repo --literal-pathspecs ls-files --cached -- "${f#./}")" ] || { printf '%s' "$f"; return 0; }
  done < <(jq -r '.regressionTestFiles // [] | .[] | strings' <<< "$plan" 2>/dev/null)
  return 1
}

# Conflict resolution: the runner itself works out which files conflict, each must
# be reported resolved, and no changed file may hold a conflict marker.
conflicts_resolved() {
  local listed="${WORK}/conflicts" f quoted first=true status
  # Exit 1 = there are conflicts; the first record is the tree, then the paths.
  in_repo merge-tree --write-tree --name-only --no-messages -z "$BASE_SHA" "$GITHUB_SHA" > "$listed" 2>/dev/null
  status=$?
  [ "$status" -le 1 ] || { fail "unsure: the conflicting files could not be listed"; return 1; }
  while IFS= read -r -d '' f; do
    [ "$first" = false ] || { first=false; continue; } # the merged tree's id
    if ! jq -e --arg p "$f" '[(.conflicts // [])[]? | select(.path == $p)] | length == 1 and .[0].status == "resolved"' "$REPORT" >/dev/null 2>&1; then
      printf -v quoted '%q' "$f"
      fail "unsure: ${quoted}"
      return 1
    fi
  done < "$listed"
  if ! in_repo -c core.whitespace=-blank-at-eol,-blank-at-eof,-space-before-tab diff --cached --check "$BASE_SHA" >/dev/null 2>&1; then
    fail "unsure: the resolution contains conflict markers"
    return 1
  fi
  while IFS= read -r -d '' f; do
    if in_repo --literal-pathspecs grep --cached -Iq -E '^(<{7,}|>{7,}|[|]{7,})( |$)' -- "$f"; then
      printf -v quoted '%q' "$f"
      fail "unsure: conflict markers left in ${quoted}"
      return 1
    fi
  done < <(in_repo diff --cached --name-only --diff-filter=ACMR --no-renames -z "$BASE_SHA")
}

hygiene() {
  # check-secret-paths.sh on the applied patch, in this repository.
  HYGIENE=failed
  (
    export GIT_DIR="$REPO" TAMMA_DIR="${WORK}/hygiene"
    cd "$WORK" && bash "${SCRIPT_DIR}/check-secret-paths.sh"
  )
  local status=$?
  if [ "$status" = 0 ]; then
    HYGIENE=clean
  elif [ "$status" = 3 ]; then
    HYGIENE=secret-staged
    HYGIENE_SECRETS="$(jq -r '.counts.secret | numbers' "${WORK}/hygiene/hygiene.json" 2>/dev/null)"
    [ -n "$HYGIENE_SECRETS" ] || HYGIENE_SECRETS=1
  fi
}

# Apply, check, commit, push. Returns 1 with ERROR set when nothing was pushed
# although something should have been.
deliver() {
  local patch="${HANDOVER}/changes.patch" merge="" removed="" subject body tree parents commit
  if [ ! -f "$patch" ] || [ -L "$patch" ]; then
    fail "The agent's job did not hand over its changes, so nothing was pushed."
    return 1
  fi
  if [ "$TASK" = "resolve-conflicts" ]; then
    fetch_branch "${GITHUB_SHA:?}" || { fail "Could not fetch ${BRANCH}, so nothing was pushed."; return 1; }
    in_repo merge-base --is-ancestor "$GITHUB_SHA" refs/tamma/branch || merge="$GITHUB_SHA"
    if [ -z "$merge" ] && [ -s "$patch" ]; then
      fail "unsure: ${BRANCH} already holds the base branch, but there are changes. Nothing was pushed."
      return 1
    fi
  fi
  if [ ! -s "$patch" ] && [ -z "$merge" ]; then
    echo "The agent changed no file: nothing to commit."
    return 0
  fi
  [ -d "$REPO" ] || fetch_branch "" || { fail "Could not fetch ${BRANCH}, so nothing was pushed."; return 1; }
  still_there "$(in_repo rev-parse --verify -q 'refs/tamma/branch^{commit}')" run work || return 1

  export GIT_INDEX_FILE="${WORK}/index"
  if ! in_repo update-ref --no-deref HEAD "$BASE_SHA" || ! in_repo read-tree "$BASE_SHA"; then
    fail "Could not read ${BRANCH}, so nothing was pushed."
    return 1
  fi
  if [ -s "$patch" ] && ! in_repo apply --cached --whitespace=nowarn "$patch" >/dev/null 2>&1; then
    fail "The changes do not apply to ${BRANCH}, so nothing was pushed."
    return 1
  fi

  hygiene
  if [ "$HYGIENE" != clean ]; then
    SEND_DETAILS=false
    if [ "$HYGIENE" = secret-staged ]; then
      fail "blocked-secret: ${HYGIENE_SECRETS} staged file(s) match the secret-file list, so nothing was committed or pushed."
    else
      fail "hygiene-check failed, so nothing was committed or pushed."
    fi
    return 1
  fi
  if removed="$(removed_regression_test)"; then
    fail "regression-test-removed: ${removed}"
    return 1
  fi
  if [ "$TASK" = "resolve-conflicts" ]; then
    conflicts_resolved || return 1
  fi

  tree="$(in_repo write-tree)" || { fail "Could not write the commit, so nothing was pushed."; return 1; }
  if [ -z "$merge" ] && [ "$tree" = "$(in_repo rev-parse "${BASE_SHA}^{tree}")" ]; then
    echo "The agent's changes leave every file as it was: nothing to commit."
    return 0
  fi
  subject="tamma(${TASK}): issue #${ISSUE_NUMBER}"
  body="Tamma-Session: ${SESSION}"
  if [ -n "$PARTIAL" ]; then
    subject="${subject} (partial: stopped at ${PARTIAL})"
    body="${body}
Tamma-Partial: ${PARTIAL}"
  fi
  parents=(-p "$BASE_SHA")
  [ -z "$merge" ] || parents+=(-p "$merge")
  commit="$(in_repo commit-tree "$tree" "${parents[@]}" -m "$subject" -m "$body")" \
    || { fail "Could not write the commit, so nothing was pushed."; return 1; }
  # Never forced: when the branch moved in the meantime, GitHub refuses it.
  if ! remote push -q origin "${commit}:refs/heads/${BRANCH}"; then
    fail "Agent succeeded but pushing to ${BRANCH} failed."
    return 1
  fi
  # shellcheck disable=SC2034  # read through ${!name} below
  COMMIT_SHA="$commit"
  PUSHED=true
  in_repo diff --name-only --no-renames -z "$BASE_SHA" "$commit" > "$FILES"
}

# The agent's job looked for secret files before it uploaded anything. What it
# found stops the delivery too.
case "$(jq -r '.hygiene.outcome? | strings' "$REPORT" 2>/dev/null)" in
  secret-staged|failed)
    AGENT_OK=false
    PARTIAL=""
    SEND_DETAILS=false
    HYGIENE="$(jq -r '.hygiene.outcome' "$REPORT")"
    HYGIENE_SECRETS="$(jq -r '.hygiene.counts.secret? | numbers | floor' "$REPORT" 2>/dev/null)"
    case "$HYGIENE_SECRETS" in (''|*[!0-9]*) HYGIENE_SECRETS=0 ;; esac
    ;;
esac

if [ "$AGENT_OK" = true ]; then
  case "$TASK" in
    review|security-scan)
      what=review result=verdict key=review
      [ "$TASK" = review ] || { what="security scan"; result=report; key=security_scan; }
      if [ "$(jq -r --arg k "$key" '.[$k] | type' "$REPORT")" != "object" ]; then
        fail "The ${what} produced no ${result}."
      elif [ "$TASK" = security-scan ] && [ "$(said '.security_scan.head_sha')" != "$BASE_SHA" ]; then
        fail "The security scan report is not for the commit this run checked out, so the report is not used."
      else
        head=""
        if open_repo; then
          head="$(remote ls-remote origin "refs/heads/${BRANCH}" 2>/dev/null | cut -f1 | tr -dc '0-9a-f')"
        fi
        still_there "$head" "$what" "$result" && SUCCESS=true
      fi
      ;;
    *)
      if [ "$COMMITS" = false ] || deliver; then SUCCESS=true; fi
      ;;
  esac
elif [ -n "$PARTIAL" ]; then
  stopped="$ERROR"
  if ! deliver; then
    if [ "$HYGIENE" = secret-staged ]; then
      ERROR="blocked-secret: ${HYGIENE_SECRETS} staged file(s) match the secret-file list, so the partial work was not committed or pushed."
    else
      ERROR="${stopped} The partial work was not pushed."
    fi
  else
    ERROR="$stopped"
  fi
fi
[ "$SUCCESS" = true ] && ERROR=""

# ── The open pull request, if there is one. ──
PR_NUMBER=null
if [ -n "$BRANCH" ] && command -v gh >/dev/null 2>&1 && [ -n "${GH_TOKEN:-}" ]; then
  found="$(gh pr list --head "$BRANCH" --state open --json number --jq '.[0].number' 2>/dev/null)"
  case "$found" in (''|*[!0-9]*) ;; (*) PR_NUMBER="$found" ;; esac
fi

# ── result.json. Text reaches jq through files, never argv. ──
PUSH_MS=$(( $(now_ms) - PUSH_STARTED ))
[ "$PUSH_MS" -ge 0 ] || PUSH_MS=0
for name in TASK BRANCH SESSION PROVIDER COMMIT_SHA ERROR HYGIENE FAILURE_KIND; do
  printf '%s' "${!name}" > "${WORK}/in.${name}"
done
jq -n \
  --argjson success "$SUCCESS" --argjson details "$SEND_DETAILS" --argjson pushed "$PUSHED" \
  --argjson issue_number "$ISSUE_NUMBER" --argjson pr_number "$PR_NUMBER" \
  --argjson duration "$DURATION" --argjson push_ms "$PUSH_MS" \
  --argjson hygiene_secrets "$HYGIENE_SECRETS" --argjson max_files "$MAX_FILES" \
  --rawfile task "${WORK}/in.TASK" --rawfile branch "${WORK}/in.BRANCH" --rawfile session "${WORK}/in.SESSION" \
  --rawfile provider "${WORK}/in.PROVIDER" --rawfile commit "${WORK}/in.COMMIT_SHA" --rawfile error "${WORK}/in.ERROR" \
  --rawfile hygiene "${WORK}/in.HYGIENE" --rawfile failure_kind "${WORK}/in.FAILURE_KIND" \
  --rawfile files "$FILES" --slurpfile said "$REPORT" '
  def text($max): if type == "string" and length > 0 then .[0:$max] else null end;
  def object: if type == "object" then . else null end;
  $said[0] as $r
  | {
    success: $success,
    task: $task,
    issue_number: $issue_number,
    branch_name: $branch,
    tamma_session_id: $session,
    files_changed: ($files | split("\u0000") | map(select(length > 0)) | .[0:$max_files]),
    pr_number: $pr_number,
    commit_sha: $commit,
    error_message: ($error | text(2000)),
    agent_log_summary: (if $details then ($r.agent_log_summary | if type == "string" and length > 0 then .[-32000:] else null end) else null end),
    tokens_used: ($r.tokens_used | if type == "number" and . >= 0 then floor else 0 end),
    duration_seconds: $duration,
    agent_provider: $provider,
    agent_version: ($r.agent_version | text(200)),
    review: (if $success and $task == "review" then $r.review else null end),
    security_scan: (if $success and $task == "security-scan" then $r.security_scan else null end),
    report: (if $success then ($r.report | object) else null end),
    hygiene: (if $hygiene == "" then null else {
      workflow_id: "git-commit-push",
      step_id: "hygiene-check",
      outcome: $hygiene,
      workflow_outcome: (
        if $hygiene == "secret-staged" then "blocked-secret"
        elif $hygiene == "clean" and $pushed then "pushed"
        else "failed" end),
      counts: { secret: $hygiene_secrets }
    } end),
    failure_kind: (if $failure_kind == "" then null else $failure_kind end),
    phases: ($r.phases | if type == "array" then
        [.[] | select(.phase != "collect")] + [{phase: "push", ms: $push_ms}] + [.[] | select(.phase == "collect")]
      else null end),
    agent_model: ($r.agent_model | text(120)),
    tests: (if $details then ($r.tests | if type == "array" then . else null end) else null end),
    test_check: (if $details then ($r.test_check | object) else null end)
  }' > "$RESULT_PATH" || echo "::error::result.json could not be written."

# Self-check: the emitted key set must be exactly the contract.
emitted="$(jq -r 'keys_unsorted | join(" ")' "$RESULT_PATH" | tr ' ' '\n' | sort | tr '\n' ' ')"
expected="$(printf '%s' "$TAMMA_RESULT_KEYS" | tr ' ' '\n' | sort | tr '\n' ' ')"
if [ "$emitted" != "$expected" ]; then
  echo "::error::result.json key set drifted from the Tamma contract."
fi
echo "Wrote ${RESULT_PATH}."
