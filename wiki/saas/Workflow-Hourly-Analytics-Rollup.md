# Workflow: Hourly Analytics Rollup

| | |
|---|---|
| **Definition ID** | `hourly-analytics-rollup` |
| **Class** | `HourlyAnalyticsRollupWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/HourlyAnalyticsRollupWorkflow.cs` |
| **Started by** | `HourlyAnalyticsRollupScheduler` (`apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/HourlyAnalyticsRollupScheduler.cs:310`), a hosted service registered in `Tamma.ElsaServer/Program.cs:226`. It fires at minute 5 of every hour (UTC), polls every 30 s, and takes a Postgres advisory lock so only one pod fires. Config section `HourlyAnalyticsRollup` (`Enabled`, default `true`). |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Rolls the previous hour's events into analytics tables: one platform-wide row from `platform_events`, then per-tenant rows from each tenant's `domain_events`. A failure for one tenant does not stop the run.

## Steps

A plain sequence (line 169):

1. **Init Target Hour** (line 78). Uses the `hour` input when given (for backfill), else the hour that just ended. Truncated to the top of the hour.
2. **Compute Platform Rollup** (line 114). Writes the platform row (`TenantId = null`) of `platform_analytics_hourly`.
3. **Fan Out Tenant Rollups** (line 122). Runs the per-tenant rollup for each active tenant. Counts successes and failures.
4. **Fan Out Tenant Dimensional Rollups** (line 140). Writes each tenant's `analytics_usage_hourly` rows (per provider, agent, workflow, repo, cost basis). At the last hour of a UTC day it also compacts the day, then purges old hourly rows. Failures per tenant are tolerated.
5. **Emit Hour Completed** (line 150). One event with the step 3 counts.
6. **Purge Stale Analytics** (line 163). Deletes rows older than the 13-month retention window. Never throws.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `hour` | DateTime, DateTimeOffset or string | Optional. Hour to roll up. |

## Outputs

None.

## Dispatches

None.

## Events

From `apps/tamma-elsa/src/Tamma.Activities/Analytics/AnalyticsRollupEvents.cs:23`: `ANALYTICS.ROLLUP.PLATFORM_COMPLETED`, `ANALYTICS.ROLLUP.TENANT_COMPLETED`, `.TENANT_SKIPPED`, `.TENANT_FAILED`, `.TENANT_DIMENSIONAL_COMPLETED`, `.TENANT_DIMENSIONAL_FAILED`, `ANALYTICS.COMPACT.DAILY`, `ANALYTICS.ROLLUP.HOUR_COMPLETED`, `ANALYTICS.PURGE.HOURLY`, `ANALYTICS.PURGE.FAILED`.

## Known gaps

- `ANALYTICS.ROLLUP.HOUR_COMPLETED` carries only the step 3 counts. The dimensional counts (`DimTenantsSuccess`, `DimTenantsFailed`, lines 74–75) are stored but not reported.
- The class comment (line 42) says the workflow is inert until a scheduler exists. That is out of date: the scheduler is registered and enabled by default.

---

_See also: [Workflows](Workflows)_
