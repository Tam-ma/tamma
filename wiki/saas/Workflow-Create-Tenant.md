# Workflow: Create Tenant

| | |
|---|---|
| **Definition ID** | `create-tenant` |
| **Class** | `CreateTenantWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CreateTenantWorkflow.cs` |
| **Started by** | No in-repo caller. The class comment says it is started by `TENANT.PROVISIONING_REQUESTED`, which email verification publishes (`apps/tamma-elsa/src/Tamma.Api/Endpoints/AuthEndpoints.cs:348`), but nothing subscribes to that event to start this workflow. |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Provisions a new tenant under the schema-per-tenant model: pick a pool database, create the tenant's Postgres role and schema, migrate and seed it, store the encrypted connection string, and mark the tenant active.

## Steps

A plain sequence (line 217). Each step is meant to be idempotent so a restart can re-run it. A failing step throws; there is no failure branch.

1. **Initialize Inputs** (line 75). Requires `tenantId`; throws if missing.
2. **Mark Provisioning** (line 101).
3. **Assign Tenant Placement** (line 110). Picks a `tenant_databases` pool row by plan tier. Outputs the database id and schema name.
4. **Create Tenant Role** (line 121). Outputs the role name and a generated password.
5. **Create Tenant Schema** (line 134). Schema and grants on the chosen database.
6. **Build Tenant Connection String** (line 145). Connection string with `Search Path=t_<hex>`.
7. **Migrate Tenant Database** (line 158).
8. **Seed Tenant Defaults** (line 168).
9. **Encrypt and Persist** (line 178). Stores the encrypted connection string.
10. **Warm Tenant Pool** (line 188).
11. **Mark Tenant Active** (line 197). Emits `TENANT.CREATED.SUCCESS`.
12. **Queue Welcome Email** (line 209). Runs only after the tenant is active. Does not fail the run.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `tenantId` | GUID or string | Required |
| `attempt` | int | Optional, default 1. Passed to every step. |

## Outputs

None.

## Dispatches

None.

## Events

Step markers `TENANT.PROVISION.STEP_STARTED`, `.STEP_COMPLETED`, `.STEP_FAILED`, and `TENANT.CREATED.SUCCESS` at the end (`apps/tamma-elsa/src/Tamma.Activities/TenantLifecycle/TenantLifecycleEvents.cs:42`).

## Known gaps

- Nothing starts it (see **Started by**). Tenant schemas are created today by `ITenantProvisioningService` in the API.
- The generated role password and the plain connection string are persisted workflow variables (lines 71–72). If the workflow ran, they would be stored in the Elsa instance state.
- No compensation. A failure part-way leaves earlier steps in place; [Clean Up Failed Tenant](Workflow-Clean-Up-Failed-Tenant) is the manual repair path.

---

_See also: [Delete Tenant](Workflow-Delete-Tenant) · [Clean Up Failed Tenant](Workflow-Clean-Up-Failed-Tenant) · [Workflows](Workflows)_
