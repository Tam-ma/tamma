# Workflow: Delete Tenant

| | |
|---|---|
| **Definition ID** | `delete-tenant` |
| **Class** | `DeleteTenantWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DeleteTenantWorkflow.cs` |
| **Started by** | `TenantDeleteRequestedTrigger` (`apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TenantDeleteRequestedTrigger.cs:320`). It polls `platform_events` every 2 s for `TENANT.DELETE.REQUESTED`, which `POST /api/admin/tenants/{tenantId}/actions/delete` and `/actions/force-delete` write (platform owner only). It waits out a 5-minute cooling-off window (skipped for force-delete), then publishes the Elsa event `tenant-delete-requested`, which this workflow's start trigger listens for. |
| **Waits** | Only the start trigger (Elsa `Event`, line 81). The cooling-off wait is in the trigger service, not in the workflow. |

Line references without a path point into the source file above.

## Purpose

Tears down one tenant. Each destructive step catches its own error, records it, and lets the run continue. One terminal step then reports a single outcome.

## Steps

A plain sequence (line 186):

1. **On Delete Requested** (line 81). Start trigger.
2. **Initialize Inputs** (line 87). Requires `tenantId`; throws if missing.
3. **Mark Tenant Deleting** (line 112). Confirms the tenant is still `deleting` and emits `TENANT.DELETE.STARTED`. If an operator cancelled (`POST .../actions/cancel-delete`), it marks the run aborted and every later destructive step skips.
4. **Evict Tenant Pool** (line 121). Drops the cached connection pool before the schema is dropped.
5. **Backup Tenant Database** (line 130). Optional `pg_dump`, only when `Backup:DeletionBackup` is on.
6. **Guard Tenant Deleting** (line 143). Re-reads the tenant status as the last check before the drop. Aborts if cancelled.
7. **Drop Tenant Schema** (line 152). `DROP SCHEMA IF EXISTS t_<hex> CASCADE`.
8. **Drop Tenant Role** (line 161). `DROP OWNED BY`, then `DROP ROLE`.
9. **Cleanup Tenant Relationships** (line 170). Control-plane rows that point at the tenant.
10. **Emit Delete Terminal Event** (line 179). Exactly one of: `TENANT.DELETED.SUCCESS` (and the tenant row is soft-deleted and its placement released), `TENANT.DELETE.FAILED` (and `ProvisioningState = requires_manual_cleanup`), or `TENANT.DELETE.ABORTED` (nothing destroyed).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `tenantId` | GUID or string | Required. Set by the trigger. |
| `attempt` | int | Optional, default 1 |

## Outputs

None.

## Dispatches

None.

## Events

`TENANT.DELETE.STARTED`; per step `TENANT.DELETE.STEP_STARTED`, `.STEP_COMPLETED`, `.STEP_FAILED`, `.STEP_SKIPPED`; one terminal event `TENANT.DELETED.SUCCESS`, `TENANT.DELETE.FAILED` or `TENANT.DELETE.ABORTED` (`apps/tamma-elsa/src/Tamma.Activities/TenantLifecycle/TenantLifecycleEvents.cs:62`).

## Known gaps

- A failed backup (step 5) does not stop the drop. Only an abort makes later steps skip (`apps/tamma-elsa/src/Tamma.Activities/TenantLifecycle/EmitCleanupTerminalEventActivity.cs:443`). The run ends `TENANT.DELETE.FAILED`, but the schema is already gone.

---

_See also: [Clean Up Failed Tenant](Workflow-Clean-Up-Failed-Tenant) · [Create Tenant](Workflow-Create-Tenant) · [Workflows](Workflows)_
