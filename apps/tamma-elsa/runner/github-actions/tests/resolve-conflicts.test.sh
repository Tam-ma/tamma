#!/usr/bin/env bash
# Run the workflow's own prepare and commit steps against real merge conflicts.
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

extract_step "Prepare workspace" > "$work/prepare"
extract_step "Commit and push" > "$work/commit"
chmod +x "$work/prepare" "$work/commit"

export TAMMA_DIR=.tamma TASK=resolve-conflicts BRANCH_NAME=tamma/1-test
export GITHUB_REF_NAME=main ISSUE_NUMBER=1 SESSION_ID=test AGENT_OUTCOME=success
export GITHUB_EVENT_PATH="$work/event.json"
jq -n --arg plan '{"baseBranch":"main"}' '{inputs: {plan_json: $plan}}' > "$GITHUB_EVENT_PATH"
export TAMMA_RUN_SCRIPTS_DIR="$runner/scripts"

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
  if bash "$work/prepare"; then
    echo "Expected the prepare step to stop on $path" >&2
    exit 1
  fi
  grep -q 'A person must resolve' "$TAMMA_DIR/agent-error.txt"
done

make_conflict "$work/source" "src/source file.txt"
git init --bare -q "$work/remote"
git remote add origin "$work/remote"
git push -q origin "$BRANCH_NAME"
old_head="$(git rev-parse HEAD)"
bash "$work/prepare"
printf 'base and branch\n' > "src/source file.txt"
printf '%s\n' '<<<<<<< HEAD' 'branch' '=======' 'base' '>>>>>>> main' > src/other.txt
if bash "$work/commit"; then
  echo "Expected conflict markers in an additional staged file to block the commit" >&2
  exit 1
fi
test "$(git rev-parse HEAD)" = "$old_head"
test "$(git --git-dir="$work/remote" rev-parse "$BRANCH_NAME")" = "$old_head"
grep -q 'conflict markers' "$TAMMA_DIR/agent-error.txt"

git rm -f src/other.txt
rm "$TAMMA_DIR/agent-error.txt"

# A conflict resolution stopped by a provider limit is never pushed, even
# though other tasks push their partial work.
printf 'quota_exhausted\n' > "$TAMMA_DIR/failure-kind"
AGENT_OUTCOME=failure bash "$work/commit"
test "$(git rev-parse HEAD)" = "$old_head"
test "$(git --git-dir="$work/remote" rev-parse "$BRANCH_NAME")" = "$old_head"
rm "$TAMMA_DIR/failure-kind"

bash "$work/commit"
test "$(git rev-parse HEAD^2)" = "$GITHUB_SHA"
test "$(git --git-dir="$work/remote" rev-parse "$BRANCH_NAME")" = "$(git rev-parse HEAD)"
echo "Conflict resolution runner tests passed"
