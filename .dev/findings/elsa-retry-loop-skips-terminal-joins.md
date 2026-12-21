# Elsa 3.5: a retry loop can make later WaitAny joins skip, so the run ends with no outputs

**When**: 2026-12-14, found while writing Story 41-31's runtime tests for `deployment-pipeline`
**Related**: `FlowJoins.cs`, `DeploymentPipelineWorkflow.cs` (the per-stage retry loops),
`EmergencyRollbackExecutionTests.cs`

## What happens

Run `deployment-pipeline` with a stage that fails every retry (dev, staging or production).
The stage retries 3 times, and in production the rollback runs and `DEPLOY.PIPELINE.FAILED` is
sent; for dev and staging even that event is lost. Then the run **finishes with an empty
output**: no `deploymentStatus`, no `rollbackStatus`. A caller cannot tell this from a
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

The same counting hits any step with several inbound links, join or not: without a join the step
waits for all of them, and a loop keeps the counts apart. A loop back to a step that the run may
not have passed is worse: Elsa stops with "Invalid backward connection".

## Rule

- In a flowchart with a loop, give each step that is reached from more than one exclusive branch
  a `FlowJoins.WaitAny` join. It creates an `AnyBranchJoin`, which runs when a branch arrives,
  whatever the counts say. Elsa's own `FlowJoin` does not.
- `Finish` can go without one if nothing else is pending: the run ends there anyway.
- A loop may only go back to a step that every way into the loop has passed.
- `LoopGraphExecutionTests` finds each flowchart with a loop by itself, nested ones too, and
  walks it on the real engine. A failure names the step that never ran.
- Elsa does not save that a step was entered through a loop's backward connection. Let that
  connection go to a step that does not wait. A step that waits there, and is also reached forward
  from an outer loop, is skipped after a resume.
- A runtime test must take every retry loop to its cap and check the **outputs** as well as the
  events. Structure tests cannot see this.

## Status

Fixed for `deployment-pipeline` in issue #734 (each stage is a nested flowchart), and for the
other coded workflows by `AnyBranchJoin`. `RetryLoopExecutionTests` runs them with every retry
failing. `AnyBranchJoin` reads Elsa's private `FlowScope` and `FlowGraph` entries, and a
test in `LoopGraphExecutionTests` names them if an Elsa upgrade changes them.
