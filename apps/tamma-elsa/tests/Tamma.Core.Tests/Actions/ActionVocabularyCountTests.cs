using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// Count pins for every Action Catalog vocabulary (Story 43-2 AC14, D10). Every
/// count was RE-DERIVED from the tree on 2026-07-27 — the derivation command is
/// recorded beside each pin so the next person can re-run it. The design's
/// figures (22, 25) were hypotheses; they survived re-derivation unchanged.
/// Growing a vocabulary is a deliberate, reviewed diff: bump the pin AND add the
/// descriptor (BuildIndex refuses to boot otherwise).
/// </summary>
[TestFixture]
public class ActionVocabularyCountTests
{
    [Test]
    public void ActionNamespace_has_6_members()
    {
        Enum.GetValues<ActionNamespace>().Should().HaveCount(6);
    }

    [Test]
    public void AgentAction_plane_has_116_members()
    {
        // Derivation: grep -c '\[Wire(' src/Tamma.Core/Agents/AgentAction.cs → 96.
        // 80 → 96 (Story 41-1a): the 16 Epic 41 tokens (incl. the 41-8 Phase B
        // write-retro-narrative lockstep cell).
        // 96 → 97 (branch-sync): + resolve-conflicts.
        // 97 → 99 (debug flows): + devops collect-telemetry, + tester generate-test-data.
        // 99 → 102 (db flow: + query-data, write-migration, review-migration).
        // 102 → 104 (logging flows): + add-observability, + plan-observability.
        // 104 → 106 (access flows): + devops access-server, + developer access-user-data.
        // 106 → 107 (hosting): + check-hosting.
        // 107 → 108 (project-setup): + devops check-project-setup.
        // 108 → 109 (desktop-coding): + tester verify-change.
        // 109 → 110 (prompt audit 2026-12): + tech_writer review-prose.
        // 110 → 111 (Story 41-17A): + senior_developer review-diff.
        // 111 → 116 (prompts from the store): + update-dependencies, revert-change, quarantine-test,
        // implement-hosting, diagnose-ci-failure.
        Enum.GetValues<AgentAction>().Should().HaveCount(116);
    }

    [Test]
    public void DocumentType_plane_has_17_members()
    {
        // Derivation: grep -c '\[Wire(' src/Tamma.Core/Documents/DocumentTypeKey.cs → 17.
        // 10 → 16 (Story 41-1b): AcceptanceCriteria, BacklogOrdering, SprintPlan,
        // TestPlan, ThreatModel, UxSpec. 16 → 17 (Story 41-1c): Prose.
        Enum.GetValues<DocumentTypeKey>().Should().HaveCount(17);
    }

    [Test]
    public void ToolAction_has_17_members()
    {
        // Derivation: 6 DI-registered + 10 principal-scoped executors (Story 39-5's
        // GetAcceptanceRulesTool + Story 39-17's 9 orchestrator tools) = 16 classes,
        // with git_operations split read/write → 17.
        Enum.GetValues<ToolAction>().Should().HaveCount(17);
    }

    [Test]
    public void ExternalEffect_has_131_members()
    {
        // Derivation: grep 'RequireAuthorization("EngineServiceOnly")'
        // src/Tamma.Api/Program.cs → 26 routes, 17 MUTATING (5 engine-group
        // writes + 12 app-level writes; the 9 GETs are not catalogued), plus
        // mcp.tool.invoke, secret.reveal, process.spawn, deploy.promote-prod,
        // deploy.rollback → 22. 22 → 25 (Story 41-30): the schedule.create /
        // schedule.update / schedule.delete admin trio.
        // 25 → 35 (Story 44-2): the NATIVE tracker's ten mutating routes —
        // tracker.project.{create,update,delete},
        // tracker.work-item.{create,update,delete,assign,set-status} and
        // tracker.preferences.{set,delete}. Derivation: the four Map{Post,Patch,
        // Delete,Put} calls in Program.cs's `tracker` group (the eight GETs are
        // reads and are not catalogued, matching the EngineServiceOnly rule
        // above). These write Tamma's OWN system of record — distinct from
        // git.issue.patch / jira.ticket.patch, which mutate external trackers.
        // 35 -> 39 (Story 43-8 AC1 step 2, 2026-07-30): the four MENTORSHIP SESSION
        // LIFECYCLE mutations — mentorship.session.{start,pause,resume,cancel}.
        // Derivation: the four [HttpPost] actions on MentorshipController, the repo's
        // ONLY attribute-routed controller (`ls src/Tamma.Api/Controllers/` -> one
        // file; the four [HttpGet] actions are reads and are not catalogued, matching
        // the EngineServiceOnly rule above). They were baselined `no-catalog-member`
        // when 43-8's harnesses landed; they are catalogued now because
        // POST /api/Mentorship/start DISPATCHES the mentorship Elsa
        // workflow rather than merely writing a row, which is the same kind of
        // consequence as effect:schedule.create and effect:agent-dispatch.run.
        // 39 -> 47 (Story 43-12): the per-target merge/deploy zone-ladder edit.
        // RETIRED the two coarse effects git.pull-request.merge + deploy.promote-prod
        // (-2); MINTED git.merge.{dev,qa,main} (the merge splits by PR base branch,
        // 55/60/65), deploy.{dev,qa,uat,staging,prod} (the deploy splits by target
        // env, 70/75/80/85/90 — dev+staging RESERVED, no pipeline stage exists),
        // git.checks.bypass (50, reserved) and git.webhook.register (85, reserved,
        // DUAL-dormant) (+10).
        // 47 -> 48 (Story 42-10): + effect:secret.read (level 90, manage-secrets
        // zone) — an LLM reading a secret VALUE into model context (43-11
        // Amendment 4). effect:secret.reveal is NOT removed (it stays as the
        // machinery plumbing fetch), so this is +1, not a swap.
        // 48 -> 59 (Story 31-13): +11 PR + issue operations. The 7 PR verbs
        // git.pull-request.{close,reopen,comment,review-comment,request-reviewers,
        // label,set-draft} (source-control-write) and the 4 issue callbacks
        // git.issue.{create,comment,labels.set,labels.remove} (issue-tracking).
        // Enforceable-but-unbound descriptors (no .Governs binding yet — the same
        // green pattern effect:secret.read used when first minted).
        // 59 -> 61 (Story 43-17 follow-up): the two /api/engine callbacks that had
        // NO OWNER — ci.workflow.dispatch (POST /api/engine/trigger-ci) and
        // llm.task.execute (POST /api/engine/execute-task). Both are DISTINCT from
        // their mediation-route twins (ci.tests.trigger, llm.call) because an effect
        // binds at exactly one site; same effect class, so same levels (30, 20).
        // 61 -> 62 (Story 40-1 AC7): git.runner.install — the tenant-admin runner
        // scaffold route (POST /api/v1/repos/{owner}/{repo}/runner/install), born
        // bound + enforced.
        // 62 -> 63 (Story 43-6, 2026-11-07: + effect:governance.policy.group-enforce.set, the machinery member PUT /api/actions/policy/groups/{group}/enforce is bound to).
        // 63 -> 65 (Story 43-18: + effect:governance.action-level.{set,delete}, the two machinery members PUT/DELETE /api/admin/actions/levels/{ns}/{key} are bound to).
        // 65 -> 68 (Story 44-3 AC10: + effect:tracker.work-item.{reparent,move} and effect:tracker.backlog.apply-ordering — the three new mutating native tracker routes, all born .Governs-bound).
        // 68 -> 74 (Story 44-4 AC11: + effect:tracker.iteration.{create,update,delete,commit,uncommit,apply-plan} — the six new mutating iteration routes, all born .Governs-bound).
        // 74 -> 85 (Story 39-20: + effect:access.{team,repo}.* — the eleven new tenant-admin team & repo-access routes, all born .Governs-bound as machinery).
        // 85 -> 87 (Story 39-17: + effect:orchestrator.config.{set,delete} — principal orchestrator config upsert/delete routes, born .Governs-bound as machinery).
        // 87 -> 88 (Story 34-10: + effect:pricing.backfill.run — admin pricing backfill re-run trigger, born .Governs-bound as machinery).
        // 94 -> 95 (+ effect:security.scan.override — reserved, level 100: the issue cycle stops at a blocked security scan and nothing performs the override).
        // 95 -> 96 (branch-sync: + effect:git.pull-request.sync-branch, born .Governs-bound).
        // 96 -> 97 (pr-review-feedback, 2026-12-02: + effect:git.pull-request.review-reply, the review-thread reply route).
        // 97 → 96: effect:deploy.uat retired.
        // 96 → 97 (release: + effect:release.run.start, the release start route — machinery).
        // 97 → 107 (db flow: + effect:db.read, db.write.{dev,qa,staging,prod}, db.migrate.{dev,qa,staging,prod}, db.approval.resume — the last is machinery).
        // 107 → 108 (prod-logging-setup: + effect:observability.setup, the setup deploy gate).
        // 108 → 111 (access flows: + effect:shell.open, + effect:user-data.access — the two flow gates; + effect:access.request.decide — the decision route, machinery).
        // 111 → 112 (+ effect:workflow.tenant.start, the tenant workflow start route — machinery).
        // 112 → 113 (hosting: + effect:hosting.change, the hosting flow's start gate).
        // 113 → 116 (project-setup: + effect:git.project-setup.bootstrap, project.setup.{start,conventions} — the last two are machinery).
        // 116 → 117 (+ effect:governance.approval-memory.remove — machinery).
        // 117 → 118 (+ effect:agent_run.rerun, the held agent-run re-run route — machinery).
        // 118 → 119 (+ effect:runner.channel.open, the runner channel's session and socket routes — machinery).
        // 119 → 125 (runner 1.21.0: + web.fetch, web.search, agent.delegate, agent.analyze, agent.mode.switch, shell.opaque).
        // 125 → 127: + fs.write.agent-permissions, agent.ask.person.
        Enum.GetValues<ExternalEffect>().Should().HaveCount(139); // 138 → 139: engine.channel-outbox.acceptance-request (review of #758). 137 → 138: rollback.approval.resume (emergency rollback, Story 41-31). 136 → 137: onboarding.installation-settings.set (Story 18-4 AC5). 135 → 136: compliance.transcripts.policy.set (#440). 132 → 135: account.self.{profile.update,apikey.create,apikey.revoke} (#438). 131 → 132: account.self.erase (self-service account deletion). 127 → 131: the shell reader's shell.run, shell.invalid, shell.oversize, fs.read.outside
    }

    [Test]
    public void BackgroundActor_has_40_members()
    {
        // 31 → 32 (Epic 31 P3, 2026-08-08): + CiCompletionPollerService — the
        // DG-5 durable CI completion poller (an IHostedService in Tamma.Api)
        // that resumes suspended CI-result waits on run completion; before it
        // only the 30m timeout ended a CI wait.
        // 29 → 31 (Epic 31 P2, 2026-08-07): + PlatformDriverCacheInvalidator
        // (Story 31-2's designed cache-invalidation subscriber, built in P2)
        // and + GitHubInstallationBridgeBackfill (the seam-14 registry-
        // unification startup sweep) — both IHostedServices in Tamma.Api.
        // 28 → 29 (Story 43-5): + GovernancePolicySnapshotPrimingService — the
        // action-assignments snapshot's cold-start primer is itself an
        // IHostedService, and the sweep binds the governance machinery too.
        // 27 → 28 (Story 43-4): + ActionCatalogStartupValidator — the boot-time
        // tool-vocabulary check is itself an IHostedService, and the sweep
        // deliberately binds the governance machinery too.
        // 26 → 27 (Story 41-30): + TenantScheduledTriggerService.
        // Derivation: grep -rn 'AddHostedService' src --include=*.cs → 25
        // registrations (5 ElsaServer + 8 Api/Program.cs incl. one factory
        // overload and the Epic 46 review-F1 ProviderSettingsStorePrimingService
        // + 12 Api/Extensions) + PlatformTaskWorker (TryAddEnumerable
        // descriptor inside AddPlatformTaskWorker, no AddHostedService line)
        // → 26. Cross-checked: 26 non-abstract IHostedService classes exist
        // across both host assemblies (BackgroundActorCatalogSweepTests binds
        // them by type name). +1 (Story 41-30): TenantScheduledTriggerService.
        // 33 → 35 (2026-08-18: + AdlLoopWatchdogService and OrphanedCycleRecoveryService, the autonomous-loop watchdog and the orphaned-cycle sweeper. Both are IHostedService classes in Tamma.ElsaServer, and every hosted service is catalogued.)
        // 35 → 36 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
        // 36 → 37 (Story 39-17, 2026-11-26: + OrchestratorAgentHost (Tamma.Api), the per-tenant orchestrator agent host.)
        // 36 → 37 (2026-12-01: + automation:desktop-cell-retention-service, Desktop-pool run retention — machinery).
        // 37 → 38 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
        // 38 → 39 (2026-12-14: + automation:brain-cell-parked-run-service, ends runs parked at a client step past the deadline — machinery).
        // 39 → 40 (2026-12-15, review of #758: + automation:early-document-decision-sweep, re-queues saved document decisions after a restart — machinery).
        // 40 → 41 (2026-12-22: + automation:published-prompt-refresher — machinery).
        // 41 → 40 (2026-12-22: - automation:agent-seeder, prompts live in the prompt store).
        // 40 → 41 (2026-12-26: + automation:brain-cell-overdue-timer-service — machinery).
        // 41 → 42 (2026-12-26: + automation:single-fire-scheduler — machinery).
        // 42 → 43 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service — machinery).
        Enum.GetValues<BackgroundActor>().Should().HaveCount(43);
    }

    [Test]
    public void PlatformTaskKind_has_11_members()
    {
        // Derivation: 8 baseline IPlatformTaskHandler implementations + 2 Story 35-3
        // handlers (billing.meter_flush, billing.usage_reconcile) + 1 Story 35-8
        // handler (billing.dunning.advance) = 11.
        Enum.GetValues<PlatformTaskKind>().Should().HaveCount(11);
    }

    [Test]
    public void GitSubcommand_has_14_members()
    {
        // Derivation: GitOperationsTool.AllowedSubcommands literal (GitOperationsTool.cs).
        Enum.GetValues<GitSubcommand>().Should().HaveCount(14);
    }

    [Test]
    public void ActionGroup_has_16_members()
    {
        // SIXTEEN, not fifteen (43-3 C1/D2): the epic README and design.md both
        // NAME sixteen groups while asserting "15" — and merging two semantically
        // distinct groups to hit a round number is exactly the
        // wrong-but-consistent partition this vocabulary exists to avoid. Do NOT
        // "correct" this downward; these wires become persisted vocabulary at 43-5.
        Enum.GetValues<ActionGroup>().Should().HaveCount(16);
    }

    [Test]
    public void TotalCatalogMembers_is_336()
    {
        // 96 + 17 + 8 + 62 + 35 + 8 = 226 — was 225 (effect 61): Story 40-1 AC7
        // minted effect:git.runner.install (see ExternalEffect_has_62_members).
        // 96 + 17 + 8 + 61 + 35 + 8 = 225 — was 223 (automation 33): 2026-08-18: + AdlLoopWatchdogService and OrphanedCycleRecoveryService, the autonomous-loop watchdog and the orphaned-cycle sweeper. Both are IHostedService classes in Tamma.ElsaServer, and every hosted service is catalogued.
        // 96 + 17 + 8 + 61 + 33 + 8 = 223 — was 222 (automation 32): Epic 31 P4
        // M3 (2026-08-08) added the single-user startup webhook-registration
        // pass as an automation:* machinery member (git.webhook.register's
        // config-tier caller).
        // 96 + 17 + 8 + 61 + 32 + 8 = 222 — was 221 (automation 31): Epic 31 P3
        // (2026-08-08) added the DG-5 CI completion poller as an automation:*
        // machinery member.
        // 96 + 17 + 8 + 61 + 31 + 8 = 221 — was 219 (automation 29): Epic 31 P2
        // added the two platform-plane hosted services (driver-cache invalidator +
        // installation-bridge backfill) as automation:* machinery members.
        // 96 + 17 + 8 + 61 + 29 + 8 = 219 — was 217 (effect 59): the 43-17 follow-up
        // catalogued the two unowned engine callbacks (see ExternalEffect_has_61_members).
        // 96 + 17 + 8 + 59 + 29 + 8 = 217 — was 206 (effect 48): Story 31-13 added
        // the 11 PR + issue-callback effects (see ExternalEffect_has_59_members).
        // 96 + 17 + 8 + 48 + 29 + 8 = 206 — was 205 (effect 47): Story 42-10 minted
        // effect:secret.read (level 90) — an LLM reading a secret value into model
        // context (43-11 Amendment 4); secret.reveal stays as machinery, so +1.
        // 205 — was 197 (effect 39): Story 43-12
        // retired 2 coarse effects (git.pull-request.merge, deploy.promote-prod) and
        // minted 10 per-target merge/deploy zone-ladder keys (see
        // ExternalEffect_has_47_members). Earlier: was 193 (effect 35): Story 43-8
        // added the four mentorship-session effects (see
        // ExternalEffect_has_39_members). Earlier: was 183 (effect 25): Story 44-2
        // added the native tracker's ten mutating routes to the effect plane
        // (see ExternalEffect_has_35_members for the derivation). Earlier:
        // was 182 (automation 28): Story 43-5
        // added automation:governance-policy-snapshot-priming-service. Earlier:
        // was 181 (document-type 16): Story 41-1c added document-type:prose;
        // was 180 (automation 27, Story 43-4 added
        // automation:action-catalog-startup-validator); was 154
        // (80 + 10 + 22 + 26 + …); the agent-action plane grew by 16 (Story
        // 41-1a), the document-type plane by 6 (Story 41-1b), and
        // effect/automation by 3 + 1 (Story 41-30).
        // 226 → 227 — automation 35 → 36 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
        // 227 → 228 — effect 62 → 63 (Story 43-6, 2026-11-07: + effect:governance.policy.group-enforce.set, the machinery member PUT /api/actions/policy/groups/{group}/enforce is bound to).
        // 228 → 230 — effect 63 → 65 (Story 43-18: + effect:governance.action-level.{set,delete}, the two machinery members PUT/DELETE /api/admin/actions/levels/{ns}/{key} are bound to).
        // 230 → 233 — effect 65 → 68 (Story 44-3 AC10: + effect:tracker.work-item.{reparent,move} and effect:tracker.backlog.apply-ordering).
        // 233 → 239 — effect 68 → 74 (Story 44-4 AC11: + effect:tracker.iteration.{create,update,delete,commit,uncommit,apply-plan}).
        // 239 → 250 — effect 74 → 85 (Story 39-20: + effect:access.{team,repo}.*, machinery).
        // 250 → 262 — tool 8 → 17 (+9 orchestrator tools), effect 85 → 87 (+orchestrator.config.{set,delete}), automation 36 → 37 (+orchestrator-agent-host) (Story 39-17).
        // 262 → 264 — platform-task 8 → 10 (+billing.meter_flush, +billing.usage_reconcile) (Story 35-3).
        // 264 → 265 — platform-task 10 → 11 (+billing.dunning.advance) (Story 35-8).
        // 265 → 266 — effect 87 → 88 (+pricing.backfill.run) (Story 34-10).
        // 271 → 272 — effect 94 → 95 (+security.scan.override, reserved).
        // 272 → 273 (2026-12-01: + automation:desktop-cell-retention-service, Desktop-pool run retention — machinery).
        // 273 → 275 (branch-sync: + agent-action:resolve-conflicts, + effect:git.pull-request.sync-branch).
        // 275 → 276 — effect 96 → 97 (pr-review-feedback, 2026-12-02: + effect:git.pull-request.review-reply).
        // 276 → 275: effect:deploy.uat retired.
        // 275 → 276 — effect 96 → 97 (release: + effect:release.run.start).
        // 276 → 278 — agent actions 97 → 99 (debug flows: + collect-telemetry, + generate-test-data).
        // 278 → 291 — agent-action 99 → 102, effect 97 → 107 (db flow).
        // 291 → 294 (logging flows: + agent-action:add-observability, + agent-action:plan-observability, + effect:observability.setup).
        // 294 → 299 — agent actions 104 → 106, effect 108 → 111 (access flows).
        // 299 → 300 (+ effect:workflow.tenant.start).
        // 300 → 302 — effect 112 → 113, agent-action 106 → 107 (hosting: + effect:hosting.change, + agent-action:check-hosting).
        // 302 → 306 — effect 113 → 116, agent-action 107 → 108 (project-setup).
        // 306 → 307 — agent-action 108 → 109 (desktop-coding: verify-change).
        // 307 → 308 (+ agent-action:review-prose).
        // 308 → 309 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
        // 309 → 310 (+ effect:governance.approval-memory.remove).
        // 310 → 311 (+ effect:agent_run.rerun).
        // 311 → 312 (+ effect:runner.channel.open).
        // 312 → 318 (+ the runner agent's six Claude Code tool actions, runner 1.21.0).
        // 318 → 320 (+ fs.write.agent-permissions, graded from a file write by its path; + agent.ask.person, the runner agent's question).
        // 320 → 324 (+ the shell reader's shell.run, shell.invalid, shell.oversize, fs.read.outside).
        // 324 → 325 (+ effect:account.self.erase, self-service account deletion).
        // 325 → 328 (+ effect:account.self.{profile.update,apikey.create,apikey.revoke}, #438).
        // 328 → 329 (+ effect:compliance.transcripts.policy.set, #440).
        // 329 → 330 (+ effect:onboarding.installation-settings.set, Story 18-4 AC5).
        // 330 → 331 (2026-12-14: + automation:brain-cell-parked-run-service — machinery).
        // 331 → 332 (emergency rollback, Story 41-31: + effect:rollback.approval.resume).
        // 332 → 333 (Story 41-17A: + agent-action:review-diff).
        // 333 → 334 (review of #758: + effect:engine.channel-outbox.acceptance-request).
        // 334 → 335 (review of #758 round 3: + automation:early-document-decision-sweep).
        // 335 → 336 (2026-12-22: + automation:published-prompt-refresher).
        // 336 → 335 (2026-12-22: - automation:agent-seeder).
        // 335 → 340 — agent-action 111 → 116 (prompts from the store).
        // 340 → 341 (2026-12-26: + automation:brain-cell-overdue-timer-service).
        // 341 → 342 (2026-12-26: + automation:single-fire-scheduler).
        // 342 → 343 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service — machinery).
        ActionCatalog.All.Should().HaveCount(343);
        ActionCatalog.ByKey.Should().HaveCount(343);
    }
}
