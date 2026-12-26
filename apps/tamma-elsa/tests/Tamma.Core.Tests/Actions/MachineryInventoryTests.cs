using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// Story 43-13 AC4 — <b>machinery rows never consult the dial.</b> The
/// fixture below transcribes Story 43-11's machinery inventory (5 plumbing-only
/// effects + 29 <c>automation:*</c> + 8 <c>platform-task:*</c>) verbatim, and
/// doubles as the DRIFT PIN: a descriptor moving between the dial and machinery
/// sections without editing this list fails with the key named.
///
/// <para>The dial-1 leg deliberately does NOT wait for 43-11's dial widen:
/// <c>AcceptanceRules.Validate()</c> still rejects <c>&lt; 70</c>, but
/// <c>Validate()</c> is not on the pure-evaluator path, so the fixture
/// constructs <see cref="ResolvedAcceptanceRules"/> with <c>AutonomyLevel = 1</c>
/// directly — correct before and after 43-11 lands.</para>
/// </summary>
[TestFixture]
public class MachineryInventoryTests
{
    /// <summary>
    /// THE 42 — Story 43-11 "Machinery inventory (audited, never dial-gated)",
    /// transcribed 2026-08-03. Do not edit without a 43-11 amendment.
    /// AMENDED 2026-08-07 (Epic 31 P2): + automation:platform-driver-cache-
    /// invalidator (Story 31-2's designed cache-invalidation subscriber, built
    /// in P2) and + automation:github-installation-bridge-backfill (the seam-14
    /// registry-unification startup sweep) — 42 → 44; Epic 31 P3 (2026-08-08)
    /// + automation:ci-completion-poller (DG-5) — 44 → 45. All are background
    /// services with no human in the loop, the exact class this inventory
    /// exists for; neither is a new dial-gated capability.
    /// </summary>
    private static readonly string[] MachineryInventory =
    {
        // ── Effects fired only by plumbing (8) ─────────────────────────────
        "effect:secret.reveal",
        "effect:engine.events.append",
        "effect:engine.platform-events.append",
        "effect:engine.document.persist",
        "effect:engine.document.set-status",
        // Review of #758 (2026-12-15, Story 43-11 amendment): the acceptance-request write asks the
        // Orchestrator for a decision; it is not the decision. Under the general outbox level (75,
        // above the shipped 70) it refused every default tenant's acceptance request. Its route takes
        // no other message kind; the general outbox stays on the dial at 75.
        "effect:engine.channel-outbox.acceptance-request",
        // Epic 31 P4 M3 (2026-08-08): git.webhook.register RESERVED → LIVE.
        // Its first caller is provisioning plumbing (the server-initiated
        // WebhookRegistrationService at platform connect / single-user
        // startup), so per the catalog row's own 43-12 note it joins the
        // machinery inventory rather than binding an LLM route. The gated
        // decision is the human's connect action; the registration is the
        // deterministic write executing it, audited via GIT.WEBHOOK_REGISTER.*.
        "effect:git.webhook.register",
        // Story 43-6 (2026-11-07): the group-enforce policy write. A person
        // configuring the gate must not be gated by it (43-9 D17's /decide
        // circularity); the member exists only so the route can be bound.
        "effect:governance.policy.group-enforce.set",
        // Story 43-18: platform-scope shipped-level override writes. Same
        // governance-configuration circularity posture as group-enforce.set.
        "effect:governance.action-level.set",
        "effect:governance.action-level.delete",
        // Story 39-20: tenant-admin team & repo-access management writes.
        // Human-operated access-control administration is never dial-governed.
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
        // Story 39-17: principal orchestrator agent config writes (machinery).
        "effect:orchestrator.config.set",
        "effect:orchestrator.config.delete",
        // Story 34-10: admin pricing backfill re-run trigger (machinery).
        "effect:pricing.backfill.run",
        // release: start the release workflow on command (machinery).
        "effect:release.run.start",
        // access flows: answer an access request (machinery).
        "effect:access.request.decide",
        // db flow: resume a database step's human approval (machinery).
        "effect:db.approval.resume",
        // emergency rollback (Story 41-31): answer a rollback approval (machinery).
        "effect:rollback.approval.resume",
        // agent-run re-run: a person re-runs a run held after model_unavailable (machinery).
        "effect:agent_run.rerun",
        // project-setup: start setup, answer its conventions wait (machinery).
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

        // ── Background services — all 32 automation:* ─────────────────────
        "automation:action-catalog-startup-validator",
        "automation:governance-policy-snapshot-priming-service",
        "automation:provider-settings-store-priming-service",
        "automation:alert-rule-evaluator",
        "automation:audit-chain-checkpoint-scheduler",
        "automation:audit-projector",
        "automation:built-in-alert-rule-seeder",
        "automation:channel-outbox-sweeper",
        "automation:convention-store-seeder",
        "automation:engine-registry-heartbeat-service",
        "automation:entitlement-cache-invalidation-listener",
        "automation:hourly-analytics-rollup-scheduler",
        "automation:notification-dispatcher",
        "automation:platform-task-worker",
        "automation:pool-warmup-service",
        "automation:provider-session-cleanup-service",
        "automation:reveal-token-sweeper",
        "automation:task-queue-processor",
        "automation:tenant-scheduled-trigger-service",
        // 2026-08-18 — the autonomous-loop watchdog + the orphaned-cycle sweeper.
        "automation:adl-loop-watchdog-service",
        "automation:orphaned-cycle-recovery-service",
        "automation:tenant-status-invalidation-listener",
        "automation:workflow-seeder",
        "automation:workflow-sync-service",
        "automation:outbox-slack-sender",
        "automation:outbox-smtp-sender",
        "automation:retire-sweep",
        "automation:secret-auto-rotation-scheduler",
        "automation:tenant-cleanup-requested-trigger",
        "automation:tenant-delete-requested-trigger",
        "automation:platform-driver-cache-invalidator",
        "automation:github-installation-bridge-backfill",
        // Epic 31 P3 (2026-08-08, DG-5): the CI completion poller — a
        // background service with no human in the loop (44 → 45).
        "automation:ci-completion-poller",
        // Story 40-3b (2026-11-07): the agent-run wait reconciler — a background
        // service with no human in the loop (49 → 50).
        "automation:agent-run-wait-reconciler",
        // Story 39-17: per-tenant orchestrator agent host — background service, machinery by class.
        "automation:orchestrator-agent-host",
        // 2026-12-01: Desktop-pool run retention — deletes idle Desktop runs, no human in the loop.
        "automation:desktop-cell-retention-service",
        // 2026-12-04: closes the live connections of deactivated accounts, no human in the loop.
        "automation:live-connection-guard",
        // 2026-12-14: ends brain-cell runs parked at a client step past the deadline, no human in the loop.
        "automation:brain-cell-parked-run-service",
        // 2026-12-15 (review of #758, 43-11 Amendment 6): re-queues saved document decisions after a restart, no human in the loop.
        "automation:early-document-decision-sweep",
        // 2026-12-22: reads the signed prompt store, no human in the loop.
        "automation:published-prompt-refresher",
        // 2026-12-26: post-retention seat erasure cleanup and startup owner check, no human in the loop.
        "automation:brain-cell-seat-erasure-maintenance-service",

        // ── Task handlers — all 10 platform-task:* ─────────────────────────
        "platform-task:RETIRE_SECRET_VERSION",
        "platform-task:plan.activate_scheduled",
        "platform-task:billing.webhook.followup",
        "platform-task:billing.customer.create",
        "platform-task:billing.meter_flush",
        "platform-task:billing.usage_reconcile",
        "platform-task:billing.dunning.advance",
        "platform-task:provisioning.tenant",
        "platform-task:provisioning.tenant.v2",
        "platform-task:provisioning.tenant.deprovision",
        "platform-task:tenant.move",
    };

    private static readonly GovernancePrincipal User =
        GovernancePrincipal.ForUser(Guid.NewGuid());

    /// <summary>Rules at an arbitrary dial position, constructed DIRECTLY —
    /// bypassing <c>Validate()</c> is the point (dial 1 is below today's
    /// <see cref="AutonomyDial.Min"/> until 43-11 widens it).</summary>
    private static ResolvedAcceptanceRules RulesAtDial(int dial) => new(
        AcceptanceDefaults.Rules with { AutonomyLevel = dial },
        AcceptanceRulesSource.SystemDefault, 1, "base", DateTimeOffset.UtcNow);

    private static AutonomyDecision Evaluate(
        ActionKey key, int dial, GovernancePolicySnapshot? snapshot = null,
        CallerKind caller = CallerKind.Llm)
        => AutonomyGateEvaluator.Evaluate(
            new AutonomyQuery(key, User, Caller: caller),
            snapshot ?? GovernancePolicySnapshot.Empty,
            RulesAtDial(dial));

    /// <summary>The reason a machinery row terminates with. <c>effect:secret.reveal</c>
    /// is the ONE machinery row that is also <c>Enforceable = false</c>, and the
    /// not-enforceable carve-out (epic OQ2 — sited ABOVE the machinery
    /// short-circuit so its stronger under-degradation posture survives) answers
    /// first for it. Identical outcome, different reason string; pinned here so
    /// a reorder is a conscious change.</summary>
    private static string ExpectedTerminalReason(ActionDescriptor d) =>
        d.Enforceable
            ? AutonomyGateEvaluator.ReasonMachineryNotDialGoverned
            : AutonomyGateEvaluator.ReasonNotEnforceable;

    [Test]
    public void TheFixture_isExactlyTheMachineryFlaggedRows()
    {
        var flagged = ActionCatalog.All
            .Where(d => d.IsMachinery)
            .Select(d => d.Key.ToWire())
            .ToHashSet(StringComparer.Ordinal);
        var fixture = MachineryInventory.ToHashSet(StringComparer.Ordinal);

        MachineryInventory.Should().HaveCount(98, "76 after Story 47-8 removed the local-startup actor, + the Desktop-cell retention service (2026-12-01) = 77, + effect:release.run.start (release) = 78, + effect:db.approval.resume (db flow) = 79, + effect:access.request.decide (access flows) = 80, + effect:workflow.tenant.start = 81, + effect:project.setup.{start,conventions} (project-setup) = 83, + the live connection guard (2026-12-04) = 84, + effect:governance.approval-memory.remove = 85, + effect:agent_run.rerun = 86, + effect:runner.channel.open = 87, + effect:account.self.erase = 88, + effect:account.self.{profile.update,apikey.create,apikey.revoke} (#438) = 91, + effect:compliance.transcripts.policy.set (#440) = 92, + effect:onboarding.installation-settings.set = 93, + the brain-cell parked-run service (2026-12-14) = 94, + effect:rollback.approval.resume (emergency rollback, Story 41-31) = 95, + effect:engine.channel-outbox.acceptance-request (review of #758, 43-11 Amendment 5) = 96, + the early document-decision sweep (review of #758 round 3) = 97, + the prompt store refresher (2026-12-22) = 98, - the agent seeder (2026-12-22) = 97, + the seat erasure maintenance service (2026-12-26) = 98");
        MachineryInventory.Should().OnlyHaveUniqueItems();

        flagged.Except(fixture).Should().BeEmpty(
            "a row flagged IsMachinery that is not in 43-11's inventory is a "
            + "reclassification, which is a 43-11 amendment — not a code-only change");
        fixture.Except(flagged).Should().BeEmpty(
            "an inventory row without the IsMachinery flag would silently rejoin the dial");
    }

    [Test]
    public void EveryMachineryRow_DecidesIdenticallyAtDial1AndDial100()
    {
        foreach (var wire in MachineryInventory)
        {
            var descriptor = ActionCatalog.Get(ActionKey.Parse(wire));

            var atOne = Evaluate(descriptor.Key, dial: 1);
            var atHundred = Evaluate(descriptor.Key, dial: 100);

            atOne.Outcome.Should().Be(atHundred.Outcome,
                $"'{wire}' must decide identically at both dial extremes — a difference "
                + "means the dial is in the path");
            atOne.Reason.Should().Be(atHundred.Reason, wire);
            atOne.EffectiveMinAutonomy.Should().Be(atHundred.EffectiveMinAutonomy, wire);

            atOne.Outcome.Should().Be(AutonomyOutcome.Automated, wire);
            atOne.Reason.Should().Be(ExpectedTerminalReason(descriptor), wire);
            atOne.Enforced.Should().BeFalse(wire);
        }
    }

    [Test]
    public void AHostileLadder_CannotReachAMachineryRow()
    {
        // An AlwaysHuman ACTION row AND an AlwaysHuman platform ceiling on the
        // target — the most hostile ladder an admin can author. If any of it
        // reached the outcome, dial 1 would block. This is the "unreachable
        // through the dial resolver" proof.
        foreach (var wire in MachineryInventory)
        {
            var descriptor = ActionCatalog.Get(ActionKey.Parse(wire));
            var hostile = new ActionAssignmentValue(
                AutonomyDial.AlwaysHuman, Enforce: true, Enabled: null, AllowedRoles: null);
            var snapshot = GovernancePolicySnapshot.FromSuccessfulRead(
                platformActionRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal)
                {
                    [wire] = hostile,
                },
                platformGroupRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal)
                {
                    [descriptor.Group.ToWire()] = hostile,
                },
                principalActionRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal)
                {
                    [wire] = hostile,
                },
                principalGroupRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal));

            foreach (var dial in new[] { 1, 100 })
            {
                var decision = Evaluate(descriptor.Key, dial, snapshot);
                decision.Outcome.Should().Be(AutonomyOutcome.Automated,
                    $"'{wire}' at dial {dial}: an AlwaysHuman row on a machinery target is INERT "
                    + "(Story 43-13 — the recorded semantic change; enabled=false is the off-switch)");
                decision.Reason.Should().Be(ExpectedTerminalReason(descriptor), wire);
            }
        }
    }

    [Test]
    public void EnabledFalse_StillDeniesAMachineryRow()
    {
        // D4's placement pin, lever one: the short-circuit sits AT the dial
        // comparison, BELOW the enabled check — an admin's disable still bites.
        // (Implemented at the top of Evaluate instead, this goes red.)
        foreach (var wire in new[] { "automation:channel-outbox-sweeper", "effect:engine.events.append" })
        {
            var snapshot = GovernancePolicySnapshot.FromSuccessfulRead(
                platformActionRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal),
                platformGroupRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal),
                principalActionRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal)
                {
                    [wire] = new ActionAssignmentValue(null, null, Enabled: false, null),
                },
                principalGroupRows: new Dictionary<string, ActionAssignmentValue>(StringComparer.Ordinal));

            var decision = Evaluate(ActionKey.Parse(wire), dial: 100, snapshot);

            decision.Outcome.Should().Be(AutonomyOutcome.Denied,
                $"enabled=false is the admin's ONLY off-switch for '{wire}' once thresholds "
                + "are gone (43-11 M3 rule 3: orthogonal to the level)");
            decision.Reason.Should().Be(AutonomyGateEvaluator.ReasonDisabled, wire);
        }
    }

    [Test]
    public void Degradation_StillFailsClosedForMachinery()
    {
        // D4's placement pin, lever two: an unreadable policy table cannot
        // testify that no disable row exists, so machinery still fails closed
        // under F6 — the short-circuit must sit BELOW the degradation branch.
        var automation = Evaluate(
            ActionKey.Parse("automation:channel-outbox-sweeper"), dial: 100,
            GovernancePolicySnapshot.Unavailable);
        automation.Outcome.Should().Be(AutonomyOutcome.Denied,
            "a sweeper cannot wait for a person — deny, not escalate");
        automation.Reason.Should().Be(AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable);

        var plumbing = Evaluate(
            ActionKey.Parse("effect:engine.events.append"), dial: 100,
            GovernancePolicySnapshot.Unavailable);
        plumbing.Outcome.Should().Be(AutonomyOutcome.RequiresHuman,
            "the plumbing effects are escalatable, so fail-closed escalates");
        plumbing.Reason.Should().Be(AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable);
    }
}
