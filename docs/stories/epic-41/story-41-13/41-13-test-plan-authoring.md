# Story 41-13: Test-Plan / Strategy Authoring Workflow

Status: done (merged in #740, 2026-12-15). Was in review 2026-12-14. Built: `test-plan-authoring` (`TestPlanAuthoringWorkflow`), a thin binding over `document-lifecycle` producing `test-plan` from `(tester, plan-test-strategy)`, in the 41-2 shape. Where the code disagreed with this story or its plan, the code won:
- **The prompt did not emit a TestPlan.** `Prompts/tester/plan-test-strategy.md` (already at version 2, not 1 as the plan says) asked for the Plan wire (tasks, files, complexity) and had none of the TestPlan fields. It is rewritten to the TestPlan wire, version 3 (version 4 turns tools off), and its baseline entry in `TemplateExampleConformanceTests` is gone.
- **TestPlan had no way to name a criterion.** The plan's rule keyed on a `criterionId` field that does not exist. Strategy lines now have an optional `acceptanceCriteriaRefs` list, and `TestPlanDocumentType.ValidateWithContext` has two rules: a line may not cite a criterion the accepted acceptance criteria do not have (`STRATEGY_LINE_UNKNOWN_CRITERION`), and every criterion must be cited by a line (`ACCEPTANCE_CRITERION_NOT_COVERED`). A line with no refs is allowed (a risk no criterion names). With no accepted criteria the plan is checked on its own. The context is the accepted criteria body as is, not a projection.
- **Event names.** New event names need three or four parts (`EventTypeNamingRatchetTests`), so the family is `TEST_PLAN.AUTHORING.STARTED / DRAFTED / ACCEPTED / FAILED`; `FAILED` (an error event) is added for every non-accepted ending. There is no separate emitter activity (plan D9): the shared `EmitDomainLifecycleEventActivity` emits them.
- **Consumes acceptance criteria and findings, not the plan.** The two `plan` producers store theirs under producer-scoped ids (39-15 D2), so a read by the bare issue id is not reliable. The registry row is `test-plan-authoring: [acceptance-criteria, findings] → test-plan`.
- **Bounded wait.** The binding passes `decisionExpiryMinutes` (caller's value, else 24 hours) to the lifecycle; an unanswered plan ends `decision-expired` with `TEST_PLAN.AUTHORING.FAILED`. The 24-hour default moved from `IncidentBindingHelper` to `LifecycleBindingHelper` so both use it.
- **Reviewer (plan C4) is already right.** `AcceptanceDefaults.For(test-plan)` is the single-tester row (41-1b chose it), not the architect catch-all.
- **AC3 is readability only (plan C6 holds).** `test-case-creation` still reads the task plan, not a TestPlan; the accepted plan can be read for the issue through the same accepted-document read. Wiring a consumer is not in this story.
- **The ambiguity score is threaded** (39-25 leg 1), like 41-2.
- **Tests run in process, not on Testcontainers.** `TestPlanAuthoringExecutionTests` runs the real binding and the real lifecycle with a stubbed model, review and document read: a plan that leaves a criterion untested is repaired and then accepted, and an unanswered plan ends `decision-expired`.
- **Review fixes (round 1).**
  - A re-entry reads the acceptance criteria and findings too. Before, it skipped them, so a revision made after a crash was checked for shape only.
  - A failed criteria read is no longer treated as "no criteria". A failed read, or a criteria document with no readable criteria, records `TEST_PLAN.AUTHORING.COVERAGE_CHECK_SKIPPED` with the reason and then ends the run `failed`. With no accepted criteria the skipped event is recorded and the plan is still written. `FetchLatestAcceptedDocumentActivity` gains `ReadFailed` / `ReadError` outputs; other callers ignore them.
  - Criterion ids match regardless of case.
  - The run requires a verified tenant (`TenantRunScope.Require`).
  - `plan-test-strategy.md` runs with tools off (version 4).
  - `decisionExpiryMinutes` is read from a JSON number such as `30.0`. One reader, `LifecycleBindingHelper.ReadDecisionExpiryMinutes`, is now used by both the bindings and the lifecycle.
- **Pins moved:** workflow edges 22 → 23; ambiguity dispatcher map 17 → 18 (threaded 15 → 16) and the `test-plan` honesty row none → threaded; template baseline 11 → 10; `PendingProducerCells` 4 → 3 (the cell is now in `Bindings`, with 13 tokens: 41-1b's 12 plus `acceptanceCriteriaRefs`); the coverage-sweep allowlist loses `document-type:test-plan` and `agent-action:plan-test-strategy`.

## User Story

As a **tester** (or eligible role-holder), I want a workflow that authors a risk-based **TestPlan** for an
issue or release — scope, coverage targets, environments, entry/exit criteria — on the standard lifecycle,
so that testing strategy is explicit and accepted above the executable cases, instead of implicit in
`test-case-creation`.

## Priority

P3 / Wave 3 — the strategy layer above `TestSpec`; consumes 41-2.

## Scope

Thin binding over `document-lifecycle`. `consumes: [issue, AcceptanceCriteria (41-2), Plan, Findings]` /
`produces: TestPlan`. Produce cell `(tester, plan-test-strategy)`.

## Produced document

`TestPlan` (41-1): risk areas ranked; each strategy line maps to a coverage target; entry/exit criteria
stated. `issueId` lineage. Reviewed via `(tester, review-testability)` / architect lens.

## Events

`TEST_PLAN.STARTED` → `.DRAFTED` → `.ACCEPTED` alongside `DOCUMENT.*`.

## Orchestrator / user interaction

Accept gate routes per autonomy; accepted `TestPlan` drives `test-case-creation` (which produces the bound
`TestSpec` cases) and 41-14 charter scoping.

## Autonomy behavior

- **70–84:** agent drafts; tester accepts.
- **85–100:** agent drafts and self-accepts; a plan for a safety-critical area can be always-escalate.

## Acceptance Criteria

1. Thin lifecycle binding; `TestPlan` validated (risk ranking, coverage mapping, entry/exit).
2. Consumes `AcceptanceCriteria` when present; strategy lines trace to criteria.
3. Consumable by `test-case-creation` / 41-14 via 39-11.
4. `[ResumeBehavior(LatestStateReEntry)]` (a thin binding owns no suspend node — the accept gate suspends
   inside the dispatched `document-lifecycle` child); 39-10 structural test green without allowlist.

## Dependencies

- **Blocking:** **41-1b** (`TestPlan` type), Epic 39 (lifecycle, review, store); 41-2.

## Estimated Effort

3–4 days
