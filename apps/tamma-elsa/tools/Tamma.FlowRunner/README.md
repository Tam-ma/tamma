# Tamma.FlowRunner

Runs a Brain flow definition file (`<id>/<x.y.z>.json`) with no live cell. The runner has no flows of
its own: every command needs a definition or a folder. Inside the process it hosts a Brain cell: Elsa with in-memory stores, the real bridge
service, and the given flow version seeded together with the sub-flow versions it pins. A
scripted client stands in for the Desktop. It needs no Docker, no database and no network.

```
dotnet run --project apps/tamma-elsa/tools/Tamma.FlowRunner -- <command> [options]

  dry-run   --definition <file> [--engine N] [--break <activity>]... [--step]
            [--title <text>] [--label <label>]... [--protocol v1|v2|v3] [--flows <dir>]
            [--stubs <stubs.json>] [--capability <name>]... [--input <name=value>]... [--views]
  sandbox   --definition <file> --script <replies.json> [--engine N] [--break <activity>]... [--step]
            [--store memory] [--flows <dir>]
  replay    --definition <file> --recording <run.jsonl> [--against <file>] [--engine N] [--flows <dir>]
  manifest         --flows <dir>
  delivers-changes --flows <dir> [--enabled <enabled.json>] [--baseline <dir>]
                   [--newly-admitted <flow@version,...>] [--format json|markdown] [--flows-commit <sha>]
  batch            --out <dir> [--parallel N]
```

- **dry-run**: every AI turn and Desktop action is stubbed. An `execute` directive gets a
  succeeded receipt with the outputs its step declares (`OutputsOf(stage)` in the flow's policy,
  found through `StageOutputs`), so every flow runs to a normal finish. An `await_human` gets its
  first option, except an escalation, where the stub stops the run. Fan-out children are driven
  too. `--stubs` changes the answer of chosen steps (see below).
  `--capability` (repeatable) goes into the start request. A `v3` run is full v3 only with
  `--capability full_v3`; without it the bridge runs it as v2, as a live cell does. A dry run
  declares `for_each` by itself when the flow, or one it may start, uses it; a sandbox script needs it in its own `start.capabilities` for a flow that uses it.
  The same goes for `calls_and_fill` with `call`, `after`, `fill` and `questions_from`, and for `seats`,
  for `for_each_flows` when a stage has both `for_each` and `sub_flow`, for `stage_prompts` with `prompt`, for `data_calls` with the calls that need it, for `release_publish` with `git.release.publish`, for `read_only_steps` with `read_only`, for `pr_delivery` with `merge_pull_request` or `forge.pr.checks.wait`, for `preview_teardown` with `preview.teardown`, for `local_flows` with `local_flow.run`, and for `requirements_settled_by` with `untilAnswered: true`.
  The runner has no prompt store: a step's `prompt` has stand-in texts.
  `--input` (repeatable) sets one of the flow's `inputs`. An input that is left out gets its value from the
  `--label`s when it has `from_labels`, else the first value the flow lists. In a script or a recording they
  are `start.inputs`: `{"mode": "full"}`.
  `--views` also prints what the bridge shows a client (`bridge.active`, `bridge.events`).
- **sandbox**: replies come from a script file, in order. The store is in memory (`--store memory`;
  there is no other store).
- **replay**: feeds a recording's start request and replies to the definition. It reports, per
  activity (the n-th run of each activity id), where the step outcomes differ from the recording,
  and whether the run ended differently (`activity_id: run.finished`).
  With `--against <file>`, it runs both versions on the same recording and compares them.
- **manifest**: prints the release manifest of the definitions in `--flows <dir>`, plus what the
  bridge starts: `roots` (`workflow_id`, `flow_id`, `desktop_only`) and `children` (`workflow_id`, `flow_id`).
  The roots are the coded flows and every other flow in the folder. A flow with `tamma:subflow` is one of the
  `children` instead: a dry run of it alone ends as `not_a_root`; `desktop_only` is of its newest version.
- **delivers-changes**: validates input paths (rejecting symlinks inside target or baseline,
  overlapping target/baseline paths, and any `--enabled` path other than the candidate repository's
  own `enabled.json` when `--baseline` is set), reads every definition file, required
  `../subflows/lock.json` (strict structure and exact semver pins), every referenced
  `../prompts/<name>.md` (validated with `BrainPrompts.BodyOf` and `BrainPrompts` single-prompt and
  combined-step byte limits), and `--enabled` strictly as UTF-8 (`BrainFlowCatalog.DecodeUtf8`)
  before running child-flow graph checks, validates every definition (`BrainFlowValidator.Read`)
  and every pool's child-flow graph in `--flows <dir>` (and in `--baseline <dir>` when supplied),
  then prints one deterministic JSON document (or a sorted Markdown table with
  `--format markdown [--flows-commit <sha>]`; see `flows-audit.md` next to this README — note that
  the report command itself exits `4` without `--baseline` while enabled versions are refused, or
  `3` if an enabled version has unknowns, which matters under `set -e`).
  Each flow version is inspected from the engine's emitted steps (`CatalogFlowPolicy.StepFor` for
  catalog flows and `BrainFlowFacts.CodedStepsOf` for pinned coded templates) and across every flow
  it can start per pool: catalog `sub_flow` stages follow their exact pin only, while every other
  started child (coded children and `refusalRoutes`) traverses all versions in the pool matching
  the declared range regardless of `lock.json`. Offered-only `next_flow` edges are excluded:
  - Definition wiring is checked by normalizing each definition (stripping only top-level flow
    identity/metadata, known `tamma:*` `customProperties`, and Elsa `designer` positions) and
    matching the rest against the pinned template list (`Contracts/known-flow-templates.v1.json`).
    Any unrecognized shape, input binding, variable default, activity type, or connection is
    reported as `unknown` (exit `3`). Catalog flows must match the catalog template plus have their
    spec inspected; coded flows are clean only when their whole normalized definition matches a
    hand-reviewed clean template (`desktop-requirements`, `desktop-triage`).
  - Provider tools (`allowed_tools`) are resolved solely against the pinned Desktop `v0.1.81` tool
    table (`Contracts/brain-allowed-tools.v1.json`). Any tool whose Desktop tools include `Bash`
    counts as able to change files (`reason: "shell"`, `"allows a shell"`), regardless of its name;
    any tool with `Edit`, `Write`, or `MultiEdit` without `Bash` counts as `reason: "edit"`
    (`"can edit files"`). Absent or unsupported (`no_tool_yet`) names are unknown (`unknown`,
    `reason: "unknown"`).
  - Steps with an empty `exact_calls` list are classified as Desktop's default provider turn
    (`driver.rs:2068-2076`, empty `allowed_tools`): stage `sync` routes to `sync_branch`
    (`brain_exec.rs:3891-3893`, refused as `git`), and other stages grant zero tools.
  - Typed calls (`verify_gate`, `git_action`, `tracker_action`, `file_issue`, `mcp_tool`, and
    unsupported types such as `project_probe`, `hygiene_action`, `done_facts`, `forge_action`) are
    judged solely against the pinned Desktop `v0.1.81` executor contract
    (`Contracts/brain-call-keys.v1.json`), including supported types, keys, and per-workflow
    overrides. Anything unsupported by that contract is reported as `unknown` (exit `3`), while
    preserving any known file-changing diagnostic.
  - Any flow version that can change files — directly or through any flow it can start — is refused.
    `delivers_changes` is included in JSON as informational output from `BrainFlowDelivery.InspectOwn`
    and is never used for the refusal verdict.
  With `--enabled <enabled.json>` (known sections: `brain`, `lite`, `desktop`; `brain` maps flow id
  to `true`/`false`; missing id or `brain` section means `true`), every refused or unknown version
  of an enabled flow is added to `refused` (`status: "failing"` or `"unknown"`, `blocking`, `pools`,
  `message`, `changes_files`, `unknown`, `baseline_changes`) and printed on stderr in plain words.
  With `--baseline <dir>` (a separate checkout of the flows repository's `main` branch containing
  `brain/`, `enabled.json`, `subflows/lock.json`, and referenced `prompts/`, read with the same
  strict reader; `--enabled` must point to the candidate repository's own `enabled.json`), a refused
  or unknown version `V` of an enabled flow is non-blocking only when:
  (a) the flow was enabled in the baseline too;
  (b) `V` exists in the baseline, byte-identical, with the same prompts and catalog `sub_flow` pins;
  (c) every baseline version of that flow still exists byte-identical with the same prompts and pins (removing or modifying any baseline version blocks);
  (d) for every flow `V` can start transitively (exact pins for catalog `sub_flow`, all matching versions in the pool for ranged children), its enabled state matches the baseline and (c) and (e) hold for it as well;
  (e) if versions were added to the flow (or a transitively started flow), every baseline version of that flow is directly startable (none is `only_for_flows`) and all baseline versions share an identical pool set;
  and `V` is not passed via `--newly-admitted <flow@version,...>`.
  Adding a new version to an already-enabled ranged child can allow older clients to start an
  already-enabled, already-failing parent flow when the added child drops a client capability
  requirement; baseline comparison accepts that case without blocking.
  Deployment and feature-release eligibility (such as `engine-features.json` admitting a previously
  held version in the flows repository's index) stays outside `Tamma.FlowRunner`: the flows
  repository CI must compare what its own index admits on `main` versus the candidate and pass any
  newly admitted versions via `--newly-admitted <flow@version,...>` (or run without `--baseline`
  for them) so refused or unknown newly admitted versions always block.
  Otherwise it blocks (exit `3` for unknown, exit `4` for refused), naming what changed compared
  with the baseline on stderr and in `baseline_changes`. When a flow version is both refused for
  known file changes and contains unknown entries, stderr prints both reasons (`FAILING+UNKNOWN`).
  Existing baseline findings are still printed on stderr and recorded in JSON with `blocking: false`.
  Without `--baseline`, every refused or unknown version of an enabled flow blocks.
  CI must check out `--baseline <dir>` from the repository's `main` branch and pin the
  `Tamma.FlowRunner` release version and checksum in the workflow itself rather than reading the
  baseline path, baseline settings, or tool version from the pull request under test (never from the
  candidate's `flows.json`):

  ```yaml
  name: Brain flow file-change gate
  on:
    pull_request:
  jobs:
    delivers-changes:
      runs-on: ubuntu-latest
      env:
        RUNNER_TAG: flow-runner-<pinned-7-char-sha>
        RUNNER_ARCHIVE: tamma-flow-runner-x86_64-unknown-linux-gnu.tar.gz
        RUNNER_SHA256: <pinned-sha256-from-release-SHA256SUMS>
      steps:
        - name: Check out baseline (main)
          uses: actions/checkout@v4
          with:
            ref: main
            path: baseline
        - name: Check out candidate
          uses: actions/checkout@v4
          with:
            ref: ${{ github.event.pull_request.head.sha }}
            path: candidate
        - name: Download and verify pinned Tamma.FlowRunner
          run: |
            curl -fsSL -o runner.tar.gz \
              "https://github.com/Tam-ma/tamma/releases/download/${RUNNER_TAG}/${RUNNER_ARCHIVE}"
            echo "${RUNNER_SHA256}  runner.tar.gz" | sha256sum -c -
            tar -xzf runner.tar.gz
        - name: Run file-change gate
          run: |
            # Compare deployment index eligibility between baseline and candidate in flows CI;
            # pass any newly admitted flow@version entries via --newly-admitted.
            ADMITTED_ARGS=()
            if [ -n "${NEWLY_ADMITTED:-}" ]; then
              ADMITTED_ARGS+=(--newly-admitted "${NEWLY_ADMITTED}")
            fi
            ./tamma-flow-runner-x86_64-unknown-linux-gnu/Tamma.FlowRunner delivers-changes \
              --flows candidate/brain \
              --enabled candidate/enabled.json \
              --baseline baseline \
              "${ADMITTED_ARGS[@]}"
  ```

  Exit codes (precedence `2`, `1`, `3`, `4`): `0` clean (or only non-blocking baseline findings),
  `2` bad usage, unreadable/empty folder, symlink, overlapping `--baseline`, foreign `--enabled`
  with `--baseline`, missing/malformed `lock.json` or prompt (including missing front matter, empty
  body, or size limit exceeded), invalid UTF-8, malformed `--enabled` or `--newly-admitted`,
  missing/broken `--baseline`, or invalid definition (empty stdout), `1` invalid child-flow graph,
  pool mismatch, unused `requires.flows` dependency, or missing/unlocked/inconsistent child pin in
  either candidate or baseline (empty stdout), `3` any blocking unknown finding (or any unknown
  finding without `--enabled`; full output on stdout), `4` one or more blocking refused versions of
  enabled flows (full output on stdout and plain-word refusal lines on stderr).
- **batch**: many dry runs in one process, which is about twice as fast as a process for each. Stdin
  has one run per line, `{"id": "a", "args": ["dry-run", "--definition", "…"]}`. Each run writes its
  events to `<out>/<id>.jsonl`, the same events as on its own. As it ends, one line goes to stdout:
  `{"id": "a", "exit": 0, "stderr": "…"}`, with the last 2,048 characters of its errors. A run that
  throws, or whose events file is already there, gets exit 1 and the others carry on. `--parallel` defaults to the number of cores. The batch
  itself exits 0 once every run has a line, or 2, with nothing started, when a line cannot be used.
- `--engine N` checks the definition against engine `N`: its `requires.engine` and the engine
  each activity it uses came with. N must be at most the engine this runner implements.
- `--flows <dir>`: where sub-flow versions come from. The default is the `definitions` folder the
  file sits in. A flow that starts sub-flows needs one of the two.

## Releases

Programs that run the runner without a checkout, such as the flow editor, download it from a GitHub
release: `flow-runner-<7-character commit>`, one per commit
(`.github/workflows/release-flow-runner.yml`). A push to main that changes the runner or a project it
builds from makes one; for another commit on main, run the workflow by hand with that commit.

- One archive per system: `tamma-flow-runner-<system>.tar.gz`, for `aarch64-apple-darwin`,
  `x86_64-apple-darwin`, `x86_64-unknown-linux-gnu` and `x86_64-pc-windows-msvc`.
- Each holds one folder, `tamma-flow-runner-<system>/`, with a self-contained build (no .NET install
  needed). The program is `Tamma.FlowRunner` (`Tamma.FlowRunner.exe` on Windows), started the same way
  as `dotnet run … --` above. `COMMIT` holds the full commit.
- `SHA256SUMS` covers every archive. A release holds no flows.

## Events (stdout, JSON lines)

Every line has `{ "schema": "tamma.flow-runner.event/v1", "seq", "flow_id", "flow_version", "engine", "type", … }`.
A replay of two versions adds `"run": "a" | "b"`.

| type | fields |
|---|---|
| `run.started` | `workflow_id`, `requires_engine`, `sha256`, `start` (title, labels, protocol_version, capabilities, trigger: the request), `protocol_version` (what the run got), `breakpoints`, `store` |
| `stage.started` | `activity_id`, `activity_type`, `resumed`, `inputs` (evaluated) |
| `stage.paused` | `activity_id`, `activity_type`, `reason` (`breakpoint` / `step`), `breakpoints` |
| `stage.finished` | `activity_id`, `activity_type`, `status`, `outcome` (the port it left by, `suspended` while it waits, `Done` when it names none), `outputs` |
| `bridge.directive` | `root`, `elsa_instance_id`, `decision` (bridge wire shape), `run_flow_id`, `run_flow_version`; or `error` {status, code, required_engine} |
| `client.reply` | `kind` (`receipt` / `answer`), `stage_id`, `receipt` (StepReceipt wire shape) or `wait_id`/`choice`/`answer` (and `expired: true` when the wait expires), `elsa_instance_id`, `child` |
| `bridge.active` | with `--views`, after each directive: `response`, the caller's active runs with any running children; or `error` |
| `bridge.events` | with `--views`, once before `run.finished`, however the run ended: `response`, the root run's events; or `error`. Missing only when no run started |
| `bridge.fan_in` | `elsa_instance_id`, `stage_id`, `children` (id and outcome): every fan-out child ended and the runner reported them to the parent. `targets` when it also said how many targets the child listed; a replay says the same |
| `control.accepted` / `control.rejected` / `control.aborting` | the control line and why |
| `stub.undeclared` | `workflow_id`, `stage_id`: a dry run met a step whose policy declares no outputs; its receipt says only `succeeded` |
| `script.mismatch` | `reply_index`, `expected_stage`, `expected_kind`, `script` |
| `replay.diff` | `activity_id`, `occurrence`, `activity_type`, the two outcomes, `kind` (`outcome_differs` / `only_in_…`) |
| `replay.summary` | `compared`, `steps`, `differences`, `run_status` (how each run ended) |
| `run.finished` | `status` (`finished`, `aborted`, `client_stopped`, `needs_newer_cell`, `bridge_error`, `max_interactions`, `not_a_root`), `detail`, `interactions`; `required_engine` for `needs_newer_cell` |

## Control (stdin)

The runner reads stdin only when `--break` or `--step` is given. Before a breakpoint step (or
any step, with `--step`) it writes `stage.paused` and waits for a line:

- `resume`: run on to the next breakpoint.
- `step`: run this step and pause before the next one.
- `abort`: stop here; the paused step does not run (`run.finished` with `status: aborted`).
- `breakpoints [<activity> ...]`: replace the breakpoints (none clears them) and stay paused.

Each pause reads one line, so a piped script is read in order. An `abort` sent while the run
is not paused takes effect before the next step. When stdin ends while the run is paused, the run is aborted.

## Stub overrides (`--stubs`)

To try a failure or an escalation in a dry run, name the steps that should answer differently:

```json
{
  "steps": {
    "green": { "receipt": { "tests_passed": false } },
    "desktop-issue-cycle/verify": [ { "receipt": { "tests_passed": false } }, {} ],
    "approve": { "choice": "decline" },
    "ask": { "expired": true },
    "*": { "receipt": { "status": "failed" } }
  }
}
```

- A key is a stage id, or `<flow>/<stage>` for that flow only. The second form wins. `*` applies to
  every step that neither form names; a step that is named never falls back to it.
- `receipt` is merged into the normal stub receipt: objects merge, any other value replaces, `null` removes the field.
- `choice` and `answer` answer a question to the person.
- `expired: true` lets the question's deadline pass instead: the runner fires the wait's own timer, and
  the flow leaves by its `Expired` port. It takes no `choice` or `answer` (exit 2). A wait without a
  deadline never expires: the run ends as `client_stopped`.
  When a fan-out child's wait expires there is no `bridge.directive` line for it; the run goes on with
  what the bridge shows next.
- An object applies on every visit to the step. A list applies visit by visit, then the normal stub returns.
  A list under `*` counts the visits of each step.
- A stage that hands out a step and then asks the person (such as `ask`) counts the two apart:
  `receipt` entries go to the step, `choice`, `answer` and `expired` entries to the question.
- An unknown field, a wrong type, a null in a list or an incomplete receipt is refused (exit 2). A step the run never reached is named on stderr (`*` never is).

The `client.reply` events of a plain dry run show what each step normally reports. Any other
`StepReceipt` field may be set too, such as `review_issues`. A stage that
repeats an earlier value, such as `coding.red_tests_sha256`, needs the same override on both stages.

A stage with `for_each` normally reports one target that succeeded, or as many as an earlier step reported
for the same list. Set `items` to try another ending:
`{"receipt": {"items": [{"id": "target-0", "status": "failed", "reason_code": "unreachable"}]}}`.

A step that lists targets for a stage with `for_each` and `sub_flow` normally reports one target. Set `targets`
to start more flows: `{"receipt": {"targets": 3}}`. That also works on a `sub_flow` stage whose child makes the
list; there only `targets` counts. A script file cannot set it: such a child lists one. The runner reports how each of them really ended, never a
`merge_conflict`. It answers the steps of parallel flows one after the other.

A stage with `after` normally reports every call as done. Set `calls` to try another ending:
`{"receipt": {"calls": [{"id": "call-0", "status": "done"}, {"id": "call-1", "status": "needs_approval"}]}}`.
The runner never fills a text: it prints the template.

A stage with `seats` normally reports that every seat approved. Set `result` and `votes` together to try
another ending: `{"receipt": {"result": "rejected", "votes": {"approved": 1, "rejected": 2, "undecided": 0}}}`.
A `next_flow` shows in the last `bridge.directive`, when its pinned version is in the folder and can run. The runner does not start it.

## Adding a stage or a policy

Add the stage to its policy's `OutputsOf`. A new policy also gets a line in
`StageOutputs.ByPrepareActivity`. The runner tests dry-run every root flow and fail when a step
declares nothing.

## Testing a folder of definitions

The runner tests always use small sample flows that they write themselves. The dry-run tests also
run a folder of definitions (`<id>/<x.y.z>.json`): the one in `TAMMA_FLOW_DEFINITIONS`, else
`apps/tamma-elsa/flows/brain/definitions` when there is one (not in this repo).
They fail when the variable names a folder that is missing or empty.

```
TAMMA_FLOW_DEFINITIONS=<dir> dotnet test apps/tamma-elsa/tests/Tamma.FlowRunner.Tests --filter DefinitionFolderTests
```

## Script and recording files

A sandbox script:

```json
{
  "start": { "title": "Commit", "labels": [], "protocol_version": "v3", "capabilities": [], "trigger": null },
  "replies": [
    { "kind": "receipt", "stage_id": "stage", "receipt": { "status": "succeeded", "outcome": "staged" } },
    { "kind": "answer", "stage_id": "approve", "choice": "approve" }
  ]
}
```

An answer may say `"expired": true` instead of `choice` or `answer`, as in a stubs file.

A recording is the JSON lines of an earlier run. Replay uses `run.started` (`start`), every
`client.reply`, every `stage.finished`, and `run.finished` if present. A cell or Desktop can record a run by writing those
three line types.

## Exit codes

0 ok (finished or aborted, or clean `delivers-changes`) · 1 replay found differences (even when a run did not finish) or `delivers-changes` child-flow graph error · 2 usage,
unreadable file (definition, script, recording, stubs, `lock.json`, prompt, `--enabled`, or `--baseline`) or a definition that does not load · 3 needs a
newer engine or `delivers-changes` unknown tool/action/definition · 4 the run did not finish (script ran out or mismatched, bridge error, 500 replies) or `delivers-changes` refused an enabled flow version.
