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
/// Story 41-13 — Test-Plan Authoring: a thin binding over <see cref="DocumentLifecycleWorkflow"/>
/// that produces a typed <see cref="Tamma.Core.Documents.Types.TestPlan"/> (scope, ranked risk
/// areas, strategy lines with coverage targets, environments, entry and exit criteria) from the
/// <c>(tester, plan-test-strategy)</c> cell. It is the strategy above the executable cases that
/// <c>test-case-creation</c> writes.
///
/// <para><b>Consumes.</b> The accepted <c>acceptance-criteria</c> (41-2) and <c>findings</c> of
/// the issue, both optional and both read through the fail-closed
/// <see cref="FetchLatestAcceptedDocumentActivity"/>. Both bodies ride the one declared
/// <c>contextFindings</c> carrier. The story also lists the <c>plan</c>; it is not read, because
/// the two <c>plan</c> producers store theirs under producer-scoped ids (39-15 D2), so a read by
/// the bare issue id is not a reliable handle.</para>
///
/// <para><b>Trace to criteria (AC2).</b> The accepted criteria body is handed to the lifecycle as
/// <c>validationContextJson</c>. <c>TestPlanDocumentType.ValidateWithContext</c> then rejects a
/// strategy line that cites an unknown criterion and a criterion no line cites, and the lifecycle
/// repairs the draft like any other validation failure. No accepted criteria ⇒ the plan is checked
/// on its own.</para>
///
/// <para><b>Bounded wait.</b> A person accepts the plan at 70–84 autonomy. The binding passes
/// <c>decisionExpiryMinutes</c> (caller's value, else 24 hours) to the lifecycle, so an unanswered
/// plan ends <c>decision-expired</c> with a loud <c>TEST_PLAN.AUTHORING.FAILED</c>.</para>
///
/// <para><b>Resumable.</b> <c>[ResumeBehavior(LatestStateReEntry)]</c> with a
/// <see cref="ComputeReEntryPositionActivity"/> node. The binding owns no bookmark: the accept
/// gate suspends in the dispatched lifecycle, which this workflow awaits. No <see cref="Finish"/>,
/// no <c>llm-call</c>, no validate/retry plumbing.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class TestPlanAuthoringWorkflow : WorkflowBase
{
    public const string DefinitionId = "test-plan-authoring";

    private const string TestPlanDocumentType = "test-plan";
    private const string AcceptanceCriteriaDocumentType = "acceptance-criteria";
    private const string FindingsDocumentType = "findings";
    private const string AmbiguityAssessmentDocumentType = "ambiguity-assessment";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Test Plan Authoring";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Author a risk-based test plan for an issue as a typed TestPlan document via the generic document lifecycle (produce → validate → review → revise → accept)";

        // ── Inputs ─────────────────────────────────────────────────────
        var sessionId    = builder.WithVariable<Guid>().Persisted();
        var issueId      = builder.WithVariable<string>("IssueId", "").Persisted();
        var issueTitle   = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var repository   = builder.WithVariable<string>("Repository", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions  = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId     = builder.WithVariable<string>("TenantId", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>(
            "DecisionExpiryMinutes", LifecycleBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── Consumed upstream documents ────────────────────────────────
        var criteriaFound   = builder.WithVariable<bool>().Persisted();
        var criteriaDocId   = builder.WithVariable<string>("CriteriaDocId", "").Persisted();
        var criteriaJson    = builder.WithVariable<string>("CriteriaJson", "").Persisted();
        var criteriaLineage = builder.WithVariable<string>().Persisted();
        var findingsFound   = builder.WithVariable<bool>().Persisted();
        var findingsDocId   = builder.WithVariable<string>("FindingsDocId", "").Persisted();
        var findingsJson    = builder.WithVariable<string>("FindingsJson", "").Persisted();
        var findingsLineage = builder.WithVariable<string>().Persisted();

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
        var testPlanJson      = builder.WithVariable<string>("TestPlanJson", "{}").Persisted();
        var strategyLineCount = builder.WithVariable<int>().Persisted();
        var parentDocumentId  = builder.WithVariable<string>("ParentDocumentId", "").Persisted();
        var failureDetail     = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var outputStatus      = builder.WithVariable<string>().Persisted();

        // ── Review F5 / F2 / F3 — fail-closed preconditions ────────────
        var inputsValid       = builder.WithVariable<bool>().Persisted();
        var criteriaReadFailed = builder.WithVariable<bool>().Persisted();
        var criteriaReadError = builder.WithVariable<string>("CriteriaReadError", "").Persisted();
        var coverageState     = builder.WithVariable<string>("CoverageState", "").Persisted();
        var coverageReason    = builder.WithVariable<string>("CoverageReason", "").Persisted();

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
                // A run with no verified tenant stops here, loudly, before any read (review F5).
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

                // test-plan has one producing cell per issue, so the lifecycle keys on the bare
                // issue id (no producer scope suffix).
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
            DocumentType = new(TestPlanDocumentType),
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

        // ── Step 3: FreshRun gate — a re-entry is not a new authoring run ──
        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        var emitStarted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitTestPlanStarted", Name = "Emit Test Plan Started",
            EventType = new(TestPlanEvents.Started),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => issueTitle.Get(ctx)),
        };
        emitStarted.SetDisplayText("Emit Test Plan Started");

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

        var fetchFindings = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchConsumedFindings", Name = "Fetch Accepted Findings",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentTypeKey = new(FindingsDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(findingsFound),
            DocumentId = new(findingsDocId),
            DocumentJson = new(findingsJson),
            LineageJson = new(findingsLineage),
        };
        fetchFindings.SetDisplayText("Fetch Accepted Findings");

        // Story 39-25 (leg 1): no accepted assessment ⇒ the ambiguityScore key is omitted.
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

        // ── Step 3b: can the coverage check run? (review F2/F3) ────────
        // Absent criteria: record the skipped check and write the plan from the issue alone.
        // A failed read, or a found document with no readable criteria: record the skipped
        // check and end failed — never a plan checked for shape only.
        var readCoverageContext = new SetVariable
        {
            Id = "ReadCoverageContext", Name = "Read Coverage Context",
            Variable = coverageState,
            Value = new(ctx =>
            {
                var context = TestPlanBindingHelper.ClassifyCoverageContext(
                    criteriaFound.Get(ctx), criteriaReadFailed.Get(ctx),
                    criteriaReadError.Get(ctx), criteriaJson.Get(ctx));
                coverageReason.Set(ctx, context.Reason);
                if (context.State is TestPlanBindingHelper.CoverageContextState.ReadFailed
                    or TestPlanBindingHelper.CoverageContextState.Unusable)
                {
                    failureDetail.Set(ctx, context.Reason);
                    outputStatus.Set(ctx, "failed");
                }
                return context.State.ToString();
            })
        };
        readCoverageContext.SetDisplayText("Read Coverage Context");

        var coverageCheckable = new FlowDecision(ctx =>
            coverageState.Get(ctx) == nameof(TestPlanBindingHelper.CoverageContextState.Usable))
        { Id = "CoverageCheckable", Name = "Coverage Checkable?" };
        coverageCheckable.SetDisplayText("Coverage Checkable?");

        var emitCoverageSkipped = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitCoverageCheckSkipped", Name = "Emit Coverage Check Skipped",
            EventType = new(TestPlanEvents.CoverageCheckSkipped),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => coverageReason.Get(ctx)),
        };
        emitCoverageSkipped.SetDisplayText("Emit Coverage Check Skipped");

        var criteriaAbsent = new FlowDecision(ctx =>
            coverageState.Get(ctx) == nameof(TestPlanBindingHelper.CoverageContextState.Absent))
        { Id = "CriteriaAbsent", Name = "No Criteria To Check?" };
        criteriaAbsent.SetDisplayText("No Criteria To Check?");

        // ── Step 4: Dispatch the generic document lifecycle ────────────
        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["documentType"]          = TestPlanDocumentType,
                    ["producerRole"]          = AgentRole.Tester.ToWire(),
                    ["producerAction"]        = AgentAction.PlanTestStrategy.ToWire(),
                    ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                        ["contextFindings"] = TestPlanBindingHelper.BuildContextFindings(
                            criteriaJson.Get(ctx), findingsJson.Get(ctx)),
                        ["conventions"] = conventions.Get(ctx) ?? "",
                    }),
                    // Repair and revise notes land in the declared carrier.
                    ["feedbackVariableName"] = "contextFindings",
                    // AC2 — the accepted criteria, for TestPlanDocumentType.ValidateWithContext.
                    ["validationContextJson"] = TestPlanBindingHelper.BuildValidationContext(
                        criteriaFound.Get(ctx), criteriaJson.Get(ctx)),
                    ["sessionId"]             = sessionId.Get(ctx),
                    ["parentDocumentId"]      = TestPlanBindingHelper.ChooseParentDocumentId(
                                                    criteriaDocId.Get(ctx), findingsDocId.Get(ctx)),
                    ["issueId"]               = issueId.Get(ctx) ?? "",
                    ["documentRepository"] = repository.Get(ctx) ?? "",
                    ["correlationId"]         = issueId.Get(ctx) ?? "",
                    ["tenantId"]              = tenantId.Get(ctx) ?? "",
                    ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                    // Bounded wait: an unanswered plan escalates as decision-expired.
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
            Variable = testPlanJson,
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
                strategyLineCount.Set(ctx, TestPlanBindingHelper.CountStrategyLines(exit.DocumentJson));
                // The same parent handed to the lifecycle at dispatch.
                parentDocumentId.Set(ctx, TestPlanBindingHelper.ChooseParentDocumentId(
                    criteriaDocId.Get(ctx), findingsDocId.Get(ctx)));

                return TestPlanBindingHelper.ProjectTestPlan(exit.DocumentJson);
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
            Id = "EmitTestPlanDrafted", Name = "Emit Test Plan Drafted",
            EventType = new(TestPlanEvents.Drafted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{strategyLineCount.Get(ctx)} strategy lines drafted"),
            DataJson = new(ctx => TestPlanBindingHelper.BuildConsumedIdsJson(
                criteriaDocId.Get(ctx), findingsDocId.Get(ctx))),
        };
        emitDrafted.SetDisplayText("Emit Test Plan Drafted");

        var emitAccepted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitTestPlanAccepted", Name = "Emit Test Plan Accepted",
            EventType = new(TestPlanEvents.Accepted),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{strategyLineCount.Get(ctx)} strategy lines accepted"),
        };
        emitAccepted.SetDisplayText("Emit Test Plan Accepted");

        var emitFailed = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitTestPlanFailed", Name = "Emit Test Plan Failed",
            EventType = new(TestPlanEvents.Failed),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => failureDetail.Get(ctx)),
        };
        emitFailed.SetDisplayText("Emit Test Plan Failed");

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
                WithLabel(new SetOutput { Id = "OutputTestPlan", Name = "Output Test Plan", OutputName = new("testPlanJson"), OutputValue = new(ctx => (object)(testPlanJson.Get(ctx) ?? "{}")) }, "Output Test Plan"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(lifecycleAccepted.Get(ctx) ? "" : failureDetail.Get(ctx) ?? "")) }, "Output Error"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        // ── Build the flowchart ────────────────────────────────────────
        builder.Root = new Flowchart
        {
            Id = "TestPlanAuthoringFlowchart",
            Name = "Test Plan Authoring Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsValidGate, computeReEntry, readPositionStage, freshRun,
                emitStarted, fetchCriteria, fetchFindings, fetchAmbiguityAssessment,
                readCoverageContext, coverageCheckable, emitCoverageSkipped, criteriaAbsent,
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
                new(emitStarted, fetchCriteria),
                // Review F1: a re-entry reads the consumed documents too. Without the criteria a
                // revision made after a crash would be checked for shape only, so both FreshRun
                // exits lead to the criteria fetch; only STARTED is fresh-run only.
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(fetchCriteria)),
                new(fetchCriteria, fetchFindings),
                new(fetchFindings, fetchAmbiguityAssessment),
                new(fetchAmbiguityAssessment, readCoverageContext),
                new(readCoverageContext, coverageCheckable),
                new(new FlowEndpoint(coverageCheckable, "True"),  new FlowEndpoint(dispatchLifecycle)),
                new(new FlowEndpoint(coverageCheckable, "False"), new FlowEndpoint(emitCoverageSkipped)),
                new(emitCoverageSkipped, criteriaAbsent),
                new(new FlowEndpoint(criteriaAbsent, "True"),  new FlowEndpoint(dispatchLifecycle)),
                new(new FlowEndpoint(criteriaAbsent, "False"), new FlowEndpoint(emitFailed)),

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
