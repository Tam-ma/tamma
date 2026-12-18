# Story 41-19: Threat Modeling Workflow

Status: in-review (2026-12-15). Built: `threat-model` (`ThreatModelWorkflow`), a thin binding over `document-lifecycle` producing a `ThreatModel` from `(security, threat-model)`. Where the code disagreed with this story or its plan, the code won:

- **AC2 is enforced by a person-required acceptance guard, not by `Validate`** (plan D2 is superseded). The plan made an unmitigated high-risk model fail validation. That would stop a person from ever accepting a model whose risk they have chosen to carry. Instead, the `threat-model` type declares a rule (`IRequiresHumanAcceptance`): any threat with high or critical risk left, or no mitigation, means only a person may accept. An escalation note is not a mitigation. `AcceptanceGuardrails.Clamp` refuses an orchestrator or API accept of such a model at any autonomy level (escalation reason `human-required`), and the orchestrator hands it to the `security` role before asking the model anything (`DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED`). An unreadable body fails closed. Shipped separately (PR #746).
- **Consumes the accepted `plan` as well as the optional `design`.** The template models "the implementation plan below" (`planJson`), so the plan is the main input and the lineage parent. Both reads are optional; a failed read ends the run failed with `THREAT_MODEL.AUTHORING.FAILED`. The context-scan and data-flow inputs named in Scope have no document type and are not read.
- **Tools off.** The template declares `enableTools: false` and the binding does not opt in; the model must credit only the plan's mitigations. Recorded in `ProducerToolsOptInTests`.
- **Template v3 → v4** adds the declared `contextFindings` carrier (the design and the repair/revise notes) and says what to do with no plan.
- **Reviewer:** a single `security` reviewer (the type's existing acceptance row), not the security + architect panel in plan D3.
- **Events:** `THREAT_MODEL.AUTHORING.STARTED/DRAFTED/ACCEPTED` plus a loud `THREAT_MODEL.AUTHORING.FAILED`. The story's `THREATMODEL.*` names have two parts; the event-name rule needs three (`AGGREGATE.ACTION.STATUS`), as `TEST_PLAN.AUTHORING.*` does.
- **Resume:** `[ResumeBehavior(LatestStateReEntry)]` (AC4 says so already); the plain issue id is used, since `threat-model` has one producer.
- **Not built:** seeding security tasks from open threats (needs the orchestrator's task seeding), and Plan Generation reading the accepted model (AC3 is met by the document store's read by issue id).

## User Story

As a **security** engineer (or eligible role-holder), I want a workflow that produces a typed `ThreatModel`
for a feature or system surface on the lifecycle — assets, threats, mitigations, residual risk — so that
security design is explicit, reviewed, and accepted before implementation, instead of an afterthought.

## Priority

P3 / Wave 3 — proactive security; naturally paired with 41-10 system design.

## Scope

Thin binding over `document-lifecycle`. `consumes: [Design (41-10)?, issue, context-scan, data-flow]` /
`produces: ThreatModel`. Produce cell `(security, threat-model)`.

## Produced document

`ThreatModel` (41-1): STRIDE (or configured) categorisation; each threat has asset + mitigation +
residual-risk; unmitigated high-risk ⇒ escalation. `issueId` lineage. Reviewed via security/architect lens.

## Events

`THREATMODEL.STARTED` → `.DRAFTED` → `.ACCEPTED` alongside `DOCUMENT.*`.

## Orchestrator / user interaction

Accept gate routes per autonomy; unmitigated high-risk threats always escalate regardless of dial and can
seed security tasks. Accepted model informs `plan-generation` and 41-15 verification.

## Autonomy behavior

- **70–84:** agent drafts; security accepts.
- **85–100:** agent drafts and self-accepts a fully-mitigated model; any unmitigated high-risk escalates.

## Acceptance Criteria

1. Thin lifecycle binding; `ThreatModel` validated (categorisation, mitigation+residual per threat).
2. Unmitigated high-risk cannot be accepted silently — it is a typed escalation.
3. Consumable by `plan-generation`/41-15 via 39-11.
4. `[ResumeBehavior(LatestStateReEntry)]` (a thin binding owns no suspend node — the accept gate suspends
   inside the dispatched `document-lifecycle` child); 39-10 structural test green without allowlist.

## Dependencies

- **Blocking:** **41-1b** (`ThreatModel` type), Epic 39 (lifecycle, review, store).
- **Related:** consumes 41-10.

## Estimated Effort

4 days
