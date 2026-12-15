using Elsa.Workflows;
using Tamma.Activities.Incidents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-22, stage 3 — a thin binding that produces the blameless postmortem as 41-1c
/// <c>prose</c> (<c>kind = postmortem</c>, <c>audience = engineering</c>) from the
/// <c>(devops, write-postmortem)</c> cell, seeded with the accepted diagnosis, the accepted
/// response plan and what happened to the rollback. Built by <see cref="IncidentStageBinding"/>.
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class IncidentPostmortemWorkflow : WorkflowBase
{
    public const string DefinitionId = "incident-postmortem";

    public static readonly IncidentStageSpec Spec = new(
        DefinitionId: DefinitionId,
        Name: "Incident Postmortem",
        Description: "Write a blameless incident postmortem as engineering-audience prose via the document lifecycle",
        StageName: "postmortem",
        DocumentType: "prose",
        ProducerRole: AgentRole.Devops.ToWire(),
        ProducerAction: AgentAction.WritePostmortem.ToWire(),
        Scope: IncidentBindingHelper.PostmortemScope,
        // write-postmortem.md declares workItemJson, findings, audience.
        FeedbackVariable: "findings",
        Events: new(IncidentEvents.Postmortem.Started, IncidentEvents.Postmortem.Drafted,
            IncidentEvents.Postmortem.Accepted, IncidentEvents.Postmortem.Failed),
        Consumes:
        [
            new IncidentConsumedDocument("FetchConsumedDiagnosis", "Fetch Accepted Diagnosis", "diagnosis", IncidentBindingHelper.DiagnosisScope),
            new IncidentConsumedDocument("FetchConsumedPlan", "Fetch Accepted Response Plan", "plan", IncidentBindingHelper.PlanScope),
        ],
        ProducerVariables: i => new Dictionary<string, object>
        {
            ["workItemJson"] = i.WorkItemJson,
            ["findings"] = IncidentBindingHelper.BuildPostmortemFindings(
                i.Consumed.GetValueOrDefault("FetchConsumedDiagnosis"),
                i.Consumed.GetValueOrDefault("FetchConsumedPlan"),
                i.RollbackSummary),
            ["audience"] = IncidentBindingHelper.PostmortemAudience,
        });

    protected override void Build(IWorkflowBuilder builder) => IncidentStageBinding.Build(builder, Spec);
}
