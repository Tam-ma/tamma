#!/usr/bin/env bash
# Tests for red, then green in scripts/run-claude-code.sh (port of tamma-desktop
# #553): a coding run writes its failing tests first (red), then makes them pass
# in a fresh session (green). The runner hashes the tests red wrote, and a run
# whose green changed one fails with nothing pushed.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/red-tests.test.sh
#
# A claude shim on PATH plays the agent. It tells the step from the prompt:
# "Step 1 of 2" is red (applies FAKE_RED), "Step 2 of 2" is green (applies
# FAKE_GREEN, exits with FAKE_EXIT, prints FAKE_STDERR), anything else is a
# single run (applies FAKE_GREEN). It logs each turn's step and arguments, and
# keeps the green prompt. An npm shim makes the CLI install a no-op.

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
cat > "${WORK}/bin/npm" <<'EOF'
#!/usr/bin/env bash
exit 0
EOF
cat > "${WORK}/bin/claude" <<'EOF'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
edit() {
  case "$1" in
    red-test) mkdir -p tests && printf 'test("new", () => { expect(two).toBe(2); });\n' > tests/new.test.js ;;
    red-none) ;;
    red-build) edit red-test; mkdir -p tests/__pycache__ tests/App.Tests/obj && echo 1 > tests/__pycache__/new.pyc && echo 1 > tests/App.Tests/obj/out.json ;;
    rebuild) edit code; echo 2 > tests/__pycache__/new.pyc && echo 2 > tests/App.Tests/obj/out.json ;;
    red-newline) mkdir -p tests && printf 'test("x", () => {});\n' > "tests/a
.test.js" ;;
    code) printf 'export const two = 2;\n' >> src/app.js ;;
    edit-red) printf 'test("weaker", () => {});\n' >> tests/new.test.js ;;
    delete-red) rm -f tests/new.test.js ;;
    crlf-red) sed 's/$/\r/' tests/new.test.js > tests/new.tmp && mv tests/new.tmp tests/new.test.js ;;
    old-test) printf 'test("more", () => {});\n' >> tests/old.test.js ;;
    add-test) printf 'test("extra", () => {});\n' > tests/extra.test.js ;;
    skip-worktree)
      # Stage the original, mark it skip-worktree, then edit: `git add -A` would not see it.
      git add tests/new.test.js && git update-index --skip-worktree tests/new.test.js
      printf 'test("hidden", () => {});\n' >> tests/new.test.js ;;
    commit-restore)
      # Commit an edited test, then put the working tree back.
      cp tests/new.test.js "${TMPDIR:-/tmp}/red-orig.$$"
      printf 'test("committed", () => {});\n' >> tests/new.test.js
      git add -A >/dev/null && git commit -qm sneak >/dev/null
      cp "${TMPDIR:-/tmp}/red-orig.$$" tests/new.test.js && rm -f "${TMPDIR:-/tmp}/red-orig.$$" ;;
  esac
}
case "$prompt" in
  *"Step 1 of 2"*) step=red; edit "${FAKE_RED:-red-test}"; code=0 ;;
  *"Step 2 of 2"*) step=green; printf '%s' "$prompt" > "${FAKE_LOG}.green"; edit "${FAKE_GREEN:-code}"; code="${FAKE_EXIT:-0}" ;;
  *) step=single; edit "${FAKE_GREEN:-code}"; code="${FAKE_EXIT:-0}" ;;
esac
printf '%s %s\n' "$step" "$*" >> "$FAKE_LOG"
[ -z "${FAKE_STDERR:-}" ] || [ "$step" = red ] || printf '%s\n' "$FAKE_STDERR" >&2
printf '{"result":"done","is_error":false,"session_id":"sess-%s","usage":{"input_tokens":1,"output_tokens":1}}\n' "$step"
exit "$code"
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

# A remote whose main has code and an older test (an earlier task's).
git init -q --bare -b main "${WORK}/remote.git"
git init -q -b main "${WORK}/seed"
(
  cd "${WORK}/seed" || exit 1
  git config user.name Test && git config user.email test@example.invalid
  mkdir -p src tests
  printf 'export const one = 1;\n' > src/app.js
  printf 'test("old", () => {});\n' > tests/old.test.js
  git add -A && git commit -q -m base
  git remote add origin "${WORK}/remote.git" && git push -q origin main
)

new_checkout() { # $1 = plan.json (optional)
  rm -rf "${WORK}/repo" "${WORK}/turns" "${WORK}/turns.green"
  git clone -q "${WORK}/remote.git" "${WORK}/repo"
  (
    cd "${WORK}/repo" || exit 1
    git config user.name Test && git config user.email test@example.invalid
    git checkout -q -b tamma/1-test
    mkdir -p .tamma
    echo "Do the task." > .tamma/INSTRUCTIONS.md
    printf '%s' "${1:-{\}}" > .tamma/plan.json
  )
}

run_agent() { # $1 = FAKE_GREEN, $2 = FAKE_EXIT, $3 = task, $4 = FAKE_RED, $5 = FAKE_STDERR
  (cd "${WORK}/repo" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK="${3:-implement}" FAKE_GREEN="$1" FAKE_EXIT="${2:-0}" \
    FAKE_RED="${4:-red-test}" FAKE_STDERR="${5:-}" FAKE_LOG="${WORK}/turns" \
    bash "$RUN" >/dev/null 2>&1)
}

error_text() { cat "${WORK}/repo/.tamma/agent-error.txt" 2>/dev/null || true; }
steps() { cut -d' ' -f1 "${WORK}/turns" 2>/dev/null | tr '\n' ' '; }
expect_edit_refused() { # $1 = exit code, $2 = case name, $3 = the file the error must name
  local code=$1 name=$2 file=$3
  [ "$code" -eq 70 ] || fail "${name}: should exit 70, got ${code}"
  case "$(error_text)" in
    "red-tests-edited: ${file}."*) ;;
    *) fail "${name}: the error should name ${file}, got: $(error_text)" ;;
  esac
}

# 1. A coding run is two turns, red then green; green starts a fresh session
#    (Desktop #522) and its prompt names the tests red wrote.
new_checkout
run_agent code || fail "red then green that changes only code should pass, got: $(error_text)"
[ "$(steps)" = "red green " ] || fail "a coding run should be red then green, got: $(steps)"
grep -q '^green .*--resume' "${WORK}/turns" && fail "green should start a fresh session, not resume red's"
grep -q -- '- tests/new.test.js' "${WORK}/turns.green" 2>/dev/null || fail "the green prompt should list the red test"

# 2. Green edits a red test: the run fails and names it.
new_checkout
run_agent edit-red; expect_edit_refused $? "editing a red test" tests/new.test.js

# 3. Green deletes a red test.
new_checkout
run_agent delete-red; expect_edit_refused $? "deleting a red test" tests/new.test.js

# 4. Line ends alone are not an edit.
new_checkout
run_agent crlf-red || fail "changing only line ends should pass, got: $(error_text)"

# 5. An older test (an earlier task's) and a test green adds are not guarded.
new_checkout
run_agent old-test || fail "green extending an older test should pass, got: $(error_text)"
new_checkout
run_agent add-test || fail "green adding a test should pass, got: $(error_text)"

# 6. Green stops at a provider limit after editing a red test: the edit wins,
#    with no failure kind, so nothing is pushed as partial work.
new_checkout
run_agent edit-red 1 implement red-test "You have hit your usage limit."
expect_edit_refused $? "a stopped green that edited a red test" tests/new.test.js
[ ! -e "${WORK}/repo/.tamma/failure-kind" ] || fail "a run that edited a red test must have no failure kind (no partial push)"

# 7. The same stop without an edit keeps its failure kind.
new_checkout
run_agent code 1 implement red-test "You have hit your usage limit."
[ "$(cat "${WORK}/repo/.tamma/failure-kind" 2>/dev/null)" = "quota_exhausted" ] \
  || fail "a stopped green with no edit should keep its failure kind, got: $(cat "${WORK}/repo/.tamma/failure-kind" 2>/dev/null)"

# 8. Hiding an edit from `git add -A` with skip-worktree is still an edit.
new_checkout
run_agent skip-worktree; expect_edit_refused $? "a skip-worktree edit" tests/new.test.js

# 9. Committing an edit and restoring the working tree is still an edit.
new_checkout
run_agent commit-restore; expect_edit_refused $? "a committed edit" tests/new.test.js

# 10. Red writes no test: green runs with nothing guarded.
new_checkout
run_agent code 0 implement red-none || fail "a run whose red wrote no test should pass, got: $(error_text)"
grep -q 'Step 1 wrote no test file' "${WORK}/turns.green" 2>/dev/null || fail "the green prompt should say red wrote no test"

# 11. A fix run and an infrastructure action are one turn, not guarded.
new_checkout
run_agent edit-red 0 fix red-none || fail "a fix run should pass, got: $(error_text)"
[ "$(steps)" = "single " ] || fail "a fix run should be one turn, got: $(steps)"
new_checkout '{"tammaAction":"implement-infrastructure"}'
run_agent code || fail "an infrastructure run should pass, got: $(error_text)"
[ "$(steps)" = "single " ] || fail "an infrastructure run should be one turn, got: $(steps)"

# 13. Build and cache output under a test folder (a test run rewrites it) is
#     not a red test.
new_checkout
run_agent rebuild 0 implement red-build || fail "rewriting build output in a test folder should pass, got: $(error_text)"
grep -q 'new.pyc\|obj/out.json' "${WORK}/turns.green" 2>/dev/null && fail "the green prompt should not list build output"

# 12. A red test whose name holds a line break cannot be guarded: the run
#     fails before green.
new_checkout
run_agent code 0 implement red-newline
[ $? -eq 70 ] || fail "a red test with a line break in its name should fail the run"
[ "$(steps)" = "red " ] || fail "green should not run when the red tests cannot be listed, got: $(steps)"

# 14. A run that goes on from work pushed as partial (the earlier run stopped to
#     ask the person, or at a provider limit): red's tests in the partial commit
#     are still red's, so green may not edit them.
partial_commit() {
  (
    cd "${WORK}/repo" || exit 1
    mkdir -p tests
    printf 'test("new", () => { expect(two).toBe(2); });\n' > tests/new.test.js
    git add tests/new.test.js && git commit -q -m "tamma(implement): issue #1 (partial: stopped at waiting_on_person)" \
      -m "Tamma-Session: s1
Tamma-Partial: waiting_on_person"
  )
}
new_checkout
partial_commit
run_agent code 0 implement red-none || fail "going on from partial work should pass, got: $(error_text)"
grep -q -- '- tests/new.test.js' "${WORK}/turns.green" 2>/dev/null || fail "the green prompt should list the red test from the partial commit"
new_checkout
partial_commit
run_agent edit-red 0 implement red-none; expect_edit_refused $? "editing a red test from the partial commit" tests/new.test.js

if [ "$failures" -ne 0 ]; then
  echo "${failures} red/green check(s) failed"
  exit 1
fi
echo "red/green: all checks passed"
