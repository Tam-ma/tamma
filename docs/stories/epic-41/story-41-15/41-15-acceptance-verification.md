# Story 41-15: Acceptance Verification Workflow

Status: done (2026-12-15) — **closed as delivered by `final-acceptance`**, not built as a new binding.
See the amendment below. Nothing in this story's implementation plan was built.

---

## AMENDMENT LOG

> **Amendment (2026-12-15) — closed as delivered by `final-acceptance`.** Checked against the tree
> before building. The check this story asks for already exists and runs in the live cycle:
> `final-acceptance` (`FinalAcceptanceWorkflow`), ported from Tamma Desktop (#660, #669, #676).
> Building the story as written would have duplicated it and broken it:
>
> - the plan's step 2 rewrites `Prompts/tester/verify-acceptance.md` (now v4) to the `Review` wire, but
>   `final-acceptance` reads that cell on the runner verdict wire (`met | unmet | untested` per criterion,
>   `FinalAcceptance.ReadVerification`), and so does `DesktopDebugPolicy.cs:323`;
> - the plan's D8 adds a second verifier run and a second gate in front of the merge gate, where
>   `final-acceptance` already sits.
>
> **How each acceptance criterion is met today** (paths under `apps/tamma-elsa/`):
>
> | AC | Met by | Tested by |
> |---|---|---|
> | **1** — reads the accepted acceptance criteria; none ⇒ fails loud, never approves | `FinalAcceptanceWorkflow.cs:181` reads the accepted `acceptance-criteria` document; `:195` `HasAcceptanceCriteria` → `:198` emits `ACCEPTANCE.CRITERIA.MISSING` (`Tamma.Activities/ADL/AcceptanceEvents.cs:10`) → `:205` records `needs_human` on the issue. The verifier never runs. | `FinalAcceptanceWorkflowTests.NoCriteria_IsRecordedAsNeedsHuman_NeverVerified` (`tests/Tamma.Activities.Tests/Workflows/FinalAcceptanceWorkflowTests.cs:26`); `FinalAcceptanceTests.ReadCriteria_NoCriteria_IsEmpty` (`tests/Tamma.Core.Tests/Acceptance/FinalAcceptanceTests.cs:38`) |
> | **2** — every criterion maps to exactly one result; unknown ids are not accepted | `Tamma.Core/Acceptance/FinalAcceptance.cs:151` `ReadVerification`: every criterion gets exactly one result; one the verifier did not report, reported twice, or marked met with no evidence is `untested`; results for ids not in the list are dropped. `:272` `Decide` drops gaps for criteria triage never wrote. Also checks the person's own asked items (`ASK-n`, `AskedItems.cs`). | `FinalAcceptanceTests.cs:42` `ReadVerification_EveryCriterionGetsOneResult_MissingIsUntested_ExtraIsDropped`, `:59`, `:63`, `:75`; `:153` `Decide_GapsForCriteriaTriageNeverWrote_AreDropped` |
> | **3** — an approve can never carry a failure | `FinalAcceptance.Decide` (`:272`) accepts only when the product owner accepts **and** every criterion is `met`; any `unmet`/`untested` is a gap. (Not a `Review` document, so the `ReviewDocumentType` codes do not apply; the same invariant is enforced on this wire.) | `FinalAcceptanceTests.cs:127` `Decide_Accepts_OnlyWhenAllMet_AndPoAccepts`, `:135` `Decide_PoAccept_WithAnyUnmetOrUntested_IsGaps`, `:172` |
> | **4** — the verdict gates the merge path | `SingleIssueCycleWorkflow.cs:1682` dispatches `final-acceptance` after the code review; `:1711` `AcceptanceOk` and `:1728` `AcceptanceRoute`: `accept` → un-draft → `MergeApprovalGate` (`:2892`, `:1867`); `gaps` → one rework round, then CI, scan, review and acceptance again; `needs_human` → hand over. `SplitParentAcceptanceWorkflow.cs:91` runs it on a split parent. | `FinalAcceptanceWorkflowTests.cs:77` `TheCycle_RunsAcceptance_AfterReview_BeforeTheUndraft`, `:88`, `:100`, `:116` |
> | **5** — resume declaration, 39-10 gate green | `FinalAcceptanceWorkflow.cs:47` declares `BookmarkSuspend` on its two real suspend nodes (`WaitForAgentRunActivity`, `WaitForDocumentInputActivity`); it is not a thin binding, so `LatestStateReEntry` and the registry row do not apply. It produces no document, so there is no `WorkflowDocumentInterface` row and no edge-pin bump. | `ResumableStandardStructuralTests` (no allowlist entry) |
>
> **Events.** `ACCEPTANCE.CRITERIA.MISSING`, `ACCEPTANCE.VERIFIED.SUCCESS/FAILED`,
> `ACCEPTANCE.DECIDED.ACCEPTED/GAPS/NEEDS_HUMAN`, `ACCEPTANCE.RECORDED.SUCCESS/FAILED`
> (`AcceptanceEvents.cs:10-24`) instead of the story's `ACCEPTANCE.VERIFY.*`. With the issue comment
> (a per-criterion table) and one `tamma:` label, they are the audit trail.
>
> **Autonomy rows.** Not by autonomy level: an unsure product owner with every criterion met waits for
> the issue author's `/tamma accept` (`FinalAcceptanceWorkflow.cs:470`); everything else unclear goes to a
> person.
>
> **Test fixtures updated in the closing change.** `(tester, verify-acceptance)` left
> `TemplateExampleConformanceTests.KnownNonConformingTemplates` (it was waiting for this story to rewrite
> it; pin 9 → 8) for `IntentionallyUnboundCells`, like `code-review`; its
> `ActionPerformerCoverageSweepTests` reason now names `final-acceptance`.
>
> **Possible follow-up (not scheduled).** `final-acceptance` does not store its result as a typed,
> accepted `review` document on the lifecycle. If a typed document is wanted later, have
> `final-acceptance` save its per-criterion result as one, without changing the cell's template or
> the gate.

## User Story

As a **tester** (or eligible role-holder), I want a workflow that verifies an implemented change against
its accepted `AcceptanceCriteria` and emits a typed `Review` verdict on the lifecycle, so that the cycle
answers *"does this meet the requirement?"* — not just *"do the tests pass?"* — before merge/close.

## Priority

P0 / Wave 1 — closes the loop 41-2 opens. Without it, acceptance criteria are authored but never checked.
Cannot start before 41-2 (and therefore 41-1b, which registers the `AcceptanceCriteria` type).

## Scope

Thin binding over `document-lifecycle`. `consumes: [AcceptanceCriteria, diff/PR, TestSpec?, CI results]`
/ `produces: Review` (subject = the change; each criterion mapped pass/fail with evidence). Produce cell
`(tester, verify-acceptance)` — an existing, unbound cell (`AgentAction.cs`, shipped template).

The binding verifies **any** diff, human- or agent-authored; it does not require the autonomous coding
step. Wiring the verdict into `single-issue-cycle`/`merge-approval` (AC3) is the part that does.

## Produced document

Unified `Review` whose issues carry the failing criterion id + evidence; a blocking failure ⇒ not
approvable (39-4 invariant). Decision enum drives merge routing.

## Events

`ACCEPTANCE.VERIFY.STARTED` → `.VERDICT` (approved/changes/undecidable) alongside `DOCUMENT.*`, tagged
`issueId`/`prId`/`repository`.

## Orchestrator / user interaction

Accept gate routes the verdict per autonomy. A "changes-requested" verdict escalates with lineage
(criteria + failing evidence) so the orchestrator can loop back to `review-fix`/coding or assign a human.

## Autonomy behavior

- **70–84:** a human tester verifies; verdict acceptance is human.
- **85–94:** agent verifies; a human confirms an "approved" verdict on the merge path.
- **95–100:** agent verifies and self-accepts an unambiguous pass; any failing criterion always escalates.

## Acceptance Criteria

1. Reads the latest accepted `AcceptanceCriteria` (41-2) for the `issueId` via 39-11; when none exists the
   run fails loud with a distinct error code and emits no `Review` — an integration test asserts an issue
   with no criteria never yields an `approve` verdict.
2. Every criterion in the consumed document maps to exactly one pass/fail entry in the `Review`; a body
   that omits a criterion id, or cites one not in the source document, is rejected by a story-local rule
   (`CRITERION_UNMAPPED` / `CRITERION_UNKNOWN`). *Corrected: "each criterion mapped pass/fail with
   evidence" was Scope prose with no check behind it.*
3. `decision = approve` carrying any critical-severity issue is rejected with
   `APPROVE_WITH_BLOCKING_ISSUES` (`ReviewDocumentType.cs:35`, `:88-97`); an issue with no suggested fix ⇒
   `ISSUE_MISSING_FIX`; a `subject.kind = "diff"` without `repository` + `prNumber`|`commitSha` ⇒
   `SUBJECT_INCOMPLETE` (`ReviewDocumentType.cs:23-32`).
4. The verdict is a gate input to `single-issue-cycle`/`merge-approval`: an integration test shows a
   `request-changes` verdict blocking the merge-approval path and an `approve` verdict releasing it.
5. `[ResumeBehavior(LatestStateReEntry)]` (a thin binding owns no suspend node — the accept gate
   suspends inside the dispatched `document-lifecycle` child); 39-10 structural test green without an
   allowlist entry. A new
   `WorkflowDocumentInterface` row is declared and `WorkflowInterfaceGraphTests.Declared_edge_count_is_pinned`
   is bumped in the same change.

> Whether the verifier *judged* a criterion correctly is not an acceptance criterion — no deterministic
> check exists. Completeness of the mapping (AC2) and the approve/blocking invariant (AC3) are.

## Dependencies

- **Blocking:** 41-2 (and transitively 41-1b, which registers the `AcceptanceCriteria` document type —
  unregistered types are unpersistable on the human path too); Epic 39 (`Review`, lifecycle, store).
- **Blocking for AC4 only:** **Epic 40**. *Corrected: this previously read "Epic 40 (change under test)",
  which over-blocked the whole story. The binding verifies any diff — a human-authored PR is a valid
  subject, so AC1–AC3 and AC5 have no Epic 40 dependency. What does depend on Epic 40 is AC4's in-loop
  gating: `.github/workflows/tamma-agent.yml` does not exist in this repo, so the coding step's dispatch
  fails loud with `WorkflowNotFound` (`AgentDispatchMediationService.cs:109`) and there is no
  agent-authored change to gate until Epic 40 lands the runner substrate.*
- **Unblocks:** requirement-complete merge gating.

## Estimated Effort

4–5 days
