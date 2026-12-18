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

Writes a standup digest for one repository from the team's recorded events in a time window: what moved, what is blocked and what is at risk. The digest is a `findings` document. Every finding must cite the id of at least one event in the window, copied exactly (a citation that only contains an id does not count); a finding that cites none is sent back for repair (`CITATION_UNANCHORED`). A finding about something blocked carries a `blocker` naming the role that must act (`owningRole`) and, when known, the blocked issue. Each blocker in the accepted digest becomes one **STANDUP.BLOCKER.FLAGGED** event.

Nothing is posted or assigned. The digest, its outputs and the events are the result. Routing each blocker to its owner's Task View needs a producer of `TaskAssigned`, which does not exist yet.

The digest is keyed on the repository and the window, each end to the tick: `repo#standup@2026-12-14T00:00:00.0000000Z..2026-12-15T00:00:00.0000000Z`. Two different windows never share a key, however close they are.

Running the same window again:

- **Accepted digest.** The run reads the stored digest and reports it, blockers included. It does not read the window, call the model, run the lifecycle, or emit `STARTED`, `DIGEST` or `BLOCKER.FLAGGED` again. The only new event is the one `DOCUMENT.REENTERED` that records the re-read. A stored digest that is missing or empty ends `failed`.
- **Digest waiting for a decision.** The run writes nothing and sends no second acceptance request. It ends `pending`, names the waiting session in `pendingDecisionSessionId`, and emits **STANDUP.SYNTHESIS.SKIPPED** with reason `decision-pending`. Decide the waiting digest instead.
- **Digest rejected, expired or never delivered.** That decision is closed, so the re-run is a new attempt on purpose. It writes a new digest and sends a new request.
- **Not caught yet.** A re-run that starts while the first run is still writing its digest, before it has sent the request, writes a second one.

## Steps

1. **Read Inputs** (line 112). The tenant must be a verified, non-empty id (`TenantRunScope.Require`), and a repository is required. The window is `windowStartUtc`..`windowEndUtc`, or the previous whole UTC day when both are left out. A window must start before it ends, cover at most 7 days, and not end in the future.
2. **Inputs Valid?** (line 164). A bad input ends the run `failed` with **STANDUP.SYNTHESIS.FAILED** before anything is read.
3. **Compute Re-Entry Position** (line 170), then **Re-Entry Read OK?** (line 185). If the document store cannot be read, the run ends `failed` with **STANDUP.SYNTHESIS.FAILED**; it never stops without an event. Then **Read Position Stage** (line 203).
4. **Fresh Run?** (line 221). A fresh run first runs **Find Open Decision** (line 229): is a digest for this window still waiting for a decision? If that read fails, the run ends `failed` (**Open Decision Read OK?**, line 239). If a digest is waiting (**Decision Pending?**, line 256), the run ends `pending` with **STANDUP.SYNTHESIS.SKIPPED** (line 269). Otherwise it emits **STANDUP.SYNTHESIS.STARTED** (line 291). A re-entry goes to **Already Accepted?** (line 286). An accepted digest is read from the stored copy by **Read Accepted Digest** (line 448). A draft still in review reads the window again, because its validation needs the event ids.
5. **Fetch Event Window** (line 304). One query per event family (`CYCLE.`, `BLOCKER.`, `PR.`, `MERGE.`, `CI.`, `CODE_REVIEW.`, `ACCEPTANCE.`, `DEPLOY.`, `INCIDENT.`) through the API's event query. The query has no repository filter, so each family is paged until the window is done and filtered to this repository here; other repositories' events cannot use up the read. A safety stop of 50 pages of 200 per family, and 300 events in all (keeping the newest), sets `truncated`. An event with no id is dropped, because it cannot be cited. An event with no time, or a time outside the window, fails the read. An event at exactly the window's end belongs to the next window.
6. **Window Read?** (line 337). A failed read ends `failed` with **STANDUP.SYNTHESIS.FAILED**. So does a read that was cut short before any of this repository's events were read. Neither is ever treated as a quiet day.
7. **Any Events?** (line 346). An empty window ends `skipped` with **STANDUP.SYNTHESIS.SKIPPED** (line 351, reason `no-events`), with no model call and no document.
8. **Fetch Previous Digest** (line 368). The accepted digest for the window of the same length just before this one, if any, as context.
9. **Dispatch Document Lifecycle** (line 380) with `documentType = findings`, `producerRole = scrum_master`, `producerAction = synthesize-standup`, producer variables `eventWindowJson`, `sprintPlanJson`, `previousDigest` and `repairNotes`. Repair and revise notes go into `repairNotes`. The window's event ids go as `validationContextJson`. `decisionExpiryMinutes` bounds the accept decision.
10. **Read Lifecycle Exit** (line 414) and **Accepted?** (line 468). An accepted digest is only reported when it has a real document id and a non-empty body that validates; otherwise the run ends `failed`. Not accepted → **STANDUP.SYNTHESIS.FAILED** (line 509).
11. **Accepted In This Run?** (line 472). Only a digest accepted in this run emits **Emit Standup Blockers** (line 477, one **STANDUP.BLOCKER.FLAGGED** per blocker) and **STANDUP.SYNTHESIS.DIGEST** (line 492).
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
| `status` | `completed` when accepted; `skipped` for an empty window; `pending` when a digest for the window is waiting for a decision; `failed` for a bad input, a failed or cut-short read, or a missing accepted digest; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | Document id |
| `digestJson` | The digest |
| `findingCount`, `blockerCount`, `eventCount` | Counts |
| `truncated` | Whether the window read was cut short |
| `pendingDecisionSessionId` | The waiting decision session, when `status` is `pending` |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `scrum_master` / `synthesize-standup` |

## Events

`STANDUP.SYNTHESIS.STARTED`, `STANDUP.SYNTHESIS.SKIPPED` (data `reason`: `no-events` or `decision-pending`), `STANDUP.SYNTHESIS.DIGEST` (data: window, event count, `truncated`, finding and blocker counts), `STANDUP.SYNTHESIS.FAILED` (an error event), and `STANDUP.BLOCKER.FLAGGED` (tags `repository`, `tenantId`, `issueId`, `windowStartUtc`, `windowEndUtc`, `documentId`; data `owningRole` and the evidence event ids from the window), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it, and it is not on the scheduled-trigger allowlist: standups are started by a person.
- Blockers are flagged as events only; nothing assigns them to the owning role yet.
- The window is matched by each event's `repository` tag. Blocker events carry it (the [Blocker Diagnosis](Workflow-Blocker-Diagnosis) emitters tag the story's repository); an event family whose producer leaves the tag out is not read.
- Reviewed by the default single architect: `findings` has no type-specific acceptance row. Pass `acceptanceRulesJson` to choose a reviewer.

---

_See also: [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
