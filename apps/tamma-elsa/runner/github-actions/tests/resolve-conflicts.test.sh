#!/usr/bin/env bash
# Run both jobs' own steps against real merge conflicts.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=two-jobs.sh
. "$(dirname -- "${BASH_SOURCE[0]}")/two-jobs.sh"
trap 'echo "resolve-conflicts failed at line $LINENO" >&2' ERR
export TASK=resolve-conflicts
plan '{"baseBranch":"main"}'

make_conflict() {
  git init -q -b main "$1"
  cd "$1"
  git config user.name Test
  git config user.email test@example.invalid
  mkdir -p "$(dirname "$2")"
  printf 'original\n' > "$2"
  git add .
  git commit -qm original
  git branch "$BRANCH_NAME"
  printf 'base\n' > "$2"
  mkdir -p db/migrations
  printf 'from the base\n' | tee base-only.txt > db/migrations/2.sql
  git add .
  git commit -qm base
  GITHUB_SHA="$(git rev-parse HEAD)"
  export GITHUB_SHA
  git switch -q "$BRANCH_NAME"
  printf 'branch\n' > "$2"
  git commit -qam branch
}

for path in db/migrations/change.sql .github/workflows/ci.yml; do
  make_conflict "$(mktemp -d "$work/protected.XXXXXX")" "$path"
  if start_run; then
    echo "Expected the prepare step to stop on $path" >&2
    exit 1
  fi
  grep -q 'A person must resolve' "$TAMMA_DIR/agent-error.txt"
done

file="src/source file.txt"
make_conflict "$work/source" "$file"
git init --bare -q "$work/remote"
git remote add origin "$work/remote"
git push -q origin main "$BRANCH_NAME"
old_head="$(git rev-parse HEAD)"

resolve() { # <text of the conflicted file> <reported status>
  git merge --abort 2>/dev/null || true
  git checkout -q -f "$old_head"
  git clean -qfd
  start_run
  printf '%s\n' "$1" > "$file"
  jq -n --arg p "$file" --arg s "$2" '{files: [{path: $p, status: $s}]}' > "$TAMMA_DIR/conflicts.json"
}
refused() { # <words of the error>
  test "$(remote_head)" = "$old_head"
  test "$(result .success)" = false
  case "$(result .error_message)" in *"$1"*) ;; *) echo "error: $(result .error_message)" >&2; false ;; esac
}

# Only the conflicted file may differ from the merge the delivery job makes itself.
resolve "base and branch" resolved
printf 'new\n' > src/other.txt
finish_run success
refused "the resolution changes src/other.txt, which has no conflict"
resolve "base and branch" resolved
printf 'edited\n' > base-only.txt
finish_run success
refused "the resolution changes base-only.txt"
resolve "base and branch" resolved
rm base-only.txt
finish_run success
refused "the resolution changes base-only.txt"
resolve "base and branch" resolved
printf 'edited\n' > db/migrations/2.sql
finish_run success
refused "the resolution changes db/migrations/2.sql"

# A conflict marker in the file itself.
resolve "$(printf '<<<<<<< HEAD\nbranch')" resolved
finish_run success
refused "conflict markers"

# The conflicted file is not reported as resolved: the second job works out the
# conflicts itself, so an agent step that says success does not help.
resolve "base and branch" unsure
finish_run success
refused "unsure: "

# A resolution stopped by a provider limit is never pushed, even though other
# tasks push their partial work.
resolve "base and branch" resolved
printf 'quota_exhausted\n' > "$TAMMA_DIR/failure-kind"
finish_run failure
refused "failure"

# Nor when the delivery job is handed the changes all the same.
resolve "base and branch" resolved
finish_run success > /dev/null
delivered="$(remote_head)"
git --git-dir="$work/remote" update-ref "refs/heads/$BRANCH_NAME" "$old_head"
printf '{"success":false,"failure_kind":"quota_exhausted","error_message":"stopped","conflicts":[{"path":"%s","status":"resolved"}]}' "$file" \
  > "$RUNNER_TEMP/tamma-handover/agent-report.json"
deliver_run failure success
refused "stopped"
test "$delivered" != "$old_head"

# GitHub refuses the merge of two versions of a workflow file: the error says so.
# shellcheck disable=SC2016  # GitHub's own words
printf '#!/bin/sh\necho "refusing to allow a GitHub App to create or update workflow \`.github/workflows/ci.yml\` without \`workflows\` permission" >&2\nexit 1\n' \
  > "$work/remote/hooks/pre-receive"
chmod +x "$work/remote/hooks/pre-receive"
resolve "base and branch" resolved
finish_run success
refused "the merge makes a new version of a file in .github/workflows"
rm "$work/remote/hooks/pre-receive"

resolve "base and branch" resolved
finish_run success
test "$(result .success)" = true
new="$(remote_head)"
test "$(result .commit_sha)" = "$new"
test "$(git --git-dir="$work/remote" rev-parse "$new^1" "$new^2" | tr '\n' ' ')" = "$old_head $GITHUB_SHA "
test "$(git --git-dir="$work/remote" show "$new:$file")" = "base and branch"

# The delivery job alone runs again: the same result.
facts='[.success, .commit_sha, .files_changed, .error_message] | tojson'
first="$(result "$facts")"
deliver_run success success
test "$(result "$facts")" = "$first"
test "$(remote_head)" = "$new"

# A queued run finds the base already merged: nothing to do, and that is a success.
git merge --abort
git fetch -q origin
git checkout -q -f "$new"
start_run
test -e "$TAMMA_DIR/sync-up-to-date"
finish_run success
test "$(remote_head)" = "$new"
test "$(result .success)" = true

# The delivery job refuses a conflict that is a person's, whatever it is handed.
for path in db/migrations/change.sql .github/workflows/ci.yml infra/main.tf; do
  other="$(mktemp -d "$work/person.XXXXXX")"
  make_conflict "$other/repo" "$path"
  git init --bare -q "$other/remote"
  git push -q "$other/remote" main "$BRANCH_NAME"
  printf 'base_sha=%s\n' "$(git rev-parse HEAD)" > "$GITHUB_OUTPUT"
  git merge -q --no-commit "$GITHUB_SHA" > /dev/null 2>&1 || true
  printf 'both\n' > "$path"
  git add -A
  rm -rf "$RUNNER_TEMP/tamma-handover"
  mkdir -p "$RUNNER_TEMP/tamma-handover"
  git diff --cached --binary --full-index --no-renames HEAD > "$RUNNER_TEMP/tamma-handover/changes.patch"
  jq -n --arg p "$path" '{success: true, conflicts: [{path: $p, status: "resolved"}]}' > "$RUNNER_TEMP/tamma-handover/agent-report.json"
  DELIVERY_REMOTE="$other/remote" deliver_run success success
  test "$(result .success)" = false
  case "$(result .error_message)" in "A person must resolve the conflict in "*) ;; *) echo "error: $(result .error_message)" >&2; false ;; esac
  test "$(git --git-dir="$other/remote" rev-parse "$BRANCH_NAME")" = "$(output base_sha)"
done
echo "Conflict resolution runner tests passed"
