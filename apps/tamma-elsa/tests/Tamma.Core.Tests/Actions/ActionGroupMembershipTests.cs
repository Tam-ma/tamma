using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// One EXPLICIT expected set per group (Story 43-3 AC3/AC5/AC11) — not just
/// counts. This is what makes a reassignment a reviewed diff: moving
/// <c>implement-infrastructure</c> from <c>authoring</c> to <c>deploy-control</c>
/// fails two NAMED assertions rather than silently shifting two counts. The
/// four contested calls (43-3 D5) carry their rationale as comments on the
/// descriptors themselves.
/// </summary>
[TestFixture]
public class ActionGroupMembershipTests
{
    private static string[] WiresIn(ActionGroup group) =>
        ActionCatalog.ByGroup[group].Select(k => k.ToWire()).OrderBy(w => w, StringComparer.Ordinal).ToArray();

    [Test]
    public void PlanningAndAnalysis_has_the_44_expected_members()
    {
        // 29 → 37 (Story 41-1a): + triage-tech-debt, triage-pr, manage-regression,
        // incident-rootcause, facilitate-retro, track-impediments, coordinate-release,
        // audit-accessibility — all analysis/triage producers of understanding.
        WiresIn(ActionGroup.PlanningAndAnalysis).Should().BeEquivalentTo(new[]
        {
            "agent-action:context-scan", "agent-action:triage-intake", "agent-action:clarify-requirements",
            "agent-action:plan-scope", "agent-action:define-acceptance-criteria", "agent-action:prioritize-backlog",
            "agent-action:plan-roadmap", "agent-action:generate-assessment-questions",
            "agent-action:analyze-assessment-response", "agent-action:research", "agent-action:score-ambiguity",
            "agent-action:triage-technical", "agent-action:assess-technical-risk", "agent-action:create-tasks",
            "agent-action:debug-rootcause", "agent-action:resolve-blocker", "agent-action:decompose-issue",
            "agent-action:plan-debugging", "agent-action:triage-context-scan", "agent-action:plan-test-strategy",
            "agent-action:triage-defect", "agent-action:threat-model", "agent-action:assess-vulnerability",
            "agent-action:audit-dependencies", "agent-action:analyze-security-incident",
            "agent-action:monitor-health", "agent-action:diagnose-incident", "agent-action:plan-incident-response",
            "agent-action:assess-capacity",
            "agent-action:triage-tech-debt", "agent-action:triage-pr", "agent-action:manage-regression",
            "agent-action:incident-rootcause", "agent-action:facilitate-retro", "agent-action:track-impediments",
            "agent-action:coordinate-release", "agent-action:audit-accessibility",
            // 37 → 38 (debug-by-environment): + collect-telemetry (read-only telemetry pull).
            "agent-action:collect-telemetry",
            // 38 → 39 (prod-logging-setup): + plan-observability.
            "agent-action:plan-observability",
            // 39 → 40 (hosting): + check-hosting.
            "agent-action:check-hosting",
            "agent-action:diagnose-ci-failure",
            // 40 → 41 (project-setup): + check-project-setup.
            "agent-action:check-project-setup",
            // 41 → 43 (runner 1.21.0): the runner agent's planning lists and plan-mode switch.
            "effect:agent.analyze", "effect:agent.mode.switch",
            // 43 → 44: the runner agent's question to the person.
            "effect:agent.ask.person",
        });
    }

    [Test]
    public void Authoring_has_the_26_expected_members()
    {
        // Includes implement-infrastructure (43-3 D5.1 — the assignment most
        // likely to be overruled) and the write-tests family (D5.2).
        // 19 → 23 (Story 41-1a): + design-system, plan-sprint, draft-user-flow,
        // author-ui-spec — binding artifacts others build/execute against (D5.3).
        WiresIn(ActionGroup.Authoring).Should().BeEquivalentTo(new[]
        {
            "agent-action:incorporate-answers", "agent-action:plan-system-design",
            "agent-action:design-api-contract", "agent-action:design-data-model",
            "agent-action:design-integration", "agent-action:plan-migration-strategy",
            "agent-action:propose-design", "agent-action:plan-implementation", "agent-action:plan-refactor",
            "agent-action:plan-fix", "agent-action:implement-feature", "agent-action:implement-fix",
            "agent-action:write-tests", "agent-action:refactor", "agent-action:debug",
            "agent-action:address-review-comments", "agent-action:write-test-cases",
            // 23 → 24 (branch-sync): + resolve-conflicts.
            "agent-action:resolve-conflicts",
            // 24 → 25 (debug-without-data): + generate-test-data.
            "agent-action:generate-test-data",
            // 25 → 26 (db flow): + write-migration.
            "agent-action:write-migration",
            // 26 → 27 (add-logging): + add-observability.
            "agent-action:add-observability",
            "agent-action:update-dependencies", "agent-action:revert-change", "agent-action:quarantine-test",
            "agent-action:implement-hosting",
            "agent-action:write-regression-test", "agent-action:implement-infrastructure",
            "agent-action:design-system", "agent-action:plan-sprint",
            "agent-action:draft-user-flow", "agent-action:author-ui-spec",
        });
    }

    [Test]
    public void ReviewAndAcceptance_has_the_19_agent_plus_17_document_members()
    {
        // 16 → 17 agent members (Story 41-1a: + review-design); 10 → 16 document
        // members (Story 41-1b: + acceptance-criteria, backlog-ordering,
        // sprint-plan, test-plan, threat-model, ux-spec); 16 → 17 document
        // members (Story 41-1c: + prose).
        WiresIn(ActionGroup.ReviewAndAcceptance).Should().BeEquivalentTo(new[]
        {
            "agent-action:review-acceptance", "agent-action:review-scope", "agent-action:plan-review",
            "agent-action:code-review-architecture", "agent-action:code-review", "agent-action:mentor-feedback",
            "agent-action:self-review", "agent-action:review-feasibility", "agent-action:verify-acceptance",
            "agent-action:code-review-coverage", "agent-action:review-testability",
            "agent-action:plan-review-security", "agent-action:code-review-security",
            "agent-action:review-compliance", "agent-action:review-operability", "agent-action:review-docs",
            "agent-action:review-design",
            // 17 → 18 agent members (db flow): + review-migration.
            "agent-action:review-migration",
            // 18 → 19 (prompt audit 2026-12): + review-prose.
            "agent-action:review-prose",
            // 19 → 20 (Story 41-17A): + review-diff.
            "agent-action:review-diff",
            "document-type:findings", "document-type:ambiguity-assessment", "document-type:clarification",
            "document-type:decomposition", "document-type:plan", "document-type:design",
            "document-type:review", "document-type:triage-decision", "document-type:diagnosis",
            "document-type:test-spec",
            "document-type:acceptance-criteria", "document-type:backlog-ordering", "document-type:sprint-plan",
            "document-type:test-plan", "document-type:threat-model", "document-type:ux-spec",
            "document-type:prose",
        });
    }

    [Test]
    public void Docs_has_the_13_expected_members()
    {
        // 10 → 13 (Story 41-1a): + synthesize-standup, write-retro-narrative,
        // report-status — prose/digest writing about work already done.
        WiresIn(ActionGroup.Docs).Should().BeEquivalentTo(new[]
        {
            "agent-action:summarize-stakeholder", "agent-action:write-adr", "agent-action:summarize-technical",
            "agent-action:write-postmortem", "agent-action:summarize-changes", "agent-action:write-user-docs",
            "agent-action:write-api-docs", "agent-action:write-release-notes", "agent-action:write-runbook",
            "agent-action:update-changelog",
            "agent-action:synthesize-standup", "agent-action:write-retro-narrative", "agent-action:report-status",
        });
    }

    [Test]
    public void CodeRead_has_the_13_expected_members()
    {
        WiresIn(ActionGroup.CodeRead).Should().BeEquivalentTo(new[]
        {
            "tool:file_read", "tool:search_code", "tool:get_acceptance_rules",
            // Story 39-17: orchestrator read-only context tools.
            "tool:event_store_query", "tool:log_search", "tool:document_get",
            "tool:document_lineage", "tool:kb_search", "tool:rag_query", "tool:issue_read",
            // 10 → 12 (runner 1.21.0): the runner agent's web reads.
            "effect:web.fetch", "effect:web.search",
            // 12 → 13: the shell reader's read outside the run.
            "effect:fs.read.outside",
        });
    }

    [Test]
    public void CodeWrite_has_the_1_expected_member()
    {
        WiresIn(ActionGroup.CodeWrite).Should().BeEquivalentTo(new[] { "tool:file_write" });
    }

    [Test]
    public void CommandExecution_has_the_12_expected_members()
    {
        WiresIn(ActionGroup.CommandExecution).Should().BeEquivalentTo(new[]
        {
            "tool:shell_execute", "effect:process.spawn",
            // 2 → 3 (db flow): + query-data (the agent runs database statements).
            "agent-action:query-data",
            // 3 → 7 (access flows): the server shell gate and run, the user-data gate and run.
            "effect:shell.open", "agent-action:access-server",
            "effect:user-data.access", "agent-action:access-user-data",
            // 7 → 8 (runner 1.21.0): a skill or slash command Tamma cannot read.
            "effect:shell.opaque",
            // 8 → 9: a file write to an agent's permissions or config.
            "effect:fs.write.agent-permissions",
            // 9 → 12: the shell reader's gradings of a shell command.
            "effect:shell.run", "effect:shell.invalid", "effect:shell.oversize",
        });
    }

    [Test]
    public void CiAndTest_has_the_5_expected_members()
    {
        // Executing tests, not writing them (43-3 D5.2).
        WiresIn(ActionGroup.CiAndTest).Should().BeEquivalentTo(new[]
        {
            "agent-action:exploratory-test", "tool:run_tests", "effect:ci.tests.trigger",
            // desktop-coding — run the change and check its output, logs, traces and data.
            "agent-action:verify-change",
            // 43-17 follow-up — the ENGINE-CALLBACK CI dispatch. Distinct key from
            // effect:ci.tests.trigger (the /api/v1/ci mediation route) because an
            // effect binds at exactly one site; same class, same level (30).
            "effect:ci.workflow.dispatch",
        });
    }

    [Test]
    public void SourceControlRead_has_the_2_expected_members()
    {
        WiresIn(ActionGroup.SourceControlRead).Should().BeEquivalentTo(new[]
        {
            "tool:git_operations.read",
            // Story 39-17: orchestrator read-only git tool.
            "tool:git_read",
        });
    }

    [Test]
    public void SourceControlWrite_has_the_22_expected_members()
    {
        // 6 -> 10 (Story 43-12): the coarse effect:git.pull-request.merge is RETIRED
        // and replaced by the per-target trio git.merge.{dev,qa,main} (+3 net +2);
        // plus the two RESERVED source-control-write keys git.checks.bypass (50) and
        // git.webhook.register (85, DUAL-dormant) (+2). Net 6 -> 10.
        // 10 -> 17 (Story 31-13): +7 PR operation verbs
        // git.pull-request.{close,reopen,comment,review-comment,request-reviewers,
        // label,set-draft} (enforceable-but-unbound; review-comment at level 40, the
        // rest at 35).
        WiresIn(ActionGroup.SourceControlWrite).Should().BeEquivalentTo(new[]
        {
            "tool:git_operations.write", "effect:git.branch.create", "effect:git.branch.delete",
            "effect:git.pull-request.create",
            "effect:git.merge.dev", "effect:git.merge.qa", "effect:git.merge.main",
            "effect:git.release.create",
            "effect:git.checks.bypass", "effect:git.webhook.register",
            "effect:git.pull-request.close", "effect:git.pull-request.reopen",
            "effect:git.pull-request.comment", "effect:git.pull-request.review-comment",
            "effect:git.pull-request.request-reviewers", "effect:git.pull-request.label",
            "effect:git.pull-request.set-draft",
            // 19 -> 20 (branch-sync): the PR branch update.
            "effect:git.pull-request.sync-branch",
            // 20 -> 21 (pr-review-feedback): reply in a review thread.
            "effect:git.pull-request.review-reply",
            // 17 -> 18 (Story 40-1 AC7): the runner scaffold install.
            "effect:git.runner.install",
            // 21 -> 22 (project-setup): the bootstrap pull request.
            "effect:git.project-setup.bootstrap",
            // 18 -> 19: the reserved security-scan override (level 100, no performer).
            "effect:security.scan.override",
        });
    }

    [Test]
    public void IssueTracking_has_the_16_expected_members()
    {
        // 2 → 12 (Story 44-2): the NATIVE tracker's ten mutating routes join the
        // two EXTERNAL-tracker mutations. The group's partition rule is kind of
        // consequence AT COMPLETION, and each of these completes by changing
        // what the tracker says the work is — including the preferences pair,
        // which was deliberately NOT filed under platform-automation (that
        // would bury a tenant's default project in the same lever as the outbox
        // sweeper, invisible to anyone gating the tracker).
        // 12 → 16 (Story 31-13): +4 formerly-ungoverned issue callbacks
        // git.issue.{create,comment,labels.set,labels.remove} (enforceable-but-unbound,
        // level 35) — each completes by changing an issue on the tracker.
        WiresIn(ActionGroup.IssueTracking).Should().BeEquivalentTo(new[]
        {
            "effect:git.issue.patch", "effect:jira.ticket.patch",
            "effect:tracker.project.create", "effect:tracker.project.update",
            "effect:tracker.project.delete",
            "effect:tracker.work-item.create", "effect:tracker.work-item.update",
            "effect:tracker.work-item.delete", "effect:tracker.work-item.assign",
            "effect:tracker.work-item.set-status",
            "effect:tracker.preferences.set", "effect:tracker.preferences.delete",
            // 16 → 19 (Story 44-3 AC10): hierarchy, ranking, and BacklogOrdering apply seam.
            "effect:tracker.work-item.reparent", "effect:tracker.work-item.move",
            "effect:tracker.backlog.apply-ordering",
            // 19 → 25 (Story 44-4 AC11): iterations, commitment, and SprintPlan apply seam.
            "effect:tracker.iteration.create", "effect:tracker.iteration.update",
            "effect:tracker.iteration.delete", "effect:tracker.iteration.commit",
            "effect:tracker.iteration.uncommit", "effect:tracker.iteration.apply-plan",
            "effect:git.issue.create", "effect:git.issue.comment",
            "effect:git.issue.labels.set", "effect:git.issue.labels.remove",
        });
    }

    [Test]
    public void DeployControl_has_the_20_expected_members()
    {
        // implement-infrastructure is deliberately NOT here (43-3 D5.1).
        // 6 -> 10 (Story 43-12): the coarse effect:deploy.promote-prod is RETIRED and
        // replaced by the per-target keys deploy.{dev,qa,staging,prod}
        // (qa RESERVED — no pipeline stage exists). Net 6 -> 9 (uat retired: not an environment).
        WiresIn(ActionGroup.DeployControl).Should().BeEquivalentTo(new[]
        {
            "agent-action:plan-deployment", "agent-action:configure-cicd", "agent-action:deploy",
            "agent-action:rollback",
            "effect:deploy.dev", "effect:deploy.qa",
            "effect:deploy.staging", "effect:deploy.prod",
            "effect:deploy.rollback",
            // 9 → 18 (db flow): the per-environment database keys.
            "effect:db.read",
            "effect:db.write.dev", "effect:db.write.qa", "effect:db.write.staging", "effect:db.write.prod",
            "effect:db.migrate.dev", "effect:db.migrate.qa", "effect:db.migrate.staging", "effect:db.migrate.prod",
            // 18 → 19 (prod-logging-setup): + effect:observability.setup.
            "effect:observability.setup",
            // 19 → 20 (hosting): + the hosting flow's start gate.
            "effect:hosting.change",
        });
    }

    [Test]
    public void ExternalComms_has_the_2_expected_members()
    {
        WiresIn(ActionGroup.ExternalComms).Should().BeEquivalentTo(new[]
        {
            "effect:notify.slack.queue", "effect:notify.email.send",
        });
    }

    [Test]
    public void ModelInvocation_has_the_9_expected_members()
    {
        // 3 -> 7 (Story 43-8, 2026-07-30): the four mentorship-session lifecycle
        // effects. The 43-3 D1 partition rule is KIND OF CONSEQUENCE AT COMPLETION,
        // and each of these completes by leaving an autonomous, LLM-driven agent run
        // started / suspended / resumed / terminated — the same consequence as
        // effect:agent-dispatch.run, which already sits here. REJECTED alternative:
        // platform-automation "because it starts a workflow", which is HOUSEKEEPING
        // (engine mediation writes, sweepers, platform tasks) and would bury an
        // agent-run control in the same admin lever as the outbox sweeper.
        WiresIn(ActionGroup.ModelInvocation).Should().BeEquivalentTo(new[]
        {
            "effect:llm.call", "effect:mcp.tool.invoke", "effect:agent-dispatch.run",
            "effect:mentorship.session.start", "effect:mentorship.session.pause",
            "effect:mentorship.session.resume", "effect:mentorship.session.cancel",
            // 43-17 follow-up — POST /api/engine/execute-task runs an LLM and can
            // ENABLE TOOLS, so it belongs on this plane beside effect:llm.call
            // rather than being treated as a bookkeeping callback.
            "effect:llm.task.execute",
            // 8 → 9 (runner 1.21.0): the runner agent starts a subagent.
            "effect:agent.delegate",
        });
    }

    [Test]
    public void Secrets_has_the_5_expected_members()
    {
        // audit-secrets sits here, not planning-and-analysis: subject dominates
        // verb for this group (43-3 D5.4). 42-10 added effect:secret.read (level
        // 90) — the LLM value-read — alongside the machinery reveal.
        WiresIn(ActionGroup.Secrets).Should().BeEquivalentTo(new[]
        {
            "agent-action:audit-secrets", "effect:secret.reveal", "effect:secret.read",
            "automation:secret-auto-rotation-scheduler", "automation:retire-sweep",
        });
    }

    [Test]
    public void PlatformAutomation_has_the_99_expected_members()
    {
        var expected = new List<string>
        {
            "effect:engine.events.append", "effect:engine.platform-events.append",
            "effect:engine.document.persist", "effect:engine.document.set-status",
            "effect:engine.channel-outbox.enqueue",
            // review of #758 — the acceptance-request write, its own route and action (machinery).
            "effect:engine.channel-outbox.acceptance-request",
            // 41-30 — the scheduled-trigger admin trio (platform plumbing, not a
            // work-product surface).
            "effect:schedule.create", "effect:schedule.update", "effect:schedule.delete",
            // Story 43-6 (2026-11-07) — the group-enforce policy write, machinery.
            "effect:governance.policy.group-enforce.set",
            // Story 43-18 — platform-scope shipped-level override writes, machinery.
            "effect:governance.action-level.set",
            "effect:governance.action-level.delete",
            // Story 39-20 — tenant-admin team & repo-access writes, machinery.
            "effect:access.team.create",
            "effect:access.team.update",
            "effect:access.team.delete",
            "effect:access.team.member.add",
            "effect:access.team.member.role.update",
            "effect:access.team.member.remove",
            "effect:access.repo.register",
            "effect:access.repo.visibility.update",
            "effect:access.repo.grant.upsert",
            "effect:access.repo.grant.revoke-by-id",
            "effect:access.repo.grant.revoke-by-grantee",
            // Story 39-17 — orchestrator workflow control tool + config writes (machinery).
            "tool:workflow_control",
            "effect:orchestrator.config.set",
            "effect:orchestrator.config.delete",
            "effect:pricing.backfill.run",
            "effect:release.run.start",
            "effect:access.request.decide",
            // db flow: resume a database step's human approval (machinery).
            "effect:db.approval.resume",
            // emergency rollback (Story 41-31): answer a rollback approval (machinery).
            "effect:rollback.approval.resume",
            // agent-run re-run: a person re-runs a run held after model_unavailable (machinery).
            "effect:agent_run.rerun",
            // project-setup: a person starts setup and answers its conventions wait (machinery).
            "effect:project.setup.start",
            "effect:project.setup.conventions",
            // runner channel: the runner opens its live channel (machinery).
            "effect:runner.channel.open",
            // account erasure: a person deletes their own account (machinery).
            "effect:account.self.erase",
            // account self-service (#438): own profile and personal API keys (machinery).
            "effect:account.self.profile.update",
            "effect:account.self.apikey.create",
            "effect:account.self.apikey.revoke",
            // transcript storage setting (#440, machinery).
            "effect:compliance.transcripts.policy.set",
            "effect:billing.webhook.receive",
            "effect:billing.webhook.replay",
            "effect:billing.subscription.checkout",
            "effect:billing.subscription.change",
            "effect:billing.subscription.cancel",
            "effect:billing.subscription.seats",
            "effect:workflow.tenant.start",
            "effect:governance.approval-memory.remove",
            "effect:onboarding.installation-settings.set",
        };
        // The 29 automation members outside the secrets group (Epic 31 P2 added
        // the driver-cache invalidator + the installation-bridge backfill; 41-30 added
        // TenantScheduledTriggerService; 43-4 added the catalog startup
        // validator; 43-5 added the governance snapshot primer — the
        // governance machinery is itself a swept hosted service).
        expected.AddRange(Enum.GetValues<BackgroundActor>()
            .Where(b => b is not (BackgroundActor.SecretAutoRotationScheduler or BackgroundActor.RetireSweep))
            .Select(b => $"automation:{b.ToWire()}"));
        // All 8 platform tasks.
        expected.AddRange(Enum.GetValues<PlatformTaskKind>().Select(p => $"platform-task:{p.ToWire()}"));

        // 46 → 47 (Epic 31 P4 M3, 2026-08-08): + the startup webhook-registration
        // pass (automation machinery, like every hosted service).
        // 45 → 46 (Epic 31 P3, 2026-08-08): + the DG-5 CI completion poller
        // (automation machinery, like every hosted service).
        // 47 → 49 (2026-08-18: + AdlLoopWatchdogService and OrphanedCycleRecoveryService, the autonomous-loop watchdog and the orphaned-cycle sweeper — both IHostedService classes in Tamma.ElsaServer, and every hosted service is catalogued.)
        // 49 → 50 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
        // 50 → 51 (Story 43-6, 2026-11-07: + effect:governance.policy.group-enforce.set, the machinery member PUT /api/actions/policy/groups/{group}/enforce is bound to).
        // 51 → 53 (Story 43-18: + effect:governance.action-level.{set,delete}, machinery members for PUT/DELETE /api/admin/actions/levels/{ns}/{key}).
        // 53 → 64 (Story 39-20: + effect:access.{team,repo}.*, eleven machinery members for tenant-admin team & repo-access routes).
        // 64 → 68 (Story 39-17: + tool:workflow_control, + effect:orchestrator.config.{set,delete}, + automation:orchestrator-agent-host).
        // 68 → 70 (Story 35-3: + platform-task:billing.{meter_flush,usage_reconcile}).
        // 70 → 71 (Story 35-8: + platform-task:billing.dunning.advance).
        // 71 → 72 (Story 34-10: + effect:pricing.backfill.run).
        // 77 → 78 (2026-12-01: + automation:desktop-cell-retention-service, Desktop-pool run retention — machinery).
        // 78 → 79 (release: + effect:release.run.start).
        // 79 → 80 (db flow: + effect:db.approval.resume).
        // 82 → 84 (project-setup: + effect:project.setup.{start,conventions}).
        // 84 → 85 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
        // 94 → 95 (2026-12-14: + automation:brain-cell-parked-run-service — machinery).
        // 96 → 97 (review of #758: + effect:engine.channel-outbox.acceptance-request — machinery).
        // 97 → 98 (review of #758 round 3: + automation:early-document-decision-sweep — machinery).
        // 98 → 99 (2026-12-22: + automation:published-prompt-refresher — machinery).
        // 99 → 98 (2026-12-22: - automation:agent-seeder).
        // 98 → 99 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service — machinery).
        expected.Should().HaveCount(99, "1 rollback-approval effect + 1 installation-settings effect + 1 transcript-policy effect + 3 account self-service effects + 1 account-erase effect + 1 runner-channel effect + 1 agent-run re-run effect + 1 approval-memory-remove effect + 1 tenant-workflow-start effect + 1 tool + 6 engine effects + 3 schedule effects + 3 policy/level effects + 11 access-admin effects + 2 orchestrator-config effects + 1 pricing-backfill effect + 1 release-start effect + 1 db-approval effect + 1 access-decide effect + 2 project-setup effects + 6 billing effects + 40 automation + 11 platform tasks");
        // 95 → 96 (emergency rollback, Story 41-31: + effect:rollback.approval.resume).
        WiresIn(ActionGroup.PlatformAutomation).Should().BeEquivalentTo(expected);
    }

    [Test]
    public void The_per_group_counts_sum_to_340()
    {
        // 225 → 226 (Story 40-1 AC7): source-control-write 17 → 18
        // (+effect:git.runner.install) — nothing else moves.
        // 219 → 221 (Epic 31 P2): platform-automation 43 → 45 (+the driver-cache
        // invalidator + the installation-bridge backfill, both automation machinery)
        // — nothing else moves.
        // 217 → 219 (43-17 follow-up): ci-and-test 3 → 4 (+ci.workflow.dispatch) and
        // model-invocation 7 → 8 (+llm.task.execute) — the two unowned engine callbacks.
        // 206 → 217 (Story 31-13): source-control-write 10 → 17 (+7 PR ops) and
        // issue-tracking 12 → 16 (+4 issue callbacks) — nothing else moves.
        // 205 → 206 (Story 42-10): +1 in secrets — effect:secret.read (level 90),
        // the LLM value-read alongside the machinery reveal; nothing else moves.
        // 197 → 205 (Story 43-12): source-control-write 6 → 10 (retire the coarse
        // merge, add the merge trio + checks.bypass + webhook.register) and
        // deploy-control 6 → 10 (retire promote-prod, add the deploy quintet) —
        // nothing else moves.
        // 193 → 197: +4 mentorship-session effects, ALL in model-invocation
        // (Story 43-8) — the group goes 3 → 7 and nothing else moves.
        // 183 → 193: +10 native-tracker effects, ALL in issue-tracking
        // (Story 44-2 AC10) — the group goes 2 → 12 and nothing else moves.
        // 154 → 176: +16 agent-actions (Story 41-1a) and +6 document types
        // (Story 41-1b); 176 → 180: +3 schedule effects and +1 scheduler
        // automation member (Story 41-30); 180 → 181: +1 automation member
        // (Story 43-4's catalog startup validator); 181 → 182: +1 document type
        // (Story 41-1c's prose); 182 → 183: +1 automation member (Story 43-5's
        // governance snapshot primer) — distributed per the membership tests
        // above.
        var counts = new Dictionary<ActionGroup, int>
        {
            // 37 → 38 (debug flows): + collect-telemetry; 38 → 39 (logging flows): + plan-observability.
            // 39 → 40 (hosting): + check-hosting.
            // 40 → 41 (project-setup): + check-project-setup.
            // 41 → 43 (runner 1.21.0): + agent.analyze, agent.mode.switch.
            [ActionGroup.PlanningAndAnalysis] = 45, // 44 → 45: + diagnose-ci-failure; 43 → 44: + agent.ask.person
            // 24 → 25 (debug flows); 25 → 26 (db flow: + write-migration); 26 → 27 (logging flows: + add-observability).
            [ActionGroup.Authoring] = 31, // 27 → 31 (+ update-dependencies, revert-change, quarantine-test, implement-hosting)
            [ActionGroup.ReviewAndAcceptance] = 37, // 36 → 37 (Story 41-17A: + review-diff); 34 → 35 (db flow: + review-migration); 35 → 36 (+ review-prose)
            [ActionGroup.Docs] = 13,
            [ActionGroup.CodeRead] = 13, // 12 → 13 (+ fs.read.outside, the shell reader); 10 → 12 (runner 1.21.0: + web.fetch, web.search)
            [ActionGroup.CodeWrite] = 1,
            [ActionGroup.CommandExecution] = 12, // 9 → 12 (+ shell.run, shell.invalid, shell.oversize, the shell reader); 8 → 9 (+ fs.write.agent-permissions); 7 → 8 (runner 1.21.0: + shell.opaque); 2 → 3 (db flow: + query-data); 3 → 7 (access flows: + shell.open, access-server, user-data.access, access-user-data)
            [ActionGroup.CiAndTest] = 5, // 4 → 5 (desktop-coding: + verify-change)
            [ActionGroup.SourceControlRead] = 2,
            // 20 → 21 (pr-review-feedback): + effect:git.pull-request.review-reply.
            // 21 → 22 (project-setup): + effect:git.project-setup.bootstrap.
            [ActionGroup.SourceControlWrite] = 22,
            [ActionGroup.IssueTracking] = 25,
            // 9 → 18 (db flow: + 9 db keys); 18 → 19 (prod-logging-setup: + effect:observability.setup); 19 → 20 (hosting: + effect:hosting.change).
            [ActionGroup.DeployControl] = 20,
            [ActionGroup.ExternalComms] = 2,
            [ActionGroup.ModelInvocation] = 9, // 8 → 9 (runner 1.21.0: + agent.delegate)
            [ActionGroup.Secrets] = 5,
            // 47 → 49 (2026-08-18: + AdlLoopWatchdogService and OrphanedCycleRecoveryService, the autonomous-loop watchdog and the orphaned-cycle sweeper — both IHostedService classes in Tamma.ElsaServer, and every hosted service is catalogued.)
            // 49 → 50 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
            // 50 → 51 (Story 43-6, 2026-11-07: + effect:governance.policy.group-enforce.set, the machinery member PUT /api/actions/policy/groups/{group}/enforce is bound to).
            // 51 → 53 (Story 43-18: + effect:governance.action-level.{set,delete}, machinery members for PUT/DELETE /api/admin/actions/levels/{ns}/{key}).
            // 53 → 64 (Story 39-20: + effect:access.{team,repo}.*, machinery).
            // 64 → 68 (Story 39-17: + tool:workflow_control, + effect:orchestrator.config.{set,delete}, + automation:orchestrator-agent-host).
            // 68 → 70 (Story 35-3: + platform-task:billing.{meter_flush,usage_reconcile}).
            // 70 → 71 (Story 35-8: + platform-task:billing.dunning.advance).
            // 71 → 72 (Story 34-10: + effect:pricing.backfill.run).
            // 77 → 78 (2026-12-01: + automation:desktop-cell-retention-service, Desktop-pool run retention — machinery).
            // 78 → 79 (release: + effect:release.run.start).
            // 79 → 80 (db flow: + effect:db.approval.resume).
            // 80 → 81 (access flows: + effect:access.request.decide).
            // 81 → 82 (+ effect:workflow.tenant.start).
            // 82 → 84 (project-setup: + effect:project.setup.{start,conventions}).
            // 84 → 85 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
            // 85 → 86 (+ effect:governance.approval-memory.remove).
            // 86 → 87 (+ effect:agent_run.rerun).
            // 95 → 96 (emergency rollback, Story 41-31: + effect:rollback.approval.resume).
            // 96 → 97 (review of #758: + effect:engine.channel-outbox.acceptance-request).
            // 98 → 99 (2026-12-22: + automation:published-prompt-refresher).
            // 99 → 98 (2026-12-22: - automation:agent-seeder).
            // 98 → 99 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service).
            [ActionGroup.PlatformAutomation] = 99, // + automation:brain-cell-parked-run-service (2026-12-14), + effect:rollback.approval.resume, + automation:early-document-decision-sweep (review of #758 round 3)
        };

        // 223 → 225 (2026-08-18): platform-automation 47 → 49 (+AdlLoopWatchdogService
        // and +OrphanedCycleRecoveryService, both IHostedService classes in
        // Tamma.ElsaServer, so both are automation machinery).
        // 222 → 223 (Epic 31 P4 M3, 2026-08-08): platform-automation 46 → 47
        // (+the startup webhook-registration pass, automation machinery).
        // git.webhook.register stays IN source-control-write (its group never
        // moved) — it only flipped dial → machinery.
        // 221 → 222 (Epic 31 P3, 2026-08-08): platform-automation 45 → 46
        // (+the DG-5 CI completion poller, automation machinery).
        // 219 → 221 (Epic 31 P2): +2 platform-automation machinery members.
        // 226 → 227 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
        // 227 → 228 (Story 43-6, 2026-11-07): platform-automation 50 → 51 (+effect:governance.policy.group-enforce.set, machinery).
        // 228 → 230 (Story 43-18): platform-automation 51 → 53 (+effect:governance.action-level.{set,delete}, machinery).
        // 230 → 233 (Story 44-3 AC10): issue-tracking 16 → 19 (+effect:tracker.work-item.{reparent,move}, +effect:tracker.backlog.apply-ordering).
        // 233 → 239 (Story 44-4 AC11): issue-tracking 19 → 25 (+effect:tracker.iteration.{create,update,delete,commit,uncommit,apply-plan}).
        // 239 → 250 (Story 39-20): platform-automation 53 → 64 (+effect:access.{team,repo}.*, machinery).
        // 250 → 262 (Story 39-17): code-read 3 → 10, source-control-read 1 → 2, platform-automation 64 → 68.
        // 262 → 264 (Story 35-3): platform-automation 68 → 70 (+platform-task:billing.{meter_flush,usage_reconcile}).
        // 264 → 265 (Story 35-8): platform-automation 70 → 71 (+platform-task:billing.dunning.advance).
        // 265 → 266 (Story 34-10): platform-automation 71 → 72 (+effect:pricing.backfill.run).
        // 271 → 272: source-control-write 18 → 19 (+effect:security.scan.override, reserved).
        // 272 → 273 (2026-12-01): + automation:desktop-cell-retention-service.
        // 273 → 275 (branch-sync): authoring 23 → 24 (+resolve-conflicts), source-control-write 19 → 20 (+git.pull-request.sync-branch).
        // 275 → 276 (pr-review-feedback): adds a source-control write.
        // 276 → 275: deploy-control 10 → 9 (effect:deploy.uat retired).
        // 275 → 276 (release): platform-automation 78 → 79 (+effect:release.run.start).
        // 276 → 278 (debug flows): planning-and-analysis 37 → 38 (+collect-telemetry), authoring 24 → 25 (+generate-test-data).
        // 278 → 291 (db flow): authoring +1, review-and-acceptance +1, command-execution +1,
        // deploy-control +9, platform-automation +1.
        // 291 → 294 (logging flows): authoring +1 (add-observability), planning-and-analysis +1 (plan-observability), deploy-control +1 (observability.setup).
        // 294 → 299 (access flows): command-execution +4, platform-automation +1.
        // 299 → 300: platform-automation +1 (workflow.tenant.start).
        // 300 → 302 (hosting): deploy-control 19 → 20 (+effect:hosting.change), planning-and-analysis 39 → 40 (+check-hosting).
        // 302 → 306 (project-setup): source-control-write +1, platform-automation +2, planning-and-analysis +1.
        // 306 → 307 (desktop-coding): ci-and-test +1 (verify-change).
        // 307 → 308: review-and-acceptance +1 (review-prose).
        // 308 → 309 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
        // 309 → 310: platform-automation +1 (governance.approval-memory.remove).
        // 310 → 311: platform-automation +1 (agent_run.rerun).
        // 311 → 312: platform-automation +1 (runner.channel.open).
        // 312 → 318: the runner agent's six Claude Code tool actions (runner 1.21.0).
        // 318 → 320: + fs.write.agent-permissions, agent.ask.person.
        // 335 → 336 (2026-12-22: + automation:published-prompt-refresher).
        // 336 → 335 (2026-12-22: - automation:agent-seeder).
        // 335 → 340: agent-action 111 → 116 (prompts from the store).
        // 340 → 341 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service).
        counts.Values.Sum().Should().Be(341); // 334 → 335: automation:early-document-decision-sweep (review of #758 round 3). 333 → 334: engine.channel-outbox.acceptance-request (review of #758). 332 → 333: agent-action:review-diff (Story 41-17A). 331 → 332: rollback.approval.resume (emergency rollback, Story 41-31). 330 → 331: automation:brain-cell-parked-run-service. 329 → 330: onboarding.installation-settings.set. 328 → 329: compliance.transcripts.policy.set (#440). 325 → 328: account.self.{profile.update,apikey.create,apikey.revoke} (#438). 324 → 325: account.self.erase. 320 → 324: the shell reader's shell.run, shell.invalid, shell.oversize, fs.read.outside
        foreach (var (group, count) in counts)
            ActionCatalog.ByGroup[group].Should().HaveCount(count, $"group '{group.ToWire()}'");
    }
}
