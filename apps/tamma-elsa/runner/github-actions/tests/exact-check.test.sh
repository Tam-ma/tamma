#!/usr/bin/env bash
# Tests for the exact-string check in scripts/run-claude-code.sh (port of
# tamma-desktop #574, rounds 5 to 7): in final acceptance's verify run, a string
# the request asks the program to show is proven only when changing its literal
# in the added code makes a passing test fail, at each of three points.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/exact-check.test.sh
#
# The project's "test runner" (run-tests.sh) reads each tests/*.test.js line
# "<name>|<text>": the test passes when src/app.js contains <text>. A test with
# the whole string is exact; one with part of it is loose. It exits 1 (or
# EXIT_CODE) when a test failed, printing BROKEN_SIGN first when that is set.
# ALWAYS_SAY is printed on every run.
# SWAP_AT=<n> swaps src/app.js (SWAP_WHAT=file) or src (dir) for a link to a
# copy in SWAP_OUT at the n-th run, counting runs in SWAP_COUNT. The claude
# shim plays the verifier: it approves and keeps the prompt.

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
if [ -n "${SWAP_AT:-}" ]; then
  n=$(( $(cat "$SWAP_COUNT" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$SWAP_COUNT"
  if [ "$n" = "$SWAP_AT" ]; then
    mkdir -p "$SWAP_OUT"
    case "$SWAP_WHAT" in
      file) cp src/app.js "$SWAP_OUT/app.js" && rm src/app.js && ln -s "$SWAP_OUT/app.js" src/app.js ;;
      dir) cp -R src "$SWAP_OUT/src" && rm -rf src && ln -s "$SWAP_OUT/src" src ;;
      inside) mkdir -p other && cp -R src/. other/ && rm -rf src && ln -s other src ;;
    esac
  fi
fi
[ -z "${ALWAYS_SAY:-}" ] || echo "$ALWAYS_SAY"
rows=""
for f in tests/*.test.js; do
  while IFS='|' read -r name text; do
    [ -n "$name" ] || continue
    if [ -z "${FAIL_ALL:-}" ] && grep -qF -- "$text" src/app.js; then st=passed; else st=failed; fi
    rows="${rows}${f}	${name}	${st}"$'\n'
  done < "$f"
done
# tests/*.spec.js (a string built at run time): src/app.js builds the value from
# pieces (export const total = ["a", "b"].join("")). One test per file passes
# when every assert.equal(got, "x") has x equal to the value, every
# assert.equal("x", "y") has x equal to y, and every
# assert.ok(got.includes("x")) finds x without its first character (loose).
for f in tests/*.spec.js; do
  [ -f "$f" ] || continue
  st="$(python3 -I - "$f" <<'PYS'
import re, sys
src = open("src/app.js").read()
m = re.search(r'\[((?:"[^"]*",?\s*)+)\]\.join', src)
got = "".join(re.findall(r'"([^"]*)"', m.group(1))) if m else ""
ok = True
for line in open(sys.argv[1]):
    a = re.search(r'assert\.equal\(got, "([^"]*)"\)', line)
    b = re.search(r'assert\.equal\("([^"]*)", "([^"]*)"\)', line)
    c = re.search(r'assert\.ok\(got\.includes\("([^"]*)"\)\)', line)
    if a: ok = ok and a.group(1) == got
    if b: ok = ok and b.group(1) == b.group(2)
    if c: ok = ok and c.group(1)[1:] in got
print("passed" if ok else "failed")
PYS
)"
  rows="${rows}${f}	${f##*/}	${st}"$'\n'
done
printf '%s' "$rows" | jq -R -s 'split("\n") | map(select(length > 0) | split("\t"))
  | group_by(.[0]) | {testResults: map({name: .[0][0], assertionResults: map({fullName: .[1], status: .[2]})})}' > "$TAMMA_TEST_REPORT"
case "$rows" in
  *"	failed"*) [ -z "${BROKEN_SIGN:-}" ] || echo "${BROKEN_SIGN}: the tests did not load" >&2; exit "${EXIT_CODE:-1}" ;;
esac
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
    TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK=review FAKE_PROMPT="${WORK}/prompt" bash "$RUN" >/dev/null 2>&1) || return 1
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

# 8. The workflow step runs the branch's code, so it holds no secret, and in the
#    agent's job no step that holds one, or that hands the report over, comes after
#    it. The delivery job is another machine and never sees this checkout.
YML="${HERE}/../tamma-agent.yml"
STEP="$(awk '/- name: Check exact strings/ {on = 1; print; next} on && /^      - name:/ {exit} on {print}' "$YML")"
printf '%s' "$STEP" | grep -q -- '--exact-check' || fail "tamma-agent.yml should run the check in its own step"
printf '%s' "$STEP" | grep -qE 'secrets\.|github\.token' && fail "the exact-string step must hold no secret"
at="$(grep -n -- '- name: Check exact strings' "$YML" | cut -d: -f1)"
last_secret="$(awk '/^  tamma-deliver:/ {exit} /secrets\./ {n = NR} END {print n + 0}' "$YML")"
upload="$(grep -n -- '- name: Hand over to the delivery job' "$YML" | cut -d: -f1)"
[ -n "$at" ] && [ "$at" -gt "$last_secret" ] && [ "$at" -gt "$upload" ] \
  || fail "the exact-string step must come after every secret and after the handover (step ${at}, secret ${last_secret}, handover ${upload})"
after="$(awk -v at="$at" 'NR > at && /^  tamma-deliver:/ {exit} NR > at && /^      - name:/ {print}' "$YML")"
[ "$after" = "      - name: Take the exact-string check
      - name: Upload exact-string check
      - name: Show refused connections
      - name: Remove the agent's user" ] \
  || fail "only the exact-string upload and the clean-up may follow the check, got: ${after}"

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
CHANGE="$(printf '%s' "$FIRST" | jq -r '.exact_check[0].change_sha256')"
case "$CHANGE" in ([0-9a-f]*) [ "${#CHANGE}" -eq 64 ] || fail "the check should carry the change's hash: ${CHANGE}" ;; (*) fail "the check should carry the change's hash: ${CHANGE}" ;; esac
with_previous() { # $1 = previous outcome, $2 = files, $3 = the change's hash (default CHANGE; "none" leaves it out)
  jq -cn --arg s "$STRING" --arg o "$1" --argjson f "$2" --arg c "${3:-$CHANGE}" \
    '{baseBranch: "main", exactStrings: [{id: "ASK-1.1", item: "ASK-1", text: $s,
      previous: ({outcome: $o, places: 1, cap_hit: false, files: $f} + (if $c == "none" then {} else {change_sha256: $c} end))}]}'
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
CHANGE="$(jq -r '.exact_check[0].change_sha256' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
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

# ── Later rounds (tamma-desktop #574 rounds 6 and 7) ──

# 16. Reuse needs the same change: the test command and the whole diff from the
#     merge base. An older verdict without the change's hash is never kept.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING")"
HOLDERS="$(jq -c '.exact_check[0].files' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
CHANGE="$(jq -r '.exact_check[0].change_sha256' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
run_review "$(with_previous proven "$HOLDERS" none)"
check "a verdict without the change is measured again" '.[0].reused == false and (.[0].runs | length) == 3'
run_review "$(with_previous proven "$HOLDERS" "$(printf '0%.0s' $(seq 1 64))")"
check "a verdict on another change is measured again" '.[0].reused == false and (.[0].runs | length) == 3'
# main moves on (a file the change does not touch) and the branch takes it in:
# the change is the same, so the verdict is kept.
(cd "${WORK}/seed" && git checkout -q main && echo notes > notes.md && git add notes.md && git commit -qm notes && git push -q origin main)
(cd "${WORK}/p" && git fetch -q origin && git -c user.name=Test -c user.email=test@example.invalid merge -q --no-edit origin/main >/dev/null \
  && git push -q origin HEAD:tamma/1-test && git rev-parse HEAD > .tamma/base-sha)
run_review "$(with_previous proven "$HOLDERS")"
check "the same change after main moved is kept" '.[0].reused == true and .[0].change_sha256 == "'"$CHANGE"'"'
# Another test command (from the base's config), with the same diff.
(cd "${WORK}/seed" && printf '%s\n' '{"testCommand":"bash run-tests.sh --again","testReport":"jest-json"}' > .tamma/config.json \
  && git add .tamma/config.json && git commit -qm config && git push -q origin main)
(cd "${WORK}/p" && git fetch -q origin && git -c user.name=Test -c user.email=test@example.invalid merge -q --no-edit origin/main >/dev/null \
  && git push -q origin HEAD:tamma/1-test && git rev-parse HEAD > .tamma/base-sha)
run_review "$(with_previous proven "$HOLDERS")"
check "another test command is measured again" '.[0].reused == false and (.[0].runs | length) == 3'
# A repair to a file that does not hold the string changes the change.
CHANGE="$(jq -r '.exact_check[0].change_sha256' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
(cd "${WORK}/p" && echo 'export const other = 2;' > src/other.js && git add src/other.js \
  && git -c user.name=Test -c user.email=test@example.invalid commit -qm repair >/dev/null && git push -q origin HEAD:tamma/1-test && git rev-parse HEAD > .tamma/base-sha)
run_review "$(with_previous proven "$HOLDERS")"
check "a repair elsewhere is measured again" '.[0].reused == false and (.[0].runs | length) == 3'
# The branch adds no commit of its own: the change is the tree as it is.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}"
run_review "$(plan_for "$STRING" tamma/1-test)"
HOLDERS="$(jq -c '.exact_check[0].files' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
CHANGE="$(jq -r '.exact_check[0].change_sha256' "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
run_review "$(with_previous proven "$HOLDERS" | jq -c '.baseBranch = "tamma/1-test"')"
check "nothing added, the same tree, is kept" '.[0].reused == true'

# 17. A run catches the change only when the test command exits with a failure
#     on its own and its output shows no build, parse or collection error.
for sign in SyntaxError 'Test suite failed to run' 'ERROR collecting' 'error TS'; do
  new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" \
    "$(jq -cn --arg s "$sign" '{testCommand: "BROKEN_SIGN=\u0027\($s)\u0027 bash run-tests.sh", testReport: "jest-json"}')"
  run_review "$(plan_for "$STRING")"
  check "a broken run (${sign}) is not caught" '.[0].outcome == "not_proven" and (.[0].runs | map(.caught)) == [false]'
done
# A sign the baseline printed too (a passing test's name, say) is not new; a
# sign the string itself holds is its failing assertion; colours are removed.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" \
  '{"testCommand":"ALWAYS_SAY=\u0027ok - throws SyntaxError on bad input\u0027 bash run-tests.sh","testReport":"jest-json"}'
run_review "$(plan_for "$STRING")"
check "a sign the baseline printed too" '.[0].outcome == "proven"'
SIGNED='Fix the syntax error now'
new_review "export const msg = \"${SIGNED}\";" "shows the fix|${SIGNED}" \
  '{"testCommand":"BROKEN_SIGN=\u0027Expected: Fix the syntax error now\u0027 bash run-tests.sh","testReport":"jest-json"}'
run_review "$(plan_for "$SIGNED")"
check "a sign inside the string" '.[0].outcome == "proven"'
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" \
  "$(jq -cn '{testCommand: "BROKEN_SIGN=$\u0027ERROR\\e[0m collecting\u0027 bash run-tests.sh", testReport: "jest-json"}')"
run_review "$(plan_for "$STRING")"
check "a coloured sign" '.[0].outcome == "not_proven" and (.[0].runs | map(.caught)) == [false]'
for code in 0 130; do
  new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" \
    "{\"testCommand\":\"EXIT_CODE=${code} bash run-tests.sh\",\"testReport\":\"jest-json\"}"
  run_review "$(plan_for "$STRING")"
  check "a run exiting ${code} is not caught" '.[0].outcome == "not_proven" and (.[0].runs | map(.caught)) == [false]'
done

# 18. Writes stay in the checkout: a test run that swaps the file (or its
#     folder) for a link stops the check, and nothing is written through it.
swap_config() { # $1 = run, $2 = file|dir
  jq -cn --arg at "$1" --arg what "$2" --arg c "${WORK}/swap-count" --arg o "${WORK}/outside" \
    '{testCommand: "SWAP_AT=\($at) SWAP_WHAT=\($what) SWAP_COUNT=\($c) SWAP_OUT=\($o) bash run-tests.sh", testReport: "jest-json"}'
}
rm -rf "${WORK}/outside" "${WORK}/swap-count"
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" "$(swap_config 2 file)"
run_review "$(plan_for "$STRING")"
grep -qF -- "$STRING" "${WORK}/outside/app.js" && fail "the file swapped for a link must not be put back through the link"
[ "$(cat "${WORK}/swap-count")" = 2 ] || fail "no run after the swap, got $(cat "${WORK}/swap-count")"
[ ! -e "${WORK}/tmp/tamma-exact-check.json" ] || fail "a stopped check writes no verdict"
grep -q 'the check stopped' "${WORK}/p/.tamma/agent.log" || fail "the log should say the check stopped"
rm -rf "${WORK}/outside" "${WORK}/swap-count"
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" "$(swap_config 1 dir)"
run_review "$(plan_for "$STRING")"
[ "$(cat "${WORK}/swap-count")" = 1 ] || fail "a folder swapped for a link: nothing is changed through it, got $(cat "${WORK}/swap-count") runs"
grep -q 'no longer a regular file in the checkout' "${WORK}/p/.tamma/agent.log" || fail "the log should say why the check stopped"
[ ! -e "${WORK}/tmp/tamma-exact-check.json" ] || fail "a folder swapped for a link: no verdict"
grep -qF -- "$STRING" "${WORK}/outside/src/app.js" || fail "the file behind the linked folder must not be changed"
rm -rf "${WORK}/outside" "${WORK}/swap-count"
# A folder swapped for a link to another folder inside the checkout: still a link on the way.
new_review "export const msg = \"${STRING}\";" "shows the move|${STRING}" "$(swap_config 1 inside)"
run_review "$(plan_for "$STRING")"
[ "$(cat "${WORK}/swap-count")" = 1 ] || fail "a folder linked inside the checkout: nothing is changed through it, got $(cat "${WORK}/swap-count") runs"
grep -qF -- "$STRING" "${WORK}/p/other/app.js" || fail "the file behind a folder linked inside the checkout must not be changed"
rm -rf "${WORK}/outside" "${WORK}/swap-count"

# 20. A string the code builds at run time (port of tamma-desktop #627,
#     gridcalc-sort v0.1.54: a row delete rewrites the formula, so no literal of
#     "=SUM(A1:A4)" is in the code). The expected value in the change's added
#     test lines is changed instead.
FORMULA='=SUM(A1:A4)'
BUILT='export const total = ["=SUM(A1:A", "4)"].join("");'
spec_review() { # $1 = the code line, then pairs of <path> <body> added on the branch
  local code="$1"; shift
  new_review "$code" "keeps one|one"
  (
    cd "${WORK}/p" || exit 1
    while [ "$#" -ge 2 ]; do
      mkdir -p "$(dirname "$1")" && printf '%s\n' "$2" > "$1"
      shift 2
    done
    git add -A && git -c user.name=Test -c user.email=test@example.invalid commit -qm spec
    git rev-parse HEAD > .tamma/base-sha
  )
}
SPEC_EXACT="it('shrinks the total', () => {
  assert.equal(got, \"${FORMULA}\");
});"
spec_review "$BUILT" tests/sheet.spec.js "$SPEC_EXACT"
run_review "$(plan_for "$FORMULA")"
check "built at run time: proven through the test's expected value" '.[0].outcome == "proven" and .[0].in_tests == true
  and all(.[0].runs[]; .caught and .failing == ["tests/sheet.spec.js > sheet.spec.js"])'
[ -z "$(git -C "${WORK}/p" status --porcelain)" ] || fail "the test file should be put back after the runs"

# A loose test lets a change through: not proven.
spec_review "$BUILT" tests/sheet.spec.js "it('t', () => {
  assert.ok(got.includes(\"${FORMULA}\"));
});"
run_review "$(plan_for "$FORMULA")"
check "built at run time: a loose test" '.[0].outcome == "not_proven" and .[0].in_tests == true'

# A line that compares the literal with itself is not a place.
spec_review "$BUILT" tests/sheet.spec.js "it('t', () => {
  assert.equal(\"${FORMULA}\", \"${FORMULA}\");
});"
run_review "$(plan_for "$FORMULA")"
check "built at run time: a tautology" '.[0].outcome == "no_literal" and .[0].runs == []'

# An input the test feeds in, or a fixture, is not an expected value.
spec_review "$BUILT" tests/sheet.spec.js "it('t', () => {
  sheet.set(\"A6\", \"${FORMULA}\");
  assert.equal(got, \"${FORMULA}\");
});"
run_review "$(plan_for "$FORMULA")"
check "built at run time: an input in the same test" '.[0].outcome == "no_literal"'
spec_review "$BUILT" tests/fixtures/sheet.spec.js "$SPEC_EXACT"
run_review "$(plan_for "$FORMULA")"
check "built at run time: a fixture" '.[0].outcome == "no_literal"'

# A prose document (SPEC.md) is never a place, and a comment in the code that
# names the string is not its literal: the test's expected value proves it.
spec_review "// rewrites \"=SUM(A1:A5)\" to \"${FORMULA}\"
${BUILT}" SPEC.md "Delete row 5 and A6 reads \`${FORMULA}\`." tests/sheet.spec.js "$SPEC_EXACT"
run_review "$(plan_for "$FORMULA")"
check "built at run time: not SPEC.md, not a comment" '.[0].outcome == "proven" and .[0].in_tests == true
  and all(.[0].runs[]; .caught)'

# Code that holds the literal is always the place, even when a test holds it too.
spec_review "export const total = [\"${FORMULA}\"].join(\"\");" tests/sheet.spec.js "$SPEC_EXACT"
run_review "$(plan_for "$FORMULA")"
check "the code's literal comes first" '.[0].outcome == "proven" and .[0].in_tests == false'

# ── Review of the #627 port ──

# A verdict proven through the tests keeps saying so when it is reused.
spec_review "$BUILT" tests/sheet.spec.js "$SPEC_EXACT"
run_review "$(plan_for "$FORMULA")"
SPEC_FIRST="$(cat "${WORK}/tmp/tamma-exact-check.json" 2>/dev/null)"
run_review "$(jq -cn --arg s "$FORMULA" --argjson e "$(printf '%s' "$SPEC_FIRST" | jq -c '.exact_check[0]')" \
  '{baseBranch: "main", exactStrings: [{id: "ASK-1.1", item: "ASK-1", text: $s,
    previous: {outcome: $e.outcome, places: $e.places, cap_hit: $e.cap_hit, change_sha256: $e.change_sha256, files: $e.files, in_tests: $e.in_tests}}]}')"
check "a reused verdict keeps in_tests" '.[0].outcome == "proven" and .[0].reused == true and .[0].in_tests == true'

# Top-level fixtures and test-helper folders are test data, not code: the
# test's expected value proves the string.
for helper in fixtures/sheet.json testutils/sheet.js test_helpers/expect.js test-support/sheet.js; do
  spec_review "$BUILT" "$helper" "export const input = \"${FORMULA}\";" tests/sheet.spec.js "$SPEC_EXACT"
  run_review "$(plan_for "$FORMULA")"
  check "built at run time: ${helper} is test data" '.[0].outcome == "proven" and .[0].in_tests == true'
done

# Places do not overlap: "------" holds "---" twice, then the real literal.
new_review 'export const bar = "------";
export const out = "---";' "shows dashes|---"
run_review "$(plan_for "---")"
check "places do not overlap" '.[0].places == 3 and .[0].cap_hit == false'

if [ "$failures" -ne 0 ]; then
  echo "${failures} exact-string check(s) failed"
  exit 1
fi
echo "exact strings: all checks passed"
