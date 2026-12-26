# Temporary-Error Retry with Backoff — Wire Contract (Part 1, Engine 27)

This document is the single source of truth for **Part 1** of temporary-error retry with durable backoff timers (`Tam-ma/tamma#912`, engine `27`). Part 1 automatically retries **reading-only steps only**. Steps that write, edit, run `bash`, push, or have empty/unknown calls are never repeated automatically in Part 1 (external-effect checks live in Part 2 under a separate capability).

Every JSON example in this file (both public gateway examples and internal cell examples) is parsed and validated by `TemporaryErrorRetryUnitTests.Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos`.

---

## 1. What Desktop Sees at the Gateway (`/v1/workflows/*`)

Desktop talks **only** to the `tamma-brain` gateway under `/v1/workflows` and never sees `elsa_instance_id` or `bookmark_token`.

### Endpoints & Where Capabilities Go

| Route | Request body | Capabilities |
|---|---|---|
| `POST /v1/workflows/start` | `workflow_id`, `issue`, optional `client_request_id` (1–128 chars), `protocol_version`, `run_context`, `capabilities[]`, `inputs`, `measured_failure` | Body `capabilities[]` and/or `X-Tamma-Client-Capabilities` header(s) (merged by gateway `negotiate`) |
| `POST /v1/workflows/next-step` | `run_token`, `step_seq`, `stage_id`, `receipt` (no `capabilities` field in body) | `X-Tamma-Client-Capabilities` header(s) only |
| `POST /v1/workflows/respond` | `run_token`, `wait_id` / `choice` / `resume_state`, optional `client_request_id` (no `capabilities` field in body) | `X-Tamma-Client-Capabilities` header(s) only |
| `POST /v1/workflows/continue` | `{"run_id": "<uuid>"}` (root or subtask `run_id`) | `X-Tamma-Client-Capabilities` header(s) only |
| `POST /v1/workflows/active` | `device_id`, `thread_id`, `project_id` | `X-Tamma-Client-Capabilities` header(s) only |
| `POST /v1/workflows/open` | optional `after` | Read-only; never fails with `422` without `temporary_error_retry` |
| `POST /v1/workflows/events` | `run_token`, optional `after_seq` | Read-only; never fails with `422` without `temporary_error_retry` |
| `POST /v1/workflows/cancel` | `run_token` | Always allowed even without `temporary_error_retry` |

- **Capability name:** `"temporary_error_retry"` (v2+ runs only; covers Part 1 only).
- **Fixed at start:** A run is eligible **only** if `"temporary_error_retry"` is declared on `POST /v1/workflows/start` (on an engine `>= 27` cell). Eligibility and `requires_engine >= 27` propagate to every child run in the tree. Runs started without it never opt in later.
- **Sealed on every subsequent call:** The gateway seals declared capabilities into `run_token` and checks `X-Tamma-Client-Capabilities` on every `/next-step`, `/respond`, and `/continue`. Calling without `"temporary_error_retry"` on an eligible run returns HTTP `422` (`client_update_required`) **before any state change**.
- **Idempotent start (`client_request_id`):** Sending `POST /v1/workflows/start` again with the same `client_request_id` and identical request within 15 minutes returns the cached `StartRunResponse` with header `X-Tamma-Idempotent-Replay: true`; reusing the key with a different request returns `409 Conflict`.

### Token & `step_seq` Lifecycle, Polling, and 15-Minute Replay

1. **Initial step (`execute`):** Desktop holds `run_token` `T1` at `step_seq = N` and runs the reading-only step.
2. **Temporary failure (`wait_retry`):** Desktop posts `POST /v1/workflows/next-step` with `run_token = T1`, `step_seq = N`, and `receipt: { "status": "failed", "reason_code": "rate_limit", "retry_after_ms": 15000 }`.
   - The gateway returns `200 OK` with a new `run_token = T2` (at `step_seq = N + 1`, sealed to the timer bookmark) and `decision`:
     `{ "kind": "wait_retry", "body": { "stage_id", "reason_code", "retry_at_ms", "attempt", "max_attempts" } }`.
3. **Polling with `POST /v1/workflows/continue`:** Desktop sleeps until `retry_at_ms` (or polls at a bounded interval) and calls `POST /v1/workflows/continue` with `{"run_id": "<uuid>"}` and header `X-Tamma-Client-Capabilities`:
   - **Before the timer fires:** Returns `outcome: "continued"` with `next.decision.kind = "wait_retry"` (same `retry_at_ms`, never restarts the timer) and renewed `next.run_token` at `step_seq = N + 1`.
   - **After the timer fires:** The cell has created a new step bookmark (`execute`) and emitted `step.retry_ready`. The gateway sees the bookmark changed, advances `step_seq` to `N + 2`, seals `next.run_token = T3` with `step_seq = N + 2`, and returns `outcome: "continued"` with `next.decision.kind = "execute"` (`next.decision.body.step_seq == N + 2`). Desktop executes the step and posts `POST /v1/workflows/next-step` using `run_token = T3` and `step_seq = N + 2`.
   - **If the wall-clock time limit passed while offline/restarting:** The timer stops retrying on wake, emits `step.retry_exhausted`, and `/v1/workflows/continue` returns `outcome: "continued"` with the resulting `await_human` (or `outcome: "already_ended"` if the flow escalated) — never `execute`.
4. **Gateway 15-minute idempotency replay & late results:**
   - The gateway caches each `POST /v1/workflows/next-step` answer by `(run_id, step_seq, Op::NextStep)` and request fingerprint for **15 minutes** (`15 * 60_000` ms).
   - **During AND after the backoff wait (within 15 minutes):** Replaying the exact same `POST /v1/workflows/next-step` (same `run_token`, `step_seq = N`, and identical receipt) returns the cached `wait_retry` response with header `X-Tamma-Idempotent-Replay: true` — even after the timer has already fired or `T1` expired. Reusing `step_seq = N` with a **different** receipt returns `409 Conflict`.
   - **First report of an attempt counts:** Once an attempt is reported, no later report for that same attempt is reconciled:
     - If the first report was `succeeded` or `done`, the step is never handed out again (`409` on any later report).
     - If the first report was a temporary error, a later report for that same attempt (once past the 15-minute gateway cache or with a different receipt) receives **`409 retry_waiting`** before the timer wakes up and **`409 stale_bookmark`** (or gateway `409` stale step) after wake-up, changing nothing.
5. **Getting a subtask's (child's) token again:**
   - **Directly by child `run_id`:** Call `POST /v1/workflows/continue` with `{"run_id": "<child_run_id>"}` and header `X-Tamma-Client-Capabilities`. The gateway keeps a `head` for every child run and returns `outcome: "continued"` with the child's fresh `next.run_token` and `next.decision` (`wait_retry`, `execute`, or `await_human`).
   - **Via the parent `run_id`:** Call `POST /v1/workflows/continue` with `{"run_id": "<parent_run_id>"}`. `next.decision` is `spawn_sub_workflows`, carrying `children[]` (with fresh `child_run_token` for every child currently at `execute`) and `child_states[]` (listing unfinished children; Desktop can then call `POST /v1/workflows/continue` with any waiting child's `child_run_id` to obtain its current `next.run_token` and `next.decision`, or use the child token translated by the gateway).

### Going Back to an Older Desktop (Downgrade / Second Computer)

If a seat switches to an older Desktop that does not declare `temporary_error_retry`, mutating and drive calls (`/v1/workflows/start` replay, `/next-step`, `/respond`, `/continue`) return `422` (`client_update_required`) before changing anything, while `/v1/workflows/cancel` still works. Read-only views never return `422`: `/v1/workflows/active` and `/v1/workflows/open` report a `retry_wait` run as `waiting_for: "step"` (omitting `decision` and retry reason codes), and `/v1/workflows/events` omits `step.retry_scheduled`, `step.retry_ready`, and `step.retry_exhausted`. Because Part 1 automatically retries only reading-only steps, even if an older or resumed Desktop ends up running a reading step once more after wake-up, doing so is harmless and the first accepted report counts.

### Public Gateway JSON Examples (Validated by Unit Tests)

#### `POST /v1/workflows/start` (request)

<!-- example:public_start_request -->
```json
{
  "workflow_id": "sample-temp-retry",
  "issue": { "title": "Inspect cache key", "summary": "", "labels": [] },
  "client_request_id": "req-start-001",
  "protocol_version": "v2",
  "run_context": { "device_id": "dev-1", "thread_id": "thread-1", "origin": "chat" },
  "capabilities": ["calls_and_fill", "temporary_error_retry"]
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

#### `POST /v1/workflows/continue` (request & response — `outcome: "continued"` with `next.decision` and `next.run_token`)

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

---

## 2. Reading-Only Retry Rules, Schedule Limits, and Error Codes

### Which Steps Retry Automatically (Reading-Only Only)

- A step is automatically retried on a temporary error **only** when:
  1. `stages[].safe_to_repeat` is not `false`, AND
  2. The step has no top-level `action_key`, `exact_calls` is **non-empty**, and **every** call in `exact_calls` / `after_calls` is proven reading-only:
     - `provider_turn`: explicit non-empty `allowed_tools` containing only reading tools (`read`, `grep`, `glob`, `git_read`, `forge_read`, `tracker_read`) — checked always, even when `read_only` is set (`edit`, `write`, `bash` are **never** allowed).
     - Catalog calls (`verify_gate`, `project_probe`, `git_action`, `forge_action`, `tracker_action`, `hygiene_action`, etc.): explicitly marked `Changes == false` in the activity catalog.
- **`stages[].safe_to_repeat` can only forbid (`false`), never allow:** Declaring `safe_to_repeat: true` on any stage that is not reading-only is rejected when the flow is loaded.
- **All other steps behave identically to today:** `reason_code` and `retry_after_ms` are informational on the receipt and never alter the policy's route or counters on non-reading steps — **the only exception is `account_limit`**.

### Schedule & Time Limits (Engine 27)

| Spec Field (flow-level or per-stage override) | Default | Bounds |
|---|---|---|
| `retry_backoff_seconds` (`int[]`) | `[10, 30, 60, 180, 300]` (`580 s` sum) | `0..10` entries; each `1..3600 s`; **total pause sum `<= 3600 s`** (`[]` disables backoff retries) |
| `retry_time_limit_seconds` (`int`) | `max(1200, sum(retry_backoff_seconds))` | `1..7200 s`; when both set, must be `>= sum(retry_backoff_seconds)` |
| `stages[].safe_to_repeat` (`bool`) | omitted | `false` forbids automatic retry; `true` rejected on non-reading stages |

The wall-clock deadline (`first_failure_at_ms + retry_time_limit_seconds * 1000`) starts on the first failure, counts work, pauses, and downtime, and is enforced before every pause and on every timer wake.

### Closed `receipt.reason_code` Set, `retry_after_ms`, and `account_limit`

- **Temporary (5 codes, ONLY when `status == "failed"`, not `done`, and no failed check/refusal/denied call):** `network`, `timeout`, `server_error`, `busy`, `rate_limit`.
- **Lasting (7 codes):** `account_limit`, `tool_missing`, `step_failed`, `action_denied`, `approval_missing`, `check_failed`, `wrong_result`. (No synonyms; Desktop translates locally. Existing catalog fill/prompt codes stay unchanged on catalog flows.)
- **`receipt.retry_after_ms`:** Non-negative integer ms, allowed **only** on temporary failures (`status: "failed"` + one of the 5 temporary codes); rejected with `400 invalid_receipt` otherwise.
- **Cell-only wait reasons** (rejected on receipts with `400 invalid_reason_code`): `temporary_error`, `retry_after_exceeds_window`.
- **`account_limit`:** Means **all** usable accounts are exhausted (Desktop switches accounts and retries locally before reporting it). Never pauses with backoff and **never ends a run** (including in subtasks and `file_issue` stages): pauses in `await_human` (`reason_code: "account_limit"`) with `"retry"` ("try again") and `"abort"` as choices (Orchestrator if authorized for 1 round, else person); `"retry"` re-runs the same step without repeating finished steps.

### Run Events

- `step.retry_scheduled` (`stage_id`, `reason_code`)
- `step.retry_ready` (`stage_id`)
- `step.retry_exhausted` (`stage_id`, `reason_code`)

---

## 3. Internal Gateway `<->` Cell Messages (`/internal/brain/v1/workflows/*`)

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
  "capabilities": ["calls_and_fill", "temporary_error_retry"]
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
    "wait_id": "wait-scan-1",
    "stage_id": "scan",
    "kind": "escalation",
    "purpose": "technical_stop",
    "reason_code": "account_limit",
    "question": "All usable accounts for the scan step hit their account limit. Restore or add an account and try again, or stop?",
    "options": [
      { "id": "retry", "label": "Try again", "orchestrator": true },
      { "id": "abort", "label": "Stop this work", "orchestrator": false }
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
