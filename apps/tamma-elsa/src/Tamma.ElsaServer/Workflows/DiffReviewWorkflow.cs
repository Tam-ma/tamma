using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Review;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-17A — Diff Review: a thin binding over <see cref="DocumentLifecycleWorkflow"/> that
/// reviews a diff and produces a typed <c>review</c> document from the
/// <c>(senior_developer, review-diff)</c> cell. Any caller that holds a diff can use it: the
/// autonomous loop, a webhook, a person.
///
/// <para><b>The caller supplies the diff.</b> Inputs: <c>repository</c>, <c>prNumber</c> and/or
/// <c>commitSha</c>, <c>diff</c>, optional <c>prDescription</c>, <c>issueId</c> (or
/// <c>issueNumber</c>), <c>conventions</c>, <c>acceptanceRulesJson</c>, <c>decisionExpiryMinutes</c>,
/// and <c>tenantId</c> (required, verified). A run missing a repository, a change id or the diff
/// ends failed before any model call.</para>
///
/// <para><b>Its own cell.</b> <c>(senior_developer, code-review)</c> stays the runner-verdict diff
/// review that the <c>code-review-panel</c>, the incumbent <c>code-review</c> workflow and the Desktop
/// policies parse. This binding uses <c>review-diff</c>, whose template replies with the canonical
/// <c>Review</c> wire. The incumbent keeps its id, its cell and both its callers.</para>
///
/// <para><b>The review is of the change asked about.</b> The subject
/// <c>{kind:"diff", repository, prNumber, commitSha}</c> goes to the model, and to validation as
/// context: a reply that names another change fails <c>SUBJECT_MISMATCH</c> and is repaired, as does
/// one that approves while a critical issue stands (<c>APPROVE_WITH_BLOCKING_ISSUES</c>).</para>
///
/// <para><b>Keyed on the change.</b> The lifecycle's issue id is
/// <c>{repo}[#pr-{n}][@{sha}]@{diffDigest}#diff-review</c> (<see cref="DiffReviewBindingHelper.LifecycleIssueId"/>):
/// a new head commit, or a different diff at the same commit, is a new review. When an issue is named, its accepted acceptance
/// criteria and plan are read at the issue id as context, and the criteria (else the plan) are the
/// review's lineage parent.</para>
///
/// <para><b>Reviewer from the rules.</b> The lifecycle's review stage picks the reviewer from the
/// acceptance rules (the caller's <c>acceptanceRulesJson</c>, else the tenant's); this graph names no
/// reviewer.</para>
///
/// <para><b>Resumable.</b> <c>[ResumeBehavior(LatestStateReEntry)]</c> with a
/// <see cref="ComputeReEntryPositionActivity"/> node; the accept gate suspends in the lifecycle child.
/// A re-entry after acceptance reports the accepted review and emits no second
/// <c>DIFF_REVIEW.RUN.VERDICT</c>. No <see cref="Finish"/>, no <c>llm-call</c>, no validate/retry
/// plumbing.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class DiffReviewWorkflow : WorkflowBase
{
    public const string DefinitionId = "diff-review";

    private const string ReviewDocumentType = "review";
    private const string AcceptanceCriteriaDocumentType = "acceptance-criteria";
    private const string PlanDocumentType = "plan";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Diff Review";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Review a diff the caller supplies as a typed Review document via the generic document lifecycle (produce → validate → review → revise → accept)";

        // ── Inputs ─────────────────────────────────────────────────────
        var sessionId     = builder.WithVariable<Guid>().Persisted();
        var issueId       = builder.WithVariable<string>("IssueId", "").Persisted();
        var scopedIssueId = builder.WithVariable<string>("ScopedIssueId", "").Persisted();
        var repository    = builder.WithVariable<string>("Repository", "").Persisted();
        var prNumber      = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var commitSha     = builder.WithVariable<string>("CommitSha", "").Persisted();
        var diff          = builder.WithVariable<string>("Diff", "").Persisted();
        var prDescription = builder.WithVariable<string>("PrDescription", "").Persisted();
        var conventions   = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId      = builder.WithVariable<string>("TenantId", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>(
            "DecisionExpiryMinutes", LifecycleBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── Consumed upstream documents (base issue id) ────────────────
        var criteriaFound   = builder.WithVariable<bool>().Persisted();
        var criteriaDocId   = builder.WithVariable<string>("CriteriaDocId", "").Persisted();
        var criteriaJson    = builder.WithVariable<string>("CriteriaJson", "").Persisted();
        var criteriaLineage = builder.WithVariable<string>().Persisted();
        var criteriaReadFailed = builder.WithVariable<bool>().Persisted();
        var criteriaReadError  = builder.WithVariable<string>("CriteriaReadError", "").Persisted();
        var planFound       = builder.WithVariable<bool>().Persisted();
        var planDocId       = builder.WithVariable<string>("PlanDocId", "").Persisted();
        var planJson        = builder.WithVariable<string>("PlanJson", "").Persisted();
        var planLineage     = builder.WithVariable<string>().Persisted();
        var planReadFailed  = builder.WithVariable<bool>().Persisted();
        var planReadError   = builder.WithVariable<string>("PlanReadError", "").Persisted();
        var consumedReadable = builder.WithVariable<bool>().Persisted();

        // ── 39-10 re-entry position ────────────────────────────────────
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson  = builder.WithVariable<string>().Persisted();
        var positionStage   = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        // ── Dispatched-workflow result + typed exit ────────────────────
        var lifecycleResult   = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var lifecycleAccepted = builder.WithVariable<bool>().Persisted();
        var exitOutcome       = builder.WithVariable<string>("ExitOutcome", "").Persisted();
        // Review of #754 round 3 — where the lifecycle child itself re-entered.
        var childReEntryStage = builder.WithVariable<string>("ChildReEntryStage", "").Persisted();
        var exitDocId         = builder.WithVariable<string>("ExitDocId", "").Persisted();
        var reviewJson        = builder.WithVariable<string>("ReviewJson", "{}").Persisted();
        var decision          = builder.WithVariable<string>("Decision", "").Persisted();
        var issueCount        = builder.WithVariable<int>().Persisted();
        var blockingCount     = builder.WithVariable<int>().Persisted();
        var parentDocumentId  = builder.WithVariable<string>("ParentDocumentId", "").Persisted();
        var reEntryReadFailed = builder.WithVariable<bool>().Persisted();
        var reEntryReadError  = builder.WithVariable<string>("ReEntryReadError", "").Persisted();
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

                var repo = (ctx.GetInput<string>("repository") ?? "").Trim();
                var pr = ctx.GetInput<int>("prNumber");
                var sha = (ctx.GetInput<string>("commitSha") ?? "").Trim();
                var change = ctx.GetInput<string>("diff") ?? "";
                repository.Set(ctx, repo);
                prNumber.Set(ctx, pr);
                commitSha.Set(ctx, sha);
                diff.Set(ctx, change);
                prDescription.Set(ctx, ctx.GetInput<string>("prDescription") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                acceptanceRulesJson.Set(ctx, ctx.GetInput<string>("acceptanceRulesJson") ?? "");
                decisionExpiryMinutes.Set(ctx, LifecycleBindingHelper.ResolveDecisionExpiryMinutes(
                    ctx.GetInput<object>("decisionExpiryMinutes")));
                scopedIssueId.Set(ctx, DiffReviewBindingHelper.LifecycleIssueId(repo, pr, sha, change));

                // A run with no verified tenant, or nothing to review, stops here, loudly, before any read.
                var missing = DiffReviewBindingHelper.DescribeMissingInput(repo, pr, sha, change);
                try
                {
                    tenantId.Set(ctx, TenantRunScope.Require(ctx.GetInput<string>("tenantId")).ToString("D"));
                    inputsValid.Set(ctx, missing.Length == 0);
                    if (missing.Length > 0)
                    {
                        failureDetail.Set(ctx, missing);
                        outputStatus.Set(ctx, "failed");
                    }
                }
                catch (InvalidOperationException ex)
                {
                    tenantId.Set(ctx, "");
                    inputsValid.Set(ctx, false);
                    failureDetail.Set(ctx, ex.Message);
                    outputStatus.Set(ctx, "failed");
                }

                var explicitIssueId = (ctx.GetInput<string>("issueId") ?? "").Trim();
                var issueNumber = ctx.GetInput<int>("issueNumber");
                return explicitIssueId.Length > 0 ? explicitIssueId
                    : issueNumber > 0 ? CreationBindingHelper.DeriveIssueId(repo, issueNumber)
                    : "";
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var inputsValidGate = new FlowDecision(ctx => inputsValid.Get(ctx))
        { Id = "InputsValid", Name = "Inputs Valid?" };
        inputsValidGate.SetDisplayText("Inputs Valid?");

        // ── Step 2: 39-10 re-entry position (the change's own key) ─────
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            DocumentType = new(ReviewDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
            // Review of #754: a failed store read ends on the failure path with DIFF_REVIEW.RUN.FAILED,
            // not as a faulted workflow with no event.
            CaptureReadFailure = new(true),
            ReadFailed = new(reEntryReadFailed),
            ReadError = new(reEntryReadError),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var reEntryReadOk = new FlowDecision(ctx => !reEntryReadFailed.Get(ctx))
        { Id = "ReEntryReadOk", Name = "Re-Entry Read OK?" };
        reEntryReadOk.SetDisplayText("Re-Entry Read OK?");

        var recordReEntryReadFailure = new SetVariable
        {
            Id = "RecordReEntryReadFailure", Name = "Record Re-Entry Read Failure",
            Variable = failureDetail,
            Value = new(ctx =>
            {
                outputStatus.Set(ctx, "failed");
                return "The review's earlier progress could not be read from the document store ("
                    + reEntryReadError.Get(ctx) + "). No review was started.";
            })
        };
        recordReEntryReadFailure.SetDisplayText("Record Re-Entry Read Failure");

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

        // ── Step 3: FreshRun gate — a re-entry is not a new review ─────
        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        var emitStarted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitDiffReviewStarted", Name = "Emit Diff Review Started",
            EventType = new(DiffReviewEvents.Started),
            IssueId = new(ctx => EventIssueId(issueId.Get(ctx), scopedIssueId.Get(ctx))),
            Repository = new(ctx => repository.Get(ctx)),
            TagsJson = new(ctx => DiffReviewBindingHelper.BuildChangeTagsJson(prNumber.Get(ctx), commitSha.Get(ctx))),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => scopedIssueId.Get(ctx)),
        };
        emitStarted.SetDisplayText("Emit Diff Review Started");

        // ── Step 4: context, when an issue is named ────────────────────
        var hasIssue = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(issueId.Get(ctx)))
        { Id = "HasIssue", Name = "Issue Named?" };
        hasIssue.SetDisplayText("Issue Named?");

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

        // A failed read (not an absent document) ends the run failed: the review would judge the
        // change against nothing it was meant to meet.
        var readConsumedContext = new SetVariable
        {
            Id = "ReadConsumedContext", Name = "Read Consumed Context",
            Variable = consumedReadable,
            Value = new(ctx =>
            {
                var detail = DiffReviewBindingHelper.DescribeReadFailure(
                    criteriaReadFailed.Get(ctx), criteriaReadError.Get(ctx),
                    planReadFailed.Get(ctx), planReadError.Get(ctx));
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

        // ── Step 5: Dispatch the generic document lifecycle ────────────
        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["documentType"]          = ReviewDocumentType,
                ["producerRole"]          = AgentRole.SeniorDeveloper.ToWire(),
                ["producerAction"]        = AgentAction.ReviewDiff.ToWire(),
                ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["subjectJson"] = DiffReviewBindingHelper.BuildSubjectJson(
                        repository.Get(ctx), prNumber.Get(ctx), commitSha.Get(ctx)),
                    ["prDescription"] = prDescription.Get(ctx) ?? "",
                    ["diff"] = diff.Get(ctx) ?? "",
                    ["contextDocuments"] = DiffReviewBindingHelper.BuildContext(criteriaJson.Get(ctx), planJson.Get(ctx)),
                    ["conventions"] = conventions.Get(ctx) ?? "",
                }),
                // Repair and revise notes land in the declared carrier.
                ["feedbackVariableName"]  = "repairNotes",
                // SUBJECT_MISMATCH: the review must name the change it was asked about.
                ["validationContextJson"] = DiffReviewBindingHelper.BuildValidationContext(
                    repository.Get(ctx), prNumber.Get(ctx), commitSha.Get(ctx)),
                ["sessionId"]             = sessionId.Get(ctx),
                // Review of #754 round 3: a re-entry keeps the stored draft's lineage, so a revision
                // made after the re-entry carries the same parent the run reports.
                ["parentDocumentId"]      = DiffReviewBindingHelper.ParentFor(
                                                positionStage.Get(ctx), reEntryDocJson.Get(ctx),
                                                criteriaDocId.Get(ctx), planDocId.Get(ctx)),
                ["issueId"]               = scopedIssueId.Get(ctx) ?? "",
                ["documentRepository"] = repository.Get(ctx) ?? "",
                ["correlationId"]         = scopedIssueId.Get(ctx) ?? "",
                ["tenantId"]              = tenantId.Get(ctx) ?? "",
                // The reviewer comes from these rules (the tenant's when empty); none is named here.
                ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                // Bounded wait: an unanswered review escalates as decision-expired.
                ["decisionExpiryMinutes"] = decisionExpiryMinutes.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(lifecycleResult),
        };
        dispatchLifecycle.SetDisplayText("Dispatch Document Lifecycle");

        // ── Step 6: Read the typed lifecycle exit (fail-closed) ────────
        var readLifecycleExit = new SetVariable
        {
            Id = "ReadLifecycleExit", Name = "Read Lifecycle Exit",
            Variable = reviewJson,
            Value = new(ctx =>
            {
                var exit = LifecycleBindingHelper.ReadLifecycleResult(lifecycleResult.Get(ctx));
                var accepted = LifecycleBindingHelper.IsAccepted(exit);
                // A child that could not read the store says why (review of #754 round 3).
                var failure = exit.Status == Tamma.Core.Documents.DocumentLifecycleResult.StatusFailed && exit.Error.Length > 0
                    ? exit.Error
                    : CreationBindingHelper.BuildFailureDetail(exit);
                childReEntryStage.Set(ctx, exit.ReEntryStage);

                // Review of #754: "accepted" is only reported for a review that is really there — a
                // real id, a non-empty body, and the change this run asked about. A missing or
                // corrupt stored review ends failed instead of an empty success.
                if (accepted)
                {
                    var problem = DiffReviewBindingHelper.DescribeAcceptedReviewProblem(
                        exit.DocumentId, exit.DocumentJson,
                        DiffReviewBindingHelper.BuildValidationContext(repository.Get(ctx), prNumber.Get(ctx), commitSha.Get(ctx)));
                    if (problem.Length > 0)
                    {
                        accepted = false;
                        failure = problem;
                    }
                }
                var verdict = accepted ? DiffReviewBindingHelper.ReadVerdict(exit.DocumentJson) : (Decision: "", IssueCount: 0, BlockingCount: 0);

                lifecycleAccepted.Set(ctx, accepted);
                exitOutcome.Set(ctx, exit.Outcome ?? "");
                exitDocId.Set(ctx, exit.DocumentId ?? "");
                outputStatus.Set(ctx, accepted ? "completed" : LifecycleBindingHelper.IsAccepted(exit) ? "failed" : exit.Status);
                failureDetail.Set(ctx, failure);
                decision.Set(ctx, verdict.Decision);
                issueCount.Set(ctx, verdict.IssueCount);
                blockingCount.Set(ctx, verdict.BlockingCount);
                // An accepted review reports the parent its own document carries (review of #754 round 4):
                // with overlapping runs this run may never have read the stored draft. Otherwise, the
                // parent this run worked with: a re-entry keeps the stored draft's lineage.
                parentDocumentId.Set(ctx, accepted
                    ? exit.ParentDocumentId
                    : DiffReviewBindingHelper.ParentFor(
                        positionStage.Get(ctx), reEntryDocJson.Get(ctx), criteriaDocId.Get(ctx), planDocId.Get(ctx)));

                return DiffReviewBindingHelper.ProjectReview(exit.DocumentJson);
            })
        };
        readLifecycleExit.SetDisplayText("Read Lifecycle Exit");

        // ── Step 7: routing (typed values only) ────────────────────────
        var acceptedGate = new FlowDecision(ctx => lifecycleAccepted.Get(ctx))
        { Id = "LifecycleAccepted", Name = "Accepted?" };
        acceptedGate.SetDisplayText("Accepted?");

        // A review accepted before this run's lifecycle read the store is reported, not announced: its
        // verdict was emitted when it was accepted. Decided by the child's own read, which comes last —
        // with overlapping runs the parent can read "produce" and the child "complete" (review of #754 round 3).
        var alreadyAccepted = new FlowDecision(ctx => childReEntryStage.Get(ctx) == "complete")
        { Id = "AlreadyAccepted", Name = "Accepted Before This Run?" };
        alreadyAccepted.SetDisplayText("Accepted Before This Run?");

        var emitVerdict = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitDiffReviewVerdict", Name = "Emit Diff Review Verdict",
            EventType = new(DiffReviewEvents.Verdict),
            IssueId = new(ctx => EventIssueId(issueId.Get(ctx), scopedIssueId.Get(ctx))),
            Repository = new(ctx => repository.Get(ctx)),
            TagsJson = new(ctx => DiffReviewBindingHelper.BuildChangeTagsJson(prNumber.Get(ctx), commitSha.Get(ctx))),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{decision.Get(ctx)}: {issueCount.Get(ctx)} issues, {blockingCount.Get(ctx)} blocking"),
            DataJson = new(ctx => DiffReviewBindingHelper.BuildVerdictDataJson(
                (decision.Get(ctx) ?? "", issueCount.Get(ctx), blockingCount.Get(ctx)),
                prNumber.Get(ctx), commitSha.Get(ctx))),
        };
        emitVerdict.SetDisplayText("Emit Diff Review Verdict");

        // Review of #754 round 4: a run that emitted STARTED and then found the review already accepted
        // by another run closes with REUSED (naming the reused review), so every STARTED has a terminal.
        var startedThisRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "StartedThisRun", Name = "Started By This Run?" };
        startedThisRun.SetDisplayText("Started By This Run?");

        var emitReused = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitDiffReviewReused", Name = "Emit Diff Review Reused",
            EventType = new(DiffReviewEvents.Reused),
            IssueId = new(ctx => EventIssueId(issueId.Get(ctx), scopedIssueId.Get(ctx))),
            Repository = new(ctx => repository.Get(ctx)),
            TagsJson = new(ctx => DiffReviewBindingHelper.BuildChangeTagsJson(prNumber.Get(ctx), commitSha.Get(ctx))),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => "Another run accepted this change's review first; this run reused it."),
        };
        emitReused.SetDisplayText("Emit Diff Review Reused");

        var emitFailed = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitDiffReviewFailed", Name = "Emit Diff Review Failed",
            EventType = new(DiffReviewEvents.Failed),
            IssueId = new(ctx => EventIssueId(issueId.Get(ctx), scopedIssueId.Get(ctx))),
            Repository = new(ctx => repository.Get(ctx)),
            TagsJson = new(ctx => DiffReviewBindingHelper.BuildChangeTagsJson(prNumber.Get(ctx), commitSha.Get(ctx))),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => failureDetail.Get(ctx)),
        };
        emitFailed.SetDisplayText("Emit Diff Review Failed");

        // ── Step 8: Expose output — the single terminal region ─────────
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
                WithLabel(new SetOutput { Id = "OutputDecision", Name = "Output Decision", OutputName = new("decision"), OutputValue = new(ctx => (object)(decision.Get(ctx) ?? "")) }, "Output Decision"),
                WithLabel(new SetOutput { Id = "OutputIssueCount", Name = "Output Issue Count", OutputName = new("issueCount"), OutputValue = new(ctx => (object)issueCount.Get(ctx)) }, "Output Issue Count"),
                WithLabel(new SetOutput { Id = "OutputBlockingCount", Name = "Output Blocking Count", OutputName = new("blockingCount"), OutputValue = new(ctx => (object)blockingCount.Get(ctx)) }, "Output Blocking Count"),
                WithLabel(new SetOutput { Id = "OutputReview", Name = "Output Review", OutputName = new("reviewJson"), OutputValue = new(ctx => (object)(reviewJson.Get(ctx) ?? "{}")) }, "Output Review"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(lifecycleAccepted.Get(ctx) ? "" : failureDetail.Get(ctx) ?? "")) }, "Output Error"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        // ── Build the flowchart ────────────────────────────────────────
        builder.Root = new Flowchart
        {
            Id = "DiffReviewFlowchart",
            Name = "Diff Review Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsValidGate, computeReEntry, reEntryReadOk, recordReEntryReadFailure, readPositionStage, freshRun, emitStarted,
                hasIssue, fetchCriteria, fetchPlan, readConsumedContext, consumedReadableGate,
                dispatchLifecycle, readLifecycleExit,
                acceptedGate, alreadyAccepted, startedThisRun, emitReused, emitVerdict, emitFailed,
                exposeOutput,
            },
            Connections =
            {
                new(readInputs, inputsValidGate),
                new(new FlowEndpoint(inputsValidGate, "True"),  new FlowEndpoint(computeReEntry)),
                new(new FlowEndpoint(inputsValidGate, "False"), new FlowEndpoint(emitFailed)),
                new(computeReEntry, reEntryReadOk),
                new(new FlowEndpoint(reEntryReadOk, "True"),  new FlowEndpoint(readPositionStage)),
                new(new FlowEndpoint(reEntryReadOk, "False"), new FlowEndpoint(recordReEntryReadFailure)),
                new(recordReEntryReadFailure, emitFailed),
                new(readPositionStage, freshRun),

                new(new FlowEndpoint(freshRun, "True"),  new FlowEndpoint(emitStarted)),
                new(emitStarted, hasIssue),
                // A re-entry reads the context too: a revision after a crash is written with the same
                // context and parent as the first draft. Only STARTED is fresh-run only.
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(hasIssue)),

                new(new FlowEndpoint(hasIssue, "True"),  new FlowEndpoint(fetchCriteria)),
                new(new FlowEndpoint(hasIssue, "False"), new FlowEndpoint(dispatchLifecycle)),
                new(fetchCriteria, fetchPlan),
                new(fetchPlan, readConsumedContext),
                new(readConsumedContext, consumedReadableGate),
                new(new FlowEndpoint(consumedReadableGate, "True"),  new FlowEndpoint(dispatchLifecycle)),
                new(new FlowEndpoint(consumedReadableGate, "False"), new FlowEndpoint(emitFailed)),

                new(dispatchLifecycle, readLifecycleExit),
                new(readLifecycleExit, acceptedGate),

                new(new FlowEndpoint(acceptedGate, "True"),  new FlowEndpoint(alreadyAccepted)),
                new(new FlowEndpoint(alreadyAccepted, "True"),  new FlowEndpoint(startedThisRun)),
                new(new FlowEndpoint(startedThisRun, "True"),  new FlowEndpoint(emitReused)),
                new(new FlowEndpoint(startedThisRun, "False"), new FlowEndpoint(exposeOutput)),
                new(emitReused, exposeOutput),
                new(new FlowEndpoint(alreadyAccepted, "False"), new FlowEndpoint(emitVerdict)),
                new(emitVerdict, exposeOutput),
                new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(emitFailed)),
                new(emitFailed, exposeOutput),
            }
        };
    }

    /// <summary>The issue the events tag: the named issue, else the change's own key.</summary>
    private static string EventIssueId(string? issueId, string? scopedIssueId)
        => string.IsNullOrWhiteSpace(issueId) ? scopedIssueId ?? "" : issueId;
}
