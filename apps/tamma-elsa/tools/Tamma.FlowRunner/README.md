# Tamma.FlowRunner

Runs a Brain flow definition file (`apps/tamma-elsa/flows/brain/definitions/<id>/<x.y.z>.json`) with no
live cell. Inside the process it hosts a Brain cell: Elsa with in-memory stores, the real bridge
service, and the given flow version seeded together with the sub-flow versions it pins. A
scripted client stands in for the Desktop. It needs no Docker, no database and no network.

```
dotnet run --project apps/tamma-elsa/tools/Tamma.FlowRunner -- <command> [options]

  dry-run   --definition <file> [--engine N] [--break <activity>]... [--step]
            [--title <text>] [--label <label>]... [--protocol v1|v2|v3] [--flows <dir>]
  sandbox   --definition <file> --script <replies.json> [--engine N] [--break <activity>]... [--step]
            [--store memory] [--flows <dir>]
  replay    --definition <file> --recording <run.jsonl> [--against <file>] [--engine N] [--flows <dir>]
  manifest
```

- **dry-run**: every AI turn and Desktop action is stubbed. An `execute` directive gets a
  succeeded receipt that passes the generic gates (tests, lint, review, acceptance, git
  outcomes). An `await_human` gets its first option, except an escalation, where the stub stops
  the run. Fan-out children are driven too. Stub receipts carry no stage-specific fields
  (triage, requirements, coding checklists), so flows that need them end at an escalation.
  Use a sandbox script to go further.
- **sandbox**: replies come from a script file, in order. The store is in memory (`--store memory`;
  there is no other store).
- **replay**: feeds a recording's start request and replies to the definition. It reports, per
  activity (the n-th run of each activity id), where the step outcomes differ from the recording.
  With `--against <file>`, it runs both versions on the same recording and compares them.
- **manifest**: prints this build's release manifest.
- `--engine N` checks the definition against engine `N`: its `requires.engine` and the engine
  each activity it uses came with. N must be at most the engine this runner implements.
- `--flows <dir>`: where sub-flow versions come from. The default is the `definitions` folder the
  file sits in, else the versions built into the runner.

## Events (stdout, JSON lines)

Every line has `{ "schema": "tamma.flow-runner.event/v1", "seq", "flow_id", "flow_version", "engine", "type", … }`.
A replay of two versions adds `"run": "a" | "b"`.

| type | fields |
|---|---|
| `run.started` | `workflow_id`, `requires_engine`, `sha256`, `start` (title, labels, protocol_version, capabilities, trigger), `breakpoints`, `store` |
| `stage.started` | `activity_id`, `activity_type`, `resumed`, `inputs` (evaluated) |
| `stage.paused` | `activity_id`, `activity_type`, `reason` (`breakpoint` / `step`), `breakpoints` |
| `stage.finished` | `activity_id`, `activity_type`, `status`, `outcome` (the port it left by, `suspended` while it waits, `Done` when it names none), `outputs` |
| `bridge.directive` | `root`, `elsa_instance_id`, `decision` (bridge wire shape), `run_flow_id`, `run_flow_version`; or `error` {status, code, required_engine} |
| `client.reply` | `kind` (`receipt` / `answer`), `stage_id`, `receipt` (StepReceipt wire shape) or `wait_id`/`choice`/`answer`, `elsa_instance_id`, `child` |
| `control.accepted` / `control.rejected` / `control.aborting` | the control line and why |
| `script.mismatch` | `reply_index`, `expected_stage`, `expected_kind`, `script` |
| `replay.diff` | `activity_id`, `occurrence`, `activity_type`, the two outcomes, `kind` (`outcome_differs` / `only_in_…`) |
| `replay.summary` | `compared`, `steps`, `differences` |
| `run.finished` | `status` (`finished`, `aborted`, `client_stopped`, `needs_newer_cell`, `bridge_error`, `max_interactions`, `not_a_root`), `detail`, `interactions`; `required_engine` for `needs_newer_cell` |

## Control (stdin)

The runner reads stdin only when `--break` or `--step` is given. Before a breakpoint step (or
any step, with `--step`) it writes `stage.paused` and waits for a line:

- `resume`: run on to the next breakpoint.
- `step`: run this step and pause before the next one.
- `abort`: stop after this step (`run.finished` with `status: aborted`).
- `breakpoints [<activity> ...]`: replace the breakpoints (none clears them) and stay paused.

Each pause reads one line, so a piped script is read in order. An `abort` sent while the run
is not paused takes effect at once. When stdin ends while the run is paused, the run is aborted.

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

A recording is the JSON lines of an earlier run. Replay uses `run.started` (`start`), every
`client.reply`, and every `stage.finished`. A cell or Desktop can record a run by writing those
three line types.

## Exit codes

0 ok (finished or aborted) · 1 replay found differences · 2 usage or unreadable file · 3 needs a
newer engine · 4 the run did not finish (script ran out or mismatched, bridge error, 500 replies).
