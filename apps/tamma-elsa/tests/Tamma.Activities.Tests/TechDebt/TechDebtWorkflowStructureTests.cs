using System.Text.Json;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Activities.TechDebt;
using Tamma.Api.Endpoints.Admin;
using Tamma.Core.Documents.Resume;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;
using Tamma.Activities.Tests.Workflows.DeadEnds;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// Story 41-11 — the shape of the tech-debt sweep and its per-item binding.
/// </summary>
[TestFixture]
public class TechDebtWorkflowStructureTests
{
    private static string? DispatchTarget(DispatchWorkflow d) => d.WorkflowDefinitionId.Expression!.Value as string;

    // ── the per-item binding ─────────────────────────────────────────────

    [Test]
    public void The_item_run_drafts_through_the_lifecycle_then_writes_its_own_labels()
    {
        var g = new FlowGraph(new TechDebtItemTriageWorkflow());

        g.Flowchart.Activities.OfType<DispatchWorkflow>().Select(DispatchTarget)
            .Should().BeEquivalentTo("document-lifecycle", "update-issue-status");
        g.Sources("ApplyLabels").Should().Equal("ReadLifecycleExit");
        g.Sources("ReadLifecycleExit").Should().Equal("DispatchLifecycle");
        g.Activity<DispatchWorkflow>("DispatchLifecycle").WaitForCompletion.Expression!.Value.Should().Be(true);
        g.Activity<DispatchWorkflow>("ApplyLabels").WaitForCompletion.Expression!.Value.Should().Be(true);
        g.Flowchart.Activities.OfType<Finish>().Should().BeEmpty();
        g.Has("ComputeReEntryPosition").Should().BeTrue();
        typeof(TechDebtItemTriageWorkflow).GetCustomAttributes(typeof(ResumeBehaviorAttribute), false)
            .Cast<ResumeBehaviorAttribute>().Single().Mode.Should().Be(ResumeMode.LatestStateReEntry);
    }

    [Test]
    public void Every_item_outcome_is_recorded_and_a_label_write_failure_is_never_counted_as_triaged()
    {
        var g = new FlowGraph(new TechDebtItemTriageWorkflow());

        // Once the labels are confirmed, the run records it, so a later fault does not mark the
        // issue as an error on top of its labels.
        g.HasEdge("LabelsWritten", "RememberLabelsWritten", "True").Should().BeTrue();
        g.Activity<RememberLabelsWrittenActivity>("RememberLabelsWritten").Should().NotBeNull();
        g.HasEdge("RememberLabelsWritten", "ItemAccepted").Should().BeTrue();
        g.HasEdge("LabelsWritten", "SetLabelsFailed", "False").Should().BeTrue();
        g.HasEdge("ItemAccepted", "EmitItem", "True").Should().BeTrue();
        g.HasEdge("ItemAccepted", "PersonDecides", "False").Should().BeTrue();
        g.HasEdge("PersonDecides", "EmitItemNeedsHuman", "True").Should().BeTrue();
        g.HasEdge("PersonDecides", "EmitItemFailed", "False").Should().BeTrue();
        g.Sources("EmitItemNeedsHuman").Should().Equal("PersonDecides");
        g.HasEdge("SetLabelsFailed", "EmitItemFailed").Should().BeTrue();
        g.Sources("EmitItem").Should().Equal("ItemAccepted");
        g.Reachable("LabelsWritten", "False").Should().NotContain("EmitItem");
        g.Reachable("ItemAccepted", "True").Should().Contain("SetOutputs");
        g.Reachable("ItemAccepted", "False").Should().Contain("SetOutputs");
    }

    [Test]
    public void The_item_binding_skips_without_a_repository_or_issue_number()
    {
        var g = new FlowGraph(new TechDebtItemTriageWorkflow());
        g.HasEdge("InputsPresent", "SetSkipped", "False").Should().BeTrue();
        g.HasEdge("SetSkipped", "EmitItemFailed").Should().BeTrue("a skipped item is recorded, never silent");
        g.Reachable("InputsPresent", "False").Should().NotContain("DispatchLifecycle");
    }

    [Test]
    public void The_item_binding_drafts_on_the_architect_tech_debt_cell_with_the_triage_panel_rules()
    {
        var input = TechDebtItemTriageWorkflow.BuildLifecycleInput("acme/app", "{\"number\":4}", "techdebt:acme/app#4", "t1");

        input["documentType"].Should().Be("triage-decision");
        input["producerRole"].Should().Be("architect");
        input["producerAction"].Should().Be("triage-tech-debt");
        input["feedbackVariableName"].Should().Be("contextFindings");
        input["issueId"].Should().Be("techdebt:acme/app#4");
        input["tenantId"].Should().Be("t1");
        input["acceptanceRulesJson"].Should().Be(TriageBindingHelper.DefaultTriageRulesJson(),
            "the rules are fixed here and never read from the workflow input");
        input["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes,
            "a decision nobody answers ends the item (to a person) instead of waiting forever");

        using var vars = JsonDocument.Parse((string)input["producerVariablesJson"]);
        vars.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("debtItemJson", "contextFindings", "repository");
    }

    // ── the sweep ────────────────────────────────────────────────────────

    [Test]
    public void The_sweep_is_the_schedulable_tech_debt_triage_definition()
    {
        TechDebtTriageWorkflow.WorkflowDefinitionId.Should().Be("tech-debt-triage");
        SchedulableDefinitions.Allowed.Should().Contain(TechDebtTriageWorkflow.WorkflowDefinitionId);
        Tamma.Api.Endpoints.TenantStartableWorkflows.Allowed.Should().Contain(TechDebtTriageWorkflow.WorkflowDefinitionId,
            "a person can run the sweep now instead of waiting for the schedule");
        Tamma.Api.Endpoints.TenantStartableWorkflows.Allowed.Should().NotContain(TechDebtItemTriageWorkflow.WorkflowDefinitionId,
            "the per-item binding is internal to the sweep");
        typeof(TechDebtTriageWorkflow).GetCustomAttributes(typeof(ResumeBehaviorAttribute), false)
            .Should().BeEmpty("the sweep holds no document; the labels make a rerun safe");
    }

    [Test]
    public void The_sweep_reads_the_labels_file_issue_writes()
    {
        TechDebtTriage.TechDebtLabel.Should().Be(DesktopFileIssue.TechDebtLabel);
        TechDebtTriage.KnownIssueLabel.Should().Be(DesktopFileIssue.KnownIssueLabel);
    }

    [Test]
    public void The_sweep_starts_only_the_item_runs_and_the_label_writer_and_never_a_model_directly()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.Flowchart.Activities.OfType<DispatchWorkflow>().Select(DispatchTarget)
            .Should().BeEquivalentTo(new[] { "update-issue-status", "update-issue-status" }, "the mark, and removing it after a failed start");
        g.Activity<StartDebtItemRunActivity>("StartItemTriage").Should().NotBeNull();
        g.Flowchart.Activities.OfType<Finish>().Should().BeEmpty();
    }

    [Test]
    public void The_sweep_reads_the_active_runs_before_it_selects()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.HasEdge("FetchDebtIssues", "FindActiveRuns", "Success").Should().BeTrue();
        g.Sources("SelectItems").Should().Equal("FindActiveRuns");
    }

    [Test]
    public void Only_one_sweep_of_a_repository_runs_at_a_time()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.Ports("ClaimSweep").Should().BeEquivalentTo("Claimed", "Busy");
        g.HasEdge("InputsPresent", "ClaimSweep", "True").Should().BeTrue();
        g.HasEdge("ClaimSweep", "EmitStarted", "Claimed").Should().BeTrue();
        g.HasEdge("ClaimSweep", "SetAlreadyRunning", "Busy").Should().BeTrue();
        g.HasEdge("SetAlreadyRunning", "EmitSweepFailed").Should().BeTrue();
        g.Sources("EmitStarted").Should().Equal("ClaimSweep");
        g.Reachable("ClaimSweep", "Busy").Should().NotContain(new[] { "FetchDebtIssues", "MarkTriaging" });
    }

    [Test]
    public void A_failed_start_removes_the_mark_and_is_recorded()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.Ports("StartItemTriage").Should().BeEquivalentTo("Success", "Failure");
        g.HasEdge("StartItemTriage", "CountStarted", "Success").Should().BeTrue();
        g.HasEdge("CountStarted", "EmitItemStarted").Should().BeTrue();
        g.HasEdge("EmitItemStarted", "NextItem").Should().BeTrue();
        g.HasEdge("StartItemTriage", "SetStartFailed", "Failure").Should().BeTrue();
        g.HasEdge("SetStartFailed", "Unmark").Should().BeTrue();
        g.HasEdge("Unmark", "EmitItemFailed").Should().BeTrue();
        g.Sources("CountStarted").Should().Equal("StartItemTriage");
    }

    [Test]
    public void A_model_cannot_start_the_sweep_or_an_item_run()
    {
        Tamma.Api.Services.Orchestrator.Tools.ModelStartableWorkflows.IsStartable(TechDebtTriageWorkflow.WorkflowDefinitionId)
            .Should().BeFalse("a person or the schedule starts the sweep");
        Tamma.Api.Services.Orchestrator.Tools.ModelStartableWorkflows.IsStartable(TechDebtItemTriageWorkflow.WorkflowDefinitionId)
            .Should().BeFalse("an item run is internal to the sweep");
    }

    [Test]
    public void A_failed_read_fails_the_sweep_loudly_and_never_looks_like_no_debt()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.Ports("FetchDebtIssues").Should().BeEquivalentTo("Success", "Failure");
        g.HasEdge("FetchDebtIssues", "SetFetchFailed", "Failure").Should().BeTrue();
        g.HasEdge("SetFetchFailed", "EmitSweepFailed").Should().BeTrue();
        g.Reachable("FetchDebtIssues", "Failure").Should().NotContain(new[] { "SelectItems", "EmitCompleted" });
    }

    [Test]
    public void No_repository_or_tenant_fails_before_any_read()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.HasEdge("InputsPresent", "SetBadInputs", "False").Should().BeTrue();
        g.HasEdge("SetBadInputs", "EmitSweepFailed").Should().BeTrue();
        g.Reachable("InputsPresent", "False").Should().NotContain("FetchDebtIssues");
        TechDebtTriageWorkflow.IsOwnerName("acme/app").Should().BeTrue();
        TechDebtTriageWorkflow.IsOwnerName("").Should().BeFalse();
        TechDebtTriageWorkflow.IsOwnerName("acme").Should().BeFalse();
        TechDebtTriageWorkflow.IsOwnerName("acme/app/../x").Should().BeFalse();
    }

    [Test]
    public void Each_item_is_marked_triaging_before_its_run_starts_and_the_sweep_does_not_wait_for_it()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.Sources("MarkerAdded").Should().Equal("MarkTriaging");
        g.Sources("StartItemTriage").Should().Equal("MarkerAdded");
        g.HasEdge("MarkerAdded", "StartItemTriage", "True").Should().BeTrue();
        g.Activity<DispatchWorkflow>("MarkTriaging").WaitForCompletion.Expression!.Value.Should().Be(true);
        // StartDebtItemRunActivity only dispatches; it never waits for the run (see the runtime test
        // where every item run waits forever and the sweep still finishes).
    }

    [Test]
    public void An_item_that_cannot_be_marked_is_not_started_and_the_sweep_moves_on()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.HasEdge("MarkerAdded", "SetMarkFailed", "False").Should().BeTrue();
        g.Targets("SetMarkFailed").Should().Equal("EmitItemFailed");
        g.HasEdge("EmitItemFailed", "NextItem").Should().BeTrue();
        g.HasEdge("NextItem", "HasMoreItems").Should().BeTrue();
    }
}
