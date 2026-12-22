# Brain flows

The workflows a Brain cell runs over the bridge (`/internal/brain/v1/*`), as Elsa 3 definition
files. Code keeps only the activities, the policies they call, and the safety bounds.

No definition is in this repository or in the cell image. They live in the internal flows repository.
Its CI checks them with the tests here and deploys them to a signed store that cells read at run time
(see [The flow store](#the-flow-store)). **Never commit a real definition here**: tests and examples
use small made-up flows.

```
flows/brain/
  schema/brain-flow.schema.json    JSON Schema for a definition file
  catalog/activity-catalog.json    generated: activities and engine versions
```

## A definition file

`<flow-id>/<major.minor.patch>.json`: an Elsa 3 workflow definition, in the shape Elsa Studio exports (the root is a `Elsa.Flowchart`).
Tamma adds:

| Field | Meaning |
|---|---|
| `requires.engine` | `">=N"`: the lowest cell engine API version that can run this version (`">=N.0"` means the same). |
| `requires.flows` | Sub-workflows this flow starts, each pinned to a range: `{"desktop-subtask": "^1.0.0"}`. A sub-workflow not listed here is not started. |
| `customProperties["tamma:flowVersion"]` | This version, `major.minor.patch`. Must match the file name. |
| `customProperties["tamma:pools"]` | `["desktop"]` or `["desktop", "saas"]`: which cells load it. |
| `customProperties["tamma:rollbackOf"]` | Set on a rollback: the earlier version it republishes. |
| `version` | Elsa's integer version: the file's place in the flow's history (1, 2, 3 …). |

Policy values (step budgets, retry budgets, review rounds, fan-out labels, wait timeouts) are
inputs on each flow's `Init` step. Each must be a literal within the `safety_bounds` listed in the
catalog: a flow can tighten a bound but never loosen it. A definition that tries is refused, and the
policies clamp the values as well.

## The flow store

The store is a cell's only source of flows.

| Variable | `BrainFlows:` key | Meaning |
|---|---|---|
| `TAMMA_BRAIN_FLOWS_S3_ENDPOINT` | `S3Endpoint` | needed: S3 API address of the store |
| `TAMMA_BRAIN_FLOWS_S3_ACCESS_KEY_ID` | `S3AccessKeyId` | needed: read-only credential for the bucket |
| `TAMMA_BRAIN_FLOWS_S3_SECRET_ACCESS_KEY` | `S3SecretAccessKey` | needed: its secret |
| `TAMMA_BRAIN_FLOWS_S3_BUCKET` | `S3Bucket` | default `tamma-flows-brain` |
| `TAMMA_BRAIN_FLOWS_CHANNEL` | `Channel` | the folder in the bucket: `production` (default) or `staging` |
| `TAMMA_BRAIN_FLOWS_REFRESH_MINUTES` | `RefreshMinutes` | minutes between checks, 1–1440, default 5 |

At startup and on each refresh the cell reads the index and verifies its signature with a key built
into the cell (current or next). It refuses an index number lower than the highest it has trusted,
checks the hash of each new definition, and runs `BrainFlowValidator` on it. Then it seeds the new
versions. The last good index and definitions are kept in the cell's own Postgres (Elsa's key-value
table), so a restart needs no network, and starting a run never waits for it.

A new run takes the newest version, up to the flow's active one, that this cell's engine supports and
that passes the validator. Runs in flight stay on the row they started on. A store version with the
same id, version and content as a seeded one is that same row. A run starts only on what the store
holds: a Studio edit or a row an older image left in the database never stands in.

**When a check fails**, the cell keeps the last good flows and logs `Brain flow store check failed`
with a reason. `GET /internal/brain/v1/health` (under `flows`) and `GET /internal/brain/v1/manifest`
(under `flow_store`) show it as `last_failure`, next to `checked_at` and the index number in use
(`seq`). To verify a switch to a new index, read `seq`.

| Reason | Meaning |
|---|---|
| `store_unreachable`, `store_access_denied`, `store_empty` | no answer, the credential was refused, or no index there |
| `bad_signature`, `index_malformed`, `wrong_store` | not signed by a trusted key, not an index, or for another target or channel |
| `index_went_back`, `index_changed_without_new_number` | an older index, or other content under the same number |
| `wrong_hash`, `definition_missing` | a definition is not what the index says, or is not there |
| `cell_error` | the cell's own database or runtime failed |
| `store_not_configured` | the endpoint or credential is not set: the cell runs on its last good flows |

One version that fails the validator or needs a newer engine does not fail the check: it is skipped
with a log line (`Brain flow <id>@<version> … skipped`) naming the rule, and the version before it is
used. Logs hold ids, versions, hashes and reasons, never a definition or a credential.

**A cell with no flows at all** (no settings and nothing kept, or a first check that failed) still
starts and stays up. `/health` answers `503` with `ready: false` and the `reason`, and every start
gets `503 flow_unavailable` with the same `reason`. When the settings are there, it keeps checking and
turns ready once it has a set. While the definitions are being seeded the `reason` is `seeding`, or
`seeding_failed` when that gave up.

A ready cell with no valid version of one flow refuses that flow only, with `503 flow_unavailable` and
a `reason` of `not_in_store` or `no_valid_version`. If every version needs a newer engine, the answer is
`409 needs_newer_cell`.

## Versions

- **patch**: a fix (values, wiring, names, text).
- **minor**: a compatible addition: a new input, output, outcome or step, a higher `requires.engine`,
  other pools, or a new or changed sub-flow pin.
- **major**: a contract change: a workflow input, output or outcome, or a step id (or the
  activity type behind one), removed or changed.

`FlowBumpRules` computes the bump a change needs; a test fails when the version does not rise by
at least that much. Published files never change. To
change a flow, copy its newest file to the next version and edit the copy. A rollback is a new
version that names `tamma:rollbackOf` and has exactly that version's content (a patch bump).

The cell seeds every version it has, oldest first. Each run stays on the version it started on
(the newest this cell's engine can run). Its sub-flows are resolved when it
starts, to the newest version in each pinned range, and recorded on the run. Directives, events and
`/workflows/active` carry `flow_id` and `flow_version`.

## Engine versions

`BrainEngine.ApiVersion` (now 4) rises when the activities, their inputs, the catalog spec fields, the
bridge protocol or the event shapes change. `BrainEngine.Introduced` and `SpecFieldsIntroduced` record
which engine added each activity, input or spec field; the
catalog's `engines` table lists them, with the bridge protocols each engine speaks. A test fails
when a file's `requires.engine` is lower than what it uses.

A cell does not seed a version that needs a newer engine. When a cell is rolled back to an older
image, runs pinned to versions it cannot run are left suspended: the bridge answers
`409 needs_newer_cell` with `required_engine`. The parked-run sweep and retention skip them. A
newer cell picks them up where they stopped.

`GET /internal/brain/v1/manifest` on a running cell lists the cell version, engine version, protocol
versions and every flow version it has, with its hash. It is generated on request.

## Reading earlier steps (`reads_stages`, engine 3)

A `work` or `review_vote` stage in a catalog spec can list the stages whose output it needs:

```json
{ "stage_id": "apply", "title": "Apply", "role": "devops", "kind": "work", "reads_stages": ["inspect", "plan"] }
```

- At most 8 stage ids, each once. Not the stage itself, and not a gate.
- A later stage is allowed only when the flow can loop back from it within `max_revise_rounds`, such as
  a rework stage that reads the review.
- The step sent to the client names the listed stages. The outputs stay on the client's computer; the
  client adds them to the step, and stops a step that changes something when an output is missing.
- A stage without a result is left out only where that is expected: a later stage before the run has
  looped back from it, and any stage an undo reads.

## Undoing after a failure (`on_fail`, engine 4)

```json
{ "stage_id": "apply",  "title": "Apply",  "role": "devops", "kind": "work", "on_fail": { "goto": "undo" } },
{ "stage_id": "undo",   "title": "Undo",   "role": "devops", "kind": "work", "only_on_fail": true, "reads_stages": ["apply"] }
```

- When a stage has used its retries, the run goes to `on_fail.goto`: a later stage marked `only_on_fail`.
- `only_on_fail` stages that follow each other run in order, then the run ends. Put a failure report
  there too. A run without a failure skips them.
- The run then ends as `escalate` with the reason `failed_and_undone`, never as `complete`. If an undo
  stage fails or its approval is refused, the run stops with `undo_failed` and names both stages.
- A refused action, or a "no" to a stage's own approval, ends the run without undo: that stage changed
  nothing. After an earlier change, use a gate stage with its own `on_fail`; it covers a "no" and an
  expired wait.
- The step budget does not cut an undo short. When it runs out after a stage with `on_fail`, the run
  cannot finish, so it goes to that undo.
- An undo stage with an `action_key` counts only when the client reports the action as done.

## Callers

- **Sub-workflows**: a flow lists the flows it starts in `requires.flows`, by id with a version
  range. The manifest lists, for every version, what it `calls` and which versions it is
  `called_by`.
- **Desktop shared flows** (repo discovery, worktrees, delivery) run on the Desktop. Brain flows
  do not call them by id yet. A step asks the Desktop for an exact call (`git_action`,
  `hygiene_action`, `project_probe`, `tracker_action`), and the Desktop maps that to its own code.

## Checking changes

```
dotnet test apps/tamma-elsa/tests/Tamma.Activities.Tests --filter "FullyQualifiedName~Tamma.Activities.Tests.BrainCell.BrainFlows"
```

The tests run `BrainFlowValidator` on every file, and check the version bumps and that the catalog is
current. They use the small made-up flows next to them (`BrainCell/BrainFlows/Samples`), and the folder in
`TAMMA_FLOW_DEFINITIONS` (else `flows/brain/definitions/`, which git ignores) when there is one: the
flows repository's CI runs them on its flows that way. They fail when the variable names a folder that
is missing or empty. The bridge and store tests use made-up flows only. Needs
the .NET 8 SDK only: no Docker and no database.

After an activity changes, run it once with `TAMMA_UPDATE_BRAIN_FLOWS=1` to regenerate the catalog, and
commit it.
