# tamma-brain cell bridge (`/internal/brain/v1/*`)

`Tamma.ElsaServer` can run as an **Elsa cell** behind the tamma-brain gateway. The gateway
owns client auth, entitlement, rate limits and run tokens. The cell runs the workflows and
answers one signed internal hop. Clients never reach a cell.

The wire contract is defined by tamma-brain (`docs/CELL-ARCHITECTURE.md`,
`crates/tamma-brain-protocol/src/v1.rs`, `schemas/v1/internal_cell_*.json`). This side
matches it byte for byte; `BrainCellWireFormatTests` pins that with Rust-generated fixtures
and the published schemas.

## Configuration

| Variable | Meaning |
|---|---|
| `CELL_POOL` | `desktop` or `saas`. The one pool this cell serves. |
| `CELL_ID` | This cell's id, unique across both pools (`[A-Za-z0-9-_.:]`, ≤ 128). |
| `TAMMA_BRAIN_CELL_KEY` | base64url HMAC-SHA256 key of this pool, ≥ 32 bytes. Each pool has its own key. |
| `TAMMA_BRAIN_CELL_ENABLED` | Default: on when a key is set, off otherwise. |
| `TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS` | Signature freshness window. Default 30. |
| `TAMMA_BRAIN_PACK_VERSION` | Pack version stamped on new runs. Default `tamma-elsa@1.0.0`. |
| `TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS` | Desktop pool only. Delete a run's data this many hours after its last update. Default 48. Integer 1–8760. |
| `TAMMA_BRAIN_CELL_RETENTION_SWEEP_MINUTES` | Desktop pool only. Minutes between retention sweeps. Default 60. Integer 1–1440. |

The same values can be set under the `BrainCell` config section (`Pool`, `CellId`, `Key`,
`Enabled`, `MaxSkewSeconds`, `PackVersion`, `RunRetentionHours`, `RetentionSweepMinutes`);
env vars win. Without a key the routes are not
mapped (404) and the server boots as before. Enabled with a bad pool, id or key fails at
startup.

The cell must listen on the internal network only. The public nginx template hard-blocks
`/internal/` as defense in depth.

## Request checks

Every POST goes through `BrainCellAuthFilter`, in this order:

1. Body larger than 256 KiB → `413`.
2. `X-Tamma-Pool` ≠ `CELL_POOL` or `X-Tamma-Cell-Id` ≠ `CELL_ID` → `403`.
3. `|now − X-Tamma-Brain-Ts| > 30 s`, or the constant-time HMAC check fails → `401`.
   The signed string is
   `tamma-brain-cell:v1\n{METHOD}\n{PATH}\n{TS}\n{POOL}\n{CELL_ID}\n{TENANT_ID}\n{hex sha256(body)}\n`.
4. Body `caller.pool` ≠ `CELL_POOL` or `caller.tenant_id` ≠ `X-Tamma-Tenant-Id` → `400`.

Keys, signatures and bodies are never logged.

Replays inside the 30 s window are harmless: `start` is idempotent per (pool, tenant,
`run_id`) and answers the run's current step instead of creating a second instance, and
`next-step` resumes only when its call deletes the stored bookmark row (a missing row is `409`).

## Endpoints

| Route | Does |
|---|---|
| `POST /internal/brain/v1/workflows/start` | Starts a workflow instance and runs it to its first step. Answers `execute`. |
| `POST /internal/brain/v1/workflows/next-step` | Resumes the instance's bookmark with the client's receipt (and verified child results at fan-in). |
| `POST /internal/brain/v1/workflows/evaluate` | Deterministic ambiguity / plan critique / gate scoring. |
| `POST /internal/brain/v1/orc/decide` | Deterministic role, tier and provider choice (cross-provider review). |
| `GET /internal/brain/v1/health` | Pool, cell id, pack version. Unsigned. |

Status codes the gateway maps: `404` unknown workflow or instance (another tenant's instance
is also `404`), `409` stale bookmark / wrong stage / fan-in mismatch / duplicate delivery,
`400` bad body, `500` a faulted instance.

## Workflows

| Brain workflow id | Elsa workflow | Notes |
|---|---|---|
| `desktop-issue-cycle` | `DesktopIssueCycleWorkflow` | `plan → implement → verify ⇄ repair → review → complete` |
| `desktop-subtask` | `DesktopSubtaskWorkflow` | Child only. `implement → verify ⇄ repair → complete` |

Label an issue `fanout`, `epic` or `fanout:N` (2–8) to fan the implement stage out to N
`desktop-subtask` children. Each stage retries while its budget lasts, then escalates.
`Blocked` escalates at once; more than 40 steps halts. The rules live in
`DesktopCyclePolicy`.

## Data retention (Desktop pool)

The privacy policy promises that Tamma AI run data is kept for 48 hours. In a Desktop-pool
cell, `DesktopCellRetentionService` enforces that:

- Every `RetentionSweepMinutes` (default 60) it finds `desktop-issue-cycle` and
  `desktop-subtask` instances last updated more than `RunRetentionHours` (default 48) ago.
- A run is the root plus its fan-out children (they share the run's correlation id). A run is
  deleted only when every instance in it is past the window, so a parent waiting at fan-in is
  kept while a child is still moving. Running and suspended runs are included: a run that has
  not moved for 48 hours is abandoned. (The longest human wait is 24 hours, so a live wait is
  never cut short.)
- Deletion uses Elsa's `IWorkflowInstanceManager.BulkDeleteAsync`. Elsa then deletes each
  instance's bookmarks, activity execution records and workflow execution log records. The
  issue text, tenant and seat ids, step mailbox and event ledger are instance properties, so
  they go with the instance.
- Work is bounded: up to 50 batches of 100 candidates per sweep. Logs carry counts only.
  Meter `Tamma.BrainCell.Retention` counts deleted instances, sweeps and failed sweeps.

SaaS-pool cells and servers without the bridge do not register the service.

## How a step waits

`WaitForDesktopStepActivity` writes the step into the instance's step mailbox (a workflow
property) and creates a bookmark. The instance is suspended and persisted: no thread is held.
`next-step` checks the tenant, the bookmark token and the stage, claims the bookmark in the
bookmark store (so a duplicate delivery cannot advance the run twice), and resumes it. The
token returned to the gateway is the Elsa bookmark id; a finished run returns `done:{instance}`.

Children are started by the bridge at fan-out with the parent as their Elsa parent and the
parent's pinned workflow and pack versions. At fan-in the bridge checks that the reported
children are exactly the parent's, are finished, and that each reported outcome matches the
child's own result.
