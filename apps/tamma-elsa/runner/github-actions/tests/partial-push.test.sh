#!/usr/bin/env bash
# What reaches the branch after a failed agent (port of tamma-desktop #539): a
# provider-limit stop is committed as partial and pushed; any other failure
# commits and pushes nothing.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=two-jobs.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/two-jobs.sh"
trap 'echo "partial-push failed at line $LINENO" >&2' ERR
new_branch
start="$(git rev-parse HEAD)"

stopped() { # <failure kind or empty> <new text of app.txt>
  start_run
  printf '%s\n' "$2" > app.txt
  printf 'Stopped here.' > "$TAMMA_DIR/agent-error.txt"
  if [ -n "$1" ]; then printf '%s\n' "$1" > "$TAMMA_DIR/failure-kind"; fi
  finish_run failure
}
next_run() { git fetch -q origin && git checkout -q -f -B "$BRANCH_NAME" "origin/$BRANCH_NAME"; }

# Any other failure, no failure-kind file (the script failed before the agent ran)
# and a missing program (port of tamma-desktop #538): nothing pushed.
for kind in agent_failed "" missing_tool; do
  stopped "$kind" two
  test "$(remote_head)" = "$start"
  test "$(result '[.success, .failure_kind // "", .files_changed, .error_message] | tojson')" = "[false,\"$kind\",[],\"Stopped here.\"]"
  next_run
done

# A provider limit: the work so far is committed as partial and pushed. The run
# still counts as failed.
stopped quota_exhausted two
partial="$(remote_head)"
test "$(git --git-dir="$work/remote" rev-parse "$partial^")" = "$start"
log() { git --git-dir="$work/remote" log -1 --format="$1" "$BRANCH_NAME"; }
test "$(log %s)" = "tamma(implement): issue #1 (partial: stopped at quota_exhausted)"
test "$(log '%(trailers:key=Tamma-Partial,valueonly)' | head -n1)" = quota_exhausted
test "$(log '%(trailers:key=Tamma-Session,valueonly)' | head -n1)" = test
test "$(result '[.success, .failure_kind, .commit_sha, .files_changed, .error_message, .hygiene.workflow_outcome] | tojson')" \
  = "[false,\"quota_exhausted\",\"$partial\",[\"app.txt\"],\"Stopped here.\",\"pushed\"]"
next_run

# With a staged secret file nothing is pushed, and nothing of it is handed over.
start_run
printf 'KEY=x\n' > .env
printf 'quota_exhausted\n' > "$TAMMA_DIR/failure-kind"
finish_run failure
test "$(remote_head)" = "$partial"
test ! -e "$RUNNER_TEMP/tamma-handover/changes.patch"
case "$(result .error_message)" in "blocked-secret: 1 staged file(s)"*) ;; *) false ;; esac
git rm -q --cached .env; rm .env
next_run

# The agent asked the person a question (port of tamma-desktop #578): its work is
# pushed as partial, so the step that runs again with the answer goes on from it.
stopped waiting_on_person three
test "$(git --git-dir="$work/remote" rev-parse "$BRANCH_NAME^")" = "$partial"
test "$(log %s)" = "tamma(implement): issue #1 (partial: stopped at waiting_on_person)"
next_run

# The agent's job did not end well after such a stop: nothing pushed.
before="$(remote_head)"
start_run
printf 'half\n' > app.txt
printf 'rate_limited\n' > "$TAMMA_DIR/failure-kind"
finish_run failure cancelled
test "$(remote_head)" = "$before"
test "$(result .success)" = false
next_run

# A debug fix whose partial work deleted the plan's regression test: nothing pushed.
printf 'test\n' > regression.test.txt
git add regression.test.txt
git commit -qm "add regression test"
git push -q origin "$BRANCH_NAME"
with_test="$(remote_head)"
plan '{"kind":"debug-fix","regressionTestFiles":["regression.test.txt"]}'
start_run
rm regression.test.txt
printf 'four\n' > app.txt
printf 'rate_limited\n' > "$TAMMA_DIR/failure-kind"
finish_run failure
test "$(remote_head)" = "$with_test"
case "$(result .error_message)" in *"The partial work was not pushed.") ;; *) false ;; esac
next_run
# With the test kept, its partial work is pushed.
stopped rate_limited four
test "$(git --git-dir="$work/remote" rev-parse "$BRANCH_NAME^")" = "$with_test"
next_run
plan '{}'

# A successful agent: the usual commit, no partial marker.
start_run
printf 'five\n' > app.txt
finish_run success
test "$(log %s)" = "tamma(implement): issue #1"
test -z "$(log '%(trailers:key=Tamma-Partial,valueonly)' | tr -d '\n')"
test "$(result .success)" = true

echo "Partial push runner tests passed"
