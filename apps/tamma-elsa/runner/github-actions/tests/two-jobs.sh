#!/usr/bin/env bash
# Runs the workflow's own steps of both jobs against local repositories. Sourced
# by the runner tests; it is no test itself.
#
# The agent's job works in $work/repo, a clone without credentials. The delivery
# job gets only what GitHub passes on: the handover folder, the two outcomes and
# the job outputs.
# shellcheck disable=SC2034  # used by the tests that source this file

runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Start from none of a live job's variables.
unset GH_TOKEN GITHUB_TOKEN GH_REPO
for v in $(env | sed -n 's/^\(TAMMA_[A-Za-z0-9_]*\)=.*/\1/p'); do unset "$v"; done

extract_step() {
  awk -v name="$1" '
    $0 == "      - name: " name { step = 1; next }
    step && /^        run: \|$/ { shell = 1; next }
    shell && /^          / { print substr($0, 11); next }
    shell && NF { exit }
  ' "$runner/tamma-agent.yml"
}
for step in "Prepare workspace" "Save changes" "Collect the agent's report" "Deliver changes and write the result" \
    "Post issue comment" "Report failure"; do
  extract_step "$step" > "$work/step"
  [ -s "$work/step" ] || { echo "No step named '$step' in tamma-agent.yml" >&2; exit 1; }
  case "$step" in
    Prepare*) mv "$work/step" "$work/prepare" ;;
    Save*) mv "$work/step" "$work/save" ;;
    Collect*) mv "$work/step" "$work/collect" ;;
    Deliver*) mv "$work/step" "$work/deliver" ;;
    Post*) mv "$work/step" "$work/comment-step" ;;
    Report*) mv "$work/step" "$work/report-step" ;;
  esac
done

export TAMMA_DIR=.tamma TASK=implement BRANCH_NAME=tamma/1-test ISSUE_NUMBER=1 SESSION_ID=test
export GITHUB_REF_NAME=main RUNNER_TEMP="$work/temp" GITHUB_EVENT_PATH="$work/event.json" GITHUB_OUTPUT="$work/output"
export TAMMA_RUN_SCRIPTS_DIR="$runner/scripts" TAMMA_RUNNER_VERSION=test
mkdir -p "$RUNNER_TEMP" "$work/delivery/.github/tamma" "$work/bin"
cp -R "$runner/scripts" "$work/delivery/.github/tamma/scripts"
while IFS= read -r pin; do export "${pin?}"; done \
  < <(sed -n "s/^  \(TAMMA_SHA256_[A-Z_]*\): '\([0-9a-f]*\)'$/\1=\2/p" "$runner/tamma-agent.yml")
# No GitHub here: the pull request look-up finds nothing.
printf '#!/bin/sh\nexit 1\n' > "$work/bin/gh"
chmod +x "$work/bin/gh"

plan() { jq -n --arg plan "$1" '{inputs: {plan_json: $plan}}' > "$GITHUB_EVENT_PATH"; }
plan '{}'

RESULT="$work/temp/tamma-out/result.json"
result() { jq -r "$1" "$RESULT"; }
remote_head() { git --git-dir="$work/remote" rev-parse "$BRANCH_NAME"; }
output() { sed -n "s/^$1=//p" "$GITHUB_OUTPUT" | tail -n1; }

start_run() { # in $work/repo: the prepare step
  : > "$GITHUB_OUTPUT"
  rm -f "$TAMMA_DIR/agent-error.txt" "$TAMMA_DIR/agent.log"
  bash "$work/prepare"
}

# finish_run <agent step outcome> [agent job result]: the rest of the agent's
# job, then the delivery job. Always writes $RESULT.
finish_run() {
  local save=skipped
  if [ "$1" = success ] || [ "$1" = failure ]; then
    case "$TASK" in
      review|security-scan|deps-scan|investigate|review-migration|db-*) ;;
      *) save=success; AGENT_OUTCOME="$1" BASE_SHA="$(output base_sha)" bash "$work/save" || save=failure ;;
    esac
  fi
  TAMMA_TASK="$TASK" TAMMA_AGENT_OUTCOME="$1" TAMMA_SAVE_OUTCOME="$save" bash "$work/collect"
  rm -rf "$RUNNER_TEMP/tamma-handover"
  cp -R "$TAMMA_DIR/handover" "$RUNNER_TEMP/tamma-handover"
  deliver_run "$1" "${2:-success}"
}

deliver_run() { # <agent step outcome> <agent job result>: the delivery job alone
  (
    cd "$work/delivery" || exit 1
    unset TAMMA_RUN_SCRIPTS_DIR
    export TAMMA_SCRIPTS_DIR=.github/tamma/scripts TAMMA_REMOTE_URL="${DELIVERY_REMOTE:-$work/remote}"
    export TAMMA_AGENT_OUTCOME="$1" TAMMA_JOB_RESULT="$2" TAMMA_TASK="$TASK" TAMMA_ISSUE_NUMBER="$ISSUE_NUMBER"
    export TAMMA_BRANCH_NAME="$BRANCH_NAME" TAMMA_SESSION_ID="$SESSION_ID" TAMMA_AGENT_PROVIDER=mock GH_TOKEN=made-up-write-token
    TAMMA_BASE_SHA="$(output base_sha)" TAMMA_STARTED_AT="$(output started_at)" PATH="$work/bin:$PATH" bash "$work/deliver"
  )
}

new_branch() { # a remote and a clone on $BRANCH_NAME, both in $work
  git init --bare -q "$work/remote"
  git init -q -b "$BRANCH_NAME" "$work/repo"
  cd "$work/repo" || exit 1
  git config user.name Test
  git config user.email test@example.invalid
  printf 'one\n' > app.txt
  git add app.txt
  git commit -qm start
  git remote add origin "$work/remote"
  git push -q origin "$BRANCH_NAME"
  GITHUB_SHA="$(git rev-parse HEAD)"
  export GITHUB_SHA
}
