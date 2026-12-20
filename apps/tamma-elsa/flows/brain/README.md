# Brain flows

The workflows a Brain cell runs over the bridge (`/internal/brain/v1/*`), as Elsa 3 definition
files. Code keeps only the activities, the policies they call, and the safety bounds.

The definitions' home is the internal flows repository. Its CI checks them with the tests here and
deploys them to a signed store that cells read at run time (see [The flow store](#the-flow-store)).
The copies in `definitions/` are embedded in the cell image. They are what a cell runs until it is
switched to the store, and they go away after that. The C# classes in
`src/Tamma.ElsaServer/Workflows/` are thin handles that load them.

```
flows/brain/
  definitions/<flow-id>/<major.minor.patch>.json   one file per published version (immutable)
  schema/brain-flow.schema.json                    JSON Schema for a definition file
  catalog/activity-catalog.json                    generated: activities and engine versions
  published.lock.json                              sha256 of every published version
```

## A definition file

An Elsa 3 workflow definition, in the shape Elsa Studio exports (the root is a `Elsa.Flowchart`).
Tamma adds:

| Field | Meaning |
|---|---|
| `requires.engine` | `">=N"`: the lowest cell engine API version that can run this version (`">=N.0"` means the same). |
| `requires.flows` | Sub-workflows this flow starts, each pinned to a range: `{"desktop-subtask": "^1.0.0"}`. With flows from the store, a sub-workflow not listed here is not started. |
| `customProperties["tamma:flowVersion"]` | This version, `major.minor.patch`. Must match the file name. |
| `customProperties["tamma:pools"]` | `["desktop"]` or `["desktop", "saas"]`: which cells load it. |
| `customProperties["tamma:rollbackOf"]` | Set on a rollback: the earlier version it republishes. |
| `version` | Elsa's integer version: the file's place in the flow's history (1, 2, 3 …). |

Policy values (step budgets, retry budgets, review rounds, fan-out labels, wait timeouts) are
inputs on each flow's `Init` step. Each must be a literal within the `safety_bounds` listed in the
catalog: a flow can tighten a bound but never loosen it. A definition that tries is refused, and the
policies clamp the values as well.

## The flow store

`TAMMA_BRAIN_FLOWS_SOURCE=store` makes a cell read its flows from the store instead of its image.

| Variable | `BrainFlows:` key | Meaning |
|---|---|---|
| `TAMMA_BRAIN_FLOWS_SOURCE` | `Source` | `embedded` (default) or `store` |
| `TAMMA_BRAIN_FLOWS_S3_ENDPOINT` | `S3Endpoint` | S3 API address of the store |
| `TAMMA_BRAIN_FLOWS_S3_ACCESS_KEY_ID` | `S3AccessKeyId` | read-only credential for the bucket |
| `TAMMA_BRAIN_FLOWS_S3_SECRET_ACCESS_KEY` | `S3SecretAccessKey` | its secret |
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
same id, version and content as a seeded one is that same row. In store mode a run starts only on
what the store holds: a Studio edit or an embedded file never stands in.

**When a check fails**, the cell keeps the last good flows and logs `Brain flow store check failed`
with a reason. `GET /internal/brain/v1/manifest` shows it as `flow_store.last_failure`, next to the
index number in use (`seq`) and `checked_at`:

| Reason | Meaning |
|---|---|
| `store_unreachable`, `store_access_denied`, `store_empty` | no answer, the credential was refused, or no index there |
| `bad_signature`, `index_malformed`, `wrong_store` | not signed by a trusted key, not an index, or for another target or channel |
| `index_went_back`, `index_changed_without_new_number` | an older index, or other content under the same number |
| `wrong_hash`, `definition_missing` | a definition is not what the index says, or is not there |
| `cell_error` | the cell's own database or runtime failed |
| `store_not_configured` | the endpoint or credential is not set: the cell runs on its last good flows, or on the embedded ones when it has none |

One version that fails the validator or needs a newer engine does not fail the check: it is skipped
with a log line (`Brain flow <id>@<version> … skipped`) naming the rule, and the version before it is
used. Logs hold ids, versions, hashes and reasons, never a definition or a credential.

A cell with no valid version of a flow still starts. It answers a start of that flow with
`503 flow_unavailable` and a `reason`: one of the above, or `not_in_store`, `no_valid_version`,
`store_not_checked_yet` or `not_seeded`. If every version needs a newer engine, the answer is
`409 needs_newer_cell`.

## Versions

- **patch**: a fix (values, wiring, names, text).
- **minor**: a compatible addition: a new input, output, outcome or step, a higher `requires.engine`,
  other pools, or a new or changed sub-flow pin.
- **major**: a contract change: a workflow input, output or outcome, or a step id (or the
  activity type behind one), removed or changed.

`FlowBumpRules` computes the bump a change needs; a test fails when the version does not rise by
at least that much. Published files never change: `published.lock.json` holds their hashes. To
change a flow, copy its newest file to the next version and edit the copy. A rollback is a new
version that names `tamma:rollbackOf` and has exactly that version's content (a patch bump).

The cell seeds every version it has, oldest first. Each run stays on the version it started on
(the published one, or the newest this cell's engine can run). Its sub-flows are resolved when it
starts, to the newest version in each pinned range, and recorded on the run. Directives, events and
`/workflows/active` carry `flow_id` and `flow_version`.

## Engine versions

`BrainEngine.ApiVersion` (now 1) rises when the activities, their inputs, the bridge protocol or the
event shapes change. `BrainEngine.Introduced` records which engine added each activity or input; the
catalog's `engines` table lists them, with the bridge protocols each engine speaks. A test fails
when a file's `requires.engine` is lower than what it uses.

A cell does not seed a version that needs a newer engine. When a cell is rolled back to an older
image, runs pinned to versions it cannot run are left suspended: the bridge answers
`409 needs_newer_cell` with `required_engine`. The parked-run sweep and retention skip them. A
newer cell picks them up where they stopped.

`GET /internal/brain/v1/manifest` on a running cell lists the cell version, engine version, protocol
versions and every flow version it has, with its hash. It is generated on request.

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

The tests run on the small sample flows next to them (`BrainCell/BrainFlows/Samples`), and on
`definitions/` when it holds any: the flows repository's CI puts its flows there in a temporary clone.
They run `BrainFlowValidator` on every file and check the version bumps, the lock, and that the
catalog is current. They also run the bridge tests for versions, the equivalence test against the old
C# builders (both need `definitions/`), and the store reader against a fake store. Needs the .NET 8
SDK only: no Docker and no database.

After adding a version, run it once with `TAMMA_UPDATE_BRAIN_FLOWS=1` to add the version to the lock.
The same switch regenerates the catalog after an activity changes. Commit those files.
