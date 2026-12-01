using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Tamma.Activities.Design;
using Tamma.Activities.Design.Models;
using Tamma.ElsaServer.Workflows.Helpers;

using Endpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 39-13 (D5) — the tiny pre-ACCEPT delivery sub-workflow
/// (<c>DefinitionId = "design-proposal-delivery"</c>) the generic
/// <see cref="DocumentLifecycleWorkflow"/> dispatches (via its
/// <c>deliveryWorkflowDefinitionId</c> hook) BEFORE it publishes the design acceptance
/// request. It wraps <see cref="DeliverDesignProposalActivity"/> and emits the legacy
/// <c>DESIGN.PROPOSAL.GENERATED</c>/<c>DELIVERED</c> events so the design proposal is posted
/// to the issue — and audited — before the human decides, exactly as the pre-migration
/// <c>design-proposal</c> workflow did. Runs to completion (no suspend); the accept gate lives
/// in the parent lifecycle. Run-to-completion leaf (no suspend / re-entry) — allow-listed
/// in <c>ResumableStandardStructuralTests</c>.
///
/// <para>Delivery is checked: <c>DESIGN.PROPOSAL.DELIVERED</c> and <c>success=true</c> only when
/// <see cref="DeliverDesignProposalActivity"/> reports success. A failed post emits
/// <c>DESIGN.PROPOSAL.FAILED</c> and returns <c>success=false</c>, which the parent lifecycle
/// escalates as <c>delivery-failed</c>.</para>
/// </summary>
public class DesignDeliveryWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "DesignDelivery";
        builder.DefinitionId = "design-proposal-delivery";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Deliver a design proposal to the issue and emit DESIGN.PROPOSAL.GENERATED/DELIVERED before the accept gate";

        var sessionId    = builder.WithVariable<Guid>().Persisted();
        var issueId      = builder.WithVariable<string>().Persisted();
        var repository   = builder.WithVariable<string>().Persisted();
        var issueNumber  = builder.WithVariable<int>().Persisted();
        var proposalJson = builder.WithVariable<string>().Persisted();
        var tenantId     = builder.WithVariable<string>("TenantId", "").Persisted();
        var alternativeCount = builder.WithVariable<int>().Persisted();
        var deliveryResult = builder.WithVariable<DesignDeliveryResult>().Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = sessionId,
            Value = new(context =>
            {
                Guid.TryParse(context.GetInput<string>("sessionId"), out var sid);
                issueId.Set(context, context.GetInput<string>("issueId") ?? string.Empty);
                repository.Set(context, context.GetInput<string>("repository") ?? string.Empty);
                issueNumber.Set(context, context.GetInput<int>("issueNumber"));
                proposalJson.Set(context, context.GetInput<string>("documentJson") ?? "{}");
                tenantId.Set(context, context.GetInput<string>("tenantId") ?? string.Empty);
                alternativeCount.Set(context, AssessmentBindingHelper.CountAlternatives(context.GetInput<string>("documentJson")));
                return sid;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var emitGenerated = new EmitDesignEventActivity
        {
            Id = "EmitProposalGenerated", Name = "Emit Proposal Generated",
            EventType = new(DesignEvents.ProposalGenerated),
            SessionId = new(ctx => sessionId.Get(ctx).ToString()),
            IssueId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            AlternativeCount = new(ctx => alternativeCount.Get(ctx)),
        };
        emitGenerated.SetDisplayText("Emit Proposal Generated");

        var deliverProposal = new DeliverDesignProposalActivity
        {
            Id = "DeliverDesignProposal", Name = "Deliver Design Proposal",
            SessionId = new(ctx => sessionId.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            IssueNumber = new(ctx => issueNumber.Get(ctx)),
            ProposalJson = new(ctx => proposalJson.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Result = new(deliveryResult),
        };
        deliverProposal.SetDisplayText("Deliver Design Proposal");

        var emitDelivered = new EmitDesignEventActivity
        {
            Id = "EmitProposalDelivered", Name = "Emit Proposal Delivered",
            EventType = new(DesignEvents.ProposalDelivered),
            SessionId = new(ctx => sessionId.Get(ctx).ToString()),
            IssueId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Channel = new(ctx => deliveryResult.Get(ctx)?.Channel ?? "api"),
            AlternativeCount = new(ctx => alternativeCount.Get(ctx)),
        };
        emitDelivered.SetDisplayText("Emit Proposal Delivered");

        var deliveredGate = new FlowDecision(ctx => deliveryResult.Get(ctx)?.Success == true)
        { Id = "DeliveredGate", Name = "Delivered?" };
        deliveredGate.SetDisplayText("Delivered?");

        var emitFailed = new EmitDesignEventActivity
        {
            Id = "EmitProposalDeliveryFailed", Name = "Emit Proposal Delivery Failed",
            EventType = new(DesignEvents.ProposalFailed),
            SessionId = new(ctx => sessionId.Get(ctx).ToString()),
            IssueId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Channel = new(ctx => deliveryResult.Get(ctx)?.Channel ?? "issue-comment"),
            AlternativeCount = new(ctx => alternativeCount.Get(ctx)),
            Detail = new(ctx => deliveryResult.Get(ctx)?.Message ?? "delivery produced no result"),
        };
        emitFailed.SetDisplayText("Emit Proposal Delivery Failed");

        var successOutputs = new Sequence
        {
            Id = "DeliveredOutputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutDeliveredSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) }, "Output success=true"),
                WithLabel(new SetOutput { Id = "OutDeliveredChannel", OutputName = new("channel"), OutputValue = new(ctx => (object)(deliveryResult.Get(ctx)?.Channel ?? "")) }, "Output channel"),
            },
        };
        successOutputs.SetDisplayText("Delivered Outputs");

        var failureOutputs = new Sequence
        {
            Id = "DeliveryFailedOutputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutFailedSuccess", OutputName = new("success"), OutputValue = new(_ => (object)false) }, "Output success=false"),
                WithLabel(new SetOutput { Id = "OutFailedError", OutputName = new("error"), OutputValue = new(ctx => (object)(deliveryResult.Get(ctx)?.Message ?? "delivery produced no result")) }, "Output error"),
            },
        };
        failureOutputs.SetDisplayText("Delivery Failed Outputs");

        var flowchart = new Flowchart
        {
            Id = "DesignDeliveryFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, emitGenerated, deliverProposal, deliveredGate,
                emitDelivered, successOutputs, emitFailed, failureOutputs,
            },
            Connections =
            {
                new(new Endpoint(readInputs), new Endpoint(emitGenerated)),
                new(new Endpoint(emitGenerated), new Endpoint(deliverProposal)),
                new(new Endpoint(deliverProposal), new Endpoint(deliveredGate)),
                new(new Endpoint(deliveredGate, "True"), new Endpoint(emitDelivered)),
                new(new Endpoint(emitDelivered), new Endpoint(successOutputs)),
                new(new Endpoint(deliveredGate, "False"), new Endpoint(emitFailed)),
                new(new Endpoint(emitFailed), new Endpoint(failureOutputs)),
            },
        };
        builder.Root = flowchart;
    }
}
