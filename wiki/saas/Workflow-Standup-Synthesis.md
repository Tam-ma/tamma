# Workflow: Standup Synthesis

| | |
|---|---|
| **Definition ID** | `standup-synthesis` |
| **Class** | `StandupSynthesisWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/StandupSynthesisWorkflow.cs` |
| **Started by** | No in-repo caller (a person starts it; it is not on the scheduled-trigger allowlist) |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Writes a standup digest for one repository from the team's recorded events in a time window: what moved, what is blocked and what is at risk. The digest is a `findings` document. Every finding must cite the id of at least one event in the window; a finding that cites none is sent back for repair (`CITATION_UNANCHORED`). A finding about something blocked carries a `blocker` naming the role that must act (`owningRole`) and, when known, the blocked issue. Each blocker in the accepted digest becomes one **STANDUP.BLOCKER.FLAGGED** event.

Nothing is posted or assigned. The digest, its outputs and the events are the result. Routing each blocker to its owner's Task View needs a producer of `TaskAssigned`, which does not exist yet.

The digest is keyed on the repository and the window, `repo#standup@2026-12-14T00:00Z..2026-12-15T00:00Z`. Running the same window again re-reads the accepted digest and emits nothing new.

## Steps

1. **Read Inputs** (line 105). The tenant must be a verified, non-empty id (`TenantRunScope.Require`), and a repository is required. The window is `windowStartUtc`..`windowEndUtc`, or the previous whole UTC day when both are left out. A window must start before it ends, cover at most 7 days, and not end in the future.
2. **Inputs Valid?** (line 157). A bad input ends the run `failed` with **STANDUP.SYNTHESIS.FAILED** before anything is read.
3. **Compute Re-Entry Position** (line 163) and **Read Position Stage** (line 175).
4. **Fresh Run?** (line 193). A fresh run emits **STANDUP.SYNTHESIS.STARTED** (line 204). A re-entry goes to **Already Accepted?** (line 199): an accepted digest goes straight to the lifecycle, which re-reads it. A draft still in review reads the window again, because its validation needs the event ids.
5. **Fetch Event Window** (line 217). One query per event family (`CYCLE.`, `BLOCKER.`, `PR.`, `MERGE.`, `CI.`, `CODE_REVIEW.`, `ACCEPTANCE.`, `DEPLOY.`, `INCIDENT.`) through the API's event query, filtered to this repository. At most 3 pages of 200 per family and 300 events in all, keeping the newest; a cut-short read sets `truncated`.
6. **Window Read?** (line 239). A failed read ends `failed` with **STANDUP.SYNTHESIS.FAILED**. It is never treated as a quiet day.
7. **Any Events?** (line 248). An empty window ends `skipped` with **STANDUP.SYNTHESIS.SKIPPED** (line 253), with no model call and no document.
8. **Fetch Previous Digest** (line 269). The accepted digest for the window of the same length just before this one, if any, as context.
9. **Dispatch Document Lifecycle** (line 281) with `documentType = findings`, `producerRole = scrum_master`, `producerAction = synthesize-standup`, producer variables `eventWindowJson`, `sprintPlanJson`, `previousDigest` and `repairNotes`. Repair and revise notes go into `repairNotes`. The window's event ids go as `validationContextJson`. `decisionExpiryMinutes` bounds the accept decision.
10. **Read Lifecycle Exit** (line 315) and **Accepted?** (line 334). Not accepted → **STANDUP.SYNTHESIS.FAILED** (line 375).
11. **Accepted In This Run?** (line 338). Only a digest accepted in this run emits **Emit Standup Blockers** (line 343, one **STANDUP.BLOCKER.FLAGGED** per blocker) and **STANDUP.SYNTHESIS.DIGEST** (line 358).
12. **Expose Output**.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository` | string | Required |
| `windowStartUtc`, `windowEndUtc` | string | Optional, both or neither (ISO 8601). Neither means the previous whole UTC day |
| `sprintPlanJson` | string | Optional sprint plan, to say what a movement means for the sprint |
| `tenantId` | string | Required; a verified, non-empty tenant id |
| `acceptanceRulesJson` | string | Optional rules |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A missing, zero or negative value means 1440 (24 hours) |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted; `skipped` for an empty window; `failed` for a bad input or a failed window read; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | Document id |
| `digestJson` | The digest |
| `findingCount`, `blockerCount`, `eventCount` | Counts |
| `truncated` | Whether the window read was cut short |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `scrum_master` / `synthesize-standup` |

## Events

`STANDUP.SYNTHESIS.STARTED`, `STANDUP.SYNTHESIS.SKIPPED`, `STANDUP.SYNTHESIS.DIGEST` (data: window, event count, `truncated`, finding and blocker counts), `STANDUP.SYNTHESIS.FAILED` (an error event), and `STANDUP.BLOCKER.FLAGGED` (tags `repository`, `tenantId`, `issueId`, `windowStartUtc`, `windowEndUtc`, `documentId`; data `owningRole` and the evidence event ids from the window), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it, and it is not on the scheduled-trigger allowlist: standups are started by a person.
- Blockers are flagged as events only; nothing assigns them to the owning role yet.
- Reviewed by the default single architect: `findings` has no type-specific acceptance row. Pass `acceptanceRulesJson` to choose a reviewer.

---

_See also: [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
