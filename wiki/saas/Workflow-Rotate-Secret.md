# Workflow: Rotate Secret

| | |
|---|---|
| **Definition ID** | `rotate-secret` |
| **Class** | `RotateSecretWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/RotateSecretWorkflow.cs` |
| **Started by** | `RotationTriggerService` (`apps/tamma-elsa/src/Tamma.Api/Services/Secrets/Rotation/RotationTriggerService.cs:96`), reached from `POST /api/v1/secrets/{secretId}/rotate` (platform owner), `POST /api/v1/orgs/{tenantId}/secrets/{id}/rotate-workflow` (tenant admin) and the auto-rotation scheduler (`SecretAutoRotationScheduler.cs:175`) |
| **Waits** | None in Elsa. The saga retries push and probe with short delays inside one activity. |

Line references without a path point into the source file above.

## Purpose

Rotates one stored secret: mint a new version, push it to the system that uses it, check that it works, make it active, and retire the old version after a grace window. If a later step fails, it rolls back. One workflow handles every secret kind; a handler plugin (`postgres`, `cranl`, `hmac`, `generic-http`) does the system-specific push, probe and rollback.

## Steps

The workflow has two nodes. Almost all logic is in `RotateSecretSagaActivity` (`apps/tamma-elsa/src/Tamma.Activities/SecretsRotation/Activities/RotateSecretSagaActivity.cs:211`).

1. **Initialize Inputs** (line 57). Requires `secretId` (non-empty GUID) and `rotationCorrelationId`; throws if either is missing.
2. **Rotate Secret Saga** (line 110). In order:
   1. Load the secret. Not found → `SECRET.ROTATION.FAILED` and stop.
   2. Find the handler for the secret. None → `SECRET.ROTATION.FAILED` and stop.
   3. Use the supplied plaintext, or generate one (`generateLength`, default 32).
   4. `SECRET.ROTATION.STARTED`, then mint a pending version → `SECRET.ROTATION.STAGED`.
   5. Push to the target (retries after 5 s, 15 s, 45 s). Failure → roll back.
   6. Probe the target with the new value (retries). Failure → roll back.
   7. Activate the new version → `SECRET.ROTATION.SWITCHED`, `SECRET.ROTATION.ACTIVATED`. Failure → roll back.
   8. Schedule retirement of the previous version after the grace window (default 900 s, `ScheduleRetireOldActivity.cs:23`) → `SECRET.ROTATION.RETIRE_SCHEDULED`.
   9. `SECRET.ROTATION.COMPLETED`.

   Rollback emits `SECRET.ROTATION.COMPENSATION.STARTED` and then `.SUCCESS` or `.FAILED`, followed by `SECRET.ROTATION.FAILED`. Each failure also raises an alert event when an alert emitter is registered.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `secretId` | GUID or string | Required |
| `rotationCorrelationId` | string | Required. Makes each step idempotent. The trigger service sets `rot_<guid>`. |
| `newPlaintext` | string | Optional. Value to rotate to. |
| `generateLength` | int | Optional. Length of a generated value; default 32. |
| `operatorUserId` | GUID or string | Optional. Empty GUID for scheduled rotations. |
| `graceWindowSeconds` | long | Optional. 0 means the 900 s default. |

## Outputs

None. The saga's result (`Activated`, `Compensated`, `Failed`), version numbers and error are kept in workflow variables (lines 52–55) only. Callers learn the result from the events.

## Dispatches

None.

## Events

`SECRET.ROTATION.STARTED`, `.STAGED`, `.PUSH.SUCCESS`, `.PUSH.FAILED`, `.PROBE.SUCCESS`, `.PROBE.FAILED`, `.SWITCHED`, `.ACTIVATED`, `.RETIRE_SCHEDULED`, `.COMPLETED`, `.FAILED`, `.COMPENSATION.STARTED`, `.COMPENSATION.SUCCESS`, `.COMPENSATION.FAILED`. Names are in `apps/tamma-elsa/src/Tamma.Activities/SecretsRotation/Contracts/IRotationAuditEmitter.cs:66`. The trigger service emits `SECRET.ROTATION.REJECTED` (without starting the workflow) when a rotation for the same secret is already running.

## Known gaps

- No workflow outputs, so nothing can read the result from the Elsa instance; only the audit events show it.
- Missing inputs throw an exception in step 1 instead of emitting `SECRET.ROTATION.FAILED`, so that failure is not in the audit trail.

---

_See also: [Security](Security) · [Workflows](Workflows)_
