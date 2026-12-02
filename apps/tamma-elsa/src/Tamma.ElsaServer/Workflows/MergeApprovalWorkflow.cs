using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities;
using Tamma.Activities.ADL;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Merge Approval — the human <b>APPROVAL_GATE</b> of the 14-step loop
/// (<c>docs/architecture.md</c> line 840, between CI_CHECK and MERGE). A
/// completed PR suspends on a bookmark until a human decides
/// <i>merge / test / reject</i>; the gate then <b>acts</b> on that decision
/// (dispatching the real <c>merge</c> / <c>testing</c> workflows or rejecting),
/// rather than emitting a bare decision string.
///
/// <para>Build-out (FR-19 / FR-34 / Story 4-6): the activity's 3-way (now 4-way)
/// outcome is branched with typed <see cref="FlowEndpoint"/> edges — every
/// outcome routes to a distinct, explicit path and no edge falls through to
/// success. An unknown / empty decision is an explicit <c>Invalid</c> outcome
/// (NOT a silent "reject") that escalates. Each decision edge emits a
/// <c>MERGE_APPROVAL.*</c> / <c>MERGE.*</c> DCB event via
/// <see cref="EmitMergeApprovalEventActivity"/> through the durable engine event
/// drain (the gate activity itself, a <c>TammaOutcomeActivity</c>, also auto-emits
/// <c>APPROVAL.GATE.STARTED/.FAILED</c>).</para>
///
/// Flow:
///   ReadInputs → WaitMergeApproval (bookmark)
///     ├─ Merge   → EmitMergeRequested → DispatchMerge → (read `success`)
///     │             ├─ success → EmitMerged → MergeOutputs (outcome="merge") → Finish
///     │             └─ failure → EmitMergeFailed → refused because the head moved (HEAD_MOVED)?
///     │                           ├─ yes → StaleOutputs (outcome="stale") → Finish
///     │                           └─ no  → [escalate terminal] (outcome="escalated")
///     ├─ Test    → EmitTestDecision → increment → cap check (>=3)
///     │             ├─ under cap → EmitTestRequested → DispatchTesting (ci-with-debug-retry) → loop back to gate
///     │             └─ over cap  → [escalate terminal] (outcome="escalated")
///     ├─ Reject  → EmitRejected → NotifyRejected → RejectOutputs (outcome="reject") → Finish
///     └─ Invalid → EmitInvalid → [escalate terminal] (outcome="escalated")
///
///   [escalate terminal] = EmitEscalated → NotifyEscalated → EscalateOutputs → Finish
///   (shared by Invalid, a failed merge, and an exceeded test-loop cap)
///
/// <para>Deferred (reported for confirmation): breaking-change detection +
/// mandatory-approval enforcement (FR-34), mode-aware approver policy (FR-32),
/// a finite timeout/reminder arm, and the resume HTTP endpoint
/// (<c>POST /api/adl/{instanceId}/merge-approval</c>) with RBAC. The bookmark
/// resume contract (<c>{decision, feedback, approver}</c>) is honoured.</para>
/// </summary>
public class MergeApprovalWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Merge Approval";
        builder.DefinitionId = "merge-approval";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Human merge/test/reject gate — branches on the decision, acts on it, and audits every edge";

        // SECURITY I1 (fail-closed on internal fault) — the cycle reads this
        // workflow's `outcome` output and ONLY routes "merge" forward to the
        // pr-merged webhook bookmark; "escalated" (and anything unparseable) goes
        // to a loud reportError terminal. If an activity in here THROWS, Elsa's
        // default FaultStrategy would HALT the instance with an incident and
        // produce NO `outcome`, leaving the cycle stuck on `tamma-processing`
        // with no loud terminal (the last no-deadlock hole). Mirror the
        // CleanUpFailedTenantWorkflow precedent: continue-with-incidents so a
        // faulted activity doesn't halt the workflow, AND seed the `outcome`
        // output to "escalated" up front (below at ReadInputs) so a fault that
        // stops the flow before a terminal still yields a parseable, fail-closed
        // outcome the cycle routes to reportError. The happy-path terminals
        // overwrite it with the real outcome.
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        // ================================================================
        // Variables
        // ================================================================
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var issueNumberVar = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var prNumberVar = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrlVar = builder.WithVariable<string>("PrUrl", "").Persisted();
        var tenantIdVar = builder.WithVariable<string>("TenantId", "").Persisted();
        var expectedHeadShaVar = builder.WithVariable<string>("ExpectedHeadSha", "").Persisted();
        var mergeFailureCodeVar = builder.WithVariable<string>("MergeFailureCode", "").Persisted();
        var breakingChangeVar = builder.WithVariable<bool>("BreakingChange", false).Persisted();
        var closeAssociatedIssueVar = builder.WithVariable<bool>("CloseAssociatedIssue", true).Persisted();
        var baseBranchVar = builder.WithVariable<string>("BaseBranch", "").Persisted();
        var workItemJsonVar = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var callerRetestsSync = builder.WithVariable<bool>("CallerRetestsSync", false).Persisted();
        var syncOutcomeVar = builder.WithVariable<string>("BranchSyncOutcome", "").Persisted();

        var decisionVar = builder.WithVariable<string>("Decision", "").Persisted();
        var feedbackVar = builder.WithVariable<string>("Feedback", "").Persisted();
        var approverVar = builder.WithVariable<string>("Approver", "").Persisted();

        // Result of the dispatched merge sub-workflow (CRITICAL-2) + the test loop
        // iteration counter (CRITICAL-3). subResult captures any DispatchWorkflow
        // outputs; mergeSuccessVar is the `success` flag the merge workflow emits.
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var mergeSuccessVar = builder.WithVariable<bool>("MergeSuccess", false).Persisted();
        var testIterationCountVar = builder.WithVariable<int>("TestIterationCount", 0).Persisted();

        // Max test re-runs before escalating — mirrors PlanMaxRevisions /
        // TaskMaxRevisions (>=3) in SingleIssueCycleWorkflow so an unbounded
        // test → gate → test loop can never spin forever.
        const int MaxTestIterations = 3;

        // ================================================================
        // 0. SECURITY I1 — seed the fail-closed default outcome
        // ================================================================
        // Set `outcome = "escalated"` BEFORE anything that can fault. If a later
        // activity throws (and continue-with-incidents stops the flow before a
        // terminal OutputsSequence runs), the workflow output still carries
        // "escalated", which the cycle routes to its loud reportError terminal —
        // never a silent "merge", never a stuck instance. The happy-path
        // terminals below overwrite this with the real outcome.
        var defaultOutcome = new SetOutput
        {
            Id = "DefaultOutcome",
            OutputName = new("outcome"),
            OutputValue = new(_ => (object)"escalated"),
        };
        defaultOutcome.SetDisplayText("Default Outcome = escalated");

        // ================================================================
        // 1. Read inputs
        // ================================================================
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                issueNumberVar.Set(ctx, ctx.GetInput<int>("issueNumber"));
                prNumberVar.Set(ctx, ctx.GetInput<int>("prNumber"));
                prUrlVar.Set(ctx, ctx.GetInput<string>("prUrl") ?? "");
                tenantIdVar.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                callerRetestsSync.Set(ctx, ctx.GetInput<bool>("callerRetestsSync"));
                expectedHeadShaVar.Set(ctx, ctx.GetInput<string>("expectedHeadSha") ?? "");
                breakingChangeVar.Set(ctx, ctx.GetInput<bool>("breakingChange"));
                closeAssociatedIssueVar.Set(ctx, UpdateIssueStatusWorkflow.ReadOptionalBool(ctx.GetInput<object>("closeAssociatedIssue"), true));
                baseBranchVar.Set(ctx, ctx.GetInput<string>("baseBranch") ?? "");
                workItemJsonVar.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                return (object)repo;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        // ================================================================
        // 2. Wait for the human decision (bookmark; 4 typed outcomes)
        // ================================================================
        var waitMerge = new WaitForMergeApprovalActivity
        {
            Id = "WaitMergeApproval", Name = "Wait Merge Approval",
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumberVar.Get(ctx)),
            PrUrl = new Input<string?>(ctx => prUrlVar.Get(ctx)),
            // SECURITY C2 — tenant + repo fold into the bookmark name so the gate
            // is globally unique and a cross-tenant/cross-repo resume can't target it.
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            BreakingChange = new Input<bool>(ctx => breakingChangeVar.Get(ctx)),
            Decision = new Output<string?>(decisionVar),
            Feedback = new Output<string?>(feedbackVar),
            Approver = new Output<string?>(approverVar),
        };
        waitMerge.SetDisplayText("Wait Merge Approval");

        // ================================================================
        // 3a. Merge path — emit MERGE.REQUESTED → dispatch the real merge workflow
        // ================================================================
        var emitMergeRequested = EmitGateEvent(
            "EmitMergeRequested", "Emit MERGE.REQUESTED",
            MergeApprovalEvents.MergeRequested,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        // branch-sync before the merge: the human approved THIS revision. Up to date →
        // merge it. Changed (updated from the base or conflicts resolved, CI re-run) →
        // "synced": the cycle re-runs the scan and the review on the new commit and comes
        // back to this gate, instead of merging a revision nobody approved. A person is
        // needed → the escalate terminal.
        var dispatchBranchSync = new DispatchWorkflow
        {
            Id = "DispatchBranchSync", Name = "Branch Sync Before Merge",
            WorkflowDefinitionId = new(BranchSyncWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["prNumber"] = prNumberVar.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranchVar.Get(ctx) ?? "",
                ["issueNumber"] = issueNumberVar.Get(ctx),
                ["tenantId"] = tenantIdVar.Get(ctx) ?? "",
                ["workItemJson"] = workItemJsonVar.Get(ctx) ?? "",
                ["reTest"] = !callerRetestsSync.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        dispatchBranchSync.SetDisplayText("Branch Sync Before Merge");

        var branchSyncRoute = new FlowSwitch
        {
            Id = "BranchSyncRoute", Name = "Branch Sync Result",
            Cases =
            {
                new Elsa.Workflows.Activities.Flowchart.Models.FlowSwitchCase("UpToDate", ctx =>
                {
                    var o = subResult.Get(ctx) is { } r && r.TryGetValue("outcome", out var v) ? v?.ToString() ?? "" : "";
                    syncOutcomeVar.Set(ctx, o);
                    return o == Tamma.Core.BranchSync.BranchSyncOutcome.UpToDate;
                }),
                new Elsa.Workflows.Activities.Flowchart.Models.FlowSwitchCase("Changed", ctx => Tamma.Core.BranchSync.BranchSyncOutcome.Changed(syncOutcomeVar.Get(ctx))),
                new Elsa.Workflows.Activities.Flowchart.Models.FlowSwitchCase("NeedsHuman", ctx => true), // needs_human + any unknown → escalate
            },
        };
        branchSyncRoute.SetDisplayText("Branch Sync Result");

        // Up to date, but the branch may still have moved since the scan and review
        // judged it (a base-push branch-sync resolved conflicts while the gate waited).
        // Moved → "synced" too: re-judge, never merge a revision nobody approved. Unknown
        // → the merge itself refuses a moved head.
        var checkHeadBeforeMerge = new CheckJudgedHeadActivity
        {
            Id = "CheckHeadBeforeMerge", Name = "Still At The Judged Commit?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            ScannedSha = new Input<string?>(ctx => expectedHeadShaVar.Get(ctx)),
            ReviewedSha = new Input<string?>(ctx => expectedHeadShaVar.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumberVar.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
        };
        checkHeadBeforeMerge.SetDisplayText("Still At The Judged Commit?");

        var headPinned = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(expectedHeadShaVar.Get(ctx)))
        {
            Id = "HeadPinned", Name = "Merge Pinned To A Commit?",
        };
        headPinned.SetDisplayText("Merge Pinned To A Commit?");

        var syncedOutputs = OutputsSequence(
            "SyncedOutputs", "Synced Outputs", SyncedOutcome, decisionVar, feedbackVar, approverVar);

        var dispatchMerge = new DispatchWorkflow
        {
            Id = "DispatchMerge", Name = "Dispatch Merge",
            WorkflowDefinitionId = new("merge"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["prNumber"] = prNumberVar.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumberVar.Get(ctx),
                ["tenantId"] = tenantIdVar.Get(ctx),
                // The single-issue cycle passes false: it closes the issue itself, after deploy.
                ["closeAssociatedIssue"] = closeAssociatedIssueVar.Get(ctx),
                // The commit the scan and review judged. The merge happens only if the
                // branch is still at it (checked by the API right before the merge).
                ["expectedHeadSha"] = expectedHeadShaVar.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult), // CRITICAL-2 — read the merge `success` output
        };
        dispatchMerge.SetDisplayText("Dispatch Merge");

        // CRITICAL-2 — a swallowed merge failure used to route to the merge/success
        // terminal anyway (the cycle then hung on a `pr-merged` webhook that never
        // fires). Read the dispatched merge workflow's `success` output and branch:
        // success → MergeOutputs (outcome="merge"); failure → the escalate terminal
        // (loud, error-status MERGE.FAILED + ESCALATED events) with outcome="escalated".
        var extractMergeSuccess = Assign(mergeSuccessVar, ctx =>
        {
            var result = subResult.Get(ctx);
            mergeFailureCodeVar.Set(ctx,
                result != null && result.TryGetValue("failureCode", out var fc) ? fc?.ToString() ?? "" : "");
            if (result != null && result.TryGetValue("success", out var s))
            {
                // Tolerant read (#15 sibling) — boxed bool / string / JsonElement, fail-closed.
                return (object)ResumeInput.AsBool(s);
            }
            // No readable success flag → treat as a failed merge (never a silent
            // success). The cycle's CRITICAL-1 switch routes escalated → reportError.
            return (object)false;
        }, "ExtractMergeSuccess", "Extract Merge Success");

        var mergeSucceededCheck = new FlowDecision(ctx => mergeSuccessVar.Get(ctx))
        {
            Id = "MergeSucceeded",
            Name = "Merge Succeeded?",
        };
        mergeSucceededCheck.SetDisplayText("Merge Succeeded?");

        var emitMergeFailed = EmitGateEvent(
            "EmitMergeFailed", "Emit MERGE.FAILED",
            MergeApprovalEvents.MergeFailed,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        // MINOR-1 — emit the DECISION.MERGED audit event on the successful-merge
        // edge (the constant existed but was never emitted).
        var emitMerged = EmitGateEvent(
            "EmitMerged", "Emit MERGE_APPROVAL.DECISION.MERGED",
            MergeApprovalEvents.DecisionMerged,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        var mergeOutputs = OutputsSequence(
            "MergeOutputs", "Merge Outputs", "merge", decisionVar, feedbackVar, approverVar);

        // The merge was refused because the branch is no longer at the commit that was
        // scanned and reviewed. That is not a broken merge: nothing was merged, and the
        // scan and review are stale. The caller hands the issue to a person (outcome="stale").
        var mergeRefusedStale = new FlowDecision(ctx => IsHeadMoved(mergeFailureCodeVar.Get(ctx)))
        {
            Id = "MergeRefusedStale",
            Name = "Refused: Head Moved?",
        };
        mergeRefusedStale.SetDisplayText("Refused: Head Moved?");

        var staleOutputs = OutputsSequence(
            "StaleOutputs", "Stale Outputs", StaleOutcome, decisionVar, feedbackVar, approverVar);

        // ================================================================
        // 3b. Test path — emit DECISION.TEST → cap check → TEST_REQUESTED →
        //     dispatch testing → loop back to the gate (bounded, CRITICAL-3)
        // ================================================================
        // MINOR-1 — emit the DECISION.TEST audit event on the test edge (the
        // constant existed but was never emitted). TEST_REQUESTED stays the
        // dispatch-time event below.
        var emitTestDecision = EmitGateEvent(
            "EmitTestDecision", "Emit MERGE_APPROVAL.DECISION.TEST",
            MergeApprovalEvents.DecisionTest,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        var emitTestRequested = EmitGateEvent(
            "EmitTestRequested", "Emit MERGE_APPROVAL.TEST_REQUESTED",
            MergeApprovalEvents.TestRequested,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        // CRITICAL-3 — bound the test → gate → test loop. Increment a counter on
        // every Test decision and cap it (mirrors PlanMaxRevisions / TaskMaxRevisions
        // >=3 in SingleIssueCycleWorkflow). Over the cap → escalate (loud) instead of
        // re-running CI forever.
        var incrementTestIteration = new SetVariable
        {
            Id = "IncrementTestIteration", Name = "Increment Test Iteration",
            Variable = testIterationCountVar,
            Value = new Input<object?>(ctx => (object)(testIterationCountVar.Get(ctx) + 1)),
        };
        incrementTestIteration.SetDisplayText("Increment Test Iteration");

        var testMaxIterationsCheck = new FlowDecision(
            ctx => testIterationCountVar.Get(ctx) >= MaxTestIterations)
        {
            Id = "TestMaxIterations",
            Name = "Test Max Iterations?",
        };
        testMaxIterationsCheck.SetDisplayText("Test Max Iterations?");

        // The platform has no standalone "testing" definition; the loop's
        // test/CI sub-workflow is "ci-with-debug-retry" (the build-out spec lists
        // it as the alternative). Re-run it, then loop back to the gate.
        var dispatchTesting = new DispatchWorkflow
        {
            Id = "DispatchTesting", Name = "Dispatch Testing",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["prNumber"] = prNumberVar.Get(ctx),
                ["issueNumber"] = issueNumberVar.Get(ctx),
                ["tenantId"] = tenantIdVar.Get(ctx),
            }),
            WaitForCompletion = new(true), // need the test result before re-deciding
        };
        dispatchTesting.SetDisplayText("Dispatch Testing");

        // ================================================================
        // 3c. Reject path — emit REJECTED → label/comment the PR → terminal
        // ================================================================
        var emitRejected = EmitGateEvent(
            "EmitRejected", "Emit MERGE_APPROVAL.DECISION.REJECTED",
            MergeApprovalEvents.DecisionRejected,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        var notifyRejected = NotifyIssue(
            "NotifyRejected", repository, issueNumberVar,
            "🚫 PR rejected at the merge-approval gate.",
            addLabels: new[] { "tamma-rejected" },
            removeLabels: new[] { "tamma-processing" });

        var rejectOutputs = OutputsSequence(
            "RejectOutputs", "Reject Outputs", "reject", decisionVar, feedbackVar, approverVar);

        // ================================================================
        // 3d. Invalid path — emit DECISION.INVALID → ESCALATED → notify owners →
        //     terminal (loud). Unknown / empty decision NEVER silently rejects a
        //     good PR — and it ESCALATES (it does NOT loop back to the gate).
        // ================================================================
        // MINOR-1 — emit the DECISION.INVALID audit event on the invalid edge
        // (the constant existed but was never emitted) before escalating.
        var emitInvalid = EmitGateEvent(
            "EmitInvalid", "Emit MERGE_APPROVAL.DECISION.INVALID",
            MergeApprovalEvents.DecisionInvalid,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        var emitEscalated = EmitGateEvent(
            "EmitEscalated", "Emit MERGE_APPROVAL.ESCALATED",
            MergeApprovalEvents.Escalated,
            issueNumberVar, prNumberVar, tenantIdVar, decisionVar, approverVar, feedbackVar);

        var notifyEscalated = NotifyIssue(
            "NotifyEscalated", repository, issueNumberVar,
            "⚠️ Merge-approval gate received an invalid decision — needs human attention.",
            addLabels: new[] { "tamma-needs-human" });

        var escalateOutputs = OutputsSequence(
            "EscalateOutputs", "Escalate Outputs", "escalated", decisionVar, feedbackVar, approverVar);

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart — typed-outcome branching, no dangling edge, no fall-through
        // ================================================================
        var flowchart = new Flowchart
        {
            Id = "MergeApprovalFlowchart",
            Name = "Merge Approval Flowchart",
            Start = defaultOutcome,
            Activities =
            {
                defaultOutcome, readInputs, waitMerge,
                emitMergeRequested, dispatchBranchSync, branchSyncRoute, headPinned, checkHeadBeforeMerge, syncedOutputs, dispatchMerge,
                extractMergeSuccess, mergeSucceededCheck,
                emitMerged, mergeOutputs, emitMergeFailed, mergeRefusedStale, staleOutputs,
                emitTestDecision, incrementTestIteration, testMaxIterationsCheck,
                emitTestRequested, dispatchTesting,
                emitRejected, notifyRejected, rejectOutputs,
                emitInvalid, emitEscalated, notifyEscalated, escalateOutputs,
                finish,
            },
            Connections =
            {
                Connect(defaultOutcome, readInputs),
                Connect(readInputs, waitMerge),

                // ── Merge → emit MERGE.REQUESTED → dispatch merge → READ success ──
                // CRITICAL-2: branch on the merge sub-workflow's `success` output.
                //   success → DECISION.MERGED → merge outputs → finish
                //   failure → MERGE.FAILED → escalate terminal (loud), never success
                ConnectOutcome(waitMerge, "Merge", emitMergeRequested),
                Connect(emitMergeRequested, dispatchBranchSync),
                Connect(dispatchBranchSync, branchSyncRoute),
                ConnectOutcome(branchSyncRoute, "UpToDate", headPinned),
                ConnectOutcome(headPinned, "False", dispatchMerge),
                ConnectOutcome(headPinned, "True", checkHeadBeforeMerge),
                ConnectOutcome(checkHeadBeforeMerge, "Current", dispatchMerge),
                ConnectOutcome(checkHeadBeforeMerge, "Unknown", dispatchMerge),
                ConnectOutcome(checkHeadBeforeMerge, "Moved", syncedOutputs),
                ConnectOutcome(branchSyncRoute, "Changed", syncedOutputs),
                Connect(syncedOutputs, finish),
                ConnectOutcome(branchSyncRoute, "NeedsHuman", emitEscalated),
                Connect(dispatchMerge, extractMergeSuccess),
                Connect(extractMergeSuccess, mergeSucceededCheck),
                ConnectOutcome(mergeSucceededCheck, "True", emitMerged),
                Connect(emitMerged, mergeOutputs),
                Connect(mergeOutputs, finish),
                ConnectOutcome(mergeSucceededCheck, "False", emitMergeFailed),
                Connect(emitMergeFailed, mergeRefusedStale),
                ConnectOutcome(mergeRefusedStale, "True", staleOutputs),
                Connect(staleOutputs, finish),
                ConnectOutcome(mergeRefusedStale, "False", emitEscalated), // funnel into the loud escalate terminal

                // ── Test → emit DECISION.TEST → increment → CAP CHECK ──
                // CRITICAL-3: bounded loop. Under the cap → TEST_REQUESTED → re-run
                // CI → loop back to the gate. At/over the cap → escalate (loud).
                ConnectOutcome(waitMerge, "Test", emitTestDecision),
                Connect(emitTestDecision, incrementTestIteration),
                Connect(incrementTestIteration, testMaxIterationsCheck),
                ConnectOutcome(testMaxIterationsCheck, "False", emitTestRequested),
                Connect(emitTestRequested, dispatchTesting),
                Connect(dispatchTesting, waitMerge), // loop back to the gate for a re-decision
                ConnectOutcome(testMaxIterationsCheck, "True", emitEscalated), // cap → escalate

                // ── Reject → emit → label/comment → reject outputs → finish (NOT success) ──
                ConnectOutcome(waitMerge, "Reject", emitRejected),
                Connect(emitRejected, notifyRejected),
                Connect(notifyRejected, rejectOutputs),
                Connect(rejectOutputs, finish),

                // ── Invalid → emit DECISION.INVALID → ESCALATED → notify → outputs → finish ──
                // (explicit failure terminal — no silent reject, no fall-through to success,
                //  no loop back to the gate)
                ConnectOutcome(waitMerge, "Invalid", emitInvalid),
                Connect(emitInvalid, emitEscalated),

                // ── TimedOut → straight to the shared escalate terminal ──
                // The gate's durable approval SLA (Adl:MergeApprovalTimeoutMinutes,
                // default 24h) fired with nobody having decided. Before it existed this
                // gate waited forever, pinning the cycle instance — and one of the ADL's
                // MaxConcurrent slots — on a PR no human ever looked at. Routed to the
                // SAME loud terminal as an invalid decision (outcome="escalated", which
                // the cycle routes to reportError): an expired gate is a human-attention
                // problem, never an implicit approval.
                ConnectOutcome(waitMerge, "TimedOut", emitEscalated),

                // Shared loud escalate terminal (invalid decision / failed merge /
                // test-loop cap exceeded / expired approval SLA) → notify owners →
                // escalate outputs → finish
                Connect(emitEscalated, notifyEscalated),
                Connect(notifyEscalated, escalateOutputs),
                Connect(escalateOutputs, finish),
            }
        };
        // The merge and the synced terminal are each reached from mutually exclusive
        // branches after the branch-sync: proceed on whichever one ran.
        FlowJoins.WaitAny(flowchart, dispatchMerge, syncedOutputs, emitEscalated);
        builder.Root = flowchart;
    }

    /// <summary>
    /// A gate event-emit node carrying the issue/pr/tenant + decision context.
    /// </summary>
    private static EmitMergeApprovalEventActivity EmitGateEvent(
        string id, string label, string eventType,
        Variable<int> issueNumber, Variable<int> prNumber, Variable<string> tenantId,
        Variable<string> decision, Variable<string> approver, Variable<string> feedback)
    {
        var emit = new EmitMergeApprovalEventActivity
        {
            Id = id, Name = label,
            EventType = new Input<string>(_ => eventType),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Decision = new Input<string?>(ctx => decision.Get(ctx)),
            Approver = new Input<string?>(ctx => approver.Get(ctx)),
            Feedback = new Input<string?>(ctx => feedback.Get(ctx)),
        };
        emit.SetDisplayText(label);
        return emit;
    }

    /// <summary>
    /// A <see cref="SetVariable"/> node that assigns <paramref name="valueFunc"/>
    /// to <paramref name="variable"/> — mirrors the cycle's Assign helper.
    /// </summary>
    private static SetVariable Assign(
        Variable variable,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, object?> valueFunc,
        string id, string name)
    {
        var sv = new SetVariable { Id = id, Name = name, Variable = variable, Value = new Input<object?>(valueFunc) };
        sv.SetDisplayText(name);
        return sv;
    }

    /// <summary>
    /// Terminal output sequence: surfaces <c>decision</c> / <c>feedback</c> /
    /// <c>approver</c> plus an explicit <c>outcome</c> token so the parent (and
    /// the cycle) can read the gate result without re-deriving it.
    /// </summary>
    private static Sequence OutputsSequence(
        string id, string label, string outcome,
        Variable<string> decision, Variable<string> feedback, Variable<string> approver)
    {
        var seq = new Sequence
        {
            Id = id, Name = label,
            Activities =
            {
                WithLabel(new SetOutput { Id = $"{id}_Outcome", OutputName = new("outcome"), OutputValue = new(_ => (object)outcome) }, "Output outcome"),
                WithLabel(new SetOutput { Id = $"{id}_Decision", OutputName = new("decision"), OutputValue = new(ctx => (object)(decision.Get(ctx) ?? "")) }, "Output decision"),
                WithLabel(new SetOutput { Id = $"{id}_Feedback", OutputName = new("feedback"), OutputValue = new(ctx => (object)(feedback.Get(ctx) ?? "")) }, "Output feedback"),
                WithLabel(new SetOutput { Id = $"{id}_Approver", OutputName = new("approver"), OutputValue = new(ctx => (object)(approver.Get(ctx) ?? "")) }, "Output approver"),
            }
        };
        seq.SetDisplayText(label);
        return seq;
    }

    /// <summary>
    /// Fire-and-forget dispatch to the update-issue-status sub-workflow — same
    /// helper shape the cycle uses to label / comment an issue.
    /// </summary>
    private static DispatchWorkflow NotifyIssue(
        string id,
        Variable<string> repository,
        Variable<int> issueNumber,
        string message,
        string[]? addLabels = null,
        string[]? removeLabels = null)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id,
            Name = $"Notify: {message[..Math.Min(message.Length, 30)]}",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issueNumber"] = issueNumber.Get(ctx),
                    ["message"] = message,
                };
                if (addLabels != null) input["addLabels"] = addLabels;
                if (removeLabels != null) input["removeLabels"] = removeLabels;
                return input;
            }),
            WaitForCompletion = new(false), // fire and forget
        };
        dispatch.SetDisplayText($"Notify: {message[..Math.Min(message.Length, 30)]}");
        return dispatch;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    /// <summary>The gate's outcome when the merge was refused because the branch moved after it was scanned and reviewed.</summary>
    public const string StaleOutcome = "stale";

    /// <summary>The branch was brought up to date with its base at the merge gate (and CI
    /// re-ran). Nothing was merged; the caller re-judges the new commit and asks again.</summary>
    public const string SyncedOutcome = "synced";

    /// <summary>True for the merge failure code that means "the branch is not at the judged commit".</summary>
    public static bool IsHeadMoved(string? mergeFailureCode)
        => string.Equals(mergeFailureCode?.Trim(), Tamma.Core.CodeReview.JudgedHead.HeadMovedCode, StringComparison.OrdinalIgnoreCase);

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
