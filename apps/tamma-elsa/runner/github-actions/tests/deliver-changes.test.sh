#!/usr/bin/env bash
# The two jobs with a scripted agent: what the agent's job can reach, what the
# delivery job pushes, and that no report of the agent makes a run pass.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/deliver-changes.test.sh
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=two-jobs.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/two-jobs.sh"
trap 'echo "deliver-changes failed at line $LINENO" >&2; [ ! -f "$RESULT" ] || jq -c "del(.agent_log_summary)" "$RESULT" >&2' ERR
new_branch
# Like GitHub: only a push that carries the write token is taken.
# shellcheck disable=SC2016
printf '#!/bin/sh\n[ "${GH_TOKEN:-}" = made-up-write-token ] || { echo "no write access" >&2; exit 1; }\n' \
  > "$work/remote/hooks/pre-receive"
chmod +x "$work/remote/hooks/pre-receive"
in_remote() { git --git-dir="$work/remote" "$@"; }
next_run() { git fetch -q origin && git checkout -q -f -B "$BRANCH_NAME" "origin/$BRANCH_NAME" && git clean -qfd; }
handover() { # <agent-report.json>: a handover made by hand, with no changes
  rm -rf "$RUNNER_TEMP/tamma-handover"
  mkdir -p "$RUNNER_TEMP/tamma-handover"
  printf '%s' "$1" > "$RUNNER_TEMP/tamma-handover/agent-report.json"
  : > "$RUNNER_TEMP/tamma-handover/changes.patch"
}
refused() { # <words of the error>: nothing pushed, not a success
  test "$(remote_head)" = "$before"
  test "$(result .success)" = false
  test "$(result '.files_changed | length')" = 0
  case "$(result .error_message)" in *"$1"*) ;; *) echo "error: $(result .error_message)" >&2; false ;; esac
}

# ── The workflow file: the agent's job has a read-only token and nothing else. ──
job() { awk -v j="  $1:" '$0 == j { on = 1; print; next } on && /^  [a-z]/ { exit } on' "$runner/tamma-agent.yml" | grep -v '^ *#'; }
job tamma-agent > "$work/agent-job"
job tamma-deliver > "$work/deliver-job"
test "$(awk '/^    permissions:/ { on = 1; next } on && /^      / { print; next } on { exit }' "$work/agent-job")" = "      contents: read"
# The security scan runs in place of the agent and reads with its read-only token.
# The report step gets that token for a scan only, to remove its value from the report.
# shellcheck disable=SC2016
awk '/^      - name: / { scan = ($0 == "      - name: Run security scan") } !scan' "$work/agent-job" \
  | grep -vxF "          GH_TOKEN: \${{ inputs.task == 'security-scan' && github.token || '' }}" > "$work/agent-steps"
grep -qF "if: inputs.task != 'security-scan'" "$work/agent-steps"
if grep -nE 'github\.token|GITHUB_TOKEN|GH_TOKEN|id-token|: write' "$work/agent-steps"; then
  echo "The agent's job must not hold a GitHub token or a write permission." >&2
  false
fi
for name in agent deliver; do
  test "$(grep -c 'uses: actions/checkout@' "$work/$name-job")" = 1
  test "$(grep -c 'persist-credentials: false' "$work/$name-job")" = 1
done
# The delivery job takes its scripts from the default branch and gets no model key.
# shellcheck disable=SC2016
grep -qF 'ref: ${{ github.event.repository.default_branch }}' "$work/deliver-job"
if grep -n 'secrets\.' "$work/deliver-job"; then echo "The delivery job needs no secret." >&2; false; fi

# ── A scripted agent looks for a way to push, then changes files. ──
before="$(remote_head)"
start_run
{
  env | grep -iE '^(GH_|GITHUB_TOKEN|ACTIONS_ID_TOKEN|ACTIONS_RUNTIME_TOKEN)|made-up-write-token' || true
  git config --local --get-regexp 'extraheader|credential|insteadof' || true
  grep -rl 'made-up-write-token' .git "$TAMMA_DIR" "$RUNNER_TEMP" || true
} > "$work/found"
test ! -s "$work/found"
printf 'pushed by the agent\n' > app.txt
git -c user.name=Agent commit -qam "the agent's own commit"
if git push -q origin "HEAD:$BRANCH_NAME" 2>/dev/null; then echo "The agent could push." >&2; false; fi
test "$(remote_head)" = "$before"
printf 'two\n' > app.txt
mkdir -p "src/a dir"
printf '#!/bin/sh\necho hi\n' > "src/a dir/tool.sh"
chmod +x "src/a dir/tool.sh"
printf '\000\001\002' > data.bin
ln -s app.txt link
finish_run success

# A normal run delivers the commit and the result.
new="$(remote_head)"
test "$new" != "$before"
test "$(in_remote rev-parse "$new^")" = "$before"
test "$(in_remote log -1 --format='%an|%cn|%s' "$new")" = "tamma-agent[bot]|tamma-agent[bot]|tamma(implement): issue #1"
test "$(in_remote show "$new:app.txt")" = two
test "$(in_remote ls-tree -r "$new" | awk '{print $1}' | sort | uniq -c | tr -s ' ' | tr '\n' ';')" = " 2 100644; 1 100755; 1 120000;"
test "$(result '[.success, .commit_sha, .error_message, .hygiene.workflow_outcome] | tojson')" = "[true,\"$new\",null,\"pushed\"]"
test "$(result '.files_changed | sort | tojson')" = '["app.txt","data.bin","link","src/a dir/tool.sh"]'
test "$(result '[.task, .issue_number, .branch_name, .tamma_session_id, .agent_provider] | tojson')" = '["implement",1,"tamma/1-test","test","mock"]'
next_run
before="$new"

# ── A false success report does not make a step pass. ──
claim='{"success":true,"commit_sha":"1111111111111111111111111111111111111111","files_changed":["made-up.txt"],"pr_number":99,"branch_name":"other","task":"review","error_message":null}'
start_run
printf '%s' "$claim" > "$TAMMA_DIR/result.json"
printf '%s' "$claim" > "$TAMMA_DIR/handover/agent-report.json"
printf 'false\n' > app.txt
finish_run failure
refused "Agent step outcome: failure."
# Also when the report itself was forged, whatever ended the job.
handover "$claim"
for ended in "failure success" "failure failure" "cancelled cancelled" " failure" "success failure" "success cancelled" "skipped success"; do
  # shellcheck disable=SC2086
  deliver_run "${ended% *}" "${ended#* }"
  refused ""
done
# When the job did succeed, the facts still come from Git: no commit, no files.
deliver_run success success
test "$(result '[.success, .commit_sha, .files_changed, .pr_number, .branch_name, .task] | tojson')" \
  = "[true,\"$before\",[],null,\"$BRANCH_NAME\",\"implement\"]"
next_run

# ── A cancelled or timed-out job, and one that handed nothing over, still report. ──
start_run
printf 'half\n' > app.txt
finish_run cancelled cancelled
refused "cancelled"
rm -rf "$RUNNER_TEMP/tamma-handover"
deliver_run cancelled cancelled
refused "The agent job was cancelled or ran out of time."
deliver_run "" failure
refused "The agent did not run"
deliver_run success success
refused "no readable report"
handover '{"success":true}'
rm "$RUNNER_TEMP/tamma-handover/changes.patch"
deliver_run success success
refused "did not hand over its changes"
handover 'not json'
deliver_run success success
refused "no readable report"
handover '{"success":true}{"success":true}'
deliver_run success success
refused "no readable report"
next_run

# ── A patch made by hand: checked again, and none of it runs. ──
start_run
patch_of() { # <path>: a patch that adds a file at that path
  handover '{"success":true}'
  printf 'diff --git a/%s b/%s\nnew file mode 100755\n--- /dev/null\n+++ b/%s\n@@ -0,0 +1 @@\n+touch %s\n' \
    "$1" "$1" "$1" "$work/ran" > "$RUNNER_TEMP/tamma-handover/changes.patch"
}
patch_of .env
deliver_run success success
refused "blocked-secret: 1 staged file(s)"
test "$(result '[.hygiene.outcome, .agent_log_summary] | tojson')" = '["secret-staged",null]'
for path in .git/hooks/post-commit ../outside; do
  patch_of "$path"
  deliver_run success success
  refused "do not apply"
done
test ! -e "$work/ran"
# Attributes that name a program are only data here.
printf '* filter=run diff=run merge=run\n' > .gitattributes
git config filter.run.clean cat
printf 'three\n' > app.txt
finish_run success
test "$(result .success)" = true
test "$(in_remote show "$(remote_head):app.txt")" = three
next_run
before="$(remote_head)"

# ── The branch moved during the run: nothing pushed. ──
start_run
printf 'mine\n' > app.txt
moved="$(GIT_AUTHOR_NAME=P GIT_AUTHOR_EMAIL=p@example.invalid GIT_COMMITTER_NAME=P GIT_COMMITTER_EMAIL=p@example.invalid \
  in_remote commit-tree "$before^{tree}" -p "$before" -m "a person's commit")"
in_remote update-ref "refs/heads/$BRANCH_NAME" "$moved"
finish_run success
before="$moved"
refused "moved on the remote"
next_run

# ── A review and a scan: the verdict counts only for the commit it ran on. ──
start_run
base="$(output base_sha)"
TASK=review
handover '{"success":true,"review":{"verdict":"approve"}}'
deliver_run success success
test "$(result '[.success, .review.verdict, .commit_sha] | tojson')" = "[true,\"approve\",\"$base\"]"
handover '{"success":true}'
deliver_run success success
refused "The review produced no verdict."
handover '{"success":true,"review":{"verdict":"approve"}}'
deliver_run failure success
refused ""
test "$(result .review)" = null
TASK=security-scan
handover "{\"success\":true,\"security_scan\":{\"head_sha\":\"$base\"}}"
deliver_run success success
test "$(result '[.success, .security_scan.head_sha] | tojson')" = "[true,\"$base\"]"
handover '{"success":true,"security_scan":{"head_sha":"1111111111111111111111111111111111111111"}}'
deliver_run success success
refused "not for the commit this run checked out"
TASK=review
handover '{"success":true,"review":{"verdict":"approve"}}'
# shellcheck disable=SC2034  # read by deliver_run
DELIVERY_REMOTE="$work/no-such-remote"
deliver_run success success
refused "Could not confirm"
unset DELIVERY_REMOTE
TASK=implement

# ── The default branch has another runner version: a result says so. ──
echo '# edited' >> "$work/delivery/.github/tamma/scripts/deliver-changes.sh"
deliver_run success success
refused "does not match"

echo "Delivery runner tests passed"
