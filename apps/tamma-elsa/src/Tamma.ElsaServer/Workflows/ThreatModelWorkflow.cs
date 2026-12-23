using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-19 — Threat Modeling: a thin binding over <see cref="DocumentLifecycleWorkflow"/> that
/// writes a <c>threat-model</c> document for an issue from the <c>(security, threat-model)</c> cell:
/// the assets the planned change puts at risk, the threats against each, the mitigation the plan
/// contains, and the risk left after it.
///
/// <para><b>Consumes</b> the issue's accepted <c>plan</c> (what is modelled, passed as the template's
/// <c>planJson</c>) and accepted <c>design</c> (in <c>contextFindings</c>), both optional. An absent
/// document is fine; a failed read ends the run failed with <c>THREAT_MODEL.AUTHORING.FAILED</c> naming why.</para>
///
/// <para><b>Only a person may accept open high risk.</b> A model with any threat whose risk left is
/// high or critical, or that has no mitigation, cannot be accepted by the orchestrator or the API,
/// whatever the autonomy level: the document type declares that rule and
/// <c>AcceptanceGuardrails.Clamp</c> enforces it inside the lifecycle. A fully mitigated model can be
/// accepted automatically. This binding adds no branch of its own for it.</para>
///
/// <para><b>Tools off.</b> The prompt, <c>security/threat-model</c> in the prompt store, declares
/// <c>enableTools: false</c> and this binding does not opt in. The model must credit only the
/// mitigations the plan contains; reading the code would let it credit ones the plan does not.</para>
///
/// <para><b>Plain issue id.</b> <c>threat-model</c> has exactly one producer, so the re-entry read and
/// the lifecycle use the issue id as it is (no producer scope).</para>
///
/// <para><b>Bounded wait.</b> <c>decisionExpiryMinutes</c> (caller's value, else 24 hours) bounds the
/// accept decision; an unanswered model ends <c>decision-expired</c> with <c>THREAT_MODEL.AUTHORING.FAILED</c>.</para>
///
/// <para><b>Resumable.</b> <c>[ResumeBehavior(LatestStateReEntry)]</c> with a
/// <see cref="ComputeReEntryPositionActivity"/> node; the accept gate suspends in the lifecycle child.
/// No <see cref="Finish"/>, no <c>llm-call</c>, no validate/retry plumbing.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class ThreatModelWorkflow : WorkflowBase
{
    public const string DefinitionId = "threat-model";

    private const string ThreatModelDocumentType = "threat-model";
    private const string PlanDocumentType = "plan";
    private const string DesignDocumentType = "design";
    private const string AmbiguityAssessmentDocumentType = "ambiguity-assessment";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Threat Modeling";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Write a threat model for an issue's planned change via the generic document lifecycle (produce → validate → review → revise → accept); open high risk needs a person to accept";

        // ── Inputs ─────────────────────────────────────────────────────
        var sessionId     = builder.WithVariable<Guid>().Persisted();
        var issueId       = builder.WithVariable<string>("IssueId", "").Persisted();
        var issueTitle    = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var repository    = builder.WithVariable<string>("Repository", "").Persisted();
        var workItemJson  = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions   = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId      = builder.WithVariable<string>("TenantId", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>(
            "DecisionExpiryMinutes", LifecycleBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── Consumed upstream documents ────────────────────────────────
        var planFound     = builder.WithVariable<bool>().Persisted();
        var planDocId     = builder.WithVariable<string>("PlanDocId", "").Persisted();
        var planJson      = builder.WithVariable<string>("PlanJson", "").Persisted();
        var planLineage   = builder.WithVariable<string>().Persisted();
        var planReadFailed = builder.WithVariable<bool>().Persisted();
        var planReadError = builder.WithVariable<string>("PlanReadError", "").Persisted();
        var designFound   = builder.WithVariable<bool>().Persisted();
        var designDocId   = builder.WithVariable<string>("DesignDocId", "").Persisted();
        var designJson    = builder.WithVariable<string>("DesignJson", "").Persisted();
        var designLineage = builder.WithVariable<string>().Persisted();
        var designReadFailed = builder.WithVariable<bool>().Persisted();
        var designReadError = builder.WithVariable<string>("DesignReadError", "").Persisted();
        var consumedReadable = builder.WithVariable<bool>().Persisted();

        // ── Story 39-25 — threaded ambiguity score (leg 1) ─────────────
        var assessmentFound = builder.WithVariable<bool>().Persisted();
        var assessmentJson  = builder.WithVariable<string>("AssessmentJson", "{}").Persisted();

        // ── 39-10 re-entry position ────────────────────────────────────
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson  = builder.WithVariable<string>().Persisted();
        var positionStage   = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        // ── Dispatched-workflow result + typed exit ────────────────────
        var lifecycleResult   = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var lifecycleAccepted = builder.WithVariable<bool>().Persisted();
        var lifecycleDrafted  = builder.WithVariable<bool>().Persisted();
        var exitOutcome       = builder.WithVariable<string>("ExitOutcome", "").Persisted();
        var exitDocId         = builder.WithVariable<string>("ExitDocId", "").Persisted();
        var threatModelJson   = builder.WithVariable<string>("ThreatModelJson", "{}").Persisted();
        var threatCount       = builder.WithVariable<int>().Persisted();
        var openHighRiskCount = builder.WithVariable<int>().Persisted();
        var parentDocumentId  = builder.WithVariable<string>("ParentDocumentId", "").Persisted();
        var failureDetail     = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var outputStatus      = builder.WithVariable<string>().Persisted();
        var inputsValid       = builder.WithVariable<bool>().Persisted();

        // ── Step 1: Read inputs ────────────────────────────────────────
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = issueId,
            Value = new(ctx =>
            {
                var sid = ctx.GetInput<Guid>("sessionId");
                if (sid == Guid.Empty) sid = Guid.NewGuid();
                sessionId.Set(ctx, sid);

                var repo = ctx.GetInput<string>("repository") ?? "";
                repository.Set(ctx, repo);
                issueTitle.Set(ctx, ctx.GetInput<string>("issueTitle") ?? "");
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                // A run with no verified tenant stops here, loudly, before any read.
                try
                {
                    tenantId.Set(ctx, TenantRunScope.Require(ctx.GetInput<string>("tenantId")).ToString("D"));
                    inputsValid.Set(ctx, true);
                }
                catch (InvalidOperationException ex)
                {
                    tenantId.Set(ctx, "");
                    inputsValid.Set(ctx, false);
                    failureDetail.Set(ctx, ex.Message);
                    outputStatus.Set(ctx, "failed");
                }
                acceptanceRulesJson.Set(ctx, ctx.GetInput<string>("acceptanceRulesJson") ?? "");
                decisionExpiryMinutes.Set(ctx, LifecycleBindingHelper.ResolveDecisionExpiryMinutes(
                    ctx.GetInput<object>("decisionExpiryMinutes")));

                var explicitIssueId = ctx.GetInput<string>("issueId") ?? "";
                return string.IsNullOrWhiteSpace(explicitIssueId)
                    ? CreationBindingHelper.DeriveIssueId(repo, ctx.GetInput<int>("issueNumber"))
                    : explicitIssueId;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var inputsValidGate = new FlowDecision(ctx => inputsValid.Get(ctx))
        { Id = "InputsValid", Name = "Inputs Valid?" };
        inputsValidGate.SetDisplayText("Inputs Valid?");

        // ── Step 2: 39-10 re-entry position ────────────────────────────
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentType = new(ThreatModelDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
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

        // ── Step 3: FreshRun gate — a re-entry is not a new threat model ──
        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        var emitStarted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitThreatModelStarted", Name = "Emit Threat Model Started",
            EventType = new(ThreatModelEvents.Started),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => issueTitle.Get(ctx)),
        };
        emitStarted.SetDisplayText("Emit Threat Model Started");

        var fetchPlan = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchConsumedPlan", Name = "Fetch Accepted Plan",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(PlanDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(planFound),
            DocumentId = new(planDocId),
            DocumentJson = new(planJson),
            LineageJson = new(planLineage),
            ReadFailed = new(planReadFailed),
            ReadError = new(planReadError),
        };
        fetchPlan.SetDisplayText("Fetch Accepted Plan");

        var fetchDesign = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchConsumedDesign", Name = "Fetch Accepted Design",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(DesignDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(designFound),
            DocumentId = new(designDocId),
            DocumentJson = new(designJson),
            LineageJson = new(designLineage),
            ReadFailed = new(designReadFailed),
            ReadError = new(designReadError),
        };
        fetchDesign.SetDisplayText("Fetch Accepted Design");

        // A failed read (not an absent document) ends the run failed: the model credits only the
        // plan's mitigations and takes the plan as its lineage parent.
        var readConsumedContext = new SetVariable
        {
            Id = "ReadConsumedContext", Name = "Read Consumed Context",
            Variable = consumedReadable,
            Value = new(ctx =>
            {
                var detail = ThreatModelBindingHelper.DescribeReadFailure(
                    planReadFailed.Get(ctx), planReadError.Get(ctx),
                    designReadFailed.Get(ctx), designReadError.Get(ctx));
                if (detail.Length == 0)
                    return true;
                failureDetail.Set(ctx, detail);
                outputStatus.Set(ctx, "failed");
                return false;
            })
        };
        readConsumedContext.SetDisplayText("Read Consumed Context");

        var consumedReadableGate = new FlowDecision(ctx => consumedReadable.Get(ctx))
        { Id = "ConsumedReadable", Name = "Consumed Documents Readable?" };
        consumedReadableGate.SetDisplayText("Consumed Documents Readable?");

        // Story 39-25 (leg 1): no accepted assessment ⇒ the key is omitted.
        var fetchAmbiguityAssessment = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchAmbiguityAssessment", Name = "Fetch Accepted Ambiguity Assessment",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(AmbiguityAssessmentDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(assessmentFound),
            DocumentJson = new(assessmentJson),
        };
        fetchAmbiguityAssessment.SetDisplayText("Fetch Accepted Ambiguity Assessment");

        // ── Step 4: Dispatch the generic document lifecycle ────────────
        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["documentType"]          = ThreatModelDocumentType,
                    ["producerRole"]          = AgentRole.Security.ToWire(),
                    ["producerAction"]        = AgentAction.ThreatModel.ToWire(),
                    ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                        ["planJson"] = ThreatModelBindingHelper.PlanForTemplate(planJson.Get(ctx)),
                        ["contextFindings"] = ThreatModelBindingHelper.BuildContextFindings(designJson.Get(ctx)),
                        ["conventions"] = conventions.Get(ctx) ?? "",
                    }),
                    // Repair and revise notes land in the declared carrier.
                    ["feedbackVariableName"]  = "contextFindings",
                    ["sessionId"]             = sessionId.Get(ctx),
                    ["parentDocumentId"]      = ThreatModelBindingHelper.ChooseParentDocumentId(
                                                    planDocId.Get(ctx), designDocId.Get(ctx)),
                    ["issueId"]               = issueId.Get(ctx) ?? "",
                    ["documentRepository"] = repository.Get(ctx) ?? "",
                    ["correlationId"]         = issueId.Get(ctx) ?? "",
                    ["tenantId"]              = tenantId.Get(ctx) ?? "",
                    ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                    // Bounded wait: an unanswered model escalates as decision-expired.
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

        // ── Step 5: Read the typed lifecycle exit (fail-closed) ────────
        var readLifecycleExit = new SetVariable
        {
            Id = "ReadLifecycleExit", Name = "Read Lifecycle Exit",
            Variable = threatModelJson,
            Value = new(ctx =>
            {
                var exit = LifecycleBindingHelper.ReadLifecycleResult(lifecycleResult.Get(ctx));
                var accepted = LifecycleBindingHelper.IsAccepted(exit);

                lifecycleAccepted.Set(ctx, accepted);
                lifecycleDrafted.Set(ctx, !string.IsNullOrWhiteSpace(exit.DocumentId));
                exitOutcome.Set(ctx, exit.Outcome ?? "");
                exitDocId.Set(ctx, exit.DocumentId ?? "");
                outputStatus.Set(ctx, accepted ? "completed" : exit.Status);
                failureDetail.Set(ctx, CreationBindingHelper.BuildFailureDetail(exit));
                threatCount.Set(ctx, ThreatModelBindingHelper.CountThreats(exit.DocumentJson));
                openHighRiskCount.Set(ctx, ThreatModelBindingHelper.OpenHighRiskThreatIds(exit.DocumentJson).Count);
                parentDocumentId.Set(ctx, ThreatModelBindingHelper.ChooseParentDocumentId(
                    planDocId.Get(ctx), designDocId.Get(ctx)));

                return ThreatModelBindingHelper.ProjectThreatModel(exit.DocumentJson);
            })
        };
        readLifecycleExit.SetDisplayText("Read Lifecycle Exit");

        // ── Step 6: routing (typed values only) ────────────────────────
        var draftedGate = new FlowDecision(ctx => lifecycleDrafted.Get(ctx))
        { Id = "DocumentDrafted", Name = "Drafted?" };
        draftedGate.SetDisplayText("Drafted?");

        var acceptedGate = new FlowDecision(ctx => lifecycleAccepted.Get(ctx))
        { Id = "LifecycleAccepted", Name = "Accepted?" };
        acceptedGate.SetDisplayText("Accepted?");

        var emitDrafted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitThreatModelDrafted", Name = "Emit Threat Model Drafted",
            EventType = new(ThreatModelEvents.Drafted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{threatCount.Get(ctx)} threats drafted, {openHighRiskCount.Get(ctx)} with high risk left"),
            DataJson = new(ctx => ThreatModelBindingHelper.BuildDraftedDataJson(
                planDocId.Get(ctx), designDocId.Get(ctx), threatModelJson.Get(ctx))),
        };
        emitDrafted.SetDisplayText("Emit Threat Model Drafted");

        var emitAccepted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitThreatModelAccepted", Name = "Emit Threat Model Accepted",
            EventType = new(ThreatModelEvents.Accepted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{threatCount.Get(ctx)} threats accepted, {openHighRiskCount.Get(ctx)} with high risk left"),
            DataJson = new(ctx => ThreatModelBindingHelper.BuildAcceptedDataJson(threatModelJson.Get(ctx))),
        };
        emitAccepted.SetDisplayText("Emit Threat Model Accepted");

        var emitFailed = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitThreatModelFailed", Name = "Emit Threat Model Failed",
            EventType = new(ThreatModelEvents.Failed),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => failureDetail.Get(ctx)),
        };
        emitFailed.SetDisplayText("Emit Threat Model Failed");

        // ── Step 7: Expose output — the single terminal region ─────────
        var exposeOutput = new Sequence
        {
            Id = "ExposeOutput", Name = "Expose Output",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputSessionId", Name = "Output Session Id", OutputName = new("sessionId"), OutputValue = new(ctx => (object)sessionId.Get(ctx).ToString()) }, "Output Session Id"),
                WithLabel(new SetOutput { Id = "OutputStatus", Name = "Output Status", OutputName = new("status"), OutputValue = new(ctx => (object)(outputStatus.Get(ctx) ?? "")) }, "Output Status"),
                WithLabel(new SetOutput { Id = "OutputOutcome", Name = "Output Outcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(exitOutcome.Get(ctx) ?? "")) }, "Output Outcome"),
                WithLabel(new SetOutput { Id = "OutputDocumentId", Name = "Output Document Id", OutputName = new("documentId"), OutputValue = new(ctx => (object)(exitDocId.Get(ctx) ?? "")) }, "Output Document Id"),
                WithLabel(new SetOutput { Id = "OutputParentDocumentId", Name = "Output Parent Document Id", OutputName = new("parentDocumentId"), OutputValue = new(ctx => (object)(parentDocumentId.Get(ctx) ?? "")) }, "Output Parent Document Id"),
                WithLabel(new SetOutput { Id = "OutputThreatModel", Name = "Output Threat Model", OutputName = new("threatModelJson"), OutputValue = new(ctx => (object)(threatModelJson.Get(ctx) ?? "{}")) }, "Output Threat Model"),
                WithLabel(new SetOutput { Id = "OutputOpenHighRiskCount", Name = "Output Open High Risk Count", OutputName = new("openHighRiskCount"), OutputValue = new(ctx => (object)openHighRiskCount.Get(ctx)) }, "Output Open High Risk Count"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(lifecycleAccepted.Get(ctx) ? "" : failureDetail.Get(ctx) ?? "")) }, "Output Error"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        // ── Build the flowchart ────────────────────────────────────────
        builder.Root = new Flowchart
        {
            Id = "ThreatModelFlowchart",
            Name = "Threat Model Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsValidGate, computeReEntry, readPositionStage, freshRun,
                emitStarted, fetchPlan, fetchDesign, readConsumedContext, consumedReadableGate,
                fetchAmbiguityAssessment,
                dispatchLifecycle, readLifecycleExit,
                draftedGate, emitDrafted, acceptedGate, emitAccepted, emitFailed,
                exposeOutput,
            },
            Connections =
            {
                new(readInputs, inputsValidGate),
                new(new FlowEndpoint(inputsValidGate, "True"),  new FlowEndpoint(computeReEntry)),
                new(new FlowEndpoint(inputsValidGate, "False"), new FlowEndpoint(emitFailed)),
                new(computeReEntry, readPositionStage),
                new(readPositionStage, freshRun),

                new(new FlowEndpoint(freshRun, "True"),  new FlowEndpoint(emitStarted)),
                new(emitStarted, fetchPlan),
                // A re-entry reads the consumed documents too: without them a revision after a
                // crash loses its inputs and its lineage parent. Only STARTED is fresh-run only.
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(fetchPlan)),
                new(fetchPlan, fetchDesign),
                new(fetchDesign, readConsumedContext),
                new(readConsumedContext, consumedReadableGate),
                new(new FlowEndpoint(consumedReadableGate, "True"),  new FlowEndpoint(fetchAmbiguityAssessment)),
                new(new FlowEndpoint(consumedReadableGate, "False"), new FlowEndpoint(emitFailed)),
                new(fetchAmbiguityAssessment, dispatchLifecycle),

                new(dispatchLifecycle, readLifecycleExit),
                new(readLifecycleExit, draftedGate),

                new(new FlowEndpoint(draftedGate, "True"),  new FlowEndpoint(emitDrafted)),
                new(emitDrafted, acceptedGate),
                new(new FlowEndpoint(draftedGate, "False"), new FlowEndpoint(acceptedGate)),

                new(new FlowEndpoint(acceptedGate, "True"),  new FlowEndpoint(emitAccepted)),
                new(emitAccepted, exposeOutput),
                new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(emitFailed)),
                new(emitFailed, exposeOutput),
            }
        };
    }
}
