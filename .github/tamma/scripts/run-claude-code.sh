#!/usr/bin/env bash
# tamma-runner-version: 1.28.0
#
# Tamma runner — claude-code provider (story 40-1, AC2/AC6).
#
# Contract with tamma-agent.yml: read .tamma/INSTRUCTIONS.md, edit the working
# tree in place, and leave behind
#   .tamma/agent.log         human-readable log (tail becomes agent_log_summary)
#   .tamma/tokens            integer token count (0 if unknown)
#   .tamma/agent-version     agent CLI version string
#   .tamma/agent-error.txt   one-line reason, ONLY when this script fails
#   .tamma/failure-kind      why the agent stopped (closed code), ONLY when it failed
#                            (missing_tool: it could not install a program it needs;
#                            waiting_on_person: it asked the person a question)
# Committing, pushing and result.json assembly belong to the workflow and to
# collect-results.sh — never to this script.
#
# Exit codes: 0 ok · 64 usage/precondition · 70 agent failed · 78 missing secret.
# Any non-zero exit is fail-SAFE: the workflow still collects and uploads a
# result.json with success:false, so Tamma sees a reason instead of a silence.

set -euo pipefail

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
LOG="${TAMMA_DIR}/agent.log"
mkdir -p "$TAMMA_DIR"
# The exact-string check runs after the agent and adds to its log.
[ "${1:-}" = "--exact-check" ] || : > "$LOG"

fail() {
  # $1 = exit code, $2 = reason. The reason is what Tamma shows the user, so it
  # must name the fix — never dump command output that could carry a key.
  printf '%s\n' "$2" > "${TAMMA_DIR}/agent-error.txt"
  printf '%s\n' "$2" >> "$LOG"
  echo "::error::$2"
  exit "$1"
}

# ── Red, then green (port of tamma-desktop #553) ───────────────────────────
# A coding run (task=implement with the developer implement-feature action) runs
# the agent twice: red writes the failing tests for the plan slice, then green
# (a fresh session) makes them pass. The tests red wrote define done,
# so green may not change them. Tamma, not the agent, hashes them: each test file
# red added or changed, whole, with line ends made LF (a CRLF checkout is not an
# edit). The hashes stay in this script's memory, where the agent cannot rewrite
# them, and are compared after green: the working tree, the file as HEAD holds it
# if green committed, and no skip-worktree or assume-unchanged bit that would keep
# an edit out of `git add -A`. Older tests (an earlier task's) are not guarded:
# a later task can extend them in its own red step.
#
# A test file is named by the common test layouts (folders and file names below).
# Not guarded: Jest snapshots and build or cache output (bin/, obj/,
# __pycache__/, TestResults/ ...), which the tests' own run rewrites.
is_test_path() {
  local path="/$1" base="${1##*/}"
  case "$path" in
    */__snapshots__/*|*/__pycache__/*|*.pyc|*/.pytest_cache/*|*/bin/*|*/obj/*|*/TestResults/*|*/node_modules/*|*/coverage/*|*/target/*) return 1 ;;
    */test/*|*/tests/*|*/Test/*|*/Tests/*|*/UnitTests/*|*/__tests__/*|*/spec/*|*/e2e/*|*/testdata/*|*/__mocks__/*|*/__fixtures__/*) return 0 ;;
    *.Tests/*|*.Test/*|*.UnitTests/*|*.IntegrationTests/*|*.Specs/*) return 0 ;;
    # Top-level fixtures (src/fixtures/ can be product code), as in Desktop's is_test_path.
    /fixtures/*|/Fixtures/*) return 0 ;;
  esac
  # A test-support folder: testutils/, test_helpers/, test-support/.
  local dir="${1%/*}" d
  [ "$dir" != "$1" ] || dir=""
  while [ -n "$dir" ]; do
    d="${dir##*/}"
    d="$(printf '%s' "${d//[_-]/}" | tr '[:upper:]' '[:lower:]')"
    case "$d" in test*util*|test*helper*|test*support*) return 0 ;; esac
    [ "${dir%/*}" != "$dir" ] || break
    dir="${dir%/*}"
  done
  case "$base" in
    *.test.*|*.spec.*|*_test.*|*_spec.*|*.cy.*|test_*.py|conftest.py) return 0 ;;
    *Test.cs|*Tests.cs|*Test.java|*Tests.java|*Test.kt|*Tests.kt|*Test.swift|*Tests.swift) return 0 ;;
    *Test.js|*Test.ts|*Test.php|*Spec.scala|*Spec.kt) return 0 ;;
  esac
  return 1
}

sha256_stdin() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum | cut -d' ' -f1; else shasum -a 256 | cut -d' ' -f1; fi
}

# One file's hash: its bytes with every CR removed; a link hashes its target
# text; a missing file is "missing"; a file that cannot be read is "unreadable".
red_test_hash() {
  if [ -L "$1" ]; then
    printf 'link:%s' "$(readlink "$1")" | sha256_stdin
  elif [ -f "$1" ]; then
    if [ -r "$1" ]; then tr -d '\r' < "$1" | sha256_stdin; else printf 'unreadable'; fi
  elif [ -e "$1" ]; then
    printf 'not-a-file'
  else
    printf 'missing'
  fi
}

# The test files changed in the working tree since commit $1 (tracked or new),
# NUL-separated. Exit 2 when a name holds a line break (it could not be
# guarded, so the caller fails closed).
red_changed_tests() {
  local f
  { git -c core.quotepath=off diff --name-only -z --no-renames "$1" -- \
      && git -c core.quotepath=off ls-files -o --exclude-standard -z; } \
    | while IFS= read -r -d '' f; do
        case "$f" in *$'\n'*) exit 2 ;; esac
        if is_test_path "$f"; then printf '%s\0' "$f"; fi
      done
}

# "<hash>  <path>" for each NUL-separated path on stdin, sorted by path.
red_test_hashes() {
  local f
  while IFS= read -r -d '' f; do
    printf '%s  %s\n' "$(red_test_hash "$f")" "$f"
  done | LC_ALL=C sort -k2 -u
}

# Red's tests after its second turn, from "<hash>  <path>" lines on stdin (the
# test files changed now): the ones red's first turn wrote ($1, its hashes) and
# the ones that changed after the tests ran ($2, the hashes then).
red_retry_tests() {
  awk 'function path(l) { return substr(l, index(l, "  ") + 2) }
       function hash(l) { return substr(l, 1, index(l, "  ") - 1) }
       FILENAME == ARGV[1] { if ($0 != "") first[path($0)] = 1; next }
       FILENAME == ARGV[2] { if ($0 != "") ran[path($0)] = hash($0); next }
       $0 != "" { p = path($0); if ((p in first) || !(p in ran) || ran[p] != hash($0)) print }' \
    <(printf '%s\n' "$1") <(printf '%s\n' "$2") -
}

# The guarded paths green changed, comma-separated (empty when none did).
# $1 = the hashes, $2 = the commit red started from.
red_tests_edited() {
  local line hash path edited="" head flags
  head="$(git rev-parse HEAD 2>/dev/null || true)"
  while IFS= read -r line; do
    [ -n "$line" ] || continue
    hash="${line%%  *}"
    path="${line#*  }"
    flags="$(git ls-files -v -- "$path" 2>/dev/null | cut -c1)"
    if [ "$(red_test_hash "$path")" != "$hash" ] \
        || case "$flags" in [a-z]|S) true ;; *) false ;; esac \
        || { [ "$head" != "$2" ] && git cat-file -e "HEAD:${path}" 2>/dev/null \
             && [ "$(git cat-file blob "HEAD:${path}" | tr -d '\r' | sha256_stdin)" != "$hash" ]; }; then
      edited="${edited}${edited:+, }${path}"
    fi
  done <<< "$1"
  printf '%s' "$edited"
}

# Which runs split into red and green: a coding run, task=implement with the
# developer implement-feature action (the default). Infrastructure tasks, fixes,
# reviews and the rest run once.
# The commit red starts from: HEAD, or, when this run goes on from work an earlier
# run pushed as partial (trailer Tamma-Partial: it stopped to ask the person, or at
# a provider limit), the commit below those partial commits. Red's tests in them
# are still red's, so green may not edit them.
red_start_commit() {
  local c parent
  c="$(git rev-parse HEAD 2>/dev/null)" || return 1
  while [ -n "$(git log -1 --format='%(trailers:key=Tamma-Partial,valueonly)' "$c" 2>/dev/null | tr -d '[:space:]')" ]; do
    parent="$(git rev-parse -q --verify "${c}^" 2>/dev/null)" || break
    c="$parent"
  done
  printf '%s\n' "$c"
}

runs_red_then_green() {
  [ "${TAMMA_TASK:-implement}" = "implement" ] || return 1
  local action
  action="$(jq -r '.tammaAction // "implement-feature"' "${TAMMA_DIR}/plan.json" 2>/dev/null || echo implement-feature)"
  [ "$action" = "implement-feature" ]
}

# ── Measured tests (port of tamma-desktop #553/#574) ───────────────────────
# After red and after green the runner runs the project's tests itself and reads
# which tests ran, passed, failed and were skipped from the test runner's own
# machine-readable report (jest/vitest JSON, pytest and node --test JUnit XML, dotnet TRX,
# `go test -json`, libtest JSON from cargo-nextest). No reader of test sources.
# Reading the plain output is a recorded fallback (source "lines") for a
# runner with no report. Each phase is one JSON line in TESTS_FILE, which
# collect-results.sh passes on as result.json "tests". The agent can write the
# runner temp folder and its code runs inside the tests, so the measurement is
# evidence for the engine, never a trusted verdict.
TEST_TIMEOUT_SECONDS="${TAMMA_TEST_TIMEOUT_SECONDS:-900}"
case "$TEST_TIMEOUT_SECONDS" in (''|*[!0-9]*) TEST_TIMEOUT_SECONDS=900 ;; esac
[ "$TEST_TIMEOUT_SECONDS" -gt 0 ] 2>/dev/null || TEST_TIMEOUT_SECONDS=900
MAX_TEST_NAMES=100
MAX_TEST_TAIL_CHARS=2000
TESTS_FILE="${TAMMA_TESTS_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-tests.jsonl}}"
TEST_LINES=""

# Measure phase $1 and rewrite TESTS_FILE from memory (so a file the agent
# wrote during a turn is replaced). $2 = the commit whose config is read,
# $3 = the key of the full result (default: the phase).
record_tests() {
  local line
  line="$(measure_tests "$1" "$2" "${3:-$1}")" || line=""
  [ -z "$line" ] || TEST_LINES="${TEST_LINES}${line}"$'\n'
  write_tests_file
  [ "$1" = baseline ] || keep_unavailable "${3:-$1}"
}
write_tests_file() {
  [ -n "$TESTS_FILE" ] || return 0
  { rm -rf "$TESTS_FILE" && printf '%s' "$TEST_LINES" > "$TESTS_FILE"; } 2>/dev/null || true
}

# What this job could not run, for collect-results.sh ("unavailable"): the tests of the
# last measurement, and what the agent said about its own work. [{name, needs}]
UNAVAILABLE_FILE="${TAMMA_UNAVAILABLE_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-unavailable.json}}"
UNAVAILABLE_TESTS='[]'
UNAVAILABLE_WORK='[]'
keep_unavailable() { # [<key of a measurement>]
  if [ -n "${1:-}" ]; then
    UNAVAILABLE_TESTS="$(jq -c --argjson cap "$MAX_TEST_NAMES" '[(.unavailable // [])[] | {name: (if .name == "" then "the test command" else .name[0:200] end), needs}] | .[0:$cap]' \
      "${AGENT_HOME}/tests-$1.full.json" 2>/dev/null)" || UNAVAILABLE_TESTS='[]'
  fi
  [ -n "$UNAVAILABLE_FILE" ] || return 0
  { rm -rf "$UNAVAILABLE_FILE" && jq -cn --argjson w "$UNAVAILABLE_WORK" --slurpfile t <(printf '%s' "${UNAVAILABLE_TESTS:-[]}") '$w + $t[0]' > "$UNAVAILABLE_FILE"; } 2>/dev/null || true
}

# The test command and its report format, as "<format>\t<command>". The command
# writes its report to $TAMMA_TEST_REPORT (a file; a folder for trx).
# $1 = the commit whose .tamma/config.json is read (the run's start, so the
# agent cannot change it): "testCommand" plus "testReport" (jest-json,
# junit-xml, trx, go-json, libtest-json or lines; "lines" when absent or
# unknown). Otherwise the project type is detected; package.json is read from
# that commit too, so the agent cannot change which command measures it (a
# package.json the commit does not have is read from the working tree).
test_plan() {
  local config cmd fmt pkg node_args
  config="$(git show "${1}:${TAMMA_DIR}/config.json" 2>/dev/null || true)"
  cmd="$(printf '%s' "$config" | jq -r '.testCommand // empty | strings' 2>/dev/null || true)"
  if [ -n "$cmd" ]; then
    fmt="$(printf '%s' "$config" | jq -r '.testReport // "lines" | strings' 2>/dev/null || echo lines)"
    case "$fmt" in jest-json|junit-xml|trx|go-json|libtest-json|lines) ;; *) fmt=lines ;; esac
    case "$cmd" in *$'\n'*|*$'\t'*) return 1 ;; esac
    printf '%s\t%s\n' "$fmt" "$cmd"
    return 0
  fi
  # "./": this folder's package.json in the commit, not the repository root's.
  if ! pkg="$(git show "${1}:./package.json" 2>/dev/null)"; then
    pkg="$(cat package.json 2>/dev/null || true)"
  fi
  # A "test" script that is node's own runner (port of tamma-desktop #508):
  # "node --test" and its paths or flags, with nothing the shell would read.
  node_args="$(printf '%s' "$pkg" | jq -r '.scripts.test // empty | strings' 2>/dev/null || true)"
  case "$node_args" in
    "node --test"|"node --test "*) node_args="${node_args#node --test}" ;;
    *) node_args="-" ;;
  esac
  # Paths and flags only: letters, digits, spaces and "_./:@,=*?+-". A script
  # with its own reporter (the reporters must pair with destinations) or watch
  # mode (never ends) is not guessed at either; set testCommand instead.
  case "$node_args" in *[!A-Za-z0-9_./:@,=*?+\ -]*|*--test-reporter*|*--watch*) node_args="-" ;; esac
  # shellcheck disable=SC2016  # $TAMMA_TEST_REPORT expands when the command runs
  # A package.json without vitest or jest (tooling only) does not stop the
  # other checks.
  if printf '%s' "$pkg" | jq -e '(.devDependencies.vitest // .dependencies.vitest) != null' >/dev/null 2>&1; then
    printf 'jest-json\t%s\n' 'npx --no-install vitest run --reporter=json --outputFile="$TAMMA_TEST_REPORT"'
  elif printf '%s' "$pkg" | jq -e '(.devDependencies.jest // .dependencies.jest) != null' >/dev/null 2>&1; then
    printf 'jest-json\t%s\n' 'npx --no-install jest --ci --json --outputFile="$TAMMA_TEST_REPORT"'
  elif [ "$node_args" != "-" ]; then
    # The JUnit report names each test as run, so a title built in a loop is
    # read with what the loop gave it; spec keeps the output readable.
    printf 'junit-xml\t%s%s\n' 'node --test --test-reporter=junit --test-reporter-destination="$TAMMA_TEST_REPORT" --test-reporter=spec --test-reporter-destination=stdout' "$node_args"
  elif [ -f go.mod ]; then
    printf 'go-json\t%s\n' 'go test -json ./... > "$TAMMA_TEST_REPORT"'
  elif [ -f Cargo.toml ]; then
    if cargo nextest --version >/dev/null 2>&1; then
      printf 'libtest-json\t%s\n' 'NEXTEST_EXPERIMENTAL_LIBTEST_JSON=1 cargo nextest run --no-fail-fast --message-format libtest-json > "$TAMMA_TEST_REPORT"'
    else
      printf 'lines\t%s\n' 'cargo test --no-fail-fast'
    fi
  elif [ -f pytest.ini ] || [ -f conftest.py ] || grep -qs pytest pyproject.toml setup.cfg tox.ini; then
    printf 'junit-xml\t%s\n' 'python3 -B -m pytest -q -p no:cacheprovider --junitxml="$TAMMA_TEST_REPORT"'
  elif compgen -G '*.sln' >/dev/null || compgen -G '*.slnx' >/dev/null || compgen -G '*.csproj' >/dev/null; then
    printf 'trx\t%s\n' 'dotnet test --logger trx --results-directory "$TAMMA_TEST_REPORT"'
  else
    return 1
  fi
}

# Which tests passed, failed and were skipped, as one JSON object:
# {"source":"report"|"lines"|"none","reason":null|<why none>,"counts":{...},"passed":[...],"failed":[...],"skipped":[...]}.
# A "none" phase says why (no_test_command, parser_unavailable, parser_failed,
# nothing_readable) and never counts as a pass.
# $1 = format, $2 = the report (file or trx folder), $3 = the command's output,
# $4 = most names per list (default MAX_TEST_NAMES), $5 = most characters per name,
# $6 = the command's exit code, empty when it ran out of time.
# A report that is missing or unreadable falls back to the output's lines.
parse_test_report() {
  command -v python3 >/dev/null 2>&1 || { printf '{"source":"none","reason":"parser_unavailable","counts":{"passed":0,"failed":0,"skipped":0},"passed":[],"failed":[],"skipped":[]}'; return 0; }
  python3 -I - "$1" "$2" "$3" "${4:-$MAX_TEST_NAMES}" "${5:-200}" "${6:-}" <<'PY'
import glob, json, os, re, sys
import xml.etree.ElementTree as ET

fmt, report, log, cap, name_chars = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4]), int(sys.argv[5])
exit_code = sys.argv[6]
# Each test's last result, by its full name (a retried test counts once).
results = {}
# Failed tests that could not run here: the agent's user has no Docker and no sudo.
# They are neither passed nor failed; CI runs them. {name: "docker" | "sudo"}
# Only the failure itself counts, never what a test or the command printed on the way.
unavailable = {}
NEEDS = (
    ("docker", re.compile(r"Cannot connect to the Docker daemon|permission denied while trying to connect to the docker"
        r"|Docker is either not running or misconfigured|DockerUnavailableException|Could not find a valid Docker environment"
        r"|Could not find a working container runtime strategy|Error while fetching server API version|rootless Docker not found"
        r"|(?:unix|EACCES|ENOENT):? /var/run/docker\.sock|docker: (?:command )?not found|spawn docker ENOENT", re.I)),
    ("sudo", re.compile(r"sudo: a (?:password|terminal) is required|is not in the sudoers file|sudo: (?:command )?not found", re.I)),
)

def needs(text):
    return next((what for what, rx in NEEDS if text and rx.search(text)), None)

def before_stack(text):
    return re.split(r"\n\s+at ", text, maxsplit=1)[0]

# The failure of a Go test: its panic, or else the last message it gave to t.
def go_failure(said):
    panics = re.findall(r"^panic: (.*?)(?=^\s*$|^goroutine |\Z)", said, re.S | re.M)
    if panics:
        return panics[-1]
    messages = re.findall(r"^[ \t]+\S+\.go:\d+: (.*(?:\n {8}.*)*)", said, re.M)
    return messages[-1] if messages else ""

# The failure of a Rust test: its last panic, or the error it returned.
def rust_failure(said):
    panics = re.findall(r"panicked at (.*?)(?=^note: |^stack backtrace:|\Z)", said, re.S | re.M)
    if panics:
        return panics[-1].split("\n\n", 1)[0]
    last = last_line(said)
    return last if last.startswith("Error: ") else ""

# Lines that tools add after the error itself.
HINTS = re.compile(r"^(?:(?:Run|See) '.*--help'.*|For more help on how to use Docker.*|make(?:\[\d+\])?: \*\*\* .*|npm (?:ERR!|error)( .*)?"
    r"|\s*ELIFECYCLE\s.*|error Command failed with exit code \d+\.?|info Visit https://yarnpkg\.com/.*|exit status \d+|FAIL(\t.*)?)$")

def last_line(text):
    kept = [l for l in COLOUR.sub("", text).splitlines() if l.strip() and not HINTS.match(l)]
    return kept[-1].strip() if kept else ""

def add(kind, name, text=""):
    if not name:
        return
    name = " ".join(str(name).split())
    if name:
        results.pop(name, None)
        unavailable.pop(name, None)
        what = needs(text) if kind == "failed" else None
        if what:
            kind, unavailable[name] = "skipped", what
        results[name] = kind

def local(tag):
    return tag.rsplit("}", 1)[-1]

def rel(path):
    try:
        return os.path.relpath(path) if os.path.isabs(path) else path
    except ValueError:
        return path

def objects(path):
    for line in open(path, encoding="utf-8", errors="replace"):
        try:
            e = json.loads(line)
        except ValueError:
            continue
        if isinstance(e, dict):
            yield e

def jest(path):
    data = json.load(open(path, encoding="utf-8", errors="replace"))
    for suite in data.get("testResults") or []:
        file = rel(suite.get("name") or suite.get("testFilePath") or "")
        results_ = suite.get("assertionResults") or suite.get("testResults") or []
        for a in results_:
            name = "%s > %s" % (file, a.get("fullName") or a.get("title") or "")
            status = a.get("status")
            add("passed" if status == "passed" else "failed" if status == "failed" else "skipped", name,
                "\n".join(before_stack(str(m)) for m in a.get("failureMessages") or []))
        # A file that failed outside its tests (it did not load, or a hook
        # failed) counts as one failed test named by the file.
        if suite.get("status") == "failed" and not any(a.get("status") == "failed" for a in results_):
            add("failed", file, before_stack(str(suite.get("message") or suite.get("failureMessage") or "")))

def junit(path):
    # node --test puts each describe() or parent test around its cases as a
    # <testsuite> and marks its cases with classname "test": the name is
    # "<file> > <suite> > ... > <title>", like Jest. Node 22 does not name the
    # file, so there it is "<suite> > ... > <title>". Any other case (pytest,
    # jest-junit) keeps "<classname>::<name>". A name the report holds twice
    # keeps its worse result, so a collision never hides a failing test.
    rank = {"passed": 0, "skipped": 1, "failed": 2}
    seen = {}
    def walk(el, suites):
        tag = local(el.tag)
        if tag == "testcase":
            cls = el.get("classname") or ""
            if el.get("file") and cls in ("", "test"):
                name = " > ".join([rel(el.get("file"))] + suites + [el.get("name") or ""])
            elif cls == "test":
                name = " > ".join(suites + [el.get("name") or ""])
            else:
                name = "::".join(x for x in (cls, el.get("name")) if x)
            kids = {local(k.tag) for k in el}
            kind = "failed" if kids & {"failure", "error"} else "skipped" if "skipped" in kids else "passed"
            key = " ".join(name.split())
            if key in seen and rank[seen[key]] >= rank[kind]:
                return
            seen[key] = kind
            add(kind, name, "\n".join(k.get("message") or before_stack("".join(k.itertext())) for k in el if local(k.tag) in ("failure", "error")))
            return
        inner = suites + [el.get("name")] if tag == "testsuite" and el.get("name") else suites
        for child in el:
            walk(child, inner)

    walk(ET.parse(path).getroot(), [])

TRX_FAILED = ("failed", "error", "timeout", "aborted", "notrunnable", "passedbutrunaborted", "disconnected")

def trx(folder):
    files = sorted(glob.glob(os.path.join(folder, "**", "*.trx"), recursive=True)) if os.path.isdir(folder) else [folder]
    if not files:
        raise FileNotFoundError(folder)
    for f in files:
        root = ET.parse(f).getroot()
        # NUnit and MSTest put only the method in testName; the class is in the definitions.
        classes = {}
        for d in root.iter():
            if local(d.tag) == "UnitTest":
                for m in d:
                    if local(m.tag) == "TestMethod" and m.get("className"):
                        classes[d.get("id")] = m.get("className")
        for r in root.iter():
            if local(r.tag) != "UnitTestResult":
                continue
            # A data-driven test wraps its rows: the rows are counted, not the wrapper.
            if any(local(k.tag) == "InnerResults" for k in r):
                continue
            outcome = (r.get("outcome") or "").lower()
            name = r.get("testName")
            cls = classes.get(r.get("testId"))
            if name and cls and not name.startswith(cls + "."):
                name = "%s.%s" % (cls, name)
            add("passed" if outcome == "passed" else "failed" if outcome in TRX_FAILED else "skipped", name,
                "\n".join("".join(m.itertext()) for k in r.iter() if local(k.tag) == "ErrorInfo" for m in k if local(m.tag) == "Message"))

def go(path):
    packages, failed_pkgs, said = {}, set(), {}
    for e in objects(path):
        action, test, pkg = e.get("Action"), e.get("Test"), e.get("Package") or ""
        if action == "output":
            said[(pkg, test)] = (said.get((pkg, test), "") + str(e.get("Output") or ""))[-20000:]
        if action not in ("pass", "fail", "skip"):
            continue
        if test:
            add({"pass": "passed", "fail": "failed", "skip": "skipped"}[action], "%s.%s" % (pkg, test), go_failure(said.get((pkg, test), "")))
            if action == "fail":
                failed_pkgs.add(pkg)
        else:
            packages[pkg] = action
    # A package that fails with no failed test (a build failure) counts as one failed test.
    for pkg, action in packages.items():
        if action == "fail" and pkg not in failed_pkgs:
            add("failed", pkg, last_line(said.get((pkg, None), "")))

def libtest(path):
    for e in objects(path):
        if e.get("type") != "test":
            continue
        kind = {"ok": "passed", "failed": "failed", "ignored": "skipped"}.get(e.get("event"))
        if kind:
            add(kind, e.get("name"), rust_failure(str(e.get("stdout") or "")))

COLOUR = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
LINES = [
    (re.compile(r"^test (.+?) \.\.\. (ok|FAILED|ignored)\b"), 1, 2, {"ok": "passed", "FAILED": "failed", "ignored": "skipped"}),
    (re.compile(r"^\s*--- (PASS|FAIL|SKIP): (\S+)"), 2, 1, {"PASS": "passed", "FAIL": "failed", "SKIP": "skipped"}),
    (re.compile(r"^(PASSED|FAILED|ERROR|SKIPPED) (\S+)"), 2, 1, {"PASSED": "passed", "FAILED": "failed", "ERROR": "failed", "SKIPPED": "skipped"}),
]

def lines(path):
    text = COLOUR.sub("", open(path, encoding="utf-8", errors="replace").read())
    # cargo prints what each failed test wrote in a block of its own.
    said = {m.group(1): m.group(2) for m in re.finditer(r"^---- (.+?) stdout ----\n(.*?)(?=^---- |^failures:|\Z)", text, re.S | re.M)}
    for line in text.splitlines():
        for rx, name_group, word_group, kinds in LINES:
            m = rx.match(line)
            if m:
                name = m.group(name_group)
                # pytest's summary line ends with the error.
                add(kinds[m.group(word_group)], name, line[m.end():] if name not in said else rust_failure(said[name]))
                break

source = "report"
read = False
try:
    if fmt == "lines":
        raise ValueError("no report")
    {"jest-json": jest, "junit-xml": junit, "trx": trx, "go-json": go, "libtest-json": libtest}[fmt](report)
    read = True
except Exception:
    results.clear()
if not results:
    source = "lines"
    try:
        lines(log)
    except OSError:
        pass
    if not results:
        # A report that was read and lists no tests is a measured zero.
        source = "report" if read else "none"
        # ... unless the command never got to its tests because of what is missing here:
        # it failed, and that is the last error it gave.
        try:
            missing = needs(last_line(open(log, encoding="utf-8", errors="replace").read())) if exit_code not in ("", "0") else None
        except OSError:
            missing = None
        if missing:
            source, unavailable[""] = "none", missing

# Counted by full name; the lists hold at most `cap` names of `name_chars`
# characters (0: whole names).
def names(kind):
    cut = (lambda n: n[:name_chars]) if name_chars > 0 else (lambda n: n)
    return list(dict.fromkeys(cut(n) for n, k in results.items() if k == kind))[:cap]

counts = {kind: sum(1 for k in results.values() if k == kind) for kind in ("passed", "failed", "skipped")}
print(json.dumps({
    "source": source,
    "reason": "nothing_readable" if source == "none" else None,
    "counts": counts,
    "passed": names("passed"), "failed": names("failed"), "skipped": names("skipped"),
    # name "": the test command itself.
    "unavailable": [{"name": n[:name_chars] if name_chars > 0 else n, "needs": w} for n, w in unavailable.items()][:cap],
}))
PY
}

# SCRUB: "-u <name>" for every variable whose name says it is a secret (the
# same rule as the result's redaction), so commands from the branch never get one.
set_scrub() {
  local name
  SCRUB=()
  while IFS= read -r name; do
    case "$(printf '%s' "$name" | tr '[:lower:]' '[:upper:]')" in
      *KEY*|*TOKEN*|*SECRET*|*PASSWORD*|*PASSWD*|*CREDENTIAL*) SCRUB+=(-u "$name") ;;
    esac
  done < <(compgen -e)
}

# Run the project's tests and print one JSON line for phase $1 (names capped).
# The full, uncapped result is kept in $AGENT_HOME/tests-<key>.full.json for the
# red and green checks. $3 = the key (default: the phase).
# $2 = the commit whose config is read. Secrets are not passed to the tests:
# every variable whose name says it is a secret is removed (the same rule as
# the result's redaction). Best effort: a measurement never fails the run.
measure_tests() {
  local phase="$1" key="${3:-$1}" plan fmt cmd out log tailf code=0 timed_out=false parsed full
  full="${AGENT_HOME}/tests-${key}.full.json"
  if ! plan="$(test_plan "$2")"; then
    echo "Tests (${phase}): no test command found or configured; not measured." >> "$LOG"
    jq -cn --arg phase "$phase" '{phase: $phase, source: "none", reason: "no_test_command", format: null, exit_code: null, timed_out: false,
      counts: {passed: 0, failed: 0, skipped: 0}, passed: [], failed: [], skipped: [], tail: "No test command found or configured."}' \
      | tee "$full"

    return 0
  fi
  fmt="${plan%%$'\t'*}"
  cmd="${plan#*$'\t'}"
  out="${AGENT_HOME}/tests-${key}.report"
  log="${AGENT_HOME}/tests-${key}.log"
  tailf="${AGENT_HOME}/tests-${key}.tail"
  rm -rf "$out" "$log" "$tailf" "$full"
  [ "$fmt" != trx ] || mkdir -p "$out"
  set_scrub
  echo "Tests (${phase}): running the project's tests (${fmt})." >> "$LOG"
  set +e
  # A test run that ignores the stop signal is killed 10 seconds later.
  if command -v timeout >/dev/null 2>&1; then
    env ${SCRUB[@]+"${SCRUB[@]}"} TAMMA_TEST_REPORT="$out" timeout -k 10 "$TEST_TIMEOUT_SECONDS" bash -c -- "$cmd" > "$log" 2>&1 < /dev/null
    code=$?
    case "$code" in 124|137) timed_out=true ;; esac
  else
    env ${SCRUB[@]+"${SCRUB[@]}"} TAMMA_TEST_REPORT="$out" bash -c -- "$cmd" > "$log" 2>&1 < /dev/null
    code=$?
  fi
  set -e
  tail -c "$MAX_TEST_TAIL_CHARS" "$log" > "$tailf" 2>/dev/null || : > "$tailf"
  parsed="$(parse_test_report "$fmt" "$out" "$log" 1000000 0 "$([ "$timed_out" = true ] || echo "$code")" 2>/dev/null)" || parsed=""
  printf '%s' "$parsed" | jq -e 'type == "object"' >/dev/null 2>&1 \
    || parsed='{"source":"none","reason":"parser_failed","counts":{"passed":0,"failed":0,"skipped":0},"passed":[],"failed":[],"skipped":[]}'
  [ "$key" = red-1 ] || [ "$key" = baseline ] || parsed="$(against_baseline "$parsed")"
  needs_note "$parsed" "$cmd" >> "$tailf"
  printf '%s' "$parsed" | jq -c --arg phase "$phase" --arg format "$fmt" --argjson code "$code" \
      --argjson timed_out "$timed_out" --rawfile tail "$tailf" \
      '{phase: $phase, source, reason, format: $format, exit_code: $code, timed_out: $timed_out, counts, passed, failed, skipped, unavailable: (.unavailable // []), tail: $tail}' \
      > "$full" 2>/dev/null || printf '{}' > "$full"
  recorded_line "$full" || true
  echo "Tests (${phase}): $(printf '%s' "$parsed" | jq -r '"\(.counts.passed) passed, \(.counts.failed) failed, \(.counts.skipped) skipped (\(.source))"' 2>/dev/null)." >> "$LOG"
  needs_note "$parsed" "$cmd" >> "$LOG"
  # After green also in the Actions run itself (stdout is the measurement).
  [ "$phase" != green ] || needs_note "$parsed" "$cmd" | sed 's/^/::notice::/' >&2
}

# A full result as it is recorded: names capped, without what only the checks use.
recorded_line() {
  jq -c --argjson cap "$MAX_TEST_NAMES" 'def names: [.[0:$cap][] | .[0:200]]; .passed |= names | .failed |= names | .skipped |= names | del(.unavailable)' "$1"
}

# A test that passed at the start commit can run here. When it now fails for want of
# Docker or sudo, that is a failure like any other. $1 = a result; prints it corrected.
against_baseline() {
  local base="${AGENT_HOME}/tests-baseline.full.json"
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  { [ -f "$base" ] && printf '%s' "$1" | jq -c --slurpfile b "$base" '
      (reduce ($b[0].passed // [])[] as $x ({}; .[$x] = true)) as $ran_here
      | [(.unavailable // [])[].name | select($ran_here[.])] as $broken
      | if ($broken | length) == 0 then . else
          (reduce $broken[] as $x ({}; .[$x] = true)) as $is
          | .unavailable |= map(select($is[.name] | not))
          | .skipped |= map(select($is[.] | not)) | .failed += $broken
          | .counts.skipped -= ($broken | length) | .counts.failed += ($broken | length)
        end' 2>/dev/null; } || printf '%s' "$1"
}

# One plain line for each thing the tests needed and this job does not have.
# $1 = the parsed report, $2 = the test command. Nothing when all could run.
needs_note() {
  local what label names
  for what in docker sudo; do
    names="$(printf '%s' "$1" | jq -c --arg w "$what" '[(.unavailable // [])[] | select(.needs == $w) | .name]' 2>/dev/null)" || return 0
    [ "$names" != "[]" ] || continue
    case "$what" in docker) label=Docker ;; *) label=sudo ;; esac
    if [ "$names" = '[""]' ]; then names="The test command ($2)"; else names="Not run here: $(note_names "$names")"; fi
    printf '%s: needs %s, which is not available in the agent'"'"'s job; CI runs it. Counted as neither passed nor failed.\n' "$names" "$label"
  done
}

# ── Red and green checks (port of tamma-desktop #553/#574) ─────────────────
# The runner judges red and green from its own measurements, never from what
# the agent says. Red's measurement is compared with a baseline: the tests run
# at the commit the run started from, with red's work set aside.
#   - new_failing: tests red added that fail. At least one that is not a guard
#     must exist, or red wrote no failing test.
#   - broken: tests that passed at the baseline and fail after red. Red may
#     change tests and the smallest stubs only, so this refuses red.
#   - environment: tests that fail at the baseline too. Not red's fault: they
#     are recorded, never refused.
#   - already_passing: new tests that pass before the code exists, so they do
#     not test the change. Refused, unless the test is a guard.
#   - guards: new tests with "[guard]" in their name. They check a constraint
#     that is already true and must stay true, so they may pass at red.
# A refused red gets one more red turn with a note saying why; refused again,
# the run fails and nothing is pushed. After green, every test red added (new
# failing tests and guards) must pass, or the run fails. A phase with nothing
# measured (source "none") makes the check "unverified", never "passed".
# The result goes to TEST_CHECK_FILE for collect-results.sh ("test_check").
TEST_CHECK_FILE="${TAMMA_TEST_CHECK_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-test-check.json}}"
TEST_CHECK='{"red":null,"green":null}'
MAX_NOTE_NAMES=20

# Rewrite TEST_CHECK_FILE from memory.
write_test_check() {
  [ -n "$TEST_CHECK_FILE" ] || return 0
  { rm -f "$TEST_CHECK_FILE" && printf '%s\n' "$TEST_CHECK" > "$TEST_CHECK_FILE"; } 2>/dev/null || true
}

# Red's verdict. $1 = the baseline's full result, $2 = red's, $3 = the attempt.
red_verdict() {
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  jq -cn --slurpfile b "$1" --slurpfile r "$2" --argjson attempt "$3" '
    ($b[0] // {}) as $b | ($r[0] // {}) as $r |
    def guard: test("\\[guard\\]"; "i");
    def set(xs): reduce (xs // [])[] as $x ({}; .[$x] = true);
    # A test that was skipped (or absent) at the baseline is new: red may turn on a skipped test.
    set(($b.passed // []) + ($b.failed // [])) as $ran |
    set(($b.passed // []) + ($b.failed // []) + ($b.skipped // [])) as $listed |
    set($b.passed) as $was_passing | set($b.failed) as $was_failing |
    [($r.failed // [])[] | select($ran[.] | not)] as $new_failing |
    [($r.failed // [])[] | select($was_passing[.])] as $broken |
    [($r.failed // [])[] | select($was_failing[.])] as $environment |
    [($r.passed // [])[] | select($ran[.] | not)] as $new_passing |
    [$new_passing[] | select(guard)] as $guards |
    [$new_passing[] | select(guard | not)] as $already_passing |
    # New tests that need Docker or sudo cannot fail here for the right reason: nothing is proven or refused by them.
    ([($r.unavailable // [])[].name | select($listed[.] | not)] | length > 0) as $new_elsewhere |
    (($b.source // "none") == "none" or ($r.source // "none") == "none"
      or ($new_elsewhere and ([$new_failing[] | select(guard | not)] | length) == 0
          and ($broken | length) == 0 and ($already_passing | length) == 0)) as $unmeasured |
    [ (if $unmeasured then "not_measured" else empty end),
      (if $unmeasured or ([$new_failing[] | select(guard | not)] | length) > 0 then empty else "no_failing_test" end),
      (if $unmeasured or ($broken | length) == 0 then empty else "broke_old_tests" end),
      (if $unmeasured or ($already_passing | length) == 0 then empty else "already_passing" end) ] as $reasons |
    { outcome: (if $unmeasured then "unverified" elif ($reasons | length) == 0 then "passed" else "refused" end),
      attempts: $attempt, reasons: $reasons, new_failing: $new_failing, broken: $broken,
      environment: $environment, already_passing: $already_passing, guards: $guards }'
}

# Green's verdict. $1 = red's verdict (a file), $2 = green's full result.
# After a red that passed (so the tests could be measured), a green with
# nothing readable (a build failure) leaves red's tests not passing: failed.
green_verdict() {
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  jq -cn --slurpfile red "$1" --slurpfile g "$2" '
    $red[0] as $red | ($g[0] // {}) as $g |
    (reduce ($g.passed // [])[] as $x ({}; .[$x] = true)) as $passing |
    (reduce ($g.unavailable // [])[] as $x ({}; .[$x.name] = true)) as $elsewhere |
    [($red.new_failing + $red.guards)[] | select($passing[.] | not)] as $not_passing |
    # A guard passed at red, so it can run here.
    (reduce $red.guards[] as $x ({}; .[$x] = true)) as $guard |
    [$not_passing[] | select($elsewhere[.] and ($guard[.] | not) | not)] as $failing |
    if $red.outcome != "passed" then {outcome: "unverified", failing: []}
    elif ($failing | length) > 0 then {outcome: "failed", failing: $failing}
    elif ($not_passing | length) > 0 then {outcome: "unverified", failing: []}
    else {outcome: "passed", failing: []} end'
}

# Set one side of TEST_CHECK from a verdict file, with its lists capped like
# the measurements, and rewrite TEST_CHECK_FILE. $1 = red or green, $2 = file.
set_test_check() {
  # shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
  TEST_CHECK="$(printf '%s' "$TEST_CHECK" | jq -c --arg side "$1" --slurpfile v "$2" --argjson cap "$MAX_TEST_NAMES" '
    .[$side] = ($v[0] | with_entries(if (.value | type) == "array" then .value |= [.[0:$cap][] | if type == "string" then .[0:200] else . end] else . end))')"
  write_test_check
}

# "a, b, c and 3 more" from a JSON list of names.
note_names() {
  printf '%s' "$1" | jq -r --argjson n "$MAX_NOTE_NAMES" \
    '(.[0:$n] | join(", ")) + (if length > $n then " and \(length - $n) more" else "" end)'
}

# Why red was refused, for the agent (the retry) and the run's error.
red_refusal_note() {
  local v="$1" r
  for r in $(printf '%s' "$v" | jq -r '.reasons[]'); do
    case "$r" in
      no_failing_test) echo "- No new test fails. Write at least one test that fails now because the behaviour it checks is missing." ;;
      broke_old_tests) echo "- These tests passed before step 1 and fail now: $(note_names "$(printf '%s' "$v" | jq -c .broken)"). Step 1 may change tests and the smallest stubs only: put the code back." ;;
      already_passing) echo "- These new tests already pass, so they do not test the missing behaviour: $(note_names "$(printf '%s' "$v" | jq -c .already_passing)"). Make them check what is missing. A test for something that is already true and must stay true (a constraint) may pass now: put [guard] in its name." ;;
    esac
  done
}

# Measure the tests at the commit the run started from, with red's work set
# aside, as the baseline. $1 = that commit. Red's work comes back as it was;
# if it cannot, the run fails (nothing is pushed).
measure_baseline() {
  local before after
  if [ "$(jq -r '.source // "none"' "${AGENT_HOME}/tests-red-1.full.json" 2>/dev/null)" = none ]; then
    # Nothing was read at red, so the check is unverified; no baseline run.
    cp "${AGENT_HOME}/tests-red-1.full.json" "${AGENT_HOME}/tests-baseline.full.json" 2>/dev/null \
      || printf '{"source":"none"}' > "${AGENT_HOME}/tests-baseline.full.json"
    return 0
  fi
  if [ "$(git rev-parse HEAD 2>/dev/null)" != "$1" ]; then
    echo "Tests (baseline): red committed, so the start commit cannot be measured apart from it." >> "$LOG"
    jq -cn '{phase: "baseline", source: "none", reason: "nothing_readable", passed: [], failed: [], skipped: []}' \
      > "${AGENT_HOME}/tests-baseline.full.json"
    return 0
  fi
  before="$(git rev-parse -q --verify refs/stash 2>/dev/null || true)"
  # Untracked files are set aside too; ignored ones (the runner's scratch folder,
  # dependencies) stay, so the baseline runs with the same dependencies.
  git stash push -u -q -m "tamma-red-baseline" >/dev/null 2>&1 \
    || fail 70 "The runner could not set red's work aside to measure the tests at the start commit."
  after="$(git rev-parse -q --verify refs/stash 2>/dev/null || true)"
  [ "$after" = "$before" ] || BASELINE_STASH="$after"
  if [ "$after" = "$before" ]; then
    # Red changed nothing: the baseline is red's own measurement.
    cp "${AGENT_HOME}/tests-red-1.full.json" "${AGENT_HOME}/tests-baseline.full.json"
    return 0
  fi
  record_tests baseline "$1" baseline
  restore_red_work || fail 70 "The runner could not put red's work back after measuring the tests at the start commit."
}

# Red was measured before the baseline: correct it now, and its recorded line with it.
recheck_red() {
  local full="${AGENT_HOME}/tests-red-1.full.json" before after
  before="$(cat "$full" 2>/dev/null)" || return 0
  after="$(against_baseline "$before")"
  if [ "$after" != "$before" ]; then
    printf '%s\n' "$after" > "$full"
    TEST_LINES="$(recorded_line "$full")"$'\n'"${TEST_LINES#*$'\n'}"
    write_tests_file
  fi
  keep_unavailable red-1
}

# Put red's work back after the baseline run: the start commit exactly (a test
# run may have changed or staged files), then red's stash. Also run on exit,
# so a run stopped during the baseline leaves red's work in place, not a stash.
BASELINE_STASH=""
restore_red_work() {
  [ -n "$BASELINE_STASH" ] || return 0
  [ "$(git rev-parse -q --verify refs/stash 2>/dev/null)" = "$BASELINE_STASH" ] || return 1
  { git reset -q --hard && git clean -fdq -e "/${TAMMA_DIR}/" && git stash pop -q; } >/dev/null 2>&1 || return 1
  BASELINE_STASH=""
}

# ── Exact strings (port of tamma-desktop #574, round 5) ────────────────────
# Final acceptance sends the quoted strings the request asks the program to
# show exactly as written (plan.json "exactStrings": [{id, item, text}]). The
# verifier only reads the change, so the runner shows each string at runtime.
# This runs after the review's result is uploaded, in its own step that holds
# no secret (tamma-agent.yml "Check exact strings"), because it runs the
# branch's code; no step that holds a secret comes after it. The runner finds
# the string written literally in the lines the change added outside test files
# (regular files only; snapshots are tests). When the branch adds nothing of
# its own (its merge base is HEAD), every tracked file outside tests counts. It changes one character of it at three points (the
# first, the last and one inside: the first inner space, else the first inner
# symbol, else the middle), one at a time, and runs the project's tests each
# time. A test that passed before any change must fail each time. One place with
# every point caught proves the string; up to three places are tried. The file
# is put back after each run.
# Outcomes: proven, not_proven, no_literal (not written in the added code or,
# for a string built at run time, as an expected value in the added tests),
# baseline_failing (no test passed before any change), not_measured (the tests
# could not be run). A string is proven only by runs that caught the change.
# The result goes to EXACT_CHECK_FILE as {ms, exact_check: [...]}, uploaded as
# its own artifact (tamma-exact-check). It never holds the strings, only their
# ids and hashes. At most MAX_EXACT_STRINGS strings are checked.
# Reuse (runner 1.17.0+): each entry records the string's hash and every file
# the change added or changed (tests included) that holds the string, with the
# file's hash. Tamma sends the last verdict back as exactStrings[].previous; a
# proven or not_proven verdict is kept ("reused": true, no test run) while the
# files holding the string are the same files with the same hashes. More than 50
# holders, or holders that could not be read, are never kept.
# Later rounds (port of tamma-desktop #574, rounds 6 and 7, runner 1.18.0):
#   - Reuse also needs the same change: change_sha256 is the SHA-256 of the
#     test command and the whole diff from the merge base (outside the Tamma
#     folder; the tree when the branch adds no commit of its own). A verdict
#     without it is never kept.
#   - A run caught the change only when the test command exited on its own with
#     a failure (exit 1-125: not 0, not a timeout, not a kill), its output shows
#     no build, parse or collection error, and a test that passed before failed.
#   - The runner writes only a regular file (not a link) whose path is plain
#     names inside the checkout, checked again before each write, so a test run
#     that swaps the file for a link stops the check and nothing is written
#     through the link.
# Strings built at run time (port of tamma-desktop #627, runner 1.24.0):
#   - A literal in the code counts only outside a comment, and prose documents
#     (.md, .markdown, .rst, .adoc, .asciidoc) are never places.
#   - When the code the change added holds no literal (formula text a row
#     delete rewrites, a total it formats), the expected value of an assertion
#     in the change's added test lines is changed instead, the same way: every
#     change must fail a test that passed. Only an expected value counts, and
#     only when nothing else in the same test, or outside every test, writes it
#     (an input, an `expected` constant, a stub); fixture, mock, data and helper
#     files never count. The entry says so ("in_tests": true).
#   - The change hash is tamma-exact-change-v2, so no verdict from an older
#     runner is kept.
EXACT_CHECK_FILE="${TAMMA_EXACT_CHECK_FILE:-${RUNNER_TEMP:+${RUNNER_TEMP}/tamma-exact-check.json}}"
MAX_EXACT_PLACES=3
MAX_EXACT_NAMES=20
MAX_EXACT_STRINGS=50
# The file being changed and its saved copy, so an exit puts it back.
EXACT_FILE=""
EXACT_SAVED=""
EXACT_TEXT_SHA=""
EXACT_HOLDERS='[]'
EXACT_CHANGE_SHA=""
EXACT_IN_TESTS=false

# Milliseconds for timing a step: the time since boot when the system gives it
# (Linux /proc/uptime does not move when the wall clock is set back), else the
# wall clock.
now_ms() {
  local d up
  if IFS=' ' read -r up _ < /proc/uptime 2>/dev/null; then
    case "$up" in
      (*.[0-9][0-9]) printf '%s' "$(( 10#${up%.*} * 1000 + 10#${up#*.} * 10 ))"; return 0 ;;
    esac
  fi
  d="$(date +%s%3N)"
  case "$d" in *[!0-9]*) d="$(date +%s)000" ;; esac
  printf '%s' "$d"
}

# Milliseconds since $1 (a now_ms value), never negative: a wall clock set back
# between the two reads gives 0, not a negative time.
ms_since() {
  local d=$(( $(now_ms) - $1 ))
  [ "$d" -ge 0 ] || d=0
  printf '%s' "$d"
}

exact_put_back() {
  [ -n "$EXACT_FILE" ] || return 0
  exact_helper restore "$EXACT_FILE" "$EXACT_SAVED" 2>/dev/null || return 1
  EXACT_FILE=""
}

# exact_helper places <base> <text-file> <paths-file>: every place the text is
#   written in a line the change added (paths NUL-separated), as JSON
#   [[path, line, column], ...]; columns count characters. An empty <base>
#   counts every line. Links, other non-regular files, files over 1 MB and
#   files that cannot be read are skipped.
# exact_helper points <text-file>: "<name> <offset>" for each point.
# exact_helper mutate <path> <line> <column> <saved>: save the file's bytes to
#   <saved>, then change that one character.
# exact_helper restore <path> <saved>: write the saved bytes back.
# exact_helper broken <run-log> <base-log> <text-file>: exit 0 when the run's
#   output shows the tests did not build, load or get collected: a sign
#   (Desktop's compile_error and BROKEN_RUN) on more lines than at the baseline,
#   colours removed. A sign the string itself holds does not count (its failing
#   assertion prints it). An output that cannot be read counts as broken.
# Every file it reads for places, holders, changes or restores must be a
# regular file whose path is plain names inside the checkout, with no link on
# the way; mutate and restore check it again right before reading and writing.
# exact_helper holders <text-file> <paths-file>: the files (NUL-separated paths)
#   that hold the text, as JSON [{path, sha256}] sorted by path (at most 50).
exact_helper() {
  python3 -I -B - "$@" <<'PY'
import bisect, json, os, re, stat, subprocess, sys

# Where a file writes the string as a literal, read the way its language reads it
# (port of tamma-desktop #627, expected_literal.rs). In the program's code a
# literal counts anywhere outside a comment (code_places). In a test file only a
# string literal in the position of the value an assertion expects counts, and
# only when nothing else in the same test, or outside every test, writes it
# (expected_places): an input the test feeds in, an expected constant or a stub
# that returns it is not one.
CODE, STR, COMMENT = 0, 1, 2

def lang_of(path):
    ext = path.lower().rsplit(".", 1)[-1]
    if ext in ("js", "mjs", "cjs", "jsx", "ts", "tsx", "mts", "cts"): return "js"
    if ext in ("py", "pyi"): return "py"
    if ext == "rs": return "rs"
    if ext in ("rb", "sh", "bash", "zsh", "pl", "r", "yaml", "yml", "toml", "ex", "exs",
               "cr", "nim", "jl", "coffee", "cmake"): return "hash"
    if ext in ("c", "h", "cc", "cpp", "hpp", "cs", "java", "kt", "kts", "swift", "go",
               "php", "scala", "dart", "m", "mm"): return "clike"
    return "markup"

def is_ident(c):
    return c.isascii() and (c.isalnum() or c in "_$")

def lex(text, lang):
    n = len(text)
    cls = [CODE] * n
    strings = []  # (start, end, inner_start, inner_end)
    def mark(a, b, c):
        for x in range(a, min(b, n)):
            cls[x] = c
    def line_end(i):
        k = text.find("\n", i)
        return n if k < 0 else k
    def find(sub, i):
        k = text.find(sub, i)
        return None if k < 0 else k
    slashes = lang in ("js", "rs", "clike")
    hashc = lang in ("py", "hash")
    i = 0
    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else None
        if lang == "markup":
            if text.startswith("<!--", i):
                k = find("-->", i); j = n if k is None else k + 3
                mark(i, j, COMMENT); i = j
            elif text.startswith("/*", i):
                k = find("*/", i + 2); j = n if k is None else k + 2
                mark(i, j, COMMENT); i = j
            elif c == "/" and nxt == "/" and text[:i].rsplit("\n", 1)[-1].strip() == "":
                j = line_end(i); mark(i, j, COMMENT); i = j
            else:
                i += 1
            continue
        if slashes and c == "/" and nxt == "/":
            j = line_end(i); mark(i, j, COMMENT); i = j; continue
        if slashes and c == "/" and nxt == "*":
            k = find("*/", i + 2); j = n if k is None else k + 2
            mark(i, j, COMMENT); i = j; continue
        if hashc and c == "#":
            j = line_end(i); mark(i, j, COMMENT); i = j; continue
        if lang == "rs" and c == "r" and (i == 0 or not is_ident(text[i - 1]) or text[i - 1] == "b"):
            h = 0
            while i + 1 + h < n and text[i + 1 + h] == "#": h += 1
            if i + 1 + h < n and text[i + 1 + h] == '"':
                op = i + 1 + h + 1
                close = '"' + "#" * h
                k = find(close, op)
                inner_end, end = (n, n) if k is None else (k, k + len(close))
                mark(i, end, STR); strings.append((i, end, op, inner_end)); i = end
                continue
        if lang == "rs" and c == "'":
            after = text[i + 1:]
            ce = None
            if after.startswith("\\"):
                k = after.find("'", 2)
                if k >= 0 and len(after) >= 2: ce = i + 1 + k
            elif after:
                if i + 2 < n and text[i + 2] == "'": ce = i + 2
            if ce is not None:
                mark(i, ce + 1, STR); strings.append((i, ce + 1, i + 1, ce)); i = ce + 1
            else:
                i += 1
            continue
        quote = c in "\"'" or (c == "`" and lang in ("js", "clike"))
        if not quote:
            i += 1; continue
        if lang == "py" and nxt == c and i + 2 < n and text[i + 2] == c:
            delim = text[i:i + 3]
            k = find(delim, i + 3)
            inner_end, end = (n, n) if k is None else (k, k + 3)
            mark(i, end, STR); strings.append((i, end, i + 3, inner_end)); i = end
            continue
        multiline = c == "`"
        escapes = not (c == "`" and lang == "clike")
        j = i + 1
        while j < n and text[j] != c and (multiline or text[j] != "\n"):
            j += 2 if escapes and text[j] == "\\" else 1
        inner_end = min(j, n)
        end = j + 1 if j < n and text[j] == c else inner_end
        mark(i, end, STR); strings.append((i, end, i + 1, inner_end)); i = end
    return cls, strings

def code_places(text, lang, exact):
    if not exact: return []
    cls, _ = lex(text, lang)
    out, i = [], text.find(exact)
    while i >= 0:
        if all(c != COMMENT for c in cls[i:i + len(exact)]): out.append(i)
        i = text.find(exact, i + len(exact))
    return out

def pairs(text, cls):
    stack, out = [], []
    for i, c in enumerate(text):
        if cls[i] != CODE: continue
        if c in "([{":
            stack.append((i, c))
        elif c in ")]}":
            want = {")": "(", "]": "["}.get(c, "{")
            for k in range(len(stack) - 1, -1, -1):
                if stack[k][1] == want:
                    o, kind = stack[k]; del stack[k:]; out.append((o, i, kind)); break
    for o, kind in stack: out.append((o, len(text), kind))
    return out

def around(ps, at):
    return sorted((p for p in ps if p[0] < at < p[1]), key=lambda p: -p[0])

def callee(text, cls, op):
    i = op
    while i > 0 and text[i - 1] in " \t\r\n": i -= 1
    end = i
    if i > 0 and text[i - 1] == "!": i -= 1
    while i > 0 and cls[i - 1] == CODE and (is_ident(text[i - 1]) or text[i - 1] in ".:"): i -= 1
    path = text[i:end]
    return (path, i) if path.strip(".!") else None

def last(path):
    return re.split(r"[.:]", path)[-1]

def first(path):
    return re.split(r"[.:]", path.lstrip("."))[0]

MATCHERS = {"toBe", "toEqual", "toStrictEqual", "toContain", "toContainEqual", "toMatch", "toMatchObject",
            "toHaveTextContent", "toHaveValue", "toHaveDisplayValue", "toMatchInlineSnapshot", "toThrow",
            "toThrowError", "equal", "equals", "eql", "include", "contain"}
TWO_ARG = {"equal", "strictEqual", "deepEqual", "deepStrictEqual", "assert_eq!", "assertEqual", "assertEquals",
           "assert_equal", "assertIn", "assertMultiLineEqual", "is", "same", "deepEquals"}
BOOLEAN = {"assert", "assert.ok", "assert!", "assertTrue", "self.assertTrue"}
TEST_CALLS = {"it", "test", "specify", "bench"}
TITLED = {"it", "test", "specify", "bench", "describe", "context", "suite"}

def opener(ps):
    return {p[0]: p for p in ps}

def args(text, cls, op_at, frm, to):
    out, start, i = [], frm, frm
    while i < to:
        if cls[i] == CODE:
            p = op_at.get(i)
            if p: i = p[1] + 1; continue
            if text[i] == ",": out.append((start, i)); start = i + 1
        i += 1
    if text[start:to].strip(): out.append((start, to))
    return out

def equals(text, cls, op_at, frm, to):
    i = frm
    while i < to:
        if cls[i] == CODE:
            p = op_at.get(i)
            if p: i = p[1] + 1; continue
            if text[i] == "=" and text[i + 1:i + 2] == "=" and (i == 0 or text[i - 1] not in "!<>="):
                return (i, 3 if text[i + 2:i + 3] == "=" else 2)
        i += 1
    return None

def py_in(text, cls, op_at, frm, to):
    i = frm
    while i < to:
        if cls[i] == CODE:
            p = op_at.get(i)
            if p: i = p[1] + 1; continue
            if text.startswith(" in ", i) and i + 4 <= to and not text[frm:i].endswith(" not"): return i
        i += 1
    return None

def compares(text, cls, op_at, frm, to):
    i = frm
    while i < to:
        if cls[i] == CODE:
            p = op_at.get(i)
            if p and (p[2] != "(" or callee(text, cls, i) is not None):
                i = p[1] + 1; continue
            c = text[i]; nx = text[i + 1:i + 2]
            if c in "=!": hit = nx == "="
            elif c == "<": hit = True
            elif c == ">": hit = i == 0 or text[i - 1] not in "=-"
            else: hit = text.startswith(" in ", i) and i + 4 <= to
            if hit: return True
        i += 1
    return False

def clause(text, cls, op_at, span, at, lang):
    frm, to = span
    start = i = frm
    while i < to:
        if cls[i] == CODE:
            p = op_at.get(i)
            if p: i = p[1] + 1; continue
            rest = text[i:to]
            if rest.startswith("&&") or rest.startswith("||"): ln = 2
            elif lang == "py" and rest.startswith(" and "): ln = 5
            elif lang == "py" and rest.startswith(" or "): ln = 4
            else: ln = 0
            if ln:
                if at < i: return (start, i)
                start = i + ln; i += ln; continue
        i += 1
    return (start, to)

def position(text, cls, ps, op_at, lit, lang):
    """('expected', from, to) | ('title',) | ('other',)"""
    s_start, s_end = lit[0], lit[1]
    rings = around(ps, s_start)
    for k, (op, close, kind) in enumerate(rings):
        if kind != "(": continue
        cal = callee(text, cls, op)
        if cal is None: continue
        path, path_start = cal
        name = last(path)
        bare = path.lstrip(".")
        if first(path) in TITLED and not path.startswith("."):
            a = args(text, cls, op_at, op + 1, close)
            direct = k == 0 and name not in ("each", "for")
            if a and direct and a[0][0] <= s_start and s_end <= a[0][1]: return ("title",)
            return ("other",)
        if path.startswith(".") and name in MATCHERS:
            r = path_start
            while r > 0 and text[r - 1] in " \t\r\n": r -= 1
            recv = next((p for p in ps if p[2] == "(" and p[1] + 1 == r), None)
            if recv:
                rc = callee(text, cls, recv[0])
                if rc and last(rc[0]) == "expect" and not compares(text, cls, op_at, op + 1, close):
                    return ("expected", recv[0] + 1, recv[1])
            return ("other",)
        asserting = bare.startswith("assert") or bare.startswith("t.") or bare.startswith("self.assert") or bare.startswith("expect.")
        if asserting and name in TWO_ARG:
            a = args(text, cls, op_at, op + 1, close)
            if len(a) < 2: return ("other",)
            want = 0 if name == "assertIn" else 1
            ws, we = a[want]; os_, oe = a[1 - want]
            if ws <= s_start and s_end <= we and not compares(text, cls, op_at, ws, we):
                return ("expected", os_, oe)
            return ("other",)
        if bare in BOOLEAN:
            a = args(text, cls, op_at, op + 1, close)
            if not a: return ("other",)
            fa = a[0]
            if s_start >= fa[1]: return ("other",)
            cs, ce = clause(text, cls, op_at, fa, s_start, lang)
            eq = equals(text, cls, op_at, cs, ce)
            if eq and s_start >= eq[0] + eq[1] and not compares(text, cls, op_at, eq[0] + eq[1], ce):
                return ("expected", cs, eq[0])
            return ("other",)
        if len(path) > len(name) and name in ("includes", "contains"):
            outer = next((p for p in rings[k + 1:] if p[2] == "("), None)
            if outer:
                oc = callee(text, cls, outer[0])
                if oc and oc[0] in BOOLEAN and not compares(text, cls, op_at, op + 1, close):
                    return ("expected", outer[0] + 1, op)
            return ("other",)
        return ("other",)
    if lang == "py":
        n = len(text)
        top = rings[-1][0] if rings else s_start
        bottom = min(rings[-1][1] + 1 if rings else s_end, n)
        ls = text.rfind("\n", 0, top) + 1
        k = text.find("\n", bottom); le = n if k < 0 else k
        head = text[ls:le]
        stripped = head.lstrip()
        indent = len(head) - len(stripped)
        if stripped.startswith("assert "):
            rest = stripped[len("assert "):]
            frm = ls + indent + (len(stripped) - len(rest))
            a = args(text, cls, op_at, frm, le)
            to = a[0][1] if a else le
            if s_start >= to: return ("other",)
            frm, to = clause(text, cls, op_at, (frm, to), s_start, lang)
            eq = equals(text, cls, op_at, frm, to)
            if eq:
                if s_start >= eq[0] + eq[1] and not compares(text, cls, op_at, eq[0] + eq[1], to):
                    return ("expected", frm, eq[0])
                return ("other",)
            at = py_in(text, cls, op_at, frm, to)
            if at is not None:
                if s_end <= at and not compares(text, cls, op_at, frm, at):
                    return ("expected", at, to)
                return ("other",)
    return ("other",)

def test_scope(text, cls, ps, op_at, at, lang):
    if lang == "py":
        def line_start(i): return text.rfind("\n", 0, i) + 1
        def indent(l): return len(l) - len(l.lstrip())
        start = line_start(at)
        depth = indent(text[start:])
        pos = start
        while pos > 0:
            prev = line_start(pos - 1)
            line = text[prev:pos]
            trimmed = line.lstrip()
            ii = prev + indent(line)
            code = ii < len(cls) and cls[ii] == CODE
            if code and trimmed.strip() and indent(line) < depth:
                depth = indent(line)
                t = trimmed[len("async "):] if trimmed.startswith("async ") else trimmed
                if t.startswith("def ") and t[4:].startswith("test"): return prev
            pos = prev
        return None
    rings = around(ps, at)
    for k, (op, _, kind) in enumerate(rings):
        if kind != "{": continue
        if lang == "rs":
            hs = max(text.rfind(ch, 0, op) for ch in "{};") + 1
            head = text[hs:op]
            if "fn " in head and ("#[test]" in head or "test]" in head): return op
            continue
        if k + 1 < len(rings) and rings[k + 1][2] == "(":
            c = callee(text, cls, rings[k + 1][0])
            if c and not c[0].startswith(".") and first(c[0]) in TEST_CALLS: return op
    return None

def expected_places(text, lang, exact):
    if lang == "markup" or not exact: return []
    cls, strings = lex(text, lang)
    ps = pairs(text, cls)
    op_at = opener(ps)
    holding = [s for s in strings if exact in text[s[2]:s[3]]]
    def holds(frm, to): return any(frm <= s[0] and s[1] <= to for s in holding)
    expected, tainting = [], []
    for s in holding:
        pos = position(text, cls, ps, op_at, s, lang)
        if pos[0] == "title": continue
        if pos[0] == "expected" and not holds(pos[1], pos[2]):
            expected.append(s)
        else:
            tainting.append(test_scope(text, cls, ps, op_at, s[0], lang))
    out = []
    for s in expected:
        scope = test_scope(text, cls, ps, op_at, s[0], lang)
        if any(t is None or scope is None or t == scope for t in tainting): continue
        frm, to = s[2], s[3]
        i = text.find(exact, frm)
        while 0 <= i and i + len(exact) <= to:
            out.append(i); i = text.find(exact, i + len(exact))
    return out

def is_test_data_or_helper(path):
    """A fixture, mock, test data or a helper rather than a test: a literal there is
    something a test feeds in or builds with, not what it expects."""
    p = path.lower()
    parts = p.split("/")
    dirs, name = parts[:-1], parts[-1]
    data_dirs = {"fixtures", "fixture", "testdata", "mocks", "mock", "snapshots", "helpers", "helper",
                 "utils", "util", "support", "data", "stubs", "fakes", "testutils", "testhelpers", "testsupport"}
    def data_dir(d):
        bare = d.strip("_").replace("_", "").replace("-", "")
        return bare in data_dirs or (bare.startswith("test") and any(
            w in bare for w in ("util", "helper", "support", "data", "fixture", "mock", "stub", "fake")))
    data = (".json", ".jsonc", ".json5", ".csv", ".tsv", ".txt", ".yaml", ".yml", ".toml", ".xml",
            ".html", ".htm", ".snap", ".ini", ".env", ".log", ".dat", ".sql", ".svg")
    helper = any(w in name for w in ("helper", "util", "fixture", "mock", "stub", "fake", "setup"))
    return any(data_dir(d) for d in dirs) or helper or p.endswith(data)

def read(path):
    with open(path, encoding="utf-8", errors="surrogateescape", newline="") as f:
        return f.read()

def in_checkout(path):
    parts = path.split("/")
    if os.path.isabs(path) or any(p in ("", ".", "..") for p in parts):
        return False
    try:
        for i in range(1, len(parts)):
            if stat.S_ISLNK(os.lstat("/".join(parts[:i])).st_mode):
                return False
        if not stat.S_ISREG(os.lstat(path).st_mode):
            return False
        root = os.path.realpath(".")
        return os.path.realpath(path).startswith(root + os.sep)
    except OSError:
        return False

NOFOLLOW = getattr(os, "O_NOFOLLOW", 0)

def write(path, data):
    if not in_checkout(path):
        sys.exit(3)
    try:
        fd = os.open(path, os.O_WRONLY | os.O_TRUNC | NOFOLLOW)
    except OSError:
        sys.exit(3)
    with os.fdopen(fd, "wb") as f:
        f.write(data)

def read_checked(path):
    if not in_checkout(path):
        sys.exit(3)
    try:
        fd = os.open(path, os.O_RDONLY | NOFOLLOW | getattr(os, "O_NONBLOCK", 0))
    except OSError:
        sys.exit(3)
    with os.fdopen(fd, "rb") as f:
        return f.read()

BROKEN_SIGNS = ["error[E", "could not compile", "error TS", "SyntaxError", "Cannot find module",
                "ModuleNotFoundError", "ImportError", "undefined: ", "[build failed]", "error CS",
                "COMPILATION ERROR", "Transform failed", "ParseError", "IndentationError", "TabError",
                "ERROR collecting", "Test suite failed to run", "syntax error"]

def plain_lines(path):
    with open(path, "rb") as f:
        text = f.read().decode("utf-8", "surrogateescape")
    return re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", text).split("\n")

mode = sys.argv[1]
if mode == "places":
    base, text = sys.argv[2], read(sys.argv[3])
    tests = len(sys.argv) > 5 and sys.argv[5] == "tests"
    found = []
    for path in [p for p in read(sys.argv[4]).split("\0") if p]:
        if tests and is_test_data_or_helper(path):
            continue
        try:
            if not in_checkout(path) or os.lstat(path).st_size > 1048576:
                continue
            whole = read(path)
        except (OSError, ValueError):
            continue
        lines = whole.split("\n")
        lang = lang_of(path)
        offsets = expected_places(whole, lang, text) if tests else code_places(whole, lang, text)
        starts = [0]
        for line in lines[:-1]:
            starts.append(starts[-1] + len(line) + 1)
        literal = set()
        for at in offsets:
            n = bisect.bisect_right(starts, at) - 1
            literal.add((n + 1, at - starts[n]))
        if base:
            diff = subprocess.run(["git", "diff", "-U0", "--no-color", "--no-renames", "--no-ext-diff", base, "HEAD", "--", path],
                                  capture_output=True).stdout.decode("utf-8", "surrogateescape")
            added = set()
            for m in re.finditer(r"^@@ -\S+ \+(\d+)(?:,(\d+))? @@", diff, re.M):
                start = int(m.group(1))
                added.update(range(start, start + int(m.group(2) or "1")))
        else:
            added = set(range(1, len(lines) + 1))
        found.extend([path, n, col] for n, col in sorted(literal) if n in added)
    print(json.dumps(found))
elif mode == "points":
    t = read(sys.argv[2])
    n = len(t)
    points = [("first", 0)]
    if n > 1:
        points.append(("last", n - 1))
    if n > 2:
        inner = next((i for i in range(1, n - 1) if t[i] == " "), None)
        if inner is None:
            inner = next((i for i in range(1, n - 1) if not t[i].isalnum()), None)
        points.append(("inner", n // 2 if inner is None else inner))
    for name, i in points:
        print(name, i)
elif mode == "mutate":
    path, n, col, saved = sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), sys.argv[5]
    data = read_checked(path)
    with open(saved, "wb") as f:
        f.write(data)
    lines = data.decode("utf-8", "surrogateescape").split("\n")
    line = lines[n - 1]
    c = line[col]
    if c in "0123456789":
        r = str((int(c) + 1) % 10)
    elif c.isalpha():
        r = c.swapcase() if len(c.swapcase()) == 1 and c.swapcase() != c else ("y" if c == "x" else "x")
    elif c == " ":
        r = "_"
    else:
        r = "@" if c == "#" else "#"
    lines[n - 1] = line[:col] + r + line[col + 1:]
    write(path, "\n".join(lines).encode("utf-8", "surrogateescape"))
elif mode == "restore":
    with open(sys.argv[3], "rb") as f:
        write(sys.argv[2], f.read())
elif mode == "broken":
    try:
        run, base, text = plain_lines(sys.argv[2]), plain_lines(sys.argv[3]), read(sys.argv[4])
    except OSError:
        sys.exit(0)
    for sign in BROKEN_SIGNS:
        if sign in text:
            continue
        if sum(sign in l for l in run) > sum(sign in l for l in base):
            sys.exit(0)
    sys.exit(1)
elif mode == "holders":
    import hashlib
    text = read(sys.argv[2])
    held = []
    for path in sorted(p for p in read(sys.argv[3]).split("\0") if p):
        try:
            if not in_checkout(path) or os.lstat(path).st_size > 1048576:
                continue
            with open(path, "rb") as f:
                data = f.read()
        except OSError:
            continue
        if text and text in data.decode("utf-8", "surrogateescape"):
            held.append({"path": path, "sha256": hashlib.sha256(data).hexdigest()})
        if len(held) > 50:
            break
    print(json.dumps(held))
PY
}

# Install the project's dependencies so its tests can run: .tamma/config.json
# "installCommand" at commit $1, else the JavaScript lockfile (only when
# node_modules is missing). Other ecosystems fetch what they need when the
# tests build. Best effort: a failed install shows in the baseline.
exact_install() {
  local cmd
  cmd="$(git show "${1}:${TAMMA_DIR}/config.json" 2>/dev/null | jq -r '.installCommand // empty | strings' 2>/dev/null || true)"
  if [ -z "$cmd" ] && [ -f package.json ] && [ ! -d node_modules ]; then
    if [ -f pnpm-lock.yaml ]; then cmd='corepack pnpm install --frozen-lockfile'
    elif [ -f yarn.lock ]; then cmd='corepack yarn install --frozen-lockfile'
    elif [ -f package-lock.json ]; then cmd='npm ci'
    fi
  fi
  [ -n "$cmd" ] || return 0
  case "$cmd" in *$'\n'*) return 0 ;; esac
  set_scrub
  echo "Exact strings: installing the project's dependencies." >> "$LOG"
  if command -v timeout >/dev/null 2>&1; then
    env ${SCRUB[@]+"${SCRUB[@]}"} timeout -k 10 "$TEST_TIMEOUT_SECONDS" bash -c -- "$cmd" >> "$LOG" 2>&1 < /dev/null \
      || echo "Exact strings: the install failed." >> "$LOG"
  else
    env ${SCRUB[@]+"${SCRUB[@]}"} bash -c -- "$cmd" >> "$LOG" 2>&1 < /dev/null \
      || echo "Exact strings: the install failed." >> "$LOG"
  fi
}

# One string's entry. $1 = id, $2 = outcome, $3 = places tried, $4 = cap hit,
# $5 = the runs file (JSON lines), $6 = reused (true/false). The string's hash
# and the files holding it come from EXACT_TEXT_SHA and EXACT_HOLDERS.
exact_entry() {
  jq -cn --arg id "$1" --arg outcome "$2" --argjson places "$3" --argjson cap "$4" --slurpfile runs "$5" \
    --argjson reused "${6:-false}" --arg text_sha "$EXACT_TEXT_SHA" --argjson files "$EXACT_HOLDERS" \
    --arg change "$EXACT_CHANGE_SHA" --argjson in_tests "${EXACT_IN_TESTS:-false}" \
    '{id: $id, outcome: $outcome, places: $places, cap_hit: $cap, runs: $runs,
      text_sha256: $text_sha, change_sha256: $change, files: $files, reused: $reused, in_tests: $in_tests}' >> "${AGENT_HOME}/exact-entries"
}

# The previous verdict to keep, as "<outcome> <places> <cap_hit> <in_tests>", or nothing.
# $1 = the string's index in plan.json. Kept only for a verdict about the code
# (proven, not_proven) made on the same change (EXACT_CHANGE_SHA: the same test
# command and the same whole diff) whose files are EXACT_HOLDERS exactly.
exact_previous() {
  [ -n "$EXACT_CHANGE_SHA" ] || return 0
  jq -r --argjson i "$1" --argjson now "$EXACT_HOLDERS" --arg change "$EXACT_CHANGE_SHA" '
    .exactStrings[$i].previous
    | select(type == "object")
    | select(.outcome == "proven" or .outcome == "not_proven")
    | select(.change_sha256 == $change)
    | select((.files | type) == "array" and (.files | length) > 0 and all(.files[]; type == "object")
        and ([.files[] | {path, sha256}] | sort_by(.path)) == ($now | sort_by(.path)))
    | "\(.outcome) \(if (.places | type) == "number" and .places >= 0 and .places <= 3 then (.places | floor) else 0 end) \(.cap_hit == true) \(.in_tests == true)"
  ' "${TAMMA_DIR}/plan.json" 2>/dev/null || true
}

# A file the check may change: a regular file (not a link) outside the Tamma
# folder, snapshots, build or dependency output and prose documents (a README
# or SPEC example is not what the program shows). $2 = "tests" for a test file,
# else a file outside tests.
exact_candidate() {
  case "$1" in "${TAMMA_DIR}/"*) return 1 ;; esac
  case "/$1" in
    *.snap|*/__snapshots__/*|*/node_modules/*|*/dist/*|*/build/*|*/out/*|*/bin/*|*/obj/*|*/target/*|*/coverage/*|*.min.js|*.map) return 1 ;;
  esac
  case "$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')" in
    *.md|*.markdown|*.rst|*.adoc|*.asciidoc) return 1 ;;
  esac
  [ -f "$1" ] && [ ! -L "$1" ] || return 1
  if [ "${2:-}" = tests ]; then is_test_path "$1"; elif is_test_path "$1"; then return 1; fi
}

# The change the strings are checked on: the SHA-256 of the test command (from
# the base commit's config, as the runs use) and the whole diff from the merge
# base $1, outside the Tamma folder. $2 = "tree" when the branch adds no commit
# of its own: then the change is every tracked file as it is. Nothing when the
# diff cannot be read.
exact_change_sha() {
  local plan out="${AGENT_HOME}/exact-change"
  plan="$(test_plan "$1" 2>/dev/null)" || plan="none"
  if [ "${2:-}" = tree ]; then
    git -c core.quotepath=off ls-tree -r -z --full-tree HEAD > "$out" 2>/dev/null || return 0
    # Records are "<mode> <type> <object>\t<path>", NUL-ended: drop the Tamma folder's.
    python3 -I -B -c 'import sys
d = sys.argv[2].encode() + b"/"
recs = open(sys.argv[1], "rb").read().split(b"\0")
keep = [r for r in recs if r and not r.split(b"\t", 1)[-1].startswith(d)]
open(sys.argv[1], "wb").write(b"\0".join(keep))' "$out" "$TAMMA_DIR" 2>/dev/null || return 0
  else
    git diff --binary --full-index --no-renames --no-ext-diff --no-color "$1" HEAD -- . ":(exclude)${TAMMA_DIR}" > "$out" 2>/dev/null || return 0
  fi
  { printf 'tamma-exact-change-v2\0%s\0%s\0' "${2:-diff}" "$plan"; cat "$out"; } | sha256_stdin
}

# Whether the run with a changed character (its full result $1, its output $2,
# the baseline's output $3, the string $4) shows the change was noticed by the
# test command itself: it exited with a failure on its own (1-125: not passed,
# not timed out or killed) and its output shows no new build, parse or
# collection error (exact_helper broken). Which test failed is checked next.
exact_run_counts() {
  local code
  code="$(jq -r '.exit_code // empty | numbers' "$1" 2>/dev/null)" || return 1
  case "$code" in (''|*[!0-9]*) return 1 ;; esac
  [ "$code" -ge 1 ] && [ "$code" -le 125 ] || return 1
  [ "$(jq -r '.timed_out' "$1" 2>/dev/null)" != true ] || return 1
  ! exact_helper broken "$2" "$3" "$4" 2>/dev/null
}

exact_check() {
  local plan="${TAMMA_DIR}/plan.json" count base_branch base="" since="" baseline="" i id places found tried cap
  local p file line col point off start caught proven outcome runs textf pathsf testsf allf f previous nruns began mutated counts in_tests
  [ -n "$EXACT_CHECK_FILE" ] || return 0
  rm -f "$EXACT_CHECK_FILE"
  began="$(now_ms)"
  count="$(jq -r '.exactStrings // [] | if type == "array" then length else 0 end' "$plan" 2>/dev/null)" || count=0
  case "$count" in (''|*[!0-9]*) count=0 ;; esac
  [ "$count" -gt 0 ] || return 0
  [ "$count" -le "$MAX_EXACT_STRINGS" ] || count="$MAX_EXACT_STRINGS"
  echo "Exact strings: ${count} to show at runtime." >> "$LOG"
  textf="${AGENT_HOME}/exact-text"
  pathsf="${AGENT_HOME}/exact-paths"
  testsf="${AGENT_HOME}/exact-test-paths"
  allf="${AGENT_HOME}/exact-all-paths"
  runs="${AGENT_HOME}/exact-runs"
  EXACT_SAVED="${AGENT_HOME}/exact-saved"
  : > "${AGENT_HOME}/exact-entries"
  : > "$pathsf"
  : > "$testsf"
  : > "$allf"
  base_branch="$(jq -r '.baseBranch // empty | strings' "$plan" 2>/dev/null || true)"
  [ -z "$base_branch" ] || base="$(git merge-base "origin/${base_branch}" HEAD 2>/dev/null || true)"
  if [ -n "$base" ] && [ "$base" != "$(git rev-parse HEAD 2>/dev/null)" ]; then
    since="$base"
    while IFS= read -r -d '' f; do
      case "$f" in "${TAMMA_DIR}/"*) continue ;; esac
      [ -f "$f" ] && [ ! -L "$f" ] && printf '%s\0' "$f" >> "$allf"
      exact_candidate "$f" && printf '%s\0' "$f" >> "$pathsf"
      exact_candidate "$f" tests && printf '%s\0' "$f" >> "$testsf"
    done < <(git diff --name-only -z --no-renames --diff-filter=AM "$base" HEAD 2>/dev/null)
  elif [ -n "$base" ]; then
    # Nothing added on the branch itself (a split's parent): the code as it is.
    echo "Exact strings: the branch adds no commit of its own, so every tracked file is searched." >> "$LOG"
    while IFS= read -r -d '' f; do
      case "$f" in "${TAMMA_DIR}/"*) continue ;; esac
      [ -f "$f" ] && [ ! -L "$f" ] && printf '%s\0' "$f" >> "$allf"
      exact_candidate "$f" && printf '%s\0' "$f" >> "$pathsf"
      exact_candidate "$f" tests && printf '%s\0' "$f" >> "$testsf"
    done < <(git ls-files -z 2>/dev/null)
  fi
  EXACT_CHANGE_SHA=""
  if [ -n "$since" ]; then
    EXACT_CHANGE_SHA="$(exact_change_sha "$base")"
  elif [ -n "$base" ]; then
    EXACT_CHANGE_SHA="$(exact_change_sha "$base" tree)"
  fi
  for ((i = 0; i < count; i++)); do
    : > "$runs"
    EXACT_IN_TESTS=false
    id="$(jq -r --argjson i "$i" '.exactStrings[$i].id // "" | tostring' "$plan")"
    jq -j --argjson i "$i" '.exactStrings[$i].text // "" | tostring' "$plan" > "$textf"
    EXACT_TEXT_SHA="$(sha256_stdin < "$textf")"
    EXACT_HOLDERS='[]'
    if [ -z "$base" ] || ! command -v python3 >/dev/null 2>&1; then
      exact_entry "$id" not_measured 0 false "$runs"
      continue
    fi
    previous=""
    if EXACT_HOLDERS="$(exact_helper holders "$textf" "$allf" 2>/dev/null)" \
       && printf '%s' "$EXACT_HOLDERS" | jq -e 'type == "array" and length <= 50' >/dev/null 2>&1; then
      previous="$(exact_previous "$i")"
    else
      EXACT_HOLDERS='[]'
    fi
    if [ -n "$previous" ]; then
      read -r outcome tried cap in_tests <<< "$previous"
      [ "$in_tests" != true ] || EXACT_IN_TESTS=true
      echo "Exact strings: ${id} ${outcome} (kept: the same change and test command)." >> "$LOG"
      exact_entry "$id" "$outcome" "$tried" "$cap" "$runs" true
      continue
    fi
    places='[]'
    if [ -s "$textf" ]; then
      places="$(exact_helper places "$since" "$textf" "$pathsf" code 2>/dev/null)" || places='[]'
    fi
    found="$(printf '%s' "$places" | jq 'length' 2>/dev/null)" || found=0
    case "$found" in (''|*[!0-9]*) found=0 ;; esac
    # Built at run time: no literal in the code, so the expected value in the
    # change's added test lines is changed instead (port of tamma-desktop #627).
    if [ "$found" -eq 0 ] && [ -s "$textf" ]; then
      places="$(exact_helper places "$since" "$textf" "$testsf" tests 2>/dev/null)" || places='[]'
      found="$(printf '%s' "$places" | jq 'length' 2>/dev/null)" || found=0
      case "$found" in (''|*[!0-9]*) found=0 ;; esac
      [ "$found" -eq 0 ] || EXACT_IN_TESTS=true
    fi
    if [ "$found" -eq 0 ]; then
      exact_entry "$id" no_literal 0 false "$runs"
      continue
    fi
    tried=$(( found < MAX_EXACT_PLACES ? found : MAX_EXACT_PLACES ))
    cap=false
    [ "$found" -le "$MAX_EXACT_PLACES" ] || cap=true
    # The tests before any change, measured once.
    if [ -z "$baseline" ]; then
      exact_install "$base"
      measure_tests exact-base "$base" exact-base > /dev/null
      baseline="$(jq -r 'if .source == "none" or .timed_out == true then "not_measured"
        elif (.counts.passed // 0) > 0 then "ok"
        elif (.counts.failed // 0) > 0 then "baseline_failing" else "not_measured" end' \
        "${AGENT_HOME}/tests-exact-base.full.json" 2>/dev/null)" || baseline=not_measured
      [ -n "$baseline" ] || baseline=not_measured
    fi
    if [ "$baseline" != ok ]; then
      exact_entry "$id" "$baseline" "$tried" "$cap" "$runs"
      continue
    fi
    proven=false
    for ((p = 0; p < tried; p++)); do
      file="$(printf '%s' "$places" | jq -r --argjson p "$p" '.[$p][0]')"
      line="$(printf '%s' "$places" | jq -r --argjson p "$p" '.[$p][1]')"
      col="$(printf '%s' "$places" | jq -r --argjson p "$p" '.[$p][2]')"
      proven=true
      nruns=0
      while read -r point off; do
        start="$(now_ms)"
        nruns=$((nruns + 1))
        rm -f "$EXACT_SAVED"
        EXACT_FILE="$file"
        mutated=0
        exact_helper mutate "$file" "$line" "$(( col + off ))" "$EXACT_SAVED" 2>/dev/null || mutated=$?
        if [ "$mutated" -eq 3 ]; then
          # Not a regular file inside the checkout any more (a test run swapped
          # it or a folder on its path): nothing is read or written, and the
          # check stops.
          EXACT_FILE=""
          echo "Exact strings: ${file} is no longer a regular file in the checkout; the check stopped." >> "$LOG"
          return 1
        fi
        # Nothing saved means nothing was changed: nothing to put back.
        [ -s "$EXACT_SAVED" ] || [ "$mutated" -eq 0 ] || EXACT_FILE=
        if [ "$mutated" -eq 0 ]; then
          measure_tests exact-run "$base" exact-run > /dev/null
        else
          printf '{"source":"none"}' > "${AGENT_HOME}/tests-exact-run.full.json"
          : > "${AGENT_HOME}/tests-exact-run.log"
        fi
        exact_put_back || { echo "Exact strings: the runner could not put ${file} back (not a regular file in the checkout); the check stopped." >> "$LOG"; return 1; }
        counts=false
        ! exact_run_counts "${AGENT_HOME}/tests-exact-run.full.json" "${AGENT_HOME}/tests-exact-run.log" \
          "${AGENT_HOME}/tests-exact-base.log" "$textf" || counts=true
        caught="$(jq -cn --slurpfile b "${AGENT_HOME}/tests-exact-base.full.json" --slurpfile r "${AGENT_HOME}/tests-exact-run.full.json" \
          --argjson place "$(( p + 1 ))" --arg point "$point" --argjson ms "$(ms_since "$start")" --argjson cap "$MAX_EXACT_NAMES" \
          --argjson counts "$counts" '
          (($b[0].passed // []) | map({(.): true}) | add // {}) as $passed
          | ($r[0] // {}) as $run
          | [($run.failed // [])[] | select($passed[.] == true)] as $failing
          | {place: $place, point: $point,
             caught: ($counts and $run.source != "none" and $run.timed_out != true and ($failing | length) > 0),
             failing_count: ($failing | length), failing: [$failing[0:$cap][] | .[0:200]], ms: $ms}' 2>/dev/null)" \
          || caught='{"caught":false}'
        printf '%s\n' "$caught" >> "$runs"
        [ "$(printf '%s' "$caught" | jq -r '.caught')" = true ] || { proven=false; break; }
      done < <(exact_helper points "$textf")
      # No run, no proof.
      [ "$nruns" -gt 0 ] || proven=false
      [ "$proven" = false ] || break
    done
    outcome=not_proven
    [ "$proven" = false ] || outcome=proven
    echo "Exact strings: ${id} ${outcome}." >> "$LOG"
    exact_entry "$id" "$outcome" "$tried" "$cap" "$runs"
  done
  jq -cs --argjson ms "$(ms_since "$began")" '{ms: $ms, exact_check: .}' "${AGENT_HOME}/exact-entries" > "$EXACT_CHECK_FILE"
}

# Run by tamma-agent.yml "Check exact strings", after a review's result is
# uploaded, with no secret in the step's environment:
#   run-claude-code.sh --exact-check
if [ "${1:-}" = "--exact-check" ]; then
  AGENT_HOME="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-exact.XXXXXX")" || exit 0
  trap 'exact_put_back || true; rm -rf "$AGENT_HOME"' EXIT
  exact_check || echo "Exact strings: the check stopped early." >> "$LOG"
  exit 0
fi

# Test seams (tests/test-reports.test.sh):
#   run-claude-code.sh --test-plan                         (in a checkout: "<format>\t<command>" from HEAD)
#   run-claude-code.sh --parse-tests <format> <report> <output> [<exit code>]
if [ "${1:-}" = "--test-plan" ]; then
  test_plan HEAD
  exit $?
fi
if [ "${1:-}" = "--parse-tests" ]; then
  parse_test_report "${2:-}" "${3:-}" "${4:-}" "" "" "${5-1}"
  exit 0
fi

# ── Review verdict ─────────────────────────────────────────────────────────
# ONE contract, shared with the senior_developer/code-review prompt and the
# review instructions in tamma-agent.yml: the answer ends with
#   {"issues":[{file,line,severity,category,issue,fix}],
#    "summary":{"decision":"APPROVE|REQUEST_CHANGES|COMMENT","text":"…"}}
# The filter scans every `{` in the answer (last first), takes the balanced
# object that starts there (string-aware, so prose such as `void f() { … }` or
# braces inside JSON strings cannot shift it), and reads every one that parses
# and carries summary.decision. When they all agree, the LAST one is the
# verdict. When they disagree (a real REQUEST_CHANGES followed by a quoted
# APPROVE example, or the reverse) the answer is read as request_changes, never
# approve. Decisions compare without case; COMMENT is not an approval and is
# read as request_changes. Output is the normalized result.json `review`
# object. No match → no output → the run fails closed.
# shellcheck disable=SC2016  # a jq program: its $vars must not expand in the shell
REVIEW_VERDICT_JQ='
# One pass: every balanced {…} pair. Quotes count only inside an object, so an
# apostrophe or a lone quote in prose cannot hide a brace.
def object_spans($c):
  reduce range(0; $c | length) as $k ({st: [], s: false, e: false, p: []};
    $c[$k] as $ch
    | if .s then
        (if .e then .e = false elif $ch == 92 then .e = true elif $ch == 34 then .s = false else . end)
      elif $ch == 34 and (.st | length) > 0 then .s = true
      elif $ch == 123 then .st += [$k]
      elif $ch == 125 and (.st | length) > 0 then .p += [[.st[-1], $k]] | .st |= .[:-1]
      else . end)
  | .p | sort_by(-.[0]) | .[];
# Fallback for prose that confuses the one-pass scan (an unclosed `{` followed by
# an odd quote): match from each of the last 64 `{` on its own.
def balanced_end($c; $i):
  first(foreach range($i; $c | length) as $k ({d: 0, s: false, e: false};
      $c[$k] as $ch
      | if .s then
          (if .e then .e = false elif $ch == 92 then .e = true elif $ch == 34 then .s = false else . end)
        elif $ch == 34 then .s = true
        elif $ch == 123 then .d += 1
        elif $ch == 125 then .d -= 1
        else . end;
      if (.s | not) and .d == 0 then $k else empty end));
def fallback_spans($c):
  ([range(0; $c | length) | select($c[.] == 123)] | reverse | .[:64] | .[]) as $i
  | [$i, balanced_end($c; $i)];
def norm_decision: ascii_downcase | gsub("[\\s-]+"; "_");
def as_line: if type == "number" then floor
             elif type == "string" and test("^[0-9]+$") then tonumber
             else null end;
def verdict($text):
  select(type == "array" and length == 2)
  | ($text[.[0]:(.[1] + 1)] | try fromjson catch null)
  | select(type == "object" and (.summary | type) == "object" and (.summary.decision | type) == "string")
  | (.summary.decision | norm_decision) as $d
  | select($d == "approve" or $d == "request_changes" or $d == "comment")
  | {
      decision: (if $d == "approve" then "approve" else "request_changes" end),
      summary: ((.summary.text // "") | tostring),
      comments: ((.issues // []) | if type == "array" then . else [] end
        | map(select(type == "object") | {
            file: ((.file // "") | tostring),
            line: (.line | as_line),
            comment: ([.issue, (if (.fix // "") != "" then "Fix: \(.fix)" else null end)]
                      | map(select(. != null and . != "") | tostring) | join("\n")),
            severity: ((.severity // "minor") | tostring | ascii_downcase)
          }))
    };
# Only the tail matters (the verdict comes last); cap the work on huge answers.
((.result // "") | tostring | if length > 262144 then .[-262144:] else . end) as $text
| ($text | explode) as $c
# Every verdict object in the answer, last first, from both scans. An answer
# should hold one. A diff, a quoted example or the model itself can add another,
# so when they disagree the answer is never an approval: it reads as
# request_changes, with the last request_changes object as the review.
| [object_spans($c)] as $spans
| ([$spans[:2000][] | verdict($text)] + [fallback_spans($c) | verdict($text)]) as $all
| if ($all | length) == 0 then empty
  elif ($all | map(.decision) | unique | length) > 1 then
    (first($all[] | select(.decision == "request_changes"))
     | .summary = ("The answer held verdicts that disagree, so it is read as request_changes. " + .summary))
  # More objects than were checked: an approval cannot be shown to be the only verdict.
  elif ($spans | length) > 2000 and $all[0].decision == "approve" then empty
  else $all[0] end'

# extract_review_verdict <claude-output.json> <review.json> <diff-truncated:true|false>
# Writes the normalized verdict, or fails with the reason (never a partial file).
extract_review_verdict() {
  local out="$1" verdict="$2" truncated="$3"
  rm -f "$verdict"
  command -v jq >/dev/null 2>&1 || fail 70 "A review run needs jq to read the verdict."
  [ -s "$out" ] || fail 70 "The review produced no output, so there is no verdict."
  jq -c "$REVIEW_VERDICT_JQ" "$out" > "${verdict}.tmp" 2>/dev/null || true
  if [ ! -s "${verdict}.tmp" ]; then
    rm -f "${verdict}.tmp"
    fail 70 "The review did not end with a valid verdict (a JSON object with summary.decision APPROVE or REQUEST_CHANGES)."
  fi
  if [ "$truncated" = true ] && [ "$(jq -r '.decision' "${verdict}.tmp")" = "approve" ]; then
    rm -f "${verdict}.tmp"
    fail 70 "The diff was cut at the size limit and the review approved it anyway; a truncated diff cannot be approved. A person must review this change."
  fi
  mv "${verdict}.tmp" "$verdict"
}

# review_deny_rules <checkout> <home> <runner-temp>: the --disallowedTools value
# of a review. Every tool that writes, runs, fetches, starts a subagent, runs a
# skill or switches mode, then a Read deny rule
# (Grep and Glob follow Read rules) for each place outside the checkout that
# can hold a secret. A root that CONTAINS the checkout is skipped, or the
# review could not read the change at all (a self-hosted runner under /opt).
review_deny_rules() {
  local checkout="$1" home="$2" temp="$3" rules root
  # Every tool that writes, runs, fetches, starts a subagent or switches mode. A review
  # also goes through the hook, which would allow some of these at the tenant's dial.
  # A review never asks the person either (AskUserQuestion would end it waiting).
  rules="Bash,BashOutput,KillShell,TaskOutput,TaskStop,Edit,Write,MultiEdit,NotebookEdit,WebFetch,WebSearch,Task,Agent,Skill,SlashCommand,EnterPlanMode,ExitPlanMode,AskUserQuestion"
  for root in /proc /sys /dev /etc /run /var /tmp /root /mnt /opt /usr /private "$temp"; do
    case "$root" in (/*) : ;; (*) continue ;; esac
    case "${checkout}/" in ("${root%/}/"*) continue ;; esac
    rules="${rules},Read(/${root%/}/**)"
  done
  # Dot-directories of the home directory hold CLI and cloud credentials. The
  # checkout itself is usually under home, so home as a whole is not denied.
  case "$home" in
    (/*) case "${checkout}/" in
           ("${home%/}"/.*) : ;;
           (*) rules="${rules},Read(/${home%/}/.*),Read(/${home%/}/.*/**)" ;;
         esac ;;
  esac
  printf '%s' "$rules"
}

# ── Failure kind ───────────────────────────────────────────────────────────
# Why the agent stopped, as one closed code read from the CLI's own error text
# (port of tamma-desktop #539): the provider's usage limit or credits are used
# up (quota_exhausted), the model is not available to this key
# (model_unavailable), or its rate limit was hit (rate_limited). A run stopped
# by one of these may have done useful work, so the workflow pushes it for the
# next run to continue. Anything else is agent_failed. Only the error text is
# read (the result of an error answer, and the CLI's stderr), never a good
# answer, so code that merely mentions a "rate limit" does not count.
#   failure_kind <claude-output.json> <agent-stderr-file>
failure_kind() {
  local output="$1" errors="$2" text=""
  if [ -s "$output" ] && command -v jq >/dev/null 2>&1 \
     && [ "$(jq -r '.is_error // false' "$output" 2>/dev/null)" = "true" ]; then
    text="$(jq -r '.result // ""' "$output" 2>/dev/null | head -c 4000)"
  fi
  if [ -f "$errors" ]; then
    text="${text}
$(tail -c 4000 "$errors")"
  fi
  # A model id holds a digit or a dash (claude-sonnet-4, gpt-4o), so "the data
  # model were not found" is not a missing model; a status code stands alone, so
  # "429ms" is not one.
  if printf '%s' "$text" | grep -Eqi 'usage limit|credit balance|insufficient_quota|out of (usage|credits?)|(daily|weekly|monthly|session|spend|plan) limit|[0-9]+-hour limit|hit your limit|add [0-9]+ credits'; then
    echo quota_exhausted
  elif printf '%s' "$text" | grep -Eqi "not_found_error|model_not_found|selected model|model:? ?[\"'(]?[a-z0-9._:/]*[0-9-][a-z0-9._:/-]*[\"')]? (is |was )?(not found|does not exist|not available|unavailable|not supported)"; then
    echo model_unavailable
  elif printf '%s' "$text" | grep -Eqi 'rate[ _-]?limit|too many requests|overloaded|(^|[^0-9a-z.])(429|529)([^0-9a-z]|$)'; then
    echo rate_limited
  else
    echo agent_failed
  fi
}

# agent_failed_stop <reason>: record why the agent stopped, then fail.
agent_failed_stop() {
  local kind
  kind="$(failure_kind "$OUTPUT_JSON" "$AGENT_STDERR")"
  printf '%s\n' "$kind" > "${TAMMA_DIR}/failure-kind"
  case "$kind" in
    quota_exhausted) fail 70 "$1 The provider's usage limit or credits are used up (quota_exhausted)." ;;
    model_unavailable) fail 70 "$1 The model is not available to this key (model_unavailable)." ;;
    rate_limited) fail 70 "$1 The provider's rate limit was hit (rate_limited)." ;;
    *) fail 70 "$1" ;;
  esac
}

# Test seam (RunnerContractTests): print the failure kind.
#   run-claude-code.sh --failure-kind <claude-output.json> <agent-stderr-file>
if [ "${1:-}" = "--failure-kind" ]; then
  failure_kind "${2:-}" "${3:-}"
  exit 0
fi

# ── Models ─────────────────────────────────────────────────────────────────
# A model id: letters, digits, . _ : / - and an optional [suffix] such as [1m].
MODEL_ID_RE='^[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}(\[[0-9A-Za-z]{1,16}\])?$'

# The model a review plan asks for (plan.json "model"), or nothing. Tamma writes
# plan.json; the id is still checked so it can only be a model name, never
# another flag. Exit 1 = the plan names something that is not a model id.
review_model_from_plan() {
  local m=""
  if [ -s "$1" ] && command -v jq >/dev/null 2>&1; then
    # "!" = a model that is not a string. The whole value is checked below, so a
    # value with a line break is refused, never cut to its first line.
    m="$(jq -r 'if type != "object" or .model == null then "" elif (.model | type) == "string" then .model else "!" end' "$1" 2>/dev/null)" || m=""
  fi
  [ -z "$m" ] && return 0
  [[ "$m" =~ $MODEL_ID_RE ]] || return 1
  printf '%s\n' "$m"
}

# The model that did the work: the one with the most output tokens in the
# CLI's modelUsage (small helper calls run on another model), else $2 (the model
# asked for), else nothing. Never prints anything that is not a model id.
agent_model_from_output() {
  local m=""
  if [ -s "$1" ] && command -v jq >/dev/null 2>&1; then
    # Only keys that are model ids compete, so a bad key never hides the fallback.
    m="$(jq -r --arg re "$MODEL_ID_RE" '(.modelUsage // {}) | if type == "object" then ([to_entries[] | select((.value | type) == "object" and (.key | test($re)))] | sort_by(.value.outputTokens // 0) | last | .key // empty) else empty end' "$1" 2>/dev/null)" || m=""
  fi
  [ -n "$m" ] || m="${2:-}"
  [[ "$m" =~ $MODEL_ID_RE ]] || return 0
  printf '%s\n' "$m"
}

# Test seams (RunnerContractTests): run only the model reads.
#   run-claude-code.sh --review-model <plan.json>
#   run-claude-code.sh --agent-model <claude-output.json> [requested-model]
if [ "${1:-}" = "--review-model" ]; then
  review_model_from_plan "${2:-}" || exit 64
  exit 0
fi
if [ "${1:-}" = "--agent-model" ]; then
  agent_model_from_output "${2:-}" "${3:-}"
  exit 0
fi

# Test seam (RunnerContractTests): print the review's deny rules.
#   run-claude-code.sh --review-deny-rules <checkout> <home> <runner-temp>
if [ "${1:-}" = "--review-deny-rules" ]; then
  review_deny_rules "${2:-}" "${3:-}" "${4:-}"
  exit 0
fi

# Test seam (RunnerContractTests): run only the verdict filter.
#   run-claude-code.sh --extract-verdict <claude-output.json> <review.json> [truncated]
if [ "${1:-}" = "--extract-verdict" ]; then
  extract_review_verdict "$2" "$3" "${4:-false}"
  exit 0
fi

[ -f "${TAMMA_DIR}/INSTRUCTIONS.md" ] || fail 64 "Missing ${TAMMA_DIR}/INSTRUCTIONS.md — the prepare step did not run."

# D7 — fail LOUD on a missing key, never silently degrade into a no-op run that
# looks like "the agent had nothing to do".
# The key itself is never here: the workflow gave it to the key proxy (agent-user.sh)
# and set TAMMA_PROVIDER_ADDRESS to the proxy's address. No key, no proxy.
[ -n "${TAMMA_PROVIDER_ADDRESS:-}" ] || fail 78 \
  "ANTHROPIC_API_KEY secret is not set in this repository. Add it under Settings → Secrets and variables → Actions."

# Every run gets its own agent home. The CLI keeps its settings and its session
# transcripts under CLAUDE_CONFIG_DIR (default ~/.claude). On a self-hosted
# runner that is reused, a shared ~/.claude let a run read the transcripts of
# earlier runs (other tasks, other repositories) and left its own for the next
# one. The private folder lives under the runner temp directory and is removed
# when this script ends, whatever the outcome.
AGENT_HOME="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-agent-home.XXXXXX")" \
  || fail 70 "Could not create a private agent home under the runner temp directory."
chmod 700 "$AGENT_HOME"
# The agent's question (AskUserQuestion), as the hook keeps it: one line. Outside
# the checkout, so the agent's own writes cannot fake one.
export TAMMA_QUESTION_FILE="${AGENT_HOME}/question.txt"
# AGENT_STDERR_UNLOGGED: the CLI's stderr file while it is not yet in the log,
# so a run killed mid-agent (step timeout, cancel) still logs it.
AGENT_STDERR_UNLOGGED=""
on_exit() {
  # A red/green run: red's work back if the baseline run was cut short, and the
  # check file from memory (whatever an agent turn wrote there is replaced).
  if [ "${TEST_CHECK_ACTIVE:-false}" = true ]; then
    restore_red_work || true
    write_test_check
  fi
  if [ -n "$AGENT_STDERR_UNLOGGED" ] && [ -f "$AGENT_STDERR_UNLOGGED" ]; then
    cat "$AGENT_STDERR_UNLOGGED" >> "$LOG" 2>/dev/null || true
  fi
  rm -rf "$AGENT_HOME"
}
trap on_exit EXIT
export CLAUDE_CONFIG_DIR="$AGENT_HOME"
# The CLI's own temp files (background shells, tool output) and caches go in
# the same private folder, not in a /tmp or ~/.cache shared with other runs.
mkdir -p "$AGENT_HOME/tmp" "$AGENT_HOME/cache"
export CLAUDE_CODE_TMPDIR="$AGENT_HOME/tmp"
export XDG_CACHE_HOME="$AGENT_HOME/cache"

CLI_VERSION="${TAMMA_CLAUDE_CODE_VERSION:-latest}"
echo "Installing @anthropic-ai/claude-code@${CLI_VERSION}" >> "$LOG"
# Pinning is the caller's choice (repo variable TAMMA_CLAUDE_CODE_VERSION);
# 'latest' keeps a fresh install working, a pin keeps a run reproducible.
# Into the run's own folder: the agent's user may not write the machine's.
npm install -g --prefix "$AGENT_HOME/cli" "@anthropic-ai/claude-code@${CLI_VERSION}" >> "$LOG" 2>&1 \
  || fail 70 "Failed to install the claude-code CLI (see the run log)."

export PATH="$AGENT_HOME/cli/bin:$PATH"
command -v claude >/dev/null 2>&1 || fail 70 "claude-code CLI is not on PATH after install."
claude --version > "${TAMMA_DIR}/agent-version" 2>/dev/null || echo "unknown" > "${TAMMA_DIR}/agent-version"
# The model the run used is written after the agent runs; a copy already in the
# checkout is never read as this run's.
rm -f "${TAMMA_DIR}/agent-model"

# Permission mode: the agent must be able to edit files AND run the app and the
# repo's tests unattended (local servers, sockets, dev servers included). This
# runner is a repo-scoped CI VM whose only credentials are the ones the repo
# owner put there, which is what makes unattended tool use acceptable here and
# nowhere else. The repo variable TAMMA_CLAUDE_EXTRA_ARGS ADDS to this (a model,
# a turn limit); it cannot change the permission mode, which would leave the
# agent unable to run the app or its tests with nobody there to approve.
read -r -a EXTRA_ARGS <<< "${TAMMA_CLAUDE_EXTRA_ARGS:-}"
for arg in ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}; do
  case "$arg" in
    --permission-mode|--permission-mode=*|--dangerously-skip-permissions|--allow-dangerously-skip-permissions \
    |--permission-prompt-tool|--permission-prompt-tool=*|--settings|--settings=* \
    |--setting-sources|--setting-sources=*)
      fail 64 "TAMMA_CLAUDE_EXTRA_ARGS sets permissions or settings ('${arg}'). Tamma runs need the agent to run the app and its tests unattended; remove it from the repo variable." ;;
  esac
done
CLAUDE_ARGS=(--permission-mode bypassPermissions ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"})

# A review is read-only and reads only the checkout: no shell, no edits, no
# web, and TAMMA_CLAUDE_EXTRA_ARGS cannot widen it. The review job also runs
# with contents:read and no stored git credentials, and the checks below fail
# the run if anything changed anyway.
IS_REVIEW=false
[ "${TAMMA_TASK:-implement}" = "review" ] && IS_REVIEW=true
if [ "$IS_REVIEW" = true ]; then
  # The reviewed branch is untrusted text that can ask the model to read the
  # API key from outside the checkout (/proc/self/environ, the home directory,
  # the runner temp directory) and quote it in a finding. Three things stop
  # that read, and collect-results.sh removes secret values from what is sent:
  #   1. blockReadsOutsideWorkingDirectories makes the file tools refuse every
  #      path outside the checkout, symlinks from inside it included. It needs
  #      claude-code 2.1.257; an older CLI fails the review here.
  #   2. No bare Read/Grep/Glob allow rule: that would approve reads anywhere.
  #      Reads inside the working directory need no approval.
  #   3. Deny rules for the places a key can sit, in case 1 is ever lost.
  MIN_REVIEW_CLI="2.1.257"
  cli_version="$(sed -n 's/^\([0-9][0-9.]*\).*/\1/p' "${TAMMA_DIR}/agent-version" | head -n1)"
  if [ -z "$cli_version" ] \
      || [ "$(printf '%s\n%s\n' "$MIN_REVIEW_CLI" "$cli_version" | sort -V | head -n1)" != "$MIN_REVIEW_CLI" ]; then
    fail 70 "A review needs claude-code ${MIN_REVIEW_CLI} or newer to keep reads inside the checkout; this runner has '${cli_version:-unknown}'. Update the repo variable TAMMA_CLAUDE_CODE_VERSION."
  fi
  REVIEW_DENY="$(review_deny_rules "$(pwd -P)" "${HOME:-}" "${RUNNER_TEMP:-}")"
  # --setting-sources user: the branch under review is untrusted, so its
  # .claude/settings.json (hooks, permissions) must never load. A hook there
  # would run with the API key and could forge the verdict.
  CLAUDE_ARGS=(--permission-mode default
    --setting-sources user
    --settings '{"permissions":{"blockReadsOutsideWorkingDirectories":true}}'
    --disallowedTools "$REVIEW_DENY")
else
  # Before its own web fetch the CLI asks claude.ai whether the site is safe. The agent's
  # job cannot reach claude.ai; which sites it can reach, agent-network.sh decides.
  CLAUDE_ARGS+=(--settings '{"skipWebFetchPreflight":true}')
fi

# A database step or a migration review reads a branch Tamma did not write
# itself: its .claude/settings.json (hooks) must never load, or a hook could run
# with the API key or the database credential and forge the report.
case "${TAMMA_TASK:-implement}" in
  db-*|review-migration)
    [ "$IS_REVIEW" = true ] || CLAUDE_ARGS+=(--setting-sources user) ;;
esac

# A review runs on the model Tamma chose for it (plan.json "model"): a model
# other than the author's, so the review is independent. Only a review reads it;
# other plans can carry free text.
REQUESTED_MODEL=""
if [ "$IS_REVIEW" = true ]; then
  REQUESTED_MODEL="$(review_model_from_plan "${TAMMA_DIR}/plan.json")" \
    || fail 64 "The review plan names a model that is not a model id."
  [ -z "$REQUESTED_MODEL" ] || CLAUDE_ARGS+=(--model "$REQUESTED_MODEL")
fi

# Tool approvals go to the tenant's Orchestrator (runner 1.20.0+). When Tamma sent
# this run a channel, the agent runs in the default permission mode with a
# PreToolUse hook (tamma-channel.sh hook) instead of bypassPermissions: every tool
# call is asked over the channel and runs only on Tamma's allow. Tamma answers by
# its rules, a grant for the run or a remembered answer, and otherwise asks a
# person. No answer, or no channel, is a deny (fail closed). A channel that is not
# connected stops the run here rather than run tools unasked. Without a channel
# (the server has none set) the run keeps the mode above.
CHANNEL_SCRIPT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/tamma-channel.sh"
CHANNEL_STATE="${TAMMA_CHANNEL_DIR:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/tamma-channel}/state"
# Claude Code runs the hook with /bin/sh: plain single quotes, through bash (the
# downloaded script need not be executable), and any failure (a missing script,
# an error) exits 2, which blocks the call.
quoted_script="'$(printf '%s' "$CHANNEL_SCRIPT" | sed "s/'/'\\\\''/g")'"
HOOK_CMD="bash ${quoted_script} hook || { echo 'Tool call refused: the Tamma hook failed (fail closed).' >&2; exit 2; }"
GUARD_CMD="bash ${quoted_script} guard || { echo 'Tool call refused: the secret-file check failed (fail closed).' >&2; exit 2; }"
HOOKS_JSON=""
HOOK_MODE=""
NO_ACTION_TOOLS='[]'
if jq -e '.channel.url | strings | select(length > 0)' "${TAMMA_DIR}/agent-config.json" >/dev/null 2>&1; then
  channel_state="$(cat "$CHANNEL_STATE" 2>/dev/null || true)"
  case "$channel_state" in
    connected|reconnecting) ;;
    *) fail 70 "Tamma answers this run's tool approvals over its live channel, and the channel is not connected (${channel_state:-not started}). The run stops rather than run tools unasked." ;;
  esac
  # The wait for an answer, the same clamp the hook applies (empty, zero or not a
  # number is 30000 ms). Claude Code kills a hook at its timeout and then lets the
  # call through, so the hook's timeout is well past the hook's own deny.
  ask_ms="${TAMMA_ASK_TIMEOUT_MS:-}"
  case "$ask_ms" in ''|*[!0-9]*) ask_ms=30000 ;; esac
  ask_ms=$((10#${ask_ms:0:7}))
  [ "$ask_ms" -gt 0 ] || ask_ms=30000
  [ "$ask_ms" -ge 100 ] || ask_ms=100
  [ "$ask_ms" -le 600000 ] || ask_ms=600000
  export TAMMA_ASK_TIMEOUT_MS="$ask_ms"
  ask_seconds=$(( ask_ms / 1000 + 30 ))
  HOOKS_JSON="$(jq -cn --arg cmd "$HOOK_CMD" --argjson t "$ask_seconds" \
    '{PreToolUse: [{matcher: "*", hooks: [{type: "command", command: $cmd, timeout: $t}]}]}')"
  HOOK_MODE=default
  # Every Claude Code tool maps to a Tamma action and goes to the hook: web reads,
  # the to-do and task lists, plan mode, skills, tool search and subagents too
  # (1.21.0), and the agent's question (1.22.0), which the hook sends to the
  # Orchestrator. None is turned off.
  NO_ACTION_TOOLS='[]'
  echo "Tool approvals: asked of Tamma over the run's channel." >> "$LOG"
elif [ "$IS_REVIEW" != true ]; then
  # No channel: the agent's question still goes through the hook, which keeps it
  # and stops the agent, so the run waits on the person (runner 1.22.0+). A file
  # edit goes through the secret-file guard, which refuses a secret file (links
  # resolved) and otherwise leaves it to the mode above (runner 1.25.0+, port of
  # tamma-desktop #1021). Other tools keep the mode above.
  HOOKS_JSON="$(jq -cn --arg cmd "$HOOK_CMD" --arg guard "$GUARD_CMD" \
    '{PreToolUse: [{matcher: "AskUserQuestion", hooks: [{type: "command", command: $cmd, timeout: 60}]},
      {matcher: "Write|Edit|MultiEdit|NotebookEdit", hooks: [{type: "command", command: $guard, timeout: 60}]}]}')"
fi

if [ -n "$HOOKS_JSON" ]; then
  # disableAllHooks: false here outranks the repository's own .claude settings, so
  # a checked-in (or agent-written) settings file cannot switch the hook off.
  with_hooks() { jq -c --argjson h "$HOOKS_JSON" --argjson off "$NO_ACTION_TOOLS" \
    '. + {hooks: $h, disableAllHooks: false} | .permissions = ((.permissions // {}) | .deny = (((.deny // []) + $off) | unique))'; }
  hooked=()
  has_settings=false
  i=0
  while [ "$i" -lt "${#CLAUDE_ARGS[@]}" ]; do
    arg="${CLAUDE_ARGS[$i]}"
    if [ "$arg" = "--permission-mode" ] && [ -n "$HOOK_MODE" ]; then
      hooked+=(--permission-mode "$HOOK_MODE")
      i=$((i + 2))
      continue
    fi
    if [ "$arg" = "--settings" ]; then
      hooked+=(--settings "$(with_hooks <<< "${CLAUDE_ARGS[$((i + 1))]}")")
      has_settings=true
      i=$((i + 2))
      continue
    fi
    hooked+=("$arg")
    i=$((i + 1))
  done
  [ "$has_settings" = true ] || hooked+=(--settings "$(with_hooks <<< '{}')")
  CLAUDE_ARGS=("${hooked[@]}")
fi

OUTPUT_JSON="${TAMMA_DIR}/agent-output.json"
# The CLI's stderr on its own, so the failure kind reads the CLI's errors and
# not the install output above; it is appended to the log after the run (or on
# exit, if the run is killed first).
AGENT_STDERR="${TAMMA_DIR}/agent-stderr.txt"
TOKENS=0

# One agent turn. $1 = the prompt file, $2 = a session to resume (optional).
# Sets AGENT_EXIT; adds the turn's tokens to TOKENS.
run_turn() {
  local resume=()
  [ -z "${2:-}" ] || resume=(--resume "$2")
  AGENT_STDERR_UNLOGGED="$AGENT_STDERR"
  set +e
  # The prompt arrives on stdin: INSTRUCTIONS.md carries an untrusted plan slice
  # and can exceed the OS argument limit.
  # What the CLI sends as its key is this run's own value: the proxy asks for it, drops
  # it and adds the real key.
  ANTHROPIC_BASE_URL="$TAMMA_PROVIDER_ADDRESS" ANTHROPIC_API_KEY="${TAMMA_PROXY_TOKEN:-none}" \
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 \
    NO_PROXY="127.0.0.1${NO_PROXY:+,${NO_PROXY}}" no_proxy="127.0.0.1${no_proxy:+,${no_proxy}}" \
    claude --print --output-format json "${CLAUDE_ARGS[@]}" ${resume[@]+"${resume[@]}"} \
    < "$1" > "$OUTPUT_JSON" 2> "$AGENT_STDERR"
  AGENT_EXIT=$?
  cat "$AGENT_STDERR" >> "$LOG" 2>/dev/null
  AGENT_STDERR_UNLOGGED=""
  set -e
  # The agent can write anywhere in the workspace: only this script decides the
  # failure kind, so whatever the agent left there is removed.
  rm -f "${TAMMA_DIR}/failure-kind"
  # Token accounting is best-effort: a missing/unparseable usage block must not
  # fail a run that produced good code.
  local turn=0
  if [ -s "$OUTPUT_JSON" ] && command -v jq >/dev/null 2>&1; then
    turn="$(jq -r '
        (.usage.input_tokens // 0)
      + (.usage.output_tokens // 0)
      + (.usage.cache_creation_input_tokens // 0)
      + (.usage.cache_read_input_tokens // 0)' "$OUTPUT_JSON" 2>/dev/null || echo 0)"
    case "$turn" in (''|*[!0-9]*) turn=0 ;; esac
    jq -r '.result // ""' "$OUTPUT_JSON" >> "$LOG" 2>/dev/null || true
  fi
  TOKENS=$(( TOKENS + turn ))
  printf '%s\n' "$TOKENS" > "${TAMMA_DIR}/tokens"
  # Recorded for failed turns too; Tamma uses it to keep the reviewer on a
  # different model than the author.
  agent_model_from_output "$OUTPUT_JSON" "$REQUESTED_MODEL" > "${TAMMA_DIR}/agent-model" || true
}

# A turn that failed stops the run. `is_error` is the agent's own verdict; a
# zero exit with is_error:true is still a failed task.
stop_if_turn_failed() {
  stop_if_waiting_on_person
  [ "$AGENT_EXIT" -eq 0 ] || agent_failed_stop "claude-code exited with ${AGENT_EXIT}."
  if [ -s "$OUTPUT_JSON" ] && command -v jq >/dev/null 2>&1; then
    if [ "$(jq -r '.is_error // false' "$OUTPUT_JSON" 2>/dev/null)" = "true" ]; then
      agent_failed_stop "claude-code reported an error result."
    fi
  fi
  stop_if_missing_tool
}

# ── A missing program (port of tamma-desktop #538) ─────────────────────────
# The agent installs a program it needs into the checkout first. Only when it
# cannot does it end its reply with "MISSING_TOOL: <program> — <why>": the run
# stops with failure kind missing_tool (nothing is pushed), and Tamma asks the
# person once. The answer comes back in plan.json (missingTool) and is put in
# the instructions below. A review only reads, so it gets neither.

# One line of at most $1 characters: control characters become spaces, runs of
# spaces one. jq reads all its input (no early close under pipefail) and cuts
# by character, never inside one.
one_line() {
  jq -Rrs --argjson n "$1" \
    'explode | map(if . < 32 or . == 127 then 32 else . end) | implode
     | gsub(" +"; " ") | ltrimstr(" ") | rtrimstr(" ") | .[0:$n]'
}

missing_tool_instructions() {
  local program answer note
  echo
  echo "## When a program you need is missing"
  echo
  echo "If the work or its checks need a program this machine does not have, install it into this checkout first: for npm, \`npm install --no-save --ignore-scripts <package>\` (a registry package by name). Never install it for the whole machine (no \`-g\`, \`--global\`, \`sudo\`, \`brew\` or \`apt\`): the runner can be reused."
  echo "Only if you cannot install it, stop, and make this the last line of your reply:"
  echo
  echo "MISSING_TOOL: <program> — <why it could not be installed>"
  echo
  echo "Tamma then asks the person once what to do."
  echo
  echo "Docker and \`sudo\` are not available in this job, and cannot be installed. Do not stop for them. A test that needs one of them cannot run here: do not start Docker, and do not skip, change or delete the test. Say in your report which test it is, and that it needs Docker (or sudo), which is not available in the agent's job; CI runs it. It counts as neither passed nor failed. Wherever these instructions say the tests must pass, that means the tests that can run here."
  echo
  echo "This job can reach only GitHub, the package registries this project uses, this machine itself (127.0.0.1) and what the repository's owner allowed. A refused connection ends at once. Do not look for a way around it: say in your report which address the work needs. The run shows refused addresses to the owner."
  program="$(jq -r '.missingTool.program // empty | strings' "${TAMMA_DIR}/plan.json" 2>/dev/null | one_line 80 || true)"
  answer="$(jq -r '.missingTool.answer // empty | strings' "${TAMMA_DIR}/plan.json" 2>/dev/null | one_line 20 || true)"
  note="$(jq -r '.missingTool.note // empty | strings' "${TAMMA_DIR}/plan.json" 2>/dev/null | one_line 1000 || true)"
  [ -n "$program" ] || return 0
  echo
  echo "## The person's answer about ${program}"
  echo
  case "$answer" in
    skip)
      echo "An earlier run could not install ${program}. The person chose to skip the checks that need ${program}. Report those checks as not applicable, and do not run, install or look for ${program} again." ;;
    *)
      echo "An earlier run could not install ${program}."
      if [ -n "$note" ]; then
        echo "The person's answer about ${program}: ${note}"
      else
        echo "The person asked to try again."
      fi ;;
  esac
  echo "Tamma does not ask twice: if a program is still missing, the task ends."
}

if [ "$IS_REVIEW" != true ]; then
  missing_tool_instructions >> "${TAMMA_DIR}/INSTRUCTIONS.md"
fi

# The reply's last line (a closing code fence aside) names a program the agent
# could not install: stop. A review only reads, so its reply never stops it.
stop_if_missing_tool() {
  local last text
  [ "$IS_REVIEW" != true ] || return 0
  [ -s "$OUTPUT_JSON" ] || return 0
  last="$(jq -r '.result // "" | strings' "$OUTPUT_JSON" 2>/dev/null | tr -d '\r' \
    | awk 'NF && !/^[[:space:]]*(```|~~~)[[:space:]]*$/ { l = $0 } END { print l }' || true)"
  [[ "$last" =~ ^[[:space:]\`*]*MISSING_TOOL:[[:space:]]*(.*)$ ]] || return 0
  text="$(printf '%s' "${BASH_REMATCH[1]}" | one_line 500 || true)"
  while [[ "$text" == *[\`*\ ] ]]; do text="${text%?}"; done
  [ -n "$text" ] || return 0
  # Asking the person about these would change nothing: the work goes on, and CI judges it.
  if [[ "$(printf '%s' "$text" | tr '[:upper:]' '[:lower:]')" =~ ^(docker|podman|testcontainers|sudo)([^a-z0-9]|$) ]]; then
    echo "The agent says it needs ${text}. That is not available in the agent's job; CI runs what needs it." >> "$LOG"
    case "${BASH_REMATCH[1]}" in sudo) last=sudo ;; *) last=docker ;; esac
    UNAVAILABLE_WORK="$(printf '%s' "$text" | jq -Rsc --arg needs "$last" --argjson had "$UNAVAILABLE_WORK" \
      '$had + [{name: ("the agent\u0027s work: " + .)[0:200], needs: $needs}] | unique')" || UNAVAILABLE_WORK='[]'
    keep_unavailable
    return 0
  fi
  printf 'missing_tool\n' > "${TAMMA_DIR}/failure-kind"
  fail 70 "missing-tool: ${text}"
}

# ── The agent's question (port of tamma-desktop #578) ──────────────────────
# The agent asks with AskUserQuestion. The hook sends the question to the
# Orchestrator over the channel, keeps it in TAMMA_QUESTION_FILE and stops the
# agent. The run then ends cleanly with failure kind waiting_on_person: the
# workflow pushes the work so far, and the task waits, with no job held open,
# until the person answers in the main chat. The step then runs again on the same
# branch with every answer so far in plan.json (agentAnswers), put in the
# instructions below. A review only reads and never asks.

agent_question_instructions() {
  local count i question answer
  echo
  echo "## When you need the person's decision"
  echo
  echo "If you cannot go on without a decision only the person can make (a product choice, a missing requirement), ask with AskUserQuestion. Tamma sends your question to the person and stops this run: your work so far is kept on the branch, and the task goes on with their answer. Decide what the code, the plan and the project's conventions already answer yourself; ask only what they do not."
  count="$(jq -r '.agentAnswers // [] | if type == "array" then length else 0 end' "${TAMMA_DIR}/plan.json" 2>/dev/null || echo 0)"
  case "$count" in (''|*[!0-9]*) count=0 ;; esac
  [ "$count" -gt 0 ] || return 0
  [ "$count" -le 20 ] || count=20
  echo
  echo "## The person's answers to your questions"
  echo
  echo "An earlier run of this task stopped to ask the person. Its work is on this branch; carry on from it, using these answers:"
  i=0
  while [ "$i" -lt "$count" ]; do
    question="$(jq -r --argjson i "$i" '.agentAnswers[$i].question // empty | strings' "${TAMMA_DIR}/plan.json" 2>/dev/null | one_line 2000 || true)"
    answer="$(jq -r --argjson i "$i" '.agentAnswers[$i].answer // empty | strings' "${TAMMA_DIR}/plan.json" 2>/dev/null | one_line 4000 || true)"
    if [ -n "$question" ] && [ -n "$answer" ]; then
      echo
      echo "- You asked: ${question}"
      echo "  The person answered: ${answer}"
    fi
    i=$((i + 1))
  done
}

if [ "$IS_REVIEW" != true ]; then
  agent_question_instructions >> "${TAMMA_DIR}/INSTRUCTIONS.md"
fi

# The hook kept a question: end the run cleanly as waiting_on_person, before any
# other check of the turn (the hook's stop is not the agent failing).
stop_if_waiting_on_person() {
  local text
  [ "$IS_REVIEW" != true ] || return 0
  [ -s "$TAMMA_QUESTION_FILE" ] || return 0
  # 1900 characters, so "waiting-on-person: " and a note that the push failed
  # still fit the 2000-character error message.
  text="$(one_line 1900 < "$TAMMA_QUESTION_FILE" || true)"
  [ -n "$text" ] || text="The agent asked the person a question."
  printf 'waiting_on_person\n' > "${TAMMA_DIR}/failure-kind"
  fail 70 "waiting-on-person: ${text}"
}

if runs_red_then_green; then
  RED_START="$(red_start_commit)" || fail 70 "The runner cannot read HEAD, so it cannot tell which tests red writes."
  [ -z "$TESTS_FILE" ] || rm -f "$TESTS_FILE" 2>/dev/null || true
  [ -z "$UNAVAILABLE_FILE" ] || rm -f "$UNAVAILABLE_FILE" 2>/dev/null || true
  [ -z "$TEST_CHECK_FILE" ] || rm -f "$TEST_CHECK_FILE" 2>/dev/null || true
  TEST_CHECK_ACTIVE=true
  RED_PROMPT="${AGENT_HOME}/red.md"
  {
    cat "${TAMMA_DIR}/INSTRUCTIONS.md"
    echo
    echo "## This run has two steps. Step 1 of 2: red"
    echo
    echo "Write the tests for the plan slice first, before any code: tests that fail now because the behaviour they check is missing."
    echo "Change tests only, plus the smallest stubs the tests need to compile. Do not implement the change in this step."
    echo "Run the new tests and leave them failing. End with a short report: the test files you wrote and how each one fails."
    echo "A test for something that is already true and must stay true (a constraint) may pass now: put [guard] in its name."
    echo "The runner runs the tests after this step: at least one new test must fail, and tests that passed before must still pass."
  } > "$RED_PROMPT"
  echo "Step 1 of 2: red." >> "$LOG"
  run_turn "$RED_PROMPT"
  stop_if_turn_failed
  RED_SESSION="$(jq -r '.session_id // empty' "$OUTPUT_JSON" 2>/dev/null || true)"

  # Red's tests are listed and hashed before the tests run, so files a test
  # run writes are not taken for red's tests.
  RED_FILES="${AGENT_HOME}/red-files"
  RED_LIST_FAILED="The runner could not list the test files red wrote (or one has a line break in its name), so it cannot protect them."
  red_changed_tests "$RED_START" > "$RED_FILES" || fail 70 "$RED_LIST_FAILED"
  RED_TESTS="$(red_test_hashes < "$RED_FILES")"
  record_tests red "$RED_START" red-1
  measure_baseline "$RED_START"
  recheck_red
  # Verdicts go between jq calls as files: their name lists can be long.
  RED_VERDICT_FILE="${AGENT_HOME}/red-verdict.json"
  UNVERIFIED='{"outcome":"unverified","attempts":1,"reasons":["not_measured"],"new_failing":[],"broken":[],"environment":[],"already_passing":[],"guards":[]}'
  red_verdict "${AGENT_HOME}/tests-baseline.full.json" "${AGENT_HOME}/tests-red-1.full.json" 1 > "$RED_VERDICT_FILE" 2>/dev/null \
    || printf '%s' "$UNVERIFIED" > "$RED_VERDICT_FILE"
  RED_VERDICT="$(cat "$RED_VERDICT_FILE")"
  set_test_check red "$RED_VERDICT_FILE"
  if [ "$(printf '%s' "$RED_VERDICT" | jq -r .outcome)" = refused ]; then
    RED_NOTE="$(red_refusal_note "$RED_VERDICT")"
    echo "Step 1 (red) refused by the runner's check; one more red turn." >> "$LOG"
    RED_RETRY_PROMPT="${AGENT_HOME}/red-again.md"
    {
      [ -n "$RED_SESSION" ] || { cat "$RED_PROMPT"; echo; }
      echo "## Step 1 of 2: red, again"
      echo
      echo "The runner ran the tests after your step 1 and refused it:"
      echo "$RED_NOTE"
      echo
      echo "Fix this, still in step 1: change tests and the smallest stubs only, and leave the new tests failing."
    } > "$RED_RETRY_PROMPT"
    # What the test runs left in test folders is not red's, unless red's next
    # turn changes it.
    red_changed_tests "$RED_START" > "$RED_FILES" || fail 70 "$RED_LIST_FAILED"
    AFTER_TEST_RUNS="$(red_test_hashes < "$RED_FILES")"
    run_turn "$RED_RETRY_PROMPT" "$RED_SESSION"
    stop_if_turn_failed
    red_changed_tests "$RED_START" > "$RED_FILES" || fail 70 "$RED_LIST_FAILED"
    RED_TESTS="$(red_test_hashes < "$RED_FILES" | red_retry_tests "$RED_TESTS" "$AFTER_TEST_RUNS")"
    record_tests red "$RED_START" red-2
    # A second red that cannot be measured (the baseline and the first red
    # were) stays refused, for the first attempt's reasons.
    if red_verdict "${AGENT_HOME}/tests-baseline.full.json" "${AGENT_HOME}/tests-red-2.full.json" 2 > "${RED_VERDICT_FILE}.2" 2>/dev/null \
        && [ "$(jq -r .outcome "${RED_VERDICT_FILE}.2")" != unverified ]; then
      mv "${RED_VERDICT_FILE}.2" "$RED_VERDICT_FILE"
    else
      printf '%s' "$RED_VERDICT" | jq -c '.attempts = 2' > "$RED_VERDICT_FILE"
    fi
    RED_VERDICT="$(cat "$RED_VERDICT_FILE")"
    set_test_check red "$RED_VERDICT_FILE"
  fi
  if [ "$(printf '%s' "$RED_VERDICT" | jq -r .outcome)" = refused ]; then
    fail 70 "red-refused: $(printf '%s' "$RED_VERDICT" | jq -r '.reasons | join(", ")'). $(red_refusal_note "$RED_VERDICT" | tr '\n' ' ')"
  fi

  RED_LIST="$(printf '%s\n' "$RED_TESTS" | sed -n 's/^[^ ]*  /- /p')"
  echo "Red wrote $(printf '%s' "$RED_LIST" | grep -c '^- ' || true) test file(s); green may not change them." >> "$LOG"

  # Green starts a fresh session (port of tamma-desktop #522): resuming red's
  # session piles red's turns on top of green's own inputs until the session
  # compacts and drops them. A fresh session remembers nothing of step 1, so
  # its prompt carries the whole instructions, says where step 1's changes
  # are, names the tests the runner measured (those that define done, the
  # guards, and those that failed before the task) and the test files red
  # froze. Red's second turn is the same step, so it resumes red's session.
  GREEN_PROMPT="${AGENT_HOME}/green.md"
  NEW_FAILING="$(printf '%s' "$RED_VERDICT" | jq -c '.new_failing // []')"
  GUARDS="$(printf '%s' "$RED_VERDICT" | jq -c '.guards // []')"
  ENVIRONMENT="$(printf '%s' "$RED_VERDICT" | jq -c '.environment // []')"
  {
    cat "${TAMMA_DIR}/INSTRUCTIONS.md"
    echo
    echo "## Step 2 of 2: green"
    echo
    echo "Step 1 (red) ran in an earlier session. Its changes (tests, and any stubs they need) are in the working tree, not committed: see git status and git diff."
    if [ "$NEW_FAILING" != "[]" ]; then
      echo "The runner ran the tests after step 1. These fail and define done; make them pass: $(note_names "$NEW_FAILING")."
    fi
    if [ "$GUARDS" != "[]" ]; then
      echo "These pass and must keep passing: $(note_names "$GUARDS")."
    fi
    if [ "$ENVIRONMENT" != "[]" ]; then
      echo "These tests failed before this task too, so they are not this task's to fix: $(note_names "$ENVIRONMENT")."
    fi
    if [ -n "$RED_TESTS" ]; then
      echo
      echo "The test files step 1 wrote:"
      echo "$RED_LIST"
      echo
      echo "Make the tests pass by changing the code. Do not change these test files: the runner checks them, and a run that changed one fails."
      echo "If one is wrong, leave it as it is and stop: say in the report which test and why."
    elif [ "$NEW_FAILING" = "[]" ]; then
      echo "Step 1 wrote no test file. Implement the plan slice."
    fi
    echo
    echo "Then follow the instructions above: run the repo's tests, make the tests above pass, and do not commit. Where this step and the instructions above differ, this step wins."
  } > "$GREEN_PROMPT"
  echo "Step 2 of 2: green." >> "$LOG"
  run_turn "$GREEN_PROMPT"

  # Before anything else, even a provider-limit stop (whose work would be
  # pushed as partial): a run whose green changed red's tests fails, and
  # nothing is pushed.
  if [ -n "$RED_TESTS" ]; then
    RED_EDITED="$(red_tests_edited "$RED_TESTS" "$RED_START")"
    [ -z "$RED_EDITED" ] || fail 70 "red-tests-edited: ${RED_EDITED}. The tests written in the red step define done and must not change. Change the code instead; if a test is wrong, stop and say which one and why."
  fi
  stop_if_turn_failed
  record_tests green "$RED_START"
  GREEN_VERDICT_FILE="${AGENT_HOME}/green-verdict.json"
  green_verdict "$RED_VERDICT_FILE" "${AGENT_HOME}/tests-green.full.json" > "$GREEN_VERDICT_FILE" 2>/dev/null \
    || printf '{"outcome":"unverified","failing":[]}' > "$GREEN_VERDICT_FILE"
  GREEN_VERDICT="$(cat "$GREEN_VERDICT_FILE")"
  set_test_check green "$GREEN_VERDICT_FILE"
  if [ "$(printf '%s' "$GREEN_VERDICT" | jq -r .outcome)" = failed ]; then
    fail 70 "green-tests-failing: $(note_names "$(printf '%s' "$GREEN_VERDICT" | jq -c .failing)"). The tests written in step 1 must pass after step 2."
  fi
else
  run_turn "${TAMMA_DIR}/INSTRUCTIONS.md"
  stop_if_turn_failed
fi

# Review: prove the run changed nothing, then extract the verdict.
if [ "$IS_REVIEW" = true ]; then
  BASE_SHA="$(tr -dc '0-9a-f' < "${TAMMA_DIR}/base-sha" 2>/dev/null || true)"
  [ -n "$BASE_SHA" ] || fail 70 "The review cannot prove it was read-only: ${TAMMA_DIR}/base-sha is missing."
  [ "$(git rev-parse HEAD 2>/dev/null)" = "$BASE_SHA" ] \
    || fail 70 "The review run moved HEAD (a commit, reset or checkout); a review must be read-only."
  [ -z "$(git status --porcelain 2>/dev/null)" ] \
    || fail 70 "The review run modified the working tree; a review must be read-only."
  TRUNCATED=false
  [ -f "${TAMMA_DIR}/review.diff.truncated" ] && TRUNCATED=true
  extract_review_verdict "$OUTPUT_JSON" "${TAMMA_DIR}/review.json" "$TRUNCATED"
fi

echo "claude-code finished successfully." >> "$LOG"
