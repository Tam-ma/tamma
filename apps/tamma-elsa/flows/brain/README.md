# Brain flows

The workflows a Brain cell runs over the bridge (`/internal/brain/v1/*`), as Elsa 3 definition
files. These files are the source of truth. The C# classes in `src/Tamma.ElsaServer/Workflows/`
are thin handles that load them. Code keeps only the activities, the policies they call, and
the safety bounds.

```
flows/brain/
  definitions/<flow-id>/<major.minor.patch>.json   one file per published version (immutable)
  schema/brain-flow.schema.json                    JSON Schema for a definition file
  catalog/activity-catalog.json                    generated: activities, engines, flow references
  release-manifest.json                            generated: what this cell release ships
  published.lock.json                              sha256 of every published version
```

## A definition file

An Elsa 3 workflow definition, in the shape Elsa Studio exports (the root is a `Elsa.Flowchart`).
Tamma adds:

| Field | Meaning |
|---|---|
| `requires.engine` | `">=N"`: the lowest cell engine API version that can run this version. |
| `requires.flows` | Sub-workflows this flow starts, each pinned to a range: `{"desktop-subtask": "^1.0.0"}`. |
| `customProperties["tamma:flowVersion"]` | This version, `major.minor.patch`. Must match the file name. |
| `customProperties["tamma:pools"]` | `["desktop"]` or `["desktop", "saas"]`: which cells load it. |
| `customProperties["tamma:rollbackOf"]` | Set on a rollback: the earlier version it republishes. |
| `version` | Elsa's integer version: the file's place in the flow's history (1, 2, 3 …). |

Policy values (step budgets, retry budgets, review rounds, fan-out labels, wait timeouts) are
inputs on each flow's `Init` step. The cell clamps each one into the `safety_bounds` listed in the
catalog, so a flow can tighten a bound but never loosen it.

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

The cell seeds every version it ships, oldest first. Each run stays on the version it started on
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

`release-manifest.json` (and `GET /internal/brain/v1/manifest` on a running cell, with its real
cell version) lists the cell version, engine version, protocol versions and every flow version
shipped, with its hash.

## Callers

- **Sub-workflows**: a flow lists the flows it starts in `requires.flows`, by id with a version
  range. The catalog's `flows` section lists, for every version, what it calls and which versions
  call it.
- **Desktop shared flows** (repo discovery, worktrees, delivery) run on the Desktop. Brain flows
  do not call them by id yet. A step asks the Desktop for an exact call (`git_action`,
  `hygiene_action`, `project_probe`, `tracker_action`), and the Desktop maps that to its own code.

## Checking changes

```
dotnet test apps/tamma-elsa/tests/Tamma.Activities.Tests --filter "FullyQualifiedName~Tamma.Activities.Tests.BrainCell.BrainFlows"
```

This command validates every file against the schema, loads it in Elsa, and checks the version
bumps, the lock, the engine requirements, and that the catalog and manifest are current. It then
runs the bridge tests for versions, and the equivalence test against the old C# builders. Needs
the .NET 8 SDK only: no Docker and no database.

After adding a version, run it once with `TAMMA_UPDATE_BRAIN_FLOWS=1` to add the version to the lock
and regenerate the catalog and manifest, then commit those files.
