# Temporary-Error Retry with Backoff — Wire Contract (Part 1, Engine 27)

This document is the single source of truth for **Part 1** of temporary-error retry with durable backoff timers (`Tam-ma/tamma#912`, engine `27`). Part 1 automatically retries **pure reading AI steps only** (`provider_turn` with reading-only tools). Steps that edit, write, run `bash`, invoke catalog calls (`verify_gate`, `project_probe`, `local_flow.run`, git/forge/tracker/hygiene actions), have `after_calls`, or use Desktop-dispatched mutating stage names are never repeated automatically in Part 1 (external-effect checks live in Part 2 under a separate capability).

> **Rollout gate:** **No Desktop client may declare `"temporary_error_retry"` before all Part 2 gateway changes in `Tam-ma/tamma-brain` are live.** Today's gateway (`tamma-brain` `origin/main`) filters unknown capabilities at `/start`, omits capabilities for children, waiting parents, and `/continue`, and does not seal `"temporary_error_retry"` in `run_token`.

This contract is split into two distinct sections:
- **Part 1 — Works today** (implemented in the Elsa cell in this PR, plus the existing public gateway mechanics on `tamma-brain` `origin/main`), and
- **Part 2 — Must still be built in the gateway** (`Tam-ma/tamma-brain` changes required before any Desktop may declare `"temporary_error_retry"`).

Every JSON example in this file (both public gateway examples and internal cell examples) is parsed and validated by `TemporaryErrorRetryUnitTests.Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos`.

---

## Part 1 — Works Today (Cell + Existing Gateway Mechanics)

### 1.1 Public Gateway Routes (`/v1/workflows/*`) & Cell Capability Rules

Desktop talks **only** to the `tamma-brain` gateway under `/v1/workflows` and never sees `elsa_instance_id` or `bookmark_token`.

| Route | Request body | Status on `tamma-brain` `origin/main` |
|---|---|---|
| `POST /v1/workflows/start` | `workflow_id`, `issue`, optional `client_request_id` (1–128 chars), `protocol_version`, `run_context`, `capabilities[]` (must include `"optional_max_turns"`), `inputs`, `measured_failure` | Body `capabilities[]` and `X-Tamma-Client-Capabilities` are negotiated, then **filtered** by `tamma_brain_protocol::known_capabilities` (`backend.rs:3691`) — `"temporary_error_retry"` is dropped today (Part 2) |
| `POST /v1/workflows/next-step` | `run_token`, `step_seq`, `stage_id`, `receipt` (no `capabilities` field in body) | `X-Tamma-Client-Capabilities` is filtered by `capabilities_for_cell` (`backend.rs:1177`) — returns `None` for non-coding children and parents waiting on children (Part 2) |
| `POST /v1/workflows/respond` | `run_token`, `wait_id`, `choice`, optional `answered_by` (`"user"` \| `"auto"`), optional `answer`, or `resume_state`, optional `client_request_id` (no `capabilities` field in body) | Same `capabilities_for_cell` filter (`backend.rs:1177`) and `SEALED_STEP_CAPABILITIES` (`v1.rs:857`) lacks `"temporary_error_retry"` (Part 2) |
| `POST /v1/workflows/continue` | `{"run_id": "<uuid>"}` (root or subtask `run_id`) | `InternalCellContinueRequest` sends **no** `capabilities` field today (`backend.rs:4700`) (Part 2) |
| `POST /v1/workflows/cancel` | `run_token` | Always allowed even without `temporary_error_retry` |
| `POST /v1/workflows/active`, `/open`, `/events` | See Part 2 | Cell supports optional `capabilities` and never fails with `422`; gateway forwarding is still to be built (Part 2) |

- **Capability name:** `"temporary_error_retry"` (v2+ runs only; covers Part 1 only).
- **Fixed at start (cell rule):** A run is eligible **only** if `"temporary_error_retry"` reaches the cell on start (engine `>= 27`). Eligibility and `requires_engine >= 27` propagate to every child run in the tree. Runs started without it never opt in later.
- **Per-call check (cell rule):** Once a run is eligible, the cell checks `"temporary_error_retry"` on every `/start` replay, `/next-step`, `/respond`, and `/continue`. Calling without `"temporary_error_retry"` on an eligible run returns HTTP `422` (`client_update_required`) **before any state change** (including before cancelling a refusal child or accepting an old resume bookmark).
- **Answer author (`answered_by` on `POST /v1/workflows/respond`):** `"user"` marks a person's answer; `"auto"` marks the client Orchestrator's answer. `"auto"` is accepted only for an option with `"orchestrator": true` (never `"abort"`, and never on a person-only wait). Omitting `answered_by` never counts as a person.
- **Idempotent public `/start` (`client_request_id`):** Sending `POST /v1/workflows/start` again with the same `client_request_id` and identical request within 15 minutes replays the **original** `StartRunResponse` (`v1.rs:542-545`) with `X-Tamma-Idempotent-Replay: true` (it does not fetch the run's current state; use `/continue` for current state). Reusing the key with a different request returns `409 Conflict`.

### 1.2 Token Replacement vs 15-Minute Idempotency Replay & Late Results

1. **Initial step (`execute`):** Desktop holds `run_token` `T1` at `step_seq = N` and runs the reading-only step.
2. **Temporary failure (`wait_retry`):** Desktop posts `POST /v1/workflows/next-step` with `run_token = T1`, `step_seq = N`, and `receipt: { "status": "failed", "reason_code": "rate_limit", "retry_after_ms": 15000 }`.
   - The cell schedules a durable backoff timer and returns `wait_retry` (`stage_id`, `reason_code`, `retry_at_ms`, `attempt`, `max_attempts`).
   - **Before `/continue` is called:** Repeating the exact same `POST /v1/workflows/next-step` (`run_token = T1`, `step_seq = N`, identical receipt) within 15 minutes hits the gateway's idempotency cache (`routes.rs:1014`) and returns the cached response with `X-Tamma-Idempotent-Replay: true`. Sending a **different** receipt for `step_seq = N` returns `409 Conflict`.
3. **Token replacement on `POST /v1/workflows/continue`:**
   - Calling `POST /v1/workflows/continue` (`backend.rs:4830, 4850`) runs `head_renew` on the run (and `replace_below` on children below it), issuing a fresh `next.run_token` and **immediately replacing all earlier tokens**.
   - On `/next-step` (`routes.rs:1006`) and `/respond` (`routes.rs:1136`), `require_not_replaced(&claims)` runs **before** `st.idem.lookup`. Therefore, once `/continue` has replaced `T1` (or `T2`), there is **no** idempotent cache replay for the replaced token: any repeated `/next-step` or `/respond` carrying a replaced token returns **`409 Conflict` with `reason: "token_replaced"`** (`crates/tamma-brain-core/src/error.rs:20, 278`).
   - **Before the timer fires:** `/continue` returns `outcome: "continued"` with `next.decision.kind = "wait_retry"` (same `retry_at_ms`, never restarts the timer) and renewed `next.run_token` at `step_seq = N + 1`.
   - **After the timer fires:** The cell has created a new step bookmark (`execute`) and emitted `step.retry_ready`. `/continue` detects the new bookmark (`backend.rs:4732-4768`), advances `step_seq` to `N + 2`, seals `next.run_token = T3` with `step_seq = N + 2`, and returns `outcome: "continued"` with `next.decision.kind = "execute"`.
   - **If the wall-clock time limit passed while offline/restarting:** The timer stops retrying on wake, emits `step.retry_exhausted`, and `/continue` returns `await_human` (or `already_ended` if the flow escalated) — never `execute`.
4. **First report of an attempt counts (cell rule):**
   - Once an attempt is reported, no later report for that same attempt is reconciled.
   - If the first report was `succeeded` or `done`, the step is never handed out again (`409` on any later report).
   - If the first report was a temporary error, any later report reaching the cell for that same attempt gets **`409 retry_waiting`** before the timer wakes up and **`409 stale_bookmark`** after wake-up, changing nothing.

### 1.3 Which Steps Retry Automatically (Fixed Reading-Only AI List)

A step is automatically retried on a temporary error **only** when **all** of the following hold:
1. `stages[].safe_to_repeat` is not `false`.
2. `stage_id` is **not** in Desktop's special-dispatch stage list (`SafeStepRetryPolicy.ExcludedStageNames`, verified against `Tam-ma/tamma-desktop` `v0.1.78`):
   - `sync` (`crates/tammad/src/brain_exec.rs:2603, 3891`)
   - `triage.mark`, `triage.unmark`, `labels.write`, `split.create` (`crates/tammad/src/brain_exec.rs:2606, 3888`; `crates/tammad/src/brain_exec/triage.rs:226-229`; `crates/tamma-brain-client/src/triage.rs:141`)
3. The step has no top-level `action_key` and no `after_calls` (`after_calls` is absent or `0`; on the wire it is a whole-number count).
4. `exact_calls` is **non-empty** and **every** entry is a `provider_turn` whose `allowed_tools` is non-empty and contains **only** tools from the fixed set:
   `{ "read", "grep", "glob", "git_read", "forge_read", "tracker_read" }` — checked always, even when `read_only` is set (`edit`, `write`, `bash` are never allowed).
5. **No catalog calls are automatically retried:** `verify_gate`, `project_probe`, `local_flow.run`, `git_action`, `forge_action`, `tracker_action`, `hygiene_action`, and empty/unknown calls are **never** repeated automatically in Part 1.
6. **`stages[].safe_to_repeat` is `false` only:** `safe_to_repeat: true` is rejected on load (`"safe_to_repeat is false or left out"`).
7. **All other steps behave identically to today:** On every step outside the pure reading AI list above (mutating, cleanup, undo, finally, catalog calls, `repo.git`), every receipt — including `account_limit` — takes the exact same failure path, counters, routes, and questions as before (`step_failed` or `stage_failed`). `reason_code` and `retry_after_ms` are informational on the receipt and never alter a policy's route or counters.

### 1.4 Schedule & Time Limits (Engine 27)

| Spec Field (flow-level or per-stage override) | Default | Bounds |
|---|---|---|
| `retry_backoff_seconds` (`int[]`) | `[10, 30, 60, 180, 300]` (`580 s` sum) | `0..10` entries; each `1..3600 s`; **total pause sum `<= 3600 s`** (`[]` disables backoff retries) |
| `retry_time_limit_seconds` (`int`) | `max(1200, sum(retry_backoff_seconds))` | `1..7200 s`; when both set, must be `>= sum(retry_backoff_seconds)` |
| `stages[].safe_to_repeat` (`bool`) | omitted | `false` only (forbids automatic retry); `true` is rejected on load |

The wall-clock deadline (`first_failure_at_ms + retry_time_limit_seconds * 1000`) starts on the first failure, counts work, pauses, and downtime, and is enforced before every pause and on every timer wake.

### 1.5 Closed `receipt.reason_code` Set, `retry_after_ms`, and `account_limit`

- **Temporary (5 codes, ONLY when `status == "failed"`, not `done`, and no failed check/refusal/denied call):** `network`, `timeout`, `server_error`, `busy`, `rate_limit`.
- **Lasting (7 codes):** `account_limit`, `tool_missing`, `step_failed`, `action_denied`, `approval_missing`, `check_failed`, `wrong_result`. (No synonyms; Desktop translates locally. Existing catalog fill/prompt codes stay unchanged on catalog flows.)
- **`receipt.retry_after_ms`:** Non-negative integer ms, allowed **only** on temporary failures (`status: "failed"` + one of the 5 temporary codes); rejected with `400 invalid_receipt` otherwise.
- **Cell-only wait reasons** (rejected on receipts with `400 invalid_reason_code`): `temporary_error`, `retry_after_exceeds_window`.
- **`account_limit` (held back in `WaitForDesktopStepActivity` ONLY on pure reading AI steps where `SafeStepRetryPolicy.IsSafeToRepeat` is true, including subtasks):**
  - Means **all** usable accounts are exhausted (Desktop switches accounts and retries locally before reporting it, `crates/tamma-providers/src/hub.rs:10077`).
  - On **pure reading AI steps**, the receipt is held back inside `WaitForDesktopStepActivity` so **no policy counters, budgets (`max_steps`), `PendingEnd`, undo stage, commit marker, or subtask state are touched**. The step stays open in `await_human` (`kind: "escalation"`, `reason_code: "account_limit"`, `expires_at_ms: 0`) with choices `retry` and `abort` — visible on `/active`, `/open`, and `/continue` (including for subtasks), and answered via `POST /v1/workflows/respond` with `answered_by` (`"user"` or `"auto"` when `"orchestrator": true`). Repeated public `POST /v1/workflows/start` with the same `client_request_id` replays the original `StartRunResponse` rather than returning the current wait.
  - **On every other step** (mutating, cleanup, undo, finally, catalog calls, `repo.git`), `account_limit` is **not** held back: the receipt completes the step and takes the exact same failure path and question as today (`step_failed` or `stage_failed`). `done_actions` and `open_actions` on `/v1/workflows/cancel` and `/v1/workflows/open/cancel` behave identically to before (no extra held-receipt action tracking).
  - **Automatic retry budget across changing reasons:** For an unresolved reading step, the cell allows at most **one** automatic `retry` across all temporary-retry lasting wait reasons (`account_limit`, `temporary_error`, `retry_after_exceeds_window`). After one automatic retry on any of these reasons, further failures on that step — even with a different reason — are person-only (`orchestrator` omitted) until a person's answer (`answered_by: "user"`) or a succeeded step resets the budget.
  - **`retry`** re-emits the exact same reading step (same stage, same brief, new bookmark token). **`abort`** runs the flow's existing person-abort path and cleanup (e.g., Triage `WriteLabels`→`Unmark`, Catalog `undo`→`finally`, subtask `escalated`) without retrying the step or asking a second question.

### 1.6 Going Back to an Older Desktop (Downgrade / Second Computer)

If a seat switches to an older Desktop that does not declare `temporary_error_retry`, drive calls (`/start` replay, `/next-step`, `/respond`, `/continue`) return `422` (`client_update_required`) before changing anything, while `/cancel` still works. Read-only views never return `422`: the cell projects a `retry_wait` run as `waiting_for: "step"` (omitting `decision`), projects retry-only reason codes (`account_limit`, `temporary_error`, `retry_after_exceeds_window`) on waits and events to `stage_failed` (catalog) or `step_failed` (coded), and omits `step.retry_scheduled`, `step.retry_ready`, and `step.retry_exhausted` from `/events`. Because Part 1 automatically retries only pure reading AI steps, even if an older or resumed Desktop ends up running a reading step once more after wake-up, doing so is harmless and the first accepted report counts.

### 1.7 Run Events

- `step.retry_scheduled` (`stage_id`, `reason_code`)
- `step.retry_ready` (`stage_id`)
- `step.retry_exhausted` (`stage_id`, `reason_code`)

---

## Part 2 — Must Still Be Built in the Gateway (`Tam-ma/tamma-brain`)

The following items are **not** yet implemented on `tamma-brain` `origin/main` and **must all be live in the gateway before any Desktop client declares `"temporary_error_retry"`**:

1. **Allow and forward `"temporary_error_retry"` on `/start`, `/next-step`, `/respond`, and `/continue`, and seal it in `run_token`:**
   - Today `POST /v1/workflows/start` filters capabilities through `tamma_brain_protocol::known_capabilities` (`backend.rs:3691`), dropping `"temporary_error_retry"`.
   - Today `capabilities_for_cell` (`backend.rs:1177`) returns `None` for non-coding child runs and for parents waiting on children, so `/next-step` and `/respond` do not pass `"temporary_error_retry"` for those runs.
   - Today `POST /v1/workflows/continue` builds `InternalCellContinueRequest` with **no** `capabilities` field at all (`backend.rs:4700`).
   - Today `SEALED_STEP_CAPABILITIES` (`v1.rs:857`) contains only `read_only_steps`, `pr_delivery`, `preview_teardown`, and `local_flows` — it does not include `"temporary_error_retry"`.
   - **To build:** Register `"temporary_error_retry"` in `known_capabilities`, append it to `SEALED_STEP_CAPABILITIES` (preserving existing bit order), forward it on `/start`, `/next-step`, `/respond` (including children and waiting parents), and add `capabilities` forwarding on `InternalCellContinueRequest`.
2. **Forward `X-Tamma-Client-Capabilities` on read endpoints (`/active`, `/open`, `/events`):**
   - Today `open_runs` (`routes.rs:1409-1424`, `backend.rs:4472-4482`) and `events` (`backend.rs:4262-4275`) do not read or forward `X-Tamma-Client-Capabilities`, and `active` (`routes.rs:1400`, `backend.rs:4388-4402`) reads headers locally (`disputes`) without sending `capabilities` in `InternalCellActiveRequest`.
   - **To build:** Parse `X-Tamma-Client-Capabilities` on `/v1/workflows/active`, `/v1/workflows/open`, and `/v1/workflows/events` and forward it to the cell (body `capabilities` and/or `X-Tamma-Client-Capabilities` header) so capable clients see `waiting_for: "retry_wait"`, `decision: wait_retry`, retry-specific reason codes, and `step.retry_*` events while older clients receive the downgraded view without `422`.
3. **Protocol decoding for Part 1 wire shapes (`tamma-brain-protocol`):**
   - Add `Decision::WaitRetry` (`stage_id`, `reason_code`, `retry_at_ms`, `attempt`, `max_attempts`), `waiting_for: "retry_wait"`, `409 retry_waiting`, `step.retry_scheduled` / `step.retry_ready` / `step.retry_exhausted`, `receipt.retry_after_ms`, and the 12 closed `receipt.reason_code` values (keeping `temporary_error_retry` gated on capability).
4. **Child token fields on `public_child_states` (`backend.rs:444-456`):**
   - Today `public_child_states` constructs `ChildState::new(id, s.state, s.target)` and strips all other fields returned by the cell.
   - When a child is parked in `retry_wait`, the cell returns `child_states[]` with `child_run_id` (internal instance id), `state`, `target`, `waiting_for: "retry_wait"`, `bookmark_token` (raw Elsa bookmark), and `decision` (`wait_retry`).
   - **To build:** Map `child_run_id` to the child's public UUID, preserve `waiting_for` and `decision`, and seal `bookmark_token` into a public child `run_token` field (with the child's own `run_id`, `elsa_instance_id`, `step_seq`, sealed `capabilities`, and `bookmark_token`) — never exposing `bookmark_token` or `elsa_instance_id` to Desktop.
5. **When a new token replaces the old one, and what a repeated request gets then:**
   - Today `POST /v1/workflows/continue` unconditionally calls `head_renew` (`backend.rs:4830`) on the target run and every child in `children[]`, plus `replace_below` (`backend.rs:4850`) on children below it, and `require_not_replaced` (`routes.rs:1006, 1136`) runs **before** the 15-minute idempotency cache lookup (`routes.rs:1014`).
   - **To build / align:**
     - Any `/next-step` or `/respond` carrying a token replaced by `/continue` receives **`409 Conflict` with `reason: "token_replaced"`** (`error.rs:20, 278`) rather than a 15-minute cache replay; document and test this on both root and child `wait_retry` polling.
     - When `public_child_states` seals a new child `run_token` for a child in `retry_wait` during a parent `/continue`, call `head_renew` on that child (consistent with `children[]` at `backend.rs:4843-4848`) so stale child tokens return `409` with `reason: "token_replaced"`, or leave child token renewal to direct `POST /v1/workflows/continue { "run_id": "<child_run_id>" }` calls.

---

## Part 3 — Validated Wire JSON Examples

### 3.1 Public Gateway Examples (`/v1/workflows/*`)

#### `POST /v1/workflows/start` (request)

<!-- example:public_start_request -->
```json
{
  "workflow_id": "sample-temp-retry",
  "issue": { "title": "Inspect cache key", "summary": "", "labels": [] },
  "client_request_id": "req-start-001",
  "protocol_version": "v2",
  "run_context": { "device_id": "dev-1", "thread_id": "thread-1", "origin": "chat" },
  "capabilities": ["optional_max_turns", "calls_and_fill", "temporary_error_retry"]
}
```

#### `POST /v1/workflows/next-step` (request — capabilities sent via `X-Tamma-Client-Capabilities` header)

<!-- example:public_next_step_request -->
```json
{
  "run_token": "tok_step_1_opaque",
  "step_seq": 1,
  "stage_id": "scan",
  "receipt": {
    "status": "failed",
    "reason_code": "rate_limit",
    "retry_after_ms": 15000,
    "executed_role": "architect"
  }
}
```

#### `POST /v1/workflows/next-step` (response — `wait_retry`)

<!-- example:public_next_step_wait_retry_response -->
```json
{
  "protocol_version": "v2",
  "run_token": "tok_retry_wait_2_opaque",
  "decision": {
    "kind": "wait_retry",
    "body": {
      "stage_id": "scan",
      "reason_code": "rate_limit",
      "retry_at_ms": 1766718000000,
      "attempt": 1,
      "max_attempts": 5
    }
  }
}
```

#### `POST /v1/workflows/continue` (request & response — `outcome: "continued"` with `next.decision` and renewed `next.run_token`)

<!-- example:public_continue_request -->
```json
{
  "run_id": "11111111-2222-3333-4444-555555555555"
}
```

<!-- example:public_continue_wait_retry_response -->
```json
{
  "protocol_version": "v2",
  "run_id": "11111111-2222-3333-4444-555555555555",
  "outcome": "continued",
  "next": {
    "protocol_version": "v2",
    "run_token": "tok_retry_wait_2_renewed",
    "decision": {
      "kind": "wait_retry",
      "body": {
        "stage_id": "scan",
        "reason_code": "rate_limit",
        "retry_at_ms": 1766718000000,
        "attempt": 1,
        "max_attempts": 5
      }
    }
  }
}
```

### 3.2 Internal Gateway `<->` Cell Messages (`/internal/brain/v1/workflows/*`)

Between `tamma-brain` and the Elsa cell, the gateway forwards `elsa_instance_id`, `bookmark_token`, `caller`, and `capabilities[]` (and/or `X-Tamma-Client-Capabilities`). The cell returns raw `bookmark_token` values (including `child_states[].bookmark_token` for waiting children), which the gateway seals into public `run_token` values before replying to Desktop.

<!-- example:next_step_temporary_failure -->
```json
{
  "run_id": "run-123",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-1",
  "bookmark_token": "bm-step-1",
  "step_seq": 1,
  "stage_id": "scan",
  "receipt": {
    "status": "failed",
    "reason_code": "rate_limit",
    "retry_after_ms": 15000,
    "executed_role": "architect"
  },
  "capabilities": ["optional_max_turns", "calls_and_fill", "temporary_error_retry"]
}
```

<!-- example:decision_wait_retry -->
```json
{
  "kind": "wait_retry",
  "body": {
    "stage_id": "scan",
    "reason_code": "rate_limit",
    "retry_at_ms": 1766718000000,
    "attempt": 1,
    "max_attempts": 5
  }
}
```

<!-- example:decision_await_human_account_limit -->
```json
{
  "kind": "await_human",
  "body": {
    "wait_id": "wait-scan-account-limit-1",
    "stage_id": "scan",
    "kind": "escalation",
    "purpose": "technical_stop",
    "reason_code": "account_limit",
    "question": "All usable accounts for the scan step hit their account limit. Restore or add an account and retry, or stop?",
    "options": [
      { "id": "retry", "label": "Retry this step", "orchestrator": true },
      { "id": "abort", "label": "Stop this work" }
    ],
    "expires_at_ms": 0
  }
}
```

<!-- example:child_state_retry_wait -->
```json
{
  "child_run_id": "child-inst-1",
  "state": "running",
  "waiting_for": "retry_wait",
  "bookmark_token": "bm-child-retry-1",
  "decision": {
    "kind": "wait_retry",
    "body": {
      "stage_id": "scan",
      "reason_code": "timeout",
      "retry_at_ms": 1766718000000,
      "attempt": 1,
      "max_attempts": 5
    }
  }
}
```

<!-- example:event_retry_scheduled -->
```json
{
  "seq": 4,
  "at_ms": 1766717985000,
  "kind": "step.retry_scheduled",
  "stage_id": "scan",
  "reason_code": "rate_limit"
}
```
