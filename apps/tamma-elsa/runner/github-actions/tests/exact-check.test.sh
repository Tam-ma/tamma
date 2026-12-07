#!/usr/bin/env bash
# Tests for the exact-string check in scripts/run-claude-code.sh (port of
# tamma-desktop #574, round 5): in final acceptance's verify run, a string the
# request asks the program to show is proven only when changing its literal in
# the added code makes a passing test fail, at each of three points.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/exact-check.test.sh
#
# The project's "test runner" (run-tests.sh) reads each tests/*.test.js line
# "<name>|<text>": the test passes when src/app.js contains <text>. A test with
# the whole string is exact; one with part of it is loose. The claude shim plays
# the verifier: it approves and keeps the prompt.

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
cat > "${WORK}/bin/claude" <<'EOF'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
cat > "$FAKE_PROMPT"
verdict='{"issues":[],"summary":{"decision":"APPROVE","text":"ok","filesReviewed":1,"issuesBySeverity":{"critical":0,"major":0,"minor":0,"style":0}}}'
jq -cn --arg v "$verdict" '{result: $v, is_error: false, session_id: "s1", usage: {input_tokens: 1, output_tokens: 1}}'
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

STRING='Moved to 10:00'
DEFAULT_CONFIG='{"testCommand":"bash run-tests.sh","testReport":"jest-json"}'

# $1 = the added code (src/app.js lines), $2 = the tests (lines), $3 = config.json
new_review() {
  rm -rf "${WORK}/remote.git" "${WORK}/seed" "${WORK}/p" "${WORK}/tmp/"*
  git init -q --bare -b main "${WORK}/remote.git"
  git init -q -b main "${WORK}/seed"
  (
    cd "${WORK}/seed" || exit 1
    git config user.name Test && git config user.email test@example.invalid
    mkdir -p src tests .tamma
    echo 'export const one = 1;' > src/app.js
    echo 'keeps one|one' > tests/old.test.js
    cat > run-tests.sh <<'EOS'
rows=""
for f in tests/*.test.js; do
  while IFS='|' read -r name text; do
    [ -n "$name" ] || continue
    if [ -z "${FAIL_ALL:-}" ] && grep -qF -- "$text" src/app.js; then st=passed; else st=failed; fi
    rows="${rows}${f}	${name}	${st}"$'\n'
  done < "$f"
done
printf '%s' "$rows" | jq -R -s 'split("\n") | map(select(length > 0) | split("\t"))
  | group_by(.[0]) | {testResults: map({name: .[0][0], assertionResults: map({fullName: .[1], status: .[2]})})}' > "$TAMMA_TEST_REPORT"
EOS
    printf '%s\n' "${3:-$DEFAULT_CONFIG}" > .tamma/config.json
    git add -A && git commit -qm base
    git remote add origin "${WORK}/remote.git" && git push -q origin main
    git checkout -q -b tamma/1-test
    printf '%s\n' "$1" >> src/app.js
    printf '%s\n' "$2" > tests/app.test.js
    git add -A && git commit -qm change && git push -q origin tamma/1-test
  )
  git clone -q "${WORK}/remote.git" "${WORK}/p"
  (
    cd "${WORK}/p" || exit 1
    git checkout -q tamma/1-test
    printf '/.tamma/*\n!/.tamma/config.json\n' >> .git/info/exclude
    echo "Review the change." > .tamma/INSTRUCTIONS.md
    git rev-parse HEAD > .tamma/base-sha
  )
}

run_review() { # $1 = plan.json
  printf '%s' "$1" > "${WORK}/p/.tamma/plan.json"
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    ANTHROPIC_API_KEY=test-key TAMMA_TASK=review FAKE_PROMPT="${WORK}/prompt" bash "$RUN" >/dev/null 2>&1) || return 1
  # tamma-agent.yml "Check exact strings": the same script, after the result, no secret in the environment.
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    bash "$RUN" --exact-check >/dev/null 2>&1)
}
plan_for() { # $1 = the string, $2 = the base branch (default main)
  jq -cn --arg s "$1" --arg b "${2:-main}" '{baseBranch: $b, exactStrings: [{id: "ASK-1.1", item: "ASK-1", text: $s}]}'
}
check() { # $1 = name, $2 = jq expression over the check's list
  jq -e "(.ms | type == \"number\" and . >= 0) and (.exact_check | $2)" "${WORK}/tmp/tamma-exact-check.json" >/dev/null 2>&1 \
    || fail "$1: got $(cat "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
}
error_text() { cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null || true; }

# 1. A test that checks the whole string: every change at every point fails it.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING")" || fail "a review with an exact string should pass, got: $(error_text)"
check "proven" '.[0].id == "ASK-1.1" and .[0].outcome == "proven" and .[0].places == 1 and .[0].cap_hit == false
  and ([.[0].runs[].point] == ["first", "last", "inner"]) and all(.[0].runs[]; .caught and .failing == ["tests/app.test.js > shows the move"])'
[ -z "$(git -C "${WORK}/p" status --porcelain)" ] || fail "the code should be put back after the runs"
grep -q 'Exact strings: ASK-1.1 proven' "${WORK}/p/.tamma/agent.log" || fail "the log should keep the review and add the check"
grep -q 'Review the change' "${WORK}/prompt" || fail "the review should run first"
grep -q "$STRING" "${WORK}/tmp/tamma-exact-check.json" && fail "the check must not carry the string itself"

# 2. A loose test (part of the string): a change it does not see leaves it unproven.
new_review "export const msg = \"${STRING}\";" "mentions a move|Moved"
run_review "$(plan_for "$STRING")" || fail "a review with an unproven string still passes the run, got: $(error_text)"
check "not proven" '.[0].outcome == "not_proven" and (.[0].runs | map(.caught)) == [true, false]'

# 3. The string only in a test, not in the added code: nothing to change.
new_review "export const msg = \"Moved\";" "mentions|Moved
quotes|// ${STRING}"
run_review "$(plan_for "$STRING")"
check "no literal" '.[0].outcome == "no_literal" and .[0].runs == []'

# 4. The literal in four places, each passing loose tests: three places are
#    tried, and the cap is recorded.
new_review "export const a = \"${STRING}\";
export const b = \"${STRING}\";
export const c = \"${STRING}\";
export const d = \"${STRING}\";" "mentions a move|Moved"
run_review "$(plan_for "$STRING")"
check "cap" '.[0].outcome == "not_proven" and .[0].places == 3 and .[0].cap_hit == true'

# 5. A test that fails before any change does not count; the exact test still proves it.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}
needs network|zzz"
run_review "$(plan_for "$STRING")"
check "an old failure" '.[0].outcome == "proven" and all(.[0].runs[]; .failing == ["tests/app.test.js > shows the move"])'

# 5b. No test passes before any change: nothing can be shown.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" \
  '{"testCommand":"FAIL_ALL=1 bash run-tests.sh","testReport":"jest-json"}'
run_review "$(plan_for "$STRING")"
check "baseline failing" '.[0].outcome == "baseline_failing" and .[0].runs == []'

# 6. No test command: not measured.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" '{}'
run_review "$(plan_for "$STRING")"
check "not measured" '.[0].outcome == "not_measured"'

# 7. No exact strings: no check.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review '{"baseBranch":"main"}' || fail "a review without exact strings should pass, got: $(error_text)"
[ ! -e "${WORK}/tmp/tamma-exact-check.json" ] || fail "no exact strings should write no check"

# 8. The workflow step runs the branch's code, so it holds no secret, and no
#    step that holds one, or that writes the result, comes after it.
YML="${HERE}/../tamma-agent.yml"
STEP="$(awk '/- name: Check exact strings/ {on = 1; print; next} on && /^      - name:/ {exit} on {print}' "$YML")"
printf '%s' "$STEP" | grep -q -- '--exact-check' || fail "tamma-agent.yml should run the check in its own step"
printf '%s' "$STEP" | grep -q 'secrets\.' && fail "the exact-string step must hold no secret"
at="$(grep -n -- '- name: Check exact strings' "$YML" | cut -d: -f1)"
last_secret="$(awk '/^  tamma-review:/ {exit} /secrets\./ {n = NR} END {print n + 0}' "$YML")"
upload="$(grep -n -- '- name: Upload result artifact' "$YML" | cut -d: -f1)"
[ -n "$at" ] && [ "$at" -gt "$last_secret" ] && [ "$at" -gt "$upload" ] \
  || fail "the exact-string step must come after every secret and after the result upload (step ${at}, secret ${last_secret}, upload ${upload})"
after="$(awk -v at="$at" 'NR > at && /^  tamma-review:/ {exit} NR > at && /^      - name:/ {print}' "$YML")"
[ "$after" = "      - name: Upload exact-string check" ] \
  || fail "only the exact-string upload may follow the check, got: ${after}"

# 9. The branch adds no commit of its own (a split's parent): the code as it is.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING" tamma/1-test)"
check "nothing added" '.[0].outcome == "proven"'
grep -q 'adds no commit of its own' "${WORK}/p/.tamma/agent.log" || fail "the log should say every tracked file was searched"

# 10. At most 50 strings are checked.
new_review "export const msg = \"Moved\";" "mentions|Moved"
run_review "$(jq -cn '{baseBranch: "main", exactStrings: [range(1; 61) | {id: "ASK-\(.).1", item: "ASK-\(.)", text: "zz\(.)"}]}')"
check "fifty" 'length == 50 and all(.[]; .outcome == "no_literal")'

# 11. Reuse (Desktop: mutation runs happen once). The check records the string's
#    hash and every changed file that holds it, with the file's hash. A later
#    verify run gets that verdict back as "previous" and keeps it, running no
#    test, while those files are unchanged.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING")"
FIRST="$(cat "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
HOLDERS="$(printf '%s' "$FIRST" | jq -c '.exact_check[0].files' 2>/dev/null)"
sha256() { if command -v sha256sum >/dev/null 2>&1; then sha256sum | cut -d' ' -f1; else shasum -a 256 | cut -d' ' -f1; fi; }
APP_SHA="$(sha256 < "${WORK}/p/src/app.js")"
TEST_SHA="$(sha256 < "${WORK}/p/tests/app.test.js")"
TEXT_SHA="$(printf '%s' "$STRING" | sha256)"
[ "$HOLDERS" = "$(jq -cn --arg a "$APP_SHA" --arg t "$TEST_SHA" '[{path: "src/app.js", sha256: $a}, {path: "tests/app.test.js", sha256: $t}]')" ] \
  || fail "the check should list the changed files holding the string, code and tests: ${HOLDERS}"
[ "$(printf '%s' "$FIRST" | jq -r '.exact_check[0].text_sha256')" = "$TEXT_SHA" ] || fail "the check should carry the string's hash"
[ "$(printf '%s' "$FIRST" | jq -r '.exact_check[0].reused')" = false ] || fail "a measured check is not reused"
with_previous() { # $1 = previous outcome, $2 = files
  jq -cn --arg s "$STRING" --arg o "$1" --argjson f "$2" \
    '{baseBranch: "main", exactStrings: [{id: "ASK-1.1", item: "ASK-1", text: $s,
      previous: {outcome: $o, places: 1, cap_hit: false, files: $f}}]}'
}
run_review "$(with_previous proven "$HOLDERS")"
check "reused" '.[0].outcome == "proven" and .[0].reused == true and .[0].runs == [] and .[0].places == 1'
grep -q 'Tests (exact' "${WORK}/p/.tamma/agent.log" && fail "a reused verdict must run no test"
run_review "$(with_previous not_proven "$HOLDERS")"
check "a reused gap" '.[0].outcome == "not_proven" and .[0].reused == true'

# 12. A file holding the string changed (or a new one holds it): measured again.
CHANGED="$(jq -cn --arg t "$TEST_SHA" '[{path: "src/app.js", sha256: ("0" * 64)}, {path: "tests/app.test.js", sha256: $t}]')"
run_review "$(with_previous proven "$CHANGED")"
check "changed file" '.[0].outcome == "proven" and .[0].reused == false and (.[0].runs | length) == 3'
ONLY_CODE="$(jq -cn --arg a "$APP_SHA" '[{path: "src/app.js", sha256: $a}]')"
run_review "$(with_previous proven "$ONLY_CODE")"
check "new holder" '.[0].reused == false and (.[0].runs | length) == 3'

# 13. Only proven and not_proven are kept: a verdict that says nothing about the
#     code is measured again, no_literal is looked up again (it runs no test),
#     and a verdict with no file holding the string has nothing to compare.
run_review "$(with_previous not_measured "$HOLDERS")"
check "not measured is measured again" '.[0].reused == false and .[0].outcome == "proven"'
run_review "$(with_previous no_literal "$HOLDERS")"
check "no literal is looked up again" '.[0].reused == false and .[0].outcome == "proven"'
new_review "export const msg = \"Moved\";" "mentions|Moved"
run_review "$(with_previous proven '[]')"
check "no holders" '.[0].reused == false and .[0].outcome == "no_literal"'

# 14. More than 50 files hold the string: never kept, and none are recorded.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
(cd "${WORK}/p" && for n in $(seq 1 51); do printf 'export const m%s = "%s";\n' "$n" "$STRING" > "src/m${n}.js"; done \
  && git add src && git -c user.name=Test -c user.email=test@example.invalid commit -qm many >/dev/null && git push -q origin HEAD:tamma/1-test && git rev-parse HEAD > .tamma/base-sha)
# The first 50 holders, as a capped list would have recorded them: the 51st
# could change unseen.
FIRST50="$(cd "${WORK}/p" && for f in $(grep -rlF -- "$STRING" src tests | LC_ALL=C sort | head -50); do
  printf '%s\t%s\n' "$f" "$(sha256 < "$f")"; done | jq -Rsc 'split("\n") | map(select(length > 0) | split("\t") | {path: .[0], sha256: .[1]})')"
run_review "$(with_previous proven "$FIRST50")"
check "many holders" '.[0].reused == false and .[0].files == [] and (.[0].runs | length) > 0'

# 15. A wall clock that steps back between two reads (as CI machines' clocks
#     do) never gives a negative duration: a reused verdict runs no test, so it
#     takes less time than the step.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING")" || fail "the review before the clock step should pass"
HOLDERS="$(jq -c '.exact_check[0].files' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
cat > "${WORK}/bin/date" <<'EOF'
#!/usr/bin/env bash
# Each read in milliseconds is half a second before the one before it.
if [ "${1:-}" = "+%s%3N" ]; then
  n="$(cat "${0%/*}/date.count" 2>/dev/null || echo 0)"
  echo $(( n + 1 )) > "${0%/*}/date.count"
  echo $(( 2000000000000 - n * 500 ))
  exit 0
fi
exec /bin/date "$@"
EOF
chmod +x "${WORK}/bin/date"
run_review "$(with_previous not_proven "$HOLDERS")"
check "a clock that steps back" '.[0].reused == true'
mv "${WORK}/bin/date" "${WORK}/date.off"

if [ "$failures" -ne 0 ]; then
  echo "${failures} exact-string check(s) failed"
  exit 1
fi
echo "exact strings: all checks passed"
