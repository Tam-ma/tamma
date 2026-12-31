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

How detailed a flow must be, how to split it and how to show it: [How to build and document a flow](../../../../docs/guides/flows.md).

## A definition file

`<flow-id>/<major.minor.patch>.json`: an Elsa 3 workflow definition, in the shape Elsa Studio exports (the root is a `Elsa.Flowchart`).
Tamma adds:

| Field | Meaning |
|---|---|
| `requires.engine` | `">=N"`: the lowest cell engine API version that can run this version (`">=N.0"` means the same). |
| `requires.flows` | Sub-workflows this flow starts, each pinned to a range: `{"desktop-subtask": "^1.0.0"}`. A sub-workflow not listed here is not started. |
| `customProperties["tamma:flowVersion"]` | This version, `major.minor.patch`. Must match the file name. |
| `customProperties["tamma:pools"]` | `["desktop"]`, `["saas"]` or both: which cells may run it (see [Who may start a flow](#who-may-start-a-flow)). |
| `customProperties["tamma:subflow"]` | Set when only other flows start this one, with `sub_flow`: its inputs and outputs. |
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
| `TAMMA_BRAIN_FLOWS_RELAY_URL` | `RelayUrl` | needed: the gateway's read-only relay of the store |
| `TAMMA_BRAIN_FLOWS_RELAY_KEY_ID` | `RelayKeyId` | needed: the id of the key that signs requests |
| `TAMMA_BRAIN_FLOWS_RELAY_KEY` | `RelayKey` | needed: that key, 32 bytes in base64url |
| `TAMMA_BRAIN_FLOWS_CHANNEL` | `Channel` | the store's folder: `production` (default) or `staging` |
| `TAMMA_BRAIN_FLOWS_REFRESH_MINUTES` | `RefreshMinutes` | minutes between checks, 1–1440, default 5 |

`Tamma.Api` reads the prompts of the same store with the same variables. It keeps its last good set in the
control-plane tables `kept_prompt_sets`, `kept_system_prompts` and `kept_prompts`. It has no prompts of its own.
Its relay key is not a cell's: `.github/workflows/flow-relay-api-key.yml` makes it.

The cell holds no storage credential. It asks the gateway's relay for one object at a time and signs each
request (HMAC-SHA256 over the path, the time and the key id); the relay refuses anything unsigned.

At startup and on each refresh the cell reads the index and verifies its signature with a key built
into the cell (current or next). It refuses an index number lower than the highest it has trusted,
checks the hash of each new definition, and runs `BrainFlowValidator` on it. Then it seeds the new
versions. The last good index and definitions are kept in the cell's own Postgres (Elsa's key-value
table), so a restart needs no network, and starting a run never waits for it.

**Testing against a store of your own.** Build the image with
`--build-arg BRAIN_FLOWS_TEST_STORE_KEY=<Ed25519 public key, base64url>` and sign the index with key id
`test-store`. That image trusts this key and no other, and its relay may be plain http. It is a build
argument, not a setting, so a published image can't be switched to it.

### Who may start a flow

The cell has no list of flows. A flow in the index can be started where its newest valid version allows it:

- `tamma:pools` names the pools. A new version can open a pool or close it; an older version does not keep a pool open.
  A run in progress keeps its version, and so its pools.
- A version without `tamma:pools`, or with a name that is no pool, is not valid and runs nowhere.
- A child flow (`sub_flow`) needs this pool too, in the version that is pinned. Otherwise its caller can't start.
- A version for `["desktop"]` only needs a `run_context` and protocol v2 or later.
- For another pool, or an id that is not in the index, the answer is `422 CELL.UNSUPPORTED_IN_POOL` on a Desktop
  cell and `404 unknown_workflow` on a SaaS cell.
- A version with `tamma:subflow` is only for other flows: a client can't start it (the same answers), and the flow list leaves it out.
  This also holds when the cell skips that version for its engine (`left_out`) and other flows go on with the version before.
- Until the cell has loaded its flows it can't tell, so a start answers `503 flow_unavailable`.

The seven coded flows (`RootWorkflows`) and `desktop-subtask`, which only a fan-out starts, keep their lists in code. A file
under one of these ids can't change who may start it.

A flow whose index entry says `"enabled": false` can't be started (`409 WORKFLOW.NOT_AVAILABLE`); runs already going
carry on. Without the flag it is on. The same goes for a flow that would start one that is off, at any depth: the cell's
log names the one that is off. A flow that is only offered at the end (`next_flow`) does not count.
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
a `reason` of `no_valid_version`, or `not_in_store` for a coded flow the index does not have. When it is a flow the
started one runs, the code is `503 subflow_unavailable`, from engine 21 with the same `reason`. If every version needs a newer engine, the answer is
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
starts, to the newest version in each pinned range, and recorded on the run. A flow with `sub_flow`
stages takes the exact versions the index pins for it instead. Directives, events and
`/workflows/active` carry `flow_id` and `flow_version`.

## Engine versions

`BrainEngine.ApiVersion` (now 29) rises when the activities, their inputs, the catalog spec fields, the
bridge protocol or the event shapes change. `BrainEngine.Introduced` and `SpecFieldsIntroduced` record
which engine added each activity, input or spec field; the
catalog's `engines` table lists them, with the bridge protocols each engine speaks. A test fails
when a file's `requires.engine` is lower than what it uses.

**A version declares at least the engine of every flow it starts or offers.** The cell picks the rules of a run by the engine its
own version declares, so a caller below one of its flows would lose that flow's newer results without a word. The cell checks this
when it loads the store:

- **A pinned version** (`sub_flow`, `next_flow`) above the caller: the caller is skipped (`sub_flow_needs_higher_engine`), and so is
  every version whose `sub_flow` starts it.
- **A version taken by a range**, which is any other flow in `requires.flows`, also a `flow:<id>` of `refusalRoutes`. A run takes
  the newest one for the cell's pool, whatever the index pins. When it is above a caller it is left out
  (`needs_engine_above_caller`), and runs go on with the version before. Every version of the caller counts, so publish a version
  that needs a higher engine outside the range: as a new major version.

Runs that have started go on. `left_out` in the manifest and in the health answer lists each version that is skipped for a flow it
names or one that names it, with the reason; for these two it names both versions and engines.

**A version that says it needs engine 17 or later may not have a field the engine does not know**, in the spec, a stage or an
object inside a stage. The refusal names the stage and the field, such as `stage 'inspect': there is no field 'readonly'`, so a
misspelled field is never left out in silence. In an older version an unknown field of the spec, a stage or `on_fail` is still ignored.

**Such a version also runs only the spec that was checked.** A catalog flow has exactly one `InitCatalogFlow` activity. Its
`specJson` is a literal, or left out when the spec is in `customProperties["tamma:catalogSpec"]`; a variable is refused.

A cell does not seed a version that needs a newer engine. When a cell is rolled back to an older
image, runs pinned to versions it cannot run are left suspended: the bridge answers
`409 needs_newer_cell` with `required_engine`. The parked-run sweep and retention skip them. A
newer cell picks them up where they stopped.

`GET /internal/brain/v1/manifest` on a running cell lists the cell version, engine version, protocol
versions and every flow version it has, with its hash. It is generated on request.

## Where a disputed refusal goes (`refusalRoutes`, engine 22)

`DesktopCodingInitActivity` has an input `refusalRoutes`: a literal text with one JSON object, from an outcome to the place the
work goes on. Without it, or for a client without `refusal_dispute`, a refusal cannot be disputed.

| Outcome | Target besides `person` |
|---|---|
| `refusal_wrong` | `continue` |
| `refusal_agreed` | `same_stage` |
| `real_bug` | `flow:desktop-debug` |
| `tests_change` | `stage:red_review` |
| `design_change` | `stage:design` |
| `requirement_unclear` | `flow:requirement-question` |
| `tool_missing` | `flow:tool-availability` |
| `unsettled` | none |

- An outcome that is left out goes to the person. The code decides which outcomes the measurements allow; a route cannot add one.
- A version with an unknown outcome or target, an empty object, or a variable or expression instead of a literal is refused
  (`invalid_refusal_routes`).
- `requirement-question` and `tool-availability` must also be in `requires.flows`, or the version is refused with the same code. So publish and
  switch them on before a `desktop-coding` version that routes to them. `desktop-debug` is not a child, so it is not listed.
- From engine 23, `tool-availability` can end with `install_requested`: the person chose to install the tool. The work goes back to the
  same stage and its agent installs the tool, under the run's action levels. Tamma never installs one on its own. It counts only when the
  person's choice itself ends the flow, and only in a `desktop-coding` version that declares engine 23. In an older one the refusal stands.
- From engine 23, a tool that `tool-availability` called `available` or `alternative` without a person's answer, and that is missing again in the
  same coding run, goes to the person. The flow is not started for it again.

The rules of a dispute are in [the bridge document](../../../../docs/architecture/brain-cell-bridge.md#a-refusal-can-be-disputed-engine-22).

## Reading earlier steps (`reads_stages`, engine 3)

A `work` or `review_vote` stage in a catalog spec can list the stages whose output it needs:

```json
{ "stage_id": "apply", "title": "Apply", "role": "devops", "kind": "work", "reads_stages": ["inspect", "plan"] }
```

- A `stage_id` has 1 to 64 characters: ASCII letters, digits, `.`, `_`, `-` and `:`.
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
  A version that needs engine 14 uses `call` instead.

## Routing (`routes`, engine 5)

Without routes a run goes straight down the list. With them, each stage says where the run goes next:

```json
{
  "loops": { "redo": { "max": 2 } },
  "outcomes": { "declined": "escalate" },
  "stages": [
    { "stage_id": "draft", "title": "Draft", "role": "architect", "kind": "work", "result": ["ready", "unclear"],
      "routes": { "ready": "next", "unclear": { "goto": "draft", "loop": "redo", "else": "ask" }, "failed": "ask" } },
    { "stage_id": "confirm", "title": "Confirm", "role": "product_owner", "kind": "gate",
      "choices": { "yes": "Go ahead", "edit": "Change the draft", "stop": "Stop" },
      "routes": { "yes": "next", "edit": { "goto": "draft", "loop": "redo" }, "stop": { "end": "declined" } } },
    { "stage_id": "tidy", "title": "Tidy up", "role": "developer", "kind": "work", "finally": true }
  ]
}
```

| Field | Meaning |
|---|---|
| `result` (stage) | The values the step can report in its receipt's `result`, up to 16. A missing or undeclared one is a failed attempt (`result_not_declared`). A malformed one is refused with `400 invalid_result`. |
| `choices` (gate) | What the person can pick instead of approve and decline: up to 6 ids, each with a label of up to 40 characters. Not on an `only_on_fail` gate. |
| `routes` (stage) | A route for every result and choice, and for any reserved key below. |
| `loops` (flow) | Up to 8 named counters, `max` 1 to 10. Routes that name the same loop share it. Without `max`, see engine 8. |
| `outcomes` (flow) | Up to 16 ways to end, each `complete` or `escalate`. `completed` always exists. An outcome shows as the `reason_code` of `run.finished`. |
| `finally` (stage) | Runs before the run ends, after any undo. At most 2, in list order. |

Ids match `^[a-z][a-z0-9_-]{0,31}$`.

| Route | Meaning |
|---|---|
| `"next"` | The next stage in the list that is not `only_on_fail` or `finally`. After the last one the run is `completed`. |
| `{"goto": S, "loop": L, "else": R, "reset": [L]}` | Go to stage S. Going back, or to the same stage, needs a `loop`. At the loop's cap the run takes `else` (at most 3 in a chain). Without one the stage fails for good with `loop_cap_reached`. |
| `{"end": O}`, `"complete"` | End with outcome O; `"complete"` is `{"end": "completed"}`. |
| `"escalate"`, `"halt"` | End the run, without a pause. For `halt` the client gets the code `policy_violation`, or `cancelled` when a person picked it (see below). |
| `"ask"`, `{"ask": {"choices": {C: R}, "reason": X}}` | Pause for a person. Plain `ask` offers `retry` and `abort` (`aborted_by_person`). |
| `"retry"`, `{"retry": {"attempts": 1}}` | Only as a person's choice. Runs the stage again with all its retries; with `attempts: 1`, one more failure uses them up. |

| Reserved key | Fires when | Without a route |
|---|---|---|
| `pass` | the step succeeded, or a plain gate was approved; not with `result` or `choices` | `next` |
| `revise` | the step needs revision, or its proof is false | a retry if one is left, then `failed` |
| `failed` | the retries are used up | `escalate` |
| `blocked` | the client is blocked | `ask` |
| `denied` | the action was refused, or an approval declined | end without undo; on a gate, `failed` when it has a route |
| `needs_approval` | the action still needs approval | ask: approve runs the stage again, deny is `denied` |
| `timed_out` | the wait of a gate, or of a stage's own approval, ran out | on a gate `failed`; else `halt` |

`depth_limit` is for stages that run another flow, and `hash_changed` for stages that match a hash (both
below). An end can also name a `next_flow` (engine 10). A `goto` or an `end` that a person picks can say
`accepts_open_findings` (engine 23, below). A commit stage can also have a route for `nothing_to_do` (engine 24, below).

What the checker also refuses:

- A stage no route leads to, or one that can never end the run.
- `reset` or `retry` on a route no person picked.
- `only_on_fail` as a target of anything but `failed`, `denied` or `timed_out`. Inside an undo, routes are
  `next`, `escalate` or `halt`; a failure there always ends as `undo_failed`.
- A stage that changes something (it has a tool other than `read`, `grep` and `glob`) and reads a stage
  the run can skip on the way. That includes undo and `finally` stages, and a stage whose own approval can
  be declined or run out, since it then never ran. A stage that only reads may do that.
- `failed`, `blocked` and the like completing the run, unless a person picked it. An action that still
  needs approval cannot go to `next` either.
- `on_revise_stage` and `max_revise_rounds`. `on_fail` still works in place of `routes.failed`, but not
  both in one version. It goes to the undo at once, so it needs `max_retries: 0`. Leaving the field out
  means 2 retries.

At run time:

- A pause waits as long as an approval does (`timeout_seconds`, else an hour; engine 8 adds `none`) and survives a restart.
  Without a route, `needs_approval` and `blocked` wait until the person answers, unless the stage sets `timeout_seconds`;
  until then nothing is undone. A pause whose deadline passes ends the run with `wait_expired`, after the undo the stage's `failed` route has.
  An answer that comes late or twice gets the run's ending.
- **Who stopped the run.** A person's own choice, in an `ask` or among a gate's `choices`, whose route is `halt` ends the
  run with the halt code `cancelled`: the person stopped it. Any other `halt` is the flow's and stays
  `policy_violation`, also when the person's choice was a `loop` that ran out and its `else` is `halt`. A plain
  "no" to an approval is a declined approval, not a stop. Either way a flow above sees `halted`.
  When its own `halted` route is `halt`, it ends as `cancelled` too if a person stopped or cancelled the child. With a
  child per target, that holds only when every child that did not complete was stopped by a person. The cell reads this from its own record.
- Only a person can answer: `answered_by` must be `user`, and leaving it out is refused with
  `400 approval_requires_user`. The one exception, which may be `auto`, is, from engine 15, a marked
  option of an ask with `"answers": "orchestrator"` (below). From engine 20 a deadline changes nothing here: an
  automatic `decline` is refused too, and when the deadline passes the wait takes its own expiry path.
- Once a receipt says `action_outcome: done`, the engine does not run the stage again by itself. A result
  that was not declared, a missing proof or a needed revision then fails the stage at once. A `loop` or a
  person's `retry` still can.
- `max_steps` caps the whole run. Pauses and gates cost nothing. An undo and `finally` still run.
- Whatever a `finally` stage reports, the ending and its reason stay. It is skipped only when the run
  is cancelled or the client never comes back.

## Running another flow (`sub_flow`, engine 6)

A stage can run another catalog flow as a child and route on how it ended:

```json
{ "stage_id": "check", "title": "Check", "role": "developer", "kind": "work",
  "sub_flow": { "workflow_id": "sample-check", "version": "^1.0.0", "inputs": { "target": "docs" }, "reads_stages": ["draft"] },
  "routes": { "found": "next", "completed": "next", "escalated": "escalate", "halted": "halt" } }
```

| Field | Meaning |
|---|---|
| `workflow_id`, `version` | The child, at `x.y.z`, `^x.y.z` or `~x.y.z`. `requires.flows` lists it with the same text. |
| `inputs` | Up to 16 fixed texts of one line, at most 500 characters. `{` and `}` are refused: no run-time data goes through the cell. |
| `reads_stages` | Earlier stages whose outputs the client hands to the child. The rules for `reads_stages` above apply. |

The stage has no step of its own, so fields such as `skill`, `allowed_tools`, `result`, `proof_kind` and
`action_key` are refused on it. A later stage can name it in `reads_stages`. It cannot be an
`only_on_fail` or `finally` stage yet.

**The child** says what it takes and gives in `customProperties["tamma:subflow"]`, and starts with a step
of its own (not a gate, an approval or another `sub_flow`). No flow may start with a `sub_flow`, also not after
stages that `when` can skip: a run's first answer has no room for a child.

```json
{ "inputs":  [{ "name": "target", "meaning": "What to look at", "required": true }],
  "outputs": [{ "name": "status", "meaning": "How it went", "codes": ["found", "missing"] }] }
```

**Versions.** The cell runs one exact version. For a range that is the version the store index pins under
the caller's `calls` (`{"sample-check": "1.2.0"}`); in a folder of definitions it is
`../subflows/lock.json`. Without a pin, or when the cell does not have the pinned version, the caller is
refused at load. The cell never picks the newest one instead. A caller is refused as well for a cycle,
more than 3 levels, a wrong input, or a route missing for an outcome of the child.

**Results.** In a flow with routes the result is the child's declared outcome (or `completed`),
`escalated` or `halted`, and each needs a route. Without routes a completed child passes the stage, and
anything else fails it for good.

| The child ended | Result |
|---|---|
| with a declared outcome, `complete` or `escalate` | that outcome |
| complete | `completed` |
| escalated, not delivered, failed and undone, undo failed, or complete but the client could not use it | `escalated` |
| halted, cancelled, expired or broken | `halted` |

"Could not use it" takes away only a good result. If the route of the child's own outcome, or of `completed` for a child that names none, is an
`ask`, the run still takes it. So does a person's choice that ended the child, when the outcome is `stopped_by_person` or its route stops the run.
What counts is where the route leads now: a `loop` without a round left counts as its `else`, or as the `failed` route. For any other result, when a
person had answered in the child, an ask on `escalated` is the person's alone. A stage with `for_each` does the same with `completed`, when every
part completed, and its stop holds when a person's choice ended every part. A completed part that does not fit with the others (`merge_conflict`)
is the person's question too when they had answered in it. In all of this the stage's result for a later `when` is `escalated`, also after the answer.

The result comes from the cell's own record. The client's claim only has to agree on whether the child
completed (else `409 child_outcome_mismatch`). One ending is not routed at all: a refused delivery, see
engine 9 below. A child is never started again by itself, since it may
already have changed something; a `loop` or a person's `retry` starts a new one. **When the child, or a flow below it, has
a stage whose `for_each`, `call` or `after` changes something, no `loop` may lead back to the stage without a person's
choice.** A flow the checker does not have counts as one that changes something.
`escalated`, `halted`, `failed` and `depth_limit` may go to an `only_on_fail` stage, and none of them may
complete the run by itself.

`depth_limit` fires if a run at level 3 would still start a child; without a route it halts. The checker
refuses such flows, so this is a second guard.

**On the wire** the stage answers `spawn_sub_workflows` with one child, which the client drives like a
fan-out child and then reports in `children`. New fields: `inputs` and `reads_stages` on the child, and
`child_states` (`running` or `waiting_for_person`) on the answer and on `/workflows/active`. The answer has
it only for a `sub_flow` stage; `/workflows/active` has it for every stage that waits for children.
`child_run_id` is the child's `elsa_instance_id`. The child has its own `max_steps`; the parent counts the
stage as one step. Cancelling or expiring a run ends every level below it, and a child belongs to its
parent's tenant, seat and pool.

**After a crash** nothing is lost or started twice. If the cell fails while it starts the child, it
answers `500 fan_out_failed`: send the start again, or find the run in `/workflows/active` and call
`respond` with `resume_state`. That also answers the waiting stage again: `children` holds the child only
while it is at a step. A child that ended while the client was away is still in `child_instance_ids`, and
a cancel of it answers how it ended without changing it.

## Repeating a step per target (`for_each`, engine 7)

A `work` stage can repeat its step once for each target an earlier stage listed:

```json
{ "stage_id": "find", "title": "Find", "role": "developer", "kind": "work" },
{ "stage_id": "tidy", "title": "Tidy", "role": "developer", "kind": "work", "allowed_tools": ["read", "bash"],
  "for_each": { "from_stage": "find", "max": 10 }, "on_fail": { "goto": "undo" }, "max_retries": 0 },
{ "stage_id": "undo", "title": "Undo", "role": "developer", "kind": "work", "allowed_tools": ["bash"],
  "for_each": { "from_stage": "tidy" }, "only_on_fail": true }
```

| Field | Meaning |
|---|---|
| `from_stage` | The earlier stage whose output lists the targets. |
| `max` | The most targets, 1 to 32. Default 32. |
| `mode`, `on_error` | `sequential` and `stop`, which are the defaults. Only a stage with `sub_flow` has others (engine 11). |

The client must declare the capability `for_each` when it starts such a flow, or a flow with such a child
flow at any level. Without it the start is refused with `422 client_update_required` and no run is made:
an older client would ignore the field and run the step once.

For the cell it stays one step: the step carries the same `for_each` object, with the defaults filled in. The client reads the
list from its own output of `from_stage`, repeats the step, stops at the first target that fails, and
sends one receipt with `items`:

```json
"items": [ { "id": "target-0", "status": "succeeded" },
           { "id": "target-1", "status": "failed", "reason_code": "unreachable" },
           { "id": "target-2", "status": "skipped", "reason_code": "skipped_after_failure" } ]
```

- `id` is `target-0`, `target-1` and so on, without a gap. Target names never leave the computer.
- `status` is `succeeded`, `failed`, `skipped` or `unknown`. A target that was cancelled or interrupted is `unknown`.
- `reason_code` is left out on `succeeded` and required otherwise: `failed`, `skipped_after_failure`,
  `approval_denied`, `plan_changed`, `missing_stage_output`, `truncated_stage_output`, `cancelled`,
  `interrupted`, `timed_out`, `unreachable`, `governance_denied`, `unknown_state` or `too_many_items`.
- A wrong list is refused with `400 invalid_items`, and `items` on any other stage with
  `400 unexpected_items`. An item with any other field, or a field or `items` written twice, is
  `400 invalid_body`. The run stays where it was.

**The items decide**, whatever `status` the receipt has. The stage passes only when every target succeeded.

| Items | Reason |
|---|---|
| one or more `unknown` | `targets_unknown` |
| otherwise one or more `failed` or `skipped` | `targets_failed` |
| left out | `items_missing` |
| an empty list, `[]` | `no_targets` |
| another number of targets than before for the same list | `plan_changed` |

- **Nothing is changed twice by itself.** Once a target succeeded or is unknown, or when `items` is left
  out, there is no retry: the stage goes to `failed` or `on_fail`. A person's `retry` still runs it again,
  and does not bring the automatic retries back.
  Items with the reason `cancelled`, `interrupted`, `timed_out`, `unreachable` or `unknown_state` count as
  unknown, whatever their status. When every target failed or was skipped, retries work as usual.
- **An empty list is not a success.** Where finding nothing is fine, let the listing stage say so with a
  `result` and route around this stage.
- **A refusal halfway** (`denied` or `needs_approval` after a target was changed) is a failure, so its undo runs.
- **One list, one count.** Target numbers always follow the original list, also when `from_stage` names
  another `for_each` stage. Every stage over that list must report the same number of targets, until the
  listing stage runs again. The first count comes from the client, and the cell cannot check it.
- An `only_on_fail` stage may have `for_each`. `from_stage` then names the `for_each` stage it undoes, or the
  stage that listed the targets. It reports the whole list. The undo succeeds only when every target that was
  changed, or is unknown, is `succeeded`; one that is known to be unchanged may be `skipped`.
- An undo is not sent at all when no target was changed. The run goes on as if it had succeeded.
- When the listing stage ran again after a target was changed, the old numbers no longer fit the list, so the
  undo runs but the run ends as `undo_failed`, for a person to look at.

The checker also refuses a `from_stage` that is a gate, that is not earlier, or that the run can skip on the
way; a child flow as `from_stage` when it declares no output besides its codes; `for_each` on any other kind
of stage or on a `finally` stage; `on_revise_stage` going back over a `for_each` stage that
changes something; and every other way back over such a stage without a person: its own route, a later
stage's, a loop's `else`, or a caller that starts the same child flow again. Only a person's own choice may go back.

## Values, conditions, locks and open waits (engine 8)

Everything here is a closed id, a count, a bool or a SHA-256. Text stays on the client's computer.

```json
{
  "inputs": { "size": { "values": ["small", "large"], "from_labels": { "Size: large": "large", "*": "small" } } },
  "hashes": ["draft"],
  "loops": { "edits": {} },
  "stages": [
    { "stage_id": "draft", "title": "Draft", "role": "architect", "kind": "work", "hash": { "lock": "draft" } },
    { "stage_id": "check", "title": "Check", "role": "reviewer", "kind": "work",
      "when": [{ "input": "size", "in": ["large"] }], "result": ["good", "poor"],
      "output": { "report": { "verdict": { "enum": ["good", "poor"] }, "met": { "count": true }, "total": { "count": true } },
                  "result_from": "verdict",
                  "rules": [{ "if": { "ne": ["met", "total"] }, "result": "poor" }] },
      "routes": { "good": "next", "poor": "ask" } },
    { "stage_id": "confirm", "title": "Confirm", "role": "product_owner", "kind": "gate", "binds": "draft", "timeout": "none",
      "choices": { "yes": "Go ahead", "edit": "Change it" },
      "routes": { "yes": "next", "edit": { "goto": "draft", "loop": "edits" } } },
    { "stage_id": "apply", "title": "Apply", "role": "developer", "kind": "work", "hash": { "match": "draft" },
      "routes": { "hash_changed": "ask" } }
  ]
}
```

### `output`: what a step reports

| Field | Meaning |
|---|---|
| `report` | Up to 16 values the receipt's `report` must hold. Each is `{"enum": [ids]}`, `{"count": true}` (0 to 1,000,000), `{"bool": true}` or `{"sha256": true}`. |
| `result_from` | The enum that is the stage's `result`. It has the same values. |
| `rules` | Up to 8, checked in order. The first that holds sets the result, or fails the attempt with `failed`. `if` is one of `eq`, `ne`, `gt`, `lte` (a count and a count or number), `is` (a bool) or `in` (an enum). |
| `local` | Caps the client checks on its own files: `{"max_items": n, "max_chars": n}` per field, or `sections` and `documents` lists. The cell passes it on. |
| `repair_turns` | How often the client may ask the model to correct a result that does not match this `output`, 0 to 3. Left out means 1. The cell passes it on; an older client does one turn. Needs engine 20, and a `report` or `local` next to it. |

A value that is missing, not declared or of the wrong type is a failed attempt with `output_invalid`. A rule
never stands in for a result the step did not report. Not on a gate, and with `sub_flow` only `local` next to `for_each` (engine 11).

### `inputs` and `when`: stages that may not run

- The start request gives every input one of its values: `"inputs": {"size": "large"}`. A missing
  one is refused. `from_labels` is for the client, which turns labels into values; the cell never gets a label.
- In `from_labels` the first entry in the file's order whose label is there wins, whatever the order of the
  labels. Labels are compared exactly. `"*"` is needed: it gives the value to use when no label matches.
- `when` holds if every clause does (up to 4). A clause reads an input, or the latest result of an earlier
  stage. A stage that did not run or failed has no result, so its clause does not hold. When the run comes
  back to a stage, its earlier result and the hash it locked are gone before its approval is asked.
- A skipped stage is recorded as skipped, never as done, and costs no step.
- Only normal stages can have `when`, and at least one must not. A stage that changes something may not read
  a stage that can be skipped.
- With `sub_flow`, the child's `inputs` are given as fixed texts, and they must be declared values.

### `hash` and `binds`: the same thing that was approved

- `{"lock": N}`: the receipt's `hashes` gives the SHA-256 of N, and the run keeps it. A later lock replaces it.
- `{"match": N}`: the step gets the locked hash as `sha256`, and the receipt must report the same one. A
  different one fires `hash_changed` at once, without a retry. Its default is `failed`. A missing one is a
  failed attempt with `hash_missing`.
- `binds` on a gate records which hash the person's answer was for, and shows it on the wait.
- When a gate binds N, a stage that matches N starts only if the latest answer to the value locked now is an
  approval: approve, or a choice that goes to the next or a later stage. A lock with another value drops the
  answers given before, for good. Without an approval, for example because the gate was skipped, `hash_changed`
  fires before the step starts. Without a route for it the run then ends as `escalate`, without an undo.
- The flow lists up to 4 names in `hashes`. The checker wants a passed lock on every way to a `match` or `binds`,
  and refuses a `match` that comes before the gate that binds it, or after an answer that is not an approval.

### `timeout: "none"` and loops without `max`

- On a gate, or inside `{"ask": {...}}`: the run waits until the person answers or cancels.
  `expires_at_ms` is 0. It has no `timed_out` route, and `timeout_seconds` cannot be set with it.
- **Retention**: such a run is kept until the person answers or cancels, however long that takes. It holds
  only ids, counts and hashes, never text. Its age counts again from the answer. An `expired` from the client on a parent gets `409 awaiting_human`.
- A loop without `max` is only for routes a person picks: a gate's `choices`, or a choice of an `ask`. It
  has no `else`. `max_steps` still caps the run.

Refused with `400`, and the run stays where it was: `invalid_body` for a body in which any object has a name
twice (a spec with one is refused too), `missing_inputs`, `invalid_inputs`, `unexpected_inputs`,
`invalid_report`, `unexpected_report`, `invalid_hashes`, `unexpected_hashes`.

## Asks the Orchestrator may answer (`answers`, engine 15)

`{"ask": {"answers": "orchestrator", "timeout": "none", "choices": {...}}}` lets the client's Orchestrator answer a
pause before the person is asked.

- It may only pick a choice that keeps the run going. These stay the person's: a choice named `abort`, `escalate`, `halt` and `end`; a `next`
  or `goto` with no stage from there on that always runs (none is left, or each has a `when`); a `goto` to an
  `only_on_fail` stage; and a `goto` whose `loop` is at its `max` and that has no `else`, or an `else` that is one of these.
  While the loop has a round left, the `goto` itself decides; its `else` counts only once the loop is at its `max`.
- From engine 20 on a cell also keeps for the person what would change something again: a `retry` of a stage whose `for_each`,
  `call` or `after` changes something, and a `goto` back to or over such a stage. A `sub_flow` stage counts when the flow it
  starts, or one below it, has such a stage, and in a run started on an older engine always.
- **A version that says it needs engine 20 is refused** when an ask with `answers` has a choice that leads back to such a
  stage, `retry` included: the Orchestrator's answer is not a person's choice. Let a person answer that ask, or make the
  choice an `ask` of its own without `answers`. An older version still loads.
- On the wait, each option it may pick has `"orchestrator": true`; the others do not have the field. The cell takes
  `answered_by: "auto"` for a marked option only, and refuses any other with `400 approval_requires_user`.
- A person may still pick every option. Without `answers`, only a person answers, as before.
- Refused on a `needs_approval` route and together with `questions_from`: those are for the person.
- After a person declined an approval, the ask on the `denied` (or a gate's `failed`) route is the person's alone.
- When a person stopped or cancelled the child flow, such an ask on `halted` is not asked: the run ends as `cancelled`.
- A `retry` of a step whose locked hash has no approval is the person's too.
- Its answer never starts a limit over. These are the person's too, also when an `else` leads to them: `retry` with `attempts`, a `goto` with
  `reset`, and a `goto` with a `loop` that has no `max`.
- From engine 23 on, a choice with `accepts_open_findings` is the person's too (next section).
- Its `retry` keeps the stage's attempts and is one of them, also when an `else` leads to it. It is marked only while the stage has one left,
  whichever route led to the question.
- A stage's `max_retries` is for the whole run, not for each question or each time the run comes to the stage. The retries the run does by itself
  after a failure and those of the Orchestrator count together, and a step that succeeds gives none back.
- A stage with `max_retries: 0` has one automatic `retry` per question. It has it again after a step succeeded and the run went on to
  another stage, or after a person answered one of the stage's questions. An ask inside a choice or an `else` is a question of its own, so
  nested asks can each give one automatic `retry`.
- So the Orchestrator can send the run round only as often as the attempts and the `max` of the loops allow. `max_steps` caps the whole run,
  whoever answers.
- Only a person's `retry` starts the stage's attempts over.

## A choice that accepts open findings (`accepts_open_findings`, engine 23)

Some choices go on, or finish, while something found is still open: a review problem, a known issue, tech debt or an
unchecked criterion. `"accepts_open_findings": true` on a `goto` or an `end` says so:

```json
"open_findings": { "ask": { "answers": "orchestrator", "timeout": "none", "choices": {
  "fix": { "goto": "fix", "loop": "fixes", "else": "ask" },
  "report_anyway": { "goto": "report", "accepts_open_findings": true },
  "finish_anyway": { "end": "completed", "accepts_open_findings": true } } } }
```

- **Only a person takes it.** Also in an ask with `"answers": "orchestrator"` the option is not marked, and the cell refuses an automatic
  answer with it. The other choices of the ask are marked as before. An ask with only such choices is valid, and then all are the person's.
- When only the `else` of a choice has it, the choice becomes the person's once the loop is at its `max`. A `goto` that has it itself is
  always the person's, whatever its `loop` has left.
- It is allowed only on a choice someone makes: in an ask's `choices`, or on the route of one of a gate's `choices`, an `else` there included.
  On any other route, and in an `on_fail`, the version is refused: `only a person's choice may accept open findings; put an ask before it`.
- It is `true` or left out. The other routes, and the word forms such as `"next"` and `"complete"`, cannot have it: write
  `{"end": "completed", ...}` for `"complete"`.
- **The run records it.** Its ending has `accepted_open_findings`, the ids of the stages where a person took such a choice, each once and
  in order: `["check", "confirm"]`. The end event has the same list. A stage stays on it when the run came back later and the finding was fixed.
  A child run has its own list, in its own ending.

A version that uses it needs `requires.engine` `>=23`. An older cell refuses the field.

## Nothing to commit (`nothing_to_do`, engine 24)

A stage whose `call` is the `git_action` `commit` can say where the run goes when there was nothing to commit:

```json
{ "stage_id": "commit", "title": "Commit", "role": "developer", "kind": "bookkeeping", "max_retries": 0,
  "call": { "type": "git_action", "key": "commit" },
  "routes": { "nothing_to_do": { "goto": "report" }, "failed": "ask" } }
```

- **The cell announces it.** The step of such a stage, in every version and with or without the route, has
  `"accepts_action_outcomes": ["nothing_to_do"]`. Only then does a client send `action_outcome: nothing_to_do`, with the status `failed`.
- **Without the route it is a failure**, as before: the `failed` route, or `escalate`. Only the reason is new.
- **It never counts as done.** On its route the stage has no result, and there is nothing to undo. The checker refuses a route that can come to a
  push, a pull request or a merge before another commit, also in a flow it starts, and one to a step that changes something and reads the commit stage.
  Like `failed`, it cannot complete the run by itself.
- The reason is `git_action.nothing_to_commit`: in the run's `action.outcome` event, and in its question or ending unless the route names another.
- It is not for `after`, `for_each` or the older `action_key`. Anywhere else `nothing_to_do` is an ordinary name for a result or an outcome.

A version with the route needs `requires.engine` `>=24`. An older cell refuses the route.

## Absent project checks (`checks_absent`, `accepts_checks_absent`, engine 28)

A catalog stage with `proof_kind` `lint_passed` or `tests_and_lint`, or a `verify_gate` that asks for `build` or `lint`,
announces those names in `accepts_checks_absent` (left out when empty; `typecheck` stays a legal value of the closed
`checks_absent` set, though no engine step asks for it today). A client may report `checks_absent` for a check the project
does not define. A check that is defined but whose command is missing or cannot run is failed, or a missing tool; it is not absent.
Only `build`, `lint`, and `typecheck` are allowed (duplicates ignored, at most 16 entries, `null` treated as empty; any other value
or shape, `tests` included, is `400 invalid_checks_absent`).
A stage that requires `lint` passes that requirement when `lint_passed` is `true` (without `lint` in `checks_absent`), or when
`lint_passed` is missing or `null` and `lint` is in `checks_absent` and accepted by the issued step; `lint_passed: false` still needs revision,
and `lint_passed: true` with `lint` in `checks_absent` fails when the issued step accepted `lint`. Missing or failing tests stay strict.

## Requirements without a round limit (`untilAnswered`, engine 25)

Two inputs of the init activity of `desktop-requirements`. Without them a version works as before, and its runs store what they
always stored.

| Input | Meaning |
|---|---|
| `untilAnswered` | `true`: no limit on question rounds, and `maxRounds` is not used for them. A literal `true` or `false`, so the cell can read it from the file (`invalid_until_answered` otherwise). |
| `maxChangeRounds` | Changes at the approval that the Orchestrator may ask for, 1 to 10. 0 or less, or left out, means `maxRounds`. The person may always ask for more. Changes and question rounds never use up each other's number. |

With `untilAnswered: true`:

- **A new question is always asked.** One that comes back is asked again, in a wait with the reason `questions_unsettled`, which also
  asks how to go on. A repeat beside a new question waits until it comes back alone. A question the person is known to have answered
  or skipped is not asked again.
- **The Orchestrator may answer while that gets somewhere.** After two rounds in a row without fewer questions than before, the wait is the
  person's. So a question in new words each time does not go on for ever. The person's answer starts this over. An automatic
  `escalate` leaves the questions to the person and does not end the run. An automatic answer to a wait that is the person's
  changes nothing: the same wait, with the same `wait_id`, stays open.
- **An open point is never assumed to be settled.** When `ask` brings no question that is new or still open, the client's `settled_by` decides:
  - `answers`: the document is written, and nothing is marked as assumed for it.
  - `left_to_tamma`: it is written on stated assumptions (`assumption_reason: left_to_tamma`).
  - Nothing, or a value the cell does not know: `ask` runs once more and is told to name the open point. If it asks nothing again, the
    person gets one general question. If nothing comes after their answer either, the document is written on stated assumptions
    (`no_new_questions`), since nobody can tell that the answer covers the point.
- **Skipping is the person's choice** (`user_skipped`).
- **It needs the client capability `requirements_settled_by`.** For a client without it, a start, the catalog and a flow that takes requirements by a
  range use the newest version that does not need it. This is the only need that works so. With no such version the start is
  `422 client_update_required`. So is a start sent again, for a run that needs it, by a client that no longer declares it.

## Calls, filled text and local questions (engine 9)

```json
{
  "stages": [
    { "stage_id": "draft", "title": "Draft", "role": "architect", "kind": "work",
      "output": { "report": { "files": { "count": true } }, "local": { "questions": { "max_items": 5 } } } },
    { "stage_id": "confirm", "title": "Confirm", "role": "product_owner", "kind": "gate", "reads_stages": ["draft"],
      "human_approval_question": { "fill": "Tidy {draft.files} files?" },
      "questions_from": { "stage": "draft", "field": "questions", "dedupe": true } },
    { "stage_id": "tidy", "title": "Tidy", "role": "developer", "kind": "work",
      "after": [ { "type": "verify_gate", "checks": ["tests", "lint"] }, { "type": "git_action", "key": "commit" } ] },
    { "stage_id": "send", "title": "Send", "role": "developer", "kind": "bookkeeping",
      "call": { "type": "git_action", "key": "push" } }
  ]
}
```

The client must declare the capability `calls_and_fill` when it starts a flow with any of these fields, or a flow
with such a child flow at any level. Without it the start is refused with `422 client_update_required` and no
run is made: an older client would leave out a call, or show a template as it is.

### `call` and `after`: what the client does without a model

- `call` is on a `bookkeeping` stage, instead of `action_key` (which engine 14 no longer takes). `after` is on a `work` stage: 1 to 4 calls after
  the model's turn, in order. It cannot be used with `for_each`.
- A call is `{"type", "key", "params"}`. The types, their keys, and each key's params are the `calls` section of
  `catalog/activity-catalog.json`; anything else is refused. A `verify_gate` has `checks` instead of a key.
- A param is a literal or, where the catalog says `"fill": true`, a text to fill. A `data` param is neither (engine 14). A param with a fixed list of
  values takes only an enum or an input as placeholder; the client compares the filled value with the list.
  A param with `max_chars` is free text of 1 to that many characters, before filling (checked here) and after (checked by the client).
- A key with a `since_engine` of its own needs that engine; the others need the one of their type.
- On the wire the calls are the last entries of the step's `exact_calls`. `after_calls` says how many of them come
  after the model's turn.

The client stops at the first call that is not done. For `after` its receipt lists every call:

```json
"calls": [ { "id": "call-0", "status": "done" }, { "id": "call-1", "status": "needs_approval" } ]
```

`status` is `done`, `needs_approval`, `denied`, `failed`, `skipped` or `unknown`. A list on another step is
`400 unexpected_calls`; one that is not complete or has another id or status is `400 invalid_calls`.

- **A stage id means nothing.** What a receipt must prove comes from the stage's `kind` and `proof_kind` only. A stage
  named `review` asks for `review_approved` only when it is a `review_vote` or has the proof `review_approved`; a `call`
  stage named `review` is done like any other call. (The coded Desktop flows `desktop-issue-cycle`, `desktop-subtask` and
  `desktop-debug` keep their own rule: their `review` stage needs `review_approved`.)
- **Only `done` is done.** A `call` is done when the receipt's `action_outcome` is `done`. A stage with `after`
  passes only when every call is. A `call` whose receipt has the status `needs_revision` and no `action_outcome` did
  nothing: it takes the stage's `revise` route. Without that route it goes to `failed`, as before.
- **Nothing is called twice by itself.** A step with a call that changes something has `max_retries` 0. Once such a
  call is done or unknown, or the receipt leaves out `calls`, there is no retry: the stage goes to `failed` with
  `calls_incomplete` or `calls_missing`. The checker refuses every automatic way back over such a stage, as for
  `for_each`. Only a person's own choice may go back, with one exception (next).
- **A refused delivery may go back to verification (engine 20).** `revise` on a push, a pull request or a merge means that
  the change is no longer the one that was verified, and that nothing was done outside. So the `revise` route of such a `call` stage may
  go back by itself, in a `loop` with a `max`, when the run cannot come to a push, a pull request or a merge again before
  it passed a verification (a `verify_gate`, or a `proof_kind` that needs tests or lint) and a review (`review_vote`, or the
  proof `review_approved`). They are stages of the flow itself, without a `when`. Every approval of the change (a `gate`, or a stage
  with `human_approval_action`) that the first push, pull request or merge could not do without must be on the way back too, so it is
  asked for again. An approval is one of the change when the run can go from it to a push, a pull request or a merge without a
  stage that edits: a model with the tool `edit` or `write`, or a `sub_flow` with such a stage. So the approval of a plan, before the
  work is done, is not asked for again. A gate with `questions_from` is not an approval. On that way the stages whose `call` is
  `commit`, `push`, `open_pull_request`, `merge` or `merge_pull_request` run again: a commit is made in the run's own checkout, and
  the others first look up what is already there. So does a `sub_flow` stage whose flow, with the ones below it, changes something
  only in such stages. Nothing else that changes something may be on it. Example:
  `"revise": {"goto": "verify", "loop": "unverified", "else": "ask"}`.
- A `verify_gate` that fails before anything was changed is a `revise`, like any other failed check.
- **A refused push, pull request or merge ends the run as `not_delivered`** (`approval_declined`), also when an
  earlier call was done. `routes.denied` may only go to an `only_on_fail` stage, without a `loop`. The run still
  ends as `not_delivered` after that undo. `needs_approval` and `timed_out` may not lead to another step. Such a
  call cannot be on an `only_on_fail` or `finally` stage.
- If that undo fails, the run still ends as `not_delivered`, and the answer says so:
  `{"kind": "not_delivered", "body": {"reason_code": "undo_failed"}}`. Without a failed undo there is no `body`.
- **A refusal in a child ends every flow above it as `not_delivered` too**, before any of their routes is looked
  at. Those flows run their `finally` stages, but no undo of their own.

### `file_issue`: an issue for deferred work (engine 12)

When a flow puts something off (tech debt, a known issue), this call files it as an issue, so that it is not lost:

```json
{ "stage_id": "defer", "title": "File the rest", "role": "developer", "kind": "bookkeeping", "reads_stages": ["review"],
  "call": { "type": "tracker_action", "key": "file_issue", "params": {
    "title": { "fill": "Later: {review.summary}" }, "body": { "fill": "{review.details}" }, "labels": ["tech-debt", "tamma:p3"] } } }
```

- `title` (up to 200 characters) and `body` (up to 4,000) are required. Both are plain text or a text to fill.
- `labels` is optional: `tech-debt`, `known-issue` and `tamma:p0` to `tamma:p3`. None of them says how the issue is
  worked on, so triage still looks at it.
- It changes something and delivers nothing. The client asks the person where that is needed; a "no" takes `denied`.
- A client that does not know the key says so and files nothing. The call then never counts as done: as a stage's
  `call` it comes back `blocked`, which asks the person unless the stage has a `blocked` route.

### `{"fill": "…"}`: text only the client fills

- Allowed for `brief`, `human_approval_question` and the params above. A placeholder is `{stage.field}` or
  `{input.name}`. The stage is in `reads_stages` and declares the field in its `output`; the flow declares the input.
- The cell checks the placeholders when the flow loads and never fills them. The step carries `brief_fill` (its
  `brief` is then only the title), the wait carries `question_fill`, `questions_from` and the `reads_stages` they need.
- A question has at most 1,000 characters, a param its `max_chars`, any other text 4,000, both before filling (checked here) and after
  (checked by the client). A text that is too long is refused, never cut.
- In a version that needs engine 9, any other text with `{` or `}` is refused.

### `questions_from`: questions the client keeps

- On a gate, for a stage in its `reads_stages`, or inside `{"ask": {...}}`, also for the stage itself. `field` is an
  entry of that stage's `output.local` with `max_items`. With `dedupe` the client leaves out what it asked before.
- The questions and the answers stay on the computer. The cell gets the choice.

### When a text cannot be filled

The client does not start the step or show the question, and gives a `reason_code`: `fill_too_long` or
`missing_stage_output`.

- For a step it is in a `failed` receipt. The stage fails at once: no retry, and nothing to undo for it. An undo
  on its way runs only for earlier work, and `finally` stages run as always.
- For a question it is in the respond request, instead of `choice`. The gate fails, and nothing is approved. Its
  `failed` route may not go on, and neither may a choice or fallback of an `ask` on that route. Anything else is
  refused with `400`: `invalid_reason_code`, or `unexpected_reason_code` on a wait without such a text.
- A receipt's `reason_code` must be one of these two as well, or the one for a `prompt` (engine 13), and only a catalog flow
  takes one. Anything else is `400 invalid_reason_code`, and nothing of it is stored.

## Panels, offered flows and the end event (engine 10)

```json
{
  "stages": [
    { "stage_id": "draft", "title": "Draft", "role": "architect", "kind": "work" },
    { "stage_id": "vote", "title": "Vote", "role": "reviewer", "kind": "review_vote",
      "seats": ["tester", "devops", "sre"], "pass": "majority",
      "routes": { "pass": { "end": "completed", "next_flow": "sample-next" }, "revise": { "goto": "draft", "loop": "redo" } } }
  ],
  "loops": { "redo": { "max": 2 } }
}
```

### `seats` and `pass`: a review by several roles

- On a `review_vote` stage: 1 to 6 different canonical roles, always together with `pass`. Not with `result`,
  `for_each`, `on_revise_stage`, `sub_flow` or `proof_kind: review_approved`.
- It is one step. The step carries `seats` and `pass`, and the client asks each seat. The receipt has `result`
  (`approved` or `rejected`) and one number per vote, never a name or a text:

  ```json
  "result": "approved", "votes": { "approved": 2, "rejected": 1, "undecided": 0 }
  ```

- **The cell decides.** `majority` needs more than half of all seats, `all` needs every seat. A seat that is
  undecided, failed or left out never helps to pass, and a tie is not a majority.
- Passed takes `pass`, not passed takes `revise`. A receipt without `votes` or `result`, or with a `result` the
  votes do not add up to, is a failed attempt (`votes_invalid`).
- Votes on another step are `400 unexpected_votes`. Negative numbers, or more votes than seats, are `400 invalid_votes`.
- The client must declare the capability `seats` at the start, also when only a child flow has such a stage.
  Without it: `422 client_update_required`, and no run is made.

### `next_flow`: what the client may offer next

- On an `{"end": O}` route whose outcome is `complete`. The flow must be in `requires.flows`, and it is pinned to one
  exact version by the same rules as a `sub_flow`.
- When the run ends there, the answer names it: `{"kind": "complete", "body": {"stage_id": "vote", "assumed": false,
  "next_flow": {"workflow_id": "sample-next", "version": "1.0.0"}}}`. **The cell never starts it.** The client asks the
  person, and a start is a new run like any other, on the newest version the cell has.
- It is left out when the client was gone before the run's `finally` stages were done.
- It is left out, and the run ends as always, when that version is not here, is switched off (`"enabled": false`), runs a flow that is, or
  cannot be started in this pool. So a missing next flow never stops this one from running.
- It is not a child: no level, no fan-in, and no approval goes along. A run that is itself a child offers nothing.

### The end event

Every catalog run that ends writes one `BRAIN.RUN.FINISHED` to the tenant's event stream. Besides `flowId`,
`flowVersion`, `stageId`, `outcome` and `reasonCode` it has:

| Field | Meaning |
|---|---|
| `flowOutcome` | The outcome the flow declared, or `completed`. Left out when the run ended another way. |
| `lastReport` | `stageId`, `counts` and `votes` of the last stage that reported any numbers. |
| `acceptedOpenFindings` | The stages where a person's choice accepted open findings (engine 23). Left out when there is none. |

Its id follows from the run, so a repeated receipt, cancel or start adds no second one. When it could not be delivered,
the next request about the finished run (also a read of its events) sends it again, with those of its child runs. The run events a client reads are unchanged. A Desktop
cell sends no events.

## A flow per target (`for_each` with `sub_flow`, engine 11)

A `work` stage with both fields runs the child flow once for each target an earlier stage listed:

```json
{ "stage_id": "list", "title": "List the parts", "role": "architect", "kind": "work" },
{ "stage_id": "parts", "title": "Do the parts", "role": "developer", "kind": "work",
  "for_each": { "from_stage": "list", "max": 4, "mode": "parallel", "on_error": "continue" },
  "sub_flow": { "workflow_id": "sample-part", "version": "1.0.0", "reads_stages": ["list"] },
  "output": { "local": { "notes": { "max_items": 20 } } },
  "routes": { "completed": "next", "escalated": "ask", "halted": "ask" } }
```

| Field | Meaning |
|---|---|
| `max` | 1 to 8. It must be given. |
| `mode` | `sequential` (default): the next child starts when the one before it has ended. `parallel`: all start at once. |
| `on_error` | `stop` (default): after a child that did not complete, no further one starts. `continue`: the others still start. |
| `output` | Only with `local`. `report`, `rules` and `result_from` are refused. |
| `inputs` | As for `sub_flow`. When the child's contract declares `index` (from 0) or `count`, the cell gives them, so the flow may not set them. |

Worktrees, branches and merging are the client's work; the cell knows nothing about them.

**How many.** The cell needs the number of targets before it can start them. The step that lists them has
`count_targets: true`, and its receipt answers with `targets`, a number. When a child flow makes the list,
`count_targets` is on the `spawn_sub_workflows` answer and `targets` on the receipt that reports the child. No
number (`items_missing`), zero (`no_targets`) or more than `max` (`too_many_items`) fails the stage before any child
starts. That costs one step and takes the `failed` route. Items that another `for_each` stage reports for the same
list never stand in for `targets`.

**The answer** is `spawn_sub_workflows` with `for_each`, `output` and one child for each target that starts now. Every
child and every `child_states` entry has its `target` (`target-0`, `target-1`, …). `child_states` lists every child of the answer:
`running`, `waiting_for_person` or `ended`. So a client that restarts can still report the ended ones. In `sequential` mode there is one
child per answer, and the report on it gets the next one. A child that waits for a person holds up no other in
`parallel` mode.

**The report** has `children`, and `items` with one entry for each child of that answer:

```json
"items": [ { "id": "target-1", "status": "succeeded" },
           { "id": "target-2", "status": "failed", "reason_code": "merge_conflict" } ]
```

- The cell judges each child by its own record. The one thing the client may add is `merge_conflict`: the child
  completed, but its part does not fit together with the others. Any other difference is `409 child_outcome_mismatch`.
- A child that did not complete has `failed` or `unknown`, with a reason of engine 7. `skipped` is refused.
- A missing, repeated or unknown item is `400 invalid_items`, and so is a receipt that is not `succeeded` while all
  its items are. The run stays where it is.

**One result for the stage:** `completed` when every child completed and none has a merge conflict, else `escalated`
when one of them escalated or has a conflict, else `halted`. Only these have a route, never an outcome of the child.
A refused delivery in any child ends the run as `not_delivered` before any route, once the children that run have ended.
A part that is already running finishes its own work, including child flows it starts itself, and every push still
asks a person; only the stage itself starts no further part after a refusal. When the parent expires before the report,
the refusal still counts: it ends as `not_delivered`, not `run_expired` (so does every `sub_flow` parent). A cancel stays `cancelled`.

**Again.** Only a person starts anything again. `retry`, or a choice that goes back to the stage, starts only the
parts that did not complete or had a conflict. When none is left the stage passes without starting one. When
`from_stage` lists its targets again, every part starts from the beginning.

**Undo.** An `only_on_fail` stage with `for_each` over this stage works as in engine 7. Every child that was started
counts as one that may have changed something.

**Limits.** At most 3 levels, as before. The child may not have such a stage itself. The stage costs one step of
`max_steps`, however many children it has. Each child and the parent write their own end event.

The client must declare the capability `for_each_flows`, also when only a child flow has such a stage. Without it:
`422 client_update_required`, and no run is made. `for_each` is needed only for a stage that repeats a step of its own.

## A stored prompt for a step (`prompt`, engine 13)

A stage can name a prompt of the prompt store instead of repeating its guidance in the brief. The prompts are in
`Tam-ma/flows`, next to the flows, and the cell reads their texts from the same signed store.

```json
{ "stage_id": "threats", "title": "Threat model", "role": "security", "kind": "work", "reads_stages": ["design"],
  "prompt": { "role": "security", "action": "threat-model" },
  "brief": "Input: the design. Output: one entry per threat. Done when every asset in the design has one." }
```

- Only on `work` and `review_vote` stages, also with `seats` or `for_each`, and not with `sub_flow`.
- `prompt` has `role` and `action`, each 1 to 64 characters of `a-z`, `0-9`, `-` and `_`, and no other field. The checker
  looks at the form only: the check of `Tam-ma/flows` makes sure the prompt exists.
- `prompt.role` only finds the prompt. The stage's `role` still says who does the work.
- The `brief` is required next to it. It says what is specific to this step: its inputs, its outputs, and when it is done.

**On the wire** the step has the prompt in parts, in their final order, next to `stage_id`, `brief` and `reads_stages`. It is
left out on a step without one, and in the answer of `/workflows/active`, which would get too large with it.

```json
"brief": "Input: the design. …",
"prompt": { "parts": [
  { "source": "role", "role": "security", "text": "…" },
  { "source": "action", "role": "security", "action": "threat-model", "text": "… {{planJson}} …" },
  { "source": "step", "text": "Input: the design. …" } ] }
```

- The `step` part is always exactly the step's `brief`, also in a retry or a revise round. With a `brief_fill`, that is the
  unfilled one: the filled text takes its place in this part only.
- `{{name}}` placeholders go out as they are.
- A text is never empty and at most 64 KiB, and a step's texts together at most 128 KiB.

**The client** completes it before the model sees it:

1. For the `role` and the `action` part it uses the project's edit of that prompt, else the person's, else the text sent.
2. It fills the placeholders, and the `brief_fill`.
3. It keeps the order. The step's part comes last and wins where the parts differ on the output format.
4. With `seats`, every seat gets it. With `for_each`, every target does.
5. If it cannot, the step fails. It never leaves the prompt out and works from the brief alone.

The receipt is then `failed` with the `reason_code` `prompt.template_invalid`, spelled with the dot:

- The stage fails at once with that reason and takes its `failed` route or `on_fail`. No retry is spent, since trying again
  gives the same prompt; a person's `retry` still runs it again. Only earlier work is undone.
- On a receipt that is not `failed`, or for a step without `prompt`, the code is `400 unexpected_reason_code`, and the run
  stays where it is.

**In the store** the index lists the prompts beside `flows`. An index without `prompts` is valid.

```json
"prompts": {
  "security/_system": { "path": "prompts/security/_system/<sha256>.md", "sha256": "…", "size": 1530, "version": 4 },
  "security/threat-model": { "path": "prompts/security/threat-model/<sha256>.md", "sha256": "…", "size": 2210, "version": 2,
    "variables": ["planJson"] } }
```

- A step needs both: `<role>/_system` and `<role>/<action>`. The path is always `prompts/<name>/<sha256>.md`. The cell
  reads no other, and checks the size and the hash of each it uses.
- A file is its front matter, then the text. The cell sends the text up to the first line that is exactly
  `## Standalone input and reply`, or all of it when there is no such line, with `\n` line endings and no space around it.
- A prompt that is missing, wrong or empty makes only the flows that name it unavailable, and those that start them: they are
  not in the catalog and cannot start. The log names the prompt, never its text.
- A run keeps the hashes of its start, for its child flows too, and the texts are in the cell's database by hash. So it uses
  the same texts to its end, also after a new index, after a restart, or on another cell with the same database.

The client must declare the capability `stage_prompts`, also when only a child flow has such a stage. Without it:
`422 client_update_required`, no run is made, and the catalog leaves the flow out.

## A step that may only read (`read_only`, engine 17)

Some stages look at a target, such as a server, before a person approves a change. They need a shell, so their tools do not
tell them apart from a stage that deploys. `read_only` does:

```json
{ "stage_id": "inspect", "title": "Look at the target", "role": "devops", "kind": "work",
  "allowed_tools": ["read", "bash"], "read_only": true, "brief": "Say what runs on the target now. Change nothing." }
```

- The step carries `"read_only": true`, and the client refuses every action above a read in the model's turn.
- It covers the model's turn only. The calls in `after` are the flow's own and keep their rules.
- Only `true`; leave it out otherwise. Only on `work` and `review_vote` stages, also with `prompt`, `seats`, `for_each` and
  `after`, and not with `sub_flow`: mark the stages of the child instead.
- `allowed_tools` has only `read`, `grep`, `glob`, `bash`, `git_read`, `forge_read` and `tracker_read`. The last three read git, the code
  host (such as pull request comments) and the tracker without a shell. Any other name is refused, also one the engine does not know.
- Not with `proof_kind: action_done`, `human_approval_action` or `action_key`: a step that only reads has no action to prove or
  approve. The other proofs are allowed, such as `tests_passed` and `lint_passed`, which run the project's own confirmed checks.
- A shell in such a stage does not count as a change for the rules on repeated stages.

The client must declare the capability `read_only_steps`, also when only a child flow has such a stage. An older client would
ignore the field and let the step change something, so without it: `422 client_update_required`, no run is made, and the
catalog leaves the flow out.

## Calls on an earlier stage's list (`items`, engine 14)

An `action_key` tells the client only a name. These `call` keys also say what to work on:

```json
{
  "stages": [
    { "stage_id": "draft_issues", "title": "Draft the issues", "role": "product_owner", "kind": "work",
      "result": ["some", "none"], "routes": { "some": "next", "none": { "goto": "report" } } },
    { "stage_id": "create_issues", "title": "Create the issues", "role": "product_owner", "kind": "bookkeeping", "reads_stages": ["draft_issues"],
      "call": { "type": "tracker_action", "key": "tracker.issue.create", "params": { "items": { "from": "draft_issues.issues" } } } },
    { "stage_id": "report", "title": "Report", "role": "product_owner", "kind": "work" }
  ]
}
```

On the wire: `{"type":"tracker_action","action":"tracker.issue.create","params":{"items":{"from":"draft_issues.issues"}}}`.

`from` means the list at `data.issues` of that stage's reply. Only the client has it: the cell never sees what is in it.

| Key | Fields of an item (`?` = optional) |
|---|---|
| `tracker.issue.create` | `ref?`, `title` (1 to 200 characters), `body` (1 to 20,000), `labels?`, `assignees?`, `parent?`, `blocked_by?` |
| `tracker.issue.comment` | `issue`, `body` |
| `tracker.issue.label` | `issue`, `add?`, `remove?` |
| `tracker.doc.publish` | `title`, `file` |
| `forge.pr.comment` (from engine 21 a `forge_action`) | `pr?`, `body`, `reply_to?` |
| `forge.pr.review.comment` (from engine 21 a `forge_action`) | `pr?`, `verdict` (`approve`, `request_changes` or `comment`), `body`, `comments?`: a list of `path`, `line`, `body` |
| `git.branch.delete.local` (from engine 21 a `git_action`) | `branch` |
| `git.release.publish` (engine 16) | `tag` (1 to 200 characters), `commit` (the full 40-character id), `title?`, `notes?` (1 to 20,000 characters): the client makes the tag at exactly this commit and publishes the release |
| `worktree.create`, `worktree.remove.clean` | no params |

- All have the type `tracker_action`, but for the three that moved (next section). The same list, with each field's type and limits, is in the activity catalog. The client
  checks the items against it: 1 to 50 of them.
- `items` is required, and takes no literal and no `fill`. Its stage is in `reads_stages`, is not a gate, and cannot be
  skipped on the way.
- The checker cannot see whether the list is empty. The flow routes around the call then, as in the example.
- Each changes something and delivers nothing, so the rules of `call` hold: it passes only when the client reports
  `action_outcome: done`, and nothing is called twice by itself. A "no" takes `denied`. They are also allowed in `after`.
- **A version that says it needs engine 14 may not have an `action_key`.** Older versions keep working as they do.

The client must declare the capability `data_calls`, next to `calls_and_fill`, also when only a child flow has such a call.
For `git.release.publish` it must also declare `release_publish`.
Without them: `422 client_update_required`, no run is made, and the catalog leaves the flow out.

### Local branches and pull request comments (engine 21)

Three of these keys have nothing to do with a tracker, so they got the type they belong to. Their `items` and all rules are the same:

| Call | On the wire | Capability |
|---|---|---|
| `{"type": "git_action", "key": "git.branch.delete.local"}` | `{"type":"git_action","action_key":"git.branch.delete.local","params":{"items":{"from":"…"}}}` | `git_branch_delete_local` |
| `{"type": "forge_action", "key": "forge.pr.comment"}` | `{"type":"forge_action","action":"forge.pr.comment","params":{"items":{"from":"…"}}}` | `forge_pr_comment` |
| `{"type": "forge_action", "key": "forge.pr.review.comment"}` | `{"type":"forge_action","action":"forge.pr.review.comment","params":{"items":{"from":"…"}}}` | `forge_pr_review_comment` |

- **A version that says it needs engine 21 may not have them as a `tracker_action`.** Older versions keep that form, and it is sent as
  before. In the activity catalog the old form has `moved_to`, with the new type and the engine.
- The client declares the capability of each such call, next to `calls_and_fill` and `data_calls`, also when only a child flow has it.
  The old form asks for `data_calls` only. The gateway holds back a step as for `pr_delivery`.

## Merging a pull request and waiting for its checks (engine 18)

```json
{
  "stages": [
    { "stage_id": "wait", "title": "Wait for the checks", "role": "devops", "kind": "bookkeeping",
      "call": { "type": "tracker_action", "key": "forge.pr.checks.wait", "params": { "deadline_minutes": 90 } },
      "result": ["passed", "checks_failed", "still_running"],
      "routes": { "passed": "next", "checks_failed": "escalate", "still_running": "ask" } },
    { "stage_id": "merge", "title": "Merge", "role": "devops", "kind": "bookkeeping",
      "call": { "type": "git_action", "key": "merge_pull_request" } }
  ]
}
```

### `git_action merge_pull_request`

- The client merges the run's own pull request on the code host, at the head that was checked, and refuses any other head. A run
  that delivers to several repositories merges the pull request of each.
- It has no params. How it is merged is the project's own setting on the code host.
- It delivers, so the rules for a refused push, pull request or merge above hold for it too. `git_action merge` stays the merge on
  the computer.
- **The client enforces what a merge needs**: only the run's own pull request, only at the checked head, and only with the required
  checks green. The cell does not check that a wait that passed comes before the merge.

### `tracker_action forge.pr.checks.wait`

- The client waits for the checks of a pull request, with no model turn. It is one step, however long it takes, so it counts once
  for `max_steps`. It changes nothing, so it may be retried and repeated.
- `pr?`: the pull request, as a whole number, a text of 1 to 100 characters, or a `fill` from an earlier stage. Left out, it is
  the run's own.
- `deadline_minutes?`: a whole number of at least 1. Left out, the client waits until the checks end.
- The stage declares exactly what can happen as its `result`, each with a route: `passed` and `checks_failed`, and `still_running`
  when there is a deadline, and only then. The receipt says which one it was:

  ```json
  { "status": "succeeded", "documents": [], "action_outcome": "done", "result": "checks_failed" }
  ```

- **Failing checks are a result, not a failed call.** They have a name of their own because `failed` is the route for a wait that
  could not be done, for example because the code host did not answer.
- A pull request without any checks is `passed`, and the receipt says so with `"notes": "no_checks"`. The cell does not keep notes.
- It is only the `call` of a `bookkeeping` stage: not in `after`, whose receipt has no result per call, and not with `for_each`.
- **Without a deadline the run stays for as long as the wait takes**, like a wait for a person: neither the parked-run deadline nor
  retention touches it or the flows above it, also when the client never comes back. Only the receipt or a cancel ends it. Their time
  counts again from the receipt.
- **With `deadline_minutes`** they leave the run alone until that long after the step was sent. From then on the usual limits
  count, so a run whose client never comes back is closed. A client that comes back before that gets the same step again.

The client must declare the capability `pr_delivery`, next to `calls_and_fill`, also when only a child flow has one of these calls.
They need no `data_calls`. Without it: `422 client_update_required`, no run is made, and the catalog leaves the flow out.
The gateway also holds back a step with one of them from a client that did not declare it, as for `read_only`: on `/workflows/next-step`,
`/workflows/respond` and `/workflows/active` the cell does not know the client's capabilities.

## Taking a preview down (`preview.teardown`, engine 18)

```json
{
  "stages": [
    { "stage_id": "preview", "title": "Start a preview", "role": "devops", "kind": "work",
      "output": { "local": { "environment": { "max_chars": 100 } } } },
    { "stage_id": "remove", "title": "Remove the preview", "role": "devops", "kind": "bookkeeping", "reads_stages": ["preview"],
      "call": { "type": "tracker_action", "key": "preview.teardown", "params": { "environment_id": { "fill": "{preview.environment}" } } } }
  ]
}
```

- `environment_id` is required, and is exactly one `{stage.field}` that an earlier stage handed back: 1 to 100 characters after
  filling. A literal id, an input, any text around the placeholder and a field of `output.report` are refused: it is a field of
  `output.local`.
- The cell never sees the id. The client checks that Tamma created this preview, and refuses any other.
- It changes something and delivers nothing, so nothing repeats it by itself, a "no" takes `denied`, and it may be on a `finally`
  or `only_on_fail` stage.

The client must declare the capability `preview_teardown`, next to `calls_and_fill`, also when only a child flow has this call. It is
apart from `pr_delivery`. Without it: `422 client_update_required`, no run is made, and the catalog leaves the flow out. The gateway
holds back the step from a client that did not declare it, as above.

## Running a shared flow of the client (`local_flow.run`, engine 19)

The client has a few small flows of its own, such as making a checkout. A stage runs one as its call, without a model. The
activity catalog lists them under `flows` of this call, each with its params, the fields it hands back, its `since_engine`
and the `capability` a client needs for it.

To work on several repositories, list them and run a flow for each:

```json
{
  "stages": [
    { "stage_id": "list", "title": "List the repositories", "role": "architect", "kind": "work" },
    { "stage_id": "each", "title": "Work on each repository", "role": "developer", "kind": "work",
      "for_each": { "from_stage": "list", "max": 8 },
      "sub_flow": { "workflow_id": "sample-repository", "version": "1.0.0" },
      "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }
  ]
}
```

The flow it starts, `sample-repository`, first prepares its checkout:

```json
{
  "stages": [
    { "stage_id": "prepare", "title": "Prepare the checkout", "role": "devops", "kind": "bookkeeping",
      "call": { "type": "tracker_action", "key": "local_flow.run", "params": { "flow": "run.worktrees.prepare" } },
      "output": { "local": { "branch": { "max_chars": 200 } } } },
    { "stage_id": "change", "title": "Make the change", "role": "developer", "kind": "work", "reads_stages": ["prepare"],
      "brief": { "fill": "Make the change on {prepare.branch}." } }
  ]
}
```

- `flow` is an id from the catalog, written out. The flow's own params stand next to it, so none of them is ever called `flow`.
- The call changes nothing that counts and may be tried again. It passes only with `action_outcome: done`; a "no" takes `denied`.
- It is only the `call` of a `bookkeeping` stage: not in `after`, and not with `for_each` on the stage itself.
- What it hands back stays on the computer. The stage's `output` has only `local`, with fields the flow hands back; a later stage
  then reads them as `{stage.field}`. Each field is one text, so it has `max_chars` and never
  `max_items`. The receipt has no place for them.

### `run.worktrees.prepare`

Makes the checkout of one repository. The later steps of the same run work in it. It hands back `repository`, `checkout_id` and `branch`.

- `repository` is the id of a repository of the project, never a path, URL or name. The client refuses any other value.
- **Left out**, in a flow that a `for_each` stage started for `target-N`, it is the `repository` field of that item, which only
  the client has.
- **Given**, it is exactly one `{stage.field}` that an earlier stage handed back, as for `environment_id` above.
- Left out without a target, there is no value. The checker refuses that in a flow without `tamma:subflow`, which no other can
  start, and where a `sub_flow` stage without `for_each` starts such a flow. No client can start a flow with `tamma:subflow` by itself.
- A loop may prepare several repositories, one each round. The later steps of a round work in the last one prepared.
- Asked again for the same repository, the client gives the checkout that is there. It removes the checkouts when the run
  that the person started ends, not when the flow that made them does.

The client must declare the capability `local_flows`, next to `calls_and_fill`, also when only a child flow has this call. It means
`run.worktrees.prepare`; a flow added later gets a capability of its own, and a run needs the ones of the flows it names.
Without it: `422 client_update_required`, no run is made, and the catalog leaves the flow out. The gateway holds back the step from a client that did not declare it, as for `pr_delivery`.

## The workflow catalog

`POST /internal/brain/v1/workflows/catalog`, signed like the other routes, lists the flows this client may start.
The request says what a start would say:

```json
{ "caller": { "tenant_id": "tenant-1", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "protocol_version": "v2", "capabilities": ["for_each", "calls_and_fill"] }
```

```json
{ "pack_version": "tamma-elsa@1.0.0",
  "workflows": [ { "id": "sample-tidy", "title": "Tidy up", "workflow_version": "sample-tidy@3",
                   "delivers_changes": true, "roles": ["architect", "developer"], "available": true } ] }
```

- The list is sorted by `id`. The cell decides with the code a start uses, so a flow this client could not start is left
  out: one that only other flows start, one for the other pool, one without a version this engine can run, and one that
  needs a protocol version or a capability the client did not send, also when only a child flow needs it. For `requirements_settled_by`
  an older version is listed instead, when there is one.
- A flow with `"enabled": false` in the index , or that starts such a flow at any depth, is listed with `"available": false`. Its start answers `409 WORKFLOW.NOT_AVAILABLE`.
- `workflow_version` and `pack_version` are what the answer to a start says. `roles` has each role once, in stage order.
- `delivers_changes` is `true` when a stage of the flow, or of a flow it starts at any depth, lands code in the repository:
  a call, `action_key`, non-gate `human_approval_action`, or allowed tool that commits, pushes, pulls or syncs a branch
  (including a non-gate provider-turn stage with id `sync`), opens or merges a pull request, creates a repository,
  publishes a release from the repository, rewrites repository history, or applies repository hygiene (or any name unknown to
  the engine's lists). Reading, web, editing files in the worktree only, tests, gates, a shell by itself, actions outside the
  repository (tracker, messages, documents, deploys, infrastructure, databases, secrets), and `next_flow` do not count.
- Nothing about stages, briefs, limits, routes or reasons is in the answer. A cell without flows answers `503`
  with `{"error": "flow_unavailable"}` and nothing more.
- The answer to a start has the same `delivers_changes`, also when the start is sent again. Other answers do not have it.

## Callers

- **Sub-workflows**: a flow lists the flows it starts in `requires.flows`, by id with a version
  range. A flow it only offers (`next_flow`) is listed there too, but is not a call. The manifest lists, for every version, what it `calls` and which versions it is
  `called_by`.
- **Desktop shared flows** (repo discovery, worktrees, delivery) run on the Desktop. Brain flows
  call the ones in the activity catalog by id, with `local_flow.run`. For anything else a step asks the Desktop for an exact call (`git_action`,
  `forge_action`, `hygiene_action`, `project_probe`, `tracker_action`), and the Desktop maps that to its own code.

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
