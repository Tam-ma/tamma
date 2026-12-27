#!/usr/bin/env bash
# Runs one slice of the C# test suite for the CI matrix (.github/workflows/ci.yml).
#
#   dotnet-test-run.sh other          every test project EXCEPT Tamma.Api.Tests and
#                                     Tamma.Platforms.IntegrationTests
#   dotnet-test-run.sh api <I> <N>    shard I of N of Tamma.Api.Tests
#   dotnet-test-run.sh workflow-exec <I> <N>
#                                     shard I of N of the full-runtime Elsa workflow
#                                     suites in Tamma.Activities.Tests (NUnit category
#                                     WorkflowExecution); `other` skips them
#   dotnet-test-run.sh cycle-reentry  SingleIssueCycleCrashReEntryTests in
#                                     Tamma.Activities.Tests (category CycleReEntry,
#                                     ~6 min: each test drives the whole cycle);
#                                     `other` skips it
#
# Run from apps/tamma-elsa, after a Release build. Kept from the old single job:
#   * --blame-hang: a test host that will not exit is named and its threads
#     dumped instead of the job dying silently;
#   * a per-project loop with a PROJECT-FAILED marker and a final recap, so the
#     failing project is never pushed out of the retrievable log window;
#   * failed test names pulled from the .trx (each WebApplicationFactory start
#     floods stdout, so the "Failed <test>" console line is easy to lose).
#
# COVERAGE=1 also collects line/branch coverage (coverlet, settings in
# coverage.runsettings). Each project writes
# tests/<project>/TestResults/<guid>/coverage.cobertura.xml; the CI
# `coverage-report` job merges every slice's files. Adds ~25-40% to test time on
# the 2-core CI runners (see the dotnet-tests-slice comment in ci.yml).
#
# No `set -e`: a failing project must not stop the loop or the recap. Steps
# whose failure must fail the job check their exit status explicitly.
set -uo pipefail

mode="${1:?usage: dotnet-test-run.sh other | workflow-exec <shard> <total> | cycle-reentry | api <shard> <total>}"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
logs=/tmp/test-logs
mkdir -p "$logs"

rc=0
failed=""
hang_timeout="${BLAME_HANG_TIMEOUT:-5m}"

# Called by the trap below.
# shellcheck disable=SC2329
dump_active_on_signal() {
  echo "==== INTERRUPTED / CANCELLED — DIAGNOSTICS ===="
  for f in "$logs"/*.log; do
    [ -f "$f" ] || continue
    echo "---- TAIL OF $(basename "$f") ----"
    tail -100 "$f"
  done
  for seq in tests/*/TestResults/*/Sequence_*.xml tests/*/TestResults/Sequence_*.xml; do
    [ -f "$seq" ] || continue
    echo "---- BLAME SEQUENCE ($seq) ----"
    cat "$seq"
  done
  exit 143
}
trap dump_active_on_signal TERM INT

coverage_args=()
if [ "${COVERAGE:-0}" = "1" ]; then
  coverage_args=(--collect "XPlat Code Coverage" --settings coverage.runsettings)
fi

run_project() {
  # $1 = project dir, remaining args = extra `dotnet test` arguments
  local proj="$1"; shift
  local name; name="$(basename "$proj")"
  echo "::group::$name"
  if dotnet test "$proj" --no-build -c Release --verbosity minimal --logger trx \
       --blame-hang --blame-hang-timeout "$hang_timeout" ${coverage_args[@]+"${coverage_args[@]}"} "$@" > "$logs/$name.log" 2>&1; then
    tail -4 "$logs/$name.log"
  else
    echo "PROJECT-FAILED: $name"
    failed="$failed $name"
    rc=1
  fi
  echo "::endgroup::"
}

run_shard() {
  # $1 = test project name, $2 = shard, $3 = total, $4 = weights file,
  # $5 = NUnit category to stay within ("" = the whole project)
  local name="$1" shard="$2" total="$3" weights="$script_dir/$4" category="$5"
  local dll="tests/$name/bin/Release/net8.0/$name.dll" list="$logs/$name-tests.txt" filter
  local only=()
  if [ -n "$category" ]; then only=(--TestCaseFilter:"TestCategory=$category"); fi
  if ! dotnet vstest "$dll" --ListFullyQualifiedTests --ListTestsTargetPath:"$list" ${only[@]+"${only[@]}"} > "$logs/$name-list.log" 2>&1; then
    echo "::error::listing $name failed"
    tail -50 "$logs/$name-list.log"
    exit 1
  fi
  # Prove the partition before running anything: every listed test is matched
  # by exactly one shard's real --filter string.
  if ! python3 "$script_dir/dotnet-test-shard.py" check --tests "$list" --total "$total" --weights "$weights"; then
    echo "::error::shard partition check failed"
    exit 1
  fi
  if ! filter="$(python3 "$script_dir/dotnet-test-shard.py" filter --tests "$list" --shard "$shard" --total "$total" --weights "$weights")"; then
    echo "::error::computing the filter for shard $shard/$total failed"
    exit 1
  fi
  # `dotnet test --filter ""` would run the whole project in every shard.
  if [ -z "$filter" ]; then
    echo "::error::empty filter for shard $shard/$total"
    exit 1
  fi
  if [ -n "$category" ]; then filter="TestCategory=$category&($filter)"; fi
  # Without this, a filter that matches nothing passes: vstest exits 0.
  run_project "tests/$name/" --filter "$filter" -- RunConfiguration.TreatNoTestsAsError=true
}

case "$mode" in
  other)
    for proj in tests/*/; do
      case "$(basename "$proj")" in
        # Sharded separately (the `api` mode).
        Tamma.Api.Tests) continue ;;
        # Owned by git-platform-integration-tests.yml (per-PR on platform paths,
        # nightly, and the run-gitea-e2e / run-gitlab-integration labels). The old
        # single CI job only ever SKIPPED it: its docker probe timed out on a
        # runner busy with 16 minutes of API-test containers. On an idle slice
        # docker answers, the full engine E2E starts, and it hung the job.
        Tamma.Platforms.IntegrationTests) continue ;;
        # Its full-runtime workflow suites run in the `workflow-exec` slice and
        # the whole-cycle crash re-entry suite in `cycle-reentry`.
        Tamma.Activities.Tests)
          run_project "$proj" --filter "TestCategory!=WorkflowExecution&TestCategory!=CycleReEntry&TestCategory!=Postgres&TestCategory!=RealKill"
          continue ;;
      esac
      run_project "$proj"
    done
    ;;
  workflow-exec)
    hang_timeout="${BLAME_HANG_TIMEOUT:-3m}"
    run_shard Tamma.Activities.Tests "${2:?shard index required}" "${3:?shard total required}" \
      dotnet-test-weights-workflow-exec.json WorkflowExecution
    ;;
  cycle-reentry)
    hang_timeout="${BLAME_HANG_TIMEOUT:-8m}"
    run_project tests/Tamma.Activities.Tests/ --filter "TestCategory=CycleReEntry"
    ;;
  api)
    run_shard Tamma.Api.Tests "${2:?shard index required}" "${3:?shard total required}" dotnet-test-weights.json ""
    ;;
  *)
    echo "unknown mode: $mode" >&2
    exit 2
    ;;
esac

echo "==== TEST RECAP ===="
if [ "$rc" -ne 0 ]; then
  echo "FAILED PROJECTS:$failed"
  for n in $failed; do
    echo "---- FAILED TESTS IN $n (from .trx) ----"
    trx=$(find "tests/$n/TestResults" -maxdepth 1 -name '*.trx' -printf '%T@ %p\n' \
      2>/dev/null | sort -rn | head -1 | cut -d' ' -f2-)
    if [ -n "$trx" ]; then
      tr '<' '\n' < "$trx" \
        | grep 'UnitTestResult ' \
        | grep 'outcome="Failed"' \
        | grep -oE 'testName="[^"]*"' \
        | sed 's/^/  FAILED: /' \
        || echo "  (no Failed results in .trx — likely a host/hang exit)"
    else
      echo "  (no .trx found)"
    fi
    for seq in "tests/$n/TestResults"/*/Sequence_*.xml "tests/$n/TestResults"/Sequence_*.xml; do
      [ -f "$seq" ] || continue
      echo "---- BLAME HANG SEQUENCE ($seq) ----"
      cat "$seq"
    done
    echo "---- OUTPUT OF FAILED PROJECT $n (tail 200) ----"
    tail -200 "$logs/$n.log"
  done
else
  echo "ALL PROJECTS PASSED"
fi
exit "$rc"
