# The brain cell model

Tamma Desktop runs the work on the user's computer. A **brain cell** decides what the next piece of work is. The cell is the Elsa server (`Tamma.ElsaServer`) running in Desktop mode: it hosts only the signed bridge and the two Desktop workflows (`apps/tamma-elsa/src/Tamma.ElsaServer/Program.cs:170`).

## One step at a time

1. The client starts a run. The cell creates a [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) instance and answers with the first **step**.
2. The computer runs the step: it calls a model, edits files, runs the build and tests, and commits.
3. The computer posts a **receipt** for that step.
4. The cell applies the receipt to the cycle and answers with the next step, a fan-out, or a final decision.

The cell never runs code or calls a model for a step. Between calls the workflow is suspended on an Elsa bookmark with its state in the database; nothing is held in memory.

## What a step contains

Built by `DesktopCyclePolicy.StepFor` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs:255`):

- `stage_id`: `plan`, `implement`, `verify`, `repair`, `review`, or a v2 delivery stage (`push`, `open_pull_request`, `merge`)
- `role` and `recommended_tier` (for example planner on a frontier model)
- `brief`: the goal, the issue text, and on a retry the previous notes
- `acceptance_checks`: what the result must satisfy
- `exact_calls`: the calls to make (a provider turn with an allowed tool list and turn limit, a Git action, a verify gate, or `file_issue` for deferred review findings; see [The file_issue directive](File-Issue-Directive))
- `max_retries`

## What a receipt contains

A receipt (`StepReceipt`, `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellDtos.cs:116`) has a `status` (`succeeded`, `needs_revision`, `blocked`, `failed`), the gate flags `tests_passed`, `lint_passed`, `review_approved`, short `notes`, and document summaries (kind, SHA-256, byte length, summary). It carries document metadata and can include brief notes. In v2 a gated Git action can return an `action_outcome` of `done`, `needs_approval` or `denied`. The cell routes on the status and flags and quotes the notes into a retry brief.

## The endpoints

All under `/internal/brain/v1` (`apps/tamma-elsa/src/Tamma.ElsaServer/Endpoints/BrainCellEndpoints.cs:106`). They exist only when the cell is enabled (`BrainCell` config, or `TAMMA_BRAIN_CELL_ENABLED` / `TAMMA_BRAIN_CELL_KEY`).

| Route | What it does |
|-------|--------------|
| `GET /health` | Readiness: pool, cell id, pack and protocol version |
| `POST /workflows/start` | Start a run and return its first step. Repeating a start with the same run id returns the current step instead of a second run. |
| `POST /workflows/next-step` | Deliver a receipt (and, at fan-in, the children's results) and get the next directive |
| `POST /workflows/respond` | Submit a decision for an open v2 wait |
| `POST /workflows/events` | Read the run event ledger |
| `POST /workflows/active` | List the seat's unfinished runs and what each waits for, so a restarted app can pick them up. Filter by device, thread or project. |
| `POST /workflows/cancel` | End a run, root or fan-out child (owning seat only; anyone else gets 404). Cancelling a parent also ends its unfinished children. Repeating a cancel, or cancelling a run that already finished, answers how the run ended. |
| `POST /workflows/evaluate` | Score ambiguity, a plan or a gate from the issue and a receipt. Deterministic, no model calls. |
| `POST /orc/decide` | Pick a provider and tier for the waiting step from the offered providers and budget. A review step avoids the provider that did the work when another is healthy. |

Every POST is signed by the gateway: body size cap, pool and cell headers, timestamp, and an HMAC over the body. A request about an instance owned by another tenant gets 404. A receipt must name the current bookmark token and stage, else 409.

## Directives the client can get

| Decision | Meaning |
|----------|---------|
| `execute` | Run this step |
| `spawn_sub_workflows` | Run these child steps (fan-out); report all of them at fan-in |
| `await_children` | Wait for outstanding child results |
| `await_human` | Resolve a plan decision, action approval or escalation. An escalation is also how a workflow asks the person when it is stuck (`retry` carries on, `abort` stops) |
| `complete` | The issue is done |
| `not_delivered` | The verified change has no delivery path under the current policy |
| `escalate` | The work ended unfinished; includes the stage and reason. On v2 roots this comes from the person choosing to stop at a question, not from a retry or step limit |
| `halt` | Stopped: cancelled by the person, or closed by the gateway after the suspension window. v1 clients also get it after the step cap |

## Brain flow files

Each [Desktop workflow](Workflows) is an Elsa 3 definition file, one per version. Each file declares
the cell engine it needs (`requires.engine: ">=N"`) and the sub-workflows it starts, with a version
range (`requires.flows`). Published versions never change: a fix, an addition or a contract change is
a new patch, minor or major version. A run stays on the version it started on.

**Where a cell gets them.** Definitions are kept in an internal repository, which deploys them to a
signed store. None are in the public repository or the cell image. The cell reads the store at startup
and every `TAMMA_BRAIN_FLOWS_REFRESH_MINUTES` (default 5). It reads through the
gateway's read-only relay (`TAMMA_BRAIN_FLOWS_RELAY_URL`) and signs each request with a key made for
that alone (`TAMMA_BRAIN_FLOWS_RELAY_KEY_ID` and `TAMMA_BRAIN_FLOWS_RELAY_KEY`), so it holds no storage
credential. Optional: `TAMMA_BRAIN_FLOWS_CHANNEL` (`production` or `staging`).

The cell checks the index's signature and number, each file's hash, and that the
definition is valid, names known steps and stays within the safety bounds. It keeps the last good set
in its own database, so a restart or a new run never waits for the network.

**When a check fails**, the cell carries on with its last good flows. The log says
`Brain flow store check failed` with a reason such as `bad_signature`, `wrong_hash` or
`store_unreachable`, and `GET /internal/brain/v1/manifest` shows the same reason in
`flow_store.last_failure`. A single bad version is skipped and the one before it is used. If a cell
has no valid version of a flow at all, starting it answers `503 flow_unavailable` with the reason.
If the endpoint or credential is not set, the cell logs which one and runs on its last good flows.

**A cell with no flows at all** still starts. `GET /internal/brain/v1/health` answers `503` with
`ready: false` and the reason (such as `store_not_configured`), and every start is refused with the same
reason. Once the cell has flows, `/health` is `200` and `flows.seq` is the number of the flow set it runs.

`flows/brain/catalog/activity-catalog.json` lists the steps a flow can use (inputs, outputs, outcomes
and the safety bounds the cell enforces) and the engine versions. `GET /internal/brain/v1/manifest`
lists the flow versions a cell has and where each is used. A run pinned to a flow version an older
cell cannot run is left suspended until a newer cell returns. See
`apps/tamma-elsa/flows/brain/README.md` for the full rules.

## Run retention

The Desktop pool sweeps run data every 30 minutes by default. A run becomes eligible for deletion after 46 hours without an update or 166 hours since it started, whichever comes first. A run that waits for a person without a deadline is kept until the person answers or cancels it; both limits then count from the answer. A run that waits for a pull request's checks is kept the same way until that wait ends; with a deadline, both limits count from that deadline. The retention service applies the cutoff to the root and its child instances together.

## Related

- [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle), [Desktop Coding](Workflow-Desktop-Coding) and [Desktop Subtask](Workflow-Desktop-Subtask): the rules for each stage
- [Planned workflows](Planned-Workflows): Desktop workflows being designed
