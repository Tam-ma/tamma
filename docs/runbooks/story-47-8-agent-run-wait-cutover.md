# Story 47-8 agent-run wait cutover

Use this checkpoint before deploying the build that removes local dispatch and legacy routing inputs.

## Reconcile

1. Back up the control-plane, tenant, and Elsa PostgreSQL databases.
2. Stop admission of legacy single-user and local-executor runs. Do not stop tenant GitHub Actions dispatch, the webhook receiver, or `AgentRunWaitReconciler`.
3. As a platform owner, read `GET /api/admin/diagnostics/agent-run-wait-reconciliation`. The report reads pending control-plane and tenant `agent_run_waits` rows, live `agent-run-*` Elsa bookmarks, and `single-issue-cycle` workflow state. It never edits a wait, bookmark, or workflow.
4. Resolve every entry marked `RequiresOperatorResolution=true`. Do not rename bookmarks or rewrite historic event tags.

## Dispositions

- `ready_for_tenant_resume`: a supported tenant row, its exact bookmark, and an active workflow agree. Leave it in place; the normal webhook/poll resumer claims it once by installation, tenant, bookmark, and workflow instance.
- `drained_terminal`: the workflow already reached a terminal state. No resume is needed; close the pending row with the supported timeout or re-entry operation.
- `legacy_terminal_requires_row_resolution`: a legacy wait's workflow is terminal. Document the terminal outcome and close the row deliberately; never replay it through local dispatch.
- `legacy_requires_operator_resolution`: a legacy row still has a live bookmark. Keep a compatible worker until it drains, or cancel/time out/re-enter it at a supported workflow boundary. Then record its terminal outcome.
- `unresolved_*` and `matched_by_name_requires_review`: stop. These include missing or duplicate bookmarks, missing or ambiguous workflow instances, and unmatched active bookmarks. Establish the correct tenant and run identity before proceeding.
- `historic_terminal_bookmark`: a terminal workflow left a historic bookmark but no pending row. It needs no live resume.

A `ReadyForCutover=false` response is a stop condition. After legacy rows are deliberately closed and supported tenant waits have drained or remain exactly matched, repeat the report immediately before traffic switching. `ReadyForCutover=true` requires zero pending legacy waits and zero unresolved waits or bookmarks.

After deployment, duplicate webhook and poll delivery remains idempotent through Elsa's atomic bookmark claim and the wait row's pending-to-received compare-and-swap. Historic `mode`, `local`, `dev`, and `business` values in event/audit JSON remain data only and require no migration.
