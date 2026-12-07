---
title: "Workflow: Clarifying Questions"
---

**Definition ID:** `clarifying-questions`
**Class:** `ClarifyingQuestionsWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ClarifyingQuestionsWorkflow.cs`

> **Epic 39 (Story 39-13) — now a `document-lifecycle` binding (produces `Clarification`).** This workflow is a thin binding over the generic [Document Lifecycle](Document-Lifecycle) (`produce → validate → review → revise → accept`), run **twice** over the one `Clarification` document: run A produces the questions with the `(product_owner, clarify-requirements)` cell, the workflow delivers them and suspends on the human-answer bookmark, then run B produces the resolution with the `(product_owner, incorporate-answers)` cell. The old bespoke per-phase parsers (`ClarifyParsing`) and error-`Finish` terminals are **deleted**; each phase's validation, review, revision, and typed escalation are owned by the lifecycle. The bookmark-suspend/secure-resume seam is unchanged. The `CLARIFY.*` events still emit, now **alongside** the generic `DOCUMENT.*` events. The Flow Diagram and "Fail-Closed Parsing" section below describe the retired bespoke flow, kept for historical reference.

## Purpose

The Clarifying Questions workflow (Story 3.5) resolves requirement ambiguity with a human in the loop. Given an ambiguous issue/requirement it generates clarifying questions via the MEDIATED `llm-call` path (role=`product_owner`, action=`clarify-requirements`; the engine holds no LLM credential), DELIVERS them to the issue via the mediated git seam, SUSPENDS on a bookmark awaiting the human answers (with a durable SLA timeout), then RESUMES via the secure resume endpoint and incorporates the answers — a second `llm-call` — into a disambiguated requirement. Every transition is emitted as a `CLARIFY.*` DCB event.

It reuses the [Assessment](Workflow-Assessment) skeleton (llm-call → deliver → bookmark-wait → analyze/resume, fail-closed gates + error terminal), and is the clarification target that [Ambiguity Scoring](Workflow-Ambiguity-Scoring) routes to.

**Who calls it.** The [Single Issue Cycle](Workflow-Single-Issue-Cycle) runs it when `ambiguity-scoring` returns `decision = clarify`, after the pre-route and before any planning. See [Asking for requirements before planning](Workflow-Single-Issue-Cycle#asking-for-requirements-before-planning).

[Triage Ambiguity](/saas/workflows/triage-ambiguity) runs it during triage too. When nobody answers in time, triage carries on with the issue as written and posts a note saying so (it does not hand off to a person).

## Current flow

1. **Fresh run.** Run A produces the questions (`product_owner`, `clarify-requirements`) through the document lifecycle.
2. **Post the questions** on the issue as a comment. The comment ends with "Reply on this issue with your answers".
3. **Check the post.** If the questions could not be posted, the workflow records `CLARIFY.QUESTIONS.DELIVERY_FAILED`, does **not** wait, and ends with status `delivery_failed`. Nobody can answer questions they never saw. (When there is no issue to post on, the questions are only available through the API, and the workflow still waits.)
4. **Wait** for answers, with a durable timeout (`Clarify:AnswerTimeoutMinutes`, default 3 days). Answers arrive either through the resume API or as a reply on the issue (see [Replies on the issue](#replies-on-the-issue)).
5. **Answers received.** Run B produces the resolution (`product_owner`, `incorporate-answers`) and the workflow ends with `clarified`.
6. **Timeout.** The workflow ends with `timed_out`.

### Re-entry after a hand-off

When a re-queued issue reaches this workflow again and the store already holds accepted questions, or a resolution that is not resolved yet, the workflow never goes straight back to waiting:

1. It first reads the answers already on the issue: replies posted after Tamma's latest clarification-round comment, screened like any other answer (see [Who may answer](#who-may-answer)). The engine reads them through `GET /api/v1/git/{owner}/{repo}/issues/{n}/clarification-answers`, which reads every page of the issue's comments.
   - The questions comment starts a round. So after a **timeout**, the replies since the questions count, including any posted during the wait that never reached it.
   - The **"still unclear"** hand-off comment also starts a round, because the earlier replies were already used. After it, only newer replies count.
   - The timeout and delivery-failed hand-off comments don't start a round.
2. **Answers found:** it incorporates them straight away (Run B), with no wait.
3. **None found, or the issue could not be read:** it posts the questions again, as a new visible comment, and only then waits. If that post fails, it ends with `delivery_failed` again.

A resolution that is already resolved still short-circuits to `clarified`.

## Replies on the issue

The wait arms two resume paths besides its timeout:

- the session bookmark `document-input-{tenant}-{session}`, resumed through the resume API; and
- when the questions were posted on an issue, an issue bookmark `issue-reply-{tenant}-{repo}-{issue}`. The repository name is escaped so that two different repositories can never share this name.

When a person comments on the issue, Tamma.Api's issue-comment webhook handler forwards the comment to the engine (`POST /elsa/api/adl/issue-reply/resume`). The engine finds the wait by tenant, repository and issue, claims it so a repeated delivery cannot resume it twice, and resumes it with the comment as the answers. The tenant always comes from the signed webhook installation, never from the comment.

The webhook handler ignores:

- comments Tamma posted (every issue comment Tamma posts carries a hidden marker) and any bot account;
- comments on pull or merge requests, edits and deletions;
- short comments: "+1", emoji, or fewer than 10 letters or digits;
- comments from anyone who may not answer (below);
- deliveries that could not be tied to a tenant.

Platforms send comment events only when the hook subscribes to them. See [Git platforms](Multi-Git-Platform) and [GitHub integration](GitHub-Integration) for the one-time settings. Without them, replies on the issue don't resume the wait. If a reply doesn't resume the wait and the wait times out, re-queueing the issue reads the replies posted since the questions, including that one.

## Who may answer

An answer becomes the requirement that drives planning and code, so not every commenter counts:

- **The issue author** may answer.
- **On GitHub, the repository owner** (`author_association` OWNER) may answer.
- **Anyone else** needs write access or more, checked with a permission lookup. This includes GitHub `MEMBER` and `COLLABORATOR` commenters, who can be read-only. Commenters GitHub reports as `CONTRIBUTOR` or `NONE` are refused without a lookup.
- **On Gitea and Forgejo**, the permission lookup needs repository admin rights. For collaborators to answer there, Tamma's account needs repo admin; otherwise only the issue author can answer.
- **Never** a bot account, a GitHub App's own `[bot]` account, or the account Tamma posts as.

If the permission lookup fails, the comment is ignored and logged as a failed lookup.

## Historical flow (retired)

The diagram below is the bespoke flow before Story 39-13. It is kept for reference only.

```
+------------------+
| Read Inputs      |
| (requirement,    |
|  ambiguity       |
|  context)        |
+--------+---------+
         |
         v
+------------------+
| Generate         |
| Clarifying       |
| Questions        |
| (llm-call:       |
|  product_owner/  |
|  clarify-        |
|  requirements)   |
+--------+---------+
         |
         v
+------------------+
| Parse Questions  |
| (fail-closed)    |
+--------+---------+
         |
         v
+------------------+
| Questions OK?    |
+--+------------+--+
  YES            NO
   |              |
   v              v
+----------+ +------------------+
| Emit     | | Emit CLARIFY.    |
| CLARIFY. | | QUESTIONS.FAILED |
| QUESTIONS| | (LOUD)           |
| GENERATED| +--------+---------+
+----+-----+          |
     |                v
     v         +------------------+
+----------+   | LLM Call Error   |
| Deliver  |   | (Finish)         |
| Questions|   +------------------+
| (git     |
|  seam)   |
+----+-----+
     |
     v
+------------------+
| Emit CLARIFY.    |
| QUESTIONS.       |
| DELIVERED        |
+--------+---------+
         |
         v
+------------------+
| Wait For Answers |
| (bookmark +      |
|  durable SLA)    |
+--+------------+--+
Answered       Timeout
   |              |
   v              v
+----------+ +------------------+
| Store    | | Set Timeout      |
| Answers  | | Result           |
+----+-----+ +--------+---------+
     |                |
     v                v
+----------+ +------------------+
| Emit     | | Emit CLARIFY.    |
| ANSWERS. | | ANSWERS.TIMED_OUT|
| RECEIVED | | (LOUD)           |
+----+-----+ +--------+---------+
     |                |
     v                v
+----------+ +------------------+
| Incorpo- | | Expose Timeout   |
| rate     | | Output           |
| Answers  | +------------------+
| (llm-    |
|  call)   |
+----+-----+
     |
     v
+------------------+
| Incorporation OK?|
+--+------------+--+
  YES            NO
   |              |
   v              v
+----------+ +------------------+
| Emit     | | Emit CLARIFY.    |
| REQUIRE- | | INCORPORATION.   |
| MENTS.   | | FAILED (LOUD)    |
| CLARIFIED| +--------+---------+
+----+-----+          |
     |                v
     v         +------------------+
+----------+   | LLM Call Error   |
| Expose   |   | (Finish)         |
| Output   |   +------------------+
+----------+
```

## Bookmark Points

| Bookmark | Activity | Waits For | Outcomes |
|----------|----------|-----------|----------|
| `document-input-{tenant}-{session}` | `WaitForDocumentInputActivity` | Answers through the secure resume endpoint | `Received` |
| `issue-reply-{tenant}-{repo}-{issue}` | `WaitForDocumentInputActivity` | A reply on the issue, forwarded by the issue-comment webhook | `Received` |
| durable delay | `WaitForDocumentInputActivity` | The answer SLA (`Clarify:AnswerTimeoutMinutes`, default 4320 = 3 days) | `Timeout` |

The SLA is a durable `DelayFor` bookmark (EF-persisted, re-armed by `Elsa.Scheduling` after a host restart), so an unanswered question set terminates as a real `Timeout` even across restarts.

## Secure Resume

- Public API: `POST /api/adl/clarify/resume` (`WorkflowsManage` policy — SaaS member-role users get 403), which forwards to the engine's `ClarifyResumeEndpoint`.
- Issue replies: `POST /elsa/api/adl/issue-reply/resume` (engine service only), called by the issue-comment webhook handler. A missing tenant is refused (400); more than one waiting clarification on the same issue is refused (409).
- One canonical bookmark-name builder is shared by the suspend and resume sides; the tenant id is server-derived and folded into the bookmark name, so a cross-tenant resume attempt 404s (no IDOR). 0 matching bookmarks → 404; more than 1 → 409.

## Sub-Workflows Dispatched

| Workflow | Wait? | Purpose |
|----------|-------|---------|
| `llm-call` | Yes | Question generation — role=`product_owner`, action=`clarify-requirements`, tools disabled |
| `llm-call` | Yes | Answer incorporation — same role/action, folding the human answers into a disambiguated requirement |

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Session identifier (a new one is minted if empty) |
| `issueId` | string | Issue identifier |
| `requirement` | string | The ambiguous requirement text |
| `repository` | string | Repository slug (owner/repo) for the issue-comment delivery |
| `issueNumber` | int | Issue number for the issue-comment delivery |
| `ambiguityContext` | string | Optional ambiguity context (e.g. the scoring breakdown) |
| `tenantId` | string | Tenant id (GUID string, or empty in single-user mode) |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `sessionId` | string | Session identifier |
| `status` | string | `clarified`, `timed_out`, `delivery_failed` (the questions could not be posted, so nothing waited), or `failed` |
| `clarifiedRequirement` | string | The disambiguated requirement JSON (success path) |
| `answers` | string | The person's answers as they wrote them. The Single Issue Cycle passes them to [Final Acceptance](Workflow-Final-Acceptance), which checks each thing they ask for. Empty on a re-entry that did not wait for answers |
| `resolved` | bool | Whether the ambiguity was resolved |

## Events Emitted

| Event | Status | When |
|-------|--------|------|
| `CLARIFY.QUESTIONS.GENERATED` | success | A non-empty question set was parsed |
| `CLARIFY.QUESTIONS.DELIVERED` | success | Questions delivered to the issue |
| `CLARIFY.ANSWERS.RECEIVED` | success | Human answers arrived via the resume endpoint |
| `CLARIFY.REQUIREMENTS.CLARIFIED` | success | Answers incorporated into a disambiguated requirement |
| `CLARIFY.QUESTIONS.FAILED` | error (LOUD) | Question-generation `llm-call` failed or output was unparseable |
| `CLARIFY.INCORPORATION.FAILED` | error (LOUD) | Incorporation `llm-call` failed or output was unparseable |
| `CLARIFY.ANSWERS.TIMED_OUT` | error (LOUD) | Answer SLA expired with no response |
| `CLARIFY.QUESTIONS.DELIVERY_FAILED` | error (LOUD) | The questions could not be posted on the issue; no wait was armed |

## Delivery Channels

`DeliverClarifyingQuestionsActivity` posts the questions as an issue comment via the mediated git seam (`PATCH /api/v1/git/{repo}/issues/{n}`; the per-tenant git token is resolved API-side — the engine holds no git credential). When no issue coordinates are supplied it falls back to `api` mode (the questions are already durable in workflow state). The questions comment carries a hidden "clarification round" marker, so a later re-entry can find the replies posted after it. A failed post ends the workflow with `delivery_failed` instead of waiting.

## Fail-Closed Parsing

`ClarifyParsing` mirrors the other Epic-3 parsers: `ParseQuestions` yields an empty list (→ error terminal) when nothing parseable is found; `ParseClarification` returns `null` when the clarified-requirement field is missing/empty. The workflow never proceeds with fabricated questions or a fabricated clarification.

---

_See also: [Ambiguity Scoring](Workflow-Ambiguity-Scoring) | [Design Proposal](Workflow-Design-Proposal) | [Assessment](Workflow-Assessment) | [LLM Call](Workflow-LLM-Call) | [Workflows Index](Workflows)_
