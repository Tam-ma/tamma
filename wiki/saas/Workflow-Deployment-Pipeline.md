# Workflow: Deployment Pipeline

| | |
|---|---|
| **Definition ID** | `deployment-pipeline` |
| **Class** | `DeploymentPipelineWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) after the PR is merged (`SingleIssueCycleWorkflow.cs:1746`), and the [Release](Workflow-Release) flow after it publishes a release. Both wait for completion. |
| **Waits** | `WaitForDeploymentApprovalActivity` at a stage gate when the autonomy dial does not automate it. It escalates after 24 hours and keeps waiting (see Known gaps). |

Line references without a path point into the source file above.

## Purpose

Promotes a merged change through dev, staging and production, then cuts a release. Each stage has an autonomy gate, a deploy step and up to 3 retries (line 111). A failed production deploy is rolled back. `deploymentStatus` starts as `failed` and changes only on full success.

## Steps

1. **Initialize** (line 172). The run needs a valid `tenantId` GUID; without one it faults (`apps/tamma-elsa/src/Tamma.Activities/Core/TenantRunScope.cs:5`).
2. **Dev stage.**
   - **Check Dev Deploy Gate** (line 198, `effect:deploy.dev`). `Denied` → fail. Not automated, or `requireDevApproval` set → **Wait Dev Approval** (line 229); `Reject` or `Invalid` → fail.
   - `DEPLOY.STAGE.STARTED` → **Dev Deploy** (line 255) → read the result (line 258). Only an explicit `status: "success"` counts.
   - Success → `DEPLOY.STAGE.SUCCESS`. Failure → retry while under 3, then `DEPLOY.STAGE.FAILED` → fail.
3. **Staging stage** (lines 284-357). Same shape, with `effect:deploy.staging` and `requireStagingApproval`.
4. **Production.**
   - **Check Prod Deploy Gate** (line 434, `effect:deploy.prod`). `Denied` → `DEPLOY.PRODUCTION.REJECTED` → fail.
   - Approval needed when `requireProdApproval` is set or the gate does not automate (line 463). Then `DEPLOY.PRODUCTION.APPROVAL_REQUESTED` → **Wait Prod Approval** (line 485) → `APPROVED` or `REJECTED`.
   - **Prod Deploy** (line 514). Failure after retries → **find the release to return to** (the release that was live before this deploy, from Tamma's deploy history; `DEPLOY.ROLLBACK.TARGET_RESOLVED/UNRESOLVED`) → `DEPLOY.ROLLBACK.STARTED` → **Rollback** → `DEPLOY.ROLLBACK.SUCCESS/FAILED` → fail. The rollback is told that release as `targetRef`. If the lookup fails, the rollback still runs with an empty target, and the agent works it out from the project's records. The rollback events carry `source: "pipeline"`.
5. **Release.** Tag `deploy-{first 7 of mergeSha}` (line 573) → **Create Release** (line 593) through the Tamma API. A release failure sets `releaseStatus = failed` but does not undo the deploy.
6. **Success** (line 644): `deploymentStatus = success` → `DEPLOY.PIPELINE.SUCCESS`. Failure paths end with `DEPLOY.PIPELINE.FAILED`.

Every deploy and rollback step is an [LLM Call](Workflow-LLM-Call) as `devops` / `deploy` (or `rollback`) with tools on (line 883). There is no dedicated deploy activity.

The API accepts `dev`, `staging` and `production` (alias `prod`) for approval. Each stage has its own bookmark. The QA environment has a reserved catalog key and no pipeline stage.

## Answering an approval

A person answers a waiting gate with `POST /api/adl/deploy-approval/resume` (`apps/tamma-elsa/src/Tamma.Api/Endpoints/AdlEndpoints.cs`). The body has `repository`, `decision` (`approve` or `reject`), an optional `feedback` and an optional `stage` (default `production`). It names the deployment one of two ways:

| Deployment | Fields | Bookmark |
|------------|--------|----------|
| From an issue | `issueNumber` and `mergeSha` | `adl-deploy-{stage}-approval-{tenant}-{repo}-{issue}-{sha}` |
| From a release (no issue) | `releaseTag`, for example `v1.4.0` | `adl-deploy-{stage}-approval-{tenant}-{repo}-release-{tag}-{hash}` |

Give one or the other, not both: a release request with `mergeSha` or a nonzero `issueNumber` is refused. The release key ends with a hash of the exact repository and tag, because the readable part folds characters (`acme/pay-api` and `acme/pay_api` would otherwise share a key). The gate uses the release key whenever the run has a `releaseTag` input. The tenant comes from the caller, and the approver is the signed-in user. A release gate's escalation event carries `releaseTag`, so the person knows what to answer with.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `mergeSha` | string | Merged commit |
| `issueNumber` | int | Issue. `0` for a release deployment. |
| `branchName` | string | Source branch |
| `tenantId` | string | Required tenant GUID |
| `requireProdApproval` | bool | Force a human production approval |
| `requireDevApproval` / `requireStagingApproval` | bool | Force a human approval at dev / staging too. The [Hosting](Workflow-Hosting) flow sets them from its access table. |
| `releaseTag` | string | Set by the [Release](Workflow-Release) flow: the release is already cut, so this pipeline cuts none. Approval gates are then keyed on this tag. |
| `skipRelease` | bool | The repo uses the Release flow: deploy without cutting a release |

## Outputs

| Output | Description |
|--------|-------------|
| `deploymentStatus` | `success` or `failed:<stage>` (for example, `failed:dev`) |
| `completedStages` | JSON list of stages that succeeded |
| `releaseTag`, `releaseStatus`, `releaseUrl` | Release result |
| `rollbackStatus` | Set when a rollback ran |

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Each deploy attempt per stage, and the rollback. Waits. |

## Events

`DEPLOY.STAGE.STARTED/SUCCESS/FAILED`, `DEPLOY.STAGE.APPROVAL_REQUESTED/APPROVED/REJECTED`, `DEPLOY.PRODUCTION.APPROVAL_REQUESTED/APPROVED/REJECTED`, `DEPLOY.ROLLBACK.STARTED/SUCCESS/FAILED`, `DEPLOY.PIPELINE.SUCCESS/FAILED` (`apps/tamma-elsa/src/Tamma.Activities/ADL/DeployEvents.cs:30`), and `RELEASE.CREATED.SUCCESS/FAILED` from Create Release.

## Known gaps

- Approval waits stay open. After `Deployment:ApprovalEscalationMinutes` (24 hours by default), the wait emits an escalation event and continues waiting for a decision.
- A post-deploy health check, per-stage timeouts and notifications are listed as follow-ups in the class comment.
- When a stage fails every retry, the run ends without its outputs (`deploymentStatus`, `rollbackStatus`). The events, including the rollback's, are still sent. Elsa 3.5 skips the final joins after a retry loop; see issue #734.
- This pipeline rolls back only while its own production deploy is failing. To roll back a release that already shipped, use [Emergency Rollback](Workflow-Emergency-Rollback).

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Merge](Workflow-Merge) · [Workflows](Workflows)_
