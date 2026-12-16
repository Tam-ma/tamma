# Story 41-14: Exploratory Test Charter Workflow

Status: done (merged in #741, 2026-12-15). Was in review 2026-12-14. **Charter half only.** Built: `exploratory-charter` (`ExploratoryCharterWorkflow`), a thin binding over `document-lifecycle` producing the charter as a `findings` document from `(tester, exploratory-test)`. The session half (running the exploration and recording what it found) is NOT built and waits for Epic 42. Where the code disagreed with this story or its plan, the code won:
- **The limit is stronger than the caveat below says.** The cell runs with tools off because `exploratory-test.md` declares `enableTools: false`, so through this binding the agent cannot run even the six coding tools. (Correction: an earlier version of this line said the lifecycle turns tools off for every producer. It does not. `DocumentLifecycleWorkflow` passes `enableTools = false`, but `llm-call` replaces it with the template's setting, and a tenant prompt override can turn tools on. A later fix made the caller's `false` binding, and producer tools are now opt-in per binding; this binding does not opt in.) Any "session observations" it returned would be made up. So the document is the charter only: `topic` is the mission, `summary` the scope and time-box (and says "Charter only: no session has been run."), and each `findings[]` entry is an area to explore, citing what it rests on (a test-plan line, an acceptance criterion id, or something the inputs name). The prompt forbids reporting results; a test pins that wording and that the cell declares no tools.
- **The prompt wrote test files.** `Prompts/tester/exploratory-test.md` (version 2, not 1) told the model to write and run exploratory test code. It is rewritten to the Findings wire as a charter, version 3, `enableTools: false`, declaring `workItemJson, testTarget, contextFindings, conventions`. Its conformance baseline entry is gone (11 → 10).
- **AC1 (as restated by the plan) holds:** an empty `findings[]` still fails `EMPTY_FINDINGS` and the lifecycle repairs it (tested end to end). "Nothing found" does not arise, because no session is reported.
- **Producer-scoped id (plan D2).** `findings` already has other producers and the accepted read has no producer filter, so the charter's re-entry read and lifecycle use `{issueId}#exploratory-charter`; the test plan, acceptance criteria and ambiguity assessment are read at the base id. Tested: an accepted research report under the bare id does not stand in for the charter.
- **Events.** `EXPLORATORY.CHARTER.STARTED / DRAFTED / ACCEPTED / FAILED`. The story's `.FINDINGS` on acceptance would claim session findings that do not exist, so acceptance is `.ACCEPTED`; `.FAILED` (an error event) covers every ending without acceptance. The shared `EmitDomainLifecycleEventActivity` emits them (no new emitter, contrary to plan D7).
- **Consumes test plan and acceptance criteria**, both optional; the registry row is `exploratory-charter: [test-plan, acceptance-criteria] → findings` (the plan's D10 left `consumes` empty; 41-2 and 41-13 list their optional reads, so this does too).
- **Bounded wait.** `decisionExpiryMinutes` (caller's value, else 24 hours) bounds the accept decision; an unanswered charter ends `decision-expired`. The shared default is on `LifecycleBindingHelper` (the same change as #740).
- **Reviewer.** `findings` falls through to the single-architect default; changing it would also change `research` and `triage-context-gathering`, so it is unchanged. Pass `acceptanceRulesJson` for a tester reviewer.
- **AC2 is readability only (plan C5 holds)**, and with no session there are no defect findings to route yet.
- **The ambiguity score is threaded** (39-25 leg 1).
- **Tests run in process, not on Testcontainers** (`ExploratoryCharterExecutionTests`).
- **Review fixes (round 1).**
  - A re-entry reads the test plan and the acceptance criteria too. Before, it skipped them, so a revision made after a crash lost its context and its lineage parent.
  - The run requires a verified tenant (`TenantRunScope.Require`).
  - A failed read of the test plan or the criteria ends the run failed, with `EXPLORATORY.CHARTER.FAILED` naming the read and the reason. It does not continue, because the charter cites the test plan and takes it as its lineage parent. A missing document is still fine. This uses 41-13's `ReadFailed` output on `FetchLatestAcceptedDocumentActivity`.
- **Pins moved** (after 41-13 merged): workflow edges 23 → 24; ambiguity dispatcher map 18 → 19 (threaded 16 → 17); template baseline 10 → 9; the coverage-sweep allowlist loses `agent-action:exploratory-test`.

## User Story

As a **tester** (or eligible role-holder), I want a workflow that produces an exploratory-testing charter
and captures the session's observations as a typed `Findings` document on the lifecycle, so that
unscripted testing yields tracked, evidence-cited findings instead of ephemeral notes.

## Priority

P3 / Wave 3 — complements scripted testing; consumes 41-13.

## Scope

Thin binding over `document-lifecycle`. `consumes: [TestPlan (41-13)?, feature under test, AcceptanceCriteria?]`
/ `produces: Findings` (ONE document: the charter mission is the `topic`/`summary`, the session
observations are its `findings[]` — a charter-then-session two-document split is not expressible in one
binding and re-entry would short-circuit the second run). Produce cell `(tester, exploratory-test)`.

The cell exists; what IS in scope is a **template rewrite**: the shipped
`Prompts/tester/exploratory-test.md` instructs the model to write an exploratory test FILE (code), which
`FindingsDocumentType.Validate` would reject as `MALFORMED_PAYLOAD` on every produce. It is rewritten to
the `Findings` contract.

## Produced document

`Findings`: each observation cites what was exercised as evidence; severity + reproduction where a defect
is found; ranked. `issueId` lineage.

## Events

`EXPLORATORY.CHARTER.STARTED` → `.FINDINGS` / `.FAILED` alongside `DOCUMENT.*`. (No `.SESSION` member —
nothing in the binding observes "a session happened" separately from the produce step; and every landed
family carries a failure member for the `rejected`/`escalated` exits.)

## Orchestrator / user interaction

Accept gate routes per autonomy; defect findings can seed `triage-defect`/41-17; the charter is
human-or-agent (a human tester runs the session at low autonomy, an agent explores at high autonomy).

## Autonomy behavior

- **70–84:** the produce step is assigned to a human tester, who fills the one `Findings` document
  (charter mission as `topic`/`summary`, session observations as `findings[]`) in the course of running
  the session.
- **85–100:** agent charters, explores (tool-enabled), and self-accepts; confirmed defects always route to
  triage.

> **Epic 42 caveat — "tool-enabled" means the six coding tools, nothing more.** Exploration today
> degrades to `FileRead`/`SearchCode`/`ShellExecute`/`RunTests`
> (`Tamma.Api/Program.cs:753-764`); there is no governed exploration tooling. The charter half is
> agent-reachable now; genuinely tool-enabled exploration waits on **Epic 42**.

## Acceptance Criteria

1. Thin lifecycle binding; `Findings` cite concrete evidence. A session that found nothing emits **one
   finding** whose `title` is the charter mission and whose `summary` records "no anomalies observed",
   citing what was exercised — evidence still required. (An empty `findings[]` is deliberately invalid:
   `FindingsDocumentType` fires `EMPTY_FINDINGS`, so "valid empty findings" is not a thing the type
   permits.)
2. Defect findings are **readable** by triage/PR-triage: the accepted `Findings` is retrievable for the
   issue through the same `FetchLatestAcceptedDocumentActivity` seam `triage-po-decision` uses, and the
   seed row declares the produced edge. Actually routing them into triage is a `TriageItemCycleWorkflow` /
   41-17 edit, filed forward — not claimed here.
3. `[ResumeBehavior(LatestStateReEntry)]` (a thin binding owns no suspend node — the accept gate suspends
   inside the dispatched child); 39-10 structural test green without allowlist.

## Dependencies

- **Blocking:** Epic 39 (`Findings`, lifecycle, store, routing).
- **Related:** consumes 41-13; feeds 41-17/triage.

## Estimated Effort

3 days
