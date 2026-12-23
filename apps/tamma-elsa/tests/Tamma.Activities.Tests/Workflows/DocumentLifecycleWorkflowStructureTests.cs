using System.Reflection;
using Elsa.Expressions.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Core.Documents;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 39-6 — structural topology pins for <see cref="DocumentLifecycleWorkflow"/>
/// (Test Plan step 8). Covers AC1 (definition id / inputs), AC2 (stage graph),
/// AC5 (emit sites + constants), AC7 (structural half of the mediation invariant).
/// </summary>
[TestFixture]
public class DocumentLifecycleWorkflowStructureTests
{
    private static Flowchart Flowchart()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new DocumentLifecycleWorkflow());
        return WorkflowTestHelper.GetFlowchart(builder);
    }

    private static List<IActivity> AllActivities()
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<IActivity>();
        stack.Push(Flowchart());
        var result = new List<IActivity>();
        while (stack.Count > 0)
        {
            var a = stack.Pop();
            if (a is null || !seen.Add(a)) continue;
            result.Add(a);
            foreach (var child in Children(a)) stack.Push(child);
        }
        return result;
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

    // ── AC1 — definition id ────────────────────────────────────────────

    [Test]
    public void Workflow_BuildsWithoutError()
    {
        var act = () => WorkflowTestHelper.BuildWorkflow(new DocumentLifecycleWorkflow());
        act.Should().NotThrow();
    }

    [Test]
    public void Workflow_HasStableDefinitionId()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new DocumentLifecycleWorkflow());
        builder.Object.DefinitionId.Should().Be("document-lifecycle");
    }

    [Test]
    public void Workflow_ThreadsTenantId()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new DocumentLifecycleWorkflow());
        builder.Object.Variables.Any(v => v.Name == "TenantId")
            .Should().BeTrue("the lifecycle must thread TenantId onto every event + the gate bookmark");
    }

    [Test]
    public void Workflow_HasInitNode_ThatValidatesProducerSpec()
    {
        // The Init node is where DocumentLifecycleHelper.ValidateProducerSpec runs
        // fail-loud (D2). The allowlist cross-check (TaxonomyDriftBuildTests /
        // ContractBindingTests) depends on this node existing; ValidateProducerSpec's
        // behaviour is proved by DocumentLifecycleHelperTests.
        Flowchart().Activities.Should().Contain(a => a.Id == "Init");
    }

    // ── AC2 / AC7 — mediation invariant (exactly three llm-call dispatches) ──

    [Test]
    public void Workflow_HasExactlyThreeLlmCallDispatches_ProduceRepairRevise()
    {
        var llmDispatches = AllActivities().OfType<DispatchWorkflow>()
            .Where(d => ReadLiteralDefId(d) == "llm-call")
            .Select(d => d.Id)
            .OrderBy(x => x)
            .ToList();

        llmDispatches.Should().BeEquivalentTo(new[] { "DispatchProduce", "DispatchRepair", "DispatchRevise" },
            "the ONLY LLM interactions are the three mediated llm-call dispatches (produce/repair/revise)");
    }

    [Test]
    public void Workflow_ReviewDispatch_IsVariableBacked_NotLlmCall()
    {
        var review = AllActivities().OfType<DispatchWorkflow>().SingleOrDefault(d => d.Id == "DispatchReview");
        review.Should().NotBeNull("the REVIEW step dispatches the 39-7 producer");
        ReadLiteralDefId(review!).Should().BeNull(
            "the review definition id is variable-backed (default 'document-review', overridable by input), " +
            "not a compile-time literal");
    }

    [Test]
    public void Workflow_HasNoInlineLlmActivity()
    {
        AllActivities().Any(a => a.GetType().Name == "CallLlmInlineActivity")
            .Should().BeFalse("the engine holds no LLM credential — every LLM call is the mediated llm-call dispatch");
    }

    // ── AC2 — ACCEPT stage: publish → gate, no branch between ───────────

    [Test]
    public void Workflow_HasExactlyOneGate_AndOnePublish()
    {
        AllActivities().OfType<WaitForDocumentDecisionActivity>().Should().ContainSingle(
            "the ACCEPT stage registers exactly ONE decision gate (39-8)");
        AllActivities().OfType<PublishAcceptanceRequestActivity>().Should().ContainSingle(
            "the ACCEPT stage publishes exactly ONE acceptance request");
    }

    [Test]
    public void Workflow_PublishFlowsDirectlyIntoGate_NoDecisionBetween()
    {
        var fc = Flowchart();
        var direct = fc.Connections.Any(c =>
            c.Source.Activity.Id == "PublishAcceptanceRequest" &&
            c.Target.Activity.Id == "WaitForDocumentDecision");
        direct.Should().BeTrue(
            "publish must flow DIRECTLY into the gate — the 'never an if-else that skips the decision' pin");

        // No FlowDecision may sit on the publish→gate path.
        var gateInbound = fc.Connections.Where(c => c.Target.Activity.Id == "WaitForDocumentDecision").ToList();
        gateInbound.Should().OnlyContain(c => c.Source.Activity.Id == "PublishAcceptanceRequest",
            "nothing but the publish step may feed the gate");
        fc.Connections.Where(c => c.Source.Activity.Id == "PublishAcceptanceRequest")
            .Should().OnlyContain(c => c.Target.Activity.Id == "WaitForDocumentDecision",
                "the publish step's only successor is the gate (no FlowDecision between)");
    }

    [Test]
    public void Workflow_GateRoutesThroughGuardrails_OnEveryDecisionEdge()
    {
        var fc = Flowchart();
        foreach (var edge in new[] { "Accept", "RequestRevision", "Reject", "Escalate" })
        {
            fc.Connections.Any(c =>
                c.Source.Activity.Id == "WaitForDocumentDecision" &&
                c.Source.Port == edge &&
                WorkflowTestHelper.ResolvedTargetId(fc, c) == "ApplyGuardrails")
                .Should().BeTrue($"the gate's '{edge}' edge must route through ApplyGuardrails (39-5 clamp)");
        }
    }

    // ── AC5 — emit-site-per-transition ─────────────────────────────────

    [Test]
    public void Workflow_EmitsADocumentEventPerTransition()
    {
        var emitIds = AllActivities().OfType<EmitDocumentEventActivity>().Select(a => a.Id).ToHashSet();
        emitIds.Should().Contain(new[]
        {
            "EmitProduced", "EmitValidated", "EmitReviewRequested", "EmitReviewed",
            "EmitRevisionStarted", "EmitAccepted", "EmitRejected", "EmitEscalated",
        });
    }

    // ── Story 39-12 (D4) — terminal exposes the accepted payload body ──

    [Test]
    public void Workflow_TerminalExposes_DocumentJsonOutput()
    {
        // 39-12 D4 filed-back hook: the terminal SetOutputs must expose the accepted
        // revision's payload body under 'documentJson' so a lifecycle binding
        // (IssueDecompositionWorkflow) can project its own domain output from it — the
        // lineage on 'lifecycleResult' only carries id+state, not the body.
        var outputNames = AllActivities()
            .OfType<Elsa.Workflows.Management.Activities.SetOutput.SetOutput>()
            .Select(o => o.OutputName.Expression?.Value as string)
            .Where(n => n is not null)
            .ToList();

        outputNames.Should().Contain("documentJson",
            "the lifecycle must expose the accepted revision payload as the 'documentJson' output (39-12 D4)");
        outputNames.Should().Contain(new[] { "status", "outcome", "documentId", "lifecycleResult", "sessionId" },
            "the pre-39-12 output contract is preserved (additive-only)");
    }

    // ── Story 39-13 (D5/D6) — pre-ACCEPT delivery hook + decision notes ──

    [Test]
    public void Workflow_HasOptionalDeliveryDispatch_BeforePublish()
    {
        // D5 — the optional pre-ACCEPT delivery site (variable-backed definition id, gated by
        // HasDeliveryGate). It is NOT an llm-call/document-lifecycle literal, so it does not
        // perturb the mediation pins above.
        var delivery = AllActivities().OfType<DispatchWorkflow>().SingleOrDefault(d => d.Id == "DispatchDelivery");
        delivery.Should().NotBeNull("the lifecycle carries the optional pre-ACCEPT delivery dispatch (39-13 D5)");
        ReadLiteralDefId(delivery!).Should().BeNull("the delivery definition id is variable-backed (deliveryWorkflowDefinitionId input)");

        AllActivities().OfType<FlowDecision>().Select(d => d.Id).Should().Contain("HasDeliveryGate",
            "delivery is gated so a no-delivery lifecycle skips it entirely");

        var fc = Flowchart();
        fc.Connections.Any(c => c.Source.Activity.Id == "DispatchDelivery" && WorkflowTestHelper.ResolvedTargetId(fc, c) == "DeliveryOkGate")
            .Should().BeTrue("delivery's result is checked before anything is published");
        fc.Connections.Any(c => c.Source.Activity.Id == "DeliveryOkGate" && c.Source.Port == "True"
                                && WorkflowTestHelper.ResolvedTargetId(fc, c) == "PublishAcceptanceRequest")
            .Should().BeTrue("a confirmed delivery flows into the publish step, before the gate");
    }

    [Test]
    public void Workflow_DeliveryDispatch_SitsBehindTheReEntryGate()
    {
        // Filed-back fix (.dev/findings/assessment-family-policy-gaps.md #3) — delivery must
        // happen EXACTLY ONCE. The ACCEPT region has two inbound edges: RouteAccept (review
        // approved) and ReEntryAcceptGate (39-10 crash re-entry, where the document was
        // already delivered before the gate suspended). Re-dispatching on the re-entry edge
        // would re-emit the delivery child's legacy DESIGN.PROPOSAL.GENERATED/DELIVERED pair,
        // so the dispatch sits behind BOTH HasDeliveryGate (configured?) and
        // DeliveryReEntryGate (first entry into ACCEPT?) — the same re-entry-position gating
        // the family bindings apply to their own legacy emits.
        var fc = Flowchart();

        AllActivities().OfType<FlowDecision>().Select(d => d.Id).Should().Contain("DeliveryReEntryGate",
            "the delivery dispatch is gated on the 39-10 re-entry position");

        fc.Connections.Where(c => c.Target.Activity.Id == "DispatchDelivery")
            .Should().OnlyContain(c => c.Source.Activity.Id == "DeliveryReEntryGate" && c.Source.Port == "True")
            .And.HaveCount(1,
                "the ONLY edge into the delivery dispatch is the re-entry gate's first-entry branch");

        fc.Connections.Where(c => c.Target.Activity.Id == "DeliveryReEntryGate")
            .Should().OnlyContain(c => c.Source.Activity.Id == "HasDeliveryGate" && c.Source.Port == "True")
            .And.HaveCount(1,
                "the re-entry gate is reached only when a delivery workflow is configured");

        fc.Connections.Any(c =>
            c.Source.Activity.Id == "DeliveryReEntryGate" && c.Source.Port == "False" &&
            WorkflowTestHelper.ResolvedTargetId(fc, c) == "PublishAcceptanceRequest")
            .Should().BeTrue("a re-entered ACCEPT skips delivery and publishes straight away (exactly-once)");

        // The ACCEPT region is entered only through BuildAcceptanceRequest → PersistWaiting → SavedGate →
        // HasDeliveryGate, so no path can reach DispatchDelivery around the re-entry gate.
        fc.Connections.Where(c => c.Source.Activity.Id == "BuildAcceptanceRequest")
            .Should().OnlyContain(c => c.Target.Activity.Id == "PersistWaiting");
        fc.Connections.Where(c => c.Target.Activity.Id == "HasDeliveryGate")
            .Should().OnlyContain(c => c.Source.Activity.Id == "SavedGate" && c.Source.Port == "True");
        fc.Connections.Where(c => c.Source.Activity.Id == "SavedGate" && c.Source.Port == "False")
            .Select(c => WorkflowTestHelper.ResolvedTargetId(fc, c)).Should().Equal("SeedDeliveryFailed");
    }

    [Test]
    public void Workflow_TerminalExposes_DecisionNotesOutput()
    {
        // D6d — the decider's notes are surfaced so a binding can mirror the legacy
        // DESIGN.PROPOSAL.APPROVED/REJECTED Detail.
        AllActivities()
            .OfType<Elsa.Workflows.Management.Activities.SetOutput.SetOutput>()
            .Select(o => o.OutputName.Expression?.Value as string)
            .Should().Contain("decisionNotes",
                "the lifecycle exposes the decider's notes as the additive 'decisionNotes' output (39-13 D6d)");
    }

    // ── Story 39-11 (D6) — document_instances persist wiring ───────────

    [Test]
    public void Workflow_PersistsDocumentInstance_AtSupersedeAndEveryTerminal()
    {
        // PersistWaiting writes the draft before a decision is asked for; the writes below then
        // move that row's status. Without it, each distinct envelope is written once: PersistRevised captures the about-to-be-superseded
        // draft; Persist{Accepted|Rejected|Escalated} capture the final draft after
        // its terminal Finalize. Re-persisting a produced/validated/reviewed draft
        // that later reaches a terminal would double-insert the same id — so those
        // in-place transitions are NOT persist sites.
        var persistIds = AllActivities().OfType<PersistDocumentInstanceActivity>().Select(a => a.Id).ToHashSet();
        persistIds.Should().BeEquivalentTo(new[]
        {
            "PersistWaiting", "PersistRevised", "PersistAccepted", "PersistRejected", "PersistEscalated",
        }, "the lifecycle persists before it asks for a decision, at supersede and at each terminal");
    }

    [Test]
    public void Workflow_PairsEmitWithPersist_SharingThePreMintedTransitionId()
    {
        // AC7 — every persist is adjacent to its transition emit, and a mint node
        // feeds the emit so the emitted DOCUMENT.* event and the document_instances
        // row share the SAME pre-minted id (EmitDocumentEventActivity.EventId ==
        // PersistDocumentInstanceActivity.CorrelatingEventId, both reading the
        // TransitionEventId variable).
        var fc = Flowchart();
        bool Edge(string source, string target) =>
            fc.Connections.Any(c => c.Source.Activity.Id == source && c.Target.Activity.Id == target);

        // Mint → emit (the pre-minted id is established before the event is emitted).
        Edge("MintRevisionEventId", "EmitRevisionStarted").Should().BeTrue();
        Edge("MintAcceptedEventId", "EmitAccepted").Should().BeTrue();
        Edge("MintRejectedEventId", "EmitRejected").Should().BeTrue();
        Edge("MintEscalatedEventId", "EmitEscalated").Should().BeTrue();

        // REVISE persists the current draft right after emitting REVISION_STARTED,
        // BEFORE the superseding revision is prepared.
        Edge("EmitRevisionStarted", "PersistRevised").Should().BeTrue("the revise persist captures the superseded ancestor");
        Edge("PersistRevised", "PrepareRevision").Should().BeTrue();

        // Terminals persist AFTER Finalize (so the row carries the terminal status).
        Edge("FinalizeAccepted", "PersistAccepted").Should().BeTrue("the accepted row is written after the state is stamped Accepted");
        Edge("FinalizeRejected", "PersistRejected").Should().BeTrue();

        // The escalate persist is gated on a present envelope (a producer that never
        // yielded a draft escalates with nothing to persist).
        Edge("FinalizeEscalated", "EscalateHasDocumentGate").Should().BeTrue();
        fc.Connections.Any(c => c.Source.Activity.Id == "EscalateHasDocumentGate" &&
            c.Source.Port == "True" && c.Target.Activity.Id == "PersistEscalated")
            .Should().BeTrue("a present escalated envelope is persisted");
        fc.Connections.Any(c => c.Source.Activity.Id == "EscalateHasDocumentGate" &&
            c.Source.Port == "False" && WorkflowTestHelper.ResolvedTargetId(fc, c) == "SetOutputs")
            .Should().BeTrue("an escalation with no draft skips the persist");
    }

    [Test]
    public void Workflow_PersistingEmits_ThreadThePreMintedEventId()
    {
        // The four persisting transition emits carry a delegate-backed EventId (the
        // pre-minted TransitionEventId), not the default null literal — proving the
        // store↔stream id is threaded onto the emit half of the pair. DocumentId is
        // ALWAYS delegate-backed on every emit, so its expression type is the
        // reference shape for "variable-backed"; a literal default is a different type.
        var emits = AllActivities().OfType<EmitDocumentEventActivity>()
            .ToDictionary(e => e.Id, e => e);

        foreach (var id in new[] { "EmitRevisionStarted", "EmitAccepted", "EmitRejected", "EmitEscalated" })
        {
            emits.Should().ContainKey(id);
            emits[id].EventId.Expression?.Type.Should().Be("Delegate",
                $"{id}.EventId is a variable-backed delegate (the pre-minted TransitionEventId)");
        }

        // Inversely, the non-persisting emits keep the auto-minted id: EventId stays
        // its default literal (no pre-minted linkage).
        foreach (var id in new[] { "EmitProduced", "EmitValidated", "EmitReviewRequested", "EmitReviewed" })
        {
            emits[id].EventId.Expression?.Type.Should().Be("Literal",
                $"{id} leaves EventId at its default literal (auto-minted event id, no pre-minted linkage)");
        }
    }

    [Test]
    public void A_rules_fallback_is_recorded_by_its_own_step_after_the_rules_are_resolved()
    {
        // Emitting inside ResolveTenantRules would record the event again if the run crashed
        // before that step's result was saved; its own step runs once the result is kept.
        var flow = Flowchart();
        var emit = flow.Activities.OfType<EmitDocumentEventActivity>().Single(a => a.Id == "EmitRulesFallback");
        emit.EventType.Expression?.Value.Should().Be(DocumentEvents.RulesFallback);
        var gate = flow.Connections.Single(c => c.Source.Activity.Id == "ResolveTenantRules").Target.Activity;
        gate.Should().BeOfType<Elsa.Workflows.Activities.Flowchart.Activities.FlowDecision>();
        flow.Connections.Should().Contain(c => c.Source.Activity == gate && c.Source.Port == "True" && c.Target.Activity == emit);
        flow.Connections.Should().Contain(c => c.Source.Activity == gate && c.Source.Port == "False" && c.Target.Activity.Id == "Init");
        flow.Connections.Should().Contain(c => c.Source.Activity == emit && c.Target.Activity.Id == "Init");
    }

    // ── AC5 — constant pins ────────────────────────────────────────────

    [Test]
    public void DocumentEvents_HasExactlyTheExpectedConstants()
    {
        var constants = typeof(DocumentEvents)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .OrderBy(x => x)
            .ToList();

        constants.Should().BeEquivalentTo(new[]
        {
            "DOCUMENT.ACCEPTED",
            "DOCUMENT.ESCALATED",
            "DOCUMENT.PRODUCED.FAILED",
            "DOCUMENT.PRODUCED.SUCCESS",
            "DOCUMENT.REJECTED",
            "DOCUMENT.REVIEWED",
            "DOCUMENT.REVIEW_REQUESTED",
            "DOCUMENT.REVISION_STARTED",
            "DOCUMENT.VALIDATED.FAILED",
            "DOCUMENT.VALIDATED.SUCCESS",
            // Story 39-7 — panel-producer markers appended to the same catalogue.
            "DOCUMENT.REVIEW_PANEL_STARTED",
            "DOCUMENT.REVIEW_PANEL_COMPLETED",
            "DOCUMENT.REVIEW_PANEL_UNDECIDABLE",
            // Story 39-10 — crash re-entry marker (D9 conscious pin bump).
            "DOCUMENT.REENTERED",
            // Only a person may accept this document: the orchestrator handed it to a person.
            "DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED",
            // The tenant's own rules could not be applied; the shipped default ran with a person accepting.
            "DOCUMENT.RULES.FALLBACK",
        }, "the DOCUMENT.* catalogue is the ten Story 39-6 event types, the three Story 39-7 panel markers, " +
           "the Story 39-10 DOCUMENT.REENTERED re-entry marker, the person-required hand-off marker, " +
           "and the rules-fallback marker");
    }

    [Test]
    public void DocumentLifecycleOutcome_HasExactlySevenMembers()
    {
        // Five since the pre-ACCEPT delivery result is checked: a failed delivery escalates
        // as delivery-failed instead of publishing a request nobody was shown. Six since a
        // caller may bound the decision wait (Story 41-22, review M6): decision-expired. Seven
        // since an acceptance request that was not delivered escalates: request-undelivered.
        Enum.GetValues<DocumentLifecycleOutcome>().Should().BeEquivalentTo(new[]
        {
            DocumentLifecycleOutcome.ReviewUndecidable,
            DocumentLifecycleOutcome.AmbiguityAboveThreshold,
            DocumentLifecycleOutcome.RoundsExhausted,
            DocumentLifecycleOutcome.ValidationExhausted,
            DocumentLifecycleOutcome.DeliveryFailed,
            DocumentLifecycleOutcome.DecisionExpired,
            DocumentLifecycleOutcome.RequestUndelivered,
        }, "the closed outcome set is exactly seven members (drift pin from the consumer side, AC3)");
    }

    // ── helpers ────────────────────────────────────────────────────────

    /// <summary>The literal WorkflowDefinitionId string, or null when it is a delegate (variable-backed).</summary>
    private static string? ReadLiteralDefId(DispatchWorkflow dispatch)
    {
        var value = typeof(DispatchWorkflow).GetProperty("WorkflowDefinitionId")?.GetValue(dispatch);
        var expr = value?.GetType().GetProperty("Expression")?.GetValue(value) as Expression;
        return expr?.Value as string;
    }
}
