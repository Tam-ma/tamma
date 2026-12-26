# Brain Cell Wire Contract: Temporary-Error Retry with Backoff (Part 1 — Engine 27)

This document is the single source of truth for **Part 1** of temporary-error retry with durable backoff timers (`Tam-ma/tamma#912`, engine `27`). Part 1 covers **automatic retries only for steps that certainly have no effect outside the computer's working copy**. Checking external effects before repeating mutating steps (`check_effect`) is split into Part 2 under its own capability.

Every internal JSON example below is parsed and validated directly by `TemporaryErrorRetryUnitTests.Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos`.

---

## 1. Public Desktop <-> Gateway vs. Internal Gateway <-> Cell

Desktop **never** talks to the cell directly and **never** sees `elsa_instance_id` or `bookmark_token`.

| Concern | Public (`Desktop <-> tamma-brain` gateway) | Internal (`tamma-brain` gateway `<->` Elsa cell) |
|---|---|---|
| Endpoints | `/v1/brain/workflows/{start,next-step,respond,continue,events,active,open,cancel}` | `/internal/brain/v1/workflows/{start,next-step,respond,continue,events,active,open,cancel}` |
| Run handle | Opaque signed `run_token` (encodes cell id, `elsa_instance_id`, and current `bookmark_token`) | `elsa_instance_id` + `bookmark_token` |
| Capabilities | Sent on every call via `capabilities[]` and/or `X-Tamma-Client-Capabilities` header | Forwarded on every call in body `capabilities[]` and/or `X-Tamma-Client-Capabilities` header |
| Waiting child tokens | Gateway translates each `child_states[].bookmark_token` into a public child `run_token` before returning to Desktop | Cell returns `spawn_sub_workflows.child_states[]` with `child_run_id`, `waiting_for: "retry_wait"`, `bookmark_token`, and `decision: wait_retry` |

### How Tokens Advance, How Desktop Waits/Polls, and What Repeated Requests Get

1. **Step handed out (`execute`):** Cell emits `decision.kind = "execute"` with bookmark token `B1`. Gateway wraps `B1` into public `run_token` `T1`.
2. **Temporary failure on a safe step (`wait_retry`):** Desktop posts `next-step` with `T1` and `receipt: { status: "failed", reason_code: "rate_limit", ... }`. Cell burns `B1`, creates a durable timer bookmark `B2`, and returns `decision.kind = "wait_retry"` with `retry_at_ms`, `attempt`, `max_attempts`, and `bookmark_token = B2`. Gateway wraps `B2` into `T2`.
3. **How Desktop waits/polls:** Desktop sleeps until `retry_at_ms` (or polls at a bounded interval) and calls `/continue` (or `/active` for a thread view):
   - **Before the timer fires:** `/continue` returns `decision.kind = "wait_retry"` with the **same** `retry_at_ms` and `bookmark_token = B2` (never restarts the timer).
   - **After the timer fires:** Cell wakes, creates a **new** step bookmark `B3`, emits `step.retry_ready`, and `/continue` returns `decision.kind = "execute"` with the **new** `bookmark_token = B3` (gateway wraps `B3` into `T3`). Desktop executes the step and posts `next-step` with `T3`.
   - **If the wall-clock time limit passed while offline/restarting:** The timer wakes, sees `now_ms > deadline_ms`, emits `step.retry_exhausted`, and moves the run to its failure/question/escalation state (never hands out work).
4. **What repeated requests get:**
   - Replaying `/start` with the same `run_id` returns the current state (`wait_retry` / `execute` / etc.) without creating a second instance — or `422 client_update_required` if the capability was dropped.
   - Posting `/next-step` while parked in `retry_wait` returns HTTP **`409` `{"error":"retry_waiting"}`** (with no state change).
   - Posting `/next-step` with an old token (`B1` after `B3` was issued) returns HTTP **`409` `{"error":"stale_bookmark"}`**.
   - Posting `/respond` with `resume_state` while parked in `retry_wait` returns `wait_retry` if `bookmark_token` matches `B2` and capability is present (`409 stale_bookmark` on wrong token, `422 client_update_required` if capability was dropped).
   - Once a step reports `status: "succeeded"` or `action_outcome: "done"` (or `calls[].status == "done"`), its bookmark is burned and retry markers are cleared — **a later `done` or success is never lost and the step is never handed out again**.

---

## 2. Capability & Eligibility Rules

- **Capability name:** `"temporary_error_retry"` (covers Part 1 only).
- **Fixed at start:** A run becomes eligible **only** when `"temporary_error_retry"` is declared at `/workflows/start` on an engine `>= 27` cell. Eligibility and `requires_engine >= 27` propagate to all child runs in the tree. Runs started without it never opt in later.
- **Mutating & drive calls without the capability (`422 client_update_required`):** On an eligible run, `/workflows/start` (replay), `/workflows/next-step`, `/workflows/respond` (including `resume_state`), and `/workflows/continue` **without** `"temporary_error_retry"` fail closed with HTTP `422` `{"error":"client_update_required"}` **before any state change** (including before cancelling a disputed-refusal child flow or accepting a resume bookmark).
- **Read-only calls stay readable (no `422`):** `/workflows/events`, `/workflows/active`, and `/workflows/open` **never** return `422` when `"temporary_error_retry"` is absent so a second computer or older Desktop can still inspect the run:
  - `/workflows/events` returns `200 OK` and omits `step.retry_scheduled`, `step.retry_ready`, and `step.retry_exhausted`.
  - `/workflows/active` and `/workflows/open` return `200 OK`, mapping `retry_wait` to `waiting_for: "step"` with `decision: null` (and omitting retry reason codes).
- **Cancel always stays allowed:** `/workflows/cancel` always succeeds even without `"temporary_error_retry"`.

---

## 3. Safe-to-Repeat Rules & Limits

### Which Steps Retry Automatically

The flow data and catalog decide — never a heuristic guess:
- A stage is **safe to repeat** ONLY when:
  1. The flow explicitly declares `stages[].safe_to_repeat: true` (engine `27`), **or**
  2. `stages[].safe_to_repeat` is omitted (`null`), the step has no top-level `action_key`, `exact_calls` is **non-empty**, and **every** call in `exact_calls` / `after_calls` is proven local/read-only:
     - `verify_gate` (`Changes == false`),
     - `provider_turn` with `read_only: true` OR non-empty `allowed_tools` containing **only** `read`, `grep`, `glob`, `edit`, `write` (**never** `bash`),
     - Any catalog call type (`git_action`, `tracker_action`, `forge_action`, `hygiene_action`, `project_probe`, etc.) explicitly marked `Changes == false` in the activity catalog.
- **Never safe by default:** empty `exact_calls` (e.g. `desktop-triage` `create_children` / `write_labels` / `unmark`), `bash` tool access (e.g. `desktop-issue-cycle` `implement` / `repair` / `sync`), `stages[].safe_to_repeat: false`, or any call with `Changes == true` / unknown key.
- **Non-safe step on a temporary error:** Behaves as it does today (question or stop per the flow's rules), carrying `reason_code` and `retry_after_ms` on the receipt, with **no automatic repeat**.

### Backoff Schedule & Wall-Clock Time Limit

| Spec Field (engine `27`, flow-level or per-stage override) | Default | Limits |
|---|---|---|
| `retry_backoff_seconds` (`int[]`) | `[10, 30, 60, 180, 300]` (`580 s` sum) | `0..10` entries; each `1..3600 s`; **sum of pauses `<= 3600 s` total** (`[]` disables automatic retries) |
| `retry_time_limit_seconds` (`int`) | `max(1200, sum(retry_backoff_seconds))` | `1..7200 s`; when both set, must be `>= sum(retry_backoff_seconds)` |
| `stages[].safe_to_repeat` (`bool`) | omitted (derived from catalog/calls) | Per-stage explicit override (`true` or `false`) |

The wall-clock deadline (`first_failure_at_ms + retry_time_limit_seconds * 1000`) starts at the **first** failure and counts work, pauses, and downtime; checked before scheduling each pause and again on every timer wake.

---

## 4. Closed Receipt Error Codes, `retry_after_ms`, and `account_limit`

- **`receipt.reason_code` (closed 12-code set, no synonyms; Desktop translates locally):**
  - **Temporary (ONLY when `receipt.status == "failed"`, not `done`, and no failed check/refusal/denied call):** `network`, `timeout`, `server_error`, `busy`, `rate_limit`.
  - **Lasting:** `account_limit`, `tool_missing`, `step_failed`, `action_denied`, `approval_missing`, `check_failed`, `wrong_result`.
  - Existing catalog fill/prompt codes stay unchanged on catalog flows.
- **`receipt.retry_after_ms`:** Non-negative integer milliseconds; allowed **only** on temporary failures (`status: "failed"` + one of the 5 temporary codes). Negative values or use on non-temporary receipts return `400 invalid_receipt`.
- **Cell-only wait reasons** (rejected with `400 invalid_reason_code` if sent on a receipt): `temporary_error`, `retry_after_exceeds_window`.
- **`account_limit` semantics:** Means **all** usable accounts for the step are exhausted (Desktop switches accounts and retries locally first before reporting `account_limit`). The cell never pauses with backoff and **never ends the run** — even if the flow's own `failed` route would end the run, it pauses in `await_human` (`reason_code: "account_limit"`) with `"retry"` ("try again") and `"abort"` as choices (going to the Orchestrator if authorized for 1 round, otherwise to the person).

### Internal JSON Examples (Validated by Unit Tests)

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

---

## 5. Run Events

- `step.retry_scheduled` (`stage_id`, `reason_code`)
- `step.retry_ready` (`stage_id`)
- `step.retry_exhausted` (`stage_id`, `reason_code`)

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
