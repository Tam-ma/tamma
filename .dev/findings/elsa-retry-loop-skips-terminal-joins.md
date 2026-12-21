# Elsa 3.5: a retry loop can make later WaitAny joins skip, so the run ends with no outputs

**When**: 2026-12-14, found while writing Story 41-31's runtime tests for `deployment-pipeline`
**Related**: `FlowJoins.cs`, `DeploymentPipelineWorkflow.cs` (the per-stage retry loops),
`EmergencyRollbackExecutionTests.cs`

## What happens

Run `deployment-pipeline` with a stage that fails every retry (dev, staging or production).
Every step runs: the stage retries 3 times, the failure events go out, and in production
the rollback runs and `DEPLOY.PIPELINE.FAILED` is sent. Then the run **finishes with an
empty output**: no `deploymentStatus`, no `rollbackStatus`. A caller cannot tell this from a
crash. The success path, and any failure that comes before a retry loop, write their outputs
normally.

## Why

Elsa 3.5.3's flowchart (the "counter" model) decides whether to run a node by counting visits
on its incoming links (`FlowScope`):

- a decision's untaken branch is visited as "not followed", and that skip spreads down the
  branch;
- a `WaitAny` join runs only if the most-visited incoming link was followed on its last
  visit (`AnyInboundConnectionsFollowed`); if every link was visited and none of the
  most-visited ones was followed, the join is skipped (`AllInboundConnectionsVisited` →
  `SkipOutboundActivityAsync`).

A decision inside a retry loop sends a fresh skip down its untaken branch on every pass. So
links on that branch pile up visits. A skip stops at the first join whose other links fell
behind, so the branches pile up at different rates. When the real path finally reaches a
join further down, a skipped link can have more visits than the followed one, and the join is
skipped. Nothing else is pending, so the flowchart completes quietly.

Moving the `*Ok` check after the retry decision does not fix it (tried). It changes which
join is out-counted, not whether one is.

## Rule

- Do not put a retry loop in a flowchart that has `WaitAny` joins downstream. Run the loop
  inside its own container (a nested flowchart or a `While`), so the outer flowchart sees one
  step with one exit.
- A runtime test must take every retry loop to its cap and check the **outputs**, not only
  the events. Structure tests cannot see this.

## Status

Fixed for `deployment-pipeline` (issue #734). Each stage (STARTED, deploy, extract, retry) is a
nested flowchart, so the pipeline's own flowchart has no loop.
`DeploymentPipelineStagedGateExecutionTests` takes every stage to its retry cap and checks the
outputs. The bug was wider than first written here: a dev or staging failure also skipped
`DEPLOY.PIPELINE.FAILED`, not only the outputs.

Other workflows with a retry loop ahead of `WaitAny` joins have not been checked.
