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
    public void The_item_binding_is_thin_one_lifecycle_dispatch_no_model_call_no_finish()
    {
        var g = new FlowGraph(new TechDebtItemTriageWorkflow());

        g.Flowchart.Activities.OfType<DispatchWorkflow>().Select(DispatchTarget)
            .Should().Equal("document-lifecycle");
        g.Flowchart.Activities.OfType<Finish>().Should().BeEmpty();
        g.Has("ComputeReEntryPosition").Should().BeTrue();
        typeof(TechDebtItemTriageWorkflow).GetCustomAttributes(typeof(ResumeBehaviorAttribute), false)
            .Cast<ResumeBehaviorAttribute>().Single().Mode.Should().Be(ResumeMode.LatestStateReEntry);
    }

    [Test]
    public void The_item_binding_skips_without_a_repository_or_issue_number()
    {
        var g = new FlowGraph(new TechDebtItemTriageWorkflow());
        g.HasEdge("InputsPresent", "SetSkipped", "False").Should().BeTrue();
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
            .Cast<ResumeBehaviorAttribute>().Single().Mode.Should().Be(ResumeMode.LatestStateReEntry);
    }

    [Test]
    public void The_sweep_reads_the_labels_file_issue_writes()
    {
        TechDebtTriage.TechDebtLabel.Should().Be(DesktopFileIssue.TechDebtLabel);
        TechDebtTriage.KnownIssueLabel.Should().Be(DesktopFileIssue.KnownIssueLabel);
    }

    [Test]
    public void The_sweep_starts_only_the_item_triage_and_the_label_writer_and_never_a_model_directly()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.Flowchart.Activities.OfType<DispatchWorkflow>().Select(DispatchTarget)
            .Should().BeEquivalentTo("tech-debt-item-triage", "update-issue-status");
        g.Flowchart.Activities.OfType<Finish>().Should().BeEmpty();
        g.Activity<ComputeReEntryPositionActivity>("ComputeReEntryPosition").Should().NotBeNull();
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
    public void No_repository_fails_before_any_read()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.HasEdge("RepoPresent", "SetNoRepository", "False").Should().BeTrue();
        g.Reachable("RepoPresent", "False").Should().NotContain("FetchDebtIssues");
        TechDebtTriageWorkflow.IsOwnerName("acme/app").Should().BeTrue();
        TechDebtTriageWorkflow.IsOwnerName("").Should().BeFalse();
        TechDebtTriageWorkflow.IsOwnerName("acme").Should().BeFalse();
        TechDebtTriageWorkflow.IsOwnerName("acme/app/../x").Should().BeFalse();
    }

    [Test]
    public void Every_item_outcome_moves_on_to_the_next_item()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());

        g.HasEdge("ItemAccepted", "CountTriaged", "True").Should().BeTrue();
        g.HasEdge("ItemAccepted", "CountNotAccepted", "False").Should().BeTrue();
        g.HasEdge("LabelsWritten", "SetLabelsFailed", "False").Should().BeTrue();
        g.HasEdge("EmitItem", "NextItem").Should().BeTrue();
        g.HasEdge("EmitItemFailed", "NextItem").Should().BeTrue();
        g.HasEdge("NextItem", "HasMoreItems").Should().BeTrue();
        // Reachability would loop back to the next item, so check the edges themselves.
        g.Targets("LabelsWritten", "False").Should().Equal("SetLabelsFailed");
        g.Targets("SetLabelsFailed").Should().Equal(new[] { "EmitItemFailed" },
            "an item whose labels were not written is not counted as triaged");
        g.Sources("CountTriaged").Should().Equal("ItemAccepted");
        g.Sources("EmitItem").Should().Equal("CountTriaged");
    }

    [Test]
    public void The_labels_are_written_only_after_the_item_triage_finished()
    {
        var g = new FlowGraph(new TechDebtTriageWorkflow());
        g.Sources("ApplyLabels").Should().Equal("ReadItemResult");
        g.Sources("ReadItemResult").Should().Equal("DispatchItemTriage");
        g.Activity<DispatchWorkflow>("DispatchItemTriage").WaitForCompletion.Expression!.Value.Should().Be(true);
        g.Activity<DispatchWorkflow>("ApplyLabels").WaitForCompletion.Expression!.Value.Should().Be(true);
    }
}
