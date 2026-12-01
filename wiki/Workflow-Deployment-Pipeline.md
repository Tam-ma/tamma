---
title: "Workflow: Deployment Pipeline"
---

**Definition ID:** `deployment-pipeline`
**Class:** `DeploymentPipelineWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs`

## Purpose

The Deployment Pipeline workflow handles post-merge deployment through three sequential stages: QA, UAT, and Production. Each stage dispatches an `llm-call` with `role=devops` and `action=deploy` to generate deployment instructions, then evaluates the result. If any stage fails, the pipeline stops and reports which stage failed.

## Flow Diagram

```
+------------------+
|   Initialize     |
| (read inputs)    |
+--------+---------+
         |
         v
+------------------+
| QA Deploy        |
| (llm-call:       |
|  devops, deploy) |
+--------+---------+
         |
         v
+------------------+
| Extract QA       |
| Result           |
+--------+---------+
         |
         v
    +----------+
    | QA OK?   |
    +---+--+---+
   Yes  |  |  No
        |  |
        v  +------+
+------------------+  |
| UAT Deploy       |  v
| (llm-call:       |  +--------+
|  devops, deploy) |  | QA     |
+--------+---------+  | Failed |
         |            +---+----+
         v                |
+------------------+      |
| Extract UAT      |      |
| Result           |      |
+--------+---------+      |
         |                |
         v                |
    +----------+          |
    | UAT OK?  |          |
    +---+--+---+          |
   Yes  |  |  No          |
        |  |              |
        v  +------+       |
+------------------+  |   |
| Prod Deploy      |  v   |
| (llm-call:       |  +--------+
|  devops, deploy) |  | UAT    |
+--------+---------+  | Failed |
         |            +---+----+
         v                |
+------------------+      |
| Extract Prod     |      |
| Result           |      |
+--------+---------+      |
         |                |
         v                |
    +----------+          |
    | Prod OK? |          |
    +---+--+---+          |
   Yes  |  |  No          |
        |  |              |
        v  +------+       |
  +---------+     |       |
  | Set     |     v       |
  | Success |  +--------+ |
  +----+----+  | Prod   | |
       |       | Failed | |
       v       +---+----+ |
  +---------+      |      |
  | Set     |<-----+------+
  | Outputs |
  +----+----+
       |
       v
  +---------+
  | Finish  |
  +---------+
```

## Deployment Stages

| Stage | LLM Variables | Description |
|-------|---------------|-------------|
| QA | `stage=qa` | Deploy to QA environment |
| UAT | `stage=uat` | Deploy to UAT environment |
| Production | `stage=production` | Deploy to production |

Each stage dispatches `llm-call` with:
- `role=devops`, `action=deploy`
- Variables: `stage`, `repository`, `mergeSha`, `issueNumber`, `branchName`, `completedStages`
- `enableTools=true`

## Approvals

Before each stage the pipeline asks the autonomy gate whether Tamma may deploy by itself (`effect:deploy.qa`, `effect:deploy.uat`, `effect:deploy.prod`). When a person must approve, the stage waits on `WaitForDeploymentApprovalActivity`.

- **Approve** deploys the stage.
- **Reject** or **cancel** ends the stage without deploying.
- **Nobody decides.** The wait does not expire and does not fail the pipeline: by this point the change is already merged. After `Deployment:ApprovalEscalationMinutes` (default 24 hours) the gate emits `DEPLOY.STAGE.APPROVAL_ESCALATED` (QA, UAT) or `DEPLOY.PRODUCTION.APPROVAL_ESCALATED`, keeps waiting, and reminds again with a growing interval (the window, then twice it, four times it, up to seven days). A late decision still resumes it. A reminder never deploys anything.

## Variables

| Variable | Type | Description |
|----------|------|-------------|
| `Repository` | string | Repository identifier |
| `MergeSha` | string | Merge commit SHA to deploy |
| `IssueNumber` | int | Issue number |
| `BranchName` | string | Branch name |
| `DeploymentStatus` | string | Overall status: `pending`, `success`, or `failed:<stage>` |
| `CompletedStages` | string | JSON array of completed stage names |
| `CurrentStage` | string | Currently executing stage |
| `StageResult` | string | Result of current stage (`success` or `failed`) |

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository identifier |
| `mergeSha` | string | Merge commit SHA to deploy |
| `issueNumber` | int | Issue number |
| `branchName` | string | Branch name |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `deploymentStatus` | string | `success` or `failed:<stage>` (e.g., `failed:qa`) |
| `completedStages` | string | JSON array of stages that completed successfully |

## Stage Result Extraction

Each stage's LLM response is parsed for a `status` field. If the response contains valid JSON with `{"status": "failed"}`, the stage is marked as failed. Otherwise the stage is treated as successful (optimistic default). Completed stages are accumulated in the `CompletedStages` array.

---

_See also: [Merge](/workflows/merge) | [Single Issue Cycle](/workflows/single-issue-cycle) | [Workflows Index](/workflows)_
