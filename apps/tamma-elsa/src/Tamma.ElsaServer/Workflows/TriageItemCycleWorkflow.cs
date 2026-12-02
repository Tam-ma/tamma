using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Documents.Types;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>triage-item-cycle</c> — the triage parent for one issue or alert. Triage never
/// starts work: it labels the issue and, when needed, splits it.
///
/// <code>
/// mark tamma:triaging
///   → triage-context-gathering   (developer / triage-context-scan → Findings doc)
///   → triage-ambiguity           (score; ask only when unclear; carry on as written if unanswered)
///   → acceptance-criteria-authoring, when the issue has none
///   → triage-po-decision         (product_owner / triage-intake, panel review, majority accepts)
///   → triage-split, when the decision says split
///   → write the tamma: labels + a comment
///   → remove tamma:triaging
/// </code>
///
/// <para>Labels: Tamma writes only <c>tamma:</c> labels (<see cref="TriageLabels"/>): the
/// kind, the priority (<c>p0</c>..<c>p3</c>) and the automation level. A decision that is
/// not accepted writes <c>tamma:needs-human</c>; a failed triage writes <c>tamma:error</c>.
/// Labels people set are read as hints only.</para>
///
/// <para>Tracker issues resume through the document bindings and finish applying the
/// result. A previously accepted alert takes the re-entry shortcut because it has
/// no issue number to update.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class TriageItemCycleWorkflow : WorkflowBase
{
    private const string TriageDecisionDocumentType = "triage-decision";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Triage Item Cycle";
        builder.DefinitionId = "triage-item-cycle";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Triage one issue: mark → context → ambiguity → acceptance criteria → decision (panel) → split → tamma: labels → unmark. Never starts work.";

        // Continue-with-incidents so an unexpected fault does not halt the instance with no
        // output; the apply step routes its failure as an explicit Failure OUTCOME.
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        // ================================================================
        // Variables
        // ================================================================
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var itemJson = builder.WithVariable<string>("ItemJson", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var itemKey = builder.WithVariable<string>("ItemKey", "").Persisted();
        var itemNumber = builder.WithVariable<int>("ItemNumber", 0).Persisted();
        var itemSource = builder.WithVariable<string>("ItemSource", "").Persisted();

        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson = builder.WithVariable<string>().Persisted();
        var positionStage = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        var contextJson = builder.WithVariable<string>("ContextJson", "").Persisted();
        var contextStatus = builder.WithVariable<string>("ContextStatus", TriageContextEvents.StatusFailed).Persisted();
        var findingsDocumentId = builder.WithVariable<string>("FindingsDocumentId", "").Persisted();

        var ambiguityOutcome = builder.WithVariable<string>("AmbiguityOutcome", TriageFlowHelper.AmbiguityFailed).Persisted();
        // The item JSON the decision reads: clarified / assumption / acceptance criteria added.
        var requirementJson = builder.WithVariable<string>("RequirementJson", "").Persisted();
        var acOk = builder.WithVariable<bool>("AcceptanceCriteriaOk", false).Persisted();

        var poDecisionJson = builder.WithVariable<string>("PODecisionJson", "").Persisted();
        var poDocumentJson = builder.WithVariable<string>("PODocumentJson", "").Persisted();
        var poCallSucceeded = builder.WithVariable<bool>("PoCallSucceeded", false).Persisted();
        var decisionStatus = builder.WithVariable<string>("DecisionStatus", "").Persisted();
        var decisionKind = builder.WithVariable<string>("DecisionKind", "").Persisted();
        var decisionPriority = builder.WithVariable<string>("DecisionPriority", "").Persisted();
        var decisionAutomation = builder.WithVariable<string>("DecisionAutomation", "").Persisted();

        var splitOutcome = builder.WithVariable<string>("SplitOutcome", "").Persisted();
        var splitComment = builder.WithVariable<string>("SplitComment", "").Persisted();

        var appliedLabels = builder.WithVariable<string[]>("AppliedLabels", System.Array.Empty<string>()).Persisted();
        var appliedComment = builder.WithVariable<string>("AppliedComment", "").Persisted();
        var cycleOutcome = builder.WithVariable<string>("CycleOutcome", TriageCycleEvents.OutcomeFailed).Persisted();
        var skipReason = builder.WithVariable<string>("SkipReason", "").Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var issueUpdateResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // ================================================================
        // 1. Init + re-entry gate.
        // ================================================================
        var init = new SetVariable
        {
            Id = "Init", Name = "Initialize",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                var item = ctx.GetInput<string>("itemJson") ?? "";
                itemJson.Set(ctx, item);
                requirementJson.Set(ctx, item);
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                itemKey.Set(ctx, TriageItemCycleHelper.DeriveItemKey(repo, item));
                itemNumber.Set(ctx, TriageBindingHelper.ParseItemNumber(item));
                itemSource.Set(ctx, TriageItemCycleHelper.ReadItemSource(item));
                return (object)repo;
            })
        };
        init.SetDisplayText("Initialize");

        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => itemKey.Get(ctx)),
            DocumentType = new(TriageDecisionDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => itemKey.Get(ctx)),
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

        var alreadyComplete = new FlowDecision(ctx => itemNumber.Get(ctx) <= 0 && positionStage.Get(ctx) == "complete")
        { Id = "AlreadyComplete", Name = "Already Complete?" };
        alreadyComplete.SetDisplayText("Already Complete?");

        var skipIssue = new FlowDecision(ctx => TriageLabels.SkipTriage(SingleIssueCycleWorkflow.ReadWorkItemLabels(itemJson.Get(ctx))))
        { Id = "SkipIssue", Name = "Skip Already Triaged or Ineligible Issue?" };
        skipIssue.SetDisplayText("Skip Already Triaged or Ineligible Issue?");

        var emitCompletedReentry = CycleEvent(
            "EmitCycleCompletedReentry", "Emit TRIAGE.ISSUE.COMPLETED (re-entry)",
            _ => TriageCycleEvents.Completed,
            repository, itemKey, itemNumber, tenantId, itemSource,
            _ => "", _ => "", _ => "", _ => TriagePoDecisionHelper.StatusOk, _ => "");

        var outReentryResult = new SetOutput
        {
            Id = "OutReentryResult", Name = "Output Item Result (re-entry)",
            OutputName = new("itemResult"),
            OutputValue = new(ctx => (object)TriageItemCycleHelper.BuildItemResult(
                itemKey.Get(ctx) ?? "", TriageCycleEvents.OutcomeTriaged, TriagePoDecisionHelper.StatusOk, null)),
        };
        outReentryResult.SetDisplayText("Output Item Result (re-entry)");

        var emitStarted = CycleEvent(
            "EmitCycleStarted", "Emit TRIAGE.ISSUE.STARTED",
            _ => TriageCycleEvents.Started,
            repository, itemKey, itemNumber, tenantId, itemSource,
            _ => "", _ => "", _ => "", _ => "", _ => "");

        // ================================================================
        // 2. Mark the issue tamma:triaging (issues only; alerts have no issue yet).
        // ================================================================
        var isIssueAtStart = new FlowDecision(ctx => itemNumber.Get(ctx) > 0)
        { Id = "IsIssueAtStart", Name = "Is An Issue?" };
        isIssueAtStart.SetDisplayText("Is An Issue?");

        var markTriaging = IssueLabels("MarkTriaging", "Mark tamma:triaging",
            repository, itemNumber, tenantId, issueUpdateResult, new[] { TriageLabels.Triaging }, null);

        var markerAdded = new FlowDecision(ctx => SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(issueUpdateResult.Get(ctx)))
        { Id = "MarkerAdded", Name = "Triage Marker Added?" };
        markerAdded.SetDisplayText("Triage Marker Added?");

        // ================================================================
        // 3. Gather context (Findings binding).
        // ================================================================
        var gatherContext = new DispatchWorkflow
        {
            Id = "GatherTriageContext", Name = "Gather Triage Context",
            WorkflowDefinitionId = new("triage-context-gathering"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["itemJson"] = itemJson.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["issueId"] = itemKey.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        gatherContext.SetDisplayText("Gather Triage Context");

        var extractContext = new SetVariable
        {
            Id = "ExtractContext", Name = "Extract Context",
            Variable = contextJson,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var status = TriageContextEvents.StatusFailed;
                if (result != null && result.TryGetValue("contextStatus", out var st))
                {
                    var s = st?.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) status = s!;
                }
                contextStatus.Set(ctx, status);
                if (result != null && result.TryGetValue("findingsDocumentId", out var fd))
                    findingsDocumentId.Set(ctx, fd?.ToString() ?? "");
                return result != null && result.TryGetValue("contextJson", out var c)
                    ? (object)(c?.ToString() ?? "")
                    : "";
            })
        };
        extractContext.SetDisplayText("Extract Context");

        var contextGathered = new FlowDecision(ctx =>
            contextStatus.Get(ctx) != TriageContextEvents.StatusFailed)
        { Id = "ContextGathered", Name = "Context Gathered?" };
        contextGathered.SetDisplayText("Context Gathered?");

        // ================================================================
        // 4. Ambiguity (triage-ambiguity).
        // ================================================================
        var clarify = new DispatchWorkflow
        {
            Id = "Clarify", Name = "Triage Ambiguity",
            WorkflowDefinitionId = new(TriageAmbiguityWorkflow.WorkflowDefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["itemJson"] = itemJson.Get(ctx),
                ["issueId"] = itemKey.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["contextJson"] = contextJson.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        clarify.SetDisplayText("Triage Ambiguity");

        var extractAmbiguity = new SetVariable
        {
            Id = "ExtractAmbiguity", Name = "Extract Ambiguity",
            Variable = ambiguityOutcome,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var outcome = Read(result, "outcome");
                var req = Read(result, "requirementJson");
                if (!string.IsNullOrWhiteSpace(req)) requirementJson.Set(ctx, req);
                return (object)(string.IsNullOrWhiteSpace(outcome) ? TriageFlowHelper.AmbiguityFailed : outcome);
            })
        };
        extractAmbiguity.SetDisplayText("Extract Ambiguity");

        var ambiguityOk = new FlowDecision(ctx => ambiguityOutcome.Get(ctx) != TriageFlowHelper.AmbiguityFailed)
        { Id = "AmbiguityOk", Name = "Requirement Usable?" };
        ambiguityOk.SetDisplayText("Requirement Usable?");

        // ================================================================
        // 5. Acceptance criteria when the issue has none.
        // ================================================================
        var needsCriteria = new FlowDecision(ctx => !TriageFlowHelper.HasAcceptanceCriteria(requirementJson.Get(ctx)))
        { Id = "NeedsCriteria", Name = "Needs Acceptance Criteria?" };
        needsCriteria.SetDisplayText("Needs Acceptance Criteria?");

        var writeCriteria = new DispatchWorkflow
        {
            Id = "WriteAcceptanceCriteria", Name = "Write Acceptance Criteria",
            WorkflowDefinitionId = new("acceptance-criteria-authoring"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = itemNumber.Get(ctx),
                ["issueId"] = itemKey.Get(ctx),
                ["issueTitle"] = TriageItemCycleHelper.ReadItemTitle(itemJson.Get(ctx)),
                ["workItemJson"] = requirementJson.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        writeCriteria.SetDisplayText("Write Acceptance Criteria");

        var extractCriteria = new SetVariable
        {
            Id = "ExtractAcceptanceCriteria", Name = "Extract Acceptance Criteria",
            Variable = acOk,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var ok = Read(result, "status") == "completed";
                if (ok)
                    requirementJson.Set(ctx, TriageFlowHelper.WithAcceptanceCriteria(
                        requirementJson.Get(ctx), Read(result, "acceptanceCriteriaJson")));
                return (object)ok;
            })
        };
        extractCriteria.SetDisplayText("Extract Acceptance Criteria");

        var criteriaOk = new FlowDecision(ctx => acOk.Get(ctx))
        { Id = "CriteriaOk", Name = "Criteria Written?" };
        criteriaOk.SetDisplayText("Criteria Written?");

        // ================================================================
        // 6. Decision (TriageDecision binding — the panel reviews inside the lifecycle;
        //    a majority approval accepts it).
        // ================================================================
        var poDecision = new DispatchWorkflow
        {
            Id = "PODecision", Name = "PO Decision",
            WorkflowDefinitionId = new("triage-po-decision"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["itemJson"] = requirementJson.Get(ctx) ?? "",
                ["contextJson"] = contextJson.Get(ctx),
                ["findingsDocumentId"] = findingsDocumentId.Get(ctx),
                ["issueId"] = itemKey.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        poDecision.SetDisplayText("PO Decision");

        var extractDecision = new SetVariable
        {
            Id = "ExtractDecision", Name = "Extract Decision",
            Variable = poDecisionJson,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                poCallSucceeded.Set(ctx, result != null
                    && result.TryGetValue("callSucceeded", out var cs) && cs is true);
                var docJson = Read(result, "documentJson");
                poDocumentJson.Set(ctx, docJson);
                var parsed = TriageItemCycleHelper.ReadTypedDecision(docJson);
                decisionStatus.Set(ctx, parsed.Status);
                decisionKind.Set(ctx, parsed.Kind);
                decisionPriority.Set(ctx, parsed.Priority);
                decisionAutomation.Set(ctx, parsed.Automation);
                return (object)Read(result, "decisionJson");
            })
        };
        extractDecision.SetDisplayText("Extract Decision");

        var decisionOk = new FlowDecision(ctx =>
            TriageItemCycleHelper.IsDecisionApplicable(
                poCallSucceeded.Get(ctx),
                TriageItemCycleHelper.ReadTypedDecision(poDocumentJson.Get(ctx))))
        { Id = "DecisionOK", Name = "Decision OK?" };
        decisionOk.SetDisplayText("Decision OK?");

        // ================================================================
        // 7. Split, when the decision says so.
        // ================================================================
        var splitWanted = new FlowDecision(ctx => TriageFlowHelper.ShouldSplit(
            TriageItemCycleHelper.ReadTypedDecision(poDocumentJson.Get(ctx)), itemNumber.Get(ctx)))
        { Id = "SplitWanted", Name = "Split?" };
        splitWanted.SetDisplayText("Split?");

        var splitIssue = new DispatchWorkflow
        {
            Id = "SplitIssue", Name = "Split Issue",
            WorkflowDefinitionId = new(TriageSplitWorkflow.WorkflowDefinitionId),
            Input = new(ctx =>
            {
                var d = TriageItemCycleHelper.ReadTypedDecision(poDocumentJson.Get(ctx));
                return new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["itemJson"] = requirementJson.Get(ctx) ?? "",
                    ["issueId"] = itemKey.Get(ctx),
                    ["tenantId"] = tenantId.Get(ctx),
                    ["contextJson"] = contextJson.Get(ctx) ?? "",
                    // Children inherit the parent's labels.
                    ["labels"] = TriageFlowHelper.FinalLabels(true, d, null),
                };
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        splitIssue.SetDisplayText("Split Issue");

        var extractSplit = new SetVariable
        {
            Id = "ExtractSplit", Name = "Extract Split",
            Variable = splitOutcome,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                splitComment.Set(ctx, Read(result, "comment"));
                var o = Read(result, "outcome");
                return (object)(string.IsNullOrWhiteSpace(o) ? TriageFlowHelper.SplitPartial : o);
            })
        };
        extractSplit.SetDisplayText("Extract Split");

        // ================================================================
        // 8. Labels + comment for every outcome.
        // ================================================================
        var buildApplyInputs = new SetVariable
        {
            Id = "BuildApplyInputs", Name = "Build Apply Inputs",
            Variable = appliedLabels,
            Value = new Input<object?>(ctx =>
            {
                var decision = TriageItemCycleHelper.ReadTypedDecision(poDocumentJson.Get(ctx));
                var comment = TriageItemCycleHelper.RenderComment(decision);
                if (!string.IsNullOrWhiteSpace(splitComment.Get(ctx)))
                    comment += "\n\n" + splitComment.Get(ctx);
                appliedComment.Set(ctx, comment);
                cycleOutcome.Set(ctx, splitOutcome.Get(ctx) == TriageFlowHelper.SplitPartial
                    ? TriageCycleEvents.OutcomeFailed
                    : TriageCycleEvents.OutcomeTriaged);
                skipReason.Set(ctx, splitOutcome.Get(ctx) == TriageFlowHelper.SplitPartial ? "split-partial" : "");
                return (object)TriageFlowHelper.FinalLabels(true, decision, splitOutcome.Get(ctx));
            })
        };
        buildApplyInputs.SetDisplayText("Build Apply Inputs");

        var markFailed = FailWith("SetMarkFailedReason", "Set Mark-Failed Reason",
            "mark-failed", TriageLabels.Error, "⚠️ Tamma could not mark this issue for triage.",
            skipReason, appliedLabels, appliedComment, cycleOutcome);
        var contextFailed = FailWith("SetContextFailedReason", "Set Context-Failed Reason",
            "context-failed", TriageLabels.Error,
            "⚠️ Tamma could not gather context for this issue, so it was not triaged. A person should take a look.",
            skipReason, appliedLabels, appliedComment, cycleOutcome);
        var ambiguityFailed = FailWith("SetAmbiguityFailedReason", "Set Ambiguity-Failed Reason",
            "ambiguity-failed", TriageLabels.Error,
            "⚠️ Tamma could not work out whether this issue is clear enough, so it was not triaged. A person should take a look.",
            skipReason, appliedLabels, appliedComment, cycleOutcome);
        var criteriaFailed = FailWith("SetCriteriaFailedReason", "Set Criteria-Failed Reason",
            "acceptance-criteria-failed", TriageLabels.NeedsHuman,
            "🙋 Tamma could not write acceptance criteria for this issue. A person should add them.",
            skipReason, appliedLabels, appliedComment, cycleOutcome);
        var decisionFailed = FailWith("SetDecisionFailedReason", "Set Decision-Failed Reason",
            "decision-not-accepted", TriageLabels.NeedsHuman,
            "🙋 The triage panel did not agree on how to handle this issue. A person should decide.",
            skipReason, appliedLabels, appliedComment, cycleOutcome);

        var seedFailedResult = new SetOutput
        {
            Id = "SeedFailedResult", Name = "Seed Item Result (failed)",
            OutputName = new("itemResult"),
            OutputValue = new(ctx => (object)TriageItemCycleHelper.BuildItemResult(
                itemKey.Get(ctx) ?? "", TriageCycleEvents.OutcomeFailed, decisionStatus.Get(ctx),
                "applyIncomplete")),
        };
        seedFailedResult.SetDisplayText("Seed Item Result (failed)");

        var applyLabels = new ApplyTriageResultActivity
        {
            Id = "ApplyLabels", Name = "Apply Labels & Comment",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            ItemJson = new Input<string>(ctx => itemJson.Get(ctx)),
            DecisionJson = new Input<string>(ctx => string.IsNullOrWhiteSpace(poDecisionJson.Get(ctx))
                ? TriagePoDecisionHelper.Serialize(TriagePoDecisionHelper.BuildSkippedDecision())
                : poDecisionJson.Get(ctx)),
            LabelsOverride = new Input<ICollection<string>?>(ctx => appliedLabels.Get(ctx)),
            CommentOverride = new Input<string?>(ctx => appliedComment.Get(ctx)),
        };
        applyLabels.SetDisplayText("Apply Labels & Comment");

        var setApplyFailedReason = new SetVariable
        {
            Id = "SetApplyFailedReason", Name = "Set Apply-Failed Reason",
            Variable = skipReason,
            Value = new Input<object?>(ctx =>
            {
                cycleOutcome.Set(ctx, TriageCycleEvents.OutcomeFailed);
                return (object)"applyFailed";
            }),
        };
        setApplyFailedReason.SetDisplayText("Set Apply-Failed Reason");

        // ================================================================
        // 9. Remove the marker, then one terminal event + item result.
        // ================================================================
        var isIssueAtEnd = new FlowDecision(ctx => itemNumber.Get(ctx) > 0)
        { Id = "IsIssueAtEnd", Name = "Is An Issue? (end)" };
        isIssueAtEnd.SetDisplayText("Is An Issue? (end)");

        var unmarkTriaging = IssueLabels("UnmarkTriaging", "Remove tamma:triaging",
            repository, itemNumber, tenantId, issueUpdateResult, null, new[] { TriageLabels.Triaging });

        var markerRemoved = new FlowDecision(ctx => SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(issueUpdateResult.Get(ctx)))
        { Id = "MarkerRemoved", Name = "Triage Marker Removed?" };
        markerRemoved.SetDisplayText("Triage Marker Removed?");
        var unmarkFailed = FailWith("SetUnmarkFailedReason", "Set Unmark-Failed Reason",
            "unmark-failed", TriageLabels.Error, "", skipReason, appliedLabels, appliedComment, cycleOutcome);

        var emitTerminal = CycleEvent(
            "EmitCycleTerminal", "Emit TRIAGE.ISSUE.COMPLETED / FAILED",
            ctx => cycleOutcome.Get(ctx) == TriageCycleEvents.OutcomeTriaged
                ? TriageCycleEvents.Completed
                : TriageCycleEvents.Failed,
            repository, itemKey, itemNumber, tenantId, itemSource,
            ctx => decisionKind.Get(ctx), ctx => decisionPriority.Get(ctx),
            ctx => decisionAutomation.Get(ctx), ctx => decisionStatus.Get(ctx), ctx => skipReason.Get(ctx));

        var outResult = new SetOutput
        {
            Id = "OutResult", Name = "Output Item Result",
            OutputName = new("itemResult"),
            OutputValue = new(ctx => (object)TriageItemCycleHelper.BuildItemResult(
                itemKey.Get(ctx) ?? "", cycleOutcome.Get(ctx) ?? TriageCycleEvents.OutcomeFailed,
                decisionStatus.Get(ctx), skipReason.Get(ctx))),
        };
        outResult.SetDisplayText("Output Item Result");

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart
        // ================================================================
        var flowchart = new Flowchart
        {
            Id = "TriageItemCycleFlowchart",
            Start = init,
            Activities =
            {
                init, computeReEntry, readPositionStage, alreadyComplete, skipIssue,
                emitCompletedReentry, outReentryResult,
                emitStarted, isIssueAtStart, markTriaging, markerAdded, markFailed,
                gatherContext, extractContext, contextGathered,
                clarify, extractAmbiguity, ambiguityOk,
                needsCriteria, writeCriteria, extractCriteria, criteriaOk,
                poDecision, extractDecision, decisionOk,
                splitWanted, splitIssue, extractSplit,
                buildApplyInputs, contextFailed, ambiguityFailed, criteriaFailed, decisionFailed,
                seedFailedResult, applyLabels, setApplyFailedReason,
                isIssueAtEnd, unmarkTriaging, markerRemoved, unmarkFailed, emitTerminal, outResult,
                finish,
            },
            Connections =
            {
                Connect(init, skipIssue),
                ConnectOutcome(skipIssue, "True", outReentryResult),
                ConnectOutcome(skipIssue, "False", computeReEntry),
                Connect(computeReEntry, readPositionStage),
                Connect(readPositionStage, alreadyComplete),

                // Alerts have no issue number to update on re-entry.
                ConnectOutcome(alreadyComplete, "True", emitCompletedReentry),
                Connect(emitCompletedReentry, outReentryResult),
                Connect(outReentryResult, finish),

                // Mark.
                ConnectOutcome(alreadyComplete, "False", emitStarted),
                Connect(emitStarted, isIssueAtStart),
                ConnectOutcome(isIssueAtStart, "True", markTriaging),
                Connect(markTriaging, markerAdded),
                ConnectOutcome(markerAdded, "True", gatherContext),
                ConnectOutcome(markerAdded, "False", markFailed),
                Connect(markFailed, seedFailedResult),
                ConnectOutcome(isIssueAtStart, "False", gatherContext),

                // Context.
                Connect(gatherContext, extractContext),
                Connect(extractContext, contextGathered),
                ConnectOutcome(contextGathered, "False", contextFailed),
                ConnectOutcome(contextGathered, "True", clarify),

                // Ambiguity.
                Connect(clarify, extractAmbiguity),
                Connect(extractAmbiguity, ambiguityOk),
                ConnectOutcome(ambiguityOk, "False", ambiguityFailed),
                ConnectOutcome(ambiguityOk, "True", needsCriteria),

                // Acceptance criteria.
                ConnectOutcome(needsCriteria, "True", writeCriteria),
                Connect(writeCriteria, extractCriteria),
                Connect(extractCriteria, criteriaOk),
                ConnectOutcome(criteriaOk, "False", criteriaFailed),
                ConnectOutcome(criteriaOk, "True", poDecision),
                ConnectOutcome(needsCriteria, "False", poDecision),

                // Decision.
                Connect(poDecision, extractDecision),
                Connect(extractDecision, decisionOk),
                ConnectOutcome(decisionOk, "False", decisionFailed),
                ConnectOutcome(decisionOk, "True", splitWanted),

                // Split.
                ConnectOutcome(splitWanted, "True", splitIssue),
                Connect(splitIssue, extractSplit),
                Connect(extractSplit, buildApplyInputs),
                ConnectOutcome(splitWanted, "False", buildApplyInputs),

                // Every outcome writes its labels.
                Connect(buildApplyInputs, seedFailedResult),
                Connect(contextFailed, seedFailedResult),
                Connect(ambiguityFailed, seedFailedResult),
                Connect(criteriaFailed, seedFailedResult),
                Connect(decisionFailed, seedFailedResult),
                Connect(seedFailedResult, applyLabels),

                ConnectOutcome(applyLabels, "Success", isIssueAtEnd),
                ConnectOutcome(applyLabels, "Failure", setApplyFailedReason),
                Connect(setApplyFailedReason, isIssueAtEnd),

                // Unmark, then the single terminal.
                ConnectOutcome(isIssueAtEnd, "True", unmarkTriaging),
                Connect(unmarkTriaging, markerRemoved),
                ConnectOutcome(markerRemoved, "True", emitTerminal),
                ConnectOutcome(markerRemoved, "False", unmarkFailed),
                Connect(unmarkFailed, emitTerminal),
                ConnectOutcome(isIssueAtEnd, "False", emitTerminal),
                Connect(emitTerminal, outResult),
                Connect(outResult, finish),
            }
        };
        FlowJoins.WaitAny(flowchart, outReentryResult, gatherContext, poDecision, buildApplyInputs, seedFailedResult, isIssueAtEnd, emitTerminal, finish);
        builder.Root = flowchart;
    }

    /// <summary>A failure path: the labels and comment to write, and the reason.</summary>
    private static SetVariable FailWith(
        string id, string name, string reason, string label, string comment,
        Variable<string> skipReason, Variable<string[]> labels, Variable<string> appliedComment,
        Variable<string> cycleOutcome)
    {
        var node = new SetVariable
        {
            Id = id, Name = name,
            Variable = skipReason,
            Value = new Input<object?>(ctx =>
            {
                labels.Set(ctx, new[] { label });
                appliedComment.Set(ctx, comment);
                cycleOutcome.Set(ctx, TriageCycleEvents.OutcomeFailed);
                return (object)reason;
            }),
        };
        node.SetDisplayText(name);
        return node;
    }

    /// <summary>An awaited update-issue-status call that only adds or removes labels.</summary>
    private static DispatchWorkflow IssueLabels(
        string id, string name, Variable<string> repository, Variable<int> itemNumber, Variable<string> tenantId,
        Variable<IDictionary<string, object>?> result, string[]? add, string[]? remove)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id, Name = name,
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issueNumber"] = itemNumber.Get(ctx),
                    ["message"] = "",
                    ["tenantId"] = tenantId.Get(ctx),
                };
                if (add != null) input["addLabels"] = add;
                if (remove != null) input["removeLabels"] = remove;
                return input;
            }),
            WaitForCompletion = new(true),
            Result = new(result),
        };
        dispatch.SetDisplayText(name);
        return dispatch;
    }

    private static string Read(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    private static EmitTriageCycleEventActivity CycleEvent(
        string id, string label,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> eventType,
        Variable<string> repository, Variable<string> itemKey, Variable<int> itemNumber,
        Variable<string> tenantId, Variable<string> itemSource,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> type,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> priority,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> automation,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> decisionStatus,
        System.Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> reason)
    {
        var emit = new EmitTriageCycleEventActivity
        {
            Id = id, Name = label,
            EventType = new Input<string>(eventType),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            ItemKey = new Input<string?>(ctx => itemKey.Get(ctx)),
            ItemNumber = new Input<int>(ctx => itemNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            ItemSource = new Input<string?>(ctx => itemSource.Get(ctx)),
            Type = new Input<string?>(ctx => type(ctx)),
            Priority = new Input<string?>(ctx => priority(ctx)),
            Automation = new Input<string?>(ctx => automation(ctx)),
            DecisionStatus = new Input<string?>(ctx => decisionStatus(ctx)),
            Reason = new Input<string?>(ctx => reason(ctx)),
        };
        emit.SetDisplayText(label);
        return emit;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
