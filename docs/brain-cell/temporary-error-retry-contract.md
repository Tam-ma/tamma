# Brain Cell Wire Contract: Temporary-Error Retry, Backoff, and Effect Checks (Engine 27)

This document is the single source of truth for the Desktop and `tamma-brain` gateway integration for temporary-error retry with durable backoff timers, risky-action effect checks, and lasting-error routing (Tam-ma/tamma#910, engine `27`). Every JSON example below is validated directly by `TemporaryErrorRetryUnitTests.Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos`.

## 1. Capability & Eligibility Rules

- **Capability name:** `"temporary_error_retry"` (declared in `capabilities[]` and/or HTTP header `X-Tamma-Client-Capabilities`).
- **Fixed at start:** A run becomes eligible **only** when `"temporary_error_retry"` is declared at `/workflows/start` on an engine `>= 27` cell. Eligibility and `requires_engine >= 27` propagate to all child runs in the tree. Runs started without it never opt in later.
- **Required on every call (losing the capability):** On an eligible run, any call to `/workflows/next-step`, `/workflows/respond` (including `resume_state`), `/workflows/continue`, or `/workflows/events` **without** `"temporary_error_retry"` fails closed with HTTP `422` `{"error":"client_update_required"}` **before** mutating state, accepting any resume bookmark, or showing new choices. On `/workflows/active` and `/workflows/open`, new decisions and choices are omitted (`waiting_for: "step"`, `decision: null`). **`/workflows/cancel` always remains allowed.**
- **Gateway translation for waiting children:** When parent `/workflows/continue` returns `spawn_sub_workflows.child_states[]` entries with `waiting_for` (`"retry_wait"` | `"check_effect"`), `bookmark_token`, and `decision`, the `tamma-brain` gateway **must translate** each child's internal `bookmark_token` into a public run token before returning the response to Desktop.

## 2. Closed Receipt Error Codes & `retry_after_ms`

- **`receipt.reason_code` (closed 12-code set, no synonyms; Desktop translates locally):**
  - **Temporary (ONLY when `receipt.status == "failed"` and no failed check/refusal/denied call):** `network`, `timeout`, `server_error`, `busy`, `rate_limit`.
  - **Lasting:** `account_limit`, `tool_missing`, `step_failed`, `action_denied`, `approval_missing`, `check_failed`, `wrong_result`.
  - Existing catalog fill/prompt codes stay unchanged on catalog flows.
- **`receipt.retry_after_ms`:** Non-negative integer milliseconds; allowed **only** on temporary failures (`status: "failed"` + one of the 5 temporary codes). Any negative value or use on non-temporary receipts returns HTTP `400 invalid_receipt`.
- **`receipt.effect_status` is removed.** Exactly **one** of `receipt` or `effect_check_result` is allowed per `/workflows/next-step` call (`400` otherwise).
- **`account_limit` semantics:** Means **all** accounts usable for the step are exhausted. Desktop switches accounts and retries locally first (`crates/tamma-providers/src/hub.rs`) before ever reporting `account_limit`. When reported, the cell never pauses with backoff and never runs `check_effect`; instead, the run does **not** end — it waits as a lasting error (`await_human`, `reason_code: "account_limit"`) with `"retry"` ("try again") as a choice, going to the Orchestrator if authorized (1 round), otherwise to the person.

<!-- example:next_step_temporary_failure -->
```json
{
  "run_id": "run-123",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-1",
  "bookmark_token": "bm-step-1",
  "step_seq": 1,
  "stage_id": "push_it",
  "receipt": {
    "status": "failed",
    "reason_code": "rate_limit",
    "retry_after_ms": 15000
  },
  "capabilities": ["calls_and_fill", "temporary_error_retry"]
}
```

## 3. Backoff Decision (`wait_retry`), `waiting_for`, and `409 retry_waiting`

- **Flow spec fields (engine `27`):**
  - `retry_backoff_seconds`: optional `int[]` (0–10 entries, each `1..3600`, default `[10, 30, 60, 180, 300]`).
  - `retry_time_limit_seconds`: optional `int` (`1..7200`, must be `>= sum(retry_backoff_seconds)`, default `1200`), counted from the **first** failure through checks, `check_again`, pauses, work, and downtime; checked on every timer wake.
- **`waiting_for` values:** `"retry_wait"` while parked on a backoff timer; `"check_effect"` while waiting for Desktop's effect check.
- **Conflict while waiting:** Posting `/workflows/next-step` while parked on `wait_retry` returns HTTP `409` `{"error":"retry_waiting"}`.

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

## 4. Effect Check (`check_effect` -> `effect_check_result`)

- Before any repeat of a risky external step (or after `check_again`), the cell sends `decision.kind = "check_effect"` carrying `stage_id`, `reason_code`, and ordered `actions[]`.
- Each entry in `actions[]` carries `{ action_id, call_index, action_key, check_kind, target? }`. Duplicate calls keep separate entries with their own `call_index` and `action_id`.
- Desktop answers via `/workflows/next-step` with `effect_check_result` (and **no** `receipt`), answering every `action_id` **exactly once**.
- **`not_applied`** is accepted **only** when `status == "succeeded"`, `proof` is absent (no contradicting proof), and the original receipt did not already report the action as `done`.
- **`already_applied`** requires `status == "succeeded"` and exact structured `proof` matching `check_kind` and every populated field of `target` (full 40/64-char hex SHAs; no paths or free text):
  - `commit`: `commit_id`, `parent_id` (matches `target.expected_parent_id`), `tree_id` (matches `target.expected_tree_id`).
  - `push`: `repository`, `remote_ref`, `head_sha`.
  - `pull_request`: `repository`, `pr_number`, `base_ref`, `head_ref`, `head_sha`.
  - `merge`: `repository`, `pr_number`, `merge_commit_sha`.
  - `issue`: `repository`, `issue_id`.
  - `comment`: `repository`, `issue_id`, `comment_id`.
  - `deploy`: `environment`, `deployment_id`, `head_sha`.
  - `external`: **can never prove success** — always counts as `unknown`.
- When all actions are proved `already_applied`, the cell runs the step's normal success checks against the real receipt (never inventing synthetic success). Only when normal success checks hold does the stage complete without asking anyone.

<!-- example:decision_check_effect -->
```json
{
  "kind": "check_effect",
  "body": {
    "stage_id": "deliver",
    "reason_code": "network",
    "actions": [
      {
        "action_id": "call-0",
        "call_index": 0,
        "action_key": "commit",
        "check_kind": "commit",
        "target": {
          "expected_parent_id": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
          "expected_tree_id": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        }
      },
      {
        "action_id": "call-1",
        "call_index": 1,
        "action_key": "push",
        "check_kind": "push",
        "target": {
          "repository": "Tam-ma/tamma",
          "remote_ref": "refs/heads/feat/retry"
        }
      }
    ]
  }
}
```

<!-- example:next_step_effect_check_result -->
```json
{
  "run_id": "run-123",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-1",
  "bookmark_token": "bm-check-1",
  "step_seq": 2,
  "stage_id": "deliver",
  "effect_check_result": {
    "status": "succeeded",
    "actions": [
      {
        "action_id": "call-0",
        "effect_status": "already_applied",
        "proof": {
          "commit_id": "cccccccccccccccccccccccccccccccccccccccc",
          "parent_id": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
          "tree_id": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        }
      },
      {
        "action_id": "call-1",
        "effect_status": "already_applied",
        "proof": {
          "repository": "Tam-ma/tamma",
          "remote_ref": "refs/heads/feat/retry",
          "head_sha": "cccccccccccccccccccccccccccccccccccccccc"
        }
      }
    ]
  },
  "capabilities": ["calls_and_fill", "temporary_error_retry"]
}
```

## 5. Cell-Only Wait Reasons & Risky Doubt Choices

- **Cell-only wait reasons** (rejected with `400 invalid_reason_code` if sent on a receipt): `temporary_error`, `retry_after_exceeds_window`, `risky_action_unverified`, `action_already_applied`.
- **Open risky doubt choices** (`risky_action_unverified`, `action_already_applied` — saved independently of the flow's route; no blind `retry`):
  - `check_again`: re-emits `check_effect` (preserving first-failure time limit and receipt; Orchestrator allowed at most 1 round when authorized).
  - `confirm_done`: **person-only** (`400 approval_requires_user` if `answered_by != "user"`). Records the person's explicit confirmation that the external action completed without automated verification; never silently skips normal verification/acceptance checks.
  - `abort`: stops the run (`escalate`).

<!-- example:decision_await_human_risky_doubt -->
```json
{
  "kind": "await_human",
  "body": {
    "wait_id": "wait-push-1",
    "stage_id": "push_it",
    "kind": "escalation",
    "purpose": "technical_stop",
    "reason_code": "risky_action_unverified",
    "question": "The push_it step hit an error, and Tamma could not verify whether its external action already happened. Check again, confirm done (records your confirmation that 'push_it' completed externally without automated verification), or stop?",
    "options": [
      { "id": "check_again", "label": "Check again whether the action happened", "orchestrator": true },
      { "id": "confirm_done", "label": "Continue: I confirmed the action already happened", "orchestrator": false },
      { "id": "abort", "label": "Stop this work", "orchestrator": false }
    ],
    "timeout_seconds": 0
  }
}
```

## 6. Parent `/continue` Waiting Children (`child_states[]`)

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

## 7. Run Events

- `step.retry_scheduled` (`stage_id`, `reason_code`)
- `step.retry_ready` (`stage_id`)
- `step.retry_exhausted` (`stage_id`, `reason_code`)
- `step.effect_check_requested` (`stage_id`, `action_key`, `check_kind` — dedicated `check_kind` field, NOT `reason_code`)

<!-- example:event_effect_check_requested -->
```json
{
  "seq": 4,
  "at_ms": 1766717985000,
  "kind": "step.effect_check_requested",
  "stage_id": "push_it",
  "action_key": "push",
  "check_kind": "push"
}
```
