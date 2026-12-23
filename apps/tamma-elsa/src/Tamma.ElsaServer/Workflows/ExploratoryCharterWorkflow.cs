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
/// Story 41-14 — Exploratory Test Charter: a thin binding over <see cref="DocumentLifecycleWorkflow"/>
/// that writes an exploratory-testing charter for an issue as a <c>findings</c> document from the
/// <c>(tester, exploratory-test)</c> cell. The charter's mission is the document's <c>topic</c>, its
/// overview the <c>summary</c>, and each area to explore one entry in <c>findings[]</c>, citing what the
/// area rests on (a test-plan line, an acceptance criterion, a file the work item names).
///
/// <para><b>Charter only.</b> This cell runs with tools off because its prompt,
/// <c>tester/exploratory-test</c> in the prompt store, declares <c>enableTools: false</c>. (The lifecycle also
/// asks for no tools, since this binding does not pass <c>producerEnableTools</c>, and <c>llm-call</c>
/// runs tools only when both the caller and the template allow them, so a tenant prompt override
/// cannot turn them on either.)
/// Without tools the cell cannot exercise the system, so a "session result" from it would be made up. The prompt therefore asks for the
/// charter and forbids reporting observations. Running the session (tool-enabled exploration) waits
/// for Epic 42.</para>
///
/// <para><b>Producer-scoped id.</b> <c>findings</c> has other producers, and the accepted read has no
/// producer filter, so the re-entry read and the lifecycle use
/// <c>{issueId}#exploratory-charter</c>. The consumed test plan, acceptance criteria and ambiguity
/// assessment are read at the base issue id.</para>
///
/// <para><b>Bounded wait.</b> <c>decisionExpiryMinutes</c> (caller's value, else 24 hours) bounds the
/// accept decision; an unanswered charter ends <c>decision-expired</c> with
/// <c>EXPLORATORY.CHARTER.FAILED</c>.</para>
///
/// <para><b>Resumable.</b> <c>[ResumeBehavior(LatestStateReEntry)]</c> with a
/// <see cref="ComputeReEntryPositionActivity"/> node; the accept gate suspends in the lifecycle child.
/// No <see cref="Finish"/>, no <c>llm-call</c>, no validate/retry plumbing.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class ExploratoryCharterWorkflow : WorkflowBase
{
    public const string DefinitionId = "exploratory-charter";

    private const string FindingsDocumentType = "findings";
    private const string TestPlanDocumentType = "test-plan";
    private const string AcceptanceCriteriaDocumentType = "acceptance-criteria";
    private const string AmbiguityAssessmentDocumentType = "ambiguity-assessment";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Exploratory Test Charter";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Write an exploratory-testing charter for an issue as a Findings document via the generic document lifecycle (produce → validate → review → revise → accept); the session itself waits for Epic 42";

        // ── Inputs ─────────────────────────────────────────────────────
        var sessionId     = builder.WithVariable<Guid>().Persisted();
        var issueId       = builder.WithVariable<string>("IssueId", "").Persisted();
        var scopedIssueId = builder.WithVariable<string>("ScopedIssueId", "").Persisted();
        var issueTitle    = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var repository    = builder.WithVariable<string>("Repository", "").Persisted();
        var workItemJson  = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var testTarget    = builder.WithVariable<string>("TestTarget", "").Persisted();
        var conventions   = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId      = builder.WithVariable<string>("TenantId", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>(
            "DecisionExpiryMinutes", LifecycleBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── Consumed upstream documents (base issue id) ────────────────
        var testPlanFound   = builder.WithVariable<bool>().Persisted();
        var testPlanDocId   = builder.WithVariable<string>("TestPlanDocId", "").Persisted();
        var testPlanJson    = builder.WithVariable<string>("TestPlanJson", "").Persisted();
        var testPlanLineage = builder.WithVariable<string>().Persisted();
        var criteriaFound   = builder.WithVariable<bool>().Persisted();
        var criteriaDocId   = builder.WithVariable<string>("CriteriaDocId", "").Persisted();
        var criteriaJson    = builder.WithVariable<string>("CriteriaJson", "").Persisted();
        var criteriaLineage = builder.WithVariable<string>().Persisted();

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
        var charterJson       = builder.WithVariable<string>("CharterJson", "{}").Persisted();
        var areaCount         = builder.WithVariable<int>().Persisted();
        var parentDocumentId  = builder.WithVariable<string>("ParentDocumentId", "").Persisted();
        var failureDetail     = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var outputStatus      = builder.WithVariable<string>().Persisted();
        var inputsValid       = builder.WithVariable<bool>().Persisted();
        var testPlanReadFailed = builder.WithVariable<bool>().Persisted();
        var testPlanReadError = builder.WithVariable<string>("TestPlanReadError", "").Persisted();
        var criteriaReadFailed = builder.WithVariable<bool>().Persisted();
        var criteriaReadError = builder.WithVariable<string>("CriteriaReadError", "").Persisted();
        var consumedReadable  = builder.WithVariable<bool>().Persisted();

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
                testTarget.Set(ctx, ctx.GetInput<string>("testTarget") ?? "");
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
                var baseIssueId = string.IsNullOrWhiteSpace(explicitIssueId)
                    ? CreationBindingHelper.DeriveIssueId(repo, ctx.GetInput<int>("issueNumber"))
                    : explicitIssueId;
                scopedIssueId.Set(ctx, ExploratoryCharterBindingHelper.LifecycleIssueId(baseIssueId));
                return baseIssueId;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var inputsValidGate = new FlowDecision(ctx => inputsValid.Get(ctx))
        { Id = "InputsValid", Name = "Inputs Valid?" };
        inputsValidGate.SetDisplayText("Inputs Valid?");

        // ── Step 2: 39-10 re-entry position (scoped id) ────────────────
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            DocumentType = new(FindingsDocumentType),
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

        // ── Step 3: FreshRun gate — a re-entry is not a new charter run ──
        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        var emitStarted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitCharterStarted", Name = "Emit Charter Started",
            EventType = new(ExploratoryCharterEvents.Started),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => issueTitle.Get(ctx)),
        };
        emitStarted.SetDisplayText("Emit Charter Started");

        var fetchTestPlan = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchConsumedTestPlan", Name = "Fetch Accepted Test Plan",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(TestPlanDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(testPlanFound),
            DocumentId = new(testPlanDocId),
            DocumentJson = new(testPlanJson),
            LineageJson = new(testPlanLineage),
            ReadFailed = new(testPlanReadFailed),
            ReadError = new(testPlanReadError),
        };
        fetchTestPlan.SetDisplayText("Fetch Accepted Test Plan");

        var fetchCriteria = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchConsumedAcceptanceCriteria", Name = "Fetch Accepted Acceptance Criteria",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(AcceptanceCriteriaDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(criteriaFound),
            DocumentId = new(criteriaDocId),
            DocumentJson = new(criteriaJson),
            LineageJson = new(criteriaLineage),
            ReadFailed = new(criteriaReadFailed),
            ReadError = new(criteriaReadError),
        };
        fetchCriteria.SetDisplayText("Fetch Accepted Acceptance Criteria");

        // A failed read (not an absent document) ends the run failed: the charter cites the test
        // plan and takes it as its lineage parent.
        var readConsumedContext = new SetVariable
        {
            Id = "ReadConsumedContext", Name = "Read Consumed Context",
            Variable = consumedReadable,
            Value = new(ctx =>
            {
                var detail = ExploratoryCharterBindingHelper.DescribeReadFailure(
                    testPlanReadFailed.Get(ctx), testPlanReadError.Get(ctx),
                    criteriaReadFailed.Get(ctx), criteriaReadError.Get(ctx));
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

        // Story 39-25 (leg 1), at the BASE issue id: no accepted assessment ⇒ the key is omitted.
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
                    ["documentType"]          = FindingsDocumentType,
                    ["producerRole"]          = AgentRole.Tester.ToWire(),
                    ["producerAction"]        = AgentAction.ExploratoryTest.ToWire(),
                    ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                        ["testTarget"] = testTarget.Get(ctx) ?? "",
                        ["contextFindings"] = ExploratoryCharterBindingHelper.BuildContextFindings(
                            testPlanJson.Get(ctx), criteriaJson.Get(ctx)),
                        ["conventions"] = conventions.Get(ctx) ?? "",
                    }),
                    // Repair and revise notes land in the declared carrier.
                    ["feedbackVariableName"]  = "contextFindings",
                    ["sessionId"]             = sessionId.Get(ctx),
                    ["parentDocumentId"]      = ExploratoryCharterBindingHelper.ChooseParentDocumentId(
                                                    testPlanDocId.Get(ctx), criteriaDocId.Get(ctx)),
                    ["issueId"]               = scopedIssueId.Get(ctx) ?? "",
                    ["documentRepository"] = repository.Get(ctx) ?? "",
                    ["correlationId"]         = scopedIssueId.Get(ctx) ?? "",
                    ["tenantId"]              = tenantId.Get(ctx) ?? "",
                    ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                    // Bounded wait: an unanswered charter escalates as decision-expired.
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
            Variable = charterJson,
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
                areaCount.Set(ctx, ExploratoryCharterBindingHelper.CountCharterAreas(exit.DocumentJson));
                parentDocumentId.Set(ctx, ExploratoryCharterBindingHelper.ChooseParentDocumentId(
                    testPlanDocId.Get(ctx), criteriaDocId.Get(ctx)));

                return ExploratoryCharterBindingHelper.ProjectCharter(exit.DocumentJson);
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
            Id = "EmitCharterDrafted", Name = "Emit Charter Drafted",
            EventType = new(ExploratoryCharterEvents.Drafted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{areaCount.Get(ctx)} charter areas drafted"),
            DataJson = new(ctx => ExploratoryCharterBindingHelper.BuildConsumedIdsJson(
                testPlanDocId.Get(ctx), criteriaDocId.Get(ctx))),
        };
        emitDrafted.SetDisplayText("Emit Charter Drafted");

        var emitAccepted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitCharterAccepted", Name = "Emit Charter Accepted",
            EventType = new(ExploratoryCharterEvents.Accepted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{areaCount.Get(ctx)} charter areas accepted"),
        };
        emitAccepted.SetDisplayText("Emit Charter Accepted");

        var emitFailed = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitCharterFailed", Name = "Emit Charter Failed",
            EventType = new(ExploratoryCharterEvents.Failed),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => failureDetail.Get(ctx)),
        };
        emitFailed.SetDisplayText("Emit Charter Failed");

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
                WithLabel(new SetOutput { Id = "OutputCharter", Name = "Output Charter", OutputName = new("charterJson"), OutputValue = new(ctx => (object)(charterJson.Get(ctx) ?? "{}")) }, "Output Charter"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(lifecycleAccepted.Get(ctx) ? "" : failureDetail.Get(ctx) ?? "")) }, "Output Error"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        // ── Build the flowchart ────────────────────────────────────────
        builder.Root = new Flowchart
        {
            Id = "ExploratoryCharterFlowchart",
            Name = "Exploratory Charter Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsValidGate, computeReEntry, readPositionStage, freshRun,
                emitStarted, fetchTestPlan, fetchCriteria, readConsumedContext, consumedReadableGate,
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
                new(emitStarted, fetchTestPlan),
                // A re-entry reads the consumed documents too: without them a revision after a
                // crash loses its context and its lineage parent. Only STARTED is fresh-run only.
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(fetchTestPlan)),
                new(fetchTestPlan, fetchCriteria),
                new(fetchCriteria, readConsumedContext),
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
