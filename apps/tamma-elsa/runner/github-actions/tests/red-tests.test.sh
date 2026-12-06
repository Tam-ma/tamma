#!/usr/bin/env bash
# Tests for the red-test guard in scripts/run-claude-code.sh (port of
# tamma-desktop #553): the tests the branch wrote before a coding run are hashed
# by the runner, and a run that changed them fails with nothing pushed.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/red-tests.test.sh
#
# A claude shim on PATH plays the agent: it applies the edit named in FAKE_EDIT
# and exits with FAKE_EXIT. An npm shim makes the CLI install a no-op.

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
cat > /dev/null
case "${FAKE_EDIT:-}" in
  append-red) printf 'test("changed", () => {});\n' >> tests/new.test.js ;;
  delete-red) rm -f tests/old.test.js ;;
  crlf-red) sed 's/$/\r/' tests/new.test.js > tests/new.tmp && mv tests/new.tmp tests/new.test.js ;;
  code-only) printf 'export const two = 2;\n' >> src/app.js ;;
  new-test) printf 'test("extra", () => {});\n' > tests/extra.test.js ;;
  base-test) printf 'test("more", () => {});\n' >> tests/base.test.js ;;
esac
printf '{"result":"done","is_error":false,"usage":{"input_tokens":1,"output_tokens":1}}\n'
exit "${FAKE_EXIT:-0}"
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

# A remote whose main has one old test; the branch adds a test and changes the
# old one (both are red tests), changes code, and leaves base.test.js alone.
git init -q --bare "${WORK}/remote.git"
git init -q -b main "${WORK}/seed"
(
  cd "${WORK}/seed" || exit 1
  git config user.name Test && git config user.email test@example.invalid
  mkdir -p src tests
  printf 'export const one = 1;\n' > src/app.js
  printf 'test("old", () => {});\n' > tests/old.test.js
  printf 'test("base", () => {});\n' > tests/base.test.js
  git add -A && git commit -q -m base
  git remote add origin "${WORK}/remote.git" && git push -q origin main
)

new_checkout() {
  rm -rf "${WORK}/repo"
  git clone -q "${WORK}/remote.git" "${WORK}/repo"
  (
    cd "${WORK}/repo" || exit 1
    git config user.name Test && git config user.email test@example.invalid
    git checkout -q -b tamma/1-test
    printf 'test("new", () => {});\n' > tests/new.test.js
    printf 'test("old", () => { expect(1).toBe(1); });\n' > tests/old.test.js
    printf 'export const one = 1; // touched\n' > src/app.js
    git add -A && git commit -q -m "red tests"
    mkdir -p .tamma
    echo "Do the task." > .tamma/INSTRUCTIONS.md
    printf '%s' "${1:-{\}}" > .tamma/plan.json
  )
}

run_agent() { # $1 = FAKE_EDIT, $2 = FAKE_EXIT, $3 = task
  (cd "${WORK}/repo" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    ANTHROPIC_API_KEY=test-key TAMMA_TASK="${3:-implement}" FAKE_EDIT="$1" FAKE_EXIT="${2:-0}" \
    bash "$RUN" >/dev/null 2>&1)
}

error_text() { cat "${WORK}/repo/.tamma/agent-error.txt" 2>/dev/null || true; }

# 1. The guarded files are the test files the branch changed, not code and not
#    tests it left alone.
new_checkout
listed="$(cd "${WORK}/repo" && TAMMA_DIR=.tamma bash "$RUN" --red-tests | sed 's/^[0-9a-f]*  //')"
[ "$listed" = "$(printf 'tests/new.test.js\ntests/old.test.js')" ] \
  || fail "the red tests should be tests/new.test.js and tests/old.test.js, got: ${listed}"

# 2. A run that changes only code passes.
new_checkout
run_agent code-only || fail "a run that changes only code should pass"

# 3. A run that edits a red test fails and names it.
new_checkout
run_agent append-red
[ $? -eq 70 ] || fail "a run that edits a red test should exit 70"
case "$(error_text)" in
  "red-tests-edited: tests/new.test.js."*) ;;
  *) fail "the error should name the edited red test, got: $(error_text)" ;;
esac

# 4. A run that deletes a red test fails.
new_checkout
run_agent delete-red
[ $? -eq 70 ] || fail "a run that deletes a red test should exit 70"
case "$(error_text)" in *"tests/old.test.js"*) ;; *) fail "the error should name the deleted red test" ;; esac

# 5. Line ends alone are not an edit.
new_checkout
run_agent crlf-red || fail "changing only line ends should pass, got: $(error_text)"

# 6. A new test file, and a test file the branch never touched, are not red tests.
new_checkout
run_agent new-test || fail "adding a test file should pass, got: $(error_text)"
new_checkout
run_agent base-test || fail "editing a test the branch did not write should pass, got: $(error_text)"

# 7. A run that stopped (a provider limit, say) after editing a red test still
#    fails on the edit, with no failure kind, so nothing is pushed as partial.
new_checkout
run_agent append-red 1
[ $? -eq 70 ] || fail "a stopped run that edited a red test should exit 70"
case "$(error_text)" in "red-tests-edited:"*) ;; *) fail "a stopped run should report the edit, got: $(error_text)" ;; esac
[ ! -e "${WORK}/repo/.tamma/failure-kind" ] || fail "a run that edited a red test must have no failure kind (no partial push)"

# 8. A fix run (review or acceptance rework, a debugging fix) is not guarded:
#    changing a test can be what it was asked to do.
new_checkout
run_agent append-red 0 fix || fail "a fix run should not be guarded, got: $(error_text)"

# 9. No base branch on origin: the run fails closed before the agent runs.
new_checkout '{"baseBranch":"no-such-branch"}'
run_agent code-only
[ $? -eq 70 ] || fail "a run with no base should fail"
case "$(error_text)" in *"base commit"*) ;; *) fail "the error should say the base is missing, got: $(error_text)" ;; esac

if [ "$failures" -ne 0 ]; then
  echo "${failures} red-test guard check(s) failed"
  exit 1
fi
echo "red-test guard: all checks passed"
