#!/usr/bin/env bash
# Run the workflow's own commit step after a failed agent (port of
# tamma-desktop #539): a provider-limit stop commits its work as partial and
# pushes it; any other failure commits and pushes nothing.
set -euo pipefail

runner="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

extract_step() {
  awk -v name="$1" '
    $0 == "      - name: " name { step = 1; next }
    step && /^        run: \|$/ { shell = 1; next }
    shell && /^          / { print substr($0, 11); next }
    shell && NF { exit }
  ' "$runner/tamma-agent.yml"
}
extract_step "Commit and push" > "$work/commit"

export TAMMA_DIR=.tamma TASK=implement BRANCH_NAME=tamma/1-test
export ISSUE_NUMBER=1 SESSION_ID=test
export TAMMA_RUN_SCRIPTS_DIR="$runner/scripts"

git init --bare -q "$work/remote"
git init -q -b "$BRANCH_NAME" "$work/repo"
cd "$work/repo"
git config user.name Test
git config user.email test@example.invalid
mkdir -p "$TAMMA_DIR"
printf '/%s/*\n' "$TAMMA_DIR" >> .git/info/exclude
printf 'one\n' > app.txt
git add app.txt
git commit -qm start
git remote add origin "$work/remote"
git push -q origin "$BRANCH_NAME"
start="$(git rev-parse HEAD)"
remote_head() { git --git-dir="$work/remote" rev-parse "$BRANCH_NAME"; }

# Any other failure: nothing committed, nothing pushed.
printf 'two\n' > app.txt
printf 'agent_failed\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(git rev-parse HEAD)" = "$start"
test "$(remote_head)" = "$start"

# No failure-kind file (the script failed before the agent ran): same.
rm "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(remote_head)" = "$start"

# A missing program (port of tamma-desktop #538): the run stopped before its
# checks, so nothing is pushed; the person's answer starts the task again.
printf 'missing_tool\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(git rev-parse HEAD)" = "$start"
test "$(remote_head)" = "$start"
rm "$TAMMA_DIR/failure-kind"

# A provider limit: the work so far is committed as partial and pushed.
printf 'quota_exhausted\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(remote_head)" = "$(git rev-parse HEAD)"
test "$(git rev-parse HEAD^)" = "$start"
git log -1 --format=%s | grep -qxF "tamma(implement): issue #1 (partial: stopped at quota_exhausted)"
test "$(git log -1 --format='%(trailers:key=Tamma-Partial,valueonly)' | head -n1)" = "quota_exhausted"
test "$(git log -1 --format='%(trailers:key=Tamma-Session,valueonly)' | head -n1)" = "test"
partial="$(git rev-parse HEAD)"

# A provider-limit stop with a staged secret file is still blocked.
printf 'quota_exhausted\n' > "$TAMMA_DIR/failure-kind"
printf 'KEY=x\n' > .env
if AGENT_OUTCOME=failure bash "$work/commit" >/dev/null 2>&1; then
  echo "Expected the secret check to block a partial commit" >&2
  exit 1
fi
test "$(remote_head)" = "$partial"
rm .env
rm -f "$TAMMA_DIR/failure-kind"

# The agent asked the person a question (port of tamma-desktop #578): the run ended
# cleanly, and its work is committed as partial and pushed, so the step that runs
# again with the answer continues from it.
printf 'three\n' > app.txt
printf 'waiting_on_person\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(remote_head)" = "$(git rev-parse HEAD)"
test "$(git rev-parse HEAD^)" = "$partial"
git log -1 --format=%s | grep -qxF "tamma(implement): issue #1 (partial: stopped at waiting_on_person)"
partial="$(git rev-parse HEAD)"
rm -f "$TAMMA_DIR/failure-kind"

# A debug fix whose partial work deleted the plan's regression test: nothing pushed.
printf 'test\n' > regression.test.txt
git add regression.test.txt
git commit -qm "add regression test"
git push -q origin "$BRANCH_NAME"
with_test="$(git rev-parse HEAD)"
printf '{"kind":"debug-fix","regressionTestFiles":["regression.test.txt"]}' > "$TAMMA_DIR/plan.json"
rm regression.test.txt
printf 'four\n' > app.txt
printf 'rate_limited\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(git rev-parse HEAD)" = "$with_test"
test "$(remote_head)" = "$with_test"
# The same debug fix with the test kept pushes its partial work.
git checkout -q -- regression.test.txt
AGENT_OUTCOME=failure bash "$work/commit"
test "$(remote_head)" = "$(git rev-parse HEAD)"
test "$(git rev-parse HEAD^)" = "$with_test"
rm -f "$TAMMA_DIR/failure-kind" "$TAMMA_DIR/plan.json"

# A successful agent: the usual commit, no partial marker.
printf 'three\n' > app.txt
AGENT_OUTCOME=success bash "$work/commit"
test "$(remote_head)" = "$(git rev-parse HEAD)"
git log -1 --format=%s | grep -qxF "tamma(implement): issue #1"
test -z "$(git log -1 --format='%(trailers:key=Tamma-Partial,valueonly)' | tr -d '\n')"

echo "Partial push runner tests passed"
