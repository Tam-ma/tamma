using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// Exact wire pins for the vocabularies Story 43-2 authors (AC4–AC8). Renaming a
/// wire is a deliberate, reviewed diff — several of these strings become
/// persisted vocabulary (platform-task wires already ARE persisted task types;
/// group wires persist at 43-5).
/// </summary>
[TestFixture]
public class ActionWirePinTests
{
    [Test]
    public void ActionNamespace_wires_are_pinned()
    {
        Enum.GetValues<ActionNamespace>().Select(n => n.ToWire()).Should().Equal(
            "agent-action", "document-type", "tool", "effect", "automation", "platform-task");
    }

    [Test]
    public void ActionRisk_wires_are_pinned()
    {
        Enum.GetValues<ActionRisk>().Select(r => r.ToWire()).Should().Equal(
            "read-only", "mutating", "command", "destructive");
    }

    [Test]
    public void ToolAction_wires_are_pinned()
    {
        Enum.GetValues<ToolAction>().Select(t => t.ToWire()).Should().Equal(
            "file_read", "file_write", "search_code", "shell_execute", "run_tests",
            "get_acceptance_rules", "git_operations.read", "git_operations.write",
            // Story 39-17: Orchestrator Agent closed, principal-scoped tools.
            "git_read", "event_store_query", "log_search", "workflow_control",
            "document_get", "document_lineage", "kb_search", "rag_query", "issue_read");
    }

    [Test]
    public void ExternalEffect_wires_are_pinned()
    {
        Enum.GetValues<ExternalEffect>().Select(e => e.ToWire()).Should().Equal(
            "engine.events.append", "engine.platform-events.append", "engine.document.persist",
            "engine.document.set-status", "engine.channel-outbox.enqueue",
            "llm.call", "git.branch.create", "git.branch.delete", "git.pull-request.create",
            // 43-12 — the coarse git.pull-request.merge is RETIRED; merge splits by PR
            // base branch into the zone-ladder trio (dev 55 / qa 60 / main 65).
            "git.merge.dev", "git.merge.qa", "git.merge.main",
            "git.release.create",
            // 43-12 — RESERVED source-control-write keys (no performer in the tree):
            // git.checks.bypass (50) and git.webhook.register (85, DUAL-dormant).
            "git.checks.bypass",
            // RESERVED — override a security scan block (100, no performer in the tree).
            "security.scan.override",
            "git.webhook.register",
            // 31-13 — the 7 PR operation verbs (source-control-write), declared
            // between git.webhook.register and git.issue.patch; enum-order-sensitive.
            "git.pull-request.close", "git.pull-request.reopen", "git.pull-request.comment",
            "git.pull-request.review-comment", "git.pull-request.request-reviewers",
            "git.pull-request.label", "git.pull-request.set-draft", "git.pull-request.sync-branch",
            // pr-review-feedback — reply in a review thread, declared right after set-draft.
            "git.pull-request.review-reply",
            // 40-1 AC7 — the runner scaffold install, declared right after set-draft.
            "git.runner.install",
            // project-setup: the bootstrap pull request (config + runner set).
            "git.project-setup.bootstrap",
            "git.issue.patch", "jira.ticket.patch",
            // 31-13 — the 4 formerly-ungoverned issue callbacks (issue-tracking),
            // declared immediately after jira.ticket.patch.
            "git.issue.create", "git.issue.comment", "git.issue.labels.set", "git.issue.labels.remove",
            "ci.tests.trigger", "agent-dispatch.run", "notify.slack.queue", "notify.email.send",
            // 42-10 — secret.read (level 90) is declared adjacent to secret.reveal;
            // this list is enum-order-sensitive, so it sits between reveal and spawn.
            "mcp.tool.invoke", "secret.reveal", "secret.read", "process.spawn",
            // access flows: the server-shell and user-data gates.
            "shell.open", "user-data.access",
            // 43-12 — the coarse deploy.promote-prod is RETIRED; deploy splits by
            // target env (dev 70 / qa 75 / staging 85 / prod 90). qa is RESERVED
            // (no pipeline stage exists — dev->staging->prod only).
            "deploy.dev", "deploy.qa", "deploy.staging", "deploy.prod",
            "deploy.rollback",
            // db flow — database work gated per environment, like deploy.*.
            "db.read",
            "db.write.dev", "db.write.qa", "db.write.staging", "db.write.prod",
            "db.migrate.dev", "db.migrate.qa", "db.migrate.staging", "db.migrate.prod",
            // prod-logging-setup: the setup deploy gate.
            "observability.setup",
            // hosting — the hosting flow's start gate, declared after observability.setup.
            "hosting.change",
            // 41-30 — the scheduled-trigger admin surface (tree-truth reconcile).
            "schedule.create", "schedule.update", "schedule.delete",
            // 44-2 — the NATIVE tracker's ten mutating routes. `tracker.` prefixed
            // so they never read as the EXTERNAL-tracker pair above
            // (git.issue.patch / jira.ticket.patch), which mutate somebody else's
            // system of record.
            "tracker.project.create", "tracker.project.update", "tracker.project.delete",
            "tracker.work-item.create", "tracker.work-item.update", "tracker.work-item.delete",
            "tracker.work-item.assign", "tracker.work-item.set-status",
            "tracker.preferences.set", "tracker.preferences.delete",
            // 43-8 (AC1 step 2) — MentorshipController's four [HttpPost] actions, the
            // repo's only attribute-routed controller and the only users of the
            // [Governs] attribute shape. `mentorship.session.` prefixed so they read
            // as one lifecycle family.
            "mentorship.session.start", "mentorship.session.pause",
            "mentorship.session.resume", "mentorship.session.cancel",
            // Story 43-17 follow-up — appended at the END of the enum so the
            // existing order is untouched.
            "ci.workflow.dispatch", "llm.task.execute",
            // Story 43-6, 2026-11-07: the group-enforce policy write (machinery).
            "governance.policy.group-enforce.set",
            // Story 43-18: platform-scope shipped-level override writes (machinery).
            "governance.action-level.set", "governance.action-level.delete",
            // Story 44-3 AC10: hierarchy, ranking, and BacklogOrdering apply seam.
            "tracker.work-item.reparent", "tracker.work-item.move",
            "tracker.backlog.apply-ordering",
            // Story 44-4 AC11: iterations, commitment, and SprintPlan apply seam.
            "tracker.iteration.create", "tracker.iteration.update", "tracker.iteration.delete",
            "tracker.iteration.commit", "tracker.iteration.uncommit", "tracker.iteration.apply-plan",
            // Story 39-20: tenant-admin team & repo-access writes (machinery).
            "access.team.create", "access.team.update", "access.team.delete",
            "access.team.member.add", "access.team.member.role.update", "access.team.member.remove",
            "access.repo.register", "access.repo.visibility.update",
            "access.repo.grant.upsert", "access.repo.grant.revoke-by-id", "access.repo.grant.revoke-by-grantee",
            // Story 39-17: principal orchestrator agent config writes (machinery).
            "orchestrator.config.set", "orchestrator.config.delete",
            // Story 34-10: admin pricing backfill re-run trigger (machinery).
            "pricing.backfill.run",
            // release: start the release workflow on command (machinery).
            "release.run.start",
            // access flows: answer an access request (machinery).
            "access.request.decide",
            // db flow: resume a database step's human approval (machinery).
            "db.approval.resume",
            // emergency rollback (Story 41-31): answer a rollback approval (machinery).
            "rollback.approval.resume",
            // agent-run re-run: a person re-runs a run held after model_unavailable (machinery).
            "agent_run.rerun",
            // project-setup: start setup, answer its conventions wait (machinery).
            "project.setup.start",
            "project.setup.conventions",
            // runner channel: the runner opens its live channel (machinery).
            "runner.channel.open",
            // account erasure: a person deletes their own account (machinery).
            "account.self.erase",
            // account self-service (#438): own profile and personal API keys (machinery).
            "account.self.profile.update",
            "account.self.apikey.create",
            "account.self.apikey.revoke",
            // transcript storage setting (#440, machinery).
            "compliance.transcripts.policy.set",
            "billing.webhook.receive",
            "billing.webhook.replay",
            "billing.subscription.checkout",
            "billing.subscription.change",
            "billing.subscription.cancel",
            "billing.subscription.seats",
            "workflow.tenant.start",
            "governance.approval-memory.remove",
            "onboarding.installation-settings.set",
            // the runner agent's other Claude Code tools (runner 1.21.0).
            "web.fetch",
            "web.search",
            "agent.delegate",
            "agent.analyze",
            "agent.mode.switch",
            "shell.opaque",
            "agent.ask.person",
            "fs.write.agent-permissions",
            // the shell reader's gradings of a shell command (Desktop's tamma-shell-reader).
            "shell.run",
            "shell.invalid",
            "shell.oversize",
            "fs.read.outside",
            // review of #758 — the acceptance-request write, its own route.
            "engine.channel-outbox.acceptance-request");
    }

    [Test]
    public void BackgroundActor_wires_are_pinned()
    {
        Enum.GetValues<BackgroundActor>().Select(b => b.ToWire()).Should().Equal(
            "hourly-analytics-rollup-scheduler", "tenant-cleanup-requested-trigger",
            "tenant-delete-requested-trigger", "workflow-seeder",
            // 41-30 — the tenant-aware scheduler seam (tree-truth reconcile).
            "tenant-scheduled-trigger-service",
            // 2026-08-18 — the autonomous-loop watchdog and the orphaned-cycle
            // sweeper, declared with the other Tamma.ElsaServer hosted services.
            // Order is pinned but not persisted: the wire converter serializes by
            // the [Wire] string, so a mid-enum insert does not renumber stored data.
            "adl-loop-watchdog-service", "orphaned-cycle-recovery-service",
            "pool-warmup-service", "workflow-sync-service", "channel-outbox-sweeper",
            "secret-auto-rotation-scheduler", "retire-sweep", "engine-registry-heartbeat-service",
            "tenant-status-invalidation-listener", "provider-settings-store-priming-service",
            "entitlement-cache-invalidation-listener",
            "convention-store-seeder", "provider-session-cleanup-service", "task-queue-processor",
            "outbox-slack-sender", "outbox-smtp-sender", "audit-chain-checkpoint-scheduler",
            "reveal-token-sweeper", "notification-dispatcher", "built-in-alert-rule-seeder",
            "alert-rule-evaluator", "audit-projector",
            // 43-4 — the boot-time tool-vocabulary check (itself an IHostedService,
            // so the hosted-service sweep demands it be catalogued).
            "action-catalog-startup-validator",
            // 43-5 — the policy-snapshot cold-start primer (the same rule:
            // every IHostedService class is catalogued, governance included).
            "governance-policy-snapshot-priming-service",
            "platform-task-worker",
            // Epic 31 P2 — the platform-plane subscriber + the seam-14 backfill
            // (same rule: every IHostedService class is catalogued).
            "platform-driver-cache-invalidator",
            "github-installation-bridge-backfill",
            // Epic 31 P3 (2026-08-08, DG-5) — the CI completion poller: the
            // durable resumer for suspended CI-result waits.
            "ci-completion-poller",
            // Story 40-3b (2026-11-07) — the agent-run wait reconciler.
            "agent-run-wait-reconciler",
            // Story 39-17 — per-tenant orchestrator agent host.
            "orchestrator-agent-host",
            // 2026-12-01 — Desktop-pool run retention (privacy: 48h).
            "desktop-cell-retention-service",
            // 2026-12-04 — closes the live connections of deactivated accounts.
            "live-connection-guard",
            // 2026-12-14 — ends brain-cell runs parked at a client step past the deadline.
            "brain-cell-parked-run-service",
            // 2026-12-15 (review of #758) — re-queues saved document decisions after a restart.
            "early-document-decision-sweep",
            // 2026-12-22 — reads the signed prompt store.
            "published-prompt-refresher",
            // 2026-12-26 — reconciles pending receipts and overdue deadlines.
            "brain-cell-overdue-timer-service",
            // 2026-12-26 — runs scheduled tasks and drains them during host shutdown.
            "single-fire-scheduler",
            // Register scheduled seat-erasure maintenance.
            "brain-cell-seat-erasure-maintenance-service");
    }

    [Test]
    public void PlatformTaskKind_wires_are_pinned()
    {
        // These are the EXISTING persisted task-type strings; byte-parity with the
        // real Tamma.Api constants is asserted by PlatformTaskCatalogSweepTests
        // (Tamma.Activities.Tests), which can reference that assembly.
        Enum.GetValues<PlatformTaskKind>().Select(p => p.ToWire()).Should().Equal(
            "RETIRE_SECRET_VERSION", "plan.activate_scheduled", "tenant.move",
            "provisioning.tenant", "provisioning.tenant.v2", "provisioning.tenant.deprovision",
            "billing.webhook.followup", "billing.customer.create",
            "billing.meter_flush", "billing.usage_reconcile", "billing.dunning.advance");
    }

    [Test]
    public void GitSubcommand_wires_are_pinned()
    {
        Enum.GetValues<GitSubcommand>().Select(g => g.ToWire()).Should().Equal(
            "status", "diff", "log", "add", "commit", "push", "branch", "checkout",
            "stash", "show", "fetch", "pull", "rev-parse", "ls-files");
    }

    [Test]
    public void ActionGroup_wires_are_pinned()
    {
        Enum.GetValues<ActionGroup>().Select(g => g.ToWire()).Should().Equal(
            "planning-and-analysis", "authoring", "review-and-acceptance", "docs",
            "code-read", "code-write", "command-execution", "ci-and-test",
            "source-control-read", "source-control-write", "issue-tracking",
            "deploy-control", "external-comms", "model-invocation", "secrets",
            "platform-automation");
    }
}
