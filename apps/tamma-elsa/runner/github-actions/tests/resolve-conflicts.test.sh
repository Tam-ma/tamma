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
  git commit -qam base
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

# A conflict marker in another file, then in the file itself.
resolve "base and branch" resolved
printf '%s\n' '<<<<<<< HEAD' 'branch' '=======' 'base' '>>>>>>> main' > src/other.txt
finish_run success
refused "conflict markers"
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

resolve "base and branch" resolved
finish_run success
test "$(result .success)" = true
new="$(remote_head)"
test "$(result .commit_sha)" = "$new"
test "$(git --git-dir="$work/remote" rev-parse "$new^1" "$new^2" | tr '\n' ' ')" = "$old_head $GITHUB_SHA "
test "$(git --git-dir="$work/remote" show "$new:$file")" = "base and branch"

# A queued run finds the base already merged: nothing to do, and that is a success.
git merge --abort
git fetch -q origin
git checkout -q -f "$new"
start_run
test -e "$TAMMA_DIR/sync-up-to-date"
finish_run success
test "$(remote_head)" = "$new"
test "$(result .success)" = true
echo "Conflict resolution runner tests passed"
