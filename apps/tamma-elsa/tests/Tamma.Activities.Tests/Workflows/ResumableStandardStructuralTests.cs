using System.Reflection;
using Elsa.Workflows;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.Activities.Resume;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 39-10 (AC2/AC3, Design Decision D5) — the RESUMABLE-BY-DESIGN build gate.
/// Enumerates every concrete <see cref="WorkflowBase"/> subclass in the
/// <c>Tamma.ElsaServer</c> assembly (the <c>TaxonomyDriftBuildTests</c> discovery
/// anchor) and fails — NAMING the workflow — unless it declares its resume behaviour
/// or is on the justified, ratchet-style <see cref="LegacyResumeAllowlist"/>.
///
/// <para>Clauses: (a) <c>[ResumeBehavior]</c> XOR an allowlist entry (stale entries
/// fail); (b) a <c>BookmarkSuspend</c>/<c>Both</c> workflow's built graph contains a
/// node whose type is in BOTH its declaration's <c>SuspendActivities</c> AND
/// <see cref="LifecycleBookmarks.CanonicalSuspendActivities"/> — and, inversely, a
/// canonical suspend node in an undeclared workflow fails (declaration honesty);
/// (c) a <c>LatestStateReEntry</c>/<c>Both</c> workflow's graph contains a
/// <see cref="ComputeReEntryPositionActivity"/> node (the descriptor wiring, not
/// hand-rolled guards). <see cref="DocumentLifecycleWorkflow"/> declares <c>Both</c>
/// from day one and is NEVER allowlisted — so AC2 is proven on a real workflow.</para>
///
/// <para>The allowlist is seeded with every current legacy workflow + a one-line
/// justification + the migration story that burns it down (39-12..39-15). Entries may
/// only be REMOVED — the day a workflow starts declaring, its stale entry fails the
/// build (the <c>KnownContractViolations</c> ratchet discipline).</para>
/// </summary>
[TestFixture]
public class ResumableStandardStructuralTests
{
    /// <summary>
    /// Every legacy workflow not yet migrated onto the resumable-by-design standard,
    /// with a justification + the burn-down story. RATCHET: entries may only be
    /// removed; a workflow that starts declaring <c>[ResumeBehavior]</c> makes its
    /// entry stale and fails the build until the entry is deleted.
    /// <see cref="DocumentLifecycleWorkflow"/> is deliberately ABSENT (it declares Both).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LegacyResumeAllowlist =
        new Dictionary<string, string>
        {
            ["AdlOrchestratorWorkflow"] = "ADL orchestration composite; delegates to sub-workflows, no own lifecycle suspend/re-entry (burn-down: 39-13+).",
            ["AssessmentWorkflow"] = "assessment intake producer, no suspend gate yet (burn-down: 39-14+).",
            ["BlockerDiagnosisWorkflow"] = "diagnosis leaf, runs to completion (burn-down: 39-14+).",
            ["BranchCreationWorkflow"] = "git side-effect leaf, no suspend/re-entry (burn-down: 39-15+).",
            ["CiWithDebugRetryWorkflow"] = "CI retry loop, no human suspend gate (burn-down: 39-15+).",
            ["CleanUpFailedTenantWorkflow"] = "platform tenant-cleanup saga, no document lifecycle (burn-down: n/a — platform, revisit 39-15+).",
            ["CodeReviewWorkflow"] = "code-review leaf, runs to completion (burn-down: 39-14+).",
            ["ContextGatheringWorkflow"] = "context-scan producer, no suspend gate (burn-down: 39-12+).",
            // Story 40-8 D7 — deliberately allowlisted, NOT undeclared-by-omission: clause (c)
            // of this gate requires the document-coupled ComputeReEntryPositionActivity for any
            // LatestStateReEntry declaration, which this non-document workflow cannot honestly
            // wire until 40-4 AC10's CanonicalReEntryActivities registry seam lands. The
            // idempotency SUBSTANCE ships regardless (platform-side title dedupe — a crash
            // re-run never double-creates; pinned by CreateIssuesActivityTests).
            ["CreateIssuesWorkflow"] = "issue-create side-effect leaf; idempotent re-run via platform dedupe (40-8 D3); declares LatestStateReEntry the moment 40-4's clause-(c) registry seam lands.",
            ["TriageAmbiguityWorkflow"] = "thin triage composite over ambiguity-scoring + clarifying-questions; the children own their suspend/re-entry, and triage-item-cycle re-enters from accepted documents (burn-down: with 40-4's registry seam).",
            ["SplitParentAcceptanceWorkflow"] = "thin composite over final-acceptance (which declares its own suspend) + update-issue-status; a crashed run is re-selected by intake while tamma:split stays and no tamma:needs-human/error is set (burn-down: with 40-4's registry seam).",
            ["TriageSplitWorkflow"] = "thin triage composite over issue-decomposition + create-issues; re-run is idempotent via create-issues title dedupe (burn-down: with 40-4's registry seam).",
            ["CreateTenantWorkflow"] = "platform provisioning saga, no document lifecycle (burn-down: n/a — platform).",
            // DebuggingWorkflow burned down in Story 39-15 — it now declares
            // [ResumeBehavior(LatestStateReEntry)] with the ComputeReEntryPositionActivity gate
            // (its diagnosis step is a debug-diagnosis document-lifecycle binding; the child lifecycle
            // owns the accept-gate bookmark this workflow awaits).
            ["BranchCleanupWorkflow"] = "scheduled branch cleanup, fixed rules, runs to completion, no document lifecycle (burn-down: n/a — platform).",
            ["DeleteTenantWorkflow"] = "platform deprovisioning saga, no document lifecycle (burn-down: n/a — platform).",
            ["DeploymentPipelineWorkflow"] = "deploy pipeline, no document-decision suspend (burn-down: 39-15+).",
            ["DesignDeliveryWorkflow"] = "39-13 pre-ACCEPT delivery leaf (emit GENERATED/DELIVERED + deliver), runs to completion, no suspend/re-entry (burn-down: n/a — delivery leaf).",
            ["DocumentReviewWorkflow"] = "39-7 review producer sub-workflow, runs to completion (burn-down: 39-12+).",
            ["HourlyAnalyticsRollupWorkflow"] = "scheduled analytics rollup, no document lifecycle (burn-down: n/a — platform).",
            ["IssueTriageWorkflow"] = "triage orchestration composite, delegates to sub-workflows (burn-down: 39-14+).",
            ["LlmCallWorkflow"] = "the mediated llm-call leaf, runs to completion, holds no suspend gate (burn-down: n/a — infra leaf).",
            ["MentorshipWorkflow"] = "mentoring leaf, runs to completion (burn-down: 39-14+).",
            ["MergeApprovalWorkflow"] = "legacy merge-approval bookmark-suspend gate (not yet on the canonical builder; retired by a 39-13+ migration).",
            ["MergeWorkflow"] = "merge side-effect workflow, no document lifecycle (burn-down: 39-15+).",
            ["PanelReviewWorkflow"] = "39-7 panel-review router, delegates to reviewer sub-workflows (burn-down: 39-12+).",
            // PlanGenerationWorkflow + PlanReviewWorkflow burned down in Story 39-14 — both now
            // declare [ResumeBehavior(LatestStateReEntry)] with the ComputeReEntryPositionActivity gate.
            ["PullRequestWorkflow"] = "PR side-effect workflow, no suspend gate (burn-down: 39-15+).",
            ["RotateSecretWorkflow"] = "platform secret-rotation saga, no document lifecycle (burn-down: n/a — platform).",
            // SingleIssueCycleWorkflow burned down in Story 40-2 (BookmarkSuspend) and declares Both
            // since Story 40-5 — WaitForAgentRunActivity suspend + ComputeTaskResumeIndexActivity re-entry.
            ["SingleReviewerWorkflow"] = "39-7 single-reviewer producer, runs to completion (burn-down: 39-12+).",
            // TaskCreationWorkflow burned down in Story 39-15 — it now declares
            // [ResumeBehavior(LatestStateReEntry)] with the ComputeReEntryPositionActivity gate
            // (rebuilt as a document-lifecycle binding producing a typed task-breakdown Plan).
            ["TaskReviewWorkflow"] = "task-review panel, runs to completion (burn-down: 39-13+).",
            ["TddWithDebugRetryWorkflow"] = "TDD retry loop, no human suspend gate (burn-down: 39-15+).",
            ["TechDebtTriageWorkflow"] = "41-11 sweep: marks each debt issue tamma:triaging and starts its item run without waiting; holds no document, a re-run skips marked or triaged issues by label, and each item run declares its own re-entry (burn-down: when a label-state re-entry node joins the registry).",
            ["TddWorkflow"] = "TDD cycle composite, delegates to sub-workflows (burn-down: 39-15+).",
            // TestCaseCreationWorkflow burned down in Story 39-15 — it now declares
            // [ResumeBehavior(LatestStateReEntry)] with the ComputeReEntryPositionActivity gate
            // (rebuilt as a document-lifecycle binding producing a typed TestSpec that consumes the Plan).
            // TestingWorkflow declares BookmarkSuspend since its auto-fix became a runner run
            // (WaitForAgentRunActivity) that commits to the PR branch.
            // TriageContextGatheringWorkflow + TriagePODecisionWorkflow + TriageItemCycleWorkflow
            // burned down in Story 39-15 — all now declare [ResumeBehavior(LatestStateReEntry)] with
            // the ComputeReEntryPositionActivity gate (the context + PO stages are document-lifecycle
            // bindings; the cycle re-enters on the item's accepted triage-decision with an
            // apply-idempotence gate). TriagePanelReviewWorkflow was DELETED (its 4-role panel is the
            // lifecycle REVIEW stage now).
            ["UpdateIssueStatusWorkflow"] = "issue-status side-effect leaf, no suspend/re-entry (burn-down: 39-15+).",
            ["StatusAnswerWorkflow"] = "D15-26 read-only live status-answer query; runs to completion with zero human-wait bookmarks (agent.ask.person is forbidden) and produces no document.",
        };

    private static IReadOnlyList<Type> ConcreteWorkflows() =>
        typeof(LlmCallWorkflow).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(WorkflowBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name)
            .ToList();

    private static ResumeBehaviorAttribute? Declaration(Type workflow)
        => workflow.GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);

    // ── (a) declare-or-allowlist, ratchet ──────────────────────────────

    [Test]
    public void EveryWorkflow_DeclaresResumeBehavior_XorIsAllowlisted()
    {
        var violations = new List<string>();

        foreach (var type in ConcreteWorkflows())
        {
            var declares = Declaration(type) is not null;
            var allowlisted = LegacyResumeAllowlist.ContainsKey(type.Name);

            if (declares && allowlisted)
                violations.Add(
                    $"  {type.Name}: declares [ResumeBehavior] AND is in LegacyResumeAllowlist — " +
                    "delete its allowlist entry (the ratchet only turns one way).");
            else if (!declares && !allowlisted)
                violations.Add(
                    $"  {type.Name}: neither declares [ResumeBehavior] nor is in LegacyResumeAllowlist — " +
                    "add a [ResumeBehavior(...)] declaration (the resumable-by-design standard) or " +
                    "allowlist it with a justification + burn-down story.");
        }

        violations.Should().BeEmpty(
            "every concrete workflow must EITHER declare [ResumeBehavior] or be justified-and-allowlisted " +
            "(exactly one):" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void LegacyResumeAllowlist_HasNoStaleEntries()
    {
        var concreteNames = ConcreteWorkflows().Select(t => t.Name).ToHashSet();

        var orphaned = LegacyResumeAllowlist.Keys
            .Where(name => !concreteNames.Contains(name))
            .Select(name => $"  {name}: allowlisted but no such concrete workflow — delete the entry.")
            .ToList();

        var nowDeclares = ConcreteWorkflows()
            .Where(t => Declaration(t) is not null && LegacyResumeAllowlist.ContainsKey(t.Name))
            .Select(t => $"  {t.Name}: now declares [ResumeBehavior] — delete its stale allowlist entry.")
            .ToList();

        orphaned.Concat(nowDeclares).ToList().Should().BeEmpty(
            "LegacyResumeAllowlist entries may only be REMOVED; stale entries fail the build:" +
            Environment.NewLine + string.Join(Environment.NewLine, orphaned.Concat(nowDeclares)));

        foreach (var (_, reason) in LegacyResumeAllowlist)
            reason.Should().NotBeNullOrWhiteSpace("every allowlist entry must carry a justification");
    }

    // ── (b) BookmarkSuspend/Both ⇒ canonical suspend node present ───────

    [Test]
    public void EveryBookmarkSuspendWorkflow_HasACanonicalSuspendNode()
    {
        var violations = new List<string>();

        foreach (var type in ConcreteWorkflows())
        {
            var decl = Declaration(type);
            if (decl is null || decl.Mode is not (ResumeMode.BookmarkSuspend or ResumeMode.Both))
                continue;

            if (decl.SuspendActivities.Length == 0)
            {
                violations.Add(
                    $"  {type.Name}: declares {decl.Mode} but names NO SuspendActivities — a bookmark-suspend " +
                    "workflow must declare the canonical gate type(s) it registers.");
                continue;
            }

            var canonical = decl.SuspendActivities
                .Where(t => LifecycleBookmarks.CanonicalSuspendActivities.ContainsKey(t))
                .ToHashSet();
            if (canonical.Count == 0)
            {
                violations.Add(
                    $"  {type.Name}: its declared SuspendActivities are none of them in " +
                    "LifecycleBookmarks.CanonicalSuspendActivities (a non-canonical bookmark builder).");
                continue;
            }

            var nodeTypes = BuiltGraphNodeTypes(type);
            if (!nodeTypes.Any(canonical.Contains))
                violations.Add(
                    $"  {type.Name}: declares a canonical suspend but its built graph contains no node of " +
                    $"type {{{string.Join(", ", canonical.Select(t => t.Name))}}}.");
        }

        violations.Should().BeEmpty(
            "every BookmarkSuspend/Both workflow must actually register a canonical suspend activity:" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    // ── (b-inverse) declaration honesty ────────────────────────────────

    [Test]
    public void CanonicalSuspendNode_AppearsOnlyInDeclaredWorkflows()
    {
        var violations = new List<string>();

        foreach (var type in ConcreteWorkflows())
        {
            var canonicalNodes = BuiltGraphNodeTypes(type)
                .Where(LifecycleBookmarks.CanonicalSuspendActivities.ContainsKey)
                .ToHashSet();
            if (canonicalNodes.Count == 0)
                continue;

            var decl = Declaration(type);
            if (decl is null || decl.Mode is not (ResumeMode.BookmarkSuspend or ResumeMode.Both))
            {
                violations.Add(
                    $"  {type.Name}: its graph contains canonical suspend node(s) " +
                    $"{{{string.Join(", ", canonicalNodes.Select(t => t.Name))}}} but it does not declare " +
                    "BookmarkSuspend/Both — declaration honesty violated.");
                continue;
            }

            var undeclared = canonicalNodes.Where(t => !decl.SuspendActivities.Contains(t)).ToList();
            if (undeclared.Count > 0)
                violations.Add(
                    $"  {type.Name}: registers canonical suspend node(s) " +
                    $"{{{string.Join(", ", undeclared.Select(t => t.Name))}}} not listed in its declaration's " +
                    "SuspendActivities.");
        }

        violations.Should().BeEmpty(
            "a canonical suspend activity may appear only in a workflow that DECLARES it (honesty):" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    // ── (c) LatestStateReEntry/Both ⇒ a registered re-entry node (Story 40-4 widened) ──

    [Test]
    public void EveryReEntryWorkflow_HasAComputeReEntryNode()
    {
        var violations = ClauseCViolations(ConcreteWorkflows());

        violations.Should().BeEmpty(
            "every LatestStateReEntry/Both workflow must wire a registered re-entry node:" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// Clause (c). Story 40-4 (AC10) widened it from one hardcoded type to the canonical
    /// re-entry registry: any registered node satisfies it (exact type identity, as before),
    /// and a workflow cannot nominate its own.
    /// </summary>
    private static List<string> ClauseCViolations(IEnumerable<Type> workflows)
    {
        var violations = new List<string>();
        foreach (var type in workflows)
        {
            var decl = Declaration(type);
            if (decl is null || decl.Mode is not (ResumeMode.LatestStateReEntry or ResumeMode.Both))
                continue;

            var nodeTypes = BuiltGraphNodeTypes(type);
            if (!nodeTypes.Any(CanonicalReEntryActivities.Registry.ContainsKey))
                violations.Add(
                    $"  {type.Name}: declares {decl.Mode} (crash re-entry) but its built graph contains none of the " +
                    $"registered re-entry nodes {{{RegisteredReEntryNames()}}} (CanonicalReEntryActivities).");
        }
        return violations;
    }

    private static string RegisteredReEntryNames()
        => string.Join(", ", CanonicalReEntryActivities.Registry.Keys.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));

    /// <summary>Story 40-4 (AC10) — the registry holds exactly the two sanctioned re-entry nodes.</summary>
    [Test]
    public void ReEntryRegistry_IsTheDocumentAndTaskNodes()
    {
        CanonicalReEntryActivities.Registry.Should().BeEquivalentTo(new Dictionary<Type, string>
        {
            [typeof(ComputeReEntryPositionActivity)] = "document-position",
            [typeof(ComputeTaskResumeIndexActivity)] = "task-index",
        });
    }

    /// <summary>
    /// Story 40-4 (AC10) — the clause still bites: a workflow declaring re-entry whose graph has
    /// neither registered node is reported by name, with the registered types listed.
    /// </summary>
    [Test]
    public void ClauseC_StillRejects_ADeclaringWorkflowWithNoRegisteredNode()
    {
        var violations = ClauseCViolations(new[] { typeof(ReEntryWithoutNodeFixture) });

        violations.Should().ContainSingle().Which.Should()
            .Contain(nameof(ReEntryWithoutNodeFixture))
            .And.Contain("ComputeReEntryPositionActivity, ComputeTaskResumeIndexActivity");
    }

    /// <summary>Story 40-4 (AC10) — the new task-loop node satisfies the clause on its own.</summary>
    [Test]
    public void ClauseC_Accepts_TheTaskResumeNode()
        => ClauseCViolations(new[] { typeof(BothWithTaskResumeNodeFixture) }).Should().BeEmpty();

    [ResumeBehavior(ResumeMode.LatestStateReEntry)]
    private sealed class ReEntryWithoutNodeFixture : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
            => builder.Root = new Elsa.Workflows.Activities.Sequence { Activities = { new Elsa.Workflows.Activities.WriteLine("no re-entry node") } };
    }

    [ResumeBehavior(ResumeMode.Both, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
    private sealed class BothWithTaskResumeNodeFixture : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
            => builder.Root = new Elsa.Workflows.Activities.Sequence { Activities = { new ComputeTaskResumeIndexActivity() } };
    }

    // ── Universal pin (Story 39-15 D7c) — every remaining allowlist entry is a NON-producer ──

    [Test]
    public void UniversalPin_EveryLegacyResumeAllowlistEntry_IsNonDocumentProducer()
    {
        // (c) — after the producer wave (39-12..39-15), NO workflow that dispatches a document-lifecycle
        // binding (a document producer) may remain on the legacy resume allowlist — every producer now
        // DECLARES [ResumeBehavior] and was removed from the allowlist. The allowlist's remaining entries
        // are all NON-document-producers (free-text feeds, side-effect leaves, platform sagas, and
        // orchestration composites that delegate to sub-workflows). The allowlist is therefore NOT empty
        // (the aspirational D7 "empty" is reached only when the non-producer residual is also migrated),
        // but it is HONEST: no un-migrated document producer hides in it. Documented in
        // .dev/findings/39-15-slice3-triage-migration.md.
        var producerBindingWorkflows = TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches()
            .Select(p => p.Workflow)
            .ToHashSet();

        var producersStillAllowlisted = LegacyResumeAllowlist.Keys
            .Where(producerBindingWorkflows.Contains)
            .OrderBy(w => w)
            .Select(w => $"  {w}: dispatches a document-lifecycle binding (a document producer) but is still " +
                          "on LegacyResumeAllowlist — it must DECLARE [ResumeBehavior] and be removed.")
            .ToList();

        producersStillAllowlisted.Should().BeEmpty(
            "no document producer may remain on the legacy resume allowlist (D7c):" +
            Environment.NewLine + string.Join(Environment.NewLine, producersStillAllowlisted));
    }

    // ── AC2 proven on a real workflow ──────────────────────────────────

    [Test]
    public void DocumentLifecycleWorkflow_DeclaresBoth_AndIsNotAllowlisted()
    {
        LegacyResumeAllowlist.Should().NotContainKey(nameof(DocumentLifecycleWorkflow),
            "the lifecycle declares its resume behaviour from day one — it is never allowlisted");

        var decl = Declaration(typeof(DocumentLifecycleWorkflow));
        decl.Should().NotBeNull("DocumentLifecycleWorkflow must carry a [ResumeBehavior] declaration (AC2)");
        decl!.Mode.Should().Be(ResumeMode.Both,
            "the lifecycle both suspends on the accept-gate bookmark AND re-enters after a crash");
        decl.SuspendActivities.Should().Contain(typeof(WaitForDocumentDecisionActivity),
            "its bookmark-suspend gate is the canonical WaitForDocumentDecisionActivity");
    }

    // ── Story 40-5 — the coding cycle declares Both and the gate proves it ──

    [Test]
    public void SingleIssueCycleWorkflow_DeclaresBoth_AndIsNotAllowlisted()
    {
        LegacyResumeAllowlist.Should().NotContainKey(nameof(SingleIssueCycleWorkflow));

        var decl = Declaration(typeof(SingleIssueCycleWorkflow));
        decl.Should().NotBeNull();
        decl!.Mode.Should().Be(ResumeMode.Both,
            "the cycle suspends on the agent-run bookmark (40-2) AND re-enters its task loop after a crash (40-4)");
        decl.SuspendActivities.Should().Equal(typeof(WaitForAgentRunActivity));

        var graph = BuiltGraphNodeTypes(typeof(SingleIssueCycleWorkflow));
        graph.Should().Contain(typeof(WaitForAgentRunActivity));
        graph.Should().Contain(typeof(ComputeTaskResumeIndexActivity));
    }

    /// <summary>
    /// Story 40-5 AC4 — both registries the cycle's verdict depends on, pinned here so losing
    /// either fails this story's test instead of quietly weakening the gate.
    /// </summary>
    [Test]
    public void SingleIssueCycleWorkflow_RegistryDependencies_ArePresent()
    {
        LifecycleBookmarks.CanonicalSuspendActivities.Should()
            .Contain(new KeyValuePair<Type, string>(typeof(WaitForAgentRunActivity), LifecycleBookmarks.AgentRunGate));
        CanonicalReEntryActivities.Registry.Should()
            .Contain(new KeyValuePair<Type, string>(typeof(ComputeTaskResumeIndexActivity), "task-index"));
    }

    // ── graph walk (shared with DocumentLifecycleWorkflowStructureTests style) ──

    private static HashSet<Type> BuiltGraphNodeTypes(Type workflowType)
    {
        var instance = (WorkflowBase)Activator.CreateInstance(workflowType)!;
        var builder = WorkflowTestHelper.BuildWorkflow(instance);
        var root = builder.Object.Root;

        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var types = new HashSet<Type>();
        var stack = new Stack<IActivity>();
        if (root is not null) stack.Push(root);

        while (stack.Count > 0)
        {
            var a = stack.Pop();
            if (a is null || !seen.Add(a)) continue;
            types.Add(a.GetType());
            foreach (var child in Children(a)) stack.Push(child);
        }
        return types;
    }

    private static IEnumerable<IActivity> Children(IActivity activity)
    {
        var type = activity.GetType();
        var members = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Cast<MemberInfo>()
            .Concat(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        foreach (var member in members)
        {
            object? value;
            try
            {
                value = member switch
                {
                    PropertyInfo p when p.CanRead && p.GetIndexParameters().Length == 0 => p.GetValue(activity),
                    FieldInfo f => f.GetValue(activity),
                    _ => null,
                };
            }
            catch { continue; }

            if (value is IActivity child) yield return child;
            else if (value is System.Collections.IEnumerable en and not string)
                foreach (var item in en) if (item is IActivity nested) yield return nested;
        }
    }
}
