# Epic 47 operator cutover

**Release decision: hold at S1 until Desktop D1 supplies a verified import receipt.** Run the steps first in an isolated staging copy of the legacy deployment, with disposable tenants, test credentials and external effects directed to a sandbox. Use the same release revisions and checks for the final maintenance window. Store the signed archive and backups in restricted storage. Put only their IDs, digests and redacted reports in the change record.

## S1 — Freeze and verify the export

1. Record the deployed API, worker, Elsa and workflow revisions, image digests, database migration IDs, tenant and owner IDs, pending wait IDs and projection watermarks. Keep the original images, configuration and access to the corresponding key versions. Inventory live waits using the S4 reconciliation procedure. Clear any wait that depends on the runtime paths retiring in S2 before activating that phase. Test the worker-runner package through its Docker image and GitHub Actions dispatch.
2. Pause new dispatch, scheduled work and inbound deliveries. Allow existing work to settle, then stop writers including projectors and workers. Take a consistent backup set covering control plane, tenant databases and Elsa persistence. Record the last accepted delivery and database watermarks. Restore the set into a separate environment and check counts, event order, documents and open workflow IDs.
3. Use the exporter source at SaaS revision `08b115a5` (Story 47-2, before CLI retirement). From that legacy release run the two commands below against the offline copy. Distribute the trusted public key independently of the archive. Compare every dataset count, source ID, lineage and watermark to the source. Keep the verified manifest digest and signer key ID. [Archive fields and trust contract](../story-47-2/local-export-v1-contract.md)

   ```sh
   tamma export-local --signing-key-file /secure/ed25519-seed-base64 --output ./tamma-local-export-v1.tar.gz
   tamma export-local --verify ./tamma-local-export-v1.tar.gz --trusted-key-file /secure/ed25519-public-base64
   ```

4. The Desktop owner pins the importer build and configures its trusted key. Import the verified archive into an empty Desktop store, repeat the same import, and save both receipts. Require identical counts and source IDs, event order and document lineage, paused imported workflows, zero duplicate effects and explicit credential reauthorization. Test a damaged copy against a disposable store and confirm no writes. Repeat final capture if the source has advanced. The Desktop and data owners sign the matching manifest digest before S2. [Desktop importer contract](https://github.com/Tam-ma/tamma-desktop/blob/main/docs/stories/epic-D1/story-D1-3/D1-3-legacy-tamma-single-user-state-importer.md)

## S2 — Activate tenant identity on a canary

Provision organizations, memberships, tenant database routing and verified issuer/audience for the canary. Set the following from the deployment secret store before starting the Production API. Preserve any secondary KEK required to decrypt existing rows.

| Setting | Required value |
|---|---|
| TAMMA_PRESERVE_DB | Set to 1 before starting against any retained or restored state; otherwise startup drops managed tables |
| ConnectionStrings__ControlPlane | Valid Npgsql connection string to the migrated control-plane database |
| ConnectionStrings__TammaAppDb | System store with tenant migrations applied |
| Jwt__Secret | Signing secret of at least 32 UTF-8 bytes, shared with the authorized issuer |
| Cranl__EncryptionKey | Base64-encoded 32-byte tenant connection encryption key |
| TAMMA_SECRET_STORE_KEK_PRIMARY | Numeric key version, a colon and a base64-encoded 32-byte cabinet key |

Apply the cabinet and reveal migrations using their independent history tables before credential probes. Remove the former mode selectors. In staging, omit and corrupt each mandatory startup value in turn. Require process exit before listening. Restore the actual values, probe `GET /health/ready`, authenticate a member of each of two organizations and check own-tenant reads. Try a foreign tenant header and stale membership against tenant routes. Require denial and inspect both stores for unintended writes. The identity and data owners sign the probes and backup reference.

## S3 — Verify provider and billing enforcement

Connect a sandbox provider for organization A through its cabinet. Compare A and B's settings, credential metadata, work items and usage using their own sessions. Exercise a missing entitlement, missing tenant credential and exhausted quota. Inspect the denial events and confirm the provider received no dispatch. Make one allowed call and verify tenant, meter, charge attribution and invoice ownership, including a duplicate delivery. Keep the two redacted traces and usage totals. Billing and provider owners sign before widening traffic.

## S4 — Drain, hand off and retire

1. Pause new legacy dispatch. On the reconciliation-capable deployment, use an authorized admin session to read `GET /api/admin/diagnostics/agent-run-wait-reconciliation`. Save the timestamped report with its Elsa inventory. Match wait ID, workflow instance, bookmark name, installation, workflow file and tenant. Investigate missing, duplicate and unmatched bookmarks. Close terminal rows through supported lifecycle operations. Resolve live legacy work under its pinned workflow through normal completion, cancellation or approved replay. Preserve historic tags and bookmark names.
2. Repeat the report after the last legacy delivery. Require `readyForCutover=true`, `pendingLegacyWaitCount=0` and `unresolvedCount=0`. Supported tenant waits may survive. Exercise a matched completion through the installation-bound webhook or reconciler and verify one transition even on redelivery. Compare tenant and control-plane projector cursors with the frozen heads. Account for each queued delivery and verify historic audit IDs, tags and tenant visibility before proceeding.
3. Pin the SaaS worker-runner distribution and tenant-backed platform installation. Verify readiness, dashboard roles, a sandbox runner dispatch and delivery, and each surviving workflow's next transition. Send local CLI consumers to [TammaDesktop](https://github.com/Tam-ma/tamma-desktop). Record the final CLI consumer clearance, dashboard and worker versions, shard/discovery evidence, coverage report and forbidden-symbol gate result.
4. The workflow owner signs the drain and replay evidence, the CLI owner signs distribution handoff, and the release operator records the UTC decision and maintenance-window owner. Retain the recovery set until the rollback window closes.

## Recovery boundary

Before new writes, stop the canary and return routing to the pinned compatible deployment after verifying watermarks. After schema, credential or workflow changes that the old revision cannot read, stop ingress and writers, preserve a snapshot of post-cutover activity and restore **the entire coordinated backup set** with its matching keys, images and workflow definitions into isolation. Verify ownership, cursor positions, waits and readiness there. Reconcile and deduplicate deliveries after the saved watermark before switching traffic. Record the last recoverable point, recovery duration, post-snapshot work disposition and operator approval. Never run the old and restored writers on the same live stores.

## Rehearsal record

| Evidence | State |
|---|---|
| Baseline inventory | 74 paths at b37f1031; see [dispositions](baseline-disposition.md) |
| Local verification | The solution built, the repository scan and its five regression tests passed, all 18 .NET CI slices passed, and both dashboards passed typechecking and 818 tests. Local merged coverage including the production-host tests with the project-pinned collector was 74.9% lines and 60.5% branches. |
| Export and SaaS regression fixtures | LocalExportPostgresTests exercises a legacy two-plane dataset; SaasStartupTests, SaasHostTests, AuditProjectorTests and AgentRunResumerTests cover the SaaS probes independently |
| D1 receipt | Pending. Desktop main at [316035e8](https://github.com/Tam-ma/tamma-desktop/tree/316035e82a2f658c31c116114aad010d31b8e86e) specifies D1-3 as drafted and has no import-local implementation |
| Isolated restore rehearsal | On 2026-11-28 the GiteaE2E fixture quiesced both processes at a persisted QA approval, dumped and restored the tenant database and the shared control-plane/Elsa database into fresh copies, then rebooted the real API and Elsa server. With the original databases closed, the foreign-scope request returned 403, the tenant owner resumed the restored wait, and a second resume returned 404. All seven GiteaE2E tests passed. |
| Deployment staging, reconciled watermarks and change approval | Pending. Record environment ID, backup IDs, release digests, signed D1 receipt, drain report, restored watermarks, UTC times and named signatories in the deployment change record |
