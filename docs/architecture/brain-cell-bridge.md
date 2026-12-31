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
| `TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS` | Desktop pool only. Delete a run's data once it has been idle this many hours. Default 46 (with the 30-minute sweep, data is gone within 47 hours, even if the run is busy at one sweep). Integer 1–8760. A value that makes the bound exceed 48 hours logs a warning at startup. |
| `TAMMA_BRAIN_CELL_RUN_MAX_AGE_HOURS` | Desktop pool only. Delete a run this many hours after it started, even if it is still being updated. Default 166 (with the sweep, data is gone within 167 hours, under 7 days). Integer 1–8760. A value that makes the bound exceed 168 hours logs a warning at startup. |
| `TAMMA_BRAIN_CELL_RETENTION_SWEEP_MINUTES` | Desktop pool only. Minutes between retention sweeps. Default 30. Integer 1–1440. |
| `TAMMA_BRAIN_FLOWS_*` | The signed store the cell gets its flows from. Without it, or a set kept from before, the cell is not ready and refuses runs. See [`flows/brain/README.md`](../../apps/tamma-elsa/flows/brain/README.md#the-flow-store). |

The same values can be set under the `BrainCell` config section (`Pool`, `CellId`, `Key`,
`Enabled`, `MaxSkewSeconds`, `PackVersion`, `RunRetentionHours`, `RunMaxAgeHours`,
`RetentionSweepMinutes`);
env vars win. Without a key the routes are not
mapped (404) and the server boots as before. Enabled with a bad pool, id or key fails at
startup.

The cell must listen on the internal network only. The public nginx template hard-blocks
`/internal/` as defense in depth.

## Request checks

Every POST goes through `BrainCellAuthFilter`, in this order:

1. Body larger than 256 KiB → `413`. `/runs/start` and `/runs/report` take 1,024 bytes more, for what the gateway adds to the message of an app.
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
| `POST /internal/brain/v1/workflows/respond` | Answers an `await_human` wait (v2). |
| `POST /internal/brain/v1/workflows/events` | The run's event ledger. Owning seat only. |
| `POST /internal/brain/v1/workflows/active` | The caller's unfinished root runs and what each waits for. Used to resume after a client restart. |
| `POST /internal/brain/v1/workflows/open` | Every unfinished root run of the caller, the longest waiting first, so a person can see and end what still waits. |
| `POST /internal/brain/v1/workflows/continue` | Where a run stands, once more, for a seat whose computer lost the last answer. Nothing moves. |
| `POST /internal/brain/v1/workflows/cancel` | The owning seat ends a run, root or fan-out child, and the children it started. |
| `POST /internal/brain/v1/seats/erase` | Account deletion: deletes every run of the caller's tenant + seat in this pool, any status, with its children. |
| `POST /internal/brain/v1/workflows/evaluate` | Deterministic ambiguity / plan critique / gate scoring. |
| `POST /internal/brain/v1/orc/decide` | Deterministic role, tier and provider choice (cross-provider review). |
| `GET /internal/brain/v1/health` | Pool, cell id, pack version, and the flow set in use (`flows.seq`). `503` with a `reason` while not ready. With `?open_runs=1` also the count of open runs in blocks, see [runs in blocks](../brain-cell/runs-in-blocks.md). Unsigned. |

Status codes the gateway maps: `404` unknown workflow or instance (another tenant's instance
is also `404`), `409` stale bookmark / wrong stage / fan-in mismatch / duplicate delivery / a run this cell cannot read (`run_unreadable`),
`400` bad body, `500` a faulted instance.

## Workflows

| Brain workflow id | Notes |
|---|---|
| `desktop-issue-cycle` | One issue, from plan to delivery. |
| `desktop-subtask` | Child only. One part of a fanned-out non-code issue. |
| `desktop-triage` | Labels or splits an issue. Never starts work. |
| `desktop-requirements` | Desktop pool only. Turns a request into an approved requirements document. Needs v2 and a `run_context`. |
| `desktop-coding` | One task, one tested change, tests first. A child of `desktop-issue-cycle` for each code task (any pool). As a root: Desktop pool only, needs v2 and a `run_context`. |
| `desktop-debug` | Desktop pool only. Finds the cause of a bug, then fixes it. Needs v2 and a `run_context`. See [the `debug` receipt](#the-debug-receipt-desktop-debug). |

A code task's implement stage (kind label `tamma:feature`, `tamma:*-bug`, or none) runs
`desktop-coding` children: one, or one per part when fanned out. A non-code task (`docs`,
`chore`, `design`, `investigation`, `question`, `test`) keeps the single implement step.
Label an issue `fanout`, `epic` or `fanout:N` (2–8) to fan the implement stage out to N
children (`desktop-coding` for code, `desktop-subtask` otherwise). Each stage retries while its budget lasts, then escalates.
`Blocked` escalates at once; more than 40 steps halts. The rules live in
`DesktopCyclePolicy`.

## Run context, resume after restart, and cancel

### `run_context` on `start`

`POST /workflows/start` takes an optional `run_context`. It is **required** for
`desktop-requirements`, `desktop-debug` and a root `desktop-coding`, and optional for every other root. The cell stores it on the instance,
copies it to fan-out children, and returns it on every directive (`run_context` next to
`decision`) and on `/workflows/events`.

```json
{
  "run_id": "run-01",
  "caller": { "tenant_id": "t1", "seat_id": "s1", "seat_tier": "pro", "pool": "desktop" },
  "workflow_id": "desktop-requirements",
  "issue": { "title": "Add CSV export" },
  "protocol_version": "v2",
  "run_context": {
    "device_id": "dev_7f3a",
    "thread_id": "thr_91c2",
    "project_id": "prj_01HX",
    "request_id": "msg_42",
    "origin": "chat"
  }
}
```

| Field | Required | Rule |
|---|---|---|
| `device_id` | yes | The device's public id from `device.json` (never its key). `^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$` |
| `thread_id` | yes | Same rule as `device_id`. |
| `project_id` | no | Opaque. Same rule, and no `/`, `\`, `:`, `..`, leading `.` or `~`: anything path-like is refused. |
| `request_id` | no | The chat message or issue. `^[A-Za-z0-9][A-Za-z0-9._:#/@+-]{0,255}$` |
| `origin` | yes | `chat`, `issue` or `connector`. |

A `start` that reuses another seat's `run_id` is `409 run_id_conflict`. A bad value is `400 invalid_run_context` (an unknown `origin` is `400 invalid_body`). Ownership
stays tenant + seat; the context is for lookup and display only. The ledger records
`run.context_bound` right after `run.started`, carrying only `origin`.

### `POST /workflows/active`

```json
{
  "caller": { "tenant_id": "t1", "seat_id": "s1", "seat_tier": "pro", "pool": "desktop" },
  "device_id": "dev_7f3a",
  "thread_id": "thr_91c2",
  "project_id": "prj_01HX"
}
```

The three filters are optional and only narrow the list. Response (newest first, at most 50; `"more": true` when an open run
that fits is not in it, over the bound or because it is just moving):

```json
{
  "protocol_version": "v1",
  "runs": [
    {
      "run_id": "run-01",
      "elsa_instance_id": "…",
      "workflow_id": "desktop-requirements",
      "workflow_version": "desktop-requirements@1",
      "stage_id": "ask",
      "stage_label": "Waiting for your answers",
      "waiting_for": "human",
      "decision": {
        "kind": "await_human",
        "body": {
          "wait_id": "wait-ask-1", "stage_id": "ask", "kind": "question",
          "reason_code": "clarifying_questions",
          "question": "Tamma has a question about this request.",
          "options": [
            { "id": "answer", "label": "Answer the questions" },
            { "id": "proceed", "label": "Skip: go ahead and state the assumptions" },
            { "id": "escalate", "label": "Hand it to a person" }
          ],
          "expires_at_ms": 1767225600000,
          "questions": [
            { "id": "r1q1", "text": "Which users can export?", "options": ["Admins", "Everyone"] }
          ]
        }
      },
      "round": 1,
      "bookmark_token": "…",
      "run_context": { "device_id": "dev_7f3a", "thread_id": "thr_91c2", "project_id": "prj_01HX", "request_id": "msg_42", "origin": "chat" },
      "started_at_ms": 1767139200000,
      "updated_at_ms": 1767139260000
    }
  ]
}
```

- `waiting_for` is `human` (`decision` is `await_human`), `step` (`decision` is `execute`, the
  step to run) or `children` (no `decision`; the three fields below).
- The wait in `decision` is the one `next-step` answered, with every field it had there:
  also `binds`, `question_fill`, `questions_from`, `reads_stages`, `action_key`, `assumed`, `assumptions`,
  `allow_auto_answer` and `answer_stays_local`. `expires_at_ms` is 0 when the wait has no deadline.
- Each run is read on its own. When what a run stored for its step or wait cannot be read (a
  type or field from a newer engine after a cell rollback, such as `forge_action`, or a corrupt
  row), the run is still listed, with every other field, but without `decision`, and with
  `"decision_unreadable": true` and `"decision_unreadable_reason"`: `not_decodable` (the stored
  JSON does not match this engine's types) or `not_readable` (reading it failed another way).
  `waiting_for` stays `step` or `human`. Both fields are absent on a run that reads, and the
  seat's other runs are listed as usual. The cell logs a warning with the run id, the instance id
  and the error type, never what was stored. A child in `children` is marked the same way.
- A run that waits for children has:
  - `child_instance_ids`: every child of the open stage.
  - `children`: one entry per unfinished child that waits for something, in the same shape as a
    root and nested, each with its own step or wait and `bookmark_token`.
  - `child_states`: `{child_run_id, state, target?}` per unfinished child. `state` is `running` or
    `waiting_for_person` (also when a child of that child waits for one). A stage with `for_each`
    also lists its finished children, as `ended`, and gives each child's `target`. In any other
    stage a child that is in `child_instance_ids` but not here has finished.
- `round` is the number of question rounds (`desktop-requirements`) or hypothesis rounds
  (`desktop-debug`); 0 for other workflows.
- Only unfinished root runs of the caller's tenant **and** seat in this pool are listed. Anyone
  else gets `{"runs": []}`, never an error. Nothing is resumed: the client answers with the
  normal `respond` / `next-step` calls, using the `bookmark_token` from this list.

### When a run cannot be loaded

Next-step, respond, resume, events and cancel load the run first.

| Answer | Meaning |
|---|---|
| `404 unknown_instance` | The run does not exist, or it is another tenant's, seat's or pool's. The client may let it go. |
| `503 instance_unavailable` | The run could not be loaded right now, for example because the database did not answer. Nothing was changed; ask again. The cell logs why. |
| `409 run_unreadable` | The run loaded, but this cell cannot read what it waits for: its step, its wait or its directive. This happens when a newer engine stored it before a cell rollback (an unknown `exact_calls` type, such as `forge_action`), or when the row is corrupt. The body is the same on `next-step`, `respond` and `orc/decide`: `{"error": "run_unreadable", "reason": "not_decodable"}` or `{"error": "run_unreadable", "reason": "not_readable"}`. `not_decodable` means the stored JSON does not match this engine's types; `not_readable` means reading it failed another way. `reason` is the field `503 flow_unavailable` and `subflow_unavailable` already use. `needs_newer_cell` carries a number (`required_engine`), so its field does not fit. Nothing was changed and nothing was resumed, so the run stays suspended for a cell that can read it. Asking this cell again gives the same answer. `next-step`, `respond` (an answer, a resume, an expiry) and `orc/decide` check this before anything else, after `needs_newer_cell`. `/workflows/cancel` still ends such a run. `/workflows/active` lists it with `decision_unreadable` (see above). The cell logs a warning with the run id, the instance id and the error type, never what was stored. |

A child that cannot be loaded gives the same `503` when its parent takes in its result or expires.

An event list that cannot be read is never overwritten. `/workflows/events` then answers `200` with no events and
`"history_incomplete": true`, also for a run that has ended. When the run's next event comes, the cell sets the
unreadable list aside as it is, logs an error without its content, and goes on in a new list. The answer keeps
`"history_incomplete": true`, and the new list starts with the event `run.history_incomplete`. The event numbers go on from the last one that can still be seen.

### When a run has already ended (engine 21)

| Call | Answer |
|---|---|
| `respond` with `resume_state` | `200` with how the run ended: `complete`, `not_delivered`, `escalate` or `halt`. It changes nothing and can be asked again. |
| `respond` with an answer to a wait | `200` with the ending when the cell ended the run, or when the flow uses routes. Otherwise `409 instance_finished`. |
| `next-step` | `409 instance_finished`. Ask with a resume. |

A run that faulted, or whose cancel stopped half way, has no ending to tell and stays `409 instance_finished`.
So does a child of a coded flow that was not at a client step when its parent's window expired: the cell cancels it without recording an ending.

With an ending, `"ended_by_cell": true` beside `decision` says that the cell ended the run: a cancel of the run or its
parent, a question or step that ran out of time, or the cell's deadline. Then no receipt or answer with that ending is
on its way. It is left out when a receipt or an answer ended the run. It is also left out when a timer ended the run
before engine 21, because that was not recorded.

From engine 23, an ending also has `"accepted_open_findings": ["check", "confirm"]` beside `decision` when a person chose to
go on, or to finish, while something found was still open: a review problem, a known issue, tech debt or an unchecked
criterion. It lists the ids of the stages where they chose so, each once and in order, whatever the ending is, a cancel included. The client can show
in its report what was left open on purpose. It is left out when there is none. Only a flow of the catalog engine has it, on a choice with
`accepts_open_findings`. Each child run has its own list in its own ending. The end event in the tenant's stream has the list as `acceptedOpenFindings`.

### A step that waits for a person (`step_waits_for_person`)

The cell doesn't see a card on the computer, such as a permission during a coding turn. To it that is a step without
news, and after `ParkedRunHours` (24) it closes the run. So the client says so on `respond`, with a `resume_state`, at an `execute` step:

- `step_waits_for_person: true`: until it is over, no clean-up closes or deletes the run, the runs above it or the ones
  beside it. The first `true` sets the time; `expired: true` gets `409 awaiting_human`.
- `false`: over. The 24 hours and retention count again from now. The step's receipt does the same, so a lost `false` does no harm.
- Reports have no order of their own: a late repeat of `true` after `false` marks the same step again, until its receipt. So
  the client sends them one after the other, and repeats only the newest.

The answer is that of any resume: the same step under the same bookmark. The run keeps only the bookmark and the time,
no text. `active` has it as `step_waits_since_ms`, `open` as `waits_for_person` without a `wait_kind`. It is
`409 not_resumable` at anything but a step, `409 stale_bookmark` for a step that is over, and `400 invalid_response` without a
`resume_state`. An older cell ignores the field.

A run that is closed for being quiet ends `halt`, `run_expired`, with `reason_code: "no_news"`. So do the runs below it that
are closed with it.

### `POST /workflows/open`

```json
{ "caller": { "…": "…" }, "after": { "waiting_since_ms": 1766600000000, "run_id": "run-00" } }
```

A run at a question is kept until a person answers or cancels it, also when the computer that has its token is gone.
So this list leaves out none of the caller's unfinished root runs, not even one that stopped while it moved or whose
stored wait cannot be read (`active` leaves those out or only marks them). At most 100, the longest waiting first; `more` says that there are others,
and `after` (the two values of the last run of the page before) asks for those. Leave it out for the first page.

```json
{
  "protocol_version": "v1",
  "runs": [
    { "run_id": "run-01", "workflow_id": "desktop-issue-cycle", "workflow_version": "desktop-issue-cycle@1", "flow_id": "desktop-issue-cycle",
      "stage_id": "implement", "stage_label": "Implementing", "waiting_for": "children", "waits_for_person": true,
      "wait_kind": "action_approval", "reason_code": "action_approval_required", "action_key": "git.commit", "wait_id": "wait-ok-3",
      "waiting_since_ms": 1766600000000, "started_at_ms": 1766500000000, "run_context": { "…": "…" } }
  ],
  "more": false
}
```

`waiting_for` is what the root is at. `waits_for_person` is also true when a run below it asks; `waiting_since_ms` is then when the
oldest open question was asked, and without a question when the run last moved. `wait_kind`, `reason_code`,
`action_key` and `wait_id` are those of that question, absent without one. The list has no question text, step, token or instance id.

### `POST /workflows/continue`

```json
{ "run_id": "run-01", "caller": { "…": "…" }, "elsa_instance_id": "…" }
```

For a client that lost the answer to its last call and has only the run's id. Answers what the last answer said: the current
step, the open question, or the parts the run waits for, with the bookmark it already has. For a run that has ended it answers
the ending, as `respond` does. It never moves the run, does not touch when it last moved, and does not start the 24 hours of a
quiet run again. Root runs and parts alike.

One exception: a run that was cut off just before it started its parts starts them now, since the answer that was lost would have.

- **What may have happened:** the step may have been done before the answer was lost. The cell cannot know. The client checks
  that before it repeats a push, a pull request or a merge.
- **Ownership:** as every other call: tenant, pool and seat. Anyone else gets the `404 unknown_instance` of a run that never was.
- **Event:** each use is recorded as `run.continued`, but not on a run that has ended.
- The gateway gives the client a new token with the answer and refuses every older one. The cell knows nothing of tokens.

### `POST /workflows/cancel`

```json
{ "run_id": "run-01", "caller": { "…": "…" }, "elsa_instance_id": "…" }
```

Without `elsa_instance_id` the seat cancels a root run by its `run_id` (from `open`): the same cancel, with the same answers and
the same owner check. A part of a run is cancelled with its own instance only. A request with neither `run_id` nor `elsa_instance_id` is `400 invalid_cancel`.

Answers the run's terminal directive:

```json
{
  "elsa_instance_id": "…", "bookmark_token": "done:…",
  "workflow_version": "desktop-requirements@1", "pack_version": "…",
  "decision": { "kind": "halt", "body": { "code": "cancelled", "message": "Cancelled by the user." } },
  "run_context": { "…": "…" }
}
```

The owning seat can cancel a root or a fan-out child (for example a `desktop-coding` child of
`desktop-issue-cycle`). The cell cancels the Elsa instance and every child it started, removes
their bookmarks and timers, and records `run.cancelled` then `run.finished`
(`outcome: "cancelled"`). On `run.cancelled`, `reason_code` is `cancelled` when the seat asked
and `parent_cancelled` on a child its parent's cancel ended.

- **An action on its way:** `body` has `"open_actions": ["merge_pull_request"]` when a step with those actions was handed out,
  in the run or below it, and no receipt had come. They may have been done all the same. So has a run that the cell closes
  for being quiet (`run_expired`), and a run below one that ends like this. A part that was ended before, on its own, does not count. A receipt that comes later gets `409 instance_finished`; a resume
  then answers the ending. Left out when there was none, and by a cell from before it.
- **What it had done:** a cancel by `run_id` alone also answers `"done_actions": ["push"]` beside `decision`: the actions that
  the receipts of the run and of the runs below it reported as done, whether this cancel ended it or it had ended before.
- **Ownership:** the same as every other call: tenant, pool and seat. Anyone else gets
  `404 unknown_instance` (runs started before seats were recorded included).
- **Idempotent:** a second cancel answers the same halt, and finishes a cancel that stopped half
  way. A run that already finished another way answers its own terminal directive (`complete`,
  `escalate`, `halt`, `not_delivered`) with its `done:` token. There is no `409` for a finished run.
  An instance Elsa faulted has no terminal directive and stays `500 instance_faulted`, as on every
  other call.
- **Seat:** a run with no recorded seat (started before seats were recorded) cannot be cancelled
  through this route; it ends by expiry or retention.
- **Interrupted cancel:** if a cancel stops after Elsa cancelled an instance but before the
  bridge wrote its terminal, the next cancel (of it or of its parent) finishes it, and fan-in
  counts it as `halted`. A storage error while cancelling a child fails the parent's cancel
  before the parent is marked, so a retry walks the children again.
- **Fan-in:** a cancelled child ends with outcome `halted`. Its parent stays at fan-in; the client
  reports the child as `halted`, and the parent (v2) halts with `cancelled` and the child's message,
  which says who cancelled it. The same holds when a child ended by "Cancel the run" at its own
  question. A child that halted for another reason still ends the parent with `child_not_completed`. Claiming
  another outcome for it is `409 child_outcome_mismatch`.
- **Locks:** a child cancel takes only the child's lock. A parent cancel takes the parent's, then
  each child's, so the order is always parent → child.

### `complete` with a body

`desktop-requirements` and `desktop-debug` finish with a body on `complete`. `desktop-triage`
sends one only to name `desktop-debug`. Every other workflow still sends the unit form
`{"kind":"complete"}`. A run that assumed something always has a body (see `assumptions` below). Requirements:

```json
{
  "kind": "complete",
  "body": {
    "stage_id": "complete",
    "document": { "kind": "summary", "sha256": "…", "byte_len": 1830, "summary": "" },
    "assumed": false,
    "next_workflow_id": "desktop-issue-cycle"
  }
}
```

`next_workflow_id` is `desktop-debug` when the last `assess` receipt reported
`requirements.cause_unknown: true` (a bug report whose cause is not known), otherwise
`desktop-issue-cycle`. `desktop-triage` reports `triage.cause_unknown` on `decision.draft`; when it is
true and the kind is a bug kind, its v2 `complete` is `{"kind":"complete","body":{"stage_id":"done","assumed":false,"next_workflow_id":"desktop-debug"}}`.

The document stays on the computer; the cell keeps its hash. The client starts
`next_workflow_id` itself with the same `run_context`.

`desktop-debug`:

```json
{
  "kind": "complete",
  "body": {
    "stage_id": "complete",
    "document": { "kind": "summary", "sha256": "…", "byte_len": 2210, "summary": "" },
    "assumed": false,
    "fix": { "kind": "patch", "sha256": "…", "byte_len": 940, "summary": "" },
    "regression_test": { "kind": "test_report", "sha256": "…", "byte_len": 610, "summary": "" }
  }
}
```

`document` is the reviewed root-cause document. `regression_test` is the reproduction's test
report; it is absent when the user chose to go on without a reproduction.

### `assumptions` (coded Desktop flows, engine 20)

What Tamma chose where nobody stated a preference. Never part of the person's answers.

```json
"assumptions": [
  {
    "description": "Exports get a header row.",
    "about": "header row", "ask_id": "r1q2", "chose": "add one",
    "keeps_existing": false, "changes": "exports had no header", "why": "the importer needs it"
  }
]
```

| Where | Meaning |
|---|---|
| `issue.assumptions` on `start` | What was assumed before this run. |
| `receipt.assumptions` on `next-step` | What this step assumed. Added to the run's list. Only the `write` step of `desktop-requirements` reports the full list, which replaces it, also when empty. |
| `assumptions` on an `await_human` body | On the approval of `desktop-requirements`, the plan approval of `desktop-issue-cycle` and its final-acceptance question. The question text names the ones that may change existing behaviour. At the level of the wait, beside `question` and `questions`. **Never inside a question object**: a client that allows only `id`, `text` and `options` there cannot read the whole reply. |
| `assumptions` on a `complete` body | The run's list, for the next workflow and to show the person. A run that asked for no approval shows it only here. |

The cell always sends `description` and `keeps_existing`; the other keys are there when known. It reads the
list without ever refusing the message: unknown keys are ignored, a plain string is a description, and
an entry without `keeps_existing: true` counts as one that may change existing behaviour. A list
with entries of which none can be read counts as not sent. Secrets and personal data in the texts are redacted
before they are stored. At most 16 are kept. The field is left out when there is nothing in it, so an older client sees no change. The text is
in no log and no event. The gateway has to pass the field on in both directions.

`answered_by` on `respond` decides who an answer is from: `user` is the person, `auto` the Orchestrator.
Without it the author stays unknown, in the briefs, in `coding.deferred_by` (`unknown`) and in the events
(no `answered_by`). It is never taken for the person.

### What settled an open point (`settled_by`, engine 25)

`receipt.requirements.settled_by` on the `ask` step of `desktop-requirements`, when it brings no question that is new or still open.
If it brings one, the question wins. Only a flow version with `untilAnswered: true` reads it.

| Value | Meaning | The document |
|---|---|---|
| `answers` | The person's own recorded answers cover every open point. | written, not marked as assumed for it |
| `left_to_tamma` | The person left the open points to Tamma. Also when they answered some and left the rest: only the ones they left are marked as assumed. | written, `assumption_reason: left_to_tamma` |
| left out, or any other value | Nothing is settled. An unknown value is no error, and never counts as settled. | not written: `ask` comes once more, as a step of its own, and then the person gets a general question |

**The cell cannot check `answers`.** A client may send it only when each open point links to a recorded answer of the person that covers
it. If any link is doubtful, it leaves the field out.

A client declares the capability `requirements_settled_by` on `start` when it sends the field and names the open point on the second
`ask`. A version with `untilAnswered: true` needs it; see "Requirements without a round limit" in `flows/brain/README.md` for what a
client without it gets.

### Who may answer a wait (`marked_answers`, engine 20)

A client that lists `marked_answers` in `capabilities` on `start` gets the coded Desktop flows' waits with
`"orchestrator": true` on the options its Orchestrator may pick. The run keeps this, and its child runs have it too.
Then an `auto` answer for any other option, or an answer without `answered_by`, is refused with
`400 approval_requires_user`; the wait stays open and the client asks the person. The person may pick every option.

| Flow | Options the Orchestrator may pick |
|---|---|
| `desktop-requirements` | `answer`; `change` until as many changes were asked for as the flow allows (`maxChangeRounds`, else its question rounds, 3 by default); `approve` only when no assumption may change existing behaviour. At `questions_unsettled` (engine 25): `answer` while automatic answers still get somewhere. An answer there without `answered_by` is `400 approval_requires_user` for every client |
| `desktop-coding` | the marked outcomes at `refusal_disputed`; `retry` at `needs_debug`, once at a `blocked` stage, and in a stuck self-review whose one extra round is not used up |
| `desktop-debug` | `answer`, `proceed`, `no_repro`, and `retry` once at a `blocked` stage and in a stuck fix review whose one extra round is not used up |
| `desktop-issue-cycle`, `desktop-subtask`, `desktop-triage` | none |
| each coded flow | `escalate` wherever the wait has it: it hands the question to the person (see below) |

`escalate` from the Orchestrator (`answered_by: "auto"`) does not end the run, for any client: the same wait stays open and is the
person's. No option is marked any more, and any answer but the person's (`answered_by: "user"`) is `400 approval_requires_user`. In
a requirements run with `untilAnswered`, questions that were not the person's yet come back as `questions_unsettled` with a new `wait_id`. From the
person, `escalate` stops the run, as before. An answer without `answered_by` is nobody's: it is refused where only the person may answer and
for a client with `marked_answers`; elsewhere it means what it always meant. In a catalog flow a choice that ends the run is never the
Orchestrator's, so there the client shows the question to the person and sends nothing. `needs-human` in `desktop-triage` is another
thing: it labels the issue for a person and finishes.

An automatic `retry` that brings nothing new is asked again once: one without `answer` at `needs_debug` or in a stuck review, or at
`needs_debug` the same `answer` as before. The second one in a row makes the question the person's, and no option is marked any more.
A person's `retry` needs no `answer`: the run goes on, and the next step is told that the person's words may be in the thread on that
computer. A missing `answered_by` does not count as the person. In `desktop-debug` the text of an answer is dropped, as everywhere in that flow; the
run is only told that a direction was given.

Everywhere else `retry` and `more_info` start the attempts or rounds over, so they are the person's: `retries_exhausted`,
`same_result_after_answer`, `step_failed`, `evidence_missing`, `fix_rejected`, `fix_masks_symptom`, `round_cap_reached`,
`not_reproduced` and `no_root_cause`. At `blocked`, an automatic `retry` keeps every counter as it is.
When the same stage is blocked again and no step succeeded since, `retry` there is the person's.

A flow of the catalog engine says itself which asks the Orchestrator may answer (`"answers": "orchestrator"`), and there the marks hold for every client,
with or without `marked_answers`: any other automatic answer, and one without `answered_by`, is `400 approval_requires_user`. The same limits hold:

- An automatic `retry` keeps the stage's attempts and counts as one of them, also when an `else` leads to it. With none left, `retry` is the person's,
  whichever route led to the question. `max_retries` is for the whole run: retries after a failure and automatic ones count together.
- A stage with `max_retries: 0` has one automatic `retry` per question, until a step succeeds and the run goes on, or a person answers one of the stage's questions. An ask inside a choice or an `else` is a question of its own.
- `retry` with `attempts`, a `goto` with `reset`, and a loop without `max` are the person's, also when they are reached through `else`.
- A choice with `accepts_open_findings` (engine 23) is never marked for the Orchestrator, also when it is reached through `else`. Only the person's answer takes it.
- A `goto` with a `loop` is judged by what it does now: goes round while the loop has a round left, and takes its `else` once the loop is at its `max`.
- A run that waits with an option an earlier cell marked asks again when an automatic answer picks it and it is the person's now.

So no automatic answer gets a run past its limits, stops it, approves or declines an action, or finishes work as done with open findings.
A deadline changes none of this: when it passes, the wait takes its own expiry path.

A client without `marked_answers` gets no marks, and these waits take the answers they always took, except that an automatic `escalate`
hands over, as above. One more rule holds for every client: the `desktop-issue-cycle` questions `unverified_change` and `same_result_after_answer`, and the
`desktop-coding` question `red_tests_edited`, take only `answered_by: user`. The question `refusal_disputed` always has
its marks, and they always hold.

### "Change something first" (`approval_changes`, engine 26)

A client that lists `approval_changes` in `capabilities` on `start` can answer the approval of a commit, push, pull request or
merge with `request_changes`: the work goes back with what the person wrote, and the approval is asked again for the new version.
This holds for `desktop-issue-cycle`, `desktop-subtask`, `desktop-coding` and `desktop-debug`, also below a catalog flow. The run keeps it, its child runs have it
too, and it then needs engine 26, since an older cell would take the choice for a "no".

- `request_changes` ("Change something first") comes after `approve`. At the question about a denied commit it replaces `retry`. It
  has no `action_key` and no `orchestrator`; anything but `answered_by: user` is `400 approval_requires_user`. An `answer` with it is
  dropped before anything is stored: the words stay on the computer.
- The step that does the work again has `rework`: `reason` (`changes_requested`) and the `wait_id` of that approval. It is the same when
  the step is handed out again, and gone once a result came back. For a commit that is the stage that asked; for a push,
  pull request or merge it is `repair`, then verify, sync, review and accept as after any repair, and the approval again.
- It counts nowhere: no attempt, no review round, and every count starts over. It can be asked any number of times. An
  approval from before does not hold for the changed work.
- `changed: false` on that step's receipt says that nothing changed. The approval then comes back at once, with
  "The work came back without a change. What was tried and why nothing changed is in the thread on this computer." before its
  question. The step's brief asks for that explanation. It is about the person's own words, so the client shows it and does not send it.
  Left out, the run goes on.
- A subtask asks for its own approvals, on its own instance, while the parent waits; neither is closed for it. `abort` at a denied commit in a
  child ends the parent too, without a second question.
- `approval_changes` on `next-step`, `respond` and `continue` says whether the client of that request declares it. `false` is
  `422 client_update_required`, before anything is taken; left out means that nobody asked. `cancel` needs nothing.

Without the capability nothing changes: no option, and a child run ends at an action that needs approval, as before.

### Which option is an approval (`approves`)

An option with `"approves": true` approves the action the wait asks about. It is left out otherwise, and left out means that it is
**not** an approval, whatever its id and also when the run goes on after it.

| Wait | Approves |
|---|---|
| A gate of a catalog flow that names a `human_approval_action` | each choice whose route is `next`; without `choices`, `approve` |
| The approval before a step | `approve` |
| A step that came back with `needs_approval` | what runs the step again: `approve`, or in a route with its own `choices` each one that is `retry` |
| A coded flow's wait of the kind `action_approval` or `plan_decision` | `approve` |
| Everything else: a gate that names no action, an ask after a failure, an escalation, a question | none |

A gate without `human_approval_action` asks a question, such as `ask_person` of `requirement-question`: its answer goes to `next` and approves nothing.
That also holds for one without `choices`: its `approve` has no mark. No published flow has such a gate; one that asks for an approval must name the action.

This is not what decides whether a later step may use a locked text (`hash.match`). There any choice that goes on counts, also a "no": a
flow may post the rejection the person saw. So a client must not refuse such a step because the answer had no `approves`.

The run keeps the options of an open wait of a catalog flow. A wait that an older cell opened has no mark until it is asked again.

### What a wait is for (`purpose`) and what each option stands for (`action_key`)

A wait carries `purpose` beside its `kind`:

| `purpose` | Waits |
|---|---|
| `approval` | an action, the plan, the requirements, the finished work, a commit that needs approval or was denied, changed red tests |
| `technical_stop` | the run cannot get further by itself: a blocked or failed step, attempts spent, a review that is stuck or out of rounds |
| `question` | only an answer settles it: open questions, and a catalog gate that names no action |

An option carries `action_key`, the action of the client's matrix that picking it stands for. The wait's own `action_key` is
something else: it is what the run asked for, and the answer to a settle is checked against it.

| Option | `action_key` |
|---|---|
| Approve the plan / accept the finished work | `doc.accept.plan` / `doc.accept.review` |
| Approve a commit, push, pull request, merge | `git.commit`, `git.push`, `forge.pr.create`, `forge.pr.merge.default` |
| Skip it and merge locally | `git.merge.local` |
| Go on with a stuck review, or one more round | `review.settle.revise` |
| End a stuck review with a known issue or tech debt; accept tests or code when out of rounds | `review.settle.diff.accept_minor`, `_major` or `_protected`, by the open findings |
| Accept a root cause when out of rounds | `review.settle.accept_minor`, `_major` or `_protected`; `doc.accept.diagnosis` when nothing is open |
| Approve in `git-commit-push` / `repo-hygiene` | `repo.commit` / `repo.untrack` |
| A catalog gate's choice that approves | its `human_approval_action` |

- The cell does not know which branch a merge goes to, nor whether `repo-hygiene` takes files out of Git. It names the action with the higher level.
- No option of a denied commit or of changed red tests has an action: the person's rules said no, or only the person may say yes. Stopping never has one.
- Accepting work with a critical or security finding has none either, nor does a direction once the one automatic round is used, nor
  anything on a card the Orchestrator handed over for good. Only the person may do those.
- `purpose` never lowers what an option's key requires. A `technical_stop` can offer to accept something: that option is judged by
  its own key, on any card. One that accepts something and has no key is the person's, so a missing key is never a sign that an option
  is harmless.
- A client that finds no `purpose` or `action_key`, or one it does not know, leaves the answer to the person. A wait that an older
  cell opened has neither.
- Neither field changes who may answer: the marks (`orchestrator`) and the rules above stay as they are.

### More outcomes of a commit (`accepts_action_outcomes`, engine 24)

A step may name `action_outcome` values it takes beyond `done`, `needs_approval` and `denied`, at most 16 plain ids. Today only the step
of a commit stage of a catalog flow does: `["nothing_to_do"]`. It is left out when empty, and a client sends no other value.

The receipt is `{"status": "failed", "action_outcome": "nothing_to_do", "notes": "git_action.nothing_to_commit"}`. The cell drops the note. Its
own reason, with the same name, is in the `action.outcome` event. Where the run goes is in the
[flow README](../../apps/tamma-elsa/flows/brain/README.md#nothing-to-commit-nothing_to_do-engine-24).

A value the cell does not know is `400 invalid_body`. Nothing is recorded and the step stays open, so the client can send the receipt again without it.

### Absent project checks (`checks_absent`, `accepts_checks_absent`, engine 28)

A step whose checks ask for `build` or `lint` lists those names in `accepts_checks_absent`, left out when empty (`typecheck` stays a
legal value of the closed `checks_absent` set, though no engine step asks for it today). This applies to `desktop-issue-cycle` and
`desktop-subtask` `verify` (`["build", "lint"]`) and to catalog stages whose `proof_kind` is `lint_passed` or `tests_and_lint` or
whose `verify_gate` asks for `build` or `lint`. `desktop-coding` (checks with status `n/a`) and `desktop-debug` (lint may be missing)
keep their behaviour unchanged.

A receipt may carry `checks_absent`, a list of names from `build`, `lint`, `typecheck` (duplicates ignored, at most 16 entries, `null`
treated as empty) — each a check the project does not define. A check that is defined but whose command is missing or cannot run is
failed, or a missing tool; it is not absent. Any other value or shape, `tests` included, is refused with `400 invalid_checks_absent`
and the step stays open. `/evaluate` checks `checks_absent` the same way without changing scores or verdicts.

- A step that requires `lint` passes that requirement when `lint_passed` is `true` (and `lint` is not in `checks_absent`), or when
  `lint_passed` is missing or `null` and `lint` is in `checks_absent` and the issued step accepted it.
- `build` has no pass flag of its own: with `status: succeeded` the client states that the build passed, or that it is absent
  when `checks_absent` names it.
- `lint_passed: false` with `lint` in `checks_absent` still routes `needs_revision`. `lint_passed: true` with `lint` in `checks_absent`
  on a step that accepted `lint` is a contradiction and counts as `failed`.
- A name the issued step did not accept changes nothing: the check stays missing. Missing or failing tests stay strict.
- The next issue-cycle review brief names absent checks in one sentence. A later verify replaces that result.

### The `debug` receipt (`desktop-debug`)

Every `desktop-debug` step receipt may carry a `debug` object. The cell keeps only these closed
values, ids, counts and the document hashes; `notes` and document summaries are dropped. An
unknown value is `400 invalid_receipt`.

```json
{
  "status": "succeeded",
  "documents": [ { "kind": "other", "sha256": "…", "byte_len": 1200 } ],
  "tests_passed": true,
  "review_approved": true,
  "debug": {
    "verdict": "ready",
    "environment": "target_runtime",
    "questions": [ { "text": "…", "options": ["…"] } ],
    "evidence": "enough",
    "checks": [ { "check": "logs", "status": "done", "commands": 2 } ],
    "instrumentation_added": true,
    "reproduced": true,
    "hypotheses": [ { "id": "h1", "rank": 1 } ],
    "results": [ { "id": "h1", "result": "confirmed", "predicted": true, "variables": 1 } ],
    "sections": ["cause", "evidence", "ruled_out", "blast_radius", "instrumentation", "observability_followups"],
    "instrumentation": "removed",
    "repro_passed": true,
    "masking": [],
    "matches_root_cause": true
  }
}
```

| Field | Stage | Values |
|---|---|---|
| `verdict`, `environment`, `questions` | `intake` | `ready` \| `clarify`; `local` \| `target_runtime` \| `staging` \| `prod`; 1–5 questions (same limits as requirements) |
| `evidence` | `gather` | `enough` \| `thin` (thin → `instrument`) |
| `checks` | `gather`, `instrument`, `reproduce`, `fix`, `verify` | `check`: `logs`, `data`, `config`, `changes`, `traces`, `instrumentation`, `request_ids`, `repro`, `error_handling`, `logging`, `tracing`, `regression_test`, `failure_path_tests`; `status`: `done` \| `failed` \| `unavailable` \| `not_applicable`; `commands` ≥ 1 when it ran |
| `instrumentation_added` | `instrument`, `experiment` | bool |
| `reproduced` | `reproduce` | bool |
| `hypotheses` | `hypothesize` | up to 5, unique opaque `id` (`^h[0-9]{1,2}$`) and `rank` (1–5) |
| `results` | `experiment` | `confirmed` \| `ruled_out` \| `inconclusive`; `predicted` must be true and `variables` 1 |
| `sections` | `root_cause` | all six codes above |
| `instrumentation` | `fix` | `removed` \| `kept` (required when the hunt added instrumentation) |
| `repro_passed`, `masking`, `matches_root_cause` | `fix`, `verify` | `masking`: `catch_all`, `disabled_feature`, `skipped_test`, `weakened_test`, `symptom_suppressed` |

The investigation, fix and verify stages must also carry at least one non-empty document (the
commands and their summarized output); `reproduce` needs a `test_report`, `fix` a `patch` plus a
separate evidence document. `tests_passed`, `lint_passed` and `review_approved` are kept. A
`succeeded` receipt with one of them `false` is the step's answer (a rejected root cause or fix),
not a failed step. A `succeeded` receipt for a `review` stage of `desktop-debug`, `desktop-issue-cycle`
or `desktop-subtask` that leaves out `review_approved` is a failed step. Only these coded flows read the
stage id: in a store (catalog) flow a stage named `review` needs `review_approved` only when its `kind`
is `review_vote` or its `proof_kind` is `review_approved` (`CatalogFlowPolicy`). Which checks each stage must report, and which must have run, is in
`DesktopDebugPolicy.RequiredChecks`. For checks listed in `DesktopDebugPolicy.MustRunAllowingNotApplicable`
(`fix`/`logging`), `desktop-debug` also accepts `not_applicable` when `commands` ≥ 1 (with `0` commands it
reports `commands:logging`; `unavailable` and all other must-run checks stay refused, and the SaaS `debugging`
fix run keeps `DebugChecklist.FixMustRun` strict). A receipt missing any of it is sent back as a revision with
the missing codes in the next brief; after 3 tries the run escalates with `evidence_missing`.
Answers to `desktop-debug` waits stay on the computer, like requirements and triage.
When a client declares `settle_choices` at start (inherited by spawned children), a `desktop-debug` settle
step without a usable settle answer advances from `settle` to `settle_orchestrator` and then to the person's
wait (`review_settle_person`, or `stuck` / `round_cap_reached` for a loop settle); when `settle_choices` is
declared without `marked_answers`, those waits are person-only. Without `settle_choices`, runs keep the
existing settle retry behaviour.

`desktop-coding` also finishes with a body: `body.coding` carries `tests_written`,
`red_tests_failed`, `red_rewrites`, `red_tests_changed`, `debug_rounds`, every checklist item's
final `{stage_id, id, status}`, and the reported documents (hashes only). The evidence text stays
on the computer.

### `desktop-coding` receipts

Every `desktop-coding` receipt carries `coding.checks`, one entry per checklist item of the
stage: `{"id", "status": "done" | "n/a" | "failed", "evidence"}`. Evidence is the commands that ran
and a short summary of their output (8–1000 chars). A succeeded receipt that lacks evidence for any
item is sent back (it spends the stage's retry budget). The cell refuses a receipt with `400
invalid_receipt` when it has more than 16 checks, an id outside `[a-z][a-z_]{0,31}`, an unknown
status, evidence over 1000 chars, an unknown `fail_reason`, or a malformed sha256.

| Field | Stage | Meaning |
|---|---|---|
| `coding.tests_written` | `red` | New or changed test cases for the task |
| `coding.tests_failed` | `red` | How many of them failed, from the run output (never the count written) |
| `coding.fail_reason` | `red` | `assertion` or `missing_code` (accepted); `test_error` or `environment` (sent back) |
| `coding.red_tests_sha256` | `red`, `green`, `refactor` | sha256 over the red test files, sorted by path, path then content |
| `coding.red_change_reason` | `green` | Why the red tests had to change (≤ 500 chars). Without it, a changed hash is rejected; with it, a reviewer decides |
| `coding.red_change_repeat` | `red_review` | Only `criterion_backed`: the client had already refused and put back this change, and it came again with a reason that names an acceptance criterion. Left out otherwise. Any other value is `400 invalid_receipt`; at other stages it is dropped |

With `review_approved: false` and `red_change_repeat` a v2 root pauses with `await_human` reason `red_tests_edited` (engine 21).
The options are `restore_red_tests`, `approve_red_edit` and `abort`, for the person only. An approval holds for the
`red_tests_sha256` that was reviewed; a different change is reviewed again. A child or v1 run goes back to green as before.

#### A refusal is not debugged (engine 21)

Only a measured failure leads to the debug child or `needs_debug`: `tests_passed: false` at `green` or `verify`, or a
`failed` item other than `lint` in `coding.checks` at `verify`. Report `tests_passed` only from a run the client measured.

Every other result of `green`, `verify` or `red_review` that is not accepted is a refusal: changed red tests, missing evidence, a
missing hash, a rejected change to the red tests, or `failed` with no measured failure. Refusals have a count of their own, with the same limit (3).

| | v2 root | Child or v1 |
|---|---|---|
| 3 measured failures, with or without refusals in between | debug child or `needs_debug` | escalates with `needs_debug` |
| 3 refusals, and in the last one the tests pass with the red tests changed and no reason | `red_tests_edited`, about the hash in that result | escalates with `red_tests_edited` |
| 3 refusals, any other last one | `retries_exhausted` | escalates with `retries_exhausted` |
| `green` is `blocked` and the tests pass with the red tests changed and no reason | `red_tests_edited`, at once | escalates with `blocked` |

A client gets `red_tests_edited` here only when it lists `red_tests_edited` in `capabilities` on `start`: the person can answer
that question in it. Another client is asked `retries_exhausted` or `blocked` (`retry`, `abort`). The question names the
changed tests, and `retry` sends `green` back to restore them; it approves nothing. A run that started before engine 21 counts as one
without the capability. Approving accepts the change and clears the refusals, not the reply: unless that `green` succeeded with all its evidence, it runs again,
held to the approved hash. The question after `red_change_repeat` needs no capability, since only a client that knows it sends that value.

#### A refusal can be disputed (engine 22)

Only for a client that lists `refusal_dispute` in `capabilities` on `start`, on a version of the flow with `refusalRoutes`.
Otherwise everything is as in engine 21 and the fields below are left out.

1. **The step says what was refused.** `refusal` on the next step has `refusal_id`, `code`, `stage`, `step_seq`, `subject_sha256`,
   `measured_seq` and `dispute_allowed`. The client can name a refusal of its own the same way, with `refusal` on the receipt (`code`,
   `subject_sha256`, `measured_seq`). Refusals are named at `red`, `green`, `refactor` and `verify`.
2. **The agent disputes it.** The receipt carries `dispute`: `refusal_id`, `dispute_id`, `claim_code`, `evidence_sha256`,
   `evidence_count` and, for a change to the tests, `reason_sha256`. The claim, the reason and the references stay on the computer.
3. **The client measures again.** The same receipt can carry `verification`. Then no other step is needed, so a client can
   dispute by itself, before a model turn. When it is missing, or its `measured_seq` is not higher than every number the client sent before, the cell sends
   the stage `verify_refusal` once, with one call `verify_refusal` that no model answers. Its answer counts only with `status: succeeded`.
   Without a usable answer, or when the verdict is `inconclusive` and only `refusal_agreed` and `unsettled` are allowed, the refusal stands: a normal retry of the stage, and nobody is asked until the attempts run out.
4. **The cell works out what is allowed.** Only outcomes in its own list and in `allowed_outcomes` count; `unsettled` always does. A difference is logged as codes.
5. **It is settled.** `refusal_wrong` goes on by itself. Anything else waits with reason `refusal_disputed`, also in a child run. `orchestrator` is on
   the outcomes the flow sends somewhere; the rest is the person's.

| Outcome | Allowed when | What happens |
|---|---|---|
| `refusal_wrong` | the verdict is `lifted` and the facts contradict this refusal | The refusal's own attempt comes back (see the limits). The refused result is judged again with every other check. |
| `refusal_agreed` | always | Back to the stage. |
| `real_bug` | the latest measured run failed, with the accepted red tests | `needs_debug`, with `measured_failure`; a child escalates `needs_debug`. |
| `tests_change` | the tests were edited and `reason_sha256` is there, or a requirement document matches | An edit goes to `red_review`; otherwise back to the stage. |
| `design_change` | the design document matches, and something failed or could not be checked | Back to `design`; the red tests stay. |
| `requirement_unclear` | a requirement document matches and a named test ran | The flow `requirement-question` starts, or the person decides. |
| `tool_missing` | `command_not_found` or `check_unavailable` was measured. `check_denied` and `check_failed` are not a missing tool. | The flow `tool-availability` starts, or the person decides. |
| `unsettled` | always | The person decides. |

**The two flows.** They start only when the client also lists `refusal_flows` and every capability those flows need, and the flow version routes the
outcome to them. Otherwise the outcome is the person's, and the coding run still starts. Choosing the outcome is still the answer to
`refusal_disputed`. Then the run waits at `refusal_flow` with `spawn_sub_workflows`, and the client works the child like any other.

| Flow | Inputs | Result | What happens |
|---|---|---|---|
| `requirement-question` | `question_code` (`requirement_unclear`, `requirement_conflict`), `from_run_id` | `answered` | Back to the same stage, with the code in the note. |
| | | `declined` | The refusal stands. |
| `tool-availability` | `needed_for` (the refused stage), `missing_code` (`exit_127`, `unavailable_check`), `from_run_id` | `available`, `alternative`, `proceed_without` | Back to the same stage, with the code in the note. |
| | | `install_requested` (engine 23) | Back to the same stage, with the code and the instruction to install the tool in the note, but only when the person's choice itself ended that child, as for `stopped_by_person`. Otherwise the refusal stands. |
| | | `not_available` | `refusal_disputed` again, and only the person answers. |
| | | `stopped_by_person` | The run escalates with `refusal_disputed`, but only when the person's choice itself ended that child, by the cell's own record. After a step or an expired question in between, or an answer by the Orchestrator, the refusal stands. |

- The inputs are codes. The client adds the rest from its own store: `question`, `subject_refs[]` and `options[]` for `requirement-question`; `tool`, `why` and `checks[]` for `tool-availability`.
- Tamma never installs a tool on its own. On the person's choice to install it, the agent of the stage does so as a normal action, under the run's action levels. The cell and the flow install nothing. Which tool and how it is installed stay on the computer.
- `install_requested` counts only in a run of a coding version that itself needs engine 23. In an older one the refusal stands.
- **A tool an agent vouched for** (engine 23). The coding run remembers the tool of every `tool-availability` child that ended `available` or `alternative`
  without a person having answered in it. When the same tool is missing again in that run, at any stage and under any code, the flow is not started:
  `refusal_disputed` is asked at once, and only the person answers. A person's answer anywhere in the child, such as to look again, keeps the tool off the list.
  - The tool is known by `tool_sha256` on its fact in `verification.facts[]`, so the cell still keeps only ids, codes, counts and hashes.
  - The client makes the hash: take the bare program name (`cargo`, no path and no arguments), trim white space at both ends, make it lower case, and
    take the SHA-256 of its UTF-8 bytes as 64 lower-case hex characters. `"Cargo "` and `"cargo"` have the same hash.
  - A malformed `tool_sha256` (upper case, another length, or on any other fact code) does not refuse the receipt. It counts as absent, so
    nothing is remembered or skipped, and the run records the warning `refusal.tool_sha256_invalid` with the fact code and the stage, never the value.
  - Without the field, or when one check names more than one tool, nothing is remembered and nothing is skipped.
  - The list belongs to one `desktop-coding` run. Another coding child of the same issue run starts with an empty one.
  - Client and gateway: Tam-ma/tamma-desktop#1169 and Tam-ma/tamma-brain#135.
- When the receipt that reports the child does not count, or is itself `failed`, or the child did not end as `completed`, a good result is not used and no tool is
  vouched for. `stopped_by_person` and `not_available` do the same as in the table, from the cell's own record. If a person had answered in the child,
  `refusal_disputed` is asked, and only the person answers.
- A client that goes on without the support for these flows ends an open one, and the refusal stands. When the flow had already ended with the person's
  `stopped_by_person`, the run stops as in the table. Every other result counts for nothing there. An answer the cell had already accepted in the
  flow, or in one below it, is carried out before that is decided.
- A child that fails, runs out of time, is cancelled or ends with another result leaves the refusal standing: a normal retry of the stage. None of this costs another attempt. The coding run's own deadline still ends it with `wait_expired`.
- Each flow starts at most once per stage, code and subject. After that the outcome is the person's.
- The flows are in `requires.flows` of the coding version and are pinned at its start, so a missing or switched-off one refuses the start, like any other required flow.
- A coding run that is a child of `desktop-issue-cycle` can start them: it has its own pins for them. On the last level (3) nothing fits below it, so the outcome is the person's.

What contradicts a refusal:

- **Changed files** (`red_tests_edited`, `red_hash_missing`, `existing_tests_edited`, `tracked_test_weakened`, `guarded_diff_too_large`): `blob_equal` with an
  expected and an observed hash that are the same, and no `blob_differs`. A `red_tests_sha256` in `measured` must be the accepted one.
- **Red tests** (`tests_already_pass`, `no_new_tests`, `no_tests_to_keep`, `new_tests_pass_on_base`): `test_failed`, with none passed or
  absent. For `tests_already_pass` the counts must add up to `tests_written`.
- **Old tests** (`old_test_broke`, `old_test_missing`, `tests_not_passing`): `test_passed`, with none failed or absent.
- **No run** (`tests_not_run`, `no_run_evidence`, `no_evidence`, `unnamed`): any test that ran.
- For `tests_not_run`, `tests_not_passing` and `no_evidence` the result counts only when this check has its own passing run in `measured`, on the same change, and no `test_failed`.
- `evidence_missing` is never contradicted: the agent sends the evidence. Nor are `wrong_fail_reason` and `test_error`: that the tests fail does not say why.
- `red_change_rejected`, `cannot_run_commands`, `turn_stopped` and `receipt_unreadable` cannot be disputed.

A fact is `code` with `kind` (`requirement` or `design`, required on `doc_hash_match` and `doc_hash_mismatch`), `expected_sha256`, `observed_sha256`, `count`
and, about a command, `tool_state`: `absent` with `command_not_found` or `check_unavailable`, `denied` with `check_denied`, `failing` with `check_failed`.
With `command_not_found` or `check_unavailable` it can also have `tool_sha256` (engine 23), in the spelling above.
An unknown code, or a state that does not fit its code, is `400 invalid_receipt`.

Limits:

- A dispute spends no attempt. A wrong refusal gives its attempt back once per stage, code and subject, and at most as often as the stage has attempts
  (`green` and `verify` share theirs). After that a wrong refusal is still corrected, but its attempt stays spent.
- There is one per refusal, and one per stage, code and subject. The same thing again needs evidence not seen
  before and a newer measurement. A dispute that is not accepted counts as an ordinary reply and costs what that costs. A complete good result is
  accepted with a dispute on it (`not_needed`).
- `red_tests_edited`, the person's question, cannot be disputed, answered or replaced by a dispute.
- Measured failures and debug rounds are never given back.

`next-step` and `respond` can carry `capabilities` too. When `refusal_dispute` is missing there, or on a `start` sent again, disputes are off for the
rest of the run and its child runs. An open one ends: the refusal stands and the stage runs again as a normal retry. The request is answered with that step.
When only `refusal_flows` is missing, disputes stay on and the two outcomes go to the person. In both cases a flow that is running for a refusal is cancelled and the refusal stands.
That also holds when the request names the flow's run, or one below it, and not the coding run. The coding run then goes on at its stage; ask `/workflows/active` for its step.
The request itself is answered as for any cancelled child: `next-step` gets `409 instance_finished`, `respond` gets the ending (`halt` with `cancelled`).
What a flow brings after the support was taken off never counts, also when the request that took it off was cut off. The next request without the support finishes it.

`measured_failure` on the wait has `measured_seq`, `stage`, `tests_total`, `tests_failed`, `failed_checks`, `red_tests_sha256` and `change_sha256`.
A start of `desktop-debug` can carry the same object. A start without it works as before.

| Error (`400`) | When |
|---|---|
| `outcome_not_allowed` | an answer to `refusal_disputed` that is not offered |
| `approval_requires_user` | an answer the Orchestrator may not give |
| `unexpected_dispute` | `refusal`, `dispute` or `verification` on another workflow |
| `unexpected_measured_failure` | `measured_failure` on a start of another workflow |
| `no_measured_failure` | `measured_failure` in which nothing failed, or malformed |

The ledger gets `refusal.disputed`, `refusal.verified`, `refusal.fault` (the refusal was wrong), `refusal.settled`, `refusal.routed`,
`refusal.flow_skipped`, `refusal.tool_sha256_invalid` and `refusal.dispute_refused`; the event stream has the same as `REFUSAL.*`. They hold ids, codes, counts and hashes.
`refusal.routed` is written when a flow starts (`flow:<id>`) and again when it ends, then with `flow`, `result` and where the work went.
`REFUSAL.FLOW_SKIPPED` says why the person was asked about a tool that was vouched for: `toolSha256`, `stage`, `code`, `flow` and `earlierInstanceId`, the child run that vouched for it.
Of a receipt with a dispute the cell keeps no text: no notes, evidence texts or `red_change_reason`.

`red` also needs a non-empty `test_report` document (the run output). Desktop should take the
counts and the hash from the test process and the files on disk, not from the model's text. At
`red` the cell drops the top-level `tests_passed`. A revision child (label `tamma:revision`) may
report `tests_written: 0` when the findings change no behaviour. A `null` document entry is
refused (`400`). The `action_outcome` of a commit is kept. In a child without `approval_changes`, or a v1 run, `needs_approval` or `denied` escalates
(`action_needs_approval`, `action_denied`). A v2 root asks: `denied` is an `await_human` of kind `action_approval` with action key `commit`,
reason `action_denied` and the options `approve` (commit it as it is), `retry` (change something; `request_changes` with `approval_changes`) and `abort`, which only
`answered_by: user` may answer. The issue cycle asks the same for its own commits and for a child that ended with it.

At `verify` the cell reads two more fields. `coding.fail_reason: environment` says that the machine or the network failed: the same
checks run once more. `review_issues` names each problem with an id that stays the same; the cell counts per id. Without them it counts per
failed checklist item. The `notes` go to the developer, so they hold a short summary of the failing output and no secrets.

When green measures 3 failures in a row, or verify the same problem 3 times or 10 times in a row without a pass, a v2 root pauses with `await_human` reason
`needs_debug` (`retry` with the root cause as `answer`, or `abort`; an empty answer that is not the person's is asked again); a child or v1 run escalates
with `needs_debug`. `desktop-debug` runs only as a root today, so Desktop can start it for the
failing task and answer `retry` with the root cause it documents. Once `desktop-debug` runs as a
child (registered in `ChildWorkflows`), a coding root starts it directly instead.

## Seat erase (account deletion)

`POST /internal/brain/v1/seats/erase` (body `{"caller": {...}}`, signed like every other route)
deletes every workflow instance whose tenant, seat and pool properties match the caller, of any
definition and status, grouped into runs (a root and its fan-out children; a child whose root is
already gone is deleted too). It works in every pool and pages through instances in batches of 100. Each run is deleted under the same
per-instance locks and through the same `BulkDeleteAsync` as retention, so bookmarks, activity
records and execution logs go too. The reply is `{"erased": true, "deleted": <instances>}`. If a
run's lock stays busy for 2 seconds, the other runs are still deleted and the reply is
`503 {"error": "seat_busy"}`; the gateway retries. A repeat call is safe and returns
`deleted: 0`.

## Data retention (Desktop pool)

The privacy policy promises that Tamma AI run data is deleted automatically within 48 hours of
the run's last activity. In a Desktop-pool cell, `DesktopCellRetentionService` enforces that:

- A run is a root `desktop-issue-cycle` instance plus the `desktop-subtask` children whose
  parent it is. Runs are keyed by the root's instance id, not by run id: run ids are scoped per
  tenant, so two tenants can use the same one.
- Every `RetentionSweepMinutes` (default 30) it deletes runs whose instances were all last
  updated more than `RunRetentionHours` (default 46) ago. The worst case is the window plus two
  sweeps (one to notice, one more if the run is busy then): 47 hours with the defaults. A run is deleted only when every instance in it is past
  the window, so a parent waiting at fan-in is kept while a child is still moving. Running and
  suspended runs are included. A run of any flow that waits for a person without a deadline is kept until the
  person answers or cancels it; both limits then count from the answer (a cancelled run goes by the usual limits). A question in a child whose parent has ended is not kept. The same goes for a run whose
  step waits for a pull request's checks (`forge.pr.checks.wait`): it is kept until the client reports
  or the run is cancelled, and the parked-run deadline leaves it alone too. With `deadline_minutes` that
  holds only until that long after the step was sent, and all limits then count from there. A wait for a person with a deadline lasts
  at most 24 hours, so it is never cut short.
- Hard cap: a run started more than `RunMaxAgeHours` (default 166) ago is deleted even if it
  was just updated. Elsa's interrupted-workflow restarts and heartbeats can keep a stuck
  instance looking fresh forever.
- A run is deleted all or nothing. The sweep takes the bridge's per-instance lock on the root
  (children are only spawned under it), then on each child, re-reads the run, checks it is
  still expired, and deletes exactly the ids it read. If a lock stays busy for 30 seconds the
  run waits for the next sweep. If a deletion fails part-way, the rest of the run is still
  expired and the next sweep finishes it.
- Deletion uses Elsa's `IWorkflowInstanceManager.BulkDeleteAsync`. Elsa then deletes each
  instance's bookmarks, activity execution records and workflow execution log records. The
  issue text, tenant and seat ids, step mailbox and event ledger are instance properties, so
  they go with the instance.
- Work is bounded: each sweep reads a fixed snapshot of up to 5000 candidates (oldest first,
  ties broken by id) and works through it in batches of 100. Logs carry counts only. Meter
  `Tamma.BrainCell.Retention` counts deleted instances, sweeps, failed sweeps and runs left
  because they were busy.

What the sweep does not cover:

- **Elsa alteration jobs.** A Studio or API alteration stores an `AlterationJob` row per
  instance it touched (the instance id plus a log of what was changed). Those rows are not
  deleted with the run. `Program.cs` does not enable Elsa's Alterations module today; if it is
  ever enabled for Desktop cells, the sweep must delete those rows too.
- **Postgres storage.** Deleted rows stay in the table files as dead tuples, and in the WAL
  and any backups, until vacuum and WAL/backup rotation clear them.
- **Logs.** The bridge logs run ids and instance ids only at Debug level (start, replay, resume,
  expiry). Keep Debug off in production, or apply the same 48-hour limit to log retention.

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
