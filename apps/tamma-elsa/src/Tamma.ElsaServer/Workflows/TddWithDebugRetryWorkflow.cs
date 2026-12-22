using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Core.Debugging;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// TDD with debug retry: brings one failed task to a tested commit, in a bounded loop. Each round
/// diagnoses the last failure (<c>debug-diagnosis</c>, senior_developer / debug-rootcause) and runs
/// <c>tdd-cycle</c> again with the failure and the diagnosis: one agent run on the task's branch,
/// a check that the branch head moved, and CI on that commit. The next round gets the new failure.
///
/// <para>A caller whose run already failed passes <c>failure</c>, so the loop starts with a
/// diagnosis. A diagnosis that could not be made does not stop the loop: the agent still gets the
/// failure, and only a tested commit ends it with success. A failure another run cannot fix (a
/// person stopped the run, no branch, no CI) ends it at once with its reason.</para>
///
/// Flow:
///   init → failure known? —False→ STARTED → tdd-cycle → passed? —True→ success
///            │True                    ↑                     └False→ FAILED → another run can help?
///            ↓                        │                                        True → failure known?
///          budget left? —True→ diagnose                                        False → stopped, failure
///            └False→ exhausted, failure
///
/// Inputs:  storyId, planJson (the task), repositoryUrl, branchName, failure, workItemJson,
///          conventions, role, action, skillLevel, issueNumber, tenantId, maxRetries (default 3)
/// Outputs: success, errorMessage, finishReason, tddDebugAttempt, commitSha
/// </summary>
public class TddWithDebugRetryWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "TDD with Debug Retry";
        builder.DefinitionId = "tdd-with-debug-retry";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Dispatches TDD cycle with a graph-enforced, bounded debug-retry loop and an explicit exhaustion terminal";

        // ================================================================
        // Variables
        // ================================================================
        var storyId = builder.WithVariable<string>("StoryId", "").Persisted();
        var planJson = builder.WithVariable<string>("PlanJson", "").Persisted();
        var repositoryUrl = builder.WithVariable<string>("RepositoryUrl", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var skillLevel = builder.WithVariable<int>("SkillLevel", 5).Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        // tddDebugAttempt is ALWAYS reset to 0 on entry (see initInputs) so each
        // invocation — including a re-dispatch from a parent re-run — gets the full
        // retry budget regardless of any stale counter (sibling parity with
        // CiWithDebugRetryWorkflow's ciRetryCount reset).
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var role = builder.WithVariable<string>("Role", "").Persisted();
        var action = builder.WithVariable<string>("Action", "").Persisted();
        var tddDebugAttempt = builder.WithVariable<int>("TddDebugAttempt", 0).Persisted();
        var maxRetries = builder.WithVariable<int>("MaxRetries", 3).Persisted();
        // Stable per-issue/story TDD session id, derived once in init and shared by the
        // tdd-cycle and debugging dispatches so retries correlate into ONE TDD session
        // (instead of a fresh Guid per dispatch). Lets resumed runs dedupe.
        var sessionId = builder.WithVariable<string>("SessionId", "").Persisted();
        // What failed last, with what the agent and CI said. Empty until something failed. Only the
        // next run and the diagnosis get it; events and the caller get lastReason in fixed words.
        var lastTddError = builder.WithVariable<string>("LastTddError", "").Persisted();
        var lastReason = builder.WithVariable<string>("LastReason", "").Persisted();
        // tdd-not-converged (budget used up), or the cycle's own reason when no other run can help.
        var finishReason = builder.WithVariable<string>("FinishReason", TddDebugEvents.ReasonNotConverged).Persisted();
        // The last diagnosis: its hypotheses (JSON array) and its document id.
        var diagnosis = builder.WithVariable<string>("Diagnosis", "").Persisted();
        var diagnosisDocumentId = builder.WithVariable<string>("DiagnosisDocumentId", "").Persisted();
        // Its own id per attempt: a diagnosis is a document of its session, and an accepted
        // document of the same session is returned again instead of a new diagnosis.
        var diagnosisSessionId = builder.WithVariable<string>("DiagnosisSessionId", "").Persisted();

        // DispatchWorkflow result capture
        var tddResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var diagnosisResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // ================================================================
        // INIT: Capture inputs, reset counter, derive a stable session id
        // ================================================================
        var initInputs = new SetVariable
        {
            Id = "InitTddRetryInputs",
            Name = "Init Inputs",
            Variable = storyId,
            Value = new Input<object?>(ctx =>
            {
                var plan = ctx.GetInput<string>("planJson");
                if (!string.IsNullOrEmpty(plan)) planJson.Set(ctx, plan);
                var repo = ctx.GetInput<string>("repositoryUrl");
                if (!string.IsNullOrEmpty(repo)) repositoryUrl.Set(ctx, repo);
                var branch = ctx.GetInput<string>("branchName");
                if (!string.IsNullOrEmpty(branch)) branchName.Set(ctx, branch);
                var skill = ctx.GetInput<int>("skillLevel");
                if (skill > 0) skillLevel.Set(ctx, skill);
                var issue = ctx.GetInput<int>("issueNumber");
                if (issue > 0) issueNumber.Set(ctx, issue);
                var acctId = ctx.GetInput<string>("tenantId");
                if (!string.IsNullOrEmpty(acctId)) tenantId.Set(ctx, acctId);
                var inputMaxRetries = ctx.GetInput<int?>("maxRetries");
                if (inputMaxRetries.HasValue) maxRetries.Set(ctx, inputMaxRetries.Value);

                var resolvedStory = ctx.GetInput<string>("storyId") ?? "";

                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                role.Set(ctx, ctx.GetInput<string>("role") ?? "");
                action.Set(ctx, ctx.GetInput<string>("action") ?? "");
                lastTddError.Set(ctx, ctx.GetInput<string>("failure") ?? "");
                lastReason.Set(ctx, string.IsNullOrWhiteSpace(ctx.GetInput<string>("failure")) ? "" : TddTaskRun.Reason.EarlierFailure);

                // Reset the retry counter on every entry (full budget per invocation).
                tddDebugAttempt.Set(ctx, 0);

                // Derive a stable TDD session id shared across the cycle + debug
                // dispatches so retries correlate into one session. Falls back to a
                // fresh Guid only when neither issueNumber nor storyId is known.
                var derivedIssue = issue > 0 ? issue : ctx.GetInput<int>("issueNumber");
                var sid = derivedIssue > 0 || !string.IsNullOrEmpty(resolvedStory)
                    ? $"tdd-{(derivedIssue > 0 ? derivedIssue.ToString() : "0")}-{resolvedStory}"
                    : $"tdd-{Guid.NewGuid():N}";
                sessionId.Set(ctx, sid);

                return (object)resolvedStory;
            })
        };
        initInputs.SetDisplayText("Init Inputs");

        // The one entry of the loop. A failure to work from (the caller's, or the last cycle's)
        // goes to the budget check and the diagnosis; without one the first cycle starts.
        var failureKnown = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(lastTddError.Get(ctx)))
        { Id = "FailureKnown", Name = "Failure Known?" };
        failureKnown.SetDisplayText("Failure Known?");

        // ================================================================
        // DCB: TDD_DEBUG.CYCLE.STARTED — emitted before EACH cycle dispatch
        //      (also the loop re-entry point, so every dispatch is audited).
        // ================================================================
        var emitCycleStarted = new EmitTddDebugEventActivity
        {
            Id = "EmitCycleStarted", Name = "Emit TDD_DEBUG.CYCLE.STARTED",
            EventType = new Input<string>(_ => TddDebugEvents.CycleStarted),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
        };
        emitCycleStarted.SetDisplayText("Emit TDD_DEBUG.CYCLE.STARTED");

        // ================================================================
        // TDD Cycle (dispatch to existing tdd-cycle workflow)
        // ================================================================
        var tddCycle = new DispatchWorkflow
        {
            Id = "DispatchTddCycle",
            Name = "TDD Cycle",
            WorkflowDefinitionId = new("tdd-cycle"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(ctx),
                ["storyId"] = storyId.Get(ctx),
                ["taskDescription"] = planJson.Get(ctx),
                ["failure"] = lastTddError.Get(ctx) ?? "",
                ["diagnosis"] = diagnosis.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["conventions"] = conventions.Get(ctx) ?? "",
                ["role"] = role.Get(ctx) ?? "",
                ["action"] = action.Get(ctx) ?? "",
                ["repositoryUrl"] = repositoryUrl.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["skillLevel"] = skillLevel.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(tddResult)
        };
        tddCycle.SetDisplayText("TDD Cycle");

        // ================================================================
        // TDD Success check (gate on the dispatched cycle's success — no false success)
        // ================================================================
        var tddSuccess = new FlowDecision(ctx =>
        {
            var result = tddResult.Get(ctx);
            if (result != null && result.TryGetValue("success", out var s))
                return s is true || s?.ToString() == "True";
            return false;
        })
        { Id = "TddSuccess", Name = "TDD Passed?" };
        tddSuccess.SetDisplayText("TDD Passed?");

        // ================================================================
        // DCB: TDD_DEBUG.CYCLE.PASSED (success path)
        // ================================================================
        var emitCyclePassed = new EmitTddDebugEventActivity
        {
            Id = "EmitCyclePassed", Name = "Emit TDD_DEBUG.CYCLE.PASSED",
            EventType = new Input<string>(_ => TddDebugEvents.CyclePassed),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
        };
        emitCyclePassed.SetDisplayText("Emit TDD_DEBUG.CYCLE.PASSED");

        var emitCompletedSuccess = new EmitTddDebugEventActivity
        {
            Id = "EmitCompletedSuccess", Name = "Emit TDD_DEBUG.COMPLETED.SUCCESS",
            EventType = new Input<string>(_ => TddDebugEvents.CompletedSuccess),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
        };
        emitCompletedSuccess.SetDisplayText("Emit TDD_DEBUG.COMPLETED.SUCCESS");

        // ================================================================
        // DCB: TDD_DEBUG.CYCLE.FAILED (failure path) — also captures the reason
        //      and the full evidence for the next round.
        // ================================================================
        var captureTddError = new SetVariable
        {
            Id = "CaptureTddError", Name = "Capture TDD Error",
            Variable = lastTddError,
            Value = new Input<object?>(ctx =>
            {
                var (reason, failure) = ReadFailure(tddResult.Get(ctx));
                lastReason.Set(ctx, reason);
                return (object)failure;
            })
        };
        captureTddError.SetDisplayText("Capture TDD Error");

        var emitCycleFailed = new EmitTddDebugEventActivity
        {
            Id = "EmitCycleFailed", Name = "Emit TDD_DEBUG.CYCLE.FAILED",
            EventType = new Input<string>(_ => TddDebugEvents.CycleFailed),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
            FailureReason = new Input<string?>(ctx => lastReason.Get(ctx)),
        };
        emitCycleFailed.SetDisplayText("Emit TDD_DEBUG.CYCLE.FAILED");

        // A person's stop, a missing branch or a platform without CI is not fixed by another run.
        var canRetry = new FlowDecision(ctx =>
            tddResult.Get(ctx)?.TryGetValue("retryable", out var r) == true && Tamma.Activities.ResumeInput.AsBool(r))
        { Id = "CanRetry", Name = "Can Another Run Help?" };
        canRetry.SetDisplayText("Can Another Run Help?");

        // ================================================================
        // TDD Debug retry guard (graph-enforced bound: < maxRetries)
        // ================================================================
        var tddDebugGuard = new FlowDecision(ctx => tddDebugAttempt.Get(ctx) < maxRetries.Get(ctx))
        { Id = "TddDebugGuard", Name = "TDD Debug < Max?" };
        tddDebugGuard.SetDisplayText("TDD Debug < Max?");

        // ================================================================
        // Increment TDD debug counter
        // ================================================================
        var incrementTddDebug = new SetVariable
        {
            Id = "IncrTddDebug",
            Name = "Increment TDD Debug",
            Variable = tddDebugAttempt,
            Value = new Input<object?>(ctx =>
            {
                var attempt = tddDebugAttempt.Get(ctx) + 1;
                diagnosisSessionId.Set(ctx, $"{sessionId.Get(ctx)}-{ctx.GetWorkflowExecutionContext().Id}-{attempt}");
                return (object)attempt;
            })
        };
        incrementTddDebug.SetDisplayText("Increment TDD Debug");

        // ================================================================
        // DCB: TDD_DEBUG.DEBUG.ATTEMPTED
        // ================================================================
        var emitDebugAttempted = new EmitTddDebugEventActivity
        {
            Id = "EmitDebugAttempted", Name = "Emit TDD_DEBUG.DEBUG.ATTEMPTED",
            EventType = new Input<string>(_ => TddDebugEvents.DebugAttempted),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
            FailureReason = new Input<string?>(ctx => lastReason.Get(ctx)),
        };
        emitDebugAttempted.SetDisplayText("Emit TDD_DEBUG.DEBUG.ATTEMPTED");

        // ================================================================
        // Diagnose the last failure (the stored senior_developer / debug-rootcause prompt)
        // ================================================================
        var dispatchDiagnosis = new DispatchWorkflow
        {
            Id = "DispatchTddDiagnosis",
            Name = "Diagnose The Failure",
            WorkflowDefinitionId = new(DebugDiagnosisWorkflow.DebugDiagnosisDefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = diagnosisSessionId.Get(ctx) ?? "",
                ["storyId"] = storyId.Get(ctx) ?? "",
                ["mode"] = "TddFailure",
                ["errorContext"] = lastTddError.Get(ctx) ?? "",
                ["testContext"] = planJson.Get(ctx) ?? "",
                // The last diagnosis did not lead to a passing commit: the new one replaces it.
                ["previousContext"] = diagnosis.Get(ctx) ?? "",
                ["supersedesDocumentId"] = diagnosisDocumentId.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["repository"] = repositoryUrl.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(diagnosisResult)
        };
        dispatchDiagnosis.SetDisplayText("Diagnose The Failure");

        // Only an accepted diagnosis is passed on; without one the agent works from the failure.
        var readDiagnosis = new SetVariable
        {
            Id = "ReadDiagnosis", Name = "Read Diagnosis",
            Variable = diagnosis,
            Value = new Input<object?>(ctx =>
            {
                var (hypotheses, documentId) = ReadAcceptedDiagnosis(diagnosisResult.Get(ctx));
                if (documentId.Length > 0) diagnosisDocumentId.Set(ctx, documentId);
                return (object)hypotheses;
            })
        };
        readDiagnosis.SetDisplayText("Read Diagnosis");

        // ================================================================
        // Stopped: another run cannot help.
        // ================================================================
        var setReasonStopped = new SetVariable
        {
            Id = "SetReasonStopped", Name = "Set Reason Stopped",
            Variable = finishReason,
            Value = new Input<object?>(ctx => (object)(lastReason.Get(ctx) ?? TddDebugEvents.ReasonNoResult))
        };
        setReasonStopped.SetDisplayText("Set Reason Stopped");

        var emitRetryStopped = new EmitTddDebugEventActivity
        {
            Id = "EmitRetryStopped", Name = "Emit TDD_DEBUG.RETRY.STOPPED",
            EventType = new Input<string>(_ => TddDebugEvents.RetryStopped),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
            FinishReason = new Input<string?>(ctx => finishReason.Get(ctx)),
            FailureReason = new Input<string?>(ctx => lastReason.Get(ctx)),
        };
        emitRetryStopped.SetDisplayText("Emit TDD_DEBUG.RETRY.STOPPED");

        // ================================================================
        // Retry exhaustion terminal — LOUD, never a silent success.
        // ================================================================
        var setReasonNotConverged = new SetVariable
        {
            Id = "SetReasonNotConverged", Name = "Set Reason Not Converged",
            Variable = finishReason,
            Value = new Input<object?>(_ => (object)TddDebugEvents.ReasonNotConverged)
        };
        setReasonNotConverged.SetDisplayText("Set Reason Not Converged");

        var emitRetryExhausted = new EmitTddDebugEventActivity
        {
            Id = "EmitRetryExhausted", Name = "Emit TDD_DEBUG.RETRY.EXHAUSTED",
            EventType = new Input<string>(_ => TddDebugEvents.RetryExhausted),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repositoryUrl.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Attempt = new Input<int>(ctx => tddDebugAttempt.Get(ctx)),
            MaxRetries = new Input<int>(ctx => maxRetries.Get(ctx)),
            FinishReason = new Input<string?>(_ => TddDebugEvents.ReasonNotConverged),
            FailureReason = new Input<string?>(ctx => lastReason.Get(ctx)),
        };
        emitRetryExhausted.SetDisplayText("Emit TDD_DEBUG.RETRY.EXHAUSTED");

        // ================================================================
        // Finish: Success outputs (exposes the attempts counter — sibling parity)
        // ================================================================
        var finishSuccessOutputs = new Sequence
        {
            Id = "TddRetryFinishSuccess",
            Name = "Finish Success",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetTddRetrySuccess", Name = "Set Success", OutputName = new("success"), OutputValue = new(_ => (object)true) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetTddRetryErrorEmpty", Name = "Set Error Empty", OutputName = new("errorMessage"), OutputValue = new(_ => (object)"") }, "Set Error Empty"),
                WithLabel(new SetOutput { Id = "SetTddRetryReasonEmpty", Name = "Set Reason Empty", OutputName = new("finishReason"), OutputValue = new(_ => (object)"") }, "Set Reason Empty"),
                WithLabel(new SetOutput { Id = "SetTddRetryAttemptsPass", Name = "Set Attempts", OutputName = new("tddDebugAttempt"), OutputValue = new(ctx => (object)tddDebugAttempt.Get(ctx)) }, "Set Attempts"),
                WithLabel(new SetOutput { Id = "SetTddRetryCommit", Name = "Set Commit", OutputName = new("commitSha"), OutputValue = new(ctx => (object)(tddResult.Get(ctx)?.TryGetValue("commitSha", out var c) == true ? c?.ToString() ?? "" : "")) }, "Set Commit")
            }
        };
        finishSuccessOutputs.SetDisplayText("Finish Success");

        // ================================================================
        // Finish: Failure outputs — surfaces the last reason in fixed words + finishReason +
        // attempts. No generic "limit reached" string; no false success.
        // ================================================================
        var finishFailureOutputs = new Sequence
        {
            Id = "TddRetryFinishFailure",
            Name = "Finish Failure",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetTddRetryFailed", Name = "Set Failed", OutputName = new("success"), OutputValue = new(_ => (object)false) }, "Set Failed"),
                WithLabel(new SetOutput { Id = "SetTddRetryErrorMsg", Name = "Set Error Message", OutputName = new("errorMessage"), OutputValue = new(ctx => (object)BuildFailureMessage(finishReason.Get(ctx), tddDebugAttempt.Get(ctx), maxRetries.Get(ctx), lastReason.Get(ctx))) }, "Set Error Message"),
                WithLabel(new SetOutput { Id = "SetTddRetryReason", Name = "Set Finish Reason", OutputName = new("finishReason"), OutputValue = new(ctx => (object)finishReason.Get(ctx)) }, "Set Finish Reason"),
                WithLabel(new SetOutput { Id = "SetTddRetryAttemptsFail", Name = "Set Attempts", OutputName = new("tddDebugAttempt"), OutputValue = new(ctx => (object)tddDebugAttempt.Get(ctx)) }, "Set Attempts")
            }
        };
        finishFailureOutputs.SetDisplayText("Finish Failure");

        var finish = new Finish { Id = "TddRetryFinish", Name = "Complete: TDD Retry Done" };
        finish.SetDisplayText("Complete: TDD Retry Done");

        // ================================================================
        // Flowchart
        // ================================================================
        builder.Root = new Flowchart
        {
            Id = "TddWithDebugRetryFlowchart",
            Name = "TDD with Debug Retry Flowchart",
            Start = initInputs,
            Activities =
            {
                initInputs, failureKnown,
                emitCycleStarted, tddCycle, tddSuccess,
                emitCyclePassed, emitCompletedSuccess,
                captureTddError, emitCycleFailed, canRetry, tddDebugGuard,
                setReasonNotConverged, emitRetryExhausted,
                incrementTddDebug, emitDebugAttempted, dispatchDiagnosis, readDiagnosis,
                setReasonStopped, emitRetryStopped,
                finishSuccessOutputs, finishFailureOutputs, finish
            },
            Connections =
            {
                // Init -> failure known? -> (budget and diagnosis, or straight) STARTED -> TDD Cycle
                Connect(initInputs, failureKnown),
                ConnectOutcome(failureKnown, "True", tddDebugGuard),
                ConnectOutcome(failureKnown, "False", emitCycleStarted),
                Connect(emitCycleStarted, tddCycle),

                // TDD Cycle -> Success gate
                Connect(tddCycle, tddSuccess),

                // TDD passed -> PASSED -> COMPLETED.SUCCESS -> success terminal
                ConnectOutcome(tddSuccess, "True", emitCyclePassed),
                Connect(emitCyclePassed, emitCompletedSuccess),
                Connect(emitCompletedSuccess, finishSuccessOutputs),
                Connect(finishSuccessOutputs, finish),

                // TDD failed -> capture cause -> FAILED -> can another run help? -> loop entry
                ConnectOutcome(tddSuccess, "False", captureTddError),
                Connect(captureTddError, emitCycleFailed),
                Connect(emitCycleFailed, canRetry),
                ConnectOutcome(canRetry, "True", failureKnown),
                ConnectOutcome(canRetry, "False", setReasonStopped),
                Connect(setReasonStopped, emitRetryStopped),
                Connect(emitRetryStopped, finishFailureOutputs),

                // Guard False (exhausted) -> reason -> EXHAUSTED -> failure terminal (LOUD)
                ConnectOutcome(tddDebugGuard, "False", setReasonNotConverged),
                Connect(setReasonNotConverged, emitRetryExhausted),
                Connect(emitRetryExhausted, finishFailureOutputs),

                // Guard True (budget left) -> increment -> ATTEMPTED -> diagnose -> next cycle
                ConnectOutcome(tddDebugGuard, "True", incrementTddDebug),
                Connect(incrementTddDebug, emitDebugAttempted),
                Connect(emitDebugAttempted, dispatchDiagnosis),
                Connect(dispatchDiagnosis, readDiagnosis),
                Connect(readDiagnosis, emitCycleStarted),

                // Failure terminal -> finish
                Connect(finishFailureOutputs, finish)
            }
        };
    }

    // ================================================================
    // Helper methods
    // ================================================================

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));

    /// <summary>
    /// The reason code and the full evidence of a failed <c>tdd-cycle</c> result. Neither is ever
    /// empty, so a failure is never silent. Pure.
    /// </summary>
    public static (string Reason, string Failure) ReadFailure(IDictionary<string, object>? result)
    {
        result ??= new Dictionary<string, object>();
        var reason = LifecycleBindingHelper.ReadString(result, "finishReason");
        if (string.IsNullOrWhiteSpace(reason)) reason = TddTaskRun.Reason.NoResult;
        var failure = LifecycleBindingHelper.ReadString(result, "failure");
        return (reason, string.IsNullOrWhiteSpace(failure) ? TddTaskRun.Describe(reason) : failure);
    }

    /// <summary>
    /// The failure message: how far the loop got and the last reason in fixed words. Never text an
    /// agent, a provider or CI wrote. Pure.
    /// </summary>
    public static string BuildFailureMessage(string finishReason, int attempts, int maxRetries, string? lastReason)
    {
        var detail = TddTaskRun.Describe(lastReason);
        return finishReason == TddDebugEvents.ReasonNotConverged
            ? $"TDD did not converge after {attempts}/{maxRetries} debug attempt(s): {detail}"
            : $"TDD stopped after {attempts}/{maxRetries} debug attempt(s) ({finishReason}): {detail}";
    }

    /// <summary>
    /// The hypotheses and document id of an accepted <c>debug-diagnosis</c> result; both empty
    /// when it was not accepted or has no usable hypothesis. Pure.
    /// </summary>
    public static (string Hypotheses, string DocumentId) ReadAcceptedDiagnosis(IDictionary<string, object>? result)
    {
        if (result is null
            || !string.Equals(LifecycleBindingHelper.ReadString(result, "accepted"), "True", StringComparison.OrdinalIgnoreCase))
            return ("", "");
        var hypotheses = LifecycleBindingHelper.ReadString(result, "hypothesesJson") ?? "";
        return DiagnosisBindingHelper.HasUsableHypotheses(hypotheses)
            ? (hypotheses, LifecycleBindingHelper.ReadString(result, "diagnosisDocumentId") ?? "")
            : ("", "");
    }
}
