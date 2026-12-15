using Elsa.Workflows;
using Tamma.Activities.Incidents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-22, stage 1 — a thin binding that produces the incident's root-cause
/// <c>Diagnosis</c> (ranked hypotheses, affected files) from the <c>(devops, incident-rootcause)</c>
/// cell. That cell exists for this (41-1a); <c>(devops, diagnose-incident)</c> stays the triage
/// panel's review lens. Built by <see cref="IncidentStageBinding"/>.
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class IncidentDiagnosisWorkflow : WorkflowBase
{
    public const string DefinitionId = "incident-diagnosis";

    public static readonly IncidentStageSpec Spec = new(
        DefinitionId: DefinitionId,
        Name: "Incident Diagnosis",
        Description: "Diagnose an operational incident to a ranked root cause (a Diagnosis) via the document lifecycle",
        StageName: "diagnosis",
        DocumentType: "diagnosis",
        ProducerRole: AgentRole.Devops.ToWire(),
        ProducerAction: AgentAction.IncidentRootcause.ToWire(),
        Scope: IncidentBindingHelper.DiagnosisScope,
        // incident-rootcause.md declares incidentJson, telemetryContext, recentChanges, conventions.
        FeedbackVariable: "telemetryContext",
        Events: new(IncidentEvents.Diagnosis.Started, IncidentEvents.Diagnosis.Drafted,
            IncidentEvents.Diagnosis.Accepted, IncidentEvents.Diagnosis.Failed),
        Consumes: [],
        ProducerVariables: i => new Dictionary<string, object>
        {
            ["incidentJson"] = i.WorkItemJson,
            ["telemetryContext"] = i.TelemetryContext,
            ["recentChanges"] = i.RecentChanges,
            ["conventions"] = i.Conventions,
        });

    protected override void Build(IWorkflowBuilder builder) => IncidentStageBinding.Build(builder, Spec);
}
