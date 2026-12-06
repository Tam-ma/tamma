#!/usr/bin/env bash
# tamma-runner-version: 1.12.0
#
# Tamma runner — claude-code provider (story 40-1, AC2/AC6).
#
# Contract with tamma-agent.yml: read .tamma/INSTRUCTIONS.md, edit the working
# tree in place, and leave behind
#   .tamma/agent.log         human-readable log (tail becomes agent_log_summary)
#   .tamma/tokens            integer token count (0 if unknown)
#   .tamma/agent-version     agent CLI version string
#   .tamma/agent-error.txt   one-line reason, ONLY when this script fails
#   .tamma/failure-kind      why the agent stopped (closed code), ONLY when it failed
# Committing, pushing and result.json assembly belong to the workflow and to
# collect-results.sh — never to this script.
#
# Exit codes: 0 ok · 64 usage/precondition · 70 agent failed · 78 missing secret.
# Any non-zero exit is fail-SAFE: the workflow still collects and uploads a
# result.json with success:false, so Tamma sees a reason instead of a silence.

set -euo pipefail

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
LOG="${TAMMA_DIR}/agent.log"
mkdir -p "$TAMMA_DIR"
: > "$LOG"

fail() {
  # $1 = exit code, $2 = reason. The reason is what Tamma shows the user, so it
  # must name the fix — never dump command output that could carry a key.
  printf '%s\n' "$2" > "${TAMMA_DIR}/agent-error.txt"
  printf '%s\n' "$2" >> "$LOG"
  echo "::error::$2"
  exit "$1"
}

# ── Red tests (port of tamma-desktop #553) ─────────────────────────────────
# The tests this issue's branch wrote before a coding run define done, so the
# run may not change them. Tamma, not the agent, hashes them: each test file the
# branch added or changed against its base, whole, with line ends made LF (a
# CRLF checkout is not an edit). The hashes stay in this script's memory, where
# the agent cannot rewrite them, and are compared after the agent ran.
#
# A test file is named by the common test layouts: a test folder (test/, tests/,
# __tests__/, spec/, e2e/, testdata/, __mocks__/, __fixtures__/, Foo.Tests/) or a
# test file name (*.test.*, *.spec.*, *_test.*, *_spec.*, test_*.py,
# conftest.py, *Test(s).cs/java/kt/swift).
is_test_path() {
  local path="/$1" base="${1##*/}"
  case "$path" in
    */test/*|*/tests/*|*/__tests__/*|*/spec/*|*/specs/*|*/e2e/*|*/testdata/*|*/__mocks__/*|*/__fixtures__/*) return 0 ;;
    *.Tests/*|*.Test/*|*.UnitTests/*|*.IntegrationTests/*|*.Specs/*) return 0 ;;
  esac
  case "$base" in
    *.test.*|*.spec.*|*_test.*|*_spec.*|test_*.py|conftest.py) return 0 ;;
    *Test.cs|*Tests.cs|*Test.java|*Tests.java|*Test.kt|*Tests.kt|*Test.swift|*Tests.swift) return 0 ;;
  esac
  return 1
}

# One file's hash: its bytes with every CR removed; a link hashes its target
# text; a missing file is "missing".
red_test_hash() {
  if [ -L "$1" ]; then
    printf 'link:%s' "$(readlink "$1")" | sha256_stdin
  elif [ -f "$1" ]; then
    tr -d '\r' < "$1" | sha256_stdin
  else
    printf 'missing'
  fi
}

sha256_stdin() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum | cut -d' ' -f1; else shasum -a 256 | cut -d' ' -f1; fi
}

# The commit the branch started from: the merge base with the plan's base
# branch, else the repository's default branch, else main. Prints nothing when
# none can be found.
red_tests_base() {
  local branch
  branch="$(jq -r '.baseBranch // empty' "${TAMMA_DIR}/plan.json" 2>/dev/null || true)"
  [ -n "$branch" ] || branch="${TAMMA_DEFAULT_BRANCH:-}"
  [ -n "$branch" ] || branch=main
  if ! git rev-parse --verify --quiet "origin/${branch}^{commit}" >/dev/null 2>&1; then
    git fetch --no-tags --quiet origin "$branch" >/dev/null 2>&1 || true
  fi
  git merge-base "origin/${branch}" HEAD 2>/dev/null || true
}

# "<hash>  <path>" for each test file the branch added or changed since $1,
# sorted by path.
red_test_hashes() {
  local f
  git -c core.quotepath=off diff --name-only -z --no-renames --diff-filter=AMT "$1" HEAD -- 2>/dev/null \
    | while IFS= read -r -d '' f; do
        case "$f" in *$'\n'*) continue ;; esac
        is_test_path "$f" || continue
        printf '%s  %s\n' "$(red_test_hash "$f")" "$f"
      done | LC_ALL=C sort -k2
}

# The guarded paths whose hash changed, comma-separated (empty when none did).
red_tests_edited() {
  local line hash path edited=""
  while IFS= read -r line; do
    [ -n "$line" ] || continue
    hash="${line%%  *}"
    path="${line#*  }"
    if [ "$(red_test_hash "$path")" != "$hash" ]; then
      edited="${edited}${edited:+, }${path}"
    fi
  done <<< "$1"
  printf '%s' "$edited"
}

# Which runs are guarded: an implement run (one plan task). A fix run is review
# or acceptance rework, or a debugging fix, where changing a test can be the
# point (a reviewer found it weak, a regression test is added); it is not guarded.
guards_red_tests() {
  [ "${TAMMA_TASK:-implement}" = "implement" ]
}

# ── Review verdict ─────────────────────────────────────────────────────────
# ONE contract, shared with the senior_developer/code-review prompt and the
# review instructions in tamma-agent.yml: the answer ends with
#   {"issues":[{file,line,severity,category,issue,fix}],
#    "summary":{"decision":"APPROVE|REQUEST_CHANGES|COMMENT","text":"…"}}
# The filter scans every `{` in the answer (last first), takes the balanced
# object that starts there (string-aware, so prose such as `void f() { … }` or
# braces inside JSON strings cannot shift it), and reads every one that parses
# and carries summary.decision. When they all agree, the LAST one is the
# verdict. When they disagree (a real REQUEST_CHANGES followed by a quoted
# APPROVE example, or the reverse) the answer is read as request_changes, never
# approve. Decisions compare without case; COMMENT is not an approval and is
# read as request_changes. Output is the normalized result.json `review`
# object. No match → no output → the run fails closed.
# shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
REVIEW_VERDICT_JQ='
# One pass: every balanced {…} pair. Quotes count only inside an object, so an
# apostrophe or a lone quote in prose cannot hide a brace.
def object_spans($c):
  reduce range(0; $c | length) as $k ({st: [], s: false, e: false, p: []};
    $c[$k] as $ch
    | if .s then
        (if .e then .e = false elif $ch == 92 then .e = true elif $ch == 34 then .s = false else . end)
      elif $ch == 34 and (.st | length) > 0 then .s = true
      elif $ch == 123 then .st += [$k]
      elif $ch == 125 and (.st | length) > 0 then .p += [[.st[-1], $k]] | .st |= .[:-1]
      else . end)
  | .p | sort_by(-.[0]) | .[];
# Fallback for prose that confuses the one-pass scan (an unclosed `{` followed by
# an odd quote): match from each of the last 64 `{` on its own.
def balanced_end($c; $i):
  first(foreach range($i; $c | length) as $k ({d: 0, s: false, e: false};
      $c[$k] as $ch
      | if .s then
          (if .e then .e = false elif $ch == 92 then .e = true elif $ch == 34 then .s = false else . end)
        elif $ch == 34 then .s = true
        elif $ch == 123 then .d += 1
        elif $ch == 125 then .d -= 1
        else . end;
      if (.s | not) and .d == 0 then $k else empty end));
def fallback_spans($c):
  ([range(0; $c | length) | select($c[.] == 123)] | reverse | .[:64] | .[]) as $i
  | [$i, balanced_end($c; $i)];
def norm_decision: ascii_downcase | gsub("[\\s-]+"; "_");
def as_line: if type == "number" then floor
             elif type == "string" and test("^[0-9]+$") then tonumber
             else null end;
def verdict($text):
  select(type == "array" and length == 2)
  | ($text[.[0]:(.[1] + 1)] | try fromjson catch null)
  | select(type == "object" and (.summary | type) == "object" and (.summary.decision | type) == "string")
  | (.summary.decision | norm_decision) as $d
  | select($d == "approve" or $d == "request_changes" or $d == "comment")
  | {
      decision: (if $d == "approve" then "approve" else "request_changes" end),
      summary: ((.summary.text // "") | tostring),
      comments: ((.issues // []) | if type == "array" then . else [] end
        | map(select(type == "object") | {
            file: ((.file // "") | tostring),
            line: (.line | as_line),
            comment: ([.issue, (if (.fix // "") != "" then "Fix: \(.fix)" else null end)]
                      | map(select(. != null and . != "") | tostring) | join("\n")),
            severity: ((.severity // "minor") | tostring | ascii_downcase)
          }))
    };
# Only the tail matters (the verdict comes last); cap the work on huge answers.
((.result // "") | tostring | if length > 262144 then .[-262144:] else . end) as $text
| ($text | explode) as $c
# Every verdict object in the answer, last first, from both scans. An answer
# should hold one. A diff, a quoted example or the model itself can add another,
# so when they disagree the answer is never an approval: it reads as
# request_changes, with the last request_changes object as the review.
| [object_spans($c)] as $spans
| ([$spans[:2000][] | verdict($text)] + [fallback_spans($c) | verdict($text)]) as $all
| if ($all | length) == 0 then empty
  elif ($all | map(.decision) | unique | length) > 1 then
    (first($all[] | select(.decision == "request_changes"))
     | .summary = ("The answer held verdicts that disagree, so it is read as request_changes. " + .summary))
  # More objects than were checked: an approval cannot be shown to be the only verdict.
  elif ($spans | length) > 2000 and $all[0].decision == "approve" then empty
  else $all[0] end'

# extract_review_verdict <claude-output.json> <review.json> <diff-truncated:true|false>
# Writes the normalized verdict, or fails with the reason (never a partial file).
extract_review_verdict() {
  local out="$1" verdict="$2" truncated="$3"
  rm -f "$verdict"
  command -v jq >/dev/null 2>&1 || fail 70 "A review run needs jq to read the verdict."
  [ -s "$out" ] || fail 70 "The review produced no output, so there is no verdict."
  jq -c "$REVIEW_VERDICT_JQ" "$out" > "${verdict}.tmp" 2>/dev/null || true
  if [ ! -s "${verdict}.tmp" ]; then
    rm -f "${verdict}.tmp"
    fail 70 "The review did not end with a valid verdict (a JSON object with summary.decision APPROVE or REQUEST_CHANGES)."
  fi
  if [ "$truncated" = true ] && [ "$(jq -r '.decision' "${verdict}.tmp")" = "approve" ]; then
    rm -f "${verdict}.tmp"
    fail 70 "The diff was cut at the size limit and the review approved it anyway; a truncated diff cannot be approved. A person must review this change."
  fi
  mv "${verdict}.tmp" "$verdict"
}

# review_deny_rules <checkout> <home> <runner-temp>: the --disallowedTools value
# of a review. Every tool that writes, runs or fetches, then a Read deny rule
# (Grep and Glob follow Read rules) for each place outside the checkout that
# can hold a secret. A root that CONTAINS the checkout is skipped, or the
# review could not read the change at all (a self-hosted runner under /opt).
review_deny_rules() {
  local checkout="$1" home="$2" temp="$3" rules root
  rules="Bash,Edit,Write,MultiEdit,NotebookEdit,WebFetch,WebSearch,Task"
  for root in /proc /sys /dev /etc /run /var /tmp /root /mnt /opt /usr /private "$temp"; do
    case "$root" in (/*) : ;; (*) continue ;; esac
    case "${checkout}/" in ("${root%/}/"*) continue ;; esac
    rules="${rules},Read(/${root%/}/**)"
  done
  # Dot-directories of the home directory hold CLI and cloud credentials. The
  # checkout itself is usually under home, so home as a whole is not denied.
  case "$home" in
    (/*) case "${checkout}/" in
           ("${home%/}"/.*) : ;;
           (*) rules="${rules},Read(/${home%/}/.*),Read(/${home%/}/.*/**)" ;;
         esac ;;
  esac
  printf '%s' "$rules"
}

# ── Failure kind ───────────────────────────────────────────────────────────
# Why the agent stopped, as one closed code read from the CLI's own error text
# (port of tamma-desktop #539): the provider's usage limit or credits are used
# up (quota_exhausted), the model is not available to this key
# (model_unavailable), or its rate limit was hit (rate_limited). A run stopped
# by one of these may have done useful work, so the workflow pushes it for the
# next run to continue. Anything else is agent_failed. Only the error text is
# read (the result of an error answer, and the CLI's stderr), never a good
# answer, so code that merely mentions a "rate limit" does not count.
#   failure_kind <claude-output.json> <agent-stderr-file>
failure_kind() {
  local output="$1" errors="$2" text=""
  if [ -s "$output" ] && command -v jq >/dev/null 2>&1 \
     && [ "$(jq -r '.is_error // false' "$output" 2>/dev/null)" = "true" ]; then
    text="$(jq -r '.result // ""' "$output" 2>/dev/null | head -c 4000)"
  fi
  if [ -f "$errors" ]; then
    text="${text}
$(tail -c 4000 "$errors")"
  fi
  # A model id holds a digit or a dash (claude-sonnet-4, gpt-4o), so "the data
  # model were not found" is not a missing model; a status code stands alone, so
  # "429ms" is not one.
  if printf '%s' "$text" | grep -Eqi 'usage limit|credit balance|insufficient_quota|out of (usage|credits?)|(daily|weekly|monthly|session|spend|plan) limit|[0-9]+-hour limit|hit your limit|add [0-9]+ credits'; then
    echo quota_exhausted
  elif printf '%s' "$text" | grep -Eqi "not_found_error|model_not_found|selected model|model:? ?[\"'(]?[a-z0-9._:/]*[0-9-][a-z0-9._:/-]*[\"')]? (is |was )?(not found|does not exist|not available|unavailable|not supported)"; then
    echo model_unavailable
  elif printf '%s' "$text" | grep -Eqi 'rate[ _-]?limit|too many requests|overloaded|(^|[^0-9a-z.])(429|529)([^0-9a-z]|$)'; then
    echo rate_limited
  else
    echo agent_failed
  fi
}

# agent_failed_stop <reason>: record why the agent stopped, then fail.
agent_failed_stop() {
  local kind
  kind="$(failure_kind "$OUTPUT_JSON" "$AGENT_STDERR")"
  printf '%s\n' "$kind" > "${TAMMA_DIR}/failure-kind"
  case "$kind" in
    quota_exhausted) fail 70 "$1 The provider's usage limit or credits are used up (quota_exhausted)." ;;
    model_unavailable) fail 70 "$1 The model is not available to this key (model_unavailable)." ;;
    rate_limited) fail 70 "$1 The provider's rate limit was hit (rate_limited)." ;;
    *) fail 70 "$1" ;;
  esac
}

# Test seam (red-tests.test.sh): print the guarded red tests and their hashes.
#   run-claude-code.sh --red-tests
if [ "${1:-}" = "--red-tests" ]; then
  base="$(red_tests_base)"
  [ -n "$base" ] || { echo "no base" >&2; exit 64; }
  red_test_hashes "$base"
  exit 0
fi

# Test seam (RunnerContractTests): print the failure kind.
#   run-claude-code.sh --failure-kind <claude-output.json> <agent-stderr-file>
if [ "${1:-}" = "--failure-kind" ]; then
  failure_kind "${2:-}" "${3:-}"
  exit 0
fi

# Test seam (RunnerContractTests): print the review's deny rules.
#   run-claude-code.sh --review-deny-rules <checkout> <home> <runner-temp>
if [ "${1:-}" = "--review-deny-rules" ]; then
  review_deny_rules "${2:-}" "${3:-}" "${4:-}"
  exit 0
fi

# Test seam (RunnerContractTests): run only the verdict filter.
#   run-claude-code.sh --extract-verdict <claude-output.json> <review.json> [truncated]
if [ "${1:-}" = "--extract-verdict" ]; then
  extract_review_verdict "$2" "$3" "${4:-false}"
  exit 0
fi

[ -f "${TAMMA_DIR}/INSTRUCTIONS.md" ] || fail 64 "Missing ${TAMMA_DIR}/INSTRUCTIONS.md — the prepare step did not run."

# D7 — fail LOUD on a missing key, never silently degrade into a no-op run that
# looks like "the agent had nothing to do".
[ -n "${ANTHROPIC_API_KEY:-}" ] || fail 78 \
  "ANTHROPIC_API_KEY secret is not set in this repository. Add it under Settings → Secrets and variables → Actions."

# Every run gets its own agent home. The CLI keeps its settings and its session
# transcripts under CLAUDE_CONFIG_DIR (default ~/.claude). On a self-hosted
# runner that is reused, a shared ~/.claude let a run read the transcripts of
# earlier runs (other tasks, other repositories) and left its own for the next
# one. The private folder lives under the runner temp directory and is removed
# when this script ends, whatever the outcome.
AGENT_HOME="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-agent-home.XXXXXX")" \
  || fail 70 "Could not create a private agent home under the runner temp directory."
chmod 700 "$AGENT_HOME"
# AGENT_STDERR_UNLOGGED: the CLI's stderr file while it is not yet in the log,
# so a run killed mid-agent (step timeout, cancel) still logs it.
AGENT_STDERR_UNLOGGED=""
on_exit() {
  if [ -n "$AGENT_STDERR_UNLOGGED" ] && [ -f "$AGENT_STDERR_UNLOGGED" ]; then
    cat "$AGENT_STDERR_UNLOGGED" >> "$LOG" 2>/dev/null || true
  fi
  rm -rf "$AGENT_HOME"
}
trap on_exit EXIT
export CLAUDE_CONFIG_DIR="$AGENT_HOME"
# The CLI's own temp files (background shells, tool output) and caches go in
# the same private folder, not in a /tmp or ~/.cache shared with other runs.
mkdir -p "$AGENT_HOME/tmp" "$AGENT_HOME/cache"
export CLAUDE_CODE_TMPDIR="$AGENT_HOME/tmp"
export XDG_CACHE_HOME="$AGENT_HOME/cache"

CLI_VERSION="${TAMMA_CLAUDE_CODE_VERSION:-latest}"
echo "Installing @anthropic-ai/claude-code@${CLI_VERSION}" >> "$LOG"
# Pinning is the caller's choice (repo variable TAMMA_CLAUDE_CODE_VERSION);
# 'latest' keeps a fresh install working, a pin keeps a run reproducible.
npm install -g "@anthropic-ai/claude-code@${CLI_VERSION}" >> "$LOG" 2>&1 \
  || fail 70 "Failed to install the claude-code CLI (see the run log)."

command -v claude >/dev/null 2>&1 || fail 70 "claude-code CLI is not on PATH after install."
claude --version > "${TAMMA_DIR}/agent-version" 2>/dev/null || echo "unknown" > "${TAMMA_DIR}/agent-version"

# Permission mode: the agent must be able to edit files AND run the app and the
# repo's tests unattended (local servers, sockets, dev servers included). This
# runner is a repo-scoped CI VM whose only credentials are the ones the repo
# owner put there, which is what makes unattended tool use acceptable here and
# nowhere else. The repo variable TAMMA_CLAUDE_EXTRA_ARGS ADDS to this (a model,
# a turn limit); it cannot change the permission mode, which would leave the
# agent unable to run the app or its tests with nobody there to approve.
read -r -a EXTRA_ARGS <<< "${TAMMA_CLAUDE_EXTRA_ARGS:-}"
for arg in ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}; do
  case "$arg" in
    --permission-mode|--permission-mode=*|--dangerously-skip-permissions|--allow-dangerously-skip-permissions \
    |--permission-prompt-tool|--permission-prompt-tool=*|--settings|--settings=*)
      fail 64 "TAMMA_CLAUDE_EXTRA_ARGS sets permissions or settings ('${arg}'). Tamma runs need the agent to run the app and its tests unattended; remove it from the repo variable." ;;
  esac
done
CLAUDE_ARGS=(--permission-mode bypassPermissions ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"})

# A review is read-only and reads only the checkout: no shell, no edits, no
# web, and TAMMA_CLAUDE_EXTRA_ARGS cannot widen it. The review job also runs
# with contents:read and no stored git credentials, and the checks below fail
# the run if anything changed anyway.
IS_REVIEW=false
[ "${TAMMA_TASK:-implement}" = "review" ] && IS_REVIEW=true
if [ "$IS_REVIEW" = true ]; then
  # The reviewed branch is untrusted text that can ask the model to read the
  # API key from outside the checkout (/proc/self/environ, the home directory,
  # the runner temp directory) and quote it in a finding. Three things stop
  # that read, and collect-results.sh removes secret values from what is sent:
  #   1. blockReadsOutsideWorkingDirectories makes the file tools refuse every
  #      path outside the checkout, symlinks from inside it included. It needs
  #      claude-code 2.1.257; an older CLI fails the review here.
  #   2. No bare Read/Grep/Glob allow rule: that would approve reads anywhere.
  #      Reads inside the working directory need no approval.
  #   3. Deny rules for the places a key can sit, in case 1 is ever lost.
  MIN_REVIEW_CLI="2.1.257"
  cli_version="$(sed -n 's/^\([0-9][0-9.]*\).*/\1/p' "${TAMMA_DIR}/agent-version" | head -n1)"
  if [ -z "$cli_version" ] \
      || [ "$(printf '%s\n%s\n' "$MIN_REVIEW_CLI" "$cli_version" | sort -V | head -n1)" != "$MIN_REVIEW_CLI" ]; then
    fail 70 "A review needs claude-code ${MIN_REVIEW_CLI} or newer to keep reads inside the checkout; this runner has '${cli_version:-unknown}'. Update the repo variable TAMMA_CLAUDE_CODE_VERSION."
  fi
  REVIEW_DENY="$(review_deny_rules "$(pwd -P)" "${HOME:-}" "${RUNNER_TEMP:-}")"
  # --setting-sources user: the branch under review is untrusted, so its
  # .claude/settings.json (hooks, permissions) must never load. A hook there
  # would run with the API key and could forge the verdict.
  CLAUDE_ARGS=(--permission-mode default
    --setting-sources user
    --settings '{"permissions":{"blockReadsOutsideWorkingDirectories":true}}'
    --disallowedTools "$REVIEW_DENY")
fi

# A database step or a migration review reads a branch Tamma did not write
# itself: its .claude/settings.json (hooks) must never load, or a hook could run
# with the API key or the database credential and forge the report.
case "${TAMMA_TASK:-implement}" in
  db-*|review-migration)
    [ "$IS_REVIEW" = true ] || CLAUDE_ARGS+=(--setting-sources user) ;;
esac

# The red tests, hashed before the agent starts (see is_test_path above).
RED_TESTS=""
if guards_red_tests; then
  RED_BASE="$(red_tests_base)"
  [ -n "$RED_BASE" ] || fail 70 "The runner cannot find the branch's base commit, so it cannot protect the tests written before this step. Check that the base branch exists on origin."
  RED_TESTS="$(red_test_hashes "$RED_BASE")" \
    || fail 70 "The runner could not list the test files the branch wrote, so it cannot protect them."
  echo "Protecting $(printf '%s' "$RED_TESTS" | grep -c .) test file(s) the branch wrote before this step." >> "$LOG"
fi

OUTPUT_JSON="${TAMMA_DIR}/agent-output.json"
# The CLI's stderr on its own, so the failure kind reads the CLI's errors and
# not the install output above; it is appended to the log after the run (or on
# exit, if the run is killed first).
AGENT_STDERR="${TAMMA_DIR}/agent-stderr.txt"
AGENT_STDERR_UNLOGGED="$AGENT_STDERR"
set +e
# The prompt arrives on stdin: INSTRUCTIONS.md carries an untrusted plan slice
# and can exceed the OS argument limit.
claude --print --output-format json "${CLAUDE_ARGS[@]}" \
  < "${TAMMA_DIR}/INSTRUCTIONS.md" > "$OUTPUT_JSON" 2> "$AGENT_STDERR"
AGENT_EXIT=$?
cat "$AGENT_STDERR" >> "$LOG" 2>/dev/null
AGENT_STDERR_UNLOGGED=""
set -e
# The agent can write anywhere in the workspace: only this script decides the
# failure kind, so whatever the agent left there is removed.
rm -f "${TAMMA_DIR}/failure-kind"

# Token accounting is best-effort: a missing/unparseable usage block must not
# fail a run that produced good code.
TOKENS=0
if [ -s "$OUTPUT_JSON" ] && command -v jq >/dev/null 2>&1; then
  TOKENS="$(jq -r '
      (.usage.input_tokens // 0)
    + (.usage.output_tokens // 0)
    + (.usage.cache_creation_input_tokens // 0)
    + (.usage.cache_read_input_tokens // 0)' "$OUTPUT_JSON" 2>/dev/null || echo 0)"
  case "$TOKENS" in (''|*[!0-9]*) TOKENS=0 ;; esac
  jq -r '.result // ""' "$OUTPUT_JSON" >> "$LOG" 2>/dev/null || true
fi
printf '%s\n' "$TOKENS" > "${TAMMA_DIR}/tokens"

# Before anything else, even a provider-limit stop (whose work would be pushed
# as partial): a run that changed the red tests fails, and nothing is pushed.
if [ -n "$RED_TESTS" ]; then
  RED_EDITED="$(red_tests_edited "$RED_TESTS")"
  [ -z "$RED_EDITED" ] || fail 70 "red-tests-edited: ${RED_EDITED}. The tests written for this issue before this step define done and must not change. Change the code instead; if a test is wrong, stop and say which one and why."
fi

[ "$AGENT_EXIT" -eq 0 ] || agent_failed_stop "claude-code exited with ${AGENT_EXIT}."

# `is_error` is the agent's own verdict; a zero exit with is_error:true is still
# a failed task.
if [ -s "$OUTPUT_JSON" ] && command -v jq >/dev/null 2>&1; then
  if [ "$(jq -r '.is_error // false' "$OUTPUT_JSON" 2>/dev/null)" = "true" ]; then
    agent_failed_stop "claude-code reported an error result."
  fi
fi

# Review: prove the run changed nothing, then extract the verdict.
if [ "$IS_REVIEW" = true ]; then
  BASE_SHA="$(tr -dc '0-9a-f' < "${TAMMA_DIR}/base-sha" 2>/dev/null || true)"
  [ -n "$BASE_SHA" ] || fail 70 "The review cannot prove it was read-only: ${TAMMA_DIR}/base-sha is missing."
  [ "$(git rev-parse HEAD 2>/dev/null)" = "$BASE_SHA" ] \
    || fail 70 "The review run moved HEAD (a commit, reset or checkout); a review must be read-only."
  [ -z "$(git status --porcelain 2>/dev/null)" ] \
    || fail 70 "The review run modified the working tree; a review must be read-only."
  TRUNCATED=false
  [ -f "${TAMMA_DIR}/review.diff.truncated" ] && TRUNCATED=true
  extract_review_verdict "$OUTPUT_JSON" "${TAMMA_DIR}/review.json" "$TRUNCATED"
fi

echo "claude-code finished successfully." >> "$LOG"
