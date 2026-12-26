# Check Before Repeating a Change — Wire Contract (Part 2, Engine 28)

This document is the single source of truth for **Part 2** of failure recovery (`Tam-ma/tamma#917`, engine `28`): checking whether a mutating or external action already happened before repeating a failed step. It is gated behind its own independent capability, **`"check_before_repeat"`**, completely separate from Part 1's `"temporary_error_retry"`.

> **Rollout gate:** **No Desktop client may declare `"check_before_repeat"` before all Part 2 gateway changes in `Tam-ma/tamma-brain` are live.** Today's gateway (`tamma-brain` `origin/main`) filters unknown capabilities at `/start`, omits capabilities for children, waiting parents, and `/continue`, does not seal `"check_before_repeat"` in `run_token`, and does not forward `effect_check_result` or decode `check_effect`.

This contract is split into two distinct sections:
- **Part 1 — Works today in the Elsa cell** (implemented in this PR behind `"check_before_repeat"`), and
- **Part 2 — Must still be built in the gateway** (`Tam-ma/tamma-brain` changes required before any Desktop may declare `"check_before_repeat"`).

Every JSON example in Part 3 (both public gateway examples and internal cell examples) is parsed and validated by `CheckBeforeRepeatUnitTests.Contract_doc_json_examples_deserialize_and_validate_against_wire_dtos`.

---

## Part 1 — Works Today (Elsa Cell, Engine 28)

### 1.1 Independent Capability & Eligibility Rules

- **Capability name:** `"check_before_repeat"` (protocol v2+ runs only; requires cell engine `>= 28`).
- **Independent of `"temporary_error_retry"`:**
  - `"temporary_error_retry"` alone: automatic backoff retries for pure reading AI steps only; risky steps never emit `check_effect` and follow existing policy routes.
  - `"check_before_repeat"` alone: risky steps emit `check_effect` on ambiguous failure; if Desktop proves `not_applied`, the step returns to the policy's normal route without scheduling a `wait_retry` timer; pure reading steps never emit `wait_retry`.
  - Both `"temporary_error_retry"` and `"check_before_repeat"`: pure reading steps schedule `wait_retry` directly; risky steps emit `check_effect` first, and if Desktop proves `not_applied` on a temporary error within the wall-clock deadline (anchored at the **first** failure), the cell schedules `wait_retry`.
- **Fixed at start & inherited across children:** A run is eligible **only** when `"check_before_repeat"` reaches the cell at `/start` (`PropCheckBeforeRepeatEligible = "true"`, `requires_engine >= 28`). Child runs inherit both automatically. Existing runs never opt in retroactively.
- **Per-call check before any state change:** Calling `/start` replay, `/next-step`, `/respond` (including `resume_state`), or `/continue` without `"check_before_repeat"` on an eligible run returns HTTP **`422 client_update_required`** **before** finishing stored claims, cancelling refusal children, or changing workflow state. `/cancel` stays allowed.
- **Read-only endpoints never return `422`:** On `/active`, `/open`, and `/events`, callers without `"check_before_repeat"` receive a downgraded view:
  - `check_effect` is projected as `waiting_for: "step"` with `decision: null` (on `/active` and `/open`).
  - `risky_action_unverified` and `action_already_applied` are projected to `stage_failed` (catalog) or `step_failed` (coded).
  - `step.effect_check_requested`, `step.effect_confirmed`, and `check_kind` are omitted from `/events`.

### 1.2 Pre-Step Target Snapshot & Relative Call Mapping

1. **Saved before the step runs:** When `WaitForDesktopStepActivity` hands out an `execute` step, it runs `RiskyActionRetryGuard.BuildCheckActions(stepJson, CallChangesLookup)` and persists the ordered list of risky actions (`SavedEffectActions`) on the activity **before** Desktop ever runs the step. Targets (`repository`, `remote_ref`, `base_ref`, `head_ref`, `expected_parent_id`, `expected_tree_id`, `expected_head_sha`, `pr_number`, `issue_id`, `comment_id`, `environment`) are never inferred from a failure receipt.
2. **Every call keeps its exact index and relative receipt index:**
   - `actions[].call_index` is the 0-based index into `step.exact_calls` (`-1` for step-level / stage-name handlers such as `sync` or `split.create`). Duplicate actions are never collapsed.
   - When the step has `after_calls` (a trailing slice of `exact_calls` reported in `receipt.calls[]` as `"call-0"`, `"call-1"`, ...), `actions[].receipt_call_index` holds the 0-based relative index into `receipt.calls[]`.
   - `provider_turn` tools are checked even when `read_only: true` is set (`bash`/`shell`/`git`/external tools are never skipped).
   - Fill placeholder objects (`{ "fill": "..." }`) are ignored when extracting fixed targets (Desktop resolves them locally).
3. **Full unstripped evidence kept intact:** When `check_before_repeat` is active, the bridge forwards `InputRawReceipt` (the full wire `StepReceipt` before policy receipt shortening) alongside `InputReceipt` so no call status, pass flag (`tests_passed`, `lint_passed`, `review_approved`), or done evidence is ever stripped before proof or success validation.

### 1.3 `check_effect` Decision & `effect_check_result` Payload

When a risky step ends with an ambiguous failure (`status: "failed"`, excluding clean non-ambiguous rejections `action_denied`, `approval_missing`, `check_failed`, `tool_missing`, and excluding `nothing_to_do`, `blocked`, `needs_revision`):

1. If the failure receipt **already** reported any saved risky action as `done` (via `action_outcome: "done"` or `calls[].status == "done"` matching `receipt_call_index` / `call_index`), the cell never repeats blindly and opens an `action_already_applied` person-only wait (`confirm_done` / `abort`).
2. Otherwise, the cell emits a `step.effect_check_requested` event and returns `decision.kind = "check_effect"` with `{ stage_id, reason_code, actions[] }`.
3. Desktop inspects the external system read-only and replies to `POST /internal/brain/v1/workflows/next-step` (gateway: `POST /v1/workflows/next-step`) with **`effect_check_result`** (and **no** `receipt`; sending both returns `400 invalid_receipt`, omitting `effect_check_result` returns `400 effect_check_result_required`, sending `effect_check_result` on a non-`check_effect` bookmark returns `400 unexpected_effect_check_result`):
   - `status`: `"succeeded"` | `"failed"` (closed set; any other value returns `400 invalid_effect_check_result`).
   - `actions[]`: one entry per requested `action_id` with `effect_status`: `"already_applied"` | `"not_applied"` | `"unknown"`, optional `proof`.

### 1.4 Proof Rules, Contradictions & Normal Success Checks

- **Exact target & `expected_head_sha` matching:**
  - `commit`: requires `commit_id` (40-hex SHA) + `parent_id` + `tree_id`, matching saved `expected_parent_id`, `expected_tree_id`, and `expected_head_sha` (when saved).
  - `push`: requires `repository`, `remote_ref`, `head_sha` (40-hex), matching saved `repository`, `remote_ref`, and `expected_head_sha`.
  - `pull_request`: requires `repository`, `pr_number > 0`, `base_ref`, `head_ref`, matching saved values and `expected_head_sha` (when saved, requires matching `proof.head_sha`).
  - `merge`: requires `repository`, `pr_number > 0`, `merge_commit_sha` (40-hex), matching saved `repository`, `pr_number`, and `expected_head_sha` (when saved, requires matching `proof.head_sha`).
  - `issue`: requires `repository` + `issue_id`, matching saved values.
  - `comment`: requires `repository` + `comment_id`, matching saved values.
  - `deploy`: requires `environment` + `head_sha` (40-hex), matching saved `environment` and `expected_head_sha`.
  - `external`: can never prove `already_applied`.
- **Contradictory answers go straight to a person (never repeat):**
  - Duplicate/missing/unknown `action_id`, invalid `proof` or mismatched fixed target / `expected_head_sha`, `not_applied` contradicting prior `done` evidence in the receipt, or mixed `already_applied` + `not_applied` across a multi-action step -> verdict `Contradictory` -> opens `risky_action_unverified` wait with **person-only** options (`check_again` with `orchestrator: false`, `confirm_done` with `orchestrator: false`, `abort` with `orchestrator: false`).
- **Unclear answers (`status: "failed"` or `effect_status: "unknown"` without contradiction):**
  - Never repeats blindly -> opens `risky_action_unverified` wait with `check_again`, `confirm_done`, and `abort`.
  - **Single automatic Orchestrator round:** At most **one** automatic `check_again` (`answered_by: "auto"`) is allowed per unresolved stage across `check_again` loops. Once consumed, subsequent doubts on that stage are person-only (`orchestrator: false`) until a person answers (`answered_by: "user"`) or the stage succeeds and is accepted by the policy. `confirm_done` and `abort` are **always** person-only.
- **Normal success checks after proved `already_applied` and person `confirm_done`:**
  - Proved `already_applied` completes the step **only** when normal step success conditions hold on the full raw receipt (no failed check/refusal, all required flags pass, and no unverified `provider_turn` / `verify_gate` / `output_schema` / `seats` outputs beyond the proved external call). Otherwise it opens `action_already_applied` (person-only: `confirm_done` / `abort`) — never inventing success.
  - Person `confirm_done` records `step.effect_confirmed` (`stage_id`, `action_key`, `answered_by`, `check_kind`) and builds the receipt preserving all raw evidence flags (such as `tests_passed`, `lint_passed`, `review_approved`), then runs `OutcomeForReceipt` and the policy's normal checks (e.g. a false `tests_passed` still routes `needs_revision`, missing required flags still fail).
  - Person `abort` ends the run via the flow's existing person-abort path and cleanup (`StepAbortedByPersonProperty`) without retrying the step or asking a second question.

### 1.5 Run Events

- `step.effect_check_requested` (`stage_id`, `action_key`, `check_kind`)
- `step.effect_confirmed` (`stage_id`, `action_key`, `answered_by`, `check_kind`)

---

## Part 2 — Must Still Be Built in the Gateway (`Tam-ma/tamma-brain`)

All of the following must be live in `Tam-ma/tamma-brain` before any Desktop declares `"check_before_repeat"`:

1. **Register, forward, and seal `"check_before_repeat"`:** Add `"check_before_repeat"` to `known_capabilities` and `SEALED_STEP_CAPABILITIES` (preserving bit order), forward it on `/start`, `/next-step`, `/respond`, `/continue`, `/active`, `/open`, and `/events` (including children and waiting parents).
2. **Decode `Decision::CheckEffect` & `waiting_for: "check_effect"`:** Add `Decision::CheckEffect` (`stage_id`, `reason_code`, `actions[]` with `action_id`, `call_index`, `action_key`, `check_kind`, optional `target`, optional `receipt_call_index`) and `waiting_for: "check_effect"` in `tamma-brain-protocol`, plus `public_child_states` token sealing for children parked in `check_effect`.
3. **Accept and forward `effect_check_result` on `POST /v1/workflows/next-step`:** Make `receipt` optional and add mutually exclusive `effect_check_result` on the public and internal next-step request DTOs; preserve `effect_check_result` across header capability merging and idempotency hashing.
4. **Decode `step.effect_check_requested`, `step.effect_confirmed`, and `check_kind` on `/events`.**

---

## Part 3 — Validated Wire JSON Examples

### 3.1 Internal Decision: `check_effect`

<!-- example:decision_check_effect -->
```json
{
  "kind": "check_effect",
  "body": {
    "stage_id": "push",
    "reason_code": "timeout",
    "actions": [
      {
        "action_id": "call-0",
        "call_index": 0,
        "action_key": "push",
        "check_kind": "push",
        "target": {
          "repository": "Tam-ma/tamma",
          "remote_ref": "refs/heads/feat/example",
          "expected_head_sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        }
      }
    ]
  }
}
```

### 3.2 Internal Next-Step Request: `effect_check_result` (`already_applied` with proof)

<!-- example:next_step_effect_check_already_applied -->
```json
{
  "run_id": "run-check-1",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-check-1",
  "bookmark_token": "bm-check-1",
  "step_seq": 2,
  "stage_id": "push",
  "effect_check_result": {
    "status": "succeeded",
    "actions": [
      {
        "action_id": "call-0",
        "effect_status": "already_applied",
        "proof": {
          "repository": "Tam-ma/tamma",
          "remote_ref": "refs/heads/feat/example",
          "head_sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        }
      }
    ]
  },
  "capabilities": ["optional_max_turns", "calls_and_fill", "check_before_repeat"]
}
```

### 3.3 Internal Next-Step Request: `effect_check_result` (`not_applied`)

<!-- example:next_step_effect_check_not_applied -->
```json
{
  "run_id": "run-check-1",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-check-1",
  "bookmark_token": "bm-check-1",
  "step_seq": 2,
  "stage_id": "push",
  "effect_check_result": {
    "status": "succeeded",
    "actions": [
      {
        "action_id": "call-0",
        "effect_status": "not_applied"
      }
    ]
  },
  "capabilities": ["optional_max_turns", "calls_and_fill", "check_before_repeat"]
}
```

### 3.4 Internal Respond Request: `check_again` (Orchestrator auto round) and `confirm_done` (person only)

<!-- example:respond_check_again_auto -->
```json
{
  "run_id": "run-check-1",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-check-1",
  "bookmark_token": "bm-wait-1",
  "wait_id": "wait-push-effect-1",
  "choice": "check_again",
  "answered_by": "auto",
  "capabilities": ["optional_max_turns", "calls_and_fill", "check_before_repeat"]
}
```

<!-- example:respond_confirm_done_user -->
```json
{
  "run_id": "run-check-1",
  "caller": { "tenant_id": "tenant-a", "seat_id": "seat-1", "seat_tier": "pro", "pool": "desktop" },
  "elsa_instance_id": "inst-check-1",
  "bookmark_token": "bm-wait-2",
  "wait_id": "wait-push-effect-1",
  "choice": "confirm_done",
  "answered_by": "user",
  "capabilities": ["optional_max_turns", "calls_and_fill", "check_before_repeat"]
}
```

### 3.5 Run Events (`step.effect_check_requested`, `step.effect_confirmed`)

<!-- example:event_effect_check_requested -->
```json
{
  "seq": 4,
  "at_ms": 1766718000000,
  "kind": "step.effect_check_requested",
  "stage_id": "push",
  "action_key": "push",
  "check_kind": "push"
}
```

<!-- example:event_effect_confirmed -->
```json
{
  "seq": 6,
  "at_ms": 1766718015000,
  "kind": "step.effect_confirmed",
  "stage_id": "push",
  "action_key": "push",
  "answered_by": "user",
  "check_kind": "push"
}
```
