# Workflow: Clean Up Failed Tenant

| | |
|---|---|
| **Definition ID** | `clean-up-failed-tenant` |
| **Class** | `CleanUpFailedTenantWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CleanUpFailedTenantWorkflow.cs` |
| **Started by** | `TenantCleanupRequestedTrigger` (`apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TenantCleanupRequestedTrigger.cs:201`). It polls `platform_events` every 2 s for `TENANT.CLEANUP.REQUESTED`, which `POST /api/admin/tenants/{tenantId}/cleanup` writes (platform owner only), and publishes the Elsa event `tenant-cleanup-requested`. |
| **Waits** | Only the start trigger (Elsa `Event`, line 118) |

Line references without a path point into the source file above.

## Purpose

Best-effort teardown of a tenant left in a damaged state, started by an operator. Each step catches its own error and the run continues. One terminal step reports the outcome.

## Steps

A plain sequence (line 194):

1. **On Cleanup Requested** (line 118). Start trigger.
2. **Initialize Inputs** (line 128). Requires `tenantId`; throws if missing.
3. **Evict Tenant Pool** (line 153).
4. **Drop Tenant Schema** (line 161). `DROP SCHEMA IF EXISTS ... CASCADE` on the assigned pool database.
5. **Drop Tenant Role** (line 169). `DROP OWNED BY`, then `DROP ROLE IF EXISTS`.
6. **Soft Delete Tenant Row** (line 177). Stamps the control-plane `tenants` row, with the note.
7. **Emit Cleanup Terminal Event** (line 186). `TENANT.DELETED.SUCCESS` if all four steps succeeded, else `TENANT.DELETE.FAILED` with the failed steps, and `ProvisioningState = requires_manual_cleanup`.

Unlike [Delete Tenant](Workflow-Delete-Tenant), there is no cancellation check and no backup.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `tenantId` | GUID or string | Required |
| `note` | string | Optional operator note |

## Outputs

None.

## Dispatches

None.

## Events

Per step `TENANT.DELETE.STEP_STARTED`, `.STEP_COMPLETED`, `.STEP_FAILED`; one terminal `TENANT.DELETED.SUCCESS` or `TENANT.DELETE.FAILED`.

## Known gaps

- The class comment (line 20) says the bridge lives in `Tamma.Api`. It is in `Tamma.ElsaServer/Workflows/TenantCleanupRequestedTrigger.cs`.

---

_See also: [Delete Tenant](Workflow-Delete-Tenant) · [Create Tenant](Workflow-Create-Tenant) · [Workflows](Workflows)_
