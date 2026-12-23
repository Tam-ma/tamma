using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>One accepted document a stage reads before it produces (fail-closed: absent ⇒ empty).</summary>
public sealed record IncidentConsumedDocument(string NodeId, string Name, string DocumentType, string Scope);

/// <summary>The inputs a stage hands its producer cell, plus the consumed documents by node id.</summary>
public sealed record IncidentStageInputs(
    string WorkItemJson,
    string TelemetryContext,
    string RecentChanges,
    string Conventions,
    string ExtraFindings,
    string RollbackSummary,
    IReadOnlyDictionary<string, string> Consumed);

/// <summary>The four events a stage emits around its lifecycle.</summary>
public sealed record IncidentStageEvents(string Started, string Drafted, string Accepted, string Failed);

/// <summary>Everything that differs between the three incident stage bindings.</summary>
public sealed record IncidentStageSpec(
    string DefinitionId,
    string Name,
    string Description,
    string StageName,
    string DocumentType,
    string ProducerRole,
    string ProducerAction,
    string Scope,
    string FeedbackVariable,
    IncidentStageEvents Events,
    IReadOnlyList<IncidentConsumedDocument> Consumes,
    Func<IncidentStageInputs, Dictionary<string, object>> ProducerVariables);

/// <summary>
/// Story 41-22 — builds one incident stage as a THIN BINDING over
/// <see cref="DocumentLifecycleWorkflow"/>, in the shape of the 41-9 reference
/// (<see cref="AdrAuthoringWorkflow"/>): read inputs → re-entry position → fresh run? (emit
/// started, fetch consumed documents) → fetch the ambiguity assessment → dispatch
/// <c>document-lifecycle</c> and wait → read the typed exit → drafted? / accepted? → emit → one
/// output region. No <c>llm-call</c>, no <see cref="Finish"/>, no parsing, no retry plumbing.
///
/// <para>The three stages share this builder so they cannot drift apart; each is still its own
/// workflow class with its own definition id, which is what the structure, drift and
/// registry pins look for.</para>
///
/// <para>Inputs: <c>repository</c>, <c>issueNumber</c>, <c>issueId</c> or <c>incidentId</c>,
/// <c>alertId</c>, <c>workItemJson</c> (the incident), <c>telemetryContext</c>,
/// <c>recentChanges</c>, <c>conventions</c>, <c>findings</c>, <c>rollbackSummary</c>,
/// <c>tenantId</c>, <c>sessionId</c>, <c>acceptanceRulesJson</c> (forwarded as given: an active
/// incident's "a person always accepts" rule is the caller's policy, not compiled in).</para>
///
/// <para>Outputs: <c>sessionId</c>, <c>status</c> (<c>completed</c> only when accepted),
/// <c>outcome</c>, <c>documentId</c>, <c>documentJson</c>, <c>error</c>.</para>
/// </summary>
public static class IncidentStageBinding
{
    private const string AmbiguityAssessmentDocumentType = "ambiguity-assessment";

    public static void Build(IWorkflowBuilder builder, IncidentStageSpec spec)
    {
        builder.Name = spec.Name;
        builder.DefinitionId = spec.DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = spec.Description;

        // ── Inputs ──
        var sessionId       = builder.WithVariable<Guid>().Persisted();
        var incidentId      = builder.WithVariable<string>("IncidentId", "").Persisted();
        var scopedIssueId   = builder.WithVariable<string>("ScopedIssueId", "").Persisted();
        var repository      = builder.WithVariable<string>("Repository", "").Persisted();
        var workItemJson    = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var telemetry       = builder.WithVariable<string>("TelemetryContext", "").Persisted();
        var recentChanges   = builder.WithVariable<string>("RecentChanges", "").Persisted();
        var conventions     = builder.WithVariable<string>("Conventions", "").Persisted();
        var extraFindings   = builder.WithVariable<string>("ExtraFindings", "").Persisted();
        var rollbackSummary = builder.WithVariable<string>("RollbackSummary", "").Persisted();
        var tenantId        = builder.WithVariable<string>("TenantId", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>("DecisionExpiryMinutes", IncidentBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── Consumed documents ──
        // A plain loop, not a lambda: a lambda would capture `builder` into the closures below.
        var consumedJson = new Dictionary<string, Variable<string>>();
        foreach (var consumed in spec.Consumes)
            consumedJson[consumed.NodeId] = builder.WithVariable<string>(consumed.NodeId + "Json", "").Persisted();

        // ── Ambiguity assessment (39-25 leg 1) ──
        var assessmentFound = builder.WithVariable<bool>().Persisted();
        var assessmentJson  = builder.WithVariable<string>("AssessmentJson", "{}").Persisted();

        // ── Re-entry position ──
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson      = builder.WithVariable<string>().Persisted();
        var positionStage       = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        // ── Typed exit ──
        var lifecycleResult   = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var lifecycleAccepted = builder.WithVariable<bool>().Persisted();
        var lifecycleDrafted  = builder.WithVariable<bool>().Persisted();
        var exitOutcome       = builder.WithVariable<string>("ExitOutcome", "").Persisted();
        var exitDocId         = builder.WithVariable<string>("ExitDocId", "").Persisted();
        var documentJson      = builder.WithVariable<string>("DocumentJson", "").Persisted();
        var failureDetail     = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var outputStatus      = builder.WithVariable<string>().Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = sessionId,
            Value = new(ctx =>
            {
                var sid = ctx.GetInput<Guid>("sessionId");
                if (sid == Guid.Empty) sid = Guid.NewGuid();

                var repo = ctx.GetInput<string>("repository") ?? "";
                repository.Set(ctx, repo);
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                telemetry.Set(ctx, ctx.GetInput<string>("telemetryContext") ?? "");
                recentChanges.Set(ctx, ctx.GetInput<string>("recentChanges") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                extraFindings.Set(ctx, ctx.GetInput<string>("findings") ?? "");
                rollbackSummary.Set(ctx, ctx.GetInput<string>("rollbackSummary") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                acceptanceRulesJson.Set(ctx, ctx.GetInput<string>("acceptanceRulesJson") ?? "");
                decisionExpiryMinutes.Set(ctx, IncidentBindingHelper.ResolveDecisionExpiryMinutes(ctx.GetInput<object>("decisionExpiryMinutes")));

                var baseId = IncidentBindingHelper.ResolveIncidentId(
                    ctx.GetInput<string>("incidentId"), ctx.GetInput<string>("issueId"),
                    repo, ctx.GetInput<int>("issueNumber"), ctx.GetInput<string>("alertId"),
                    ctx.GetWorkflowExecutionContext().Id);
                incidentId.Set(ctx, baseId);
                scopedIssueId.Set(ctx, IncidentBindingHelper.StageIssueId(baseId, spec.Scope));
                return sid;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            DocumentType = new(spec.DocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var readPositionStage = new SetVariable
        {
            Id = "ReadPositionStage", Name = "Read Position Stage",
            Variable = positionStage,
            Value = new(ctx =>
            {
                var position = DocumentLifecycleHelper.DeserializeReEntryPosition(reEntryPositionJson.Get(ctx));
                return position?.ResumeAt switch
                {
                    LifecycleResumeStage.Complete => "complete",
                    LifecycleResumeStage.Accept => "accept",
                    LifecycleResumeStage.Review => "review",
                    _ => "produce",
                };
            })
        };
        readPositionStage.SetDisplayText("Read Position Stage");

        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        EmitDomainLifecycleEventActivity Emit(string id, string type, Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> detail, bool withDocument)
        {
            var e = new EmitDomainLifecycleEventActivity
            {
                Id = id, Name = "Emit " + type,
                EventType = new(type),
                IssueId = new(ctx => incidentId.Get(ctx)),
                Repository = new(ctx => repository.Get(ctx)),
                CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
                TenantId = new(ctx => tenantId.Get(ctx)),
                Detail = new(ctx => detail(ctx)),
            };
            if (withDocument) e.DocumentId = new(ctx => exitDocId.Get(ctx));
            e.SetDisplayText("Emit " + type);
            return e;
        }

        var emitStarted = Emit("EmitStageStarted", spec.Events.Started, _ => $"stage={spec.StageName}", withDocument: false);

        // Consumed documents: fetched on the BASE incident id plus the producer's scope.
        var fetches = spec.Consumes.Select(c =>
        {
            var json = consumedJson[c.NodeId];
            var fetch = new FetchLatestAcceptedDocumentActivity
            {
                Id = c.NodeId, Name = c.Name,
                IssueId = new(ctx => IncidentBindingHelper.StageIssueId(incidentId.Get(ctx) ?? "", c.Scope)),
                DocumentTypeKey = new(c.DocumentType),
                TenantId = new(ctx => tenantId.Get(ctx)),
                DocumentJson = new(json),
            };
            fetch.SetDisplayText(c.Name);
            return fetch;
        }).ToList();

        // 39-25 leg 1 — read on the BASE incident id; absent ⇒ no ambiguityScore key.
        var fetchAmbiguity = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchAmbiguityAssessment", Name = "Fetch Accepted Ambiguity Assessment",
            IssueId = new(ctx => incidentId.Get(ctx)),
            DocumentTypeKey = new(AmbiguityAssessmentDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(assessmentFound),
            DocumentJson = new(assessmentJson),
        };
        fetchAmbiguity.SetDisplayText("Fetch Accepted Ambiguity Assessment");

        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx =>
            {
                var stageInputs = new IncidentStageInputs(
                    workItemJson.Get(ctx) ?? "", telemetry.Get(ctx) ?? "", recentChanges.Get(ctx) ?? "",
                    conventions.Get(ctx) ?? "", extraFindings.Get(ctx) ?? "", rollbackSummary.Get(ctx) ?? "",
                    consumedJson.ToDictionary(kv => kv.Key, kv => kv.Value.Get(ctx) ?? ""));
                var input = new Dictionary<string, object>
                {
                    ["documentType"]          = spec.DocumentType,
                    ["producerRole"]          = spec.ProducerRole,
                    ["producerAction"]        = spec.ProducerAction,
                    ["producerVariablesJson"] = JsonSerializer.Serialize(spec.ProducerVariables(stageInputs)),
                    // Repair and revise notes land in a DECLARED prompt variable (the 39-15 lesson).
                    ["feedbackVariableName"]  = spec.FeedbackVariable,
                    ["issueId"]               = scopedIssueId.Get(ctx) ?? "",
                    ["documentRepository"] = repository.Get(ctx) ?? "",
                    ["correlationId"]         = scopedIssueId.Get(ctx) ?? "",
                    ["sessionId"]             = sessionId.Get(ctx),
                    ["tenantId"]              = tenantId.Get(ctx) ?? "",
                    ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                    // Nothing parks forever: the decision wait ends as decision-expired (review M6).
                    ["decisionExpiryMinutes"] = decisionExpiryMinutes.Get(ctx),
                };
                if (LifecycleBindingHelper.TryReadAssessmentScore(
                        assessmentFound.Get(ctx), assessmentJson.Get(ctx)) is double ambiguityScore)
                    input["ambiguityScore"] = ambiguityScore;
                return input;
            }),
            WaitForCompletion = new(true),
            Result = new(lifecycleResult),
        };
        dispatchLifecycle.SetDisplayText("Dispatch Document Lifecycle");

        var readLifecycleExit = new SetVariable
        {
            Id = "ReadLifecycleExit", Name = "Read Lifecycle Exit",
            Variable = documentJson,
            Value = new(ctx =>
            {
                var exit = LifecycleBindingHelper.ReadLifecycleResult(lifecycleResult.Get(ctx));
                var accepted = LifecycleBindingHelper.IsAccepted(exit);
                lifecycleAccepted.Set(ctx, accepted);
                lifecycleDrafted.Set(ctx, !string.IsNullOrWhiteSpace(exit.DocumentId));
                exitOutcome.Set(ctx, exit.Outcome ?? "");
                exitDocId.Set(ctx, exit.DocumentId ?? "");
                outputStatus.Set(ctx, accepted ? "completed" : exit.Status);
                failureDetail.Set(ctx, IncidentBindingHelper.BuildFailureDetail(spec.StageName, exit));
                return exit.DocumentJson ?? "";
            })
        };
        readLifecycleExit.SetDisplayText("Read Lifecycle Exit");

        var draftedGate = new FlowDecision(ctx => lifecycleDrafted.Get(ctx)) { Id = "DocumentDrafted", Name = "Drafted?" };
        draftedGate.SetDisplayText("Drafted?");
        var acceptedGate = new FlowDecision(ctx => lifecycleAccepted.Get(ctx)) { Id = "DocumentAccepted", Name = "Accepted?" };
        acceptedGate.SetDisplayText("Accepted?");

        var emitDrafted = Emit("EmitStageDrafted", spec.Events.Drafted, _ => $"stage={spec.StageName}", withDocument: true);
        var emitAccepted = Emit("EmitStageAccepted", spec.Events.Accepted, _ => $"stage={spec.StageName}", withDocument: true);
        var emitFailed = Emit("EmitStageFailed", spec.Events.Failed, ctx => failureDetail.Get(ctx), withDocument: true);

        var exposeOutput = new Sequence
        {
            Id = "ExposeOutput", Name = "Expose Output",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputSessionId", Name = "Output Session Id", OutputName = new("sessionId"), OutputValue = new(ctx => (object)sessionId.Get(ctx).ToString()) }, "Output Session Id"),
                WithLabel(new SetOutput { Id = "OutputStatus", Name = "Output Status", OutputName = new("status"), OutputValue = new(ctx => (object)(outputStatus.Get(ctx) ?? "")) }, "Output Status"),
                WithLabel(new SetOutput { Id = "OutputOutcome", Name = "Output Outcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(exitOutcome.Get(ctx) ?? "")) }, "Output Outcome"),
                WithLabel(new SetOutput { Id = "OutputDocumentId", Name = "Output Document Id", OutputName = new("documentId"), OutputValue = new(ctx => (object)(exitDocId.Get(ctx) ?? "")) }, "Output Document Id"),
                WithLabel(new SetOutput { Id = "OutputDocument", Name = "Output Document", OutputName = new("documentJson"), OutputValue = new(ctx => (object)(documentJson.Get(ctx) ?? "")) }, "Output Document"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(lifecycleAccepted.Get(ctx) ? "" : failureDetail.Get(ctx) ?? "")) }, "Output Error"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        var flowchart = new Flowchart
        {
            Id = spec.DefinitionId.Replace("-", "") + "Flowchart",
            Name = spec.Name + " Flowchart",
            Start = readInputs,
        };
        foreach (var a in new IActivity[] { readInputs, computeReEntry, readPositionStage, freshRun, emitStarted })
            flowchart.Activities.Add(a);
        foreach (var f in fetches) flowchart.Activities.Add(f);
        foreach (var a in new IActivity[] { fetchAmbiguity, dispatchLifecycle, readLifecycleExit, draftedGate, emitDrafted, acceptedGate, emitAccepted, emitFailed, exposeOutput })
            flowchart.Activities.Add(a);

        var c = flowchart.Connections;
        c.Add(new(readInputs, computeReEntry));
        c.Add(new(computeReEntry, readPositionStage));
        c.Add(new(readPositionStage, freshRun));
        c.Add(new(new FlowEndpoint(freshRun, "True"), new FlowEndpoint(emitStarted)));
        // Consumed documents are read on EVERY path that dispatches (a re-entered revise needs them
        // too); the ambiguity fetch is the dispatch's single predecessor, as in 41-9.
        IActivity previous = emitStarted;
        IActivity firstFetch = fetches.Count > 0 ? fetches[0] : fetchAmbiguity;
        if (fetches.Count > 0)
        {
            c.Add(new(emitStarted, fetches[0]));
            for (var i = 1; i < fetches.Count; i++) c.Add(new(fetches[i - 1], fetches[i]));
            previous = fetches[^1];
        }
        c.Add(new(previous, fetchAmbiguity));
        c.Add(new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(firstFetch)));
        c.Add(new(fetchAmbiguity, dispatchLifecycle));
        c.Add(new(dispatchLifecycle, readLifecycleExit));
        c.Add(new(readLifecycleExit, draftedGate));
        c.Add(new(new FlowEndpoint(draftedGate, "True"), new FlowEndpoint(emitDrafted)));
        c.Add(new(emitDrafted, acceptedGate));
        c.Add(new(new FlowEndpoint(draftedGate, "False"), new FlowEndpoint(acceptedGate)));
        c.Add(new(new FlowEndpoint(acceptedGate, "True"), new FlowEndpoint(emitAccepted)));
        c.Add(new(emitAccepted, exposeOutput));
        c.Add(new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(emitFailed)));
        c.Add(new(emitFailed, exposeOutput));

        builder.Root = flowchart;
    }
}
