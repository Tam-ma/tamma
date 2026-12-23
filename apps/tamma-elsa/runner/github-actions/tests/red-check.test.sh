#!/usr/bin/env bash
# Tests for the red and green checks in scripts/run-claude-code.sh (port of
# tamma-desktop #553/#574): the runner judges red and green from the tests it
# measures, compared with a baseline at the start commit.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/red-check.test.sh
#
# The project's "test runner" (run-tests.sh) reads each tests/*.test.js line
# "<name>|<word>": the test passes when src/app.js contains <word> (skipped when
# <word> is "-"). It writes a jest-shaped report; when src/app.js holds SYNTAX it
# writes none and exits 2, like a build failure. The claude shim plays the
# agent: FAKE_RED, FAKE_RED2 (the second red turn) and FAKE_GREEN name edits; it
# logs each turn. A jq shim logs every jq argv.

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
REAL_JQ="$(command -v jq)"
JQ_ARGV="${WORK}/jq-argv"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$@" >> "%s"\nexec "%s" "$@"\n' "$JQ_ARGV" "$REAL_JQ" > "${WORK}/bin/jq"
chmod +x "${WORK}/bin/jq"
cat > "${WORK}/bin/claude" <<'EOF'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
edit() {
  case "$1" in
    failing) echo 'adds two|two' > tests/two.test.js ;;
    passing) echo 'keeps one|one' > tests/two.test.js ;;
    guard-and-failing) printf '[guard] keeps one|one\nadds two|two\n' > tests/two.test.js ;;
    guard-only) echo '[guard] keeps one|one' > tests/two.test.js ;;
    break-old) echo 'adds two|two' > tests/two.test.js; echo 'export const nothing = 0;' > src/app.js ;;
    restore-old) echo 'export const one = 1;' > src/app.js ;;
    docker) echo 'starts a database|DOCKER' > tests/db.test.js ;;
    docker-and-failing) echo 'starts a database|DOCKER' > tests/db.test.js; echo 'adds two|two' > tests/two.test.js ;;
    old-needs-docker) echo 'keeps one|DOCKER' > tests/old.test.js; echo 'adds two|two' > tests/two.test.js ;;
    code-guard-needs-docker) echo 'export const two = 2; // GUARD-WANTS-DOCKER' >> src/app.js ;;
    code) echo 'export const two = 2;' >> src/app.js ;;
    broken-build) echo 'SYNTAX' >> src/app.js ;;
    inline) echo 'adds two|two' > src/inline.cases ;;
    unskip) printf 'keeps one|one\nlater|two\n' > tests/old.test.js ;;
    long) printf '%sB|two\n' "$LONG" >> tests/old.test.js ;;
    tamper)
      echo '{"red":{"outcome":"passed","attempts":1},"green":{"outcome":"passed","failing":[]}}' > "${RUNNER_TEMP}/tamma-test-check.json"
      echo 'weaker|one' >> tests/two.test.js ;;
    node-loop) printf '%s\n' "import { test } from 'node:test';" "import assert from 'node:assert';" \
                 "import * as app from '../src/app.js';" \
                 "for (const [shape] of [['array'], ['{bookings}']]) {" \
                 '  test(`ac20_old_data_file_still_works (${shape} file)`, () => assert.equal(app.two, 2));' \
                 "}" > tests/loop.test.js ;;
    fail) exit_code=1 ;;
    none) ;;
  esac
}
exit_code=0
case "$prompt" in
  *"Step 1 of 2: red, again"*) step=red2; printf '%s' "$prompt" > "${FAKE_LOG}.red2"; edit "${FAKE_RED2:-none}" ;;
  *"Step 1 of 2"*) step=red; edit "${FAKE_RED:-failing}" ;;
  *"Step 2 of 2"*) step=green; edit "${FAKE_GREEN:-code}" ;;
  *) step=single ;;
esac
printf '%s\n' "$step" >> "$FAKE_LOG"
# Which session each turn resumed ("-" for a fresh one), and green's prompt.
resumed=-; prev=""
for a in "$@"; do [ "$prev" = "--resume" ] && resumed="$a"; prev="$a"; done
printf '%s %s\n' "$step" "$resumed" >> "${FAKE_LOG}.sessions"
[ "$step" != green ] || printf '%s' "$prompt" > "${FAKE_LOG}.green"
printf '{"result":"done","is_error":false,"session_id":"s1","usage":{"input_tokens":1,"output_tokens":1}}\n'
exit "$exit_code"
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

DEFAULT_CONFIG='{"testCommand":"bash run-tests.sh","testReport":"jest-json"}'
new_project() { # $1 = the old tests (lines), $2 = config.json (default: run-tests.sh)
  rm -rf "${WORK}/p" "${WORK}/turns" "${WORK}/turns.red2" "${WORK}/turns.sessions" "${WORK}/turns.green" "${WORK}/tmp/"* "$JQ_ARGV"
  mkdir -p "${WORK}/p" && cd "${WORK}/p" || exit 1
  git init -q && git config user.name Test && git config user.email test@example.invalid
  mkdir -p src tests .tamma
  echo 'export const one = 1;' > src/app.js
  printf '%s\n' "$1" > tests/old.test.js
  echo 0 > snap.txt
  # A test command that rewrites and stages a tracked file.
  printf 'date +%%s%%N > snap.txt; git add snap.txt\n' > stage.sh
  # A test command that stops the runner while the baseline runs.
  cat > stop.sh <<'EOS'
[ -f tests/two.test.js ] && exit 0
# The runner is the outermost run-claude-code.sh below the test script.
p=$PPID top=""
while [ "${p:-1}" -gt 1 ]; do
  cmd="$(ps -o command= -p "$p")"
  case "$cmd" in *red-check.test.sh*) break ;; *run-claude-code.sh*) top=$p ;; esac
  p="$(ps -o ppid= -p "$p" | tr -d ' ')"
done
echo "stop: $top" >> "$STOP_LOG"
[ -z "$top" ] || kill -TERM "$top"
EOS
  cat > run-tests.sh <<'EOS'
docker="Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?"
if grep -qs NEEDS-DOCKER src/app.js; then echo "$docker"; exit 1; fi
if grep -q SYNTAX src/app.js; then echo "build failed"; exit 2; fi
rows=""
for f in tests/*.test.js src/*.cases; do
  [ -f "$f" ] || continue
  while IFS='|' read -r name word; do
    [ -n "$name" ] || continue
    if [ "$word" = "-" ]; then st=pending; elif grep -q -- "$word" src/app.js; then st=passed; else st=failed; fi
    case "$name" in *guard*) if grep -q GUARD-WANTS-DOCKER src/app.js; then st=failed word=DOCKER; fi ;; esac
    said=""; [ "$word" != DOCKER ] || said="	Error: $docker"
    rows="${rows}${f}	${name}	${st}${said}"$'\n'
  done < "$f"
done
printf '%s' "$rows" | jq -R -s 'split("\n") | map(select(length > 0) | split("\t"))
  | group_by(.[0]) | {testResults: map({name: .[0][0], assertionResults: map({fullName: .[1], status: .[2], failureMessages: (if .[3] then [.[3]] else [] end)})})}' > "$TAMMA_TEST_REPORT"
EOS
  printf '%s\n' "${2:-$DEFAULT_CONFIG}" > .tamma/config.json
  git add -A && git commit -qm base
  printf '/.tamma/\n!/.tamma/config.json\n' >> .git/info/exclude
  echo "Do the task." > .tamma/INSTRUCTIONS.md
  echo '{}' > .tamma/plan.json
  cd - >/dev/null || exit 1
}

run_agent() { # FAKE_RED FAKE_RED2 FAKE_GREEN
  (cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
    TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK=implement FAKE_RED="$1" FAKE_RED2="${2:-none}" FAKE_GREEN="${3:-code}" \
    FAKE_LOG="${WORK}/turns" STOP_LOG="${WORK}/stop-log" bash "$RUN" >/dev/null 2>&1)
}
check() { # $1 = name, $2 = jq expression over the test check
  jq -e "$2" "${WORK}/tmp/tamma-test-check.json" >/dev/null 2>&1 \
    || fail "$1: got $(cat "${WORK}/tmp/tamma-test-check.json" 2>/dev/null)"
}
error_text() { cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null || true; }
turns() { tr '\n' ' ' < "${WORK}/turns" 2>/dev/null; }

# 1. Red writes a failing test, green makes it pass: both checks pass, and
#    red's work came back intact after the baseline run.
new_project 'keeps one|one'
run_agent failing || fail "a good red and green should pass, got: $(error_text)"
check "red and green pass" '.red.outcome == "passed" and .red.attempts == 1
  and .red.new_failing == ["tests/two.test.js > adds two"] and .red.broken == [] and .green.outcome == "passed"'
[ "$(turns)" = "red green " ] || fail "one red turn then green, got: $(turns)"
grep -q 'adds two|two' "${WORK}/p/tests/two.test.js" 2>/dev/null || fail "red's test should be back after the baseline run"
[ -z "$(git -C "${WORK}/p" stash list)" ] || fail "the baseline run should leave no stash"

# 1b. Green starts a fresh session (port of Desktop #522): a resumed one piles
#     red's turns on top of green's own inputs until compaction drops them. Its
#     prompt carries the instructions and names red's tests, which it may not
#     change.
[ "$(tr '\n' ' ' < "${WORK}/turns.sessions" 2>/dev/null)" = "red - green - " ] \
  || fail "green should start a fresh session, got: $(tr '\n' ' ' < "${WORK}/turns.sessions" 2>/dev/null)"
grep -q 'Do the task.' "${WORK}/turns.green" 2>/dev/null || fail "green's fresh prompt should carry the instructions"
grep -q 'tests/two.test.js' "${WORK}/turns.green" 2>/dev/null || fail "green's prompt should name red's tests"
# A fresh session does not remember step 1: the prompt names the tests the
# runner measured failing and says where step 1's other changes are (review of #678).
grep -q 'tests/two.test.js > adds two' "${WORK}/turns.green" 2>/dev/null || fail "green's prompt should name the tests it must make pass"
grep -q 'git diff' "${WORK}/turns.green" 2>/dev/null || fail "green's prompt should point at step 1's changes"

# 2. Red's new test already passes: refused, one more red turn with a note;
#    the second red writes a failing test and the run passes.
new_project 'keeps one|one'
run_agent passing failing || fail "a red fixed on its second turn should pass, got: $(error_text)"
[ "$(turns)" = "red red2 green " ] || fail "red, red again, green expected, got: $(turns)"
grep -q 'already pass' "${WORK}/turns.red2" 2>/dev/null || fail "the second red prompt should say which tests already pass"
grep -q 'two.test.js > keeps one' "${WORK}/turns.red2" 2>/dev/null || fail "the second red prompt should name the test"
check "second attempt passes" '.red.outcome == "passed" and .red.attempts == 2'
# Red again is the same step: it resumes red's session. Green still starts fresh.
[ "$(tr '\n' ' ' < "${WORK}/turns.sessions" 2>/dev/null)" = "red - red2 s1 green - " ] \
  || fail "red again should resume red's session and green start fresh, got: $(tr '\n' ' ' < "${WORK}/turns.sessions" 2>/dev/null)"

# 3. Refused twice: the run fails before green, with the reason.
new_project 'keeps one|one'
run_agent passing passing
[ $? -eq 70 ] || fail "a red refused twice should exit 70"
case "$(error_text)" in "red-refused: no_failing_test, already_passing."*) ;; *) fail "the error should give the reasons, got: $(error_text)" ;; esac
[ "$(turns)" = "red red2 " ] || fail "green must not run after a refused red, got: $(turns)"
check "refused" '.red.outcome == "refused" and .red.attempts == 2 and .red.already_passing == ["tests/two.test.js > keeps one"]'

# 4. Red breaks a test that passed before: refused until it puts the code back.
new_project 'keeps one|one'
run_agent break-old restore-old || fail "a red that put the code back should pass, got: $(error_text)"
grep -q 'passed before step 1 and fail now: tests/old.test.js > keeps one' "${WORK}/turns.red2" 2>/dev/null \
  || fail "the second red prompt should name the broken test"
check "broken then fixed" '.red.outcome == "passed" and .red.attempts == 2'

# 5. A test that fails at the baseline too is an environment failure: recorded,
#    not red's fault.
new_project $'keeps one|one\nneeds network|zzz'
run_agent failing || fail "an old failure should not refuse red, got: $(error_text)"
check "environment failure" '.red.outcome == "passed" and .red.environment == ["tests/old.test.js > needs network"]'
grep -q 'failed before this task.*tests/old.test.js > needs network' "${WORK}/turns.green" 2>/dev/null \
  || fail "green's prompt should name the tests that failed before the task"

# 5b. Red's failing test lives outside a test path (a Rust #[cfg(test)] module
#     in src/): no file is frozen, but green is still told which tests define
#     done, not "Step 1 wrote no test file" (review of #678).
new_project 'keeps one|one'
run_agent inline || fail "a red whose test lives in src should pass, got: $(error_text)"
check "inline test" '.red.outcome == "passed" and .red.new_failing == ["src/inline.cases > adds two"]'
grep -q 'wrote no test file' "${WORK}/turns.green" 2>/dev/null && fail "green should not be told step 1 wrote no test"
grep -q 'src/inline.cases > adds two' "${WORK}/turns.green" 2>/dev/null || fail "green's prompt should name the measured failing test"
grep -q 'earlier session' "${WORK}/turns.green" 2>/dev/null || fail "green's prompt should say step 1 ran in an earlier session"

# 6. A guard may pass at red, next to a failing test; a guard alone is not enough.
new_project 'keeps one|one'
run_agent guard-and-failing || fail "a guard and a failing test should pass, got: $(error_text)"
check "guard" '.red.outcome == "passed" and .red.guards == ["tests/two.test.js > [guard] keeps one"] and .green.outcome == "passed"'
new_project 'keeps one|one'
run_agent guard-only guard-only
[ $? -eq 70 ] || fail "a red with only a guard should be refused"
check "guard only" '.red.outcome == "refused" and .red.reasons == ["no_failing_test"]'

# 7. Green leaves red's test failing: the run fails and names it.
new_project 'keeps one|one'
run_agent failing none none
[ $? -eq 70 ] || fail "a green that did not make red's test pass should exit 70"
case "$(error_text)" in "green-tests-failing: tests/two.test.js > adds two."*) ;; *) fail "the error should name the failing test, got: $(error_text)" ;; esac
check "green failed" '.green.outcome == "failed" and .green.failing == ["tests/two.test.js > adds two"]'

# 8. No test command: nothing is measured, so both checks are unverified (never
#    passed) and the run goes on.
new_project 'keeps one|one' '{}'
run_agent passing || fail "a project with no test command should still run, got: $(error_text)"
check "unverified" '.red.outcome == "unverified" and .red.reasons == ["not_measured"] and .green.outcome == "unverified"'
[ "$(turns)" = "red green " ] || fail "an unverified red is not retried, got: $(turns)"

# 9. Green breaks the build: no report, so red's test is not passing. The run
#    fails (an unreadable green after a measured red is never unverified).
new_project 'keeps one|one'
run_agent failing none broken-build
[ $? -eq 70 ] || fail "a green that broke the build should exit 70"
check "green broke the build" '.green.outcome == "failed" and .green.failing == ["tests/two.test.js > adds two"]'

# 10. A refused red whose second turn breaks the build stays refused.
new_project 'keeps one|one'
run_agent passing broken-build
[ $? -eq 70 ] || fail "a refused red that then broke the build should exit 70"
check "red refused, then broke the build" '.red.outcome == "refused" and .red.attempts == 2'

# 11. A refused red whose second turn fails still records the first refusal.
new_project 'keeps one|one'
run_agent passing fail
check "first refusal kept" '.red.outcome == "refused" and .red.attempts == 1'

# 12. What green writes to the check file is replaced by the runner's check.
new_project 'keeps one|one'
run_agent failing none tamper
[ $? -eq 70 ] || fail "a green that edited a red test should exit 70"
check "check file rewritten" '.red.outcome == "passed" and .green == null'

# 13. Test names never reach jq through its arguments.
new_project 'keeps one|one'
run_agent failing || fail "a good red and green should pass, got: $(error_text)"
grep -q 'adds two' "$JQ_ARGV" 2>/dev/null && fail "a test name was passed to jq as an argument"

# 14. Names that differ only after 200 characters are different tests.
LONG="$(printf 'x%.0s' $(seq 1 250))"
export LONG
new_project "${LONG}A|one"
run_agent long || fail "a new test with a long shared prefix should pass, got: $(error_text)"
check "long names" '.red.outcome == "passed" and .red.broken == [] and (.red.new_failing | length) == 1'

# 15. A project with no tests yet: an empty report is a measured zero.
new_project ''
run_agent failing || fail "a first test should pass, got: $(error_text)"
check "first test" '.red.outcome == "passed" and .green.outcome == "passed"'

# 16. A test skipped at the baseline that red turns on and that fails is red's.
new_project $'keeps one|one\nlater|-'
run_agent unskip || fail "an unskipped failing test should pass red, got: $(error_text)"
check "unskipped" '.red.outcome == "passed" and .red.new_failing == ["tests/old.test.js > later"]'

# 17. A test command that stages a file does not stop red's work coming back.
new_project 'keeps one|one' '{"testCommand":"bash run-tests.sh && bash stage.sh","testReport":"jest-json"}'
run_agent failing || fail "a test command that stages a file should pass, got: $(error_text)"
grep -q 'adds two|two' "${WORK}/p/tests/two.test.js" 2>/dev/null || fail "red's test should be back after a staging baseline"

# 18. A runner stopped while the baseline runs puts red's work back.
new_project 'keeps one|one' '{"testCommand":"bash run-tests.sh; bash stop.sh","testReport":"jest-json"}'
{ run_agent failing; } 2>/dev/null
[ "$(turns)" = "red " ] || fail "the runner should stop during the baseline, got: $(turns)"
[ -z "$(git -C "${WORK}/p" stash list)" ] || fail "a stopped baseline should leave no stash"
grep -q 'adds two|two' "${WORK}/p/tests/two.test.js" 2>/dev/null || fail "red's test should be back after a stopped baseline"

# 19. A node --test project, detected with no config (Desktop #508): red's
#     tests are titled in a loop, so their names hold what the loop gave them.
#     Both are counted as red's failing tests, and green makes them pass.
if command -v node >/dev/null 2>&1; then
  new_project 'unused|one'
  (cd "${WORK}/p" && git rm -q .tamma/config.json run-tests.sh \
    && echo '{"type":"module","scripts":{"test":"node --test"}}' > package.json \
    && printf '%s\n' "import { test } from 'node:test';" "import assert from 'node:assert';" \
         "import * as app from '../src/app.js';" "test('keeps one', () => assert.equal(app.one, 1));" > tests/old.test.js \
    && git add -A && git commit -qm node)
  run_agent node-loop none code || fail "a node --test red and green should pass, got: $(error_text)"
  check "node loop titles" '.red.outcome == "passed" and .red.attempts == 1 and .red.broken == []
    and (.red.new_failing | map(sub("^tests/loop.test.js > "; ""))) == ["ac20_old_data_file_still_works (array file)", "ac20_old_data_file_still_works ({bookings} file)"]
    and .green.outcome == "passed"'
else
  echo "skip 19: node is not installed"
fi

# 20. Tests that need Docker cannot run in the agent's job: neither passed nor failed,
#     named in the log, and no reason for another red turn or a failed run.
NEEDS_DOCKER="needs Docker, which is not available in the agent's job; CI runs it"
new_project 'keeps one|one'
run_agent docker || fail "a new test that needs Docker should not fail the run, got: $(error_text)"
[ "$(turns)" = "red green " ] || fail "a test that needs Docker should not repeat red, got: $(turns)"
check "only a Docker test" '.red.outcome == "unverified" and .red.reasons == ["not_measured"] and .red.attempts == 1 and .green.outcome == "unverified"'
grep -qF "Not run here: tests/db.test.js > starts a database: ${NEEDS_DOCKER}" "${WORK}/p/.tamma/agent.log" || fail "the log should name the test and why"
grep -q 'Docker and .sudo. are not available in this job' "${WORK}/turns.green" || fail "the prompt should say what the job does not have"
jq -se 'all(.[]; (.failed | index("tests/db.test.js > starts a database") | not) and (has("unavailable") | not))
  and (.[-1].skipped == ["tests/db.test.js > starts a database"]) and (.[-1].tail | test("needs Docker"))' "${WORK}/tmp/tamma-tests.jsonl" >/dev/null \
  || fail "the measurement should count it as not run, got: $(cat "${WORK}/tmp/tamma-tests.jsonl")"

new_project 'keeps one|one'
run_agent docker-and-failing || fail "a Docker test beside a real one should not fail the run, got: $(error_text)"
check "a Docker test beside a real one" '.red.outcome == "passed" and .red.new_failing == ["tests/two.test.js > adds two"] and .green.outcome == "passed"'
[ "$(cat "${WORK}/tmp/tamma-unavailable.json")" = '[{"name":"tests/db.test.js > starts a database","needs":"docker"}]' ] || fail "what could not run should be handed on, got: $(cat "${WORK}/tmp/tamma-unavailable.json")"
new_project 'keeps one|one'
run_agent docker-and-failing none none && fail "the test that can run here must still pass after green"
case "$(error_text)" in "green-tests-failing: tests/two.test.js > adds two."*) ;; *) fail "only the test that can run is named, got: $(error_text)" ;; esac

# 20b. A Docker test that was there before is not new: a red that wrote nothing is refused.
UNAVAILABLE="${WORK}/tmp/tamma-unavailable.json"
new_project $'keeps one|one\nstarts a database|DOCKER'
run_agent none none && fail "a red that wrote no test should be refused beside an old Docker test"
check "an old Docker test is not new" '.red.outcome == "refused" and .red.reasons == ["no_failing_test"]'
# 20c. A test that passed before can run here: failing for want of Docker, it is broken.
new_project 'keeps one|one'
run_agent old-needs-docker none && fail "an old test that now needs Docker should be refused"
check "an old test that now needs Docker is broken" '.red.outcome == "refused" and .red.broken == ["tests/old.test.js > keeps one"]'
jq -se '[.[] | select(.phase == "red")] | length == 2 and all(.[]; .counts.skipped == 0 and (.failed | index("tests/old.test.js > keeps one")))' "${WORK}/tmp/tamma-tests.jsonl" >/dev/null \
  || fail "the measurement should count it as failed, got: $(cat "${WORK}/tmp/tamma-tests.jsonl")"
[ "$(cat "$UNAVAILABLE")" = "[]" ] || fail "a test that ran before is not unavailable, got: $(cat "$UNAVAILABLE")"
# 20d. A guard passed at red, so green may not lose it to Docker.
new_project 'keeps one|one'
run_agent guard-and-failing none code-guard-needs-docker && fail "a guard that now needs Docker should fail green"
check "a guard that now needs Docker" '.green.outcome == "failed" and .green.failing == ["tests/two.test.js > [guard] keeps one"]'

# 21. The whole test command needs Docker: nothing is measured, nothing repeats.
new_project 'keeps one|one'
echo '// NEEDS-DOCKER' >> "${WORK}/p/src/app.js"; git -C "${WORK}/p" commit -qam docker
run_agent failing || fail "a test command that needs Docker should not fail the run, got: $(error_text)"
[ "$(turns)" = "red green " ] || fail "a test command that needs Docker should not repeat red, got: $(turns)"
check "the command needs Docker" '.red.outcome == "unverified" and .green.outcome == "unverified"'
grep -qF "The test command (bash run-tests.sh): ${NEEDS_DOCKER}" "${WORK}/p/.tamma/agent.log" || fail "the log should say the command needs Docker"
[ "$(cat "$UNAVAILABLE")" = '[{"name":"the test command","needs":"docker"}]' ] || fail "the command should be handed on, got: $(cat "$UNAVAILABLE")"

if [ "$failures" -ne 0 ]; then
  echo "${failures} red/green check(s) failed"
  exit 1
fi
echo "red and green checks: all checks passed"
