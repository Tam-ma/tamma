# Workflow: Code Review

**Definition ID:** `code-review`
**Class:** `CodeReviewWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CodeReviewWorkflow.cs`

> **The issue cycle does not use this workflow.** The [Single Issue Cycle](Workflow-Single-Issue-Cycle) reviews its pull request with the [Code Review Panel](Workflow-Code-Review-Panel), after the [Security Scan](Workflow-Security-Scan). This page describes the mentorship review, which the [Mentorship](Workflow-Mentorship) workflow uses.

## Purpose

The Code Review workflow manages the **full PR lifecycle** from creation through review, fix guidance, and merge. It uses bookmark-based waiting for external events (PR reviews, fix submissions) and supports up to 5 fix iterations before escalating to a senior developer.

## Flow Diagram

```
+------------------+
| Create PR        |
| (CreatePR        |
|  Activity)       |
+--------+---------+
         |
         v
+------------------+
| Store PR Result  |
+--------+---------+
         |
         v
+------------------+
| PR Created?      |
+--+------------+--+
  YES            NO
   |              |
   v              v
+------------------+  +------------------+
| Request Review   |  | Emit Failure     |
+--------+---------+  | Outputs          |
         |            +------------------+
         v
+------------------+
| Monitor Review   |<---------+
| (bookmark: waits |          |
|  for webhook)    |          |
+--+--+--+-----+--+          |
   |  |  |     |              |
   |  |  |     |              |
Approved |  Commented         |
   |  |  |     |              |
   |  |  |     +---->(self)   |
   |  |  |                    |
   | Changes   TimedOut       |
   | Requested    |           |
   |  |           v           |
   |  |  +------------------+ |
   |  |  | Escalate:        | |
   |  |  | Review Timeout   | |
   |  |  +--+----------+--+ |
   |  |    Resolved  Rejected |
   |  |       |          |    |
   |  |       v          v    |
   |  |   [Merge]   [Failure] |
   |  |                       |
   |  v                       |
   |  +------------------+   |
   |  | Store Review     |   |
   |  | Comments         |   |
   |  +--------+---------+   |
   |           |              |
   |           v              |
   |  +------------------+   |
   |  | Increment        |   |
   |  | Iteration        |   |
   |  +--------+---------+   |
   |           |              |
   |           v              |
   |  +------------------+   |
   |  | Deliver Fix      |   |
   |  | Guidance         |   |
   |  +--------+---------+   |
   |           |              |
   |           v              |
   |  +------------------+   |
   |  | Wait for Fixes   |   |
   |  | (bookmark)       |   |
   |  +--+------------+--+   |
   |   Fixes      TimedOut   |
   |   Received       |      |
   |     |            v      |
   |     |   [Escalate:      |
   |     |    Timeout]       |
   |     v                   |
   |  +------------------+  |
   |  | Re-Request Review|  |
   |  +--------+---------+  |
   |           |             |
   |           v             |
   |  +------------------+  |
   |  | Max Iterations?  |  |
   |  +--+------------+--+  |
   |    YES            NO   |
   |     |              |    |
   |     v              +----+
   |  +------------------+
   |  | Escalate:        |
   |  | Max Iterations   |
   |  +--+----------+--+
   |    Resolved  Rejected
   |       |          |
   |       v          v
   |   [Merge]   [Failure]
   |
   v
+------------------+
| Merge and        |
| Complete Review  |
+--------+---------+
         |
         v
+------------------+
| Emit Success     |
| Outputs          |
+------------------+
```

## Bookmark Points

This workflow has **4 bookmark suspension points** where it waits for external events:

| Bookmark | Activity | Waits For | Timeout |
|----------|----------|-----------|---------|
| Review monitoring | `MonitorReviewActivity` | PR review webhook (approved/changes requested) | 24 hours |
| Fix submission | `WaitForFixesActivity` | Push event on PR branch | 24 hours |
| Escalation (max iterations) | `EscalateReviewActivity` | Senior developer response | No timeout |
| Escalation (timeout) | `EscalateReviewActivity` | Senior developer response | No timeout |

## Review Outcomes

| Outcome | Source | Action |
|---------|--------|--------|
| **Approved** | `MonitorReview` | Proceed to merge |
| **ChangesRequested** | `MonitorReview` | Store comments, deliver guidance, wait for fixes |
| **Commented** | `MonitorReview` | Loop back to monitor (informational comment) |
| **TimedOut** | `MonitorReview` | Escalate to senior |
| **FixesReceived** | `WaitForFixes` | Re-request review |
| **Resolved** | `EscalateReview` | Proceed to merge |
| **Rejected** | `EscalateReview` | Fail the workflow |

## Fix Iteration Loop

When changes are requested:

1. Review comments are stored as JSON
2. Iteration counter is incremented
3. `DeliverGuidanceActivity` sends fix guidance to the junior developer
4. `WaitForFixesActivity` suspends until fixes are pushed (or times out)
5. `ReRequestReviewActivity` requests another review
6. If iterations < 5, loops back to `MonitorReview`
7. If iterations >= 5, escalates to senior

## Escalation

Two escalation scenarios:

| Reason | Trigger | Activity |
|--------|---------|----------|
| `MaxIterationsReached` | 5+ fix iterations without approval | `EscalateReview` |
| `ReviewTimeout` | Review or fix submission timed out (24h) | `EscalateTimeout` |

Both escalation activities support two outcomes: `Resolved` (merge) and `Rejected` (fail).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `SessionId` | string | Session identifier |
| `StoryId` | string | Story being reviewed |
| `JuniorId` | string | Junior developer ID |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `success` | bool | Whether the review completed successfully |
| `prUrl` | string | PR URL (on success) |
| `iterations` | int | Number of review iterations |
| `errorMessage` | string | Error message (on failure) |

---

## Review Fix (removed)

`review-fix` was removed. Nothing started it and it changed no files. Review comments on Tamma's own pull requests are now handled by [PR Review Feedback](Workflow-PR-Review-Feedback).

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Mentorship](Workflow-Mentorship) | [Workflows Index](Workflows)_
