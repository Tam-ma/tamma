using Elsa.Workflows;
using Tamma.Activities.Incidents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-22, stage 2 — a thin binding that produces the incident's response <c>Plan</c> from
/// the <c>(devops, plan-incident-response)</c> cell, seeded with the accepted diagnosis. Each step
/// names what it acts on in <c>files</c> (a repo path, a runbook, or an <c>ops://</c> target); a
/// step targeting <c>ops://deploy/rollback</c> asks for a production rollback, which the
/// <c>incident-response</c> run hands to <c>emergency-rollback</c>. This stage only writes the
/// plan. Built by <see cref="IncidentStageBinding"/>.
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class IncidentResponsePlanWorkflow : WorkflowBase
{
    public const string DefinitionId = "incident-response-plan";

    public static readonly IncidentStageSpec Spec = new(
        DefinitionId: DefinitionId,
        Name: "Incident Response Plan",
        Description: "Plan the response to an operational incident (a Plan, rollback steps included) via the document lifecycle",
        StageName: "plan",
        DocumentType: "plan",
        ProducerRole: AgentRole.Devops.ToWire(),
        ProducerAction: AgentAction.PlanIncidentResponse.ToWire(),
        Scope: IncidentBindingHelper.PlanScope,
        // plan-incident-response.md declares workItemJson, contextFindings, conventions.
        FeedbackVariable: "contextFindings",
        Events: new(IncidentEvents.Plan.Started, IncidentEvents.Plan.Drafted,
            IncidentEvents.Plan.Accepted, IncidentEvents.Plan.Failed),
        Consumes:
        [
            new IncidentConsumedDocument("FetchConsumedDiagnosis", "Fetch Accepted Diagnosis", "diagnosis", IncidentBindingHelper.DiagnosisScope),
        ],
        ProducerVariables: i => new Dictionary<string, object>
        {
            ["workItemJson"] = i.WorkItemJson,
            ["contextFindings"] = IncidentBindingHelper.BuildPlanContext(
                i.Consumed.GetValueOrDefault("FetchConsumedDiagnosis"), i.ExtraFindings),
            ["conventions"] = i.Conventions,
        });

    protected override void Build(IWorkflowBuilder builder) => IncidentStageBinding.Build(builder, Spec);
}
