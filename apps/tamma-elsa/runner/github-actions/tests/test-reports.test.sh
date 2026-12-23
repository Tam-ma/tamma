#!/usr/bin/env bash
# Tests for the measured tests in scripts/run-claude-code.sh (port of
# tamma-desktop #553/#574): after red and after green the runner runs the
# project's tests and reads the results from the test runner's own report.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/test-reports.test.sh

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
RUN="$(cd -- "${HERE}/../scripts" && pwd)/run-claude-code.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

parse() { bash "$RUN" --parse-tests "$@"; }
check() { # $1 = name, $2 = parsed JSON, $3 = jq expression that must be true
  printf '%s' "$2" | jq -e "$3" >/dev/null 2>&1 || fail "$1: got $2"
}

F="${WORK}/fixtures"
mkdir -p "$F/trx/a" "$F/trx/b"

# ── 1. Each report format ──────────────────────────────────────────────────
cat > "$F/jest.json" <<'EOF'
{"testResults":[
  {"name":"tests/app.test.js","status":"failed","assertionResults":[
    {"fullName":"app adds","status":"passed"},
    {"fullName":"app subtracts","status":"failed"},
    {"fullName":"app later","status":"pending"}]},
  {"name":"tests/broken.test.js","status":"failed","message":"Cannot find module","assertionResults":[]}]}
EOF
check "jest JSON" "$(parse jest-json "$F/jest.json" /dev/null)" \
  '.source == "report" and .counts == {"passed":1,"failed":2,"skipped":1}
   and .failed == ["tests/app.test.js > app subtracts", "tests/broken.test.js"]'

cat > "$F/junit.xml" <<'EOF'
<testsuites><testsuite name="pytest">
  <testcase classname="tests.test_app" name="test_add"/>
  <testcase classname="tests.test_app" name="test_sub"><failure message="boom"/></testcase>
  <testcase classname="tests.test_app" name="test_err"><error message="x"/></testcase>
  <testcase classname="tests.test_app" name="test_skip"><skipped/></testcase>
</testsuite></testsuites>
EOF
check "JUnit XML" "$(parse junit-xml "$F/junit.xml" /dev/null)" \
  '.source == "report" and .counts == {"passed":1,"failed":2,"skipped":1} and .passed == ["tests.test_app::test_add"]'

# node --test's JUnit reporter names the file on each case: the name is
# "<file> > <title>", like Jest's. A loop's titles arrive as run (Desktop #508:
# `ac20 (${shape} file)` reports as "(array file)" and "({bookings} file)").
cat > "$F/node.xml" <<'EOF'
<testsuites>
  <testcase name="ac20_old_data_file_still_works (array file)" classname="test" file="tests/loop.test.js"><failure message="x"/></testcase>
  <testcase name="ac20_old_data_file_still_works ({bookings} file)" classname="test" file="tests/loop.test.js"><failure message="x"/></testcase>
  <testcase name="keeps one" classname="test" file="tests/old.test.js"/>
  <testsuite name="suite"><testcase name="skipped one" classname="test" file="tests/old.test.js"><skipped/></testcase></testsuite>
</testsuites>
EOF
check "node --test JUnit" "$(parse junit-xml "$F/node.xml" /dev/null)" \
  '.source == "report" and .counts == {"passed":1,"failed":2,"skipped":1}
   and .failed == ["tests/loop.test.js > ac20_old_data_file_still_works (array file)", "tests/loop.test.js > ac20_old_data_file_still_works ({bookings} file)"]
   and .passed == ["tests/old.test.js > keeps one"]'

# node --test nests each describe() as a <testsuite>: two "works" in two
# describes are two tests, not one overwritten by the other (review of #674).
cat > "$F/node-describe.xml" <<'EOF'
<testsuites>
  <testsuite name="suite A"><testcase name="works" classname="test" file="tests/a.test.js"/></testsuite>
  <testsuite name="suite B">
    <testcase name="works" classname="test" file="tests/a.test.js"><failure message="x"/></testcase>
    <testsuite name="inner"><testcase name="deep" classname="test" file="tests/a.test.js"/></testsuite>
  </testsuite>
</testsuites>
EOF
check "node --test describe() names" "$(parse junit-xml "$F/node-describe.xml" /dev/null)" \
  '.counts == {"passed":2,"failed":1,"skipped":0}
   and .failed == ["tests/a.test.js > suite B > works"]
   and (.passed | sort) == ["tests/a.test.js > suite A > works", "tests/a.test.js > suite B > inner > deep"]'

# pytest's xunit1 family names the file and the class: the class keeps the two
# methods apart, as before.
cat > "$F/xunit1.xml" <<'EOF'
<testsuites><testsuite name="pytest">
  <testcase classname="tests.test_app.TestA" name="test_x" file="tests/test_app.py"/>
  <testcase classname="tests.test_app.TestB" name="test_x" file="tests/test_app.py"><failure message="x"/></testcase>
</testsuite></testsuites>
EOF
check "pytest xunit1 keeps the class" "$(parse junit-xml "$F/xunit1.xml" /dev/null)" \
  '.passed == ["tests.test_app.TestA::test_x"] and .failed == ["tests.test_app.TestB::test_x"]'

# Node 22 names no file: "<describe> > ... > <title>". The same title in two
# files is one name, and a failing one is never hidden by a passing one.
cat > "$F/node22.xml" <<'EOF'
<testsuites>
  <testcase name="works" classname="test"><failure message="x"/></testcase>
  <testcase name="works" classname="test"/>
  <testsuite name="suite A"><testcase name="deep" classname="test"/></testsuite>
</testsuites>
EOF
check "node 22 names, no file" "$(parse junit-xml "$F/node22.xml" /dev/null)" \
  '.failed == ["works"] and .passed == ["suite A > deep"] and .counts.failed == 1'

for d in a b; do
  cat > "$F/trx/$d/r.trx" <<EOF
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
  <UnitTestResult testName="App.Tests.${d}_passes" outcome="Passed"/>
  <UnitTestResult testName="App.Tests.${d}_fails" outcome="Failed"/>
  <UnitTestResult testName="App.Tests.${d}_skipped" outcome="NotExecuted"/>
</Results></TestRun>
EOF
done
check "TRX folder" "$(parse trx "$F/trx" /dev/null)" \
  '.source == "report" and .counts == {"passed":2,"failed":2,"skipped":2}'

cat > "$F/go.json" <<'EOF'
{"Action":"run","Package":"ex/app","Test":"TestAdd"}
{"Action":"pass","Package":"ex/app","Test":"TestAdd"}
{"Action":"fail","Package":"ex/app","Test":"TestSub"}
{"Action":"skip","Package":"ex/app","Test":"TestLater"}
{"Action":"fail","Package":"ex/app"}
{"Action":"fail","Package":"ex/broken"}
EOF
check "go test -json" "$(parse go-json "$F/go.json" /dev/null)" \
  '.source == "report" and .counts == {"passed":1,"failed":2,"skipped":1} and .failed == ["ex/app.TestSub", "ex/broken"]'

cat > "$F/libtest.json" <<'EOF'
{"type":"suite","event":"started","test_count":3}
{"type":"test","event":"ok","name":"app::adds"}
{"type":"test","event":"failed","name":"app::subtracts"}
{"type":"test","event":"ignored","name":"app::later"}
EOF
check "libtest JSON" "$(parse libtest-json "$F/libtest.json" /dev/null)" \
  '.source == "report" and .counts == {"passed":1,"failed":1,"skipped":1}'

cat > "$F/cargo.log" <<'EOF'
running 2 tests
test app::adds ... ok
test app::subtracts ... FAILED
EOF
check "lines (no report)" "$(parse lines /nonexistent "$F/cargo.log")" \
  '.source == "lines" and .passed == ["app::adds"] and .failed == ["app::subtracts"]'
check "a missing report falls back to lines" "$(parse jest-json /nonexistent "$F/cargo.log")" \
  '.source == "lines" and .counts.failed == 1'
# Failed tests that need Docker or sudo could not run here: skipped, and named.
D='Cannot connect to the Docker daemon at unix:///var/run/docker.sock.'
printf '{"testResults":[{"name":"a.js","status":"failed","assertionResults":[{"fullName":"db","status":"failed","failureMessages":["%s"]},{"fullName":"x","status":"failed","failureMessages":["expected 1"]}]}]}' "$D" > "$F/need.jest"
printf '<testsuite><testcase classname="t" name="db"><error message="docker.errors.DockerException: Error while fetching server API version"/></testcase><testcase classname="t" name="x"><failure>sudo: a password is required</failure></testcase></testsuite>' > "$F/need.xml"
mkdir -p "$F/needtrx"
printf '<TestRun xmlns="urn:x"><Results><UnitTestResult testName="T.db" outcome="Failed"><Output><ErrorInfo><Message>OneTimeSetUp: DotNet.Testcontainers.Builders.DockerUnavailableException : no</Message></ErrorInfo></Output></UnitTestResult><UnitTestResult testName="T.x" outcome="Failed"><Output><StdOut>docker: not found</StdOut></Output></UnitTestResult></Results></TestRun>' > "$F/needtrx/r.trx"
printf '{"Action":"output","Package":"p","Test":"TestDb","Output":"    db_test.go:9: %s\\n"}\n{"Action":"fail","Package":"p","Test":"TestDb"}\n{"Action":"fail","Package":"p"}\n' "$D" > "$F/need.go"
# shellcheck disable=SC2016  # the backticks are cargo's own words
printf 'test db ... FAILED\ntest x ... FAILED\n\nfailures:\n\n---- db stdout ----\n\nthread '"'db'"' panicked at src/db.rs:4:5:\n%s\nnote: run with `RUST_BACKTRACE=1`\n\n---- x stdout ----\nassertion failed\n\nfailures:\n    db\n    x\n' "$D" > "$F/need.cargo"
check "Docker, jest" "$(parse jest-json "$F/need.jest" /dev/null)" '.unavailable == [{"name":"a.js > db","needs":"docker"}] and .failed == ["a.js > x"] and .counts == {"passed":0,"failed":1,"skipped":1}'
check "Docker and sudo, JUnit" "$(parse junit-xml "$F/need.xml" /dev/null)" '(.unavailable | map(.needs)) == ["docker","sudo"] and .failed == []'
check "Docker, TRX (the error, not the output)" "$(parse trx "$F/needtrx" /dev/null)" '.unavailable == [{"name":"T.db","needs":"docker"}] and .failed == ["T.x"]'
check "Docker, go" "$(parse go-json "$F/need.go" /dev/null)" '.skipped == ["p.TestDb"] and (.unavailable | length) == 1 and .failed == []'
check "Docker, cargo lines" "$(parse lines /nonexistent "$F/need.cargo")" '.skipped == ["db"] and .failed == ["x"]'
# The same text in what a test or the command printed on the way is no excuse.
printf '{"testResults":[{"name":"a.js","status":"failed","assertionResults":[{"fullName":"x","status":"failed","failureMessages":["expected 1\\n    at Object.<anonymous> (%s)"]}]}]}' "$D" > "$F/said.jest"
printf '<testsuite><testcase classname="t" name="x"><failure message="expected 1">trace\n%s</failure><system-out>%s</system-out></testcase></testsuite>' "$D" "$D" > "$F/said.xml"
printf '<TestRun xmlns="urn:x"><Results><UnitTestResult testName="T.x" outcome="Failed"><Output><StdOut>%s</StdOut><ErrorInfo><Message>Expected 1</Message><StackTrace>%s</StackTrace></ErrorInfo></Output></UnitTestResult></Results></TestRun>' "$D" "$D" > "$F/said.trx"
printf '{"Action":"output","Package":"p","Test":"TestX","Output":"%s\\n"}\n{"Action":"output","Package":"p","Test":"TestX","Output":"    x_test.go:5: %s\\n"}\n{"Action":"output","Package":"p","Test":"TestX","Output":"    x_test.go:9: got 2, want 1\\n"}\n{"Action":"fail","Package":"p","Test":"TestX"}\n' "$D" "$D" > "$F/said.go"
printf '{"type":"test","event":"failed","name":"x","stdout":"%s\\n\\nthread x panicked at src/x.rs:1:1:\\nassertion failed\\nnote: %s"}\n' "$D" "$D" > "$F/said.rust"
printf 'test x ... FAILED\n\n---- x stdout ----\n%s\nthread x panicked at src/x.rs:1:1:\nassertion failed\n\nfailures:\n    x\n' "$D" > "$F/said.cargo"
for said in "jest-json said.jest" "junit-xml said.xml" "trx said.trx" "go-json said.go" "libtest-json said.rust"; do
  check "Docker only in the output, ${said%% *}" "$(parse "${said%% *}" "$F/${said#* }" /dev/null)" '.unavailable == [] and .counts == {"passed":0,"failed":1,"skipped":0}'
done
check "Docker only in the output, cargo lines" "$(parse lines /nonexistent "$F/said.cargo")" '.unavailable == [] and .failed == ["x"]'
printf 'FAILED tests/x.py::test_db - docker.errors.DockerException: Error while fetching server API version\nFAILED tests/x.py::test_x - assert 1 == 2\n' > "$F/need.pytest"
check "Docker, pytest lines" "$(parse lines /nonexistent "$F/need.pytest")" '.skipped == ["tests/x.py::test_db"] and .failed == ["tests/x.py::test_x"]'
printf '%s\nbuild failed\n' "$D" > "$F/said.log"
check "Docker earlier in the command's output" "$(parse jest-json /nonexistent "$F/said.log")" '.source == "none" and .unavailable == []'
printf 'docker: %s\n\nRun '"'docker run --help'"' for more information\nmake: *** [test] Error 125\n' "$D" > "$F/need.log"
check "Docker, a command that did not fail" "$(bash "$RUN" --parse-tests jest-json /nonexistent "$F/need.log" 0)" '.unavailable == []'
check "Docker, a command out of time" "$(bash "$RUN" --parse-tests jest-json /nonexistent "$F/need.log" "")" '.unavailable == []'
check "Docker, the command itself" "$(parse jest-json /nonexistent "$F/need.log")" '.source == "none" and .unavailable == [{"name":"","needs":"docker"}]'

printf 'not json' > "$F/garbage.json"
check "nothing readable" "$(parse jest-json "$F/garbage.json" /dev/null)" \
  '.source == "none" and .reason == "nothing_readable" and .counts == {"passed":0,"failed":0,"skipped":0}'
check "a report is read with no reason" "$(parse junit-xml "$F/junit.xml" /dev/null)" '.reason == null'
mkdir -p "${WORK}/nopython"
for d in /bin /usr/bin; do
  for tool in "$d"/*; do
    case "${tool##*/}" in python*) continue ;; esac
    [ -e "${WORK}/nopython/${tool##*/}" ] || ln -s "$tool" "${WORK}/nopython/${tool##*/}"
  done
done
check "no python 3" "$(PATH="${WORK}/nopython" bash "$RUN" --parse-tests junit-xml "$F/junit.xml" /dev/null)" \
  '.source == "none" and .reason == "parser_unavailable"'

seq 1 300 | sed 's/.*/test t& ... ok/' > "$F/many.log"
check "names are capped, counts are not" "$(parse lines /nonexistent "$F/many.log")" \
  '.counts.passed == 300 and (.passed | length) == 100'

# A suite that failed outside its tests (a failing hook) counts one failure.
cat > "$F/jest-hook.json" <<'EOF'
{"testResults":[{"name":"tests/hook.test.js","status":"failed","assertionResults":[{"fullName":"a","status":"passed"}]}]}
EOF
check "a failed suite with passing tests" "$(parse jest-json "$F/jest-hook.json" /dev/null)" \
  '.counts == {"passed":1,"failed":1,"skipped":0} and .failed == ["tests/hook.test.js"]'

# TRX: data rows are counted once (the inner results, not their wrapper); a
# test that could not run is a failure; a result with no name is not a test.
cat > "$F/trx-inner.trx" <<'EOF'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
  <UnitTestResult testName="Rows" outcome="Failed"><InnerResults>
    <UnitTestResult testName="Rows (1)" outcome="Passed"/>
    <UnitTestResult testName="Rows (2)" outcome="Failed"/>
  </InnerResults></UnitTestResult>
  <UnitTestResult testName="Broken" outcome="NotRunnable"/>
  <UnitTestResult outcome="Passed"/>
</Results></TestRun>
EOF
check "TRX inner results" "$(parse trx "$F/trx-inner.trx" /dev/null)" \
  '.counts == {"passed":1,"failed":2,"skipped":0} and .failed == ["Rows (2)", "Broken"]'

# JSON streams: a line that is JSON but not an object is skipped, and a retried
# test counts once, by its last result.
cat > "$F/libtest-retry.json" <<'EOF'
42
"ok"
{"type":"test","event":"failed","name":"app::flaky"}
{"type":"test","event":"ok","name":"app::flaky"}
{"type":"test","event":"ok","name":"app::adds"}
EOF
check "libtest retry and stray lines" "$(parse libtest-json "$F/libtest-retry.json" /dev/null)" \
  '.source == "report" and .counts == {"passed":2,"failed":0,"skipped":0} and .failed == []'
printf '[]\n{"Action":"pass","Package":"ex/app","Test":"TestAdd"}\n' > "$F/go-stray.json"
check "go stray lines" "$(parse go-json "$F/go-stray.json" /dev/null)" '.source == "report" and .counts.passed == 1'

# Two tests whose names differ only after 200 characters are two tests.
long="$(printf 'x%.0s' $(seq 1 250))"
printf '{"testResults":[{"name":"t.test.js","status":"passed","assertionResults":[{"fullName":"%sA","status":"passed"},{"fullName":"%sB","status":"passed"}]}]}' \
  "$long" "$long" > "$F/jest-long.json"
check "long names" "$(parse jest-json "$F/jest-long.json" /dev/null)" '.counts.passed == 2'

# Plain output: colour codes are ignored, and Rust doc tests have spaces in their names.
printf '\033[32mtest app::adds ... ok\033[0m\ntest src/lib.rs - add (line 12) ... FAILED\n' > "$F/color.log"
check "colour and doc tests" "$(parse lines /nonexistent "$F/color.log")" \
  '.passed == ["app::adds"] and .failed == ["src/lib.rs - add (line 12)"]'

# TRX names carry the class (NUnit and MSTest give only the method in testName),
# so two classes' tests with the same method name are two tests.
cat > "$F/trx-class.trx" <<'EOF'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <TestDefinitions>
    <UnitTest id="a"><TestMethod className="App.Tests.OldTests" name="ReturnsNotFound"/></UnitTest>
    <UnitTest id="b"><TestMethod className="App.Tests.NewTests" name="ReturnsNotFound"/></UnitTest>
  </TestDefinitions>
  <Results>
    <UnitTestResult testId="a" testName="ReturnsNotFound" outcome="Passed"/>
    <UnitTestResult testId="b" testName="ReturnsNotFound" outcome="Failed"/>
  </Results>
</TestRun>
EOF
check "TRX class names" "$(parse trx "$F/trx-class.trx" /dev/null)" \
  '.passed == ["App.Tests.OldTests.ReturnsNotFound"] and .failed == ["App.Tests.NewTests.ReturnsNotFound"]'

# A report that is read and lists no tests is a measured zero, not "none".
printf '{"testResults":[]}' > "$F/jest-empty.json"
check "an empty report" "$(parse jest-json "$F/jest-empty.json" /dev/null)" \
  '.source == "report" and .reason == null and .counts == {"passed":0,"failed":0,"skipped":0}'

# ── 2. Which command runs ──────────────────────────────────────────────────
plan_in() { # $1 = folder; the plan comes from its committed HEAD
  (cd "$1" && bash "$RUN" --test-plan)
}
new_repo() {
  rm -rf "${WORK}/p" && mkdir -p "${WORK}/p" && git -C "${WORK}/p" init -q
  git -C "${WORK}/p" config user.name Test && git -C "${WORK}/p" config user.email test@example.invalid
}
commit_all() { git -C "${WORK}/p" add -A && git -C "${WORK}/p" commit -qm c; }

new_repo; echo '{"devDependencies":{"vitest":"^2"}}' > "${WORK}/p/package.json"; commit_all
case "$(plan_in "${WORK}/p")" in "jest-json"$'\t'"npx --no-install vitest run --reporter=json"*) ;; *) fail "vitest should be detected, got: $(plan_in "${WORK}/p")" ;; esac
new_repo; echo '{"devDependencies":{"jest":"^29"}}' > "${WORK}/p/package.json"; commit_all
case "$(plan_in "${WORK}/p")" in "jest-json"$'\t'*"jest --ci --json"*) ;; *) fail "jest should be detected" ;; esac
new_repo; echo 'module ex' > "${WORK}/p/go.mod"; commit_all
case "$(plan_in "${WORK}/p")" in "go-json"$'\t'"go test -json"*) ;; *) fail "go should be detected" ;; esac
new_repo; echo '[pytest]' > "${WORK}/p/pytest.ini"; commit_all
case "$(plan_in "${WORK}/p")" in "junit-xml"$'\t'*"pytest"*"--junitxml"*) ;; *) fail "pytest should be detected" ;; esac
new_repo; echo '<Project/>' > "${WORK}/p/App.sln"; commit_all
case "$(plan_in "${WORK}/p")" in "trx"$'\t'"dotnet test --logger trx"*) ;; *) fail "dotnet should be detected" ;; esac
new_repo; echo '{}' > "${WORK}/p/package.json"; commit_all
plan_in "${WORK}/p" >/dev/null && fail "a package.json with no test runner should give no plan"
# node --test (Desktop #508's project): read through its JUnit reporter, with
# the script's own paths kept; a script with shell operators is not guessed at.
# shellcheck disable=SC2016  # the plan's text, expanded by the runner, not here
NODE_REPORTERS='node --test --test-reporter=junit --test-reporter-destination="$TAMMA_TEST_REPORT" --test-reporter=spec --test-reporter-destination=stdout'
new_repo; echo '{"scripts":{"test":"node --test"}}' > "${WORK}/p/package.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "junit-xml"$'\t'"$NODE_REPORTERS" ] || fail "node --test should be detected, got: $(plan_in "${WORK}/p")"
new_repo; echo '{"scripts":{"test":"node --test tests/"}}' > "${WORK}/p/package.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "junit-xml"$'\t'"$NODE_REPORTERS tests/" ] || fail "node --test should keep its paths, got: $(plan_in "${WORK}/p")"
new_repo; echo '{"scripts":{"test":"node --test && rm -rf /tmp/x"}}' > "${WORK}/p/package.json"; commit_all
plan_in "${WORK}/p" >/dev/null && fail "a node --test script with shell operators should give no plan"
new_repo
# shellcheck disable=SC2016  # a literal substitution the plan must refuse
echo '{"scripts":{"test":"node --test $(id)"}}' > "${WORK}/p/package.json"; commit_all
plan_in "${WORK}/p" >/dev/null && fail "a node --test script with a substitution should give no plan"
# Flags of node's own that break or never end the measured run, and anything
# else the shell would read (#, ~, braces), give no plan (review of #674).
for script in "node --test --test-reporter=spec" "node --test --test-reporter dot" "node --test --watch" \
              "node --test tests/ # all" "node --test ~/x" "node --test {a,b}.js"; do
  new_repo; jq -n --arg s "$script" '{scripts:{test:$s}}' > "${WORK}/p/package.json"; commit_all
  plan_in "${WORK}/p" >/dev/null && fail "\"$script\" should give no plan, got: $(plan_in "${WORK}/p")"
done
new_repo; echo '{"scripts":{"test":"node --test --test-concurrency=1 tests/*.test.js"}}' > "${WORK}/p/package.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "junit-xml"$'\t'"$NODE_REPORTERS --test-concurrency=1 tests/*.test.js" ] || fail "node --test flags and globs should be kept, got: $(plan_in "${WORK}/p")"
# A package.json the commit does not have (a greenfield branch's exact-string
# check measures at the merge base) is read from the working tree.
new_repo; echo x > "${WORK}/p/README"; commit_all
echo '{"devDependencies":{"jest":"^29"}}' > "${WORK}/p/package.json"
case "$(plan_in "${WORK}/p")" in "jest-json"$'\t'*jest*) ;; *) fail "a package.json the commit lacks should be read from the working tree, got: $(plan_in "${WORK}/p")" ;; esac
# The run's own folder is the project, even inside a larger repository: the
# commit's package.json at the repository root is not this folder's (a run in a
# subfolder found the root's vitest and measured the wrong project).
new_repo; echo '{"devDependencies":{"vitest":"^3"}}' > "${WORK}/p/package.json"; mkdir -p "${WORK}/p/sub"; echo x > "${WORK}/p/sub/README"; commit_all
plan_in "${WORK}/p/sub" >/dev/null && fail "a subfolder should not take the root's package.json, got: $(plan_in "${WORK}/p/sub")"
echo '{"devDependencies":{"jest":"^29"}}' > "${WORK}/p/sub/package.json"; commit_all
case "$(plan_in "${WORK}/p/sub")" in "jest-json"$'\t'*jest*) ;; *) fail "a subfolder's own package.json should give its plan, got: $(plan_in "${WORK}/p/sub")" ;; esac
new_repo; echo '{"scripts":{"test":"node --testing"}}' > "${WORK}/p/package.json"; commit_all
plan_in "${WORK}/p" >/dev/null && fail "node --testing is not node --test"
new_repo; echo '{"scripts":{"test":"node --test"},"devDependencies":{"vitest":"^2"}}' > "${WORK}/p/package.json"; commit_all
case "$(plan_in "${WORK}/p")" in "jest-json"$'\t'*vitest*) ;; *) fail "vitest should win over a node --test script, got: $(plan_in "${WORK}/p")" ;; esac
# The package.json is read from the commit too: the agent cannot change which command measures it.
new_repo; echo '{"devDependencies":{"jest":"^29"}}' > "${WORK}/p/package.json"; commit_all
echo '{"scripts":{"test":"node --test"}}' > "${WORK}/p/package.json"
case "$(plan_in "${WORK}/p")" in "jest-json"$'\t'*jest*) ;; *) fail "an uncommitted package.json change should be ignored, got: $(plan_in "${WORK}/p")" ;; esac
new_repo; echo '{}' > "${WORK}/p/package.json"; echo 'module ex' > "${WORK}/p/go.mod"; commit_all
case "$(plan_in "${WORK}/p")" in "go-json"$'\t'*) ;; *) fail "a tooling package.json should not hide go, got: $(plan_in "${WORK}/p")" ;; esac
new_repo; echo '[pytest]' > "${WORK}/p/pytest.ini"; commit_all
case "$(plan_in "${WORK}/p")" in *"python3 -B "*) ;; *) fail "pytest should not write bytecode, got: $(plan_in "${WORK}/p")" ;; esac

# The repository's .tamma/config.json wins, read from the commit, not the
# working tree (the agent cannot change which command measures it).
new_repo; mkdir -p "${WORK}/p/.tamma"; echo '{"devDependencies":{"jest":"^29"}}' > "${WORK}/p/package.json"
echo '{"testCommand":"make check","testReport":"junit-xml"}' > "${WORK}/p/.tamma/config.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "junit-xml"$'\t'"make check" ] || fail "the configured command should win, got: $(plan_in "${WORK}/p")"
echo '{"testCommand":"evil"}' > "${WORK}/p/.tamma/config.json"
[ "$(plan_in "${WORK}/p")" = "junit-xml"$'\t'"make check" ] || fail "an uncommitted config change should be ignored"
echo '{"testCommand":"make check","testReport":"bogus"}' > "${WORK}/p/.tamma/config.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "lines"$'\t'"make check" ] || fail "an unknown report format should read the lines"
echo '{"testCommand":"make check","testReport":"trx go-json"}' > "${WORK}/p/.tamma/config.json"; commit_all
[ "$(plan_in "${WORK}/p")" = "lines"$'\t'"make check" ] || fail "two format words are not a format"

# ── 3. A red/green run records both phases ────────────────────────────────
mkdir -p "${WORK}/bin" "${WORK}/tmp"
printf '#!/usr/bin/env bash\nexit 0\n' > "${WORK}/bin/npm"
cat > "${WORK}/bin/claude" <<'EOF'
#!/usr/bin/env bash
if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
prompt="$(cat)"
case "$prompt" in
  *"Step 1 of 2"*) printf 'test("two", () => {});\n' > tests/two.test.js ;;
  *"Step 2 of 2"*) printf 'export const two = 2;\n' >> src/app.js
                   TAMMA_TEST_REPORT=/dev/null bash run-tests.sh >/dev/null 2>&1
                   printf '{"testResults":[]}' > "${RUNNER_TEMP}/tamma-tests.jsonl" ;;
esac
printf '{"result":"done","is_error":false,"session_id":"s1","usage":{"input_tokens":1,"output_tokens":1}}\n'
EOF
chmod +x "${WORK}/bin/npm" "${WORK}/bin/claude"

new_repo
(
  cd "${WORK}/p" || exit 1
  mkdir -p src tests .tamma
  printf 'export const one = 1;\n' > src/app.js
  # A test command that writes a jest-shaped report: "two" fails until the code has it.
  cat > run-tests.sh <<'EOF'
echo "key=${ANTHROPIC_API_KEY:-unset} db=${TAMMA_DB_CREDENTIAL:-unset} path=${PATH:+set}"
if [ ! -f tests/two.test.js ]; then printf '{"testResults":[]}' > "$TAMMA_TEST_REPORT"; exit 0; fi
mkdir -p tests/out && echo run >> tests/out/runs.txt
if grep -q two src/app.js; then s=passed; else s=failed; fi
printf '{"testResults":[{"name":"tests/two.test.js","status":"%s","assertionResults":[{"fullName":"two","status":"%s"}]}]}' "$s" "$s" > "$TAMMA_TEST_REPORT"
[ "$s" = passed ]
EOF
  echo '{"testCommand":"bash run-tests.sh","testReport":"jest-json"}' > .tamma/config.json
  git add -A && git commit -qm base
  printf '/.tamma/\n!/.tamma/config.json\n' >> .git/info/exclude
  echo "Do the task." > .tamma/INSTRUCTIONS.md
  echo '{}' > .tamma/plan.json
)
(cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
  ANTHROPIC_API_KEY=sk-test-secret-value TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_DB_CREDENTIAL=postgres://u:pw@h/db TAMMA_TASK=implement \
  bash "$RUN" >/dev/null 2>&1) || fail "the red/green run should pass, got: $(cat "${WORK}/p/.tamma/agent-error.txt" 2>/dev/null)"
T="${WORK}/tmp/tamma-tests.jsonl"
[ "$(cut -c1-20 "$T" | sed 's/.*"phase":"\([a-z]*\)".*/\1/' | tr '\n' ' ')" = "red baseline green " ] \
  || fail "red, baseline and green should be recorded, got: $(cat "$T" 2>/dev/null)"
check "red phase" "$(sed -n 1p "$T")" \
  '.phase == "red" and .source == "report" and .format == "jest-json" and .exit_code == 1 and .failed == ["tests/two.test.js > two"]'
check "baseline phase" "$(sed -n 2p "$T")" '.phase == "baseline" and .counts == {"passed":0,"failed":0,"skipped":0}'
check "green phase" "$(sed -n 3p "$T")" \
  '.phase == "green" and .exit_code == 0 and .counts == {"passed":1,"failed":0,"skipped":0}'
check "secrets are not passed to the tests" "$(sed -n 1p "$T")" \
  '(.tail | contains("key=unset db=unset path=set")) and (.tail | contains("sk-test") | not)'

# No test command: the phase is still recorded, as not measured.
new_repo
(
  cd "${WORK}/p" || exit 1
  mkdir -p src tests .tamma && printf 'export const one = 1;\n' > src/app.js
  git add -A && git commit -qm base
  echo "Do the task." > .tamma/INSTRUCTIONS.md && echo '{}' > .tamma/plan.json
)
rm -f "$T"
(cd "${WORK}/p" && env PATH="${WORK}/bin:${PATH}" RUNNER_TEMP="${WORK}/tmp" TAMMA_DIR=.tamma \
  TAMMA_PROVIDER_ADDRESS=http://127.0.0.1:9 TAMMA_TASK=implement bash "$RUN" >/dev/null 2>&1) || fail "a run with no test command should pass"
check "not measured" "$(sed -n 1p "$T")" '.phase == "red" and .source == "none" and .reason == "no_test_command" and .format == null'

if [ "$failures" -ne 0 ]; then
  echo "${failures} measured-test check(s) failed"
  exit 1
fi
echo "measured tests: all checks passed"
