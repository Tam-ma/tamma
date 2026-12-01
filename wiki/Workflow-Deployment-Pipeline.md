---
title: "Workflow: Deployment Pipeline"
---

**Definition ID:** `deployment-pipeline`
**Class:** `DeploymentPipelineWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs`

## Purpose

The Deployment Pipeline promotes a merged change through three stages in order: QA, UAT, Production. Each stage dispatches an `llm-call` with `role=devops` and `action=deploy` (tools on) and reads the stage's result from the answer. A stage counts as deployed only when the answer says so explicitly. If a stage fails, the pipeline stops and reports which stage failed.

## Flow

The interactive diagram on this page at wiki.tamma.dev is generated from the workflow source, so it always shows the current nodes and edges. The text below is the short version.

```
Init (deploymentStatus starts as "failed")
  |
QA:   gate check -> [approval wait when a person must approve] -> deploy -> read result
  |-- failed (after up to 3 tries) -> deploymentStatus = failed:qa
  v
UAT:  gate check -> [approval wait] -> deploy -> read result
  |-- failed -> deploymentStatus = failed:uat
  v
Prod: gate check
  |-- denied                  -> no deploy, the production stage fails
  |-- a person must approve   -> approval wait
  |       |-- approve         -> deploy
  |       '-- reject / invalid -> no deploy, the production stage fails
  '-- automated               -> deploy
          |-- success -> create the release -> deploymentStatus = success
          '-- failed  -> roll back production -> the production stage fails
```

- **A stage result is fail-closed.** The stage starts as failed and is promoted only by an explicitly parsed `status: "success"`. A missing, empty or unreadable answer, or a failed dispatch, is a failed stage.
- **Each stage is retried** up to 3 times before it fails.
- **A failed production deploy is rolled back** with a second `llm-call` (`action=rollback`), and the pipeline still reports the production stage as failed.
- **After a successful production deploy** the pipeline creates a release on the git platform. If that fails, the deploy still counts; `releaseStatus` says `failed`.
- The whole pipeline starts with `deploymentStatus = "failed"`, so a fault inside it can never read as a success.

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
| `tenantId` | string | Owning tenant |
| `requireProdApproval` | bool | Forces the production approval wait, whatever the autonomy gate says |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `deploymentStatus` | string | `success` or `failed:<stage>` (e.g., `failed:qa`) |
| `completedStages` | string | JSON array of stages that completed successfully |
| `releaseTag` | string | The tag of the release created after a successful production deploy |
| `releaseStatus` | string | `created` or `failed` |
| `releaseUrl` | string | The release's URL |
| `rollbackStatus` | string | The result of the production rollback, when one ran |

## Stage Result Extraction

Each stage's answer is parsed for a `status` field. The stage is successful only when the answer contains `status: "success"`. Anything else — no answer, an answer that cannot be parsed, a failed dispatch, or any other status — is a failed stage, and the reason is recorded on the stage's `DEPLOY.*` event. Completed stages are added to the `completedStages` array.

---

_See also: [Merge](/workflows/merge) | [Single Issue Cycle](/workflows/single-issue-cycle) | [Workflows Index](/workflows)_
