# Workflow: Exploratory Test Charter

| | |
|---|---|
| **Definition ID** | `exploratory-charter` |
| **Class** | `ExploratoryCharterWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ExploratoryCharterWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Writes the charter for an exploratory testing session on an issue, as a `findings` document. The mission is the document's `topic`, the scope and time-box its `summary`, and each area to explore one entry in `findings`, citing what it rests on (a test-plan line, an acceptance criterion id, or a file, endpoint or screen named in the inputs). It uses the issue's accepted test plan and acceptance criteria when they exist.

**Charter only.** The cell runs with tools off because its template (`exploratory-test.md`) declares `enableTools: false`, so this workflow cannot run the session. This binding does not opt in to producer tools (`producerEnableTools`), and the lifecycle's tools-off request is binding in `llm-call`, so a tenant override cannot turn them on either. The prompt asks for the charter and forbids reporting results; every charter's summary says "Charter only: no session has been run." Running the session waits for Epic 42 (governed exploration tools).

Other workflows also produce `findings` for the issue, so this one keeps its document under its own anchor, `repository#issueNumber#exploratory-charter`. It reads the test plan, acceptance criteria and ambiguity assessment at the plain anchor.

## Steps

1. **Read Inputs** (line 118). The tenant must be a verified, non-empty id (`TenantRunScope.Require`).
2. **Inputs Valid?** (line 160). Without a verified tenant the run ends `failed` with **EXPLORATORY.CHARTER.FAILED** before reading anything.
3. **Compute Re-Entry Position** (line 166, at the scoped anchor) and **Read Position Stage** (line 178).
4. **Fresh Run?** (line 196). Only a fresh run emits **EXPLORATORY.CHARTER.STARTED** (line 201). A fresh run and a re-entry both go on to **Fetch Accepted Test Plan** (line 213) and **Fetch Accepted Acceptance Criteria** (line 228). This way a revision made after a crash keeps its context and its lineage parent.
5. **Read Consumed Context** (line 245) and **Consumed Documents Readable?** (line 262). A missing document is fine: the charter is written without it. A read that failed (the store threw, for example) ends the run `failed` with **EXPLORATORY.CHARTER.FAILED**. Its detail names the read and the reason (`Helpers/ExploratoryCharterBindingHelper.cs:111`), and no charter is written. The run fails rather than continuing because the charter cites the test plan and takes it as its lineage parent.
6. **Fetch Accepted Ambiguity Assessment** (line 268).
7. **Dispatch Document Lifecycle** (line 280) with `documentType = findings`, `producerRole = tester`, `producerAction = exploratory-test`, producer variables `workItemJson`, `testTarget`, `contextFindings` (test plan and acceptance criteria) and `conventions`. Repair and revise notes go into `contextFindings`. `parentDocumentId` is the test plan id, else the acceptance criteria id, else empty. `decisionExpiryMinutes` bounds the accept decision.
8. **Read Lifecycle Exit** (line 322).
9. **Drafted?** (line 346) → **EXPLORATORY.CHARTER.DRAFTED** (line 355). Then **Accepted?** (line 350) → **EXPLORATORY.CHARTER.ACCEPTED** (line 370), else **EXPLORATORY.CHARTER.FAILED** (line 383).
10. **Expose Output** (line 397).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `issueTitle` | string | Issue title |
| `workItemJson` | string | The work item |
| `testTarget` | string | What to explore (an endpoint, a screen, a component) |
| `conventions` | string | Project conventions |
| `tenantId` | string | Required; a verified, non-empty tenant id |
| `acceptanceRulesJson` | string | Optional rules |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A number, a numeric string or a JSON number (`30.0` included). A missing, zero or negative value means 1440 (24 hours). When it runs out the charter ends `decision-expired`. |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted; `failed` when the tenant is missing or a consumed document could not be read; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | Document id |
| `parentDocumentId` | Test plan or acceptance criteria id used as parent |
| `charterJson` | The charter |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `tester` / `exploratory-test` |

## Events

`EXPLORATORY.CHARTER.STARTED`, `EXPLORATORY.CHARTER.DRAFTED`, `EXPLORATORY.CHARTER.ACCEPTED`, `EXPLORATORY.CHARTER.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it.
- The session is not run (see Purpose); there are no session findings to send to triage yet.
- Reviewed by the default single architect: `findings` has no type-specific acceptance row, and changing it would also change Research and Triage Context Gathering. Pass `acceptanceRulesJson` to choose a tester.

---

_See also: [Test Plan Authoring](Workflow-Test-Plan-Authoring) · [Acceptance Criteria Authoring](Workflow-Acceptance-Criteria-Authoring) · [Workflows](Workflows)_
