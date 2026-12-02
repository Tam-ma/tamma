# The brain cell model

Tamma Desktop runs the work on the user's computer. A **brain cell** decides what the next piece of work is. The cell is the Elsa server (`Tamma.ElsaServer`) running in Desktop mode: it hosts only the signed bridge and the two Desktop workflows (`apps/tamma-elsa/src/Tamma.ElsaServer/Program.cs:170`).

## One step at a time

1. The client starts a run. The cell creates a [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) instance and answers with the first **step**.
2. The computer runs the step: it calls a model, edits files, runs the build and tests, and commits.
3. The computer posts a **receipt** for that step.
4. The cell applies the receipt to the cycle and answers with the next step, a fan-out, or a final decision.

The cell never runs code or calls a model for a step. Between calls the workflow is suspended on an Elsa bookmark with its state in the database; nothing is held in memory.

## What a step contains

Built by `DesktopCyclePolicy.StepFor` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs:153`):

- `stage_id`: `plan`, `implement`, `verify`, `repair` or `review`
- `role` and `recommended_tier` (for example planner on a frontier model)
- `brief`: the goal, the issue text, and on a retry the previous notes
- `acceptance_checks`: what the result must satisfy
- `exact_calls`: the calls to make (a provider turn with an allowed tool list and turn limit, a git commit, or a verify gate)
- `max_retries`

## What a receipt contains

A receipt (`StepReceipt`, `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellDtos.cs:116`) has a `status` (`succeeded`, `needs_revision`, `blocked`, `failed`), the gate flags `tests_passed`, `lint_passed`, `review_approved`, short `notes`, and document summaries (kind, SHA-256, byte length, summary). It carries no file contents. The cell routes on the status and flags and quotes the notes into a retry brief.

## The endpoints

All under `/internal/brain/v1` (`apps/tamma-elsa/src/Tamma.ElsaServer/Endpoints/BrainCellEndpoints.cs:106`). They exist only when the cell is enabled (`BrainCell` config, or `TAMMA_BRAIN_CELL_ENABLED` / `TAMMA_BRAIN_CELL_KEY`).

| Route | What it does |
|-------|--------------|
| `GET /health` | Readiness: pool, cell id, pack and protocol version |
| `POST /workflows/start` | Start a run and return its first step. Repeating a start with the same run id returns the current step instead of a second run. |
| `POST /workflows/next-step` | Deliver a receipt (and, at fan-in, the children's results) and get the next directive |
| `POST /workflows/evaluate` | Score ambiguity, a plan or a gate from the issue and a receipt. Deterministic, no model calls. |
| `POST /orc/decide` | Pick a provider and tier for the waiting step from the offered providers and budget. A review step avoids the provider that did the work when another is healthy. |

Every POST is signed by the gateway: body size cap, pool and cell headers, timestamp, and an HMAC over the body. A request about an instance owned by another tenant gets 404. A receipt must name the current bookmark token and stage, else 409.

## Directives the client can get

| Decision | Meaning |
|----------|---------|
| `execute` | Run this step |
| `spawn_sub_workflows` | Run these child steps (fan-out); report all of them at fan-in |
| `complete` | The issue is done |
| `escalate` | A person must look at it; includes the stage and reason |
| `halt` | Stopped, for example after 40 steps |

## Related

- [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) and [Desktop Subtask](Workflow-Desktop-Subtask): the rules for each stage
- [Planned workflows](Planned-Workflows): Desktop workflows being designed
