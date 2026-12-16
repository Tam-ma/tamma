# Story 41-22: Incident Response & Postmortem Workflow

Status: done (merged in #738, 2026-12-15). Was in review 2026-12-14. Built: `incident-response` (a sequencer) and three thin bindings — `incident-diagnosis` `(devops, incident-rootcause)` → Diagnosis, `incident-response-plan` `(devops, plan-incident-response)` → Plan, `incident-postmortem` `(devops, write-postmortem)` → prose (kind `postmortem`, audience `engineering`) — sharing one builder (`IncidentStageBinding`) in the 41-9 shape. Where the code disagreed with this story or its plan, the code won:
- **Rollback is a dispatch, not an escalation (plan D6 superseded).** D6 escalated because `deployment-pipeline` had no standalone rollback entry. 41-31 added one, so a plan step whose `files` is `ops://deploy/rollback` makes the run start `emergency-rollback`, which resolves the target, checks the gate and always waits for a tenant owner or admin. The run never calls `(devops, rollback)` and never starts `deployment-pipeline` (pinned). A re-entered run checks the deploy history for any `DEPLOY.ROLLBACK.*` event with this incident's correlation id (done, still waiting, refused or failed) and does not ask for a second one; it records that rollback's state instead. If the history cannot be read, it asks for nothing and ends `failed`. A rejected or failed rollback is recorded in `rollbackDisposition` and still gets a postmortem; the run then ends `resolved_without_recovery`, not `resolved`. The rollback reason carries only the plan step's id, not its model-written description. No `ESCALATION.TRIGGERED` / `INCIDENT.ROLLBACK_REQUIRED`; the events are `INCIDENT.ROLLBACK.REQUESTED` / `.SKIPPED`.
- **The postmortem cell is BOUND, not `IntentionallyUnbound` (AC1).** 41-9 since showed a prose cell binds to `ProseDocumentType.Validate` (an unbound entry would let a template edit drop `audience` unnoticed). All three cells are in `ContractBindingTests.Bindings`; `(devops, rollback)` and `(devops, diagnose-incident)` are untouched.
- **`incident-rootcause.md` was not rewritten (plan D4).** It already instructed the Diagnosis wire with variables `incidentJson, telemetryContext, recentChanges, conventions`; the feedback variable is `telemetryContext`. `plan-incident-response.md` (v3, Plan wire with the D5 target convention) and `write-postmortem.md` (v3, prose envelope) were rewritten; both template baselines were deleted (ratchet 13 → 11).
- **Event names follow the 44-5 naming rule** (`AGGREGATE.SUB.ACTION`): `INCIDENT.DIAGNOSIS.*`, `INCIDENT.PLAN.*`, `INCIDENT.POSTMORTEM.*` (started / drafted / accepted / failed, emitted by each stage) and `INCIDENT.RESPONSE.STARTED/RESOLVED/FAILED`. Plan D7's `EmitIncidentEventActivity` was not added; the shared `EmitDomainLifecycleEventActivity` does it.
- **Pins moved:** registry rows 19 → 22 (the sequencer produces nothing and has no row); ambiguity dispatcher map 14 → 17 (all three Threaded, 12 → 15).
- **Review fixes (2026-12-14):**
  - Without an explicit `incidentId`, every run is a new incident, keyed by its anchor (issue or alert) and its run id. A second incident on the same issue or alert never reuses the first one's documents or rollback. Pass the `incidentId` output back in to resume one.
  - The run ends `resolved` only when there was no rollback to do, or it happened. Otherwise it ends `resolved_without_recovery`, with `INCIDENT.RESPONSE.RESOLVED_WITHOUT_RECOVERY`.
  - Each document waits at most `decisionExpiryMinutes` (default 1440, a day) for a decision. When that time runs out, the wait emits `APPROVAL.DECISION.EXPIRED` and escalates with the new lifecycle outcome `decision-expired`. The stage, and so the run, ends `failed`. Nothing parks forever. The window is an optional `document-lifecycle` input; other callers leave it unset and keep the old, reminder-only wait.
  - Tools are off for `(devops, plan-incident-response)` (v4). The plan needs none.
  - The run requires a verified tenant (`TenantRunScope.Require`). It continues with incidents, so a faulted stage reads as not accepted and ends in `INCIDENT.RESPONSE.FAILED`.
  - The start route checks `badRef` for `incident-response` the same way it does for `emergency-rollback`.
- **Second review fixes (2026-12-14):**
  - The lifecycle reads a `decisionExpiryMinutes` sent as JSON (a number or a numeric string), as the HTTP API, chat and a serialized dispatch send it. Before, it was dropped and the wait had no end.
  - A person or the orchestrator agent can no longer give the reason `decision-expired`; it reads as their own judgment (`acceptor-judgment`). Only the wait's timer says a window expired, and it also emits `APPROVAL.DECISION.EXPIRED`.
  - When emergency-rollback refuses a target because a ref read back from the history is not a ref, it now ends with `DEPLOY.ROLLBACK.TARGET_REFUSED`. Before, its last event was `TARGET_RESOLVED`, which an incident looking it up read as still waiting.
  - A lifecycle that re-enters at Accept keeps the original request time, so its decision window does not restart. Its acceptance request now also names the recovered decision session, the one the wait is on. Before, it named a new session nobody was waiting on.
- **Known limits (fail-safe, by design):**
  - An earlier rollback that is still waiting is recorded as `rollback_pending`, and the run ends `resolved_without_recovery`. The incident does not follow it up; the rollback's own run still ends on its own (approved, rejected or timed out), and its events say how.
  - `resolved` with `rollbackDisposition` `none` means the plan asked for no rollback; it does not say production recovered on its own.
  - A fault in one of the incident workflow's own steps (not a stage) ends the run `failed` (the status defaults to failed) without `INCIDENT.RESPONSE.FAILED`; the fault is recorded as an Elsa incident on the run.
- **Not done here:** AC3's autonomy-100 half is policy the caller passes (`acceptanceRulesJson`, plan D8), not compiled in; AC4 (postmortem action items to role-scoped Task View entries) stays blocked on 39-20; the reactive trigger is 41-32. `incident-response` is startable by a tenant member (`POST /api/workflows/definitions/incident-response/start`).


## User Story

As a **devops** engineer (or eligible role-holder), I want a workflow that runs an operational incident
from diagnosis through response to a written postmortem on the lifecycle, so that incidents produce a
tracked root-cause `Diagnosis`, coordinated response, and a blameless postmortem with action items —
instead of an untracked firefight.

## Priority

P3 / Wave 3 — high-consequence reactive ops; seeds 41-26 runbooks.

## Scope

Reactive trigger (alert / health-review escalation) → thin binding(s) over `document-lifecycle`, run as a
short sequence:
1. `produces: Diagnosis` — cell **`(devops, incident-rootcause)`**, a new cell minted by **41-1a**,
   mirroring the landed `Diagnosis` producer `(senior_developer, debug-rootcause)`
   (`ContractBindingTests.cs:214`).
2. `produces: Plan` (response **and** rollback steps) — cell **`(devops, plan-incident-response)` alone**.
3. `produces: prose (postmortem, audience=engineering)` — cell `(devops, write-postmortem)`.

`consumes: [alert, DCB deployment/health events, affected service context]`.

**Executing** a rollback is out of scope: this story **dispatches `emergency-rollback`** (Story 41-31),
it does not build or re-bind rollback. *(Corrected: this said `deployment-pipeline`; 41-31 added the
standalone rollback entry.)*

> **Corrected — this story listed `(devops, rollback)` as a second `Plan` produce cell, and the epic
> matrix listed rollback as missing. Both were wrong; rollback is landed and already executed.**
> `DeploymentPipelineWorkflow.cs:299-329` builds the rollback branch (`emitRollbackStarted` →
> `rollbackCall` → `extractRollbackResult` → `rollbackOk` → `emitRollbackSuccess` / `emitRollbackFailed`),
> wired off production failure at `:546-553`, dispatching the mediated `(devops, rollback)` cell with
> `enableTools = true` and emitting `DEPLOY.ROLLBACK.STARTED` / `.SUCCESS` / `.FAILED`
> (`DeployEvents.cs:61,64,70`). `Prompts/devops/rollback.md` is an **execution** prompt ("Roll the
> {{stage}} environment back to the previous known-good release") returning
> `{status, stage, reason, filesChanged, verification}`.
>
> The cell is CI-pinned as a **non-document producer**: `ContractBindingTests.cs:246-249` binds it to
> `DeploymentPipelineWorkflow.ParseStageStatus`, and `:616-623` enumerates it in
> `NonDocumentTypeResidual` ("a side-effect gate, not a document"). Re-binding it as a `Plan` producer
> would fail the universal pin at `:626` and the stale-residual ratchet at `:645`.
>
> **Decision — authoring and executing are separate cells.** `(devops, plan-incident-response)` is the
> **authoring** cell: the rollback steps are plan content inside the response `Plan`.
> `(devops, rollback)` is the **execution** cell, reached only by dispatching `deployment-pipeline`.

> **Corrected — stage 1's cell was `(devops, diagnose-incident)`, which is also taken.** Found while
> verifying the rollback collision above: that cell is the **devops triage-panel review lens**
> (`RolePhaseMap.GetTriageActionForRole(Devops) => DiagnoseIncident`, `RolePhaseMap.cs:404-412`), and it
> is listed in `ContractBindingTests.ReviewProducerDispatchablePairs` (`:542-543`, "policy-only, no
> compiled emitter"). `ReviewProducerDispatchablePairs_HasNoStaleEntries` (`:579`) fails the build on any
> pair that is *also* in `Bindings`, so binding it as a `Diagnosis` producer breaks CI — and rewriting
> `Prompts/devops/diagnose-incident.md` to emit a `Diagnosis` would change what the triage panel's devops
> reviewer returns. Stage 1 therefore takes a new cell; `(devops, diagnose-incident)` is left alone.

## Produced documents

`Diagnosis` (ranked hypotheses, affected files), one `Plan` (response steps **including** the rollback
steps), and an audience-tagged prose postmortem (timeline / root cause / impact / action items).
`repository`/incident lineage.

## Events

`INCIDENT.STARTED` → `.DIAGNOSED` → `.RESPONSE_ACCEPTED` → `.RESOLVED` → `POSTMORTEM.ACCEPTED` alongside
`DOCUMENT.*`. A dispatched rollback's audit trail is `deployment-pipeline`'s existing `DEPLOY.ROLLBACK.*`
— this story does not mint rollback events.

## Orchestrator / user interaction

Active incident is an always-escalate class that pages the devops role; the response plan's accept gate is
time-sensitive (bounded human window, then orchestrator-decides per policy). Postmortem action items route
to owning roles and can dispatch 41-26.

## Autonomy behavior

- **70–84:** agent diagnoses + drafts response; a human approves before executing rollback/response.
- **85–100:** agent may execute a pre-approved low-risk response class; destructive/prod rollback always
  escalates; postmortem drafted and human-accepted by default.

> **Agent execution of a response class needs Epic 42.** Only six coding-oriented `IToolExecutor`s are
> registered today (`Tamma.Api/Program.cs:753-764`: file read/write, search-code, shell-execute,
> git-operations, run-tests) — there is no cloud/VPS ops executor and no feature-flag kill-switch. Until
> Epic 42 lands, the 85–100 band's "execute a response class" degrades to an unclassified `ShellExecute`
> or to the human-assigned path (rule 4). Diagnosis, planning and the postmortem are unaffected.

## Acceptance Criteria

1. Each stage is a thin lifecycle binding producing its typed/prose document; no bespoke terminals. The
   story adds `Bindings` entries only for `(devops, incident-rootcause)` and
   `(devops, plan-incident-response)`; `ContractBindingTests`'s `(devops, rollback)` entry (`:246-249`)
   with its `NonDocumentTypeResidual` membership (`:616-623`), and the `(devops, diagnose-incident)`
   entry in `ReviewProducerDispatchablePairs` (`:542-543`), are all unchanged — the universal pin
   (`:626`), the stale-residual ratchet (`:645`) and `ReviewProducerDispatchablePairs_HasNoStaleEntries`
   (`:579`) stay green. `(devops, write-postmortem)` is classified in `IntentionallyUnbound` as prose,
   with a justification that passes `UniversalPin_EveryIntentionallyUnbound_IsProseOrCode`.
2. The response `Plan` validates against `PlanDocumentType`: a step with no file map ⇒
   `TASK_MISSING_FILE_MAP`, a step with no testing/verification ⇒ `TASK_MISSING_TESTING`, a cyclic
   ordering ⇒ `CYCLIC_DEPENDS_ON` (`Plan.cs:53-71`) — one fixture per rule.
3. An active incident is an always-escalate class: an integration test at autonomy 100 still routes the
   response-plan accept decision to a human, and a response classified destructive/prod-rollback never
   self-accepts. A rollback is performed by dispatching `emergency-rollback` (Story 41-31), which always
   waits for a tenant owner or admin — an assertion that no `(devops, rollback)` llm-call is issued
   directly by this workflow and that `deployment-pipeline` is never started.
4. Postmortem action items produce role-scoped Task View entries. **Blocked on 39-20**: today
   `ITaskAudienceResolver` is stubbed fail-closed by `InitiatorOnlyTaskAudienceResolver`
   (`Program.cs:445-447`), so only the issue initiator is admitted — this AC is testable only once
   role-addressed delivery exists, and until then the story asserts the fail-closed behaviour instead of
   silently dropping the entries.
5. `[ResumeBehavior(LatestStateReEntry)]` across the sequence (a thin binding owns no suspend node — the
   accept gate suspends inside the dispatched `document-lifecycle` child); 39-10 structural test green
   without an allowlist entry.

> Postmortem *blamelessness*, root-cause *correctness* and diagnosis *ranking quality* are not acceptance
> criteria — no deterministic check exists. They are the review stage's and the accept gate's job.

## Dependencies

- **Blocking:**
  - **41-1a** — must mint the `(devops, incident-rootcause)` cell (eligible set + template); see the
    stage-1 correction above.
  - Epic 39 (`Diagnosis`, `Plan`, lifecycle, store, escalation).
  - **41-1c** (prose documents & audience tags) for the postmortem. *Corrected: this line previously
    read "Epic 39 (… prose …)". Epic 39 never chartered prose — 39-1 lists prose/tech-writer output as
    explicitly OUT OF SCOPE of the 10-type table, and no `prose` `DocumentTypeKey`, `Audience` column on
    `DocumentInstance`, or audience vocabulary exists in the code today.*
  - **Epic 40** for the code/infra response step. *Corrected: this previously read "Epic 40 for any
    code/infra response step", which reads as a durability nicety. Epic 40 ships the missing **execution
    substrate**: `.github/workflows/tamma-agent.yml` does not exist in this repo, so the coding step's
    dispatch fails loud with `WorkflowNotFound` (`AgentDispatchMediationService.cs:109`) today. The
    diagnosis / planning / postmortem stages have no Epic 40 dependency and can land first.*
- **Related:** consumes 41-23 escalations; feeds 41-26; sibling to 41-21. Dispatches the landed
  `deployment-pipeline` for rollback.

## Estimated Effort

5–6 days
