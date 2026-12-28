using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// Story 43-11 (the zone model) — the reviewable pin of every dial-governed
/// action's level, and the property that makes the dial mean something: the set
/// of automated actions strictly grows as the dial rises. Changing a level is a
/// two-file, reviewed diff (the descriptor AND <see cref="LevelTable"/>).
///
/// <para>The 42 machinery rows (Story 43-13 <c>IsMachinery</c>) are OFF the dial:
/// they carry no level semantics and are excluded from every quantifier here.</para>
/// </summary>
[TestFixture]
public class ActionCatalogLevelTests
{
    /// <summary>Shipped default dial (a fresh deployment). NOT AutonomyDial.Min.</summary>
    private const int DefaultDial = AcceptanceDefaults.DefaultAutonomyLevel; // 70

    private static IReadOnlyList<ActionDescriptor> DialRows =>
        ActionCatalog.All.Where(d => !d.IsMachinery).ToList();

    /// <summary>Actions automated at dial <paramref name="dial"/> (dial rows only).</summary>
    private static ISet<string> Automated(int dial) =>
        DialRows.Where(d => dial >= d.DefaultMinAutonomy).Select(d => d.Key.ToWire()).ToHashSet();

    /// <summary>
    /// THE explicit (actionKey → zone level) table for all 177 dial rows (was 175; 43-17 follow-up +2 engine-callback effect keys at 20/30; was 164; Story 31-13 +11 PR/issue effect keys, all dial rows at 35/40; was 163; Story 42-10 +1 effect:secret.read at 90; was 155; Story 43-12 +10 per-target merge/deploy keys −2 retired coarse keys)
    /// (Story 43-11 AC4, re-audit: 217 − 42 machinery). Transcribed from the
    /// zone-model derivation, NOT generated from the catalog — it is the
    /// independent pin the descriptor is compared against.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> LevelTable = new Dictionary<string, int>
    {
        // ── Level 5 — read-only (42) ──
        // The runner agent's to-do and task lists and tool search (Desktop: 1).
        ["effect:agent.analyze"] = 5,
        ["agent-action:analyze-assessment-response"] = 5,
        ["agent-action:analyze-security-incident"] = 5,
        ["agent-action:assess-capacity"] = 5,
        ["agent-action:assess-technical-risk"] = 5,
        ["agent-action:assess-vulnerability"] = 5,
        ["agent-action:audit-accessibility"] = 5,
        ["agent-action:audit-dependencies"] = 5,
        ["agent-action:clarify-requirements"] = 5,
        ["agent-action:context-scan"] = 5,
        ["agent-action:coordinate-release"] = 5,
        ["agent-action:create-tasks"] = 5,
        ["agent-action:debug-rootcause"] = 5,
        ["agent-action:decompose-issue"] = 5,
        ["agent-action:define-acceptance-criteria"] = 5,
        ["agent-action:diagnose-incident"] = 5,
        ["agent-action:facilitate-retro"] = 5,
        ["agent-action:generate-assessment-questions"] = 5,
        ["agent-action:incident-rootcause"] = 5,
        ["agent-action:collect-telemetry"] = 5,
        // project-setup — read-only CI and .gitignore check, same level as collect-telemetry.
        ["agent-action:check-project-setup"] = 5,
        // prod-logging-setup: the plan run writes a plan document only.
        ["agent-action:plan-observability"] = 5,
        ["agent-action:check-hosting"] = 5,
        ["agent-action:manage-regression"] = 5,
        ["agent-action:diagnose-ci-failure"] = 5,
        ["agent-action:monitor-health"] = 5,
        ["agent-action:plan-debugging"] = 5,
        ["agent-action:plan-deployment"] = 5,
        ["agent-action:plan-incident-response"] = 5,
        ["agent-action:plan-roadmap"] = 5,
        ["agent-action:plan-scope"] = 5,
        ["agent-action:plan-test-strategy"] = 5,
        ["agent-action:prioritize-backlog"] = 5,
        ["agent-action:research"] = 5,
        ["agent-action:resolve-blocker"] = 5,
        ["agent-action:score-ambiguity"] = 5,
        ["agent-action:threat-model"] = 5,
        ["agent-action:track-impediments"] = 5,
        ["agent-action:triage-context-scan"] = 5,
        ["agent-action:triage-defect"] = 5,
        ["agent-action:triage-intake"] = 5,
        ["agent-action:triage-pr"] = 5,
        ["agent-action:triage-tech-debt"] = 5,
        ["agent-action:triage-technical"] = 5,
        ["tool:file_read"] = 5,
        ["tool:get_acceptance_rules"] = 5,
        ["tool:git_operations.read"] = 5,
        ["tool:search_code"] = 5,
        // Story 39-17 — orchestrator read-only context tools.
        ["tool:git_read"] = 5,
        ["tool:event_store_query"] = 5,
        ["tool:log_search"] = 5,
        ["tool:document_get"] = 5,
        ["tool:document_lineage"] = 5,
        ["tool:kb_search"] = 5,
        ["tool:rag_query"] = 5,
        ["tool:issue_read"] = 5,
        // ── Level 10 — sensitive metadata reads (1) ──
        ["agent-action:audit-secrets"] = 10,
        // ── Level 15 — write documentation (13) ──
        // The runner agent's web search (as Desktop).
        ["effect:web.search"] = 15,
        ["agent-action:report-status"] = 15,
        ["agent-action:summarize-changes"] = 15,
        ["agent-action:summarize-stakeholder"] = 15,
        ["agent-action:summarize-technical"] = 15,
        ["agent-action:synthesize-standup"] = 15,
        ["agent-action:update-changelog"] = 15,
        ["agent-action:write-adr"] = 15,
        ["agent-action:write-api-docs"] = 15,
        ["agent-action:write-postmortem"] = 15,
        ["agent-action:write-release-notes"] = 15,
        ["agent-action:write-retro-narrative"] = 15,
        ["agent-action:write-runbook"] = 15,
        ["agent-action:write-user-docs"] = 15,
        // ── Level 20 — write Tamma's own records (16) ──
        ["effect:llm.call"] = 20,
        // 43-17 follow-up — the engine-callback twin (POST /api/engine/execute-task).
        // Same class as llm.call (it runs an LLM, and can enable TOOLS), same level.
        ["effect:llm.task.execute"] = 20,
        ["effect:mentorship.session.cancel"] = 20,
        ["effect:mentorship.session.pause"] = 20,
        ["effect:mentorship.session.resume"] = 20,
        ["effect:mentorship.session.start"] = 20,
        ["effect:schedule.create"] = 20,
        ["effect:schedule.delete"] = 20,
        ["effect:schedule.update"] = 20,
        ["effect:tracker.preferences.delete"] = 20,
        ["effect:tracker.preferences.set"] = 20,
        ["effect:tracker.project.create"] = 20,
        ["effect:tracker.project.update"] = 20,
        ["effect:tracker.work-item.assign"] = 20,
        ["effect:tracker.work-item.create"] = 20,
        ["effect:tracker.work-item.move"] = 20,
        ["effect:tracker.work-item.reparent"] = 20,
        ["effect:tracker.work-item.set-status"] = 20,
        ["effect:tracker.work-item.update"] = 20,
        ["effect:tracker.backlog.apply-ordering"] = 20,
        ["effect:tracker.iteration.create"] = 20,
        ["effect:tracker.iteration.update"] = 20,
        ["effect:tracker.iteration.commit"] = 20,
        ["effect:tracker.iteration.uncommit"] = 20,
        ["effect:tracker.iteration.apply-plan"] = 20,
        // ── Level 25 — write code on a branch (24) ──
        ["agent-action:address-review-comments"] = 25,
        ["agent-action:resolve-conflicts"] = 25,
        // add-logging: logging code and a test on a Tamma branch (authoring zone).
        ["agent-action:add-observability"] = 25,
        ["agent-action:author-ui-spec"] = 25,
        ["agent-action:design-api-contract"] = 25,
        ["agent-action:design-data-model"] = 25,
        ["agent-action:design-integration"] = 25,
        ["agent-action:design-system"] = 25,
        ["agent-action:draft-user-flow"] = 25,
        ["agent-action:implement-feature"] = 25,
        ["agent-action:implement-fix"] = 25,
        ["agent-action:implement-infrastructure"] = 25,
        ["agent-action:implement-hosting"] = 25,
        ["agent-action:update-dependencies"] = 25,
        ["agent-action:revert-change"] = 25,
        ["agent-action:quarantine-test"] = 25,
        ["agent-action:incorporate-answers"] = 25,
        ["agent-action:plan-fix"] = 25,
        ["agent-action:plan-implementation"] = 25,
        ["agent-action:plan-migration-strategy"] = 25,
        ["agent-action:plan-refactor"] = 25,
        ["agent-action:plan-sprint"] = 25,
        ["agent-action:plan-system-design"] = 25,
        ["agent-action:propose-design"] = 25,
        ["agent-action:refactor"] = 25,
        ["agent-action:write-regression-test"] = 25,
        ["agent-action:generate-test-data"] = 25,
        ["agent-action:write-test-cases"] = 25,
        ["agent-action:write-tests"] = 25,
        ["tool:file_write"] = 25,
        ["tool:git_operations.write"] = 25,
        // ── Level 30 — run tests (4) ──
        // The runner agent reads a public web page (as Desktop).
        ["effect:web.fetch"] = 30,
        ["agent-action:debug"] = 30,
        ["agent-action:exploratory-test"] = 30,
        // desktop-coding verify — runs the project's commands and the change itself, like exploratory-test.
        ["agent-action:verify-change"] = 30,
        ["effect:ci.tests.trigger"] = 30,
        // 43-17 follow-up — the engine-callback twin (POST /api/engine/trigger-ci).
        ["effect:ci.workflow.dispatch"] = 30,
        ["tool:run_tests"] = 30,
        // ── Level 35 — create branch / PR (16) ──
        // The runner agent starts a subagent (as Desktop).
        ["effect:agent.delegate"] = 35,
        ["effect:git.branch.create"] = 35,
        ["effect:git.issue.patch"] = 35,
        ["effect:git.pull-request.create"] = 35,
        ["effect:git.release.create"] = 35,
        ["effect:jira.ticket.patch"] = 35,
        // 31-13 — PR operation verbs + issue callbacks (review-comment is at 40).
        ["effect:git.pull-request.close"] = 35,
        ["effect:git.pull-request.reopen"] = 35,
        ["effect:git.pull-request.comment"] = 35,
        ["effect:git.pull-request.request-reviewers"] = 35,
        ["effect:git.pull-request.label"] = 35,
        ["effect:git.pull-request.set-draft"] = 35,
        ["effect:git.pull-request.sync-branch"] = 35,
        ["effect:git.issue.create"] = 35,
        ["effect:git.issue.comment"] = 35,
        ["effect:git.issue.labels.set"] = 35,
        ["effect:git.issue.labels.remove"] = 35,
        // 40-1 AC7 — runner scaffold install (branch + commit + PR, never a direct push).
        ["effect:git.runner.install"] = 35,
        // project-setup — the bootstrap PR (config + runner set), at the runner install's level.
        ["effect:git.project-setup.bootstrap"] = 35,
        // pr-review-feedback — reply in (and resolve) a review thread on Tamma's own PR.
        ["effect:git.pull-request.review-reply"] = 35,
        // ── Level 40 — approve PRs / routine docs (28) ──
        // 31-13 — PR review output sits in the "Approve PRs" zone.
        ["effect:git.pull-request.review-comment"] = 40,
        ["agent-action:code-review"] = 40,
        ["agent-action:code-review-architecture"] = 40,
        ["agent-action:code-review-coverage"] = 40,
        ["agent-action:code-review-security"] = 40,
        ["agent-action:mentor-feedback"] = 40,
        ["agent-action:plan-review"] = 40,
        ["agent-action:plan-review-security"] = 40,
        ["agent-action:review-acceptance"] = 40,
        ["agent-action:review-compliance"] = 40,
        ["agent-action:review-design"] = 40,
        ["agent-action:review-docs"] = 40,
        ["agent-action:review-prose"] = 40,
        ["agent-action:review-diff"] = 40, // Story 41-17A — a review, with its peers
        ["agent-action:review-feasibility"] = 40,
        ["agent-action:review-operability"] = 40,
        ["agent-action:review-scope"] = 40,
        ["agent-action:review-testability"] = 40,
        ["agent-action:self-review"] = 40,
        ["agent-action:verify-acceptance"] = 40,
        ["document-type:ambiguity-assessment"] = 40,
        ["document-type:backlog-ordering"] = 40,
        ["document-type:clarification"] = 40,
        ["document-type:decomposition"] = 40,
        ["document-type:diagnosis"] = 40,
        ["document-type:findings"] = 40,
        ["document-type:prose"] = 40,
        ["document-type:test-plan"] = 40,
        ["document-type:test-spec"] = 40,
        ["document-type:triage-decision"] = 40,
        // ── Level 45 — approve binding docs (6) ──
        ["document-type:acceptance-criteria"] = 45,
        ["document-type:design"] = 45,
        ["document-type:plan"] = 45,
        ["document-type:review"] = 45,
        ["document-type:threat-model"] = 45,
        ["document-type:ux-spec"] = 45,
        // ── Level 50 — bypass PR checks / workflow control (3) ──
        ["agent-action:configure-cicd"] = 50,
        // 43-12 — the reserved checks-bypass key (no performer in the tree yet).
        ["effect:git.checks.bypass"] = 50,
        // Story 39-17 — orchestrator workflow control (inspect/dispatch/resume/cancel).
        ["tool:workflow_control"] = 50,
        // ── Level 55 — merge to dev (1) — 43-12 per-target merge split ──
        ["effect:git.merge.dev"] = 55,
        // ── Level 60 — merge to qa (1) — 43-12 ──
        ["effect:git.merge.qa"] = 60,
        // ── Level 65 — merge to main (1) — 43-12 (was the coarse git.pull-request.merge) ──
        ["effect:git.merge.main"] = 65,
        // ── Level 70 — deploy dev (1) — 43-12; the dev pipeline stage ──
        ["effect:deploy.dev"] = 70,
        // ── Level 75 — external messages (3) + deploy qa (1, 43-12; RESERVED: no qa pipeline stage) ──
        ["effect:engine.channel-outbox.enqueue"] = 75,
        ["effect:notify.email.send"] = 75,
        ["effect:notify.slack.queue"] = 75,
        ["effect:deploy.qa"] = 75,
        // ── Level 80 — unbounded execution (4) ──
        ["effect:agent-dispatch.run"] = 80,
        ["effect:mcp.tool.invoke"] = 80,
        ["effect:process.spawn"] = 80,
        ["tool:shell_execute"] = 80,
        // server-access (2026-12-02): opening a server shell, and the agent run that uses it — 80.
        ["effect:shell.open"] = 80,
        ["agent-action:access-server"] = 80,
        // ── Level 85 — deploy staging (1, 43-12) — the staging pipeline stage. git.webhook.register (85) LEFT this
        //    table on 2026-08-08 (Epic 31 P4 M3): it went live as provisioning
        //    MACHINERY (its first caller is the server-initiated
        //    WebhookRegistrationService, per the row's own 43-12 note), and
        //    machinery rows are off the dial. ──
        ["effect:deploy.staging"] = 85,
        // ── Level 90 — deploy prod (2) — 43-12 (was the coarse deploy.promote-prod) —
        //    plus manage-secrets read (1) — 42-10 ──
        ["agent-action:deploy"] = 90,
        ["effect:deploy.prod"] = 90,
        // hosting (2026-12-02): the hosting flow's start gate — 90, like deploy.prod. A person
        // always approves the change; the key can only refuse.
        ["effect:hosting.change"] = 90,
        // 42-10 — an LLM reading a secret VALUE into model context (43-11 Amendment 4:
        // "secret read is ONE action at 90", manage-secrets zone).
        ["effect:secret.read"] = 90,
        // user-data-access (2026-12-02): the agent run that uses approved access to real user data — 90.
        ["agent-action:access-user-data"] = 90,
        // ── Level 95 — delete / rollback / hard deletes (6) ──
        ["agent-action:rollback"] = 95,
        ["document-type:sprint-plan"] = 95,
        ["effect:deploy.rollback"] = 95,
        // prod-logging-setup: deploying a new production logging setup changes hosting and cost (production zone).
        ["effect:observability.setup"] = 90,
        ["effect:git.branch.delete"] = 95,
        ["effect:tracker.project.delete"] = 95,
        ["effect:tracker.work-item.delete"] = 95,
        ["effect:tracker.iteration.delete"] = 95,
        // ── Level 100 — override a security scan block (1) ──
        // Reserved (no performer in the tree): the issue cycle stops at a blocked scan.
        ["effect:security.scan.override"] = 100,
        // user-data-access (2026-12-02): real user data. The flow always waits for a person; the key can only refuse.
        ["effect:user-data.access"] = 100,
        // The runner agent switches plan mode, or runs a skill or slash command Tamma cannot
        // read (Desktop: 101, always a person; no shipped SaaS action is, 43-11 M6).
        ["effect:agent.mode.switch"] = 100,
        ["effect:shell.opaque"] = 100,
        // The runner agent asks the person a question (Desktop: 101); the dial never answers it.
        ["effect:agent.ask.person"] = 100,
        // A file write to an agent's permissions or config (Desktop: 101, locked).
        ["effect:fs.write.agent-permissions"] = 100,
        // The shell reader's gradings (Desktop's tamma-shell-reader). Floors only: a reading's own
        // level decides, and Desktop's 101 is applied at run time. shell.run's level is the reader's.
        ["effect:shell.run"] = 5,
        ["effect:shell.invalid"] = 100,
        ["effect:shell.oversize"] = 100,
        ["effect:fs.read.outside"] = 90,
        // ── db flow (12) — read is 10; writes and migrations rise with the environment
        //    (dev 60, qa 65, staging 85, prod 95). The flow's agent actions sit with their
        //    peers: query-data 40, write-migration 25, review-migration 40. ──
        ["agent-action:query-data"] = 40,
        ["agent-action:write-migration"] = 25,
        ["agent-action:review-migration"] = 40,
        ["effect:db.read"] = 10,
        ["effect:db.write.dev"] = 60,
        ["effect:db.migrate.dev"] = 60,
        ["effect:db.write.qa"] = 65,
        ["effect:db.migrate.qa"] = 65,
        ["effect:db.write.staging"] = 85,
        ["effect:db.migrate.staging"] = 85,
        ["effect:db.write.prod"] = 95,
        ["effect:db.migrate.prod"] = 95,
    };

    [TestCase(true, ShellExecutionProfile.SandboxedLevel)]
    [TestCase(false, ShellExecutionProfile.UnsandboxedLevel)]
    public void ShellAndProcessSpawn_ShippedLevel_IsProfileDependent(bool sandboxed, int expected)
    {
        // Story 42-10 (AC3, D9) — both profile arms in ONE run via the
        // BuildDescriptors(int) seam (the static catalog freezes at the shipped
        // 80 in a test process, so the sandboxed 40 arm cannot be read from it).
        var descriptors = ActionCatalog.BuildDescriptors(
            sandboxed ? ShellExecutionProfile.SandboxedLevel : ShellExecutionProfile.UnsandboxedLevel);

        int LevelOf(string wire) =>
            descriptors.Single(d => d.Key.ToWire() == wire).DefaultMinAutonomy;

        LevelOf("tool:shell_execute").Should().Be(expected);
        LevelOf("effect:process.spawn").Should().Be(expected,
            "process.spawn shares the shell executor, so it earns the same profile-dependent level");
    }

    [Test]
    public void LevelTable_PinsTheShippedUnsandboxedShellLevel()
    {
        // The static LevelTable above pins the SHIPPED (unsandboxed) 80 for the two
        // shell rows — the sandboxed 40 arm is a deployment opt-in, exercised by the
        // parameterized test above, never the frozen shipped catalog.
        LevelTable["tool:shell_execute"].Should().Be(ShellExecutionProfile.UnsandboxedLevel);
        LevelTable["effect:process.spawn"].Should().Be(ShellExecutionProfile.UnsandboxedLevel);
    }

    [Test]
    public void EveryDialAction_HasItsAssignedLevel()
    {
        var actual = DialRows.ToDictionary(d => d.Key.ToWire(), d => d.DefaultMinAutonomy);

        var missing = LevelTable.Keys.Except(actual.Keys).ToList();
        var extra = actual.Keys.Except(LevelTable.Keys).ToList();
        var mismatched = LevelTable
            .Where(kv => actual.TryGetValue(kv.Key, out var v) && v != kv.Value)
            .Select(kv => $"{kv.Key}: table={kv.Value} catalog={actual[kv.Key]}")
            .ToList();

        missing.Should().BeEmpty("keys in the table with no catalog dial row");
        extra.Should().BeEmpty("catalog dial rows absent from the table");
        mismatched.Should().BeEmpty("a level moved without updating BOTH the descriptor and this table");
        actual.Should().HaveCount(243, "243 = 238 + implement-hosting, update-dependencies, revert-change, quarantine-test (25) and diagnose-ci-failure (5); 238 = 237 + agent-action:review-diff (40) (Story 41-17A); 237 = 233 + the shell reader's shell.run (5), shell.invalid (100), shell.oversize (100), fs.read.outside (90); 233 = 232 + effect:agent.ask.person (100) (the runner agent's question); 232 = 231 + effect:fs.write.agent-permissions (100); 231 = 225 + the runner agent's six Claude Code tool actions (agent.analyze 5, web.search 15, web.fetch 30, agent.delegate 35, agent.mode.switch 100, shell.opaque 100); 225 = 224 + agent-action:review-prose (40) (prompt audit 2026-12); 224 = 223 + agent-action:verify-change (30) (desktop-coding); 223 = 221 + effect:git.project-setup.bootstrap (35) + agent-action:check-project-setup (5) (project-setup); 221 = 219 + effect:hosting.change (90) + agent-action:check-hosting (5) (hosting); 219 = 215 + effect:shell.open (80) + agent-action:access-server (80) + agent-action:access-user-data (90) + effect:user-data.access (100) (access flows); 215 = 212 + agent-action:add-observability + agent-action:plan-observability + effect:observability.setup (logging flows); 212 = 200 + the 12 db flow dial rows (3 agent actions + 9 db keys); 200 = 198 + agent-action:collect-telemetry (5) + agent-action:generate-test-data (25) (debug flows); 198 = 198 − effect:deploy.uat + effect:git.pull-request.review-reply; before these changes, 198 = 196 + agent-action:resolve-conflicts + effect:git.pull-request.sync-branch (branch-sync); 196 = 195 + effect:security.scan.override (reserved, level 100); 195 = 262 catalog rows − 67 machinery (Story 39-17: +9 orchestrator tools on the dial [8 read at level 5 + workflow_control at 50], +3 machinery rows [orchestrator.config.{set,delete} + orchestrator-agent-host]; Story 39-20: +11 access-admin machinery rows, dial count unchanged; was 186 = 250 − 64)");
    }

    [Test]
    public void MachineryRows_AreOffTheDial()
    {
        // The machinery rows are excluded from the dial by IsMachinery (43-13);
        // none appears in the level table, and none is a dial row here.
        // 45 → 47 (Epic 31 P4 M3, 2026-08-08): + effect:git.webhook.register
        // (RESERVED → live as provisioning machinery per its 43-12 note) and
        // + the startup webhook-registration pass (automation:*, machinery by
        // class).
        // 44 → 45 (Epic 31 P3, 2026-08-08): + the DG-5 CI completion poller
        // (automation:*, machinery by class).
        // 42 → 44 (Epic 31 P2): + the driver-cache invalidator + the
        // installation-bridge backfill (both automation:*, machinery by class).
        // 47 → 49 (2026-08-18: + AdlLoopWatchdogService and OrphanedCycleRecoveryService, the autonomous-loop watchdog and the orphaned-cycle sweeper — both IHostedService classes in Tamma.ElsaServer, machinery by class like every hosted service.) The dial-row count above stays 176:
        // 225 catalog rows − 49 machinery, both sides growing by two.
        // 49 → 50 (Story 40-3b, 2026-11-07: + AgentRunWaitReconciler (Tamma.Api), the agent-run wait reconciler — an IHostedService, so automation machinery like every hosted service.)
        // 50 → 51 (Story 43-6, 2026-11-07: + effect:governance.policy.group-enforce.set, the machinery member PUT /api/actions/policy/groups/{group}/enforce is bound to — machinery, so the dial-row count stays 177).
        // 51 → 53 (Story 43-18: + effect:governance.action-level.{set,delete}, machinery members for PUT/DELETE /api/admin/actions/levels/{ns}/{key} — dial-row count stays 177).
        // 53 → 64 (Story 39-20: + effect:access.{team,repo}.*, machinery members for tenant-admin team & repo-access routes — dial-row count stays 186).
        // 64 → 67 (Story 39-17: + effect:orchestrator.config.{set,delete} + automation:orchestrator-agent-host — machinery).
        // 67 → 69 (Story 35-3: + platform-task:billing.{meter_flush,usage_reconcile} — machinery).
        // 69 → 70 (Story 35-8: + platform-task:billing.dunning.advance — machinery).
        // 70 → 71 (Story 34-10: + effect:pricing.backfill.run — machinery).
        // 76 → 77 (2026-12-01: + automation:desktop-cell-retention-service, Desktop-pool run retention — machinery).
        // 77 → 78 (release: + effect:release.run.start — machinery).
        // 78 → 79 (db flow: + effect:db.approval.resume — machinery).
        // 79 → 80 (access flows: + effect:access.request.decide — machinery).
        // 80 → 81 (+ effect:workflow.tenant.start — machinery).
        // 81 → 83 (project-setup: + effect:project.setup.{start,conventions} — machinery).
        // 83 → 84 (2026-12-04: + automation:live-connection-guard, closes the live connections of deactivated accounts — machinery).
        // 84 → 85 (+ effect:governance.approval-memory.remove — machinery).
        // 85 → 86 (+ effect:agent_run.rerun — machinery).
        // 86 → 87 (+ effect:runner.channel.open — machinery).
        // 93 → 94 (2026-12-14: + automation:brain-cell-parked-run-service, ends runs parked at a client step past the deadline — machinery).
        // 94 → 95 (emergency rollback, Story 41-31: + effect:rollback.approval.resume — machinery).
        // 95 → 96 (review of #758: + effect:engine.channel-outbox.acceptance-request — asking the Orchestrator for a decision is machinery).
        // 97 → 98 (2026-12-22: + automation:published-prompt-refresher).
        // 98 → 97 (2026-12-22: - automation:agent-seeder).
        // 97 → 98 (2026-12-26: + automation:brain-cell-overdue-timer-service — machinery).
        // 98 → 99 (2026-12-26: + automation:single-fire-scheduler — machinery).
        // 99 → 100 (2026-12-26: + automation:brain-cell-seat-erasure-maintenance-service — machinery).
        ActionCatalog.All.Count(d => d.IsMachinery).Should().Be(100);
        // + effect:onboarding.installation-settings.set, + effect:compliance.transcripts.policy.set (#440), + effect:account.self.erase, + the three #438 account self-service effects
        ActionCatalog.All.Where(d => d.IsMachinery).Select(d => d.Key.ToWire())
            .Should().OnlyContain(k => !LevelTable.ContainsKey(k));
    }

    [Test]
    public void RaisingTheDial_AutomatesStrictlyMore()
    {
        // THE load-bearing property (43-11 AC5): the dial demonstrably does
        // something. FALSE before the remap (every action was at Min → the set was
        // constant across [70,100]); true only after it.

        // Automated(default dial) is a STRICT subset of Automated(max):
        // a subset, AND strictly smaller.
        var atDefault = Automated(DefaultDial);
        var atMax = Automated(AutonomyDial.Max);
        atDefault.Should().BeSubsetOf(atMax);
        atDefault.Count.Should().BeLessThan(atMax.Count,
            "raising the dial from 70 to 100 automates strictly more (false before the remap)");

        // At Min nothing is automated; at Max the whole dial catalog is.
        Automated(AutonomyDial.Min).Should().BeEmpty("the lowest assigned level is 5, above Min=1");
        Automated(AutonomyDial.Max).Should().HaveCount(DialRows.Count, "at 100 everything automates");

        // Monotone: no dial position ever automates LESS than the one below it.
        var levels = AutonomyDial.ValidLevels().ToList();
        var growthPoints = 0;
        for (var i = 1; i < levels.Count; i++)
        {
            var lower = Automated(levels[i - 1]);
            var higher = Automated(levels[i]);
            lower.Should().BeSubsetOf(higher, $"dial {levels[i]} must not automate less than {levels[i - 1]}");
            if (higher.Count > lower.Count) growthPoints++;
        }

        // The number of dial positions at which the automated set STRICTLY grows —
        // one per distinct assigned level — is a coarse anti-collapse guard.
        growthPoints.Should().BeGreaterThanOrEqualTo(10,
            "collapsing the table back toward one value would drop this below 10");
    }

    [Test]
    public void LevelDistribution_IsNotCollapsedTowardOneValue()
    {
        // 43-11 AC3's coarse guard (replacing EveryOtherMember_DefaultsToMin): the
        // catalog uses many distinct levels and no single value dominates — a loud
        // failure if someone reverts the table toward one number while leaving the
        // levels in place.
        var byLevel = DialRows.GroupBy(d => d.DefaultMinAutonomy).ToList();
        byLevel.Count.Should().BeGreaterThanOrEqualTo(10, "at least 10 distinct dial levels");
        byLevel.Max(g => g.Count()).Should().BeLessThan((int)(DialRows.Count * 0.40),
            "no single level may cover more than 40% of the dial catalog");
    }

    // ── AC9 — the migration decision table (upward moves above the default dial) ──

    private enum MoveDecision { Accept, Rebase }

    private static readonly IReadOnlyDictionary<string, (MoveDecision Decision, string Reason)> UpwardMoveDecisions =
        new Dictionary<string, (MoveDecision, string)>
        {
            ["effect:notify.slack.queue"] = (MoveDecision.Accept, "external message leaves the deployment — honest gate at 75"),
            ["effect:notify.email.send"] = (MoveDecision.Accept, "a sent email cannot be unsent — honest gate at 75"),
            ["effect:engine.channel-outbox.enqueue"] = (MoveDecision.Accept, "enqueue becomes a sent message once the sweeper drains — same 75 as notify"),
            ["tool:shell_execute"] = (MoveDecision.Accept, "arbitrary shell holding the deployment's secrets (OQ1/Amendment-2D) — 80; a working autonomous run raises its dial or sandboxes"),
            ["effect:process.spawn"] = (MoveDecision.Accept, "same executor as shell_execute — 80"),
            ["effect:agent-dispatch.run"] = (MoveDecision.Accept, "external agent run, unbounded reach — 80"),
            ["effect:mcp.tool.invoke"] = (MoveDecision.Accept, "unbounded reach + no CI drift signal (2026-07-30 MCP decision survives in substance) — 80"),
            ["agent-action:deploy"] = (MoveDecision.Accept, "production/tenant, irreversibly — 90"),
            // access flows (2026-12-02).
            ["effect:shell.open"] = (MoveDecision.Accept, "a shell on a server, unbounded reach — 80; the access table still sends qa, staging and prod to a person"),
            ["agent-action:access-server"] = (MoveDecision.Accept, "the run that uses a server shell — same 80 as effect:shell.open"),
            ["agent-action:access-user-data"] = (MoveDecision.Accept, "the run that uses real user data — 90; the flow always waits for a person first"),
            ["effect:user-data.access"] = (MoveDecision.Accept, "real user data — top of the dial; the flow waits for a person whatever the dial"),
            ["effect:agent.mode.switch"] = (MoveDecision.Accept, "the runner agent enters or leaves plan mode — top of the dial (Desktop: always a person)"),
            ["effect:agent.ask.person"] = (MoveDecision.Accept, "the runner agent's question — a person answers it; the dial never does (Desktop: always a person)"),
            ["effect:fs.write.agent-permissions"] = (MoveDecision.Accept, "a file write to the hooks, permissions, subagents, skills or test command agents run unasked — top of the dial (Desktop: always a person, locked)"),
            ["effect:shell.invalid"] = (MoveDecision.Accept, "a shell command no shell accepts — top of the dial; a reading at Desktop's 101 is a person's at every dial"),
            ["effect:shell.oversize"] = (MoveDecision.Accept, "a shell command too large to read — top of the dial; a reading at Desktop's 101 is a person's at every dial"),
            ["effect:fs.read.outside"] = (MoveDecision.Accept, "a shell command reads outside the run — 90, as Desktop"),
            ["effect:shell.opaque"] = (MoveDecision.Accept, "a skill or slash command whose file's commands Tamma never sees — top of the dial (Desktop: always a person)"),
            ["effect:security.scan.override"] = (MoveDecision.Accept, "reserved, top of the dial — the issue cycle never performs it; a blocked security scan always goes to a person — 100"),
            // 43-12 — the coarse deploy.promote-prod split into per-env keys. Only the
            // envs ABOVE the default dial (70) carry a decision here: qa 75,
            // staging 85, prod 90 (dev 70 sits AT the default, not above it).
            ["effect:deploy.qa"] = (MoveDecision.Accept, "qa deploy — 75 (RESERVED: no qa pipeline stage exists yet)"),
            ["effect:deploy.staging"] = (MoveDecision.Accept, "staging stage transition — 85"),
            ["effect:deploy.prod"] = (MoveDecision.Accept, "production promotion — 90; the business-mode gate is untouched and joins by OR"),
            // effect:git.webhook.register LEFT this table 2026-08-08 (Epic 31 P4
            // M3): live as provisioning MACHINERY (off the dial), so it no longer
            // "moves up" — staleness would fail this row if kept.
            // 42-10 — an LLM reading a secret value into model context (manage-secrets zone).
            ["effect:secret.read"] = (MoveDecision.Accept, "a secret value in a model transcript can leak, and cannot be un-read — 90"),
            ["agent-action:rollback"] = (MoveDecision.Accept, "production rollback — 95"),
            ["effect:deploy.rollback"] = (MoveDecision.Accept, "production rollback branch — 95"),
            ["effect:observability.setup"] = (MoveDecision.Accept, "prod-logging-setup's deploy gate — 90, the production zone: it changes production hosting and cost"),
            ["effect:hosting.change"] = (MoveDecision.Accept, "hosting and config changes — 90, like deploy.prod; the flow still waits for a person whatever the dial"),
            ["effect:git.branch.delete"] = (MoveDecision.Accept, "destroys something outside the deployment — 95"),
            ["effect:tracker.project.delete"] = (MoveDecision.Accept, "irreversible destroy of user work — 95"),
            ["effect:tracker.work-item.delete"] = (MoveDecision.Accept, "irreversible destroy of user work — 95"),
            ["effect:tracker.iteration.delete"] = (MoveDecision.Accept, "irreversible destroy of an iteration record and detachment of its sprint commitments — 95"),
            // db flow: staging and prod database writes and migrations.
            ["effect:db.write.staging"] = (MoveDecision.Accept, "a staging data change cannot be undone by Tamma — 85, like the staging deploy"),
            ["effect:db.migrate.staging"] = (MoveDecision.Accept, "a staging schema change cannot be undone by Tamma — 85, like the staging deploy"),
            ["effect:db.write.prod"] = (MoveDecision.Accept, "a production data change is irreversible — 95, like a production rollback"),
            ["effect:db.migrate.prod"] = (MoveDecision.Accept, "a production schema change is irreversible — 95, like a production rollback"),
            ["document-type:sprint-plan"] = (MoveDecision.Rebase, "product owner 2026-08-03: sprint-plan acceptance is 95 — never orchestrator-approved below a near-max dial"),
        };

    [Test]
    public void NoUpwardMove_IsUndecided()
    {
        // 43-11 AC9 (ContractBindingTests ratchet): every dial action whose level
        // exceeds the shipped default dial must carry a recorded ACCEPT/REBASE; a
        // row naming an action that no longer moves up is stale and fails.
        var actualUpward = DialRows
            .Where(d => d.DefaultMinAutonomy > DefaultDial)
            .Select(d => d.Key.ToWire())
            .ToHashSet();

        actualUpward.Should().BeEquivalentTo(UpwardMoveDecisions.Keys,
            "every action above the default dial (70) must have a decision, and no decision may be stale");
    }

    // ── 43-16 AC7 — the acceptance day-one-loosening decisions (the three
    //    formerly human-pinned document types) ──

    private static readonly IReadOnlyDictionary<string, (MoveDecision Decision, string Signer, string Reason)>
        AcceptanceDayOneLooseningDecisions = new Dictionary<string, (MoveDecision, string, string)>
        {
            ["document-type:design"] = (MoveDecision.Accept, "product owner 2026-08-03",
                "45 automates design acceptance at dial ≥45 (loosens at the default 70) — resolved-by-default, the zone model's answer"),
            ["document-type:threat-model"] = (MoveDecision.Accept, "product owner 2026-08-03",
                "45 automates threat-model acceptance at dial ≥45 (loosens at the default 70) — resolved-by-default"),
            ["document-type:sprint-plan"] = (MoveDecision.Rebase, "product owner 2026-08-03",
                "rebased to 95 (above the default 70) — sprint acceptance stays human until a near-max dial"),
        };

    [Test]
    public void AcceptanceDayOneLoosening_IsDecided_AndNotStale()
    {
        // 43-16 AC7 / D4: the three formerly-human-pinned document types each carry
        // a signed ACCEPT (level ≤ default dial — the loosening is intended) or
        // REBASE (level > default dial — day-one behaviour preserved). A missing,
        // undecided, or stale row fails the build.
        var formerlyHumanPinned = new[]
        {
            "document-type:design", "document-type:sprint-plan", "document-type:threat-model",
        };
        AcceptanceDayOneLooseningDecisions.Keys.Should().BeEquivalentTo(formerlyHumanPinned);

        foreach (var (key, (decision, signer, _)) in AcceptanceDayOneLooseningDecisions)
        {
            signer.Should().NotBeNullOrWhiteSpace("an undecided row has no signer");
            var level = ActionCatalog.Get(ActionKey.Parse(key)).DefaultMinAutonomy;
            AutonomyDial.IsValidLevel(level).Should().BeTrue($"{key} must sit at a valid level");
            if (decision == MoveDecision.Accept)
                level.Should().BeLessThanOrEqualTo(DefaultDial,
                    $"{key} is ACCEPT — it must automate at the default dial (level ≤ {DefaultDial})");
            else
                level.Should().BeGreaterThan(DefaultDial,
                    $"{key} is REBASE — its level must be above the default dial ({DefaultDial})");
        }
    }
}
