using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;

namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// Story 40-2 — runs a coding agent and WAITS DURABLY for it. Replaces the ~35-minute inline
/// <c>await</c> inside <see cref="ExecuteAgentActivity"/> (dispatch → monitor → collect) with
/// dispatch → suspend on a persisted bookmark → collect on resume.
///
/// <para><b>GitHub Actions mode (the suspend path).</b> <c>ExecuteAsync</c> dispatches the run
/// through <see cref="IAgentDispatchService"/>. A failed dispatch takes <c>Failed</c> with no
/// bookmark (there is no run to wait for). A successful dispatch creates:</para>
/// <list type="number">
///   <item>the result bookmark, named by <see cref="LifecycleBookmarks.ForAgentRun"/>
///     (tenant-folded, recomputable from durable inputs by the 40-3 resume side) →
///     <see cref="OnResumeAsync"/> collects via <see cref="IAgentResultCollectorService"/>
///     and takes <c>Received</c> (agent success AND agent-reported failure both route here);</item>
///   <item>a durable <c>DelayFor</c> deadline (<see cref="EffectiveWaitTimeoutMinutes"/>) →
///     fail-closed sentinel result and the <c>Timeout</c> edge;</item>
///   <item>a short durable reconcile timer (<see cref="ReconcileDelaySeconds"/>) that re-reads
///     <see cref="PendingAgentRunCompletionBuffer"/> once the suspended state is committed.</item>
/// </list>
/// <para>The workflow instance is Suspended for the wait — no thread, no in-memory task. Whichever
/// bookmark resumes first and completes the activity burns the rest.</para>
///
/// <para><b>Early completion cannot be lost (in-process).</b> A signal that arrives before the
/// bookmark is committed finds nothing to resume; the resume side records it in
/// <see cref="PendingAgentRunCompletionBuffer"/>. The activity consumes the buffer before creating
/// its bookmarks, right after, and from the reconcile timer that fires only after the commit — the
/// window between the second check and the commit is covered by that third read (and by the
/// engine's <c>ReconcileBufferedAgentRunHandler</c> on bookmark persist). Cross-process durability
/// is 40-3's <c>agent_run_waits</c> row, written API-side from the bookmark name + instance id this
/// activity sends on the dispatch; <c>Timeout</c> is the last resort.</para>
///
/// <para>Outputs and the <c>LastAgentExecutionResult</c> variable match
/// <see cref="ExecuteAgentActivity"/> exactly.</para>
/// </summary>
[Activity(
    "Tamma.AgentDispatch",
    "Wait For Agent Run",
    "Dispatch an AI agent run, then suspend on a durable bookmark until it completes or times out",
    Kind = ActivityKind.Task)]
[FlowNode(OutcomeReceived, OutcomeTimeout, OutcomeFailed)]
public class WaitForAgentRunActivity : Activity, ITammaActivity
{
    /// <summary>The callback each kind of re-run hold resumes. The engine's re-run endpoint reads
    /// the held bookmark's callback to say which hold a person's re-run answered (one bookmark
    /// name serves all three).</summary>
    public const string ProviderHoldCallback = nameof(OnRerunAsync);

    /// <inheritdoc cref="ProviderHoldCallback"/>
    public const string MissingToolCallback = nameof(OnMissingToolAnswerAsync);

    /// <inheritdoc cref="ProviderHoldCallback"/>
    public const string QuestionCallback = nameof(OnAgentQuestionAnswerAsync);

    /// <summary>
    /// The person who asked, as the task's events and the engine's log record them: a user id.
    /// An email (an older API sent one) is never recorded: it gives "unknown".
    /// </summary>
    public static string? Actor(string? requestedBy) =>
        requestedBy is not null && requestedBy.Contains('@') ? "unknown" : requestedBy;

    public const string OutcomeReceived = "Received";
    public const string OutcomeTimeout = "Timeout";
    public const string OutcomeFailed = "Failed";

    /// <summary>
    /// Delay before the post-commit reconcile read of <see cref="PendingAgentRunCompletionBuffer"/>.
    /// Long enough that the suspended state is committed; short against any real agent run.
    /// </summary>
    public const int ReconcileDelaySeconds = 30;

    /// <summary>Minutes added to the agent's own timeout for discovery + collection.</summary>
    public const int TimeoutSafetyMinutes = 5;

    private const string DispatchedAtProperty = "Tamma:AgentRunDispatchedAt";
    private const string ProviderProperty = "Tamma:AgentRunProvider";
    private const string LimitWaitsProperty = "Tamma:AgentRunLimitWaits";
    private const string LimitWaitedSecondsProperty = "Tamma:AgentRunLimitWaitedSeconds";
    private const string LimitTriedProperty = "Tamma:AgentRunLimitTried";
    private const string LimitRunIdProperty = "Tamma:AgentRunLimitRunId";
    private const string HoldReasonProperty = "Tamma:AgentRunHoldReason";
    private const string MissingProgramProperty = "Tamma:AgentRunMissingProgram";
    private const string MissingWhyProperty = "Tamma:AgentRunMissingWhy";
    private const string MissingAnswerProperty = "Tamma:AgentRunMissingToolAnswer";
    private const string QuestionProperty = "Tamma:AgentRunQuestion";
    private const string AnswersProperty = "Tamma:AgentRunAnswers";

    private readonly ILogger<WaitForAgentRunActivity>? _logger;

    public string? EventType => "AGENT.EXECUTION";

    public Dictionary<string, object?> BuildStartData(ActivityExecutionContext context) => new()
    {
        ["repository"] = Repository.Get(context),
        ["branchName"] = BranchName.Get(context),
        ["issueNumber"] = IssueNumber.Get(context),
        ["sessionId"] = SessionId.Get(context),
        ["task"] = Task.Get(context),
        ["agentProvider"] = AgentProvider.Get(context),
        ["role"] = Role.GetOrDefault(context),
        ["action"] = Action.GetOrDefault(context),
        ["timeoutMinutes"] = TimeoutMinutes.Get(context),
        ["mode"] = ExecutionModeNames.GitHubActions,
    };

    public Dictionary<string, object?> BuildEndData(ActivityExecutionContext context)
    {
        var data = new Dictionary<string, object?>
        {
            ["repository"] = Repository.Get(context),
            ["branchName"] = BranchName.Get(context),
            ["sessionId"] = SessionId.Get(context),
        };
        if (context.GetVariable<object?>("LastAgentExecutionResult") is AgentExecutionResult r)
        {
            data["success"] = r.Success;
            data["prNumber"] = r.PrNumber;
            data["filesChanged"] = r.FilesChanged.Length;
            data["commitsCount"] = r.CommitsCount;
            data["tokensUsed"] = r.TokensUsed;
            data["durationSeconds"] = r.DurationSeconds;
            data["agentProvider"] = r.AgentProvider;
            data["checksPassed"] = r.ChecksPassed;
            data["mode"] = r.ExecutionMode;
        }
        return data;
    }

    // ─── Inputs (ExecuteAgentActivity's, plus TenantId) ──────────────────
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Branch for the agent to work on")]
    public Input<string> BranchName { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = default!;

    [Input(Description = "Issue title")]
    public Input<string> IssueTitle { get; set; } = new(string.Empty);

    [Input(Description = "Task type: implement, fix, debug, review, test")]
    public Input<string> Task { get; set; } = new("implement");

    [Input(Description = "Serialized development plan")]
    public Input<string> PlanJson { get; set; } = new("{}");

    [Input(Description = "Tamma session ID")]
    public Input<string> SessionId { get; set; } = default!;

    [Input(Description = "Agent provider")]
    public Input<string> AgentProvider { get; set; } = new("claude-code");

    [Input(Description = "Agent config JSON")]
    public Input<string?> AgentConfigJson { get; set; } = default!;

    [Input(Description = "Agent role wire (e.g. developer). Empty with Action empty = today's runner instructions")]
    public Input<string?> Role { get; set; } = new((string?)null);

    [Input(Description = "Agent action wire (e.g. implement-feature); validated with Role by the API")]
    public Input<string?> Action { get; set; } = new((string?)null);

    [Input(Description = "Agent timeout in minutes (the wait deadline adds a safety margin)")]
    public Input<int> TimeoutMinutes { get; set; } = new(30);


    [Input(Description = "Ref whose runner workflow runs (default: the branch). A review or scan passes the PR's base branch, so the branch under review is only data")]
    public Input<string?> WorkflowRef { get; set; } = new((string?)null);

    [Input(Description = "Owning tenant id (folded into the bookmark name; empty in single-user mode)")]
    public Input<string?> TenantId { get; set; } = default!;

    [Input(Description = "Position of this task in the cycle's task list (Story 40-6; recorded on AGENT_RUN.* events)")]
    public Input<int?> TaskIndex { get; set; } = default!;

    [Input(Description = "The task's PlanTask.id (Story 40-6; 40-4 checks it before trusting a resume index)")]
    public Input<string?> TaskId { get; set; } = default!;

    // ─── Outputs (ExecuteAgentActivity's, plus BookmarkName) ─────────────
    [Output(Description = "Whether the agent completed successfully")]
    public Output<bool> Success { get; set; } = default!;

    [Output(Description = "Execution mode recorded on the result")]
    public Output<string> ExecutionMode { get; set; } = default!;

    [Output(Description = "PR number if created")]
    public Output<int?> PrNumber { get; set; } = default!;

    [Output(Description = "PR HTML URL")]
    public Output<string?> PrUrl { get; set; } = default!;

    [Output(Description = "HEAD commit SHA")]
    public Output<string> CommitSha { get; set; } = default!;

    [Output(Description = "True when the commit SHA is the one the run's own result names; false when it is the live branch head read in its place")]
    public Output<bool> CommitShaFromResult { get; set; } = default!;

    [Output(Description = "JSON-serialized array of changed file paths")]
    public Output<string> FilesChangedJson { get; set; } = default!;

    [Output(Description = "Number of commits made by the agent")]
    public Output<int> CommitsCount { get; set; } = default!;

    [Output(Description = "Whether CI checks passed")]
    public Output<bool?> ChecksPassed { get; set; } = default!;

    [Output(Description = "Total tokens consumed")]
    public Output<int> TokensUsed { get; set; } = default!;

    [Output(Description = "Execution duration in seconds")]
    public Output<int> DurationSeconds { get; set; } = default!;

    [Output(Description = "The full error of a failed run, as the agent, a provider or the platform wrote it. Only for the next agent run or a diagnosis; anything a person or an event sees uses FailureText")]
    public Output<string?> ErrorMessage { get; set; } = default!;

    [Output(Description = "Why the run failed, in fixed words with the reason code; null when it succeeded")]
    public Output<string?> FailureText { get; set; } = default!;

    [Output(Description = "Machine-readable failure code, when there is one (e.g. RUNNER_OUTDATED from a refused dispatch)")]
    public Output<string?> ErrorCode { get; set; } = default!;

    [Output(Description = "Agent log summary")]
    public Output<string?> AgentLogSummary { get; set; } = default!;

    [Output(Description = "task=review only: approve | request_changes (null = the run gave no verdict)")]
    public Output<string?> ReviewDecision { get; set; } = default!;

    [Output(Description = "task=review only: the reviewer's summary")]
    public Output<string?> ReviewSummary { get; set; } = default!;

    [Output(Description = "task=review only: JSON array of reviewer comments {file,line,comment,severity}")]
    public Output<string?> ReviewCommentsJson { get; set; } = default!;

    [Output(Description = "task=security-scan only: the scan report as JSON (null = the run produced none)")]
    public Output<string?> SecurityScanJson { get; set; } = default!;

    [Output(Description = "The structured report the plan asked the agent to write (.tamma/report.json), as JSON; null when the run produced none")]
    public Output<string?> ReportJson { get; set; } = default!;

    [Output(Description = "Why the agent stopped, for a failed run: quota_exhausted, rate_limited, model_unavailable (work so far pushed as partial), missing_tool, waiting_on_person (the agent asked a person; work so far pushed as partial) or agent_failed; null otherwise")]
    public Output<string?> FailureKind { get; set; } = default!;

    [Output(Description = "Final acceptance's verify run: JSON array [{id, outcome, places, capHit, runs}], whether the runner showed each exact string at runtime (runner 1.16.0+); null when not reported")]
    public Output<string?> ExactCheckJson { get; set; } = default!;

    [Input(Description = "The model to report when this run's model is not known (e.g. the model of an earlier run on the branch)")]
    public Input<string?> AgentModelFallback { get; set; } = new((string?)null);

    [Output(Description = "The model that did the work (result.json agent_model, runner 1.12.0+); AgentModelFallback when unknown")]
    public Output<string?> AgentModel { get; set; } = default!;

    [Output(Description = "The agent-run bookmark name (LifecycleBookmarks.ForAgentRun)")]
    public Output<string?> BookmarkName { get; set; } = default!;

    [JsonConstructor]
    public WaitForAgentRunActivity() { }

    public WaitForAgentRunActivity(ILogger<WaitForAgentRunActivity> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// The durable wait deadline: the agent's timeout plus <see cref="TimeoutSafetyMinutes"/>,
    /// never below <see cref="AgentMonitorOptions.Default"/>'s budget — the same value
    /// <see cref="GitHubActionsExecutor"/> gives its monitor, so wall-clock behaviour is unchanged.
    /// </summary>
    public static int EffectiveWaitTimeoutMinutes(int agentTimeoutMinutes)
        => Math.Max(AgentMonitorOptions.Default.TimeoutMinutes, agentTimeoutMinutes + TimeoutSafetyMinutes);

    /// <summary>
    /// The bookmark name this activity suspends on for the given inputs. Its branch segment
    /// is the ref the run is dispatched on (<see cref="WorkflowRef"/>, else the branch): that
    /// is the branch the platform reports for the finished run, and the resume side
    /// recomputes the name from it.
    /// </summary>
    public string ComputeBookmarkName(ActivityExecutionContext context)
        => LifecycleBookmarks.ForAgentRun(
            TenantId.GetOrDefault(context), Repository.Get(context), RunRef(context), SessionId.Get(context));

    private string RunRef(ActivityExecutionContext context)
    {
        var workflowRef = WorkflowRef.GetOrDefault(context);
        return string.IsNullOrWhiteSpace(workflowRef) ? BranchName.Get(context) : workflowRef!;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var startedAt = DateTime.UtcNow;
        TammaEventEmitter.EmitStart(context, this, this, _logger);

        var request = BuildRequest(context);
        BookmarkName.Set(context, ComputeBookmarkName(context));
        context.SetVariable("AgentExecutionMode", ExecutionModeNames.GitHubActions);
        context.SetProperty(DispatchedAtProperty, startedAt.ToString("O", CultureInfo.InvariantCulture));

        var capabilities = context.GetService<Tamma.Activities.BrainCell.ICellCapabilityPolicy>();
        if (capabilities is { AllowsGitHubActionsDispatch: false })
        {
            var unsupportedMsg = $"{Tamma.Activities.BrainCell.CellCapabilityPolicy.UnsupportedInPoolCode}: "
                + $"workflow_dispatch is not supported in pool '{capabilities.Pool}'.";
            await FailAsync(context, request, startedAt, ExecutionModeNames.UnsupportedInPool, AgentRunFailure.UnsupportedInPool, unsupportedMsg);
            return;
        }

        await DispatchAndSuspendAsync(context, request, startedAt);
    }

    /// <summary>
    /// Dispatch the run, then suspend on the result bookmark, the deadline and the reconcile
    /// timer. Used for the first run and for a re-dispatch after a provider limit.
    /// </summary>
    /// <returns>False when the dispatch failed and the activity took <c>Failed</c>.</returns>
    private async ValueTask<bool> DispatchAndSuspendAsync(ActivityExecutionContext context, AgentExecutionRequest request, DateTime startedAt)
    {
        const string mode = ExecutionModeNames.GitHubActions;
        var bookmarkName = ComputeBookmarkName(context);
        var waitMinutes = EffectiveWaitTimeoutMinutes(request.TimeoutMinutes);

        // ── GitHub Actions: dispatch, then suspend ────────────────────────
        var dispatch = context.GetService<IAgentDispatchService>();
        var collector = context.GetService<IAgentResultCollectorService>();
        if (dispatch is null || collector is null)
        {
            var missing = dispatch is null ? nameof(IAgentDispatchService) : nameof(IAgentResultCollectorService);
            await FailAsync(context, request, startedAt, mode, AgentRunFailure.NotConfigured,
                $"{missing} not registered — WaitForAgentRunActivity requires DI.");
            return false;
        }

        AgentDispatchResult dispatchResult;
        try
        {
            // Story 40-3 — the API persists the durable agent_run_waits row from these.
            var suspending = request with
            {
                BookmarkName = bookmarkName,
                WorkflowInstanceId = context.WorkflowExecutionContext.Id,
                BookmarkTenantId = TenantId.GetOrDefault(context),
            };
            dispatchResult = await dispatch.DispatchAsync(suspending, context.CancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogError("Agent dispatch threw for {Repository}/{Branch} ({ErrorType})",
                request.Repository, request.BranchName, ex.GetType().Name);
            await FailAsync(context, request, startedAt, mode, AgentRunFailure.NotDispatched, $"Dispatch error: {ex.Message}");
            return false;
        }

        if (!dispatchResult.Success)
        {
            await FailAsync(context, request, startedAt, mode, AgentRunFailure.NotDispatched, dispatchResult.ErrorMessage ?? "Dispatch failed",
                dispatchResult.ErrorCode);
            return false;
        }

        var buffer = context.GetService<PendingAgentRunCompletionBuffer>();

        // Bind the buffer to THIS dispatch: a completion buffered for an earlier dispatch of the
        // same task (same session id ⇒ same bookmark name) is dropped, never consumed below.
        buffer?.Arm(bookmarkName, new DateTimeOffset(startedAt, TimeSpan.Zero));

        // Reconcile 1 — a signal that raced ahead of this activity. A late copy of a stopped
        // run is ignored, and the wait below is still armed.
        if (buffer is not null && buffer.TryConsume(bookmarkName, out var early))
        {
            _logger?.LogInformation("Agent-run completion for {Bookmark} arrived before the wait registered — completing", bookmarkName);
            if (await CompleteFromSignalAsync(context, early)) return true;
        }

        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = bookmarkName,
            Callback = OnResumeAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        context.DelayFor(TimeSpan.FromMinutes(waitMinutes), OnTimeoutAsync);
        if (buffer is not null)
            context.DelayFor(TimeSpan.FromSeconds(ReconcileDelaySeconds), OnReconcileAsync);

        // Reconcile 2 — a signal that arrived while the bookmarks were being created. The
        // bookmarks are already armed, so an ignored late copy just goes on waiting.
        if (buffer is not null && buffer.TryConsume(bookmarkName, out var late))
        {
            _logger?.LogInformation("Agent-run completion for {Bookmark} arrived while the wait was registering — completing", bookmarkName);
            if (await CompleteFromSignalAsync(context, late)) return true;
        }

        EmitWait(context, AgentRunWaitEventTypes.WaitSuspended, new()
        {
            ["bookmarkName"] = bookmarkName,
            ["deadlineMinutes"] = waitMinutes,
            ["agentProvider"] = request.AgentProvider,
        });
        _logger?.LogInformation(
            "Agent run dispatched for {Repository}/{Branch} (session={SessionId}); suspended on {Bookmark}, deadline +{Minutes}min",
            request.Repository, request.BranchName, request.SessionId, bookmarkName, waitMinutes);
        return true;
    }

    /// <summary>Result-bookmark resume: the 40-3 signal delivered the run-completion payload.</summary>
    private async ValueTask OnResumeAsync(ActivityExecutionContext context)
        => await CompleteFromSignalAsync(context, context.WorkflowInput, viaResultBookmark: true);

    /// <summary>
    /// Reconcile 3 — fires after the suspended state is committed. A buffered signal completes
    /// the wait; otherwise the wait stays suspended on its result and deadline bookmarks.
    /// </summary>
    private async ValueTask OnReconcileAsync(ActivityExecutionContext context)
    {
        var buffer = context.GetService<PendingAgentRunCompletionBuffer>();
        var bookmarkName = ComputeBookmarkName(context);
        if (buffer is not null && buffer.TryConsume(bookmarkName, out var input))
        {
            _logger?.LogInformation("Agent-run completion for {Bookmark} found on the post-commit reconcile — completing", bookmarkName);
            await CompleteFromSignalAsync(context, input);
            return;
        }
        _logger?.LogDebug("No buffered completion for {Bookmark}; still waiting", bookmarkName);
    }

    /// <summary>Durable deadline: no completion arrived. Fail closed and take <c>Timeout</c>.</summary>
    private async ValueTask OnTimeoutAsync(ActivityExecutionContext context)
    {
        var request = BuildRequest(context);
        var minutes = EffectiveWaitTimeoutMinutes(request.TimeoutMinutes);
        _logger?.LogWarning(
            "Agent run for {Repository}/{Branch} (session={SessionId}) timed out after {Minutes}min — taking Timeout",
            request.Repository, request.BranchName, request.SessionId, minutes);

        var sentinel = AgentExecutionResult.Failed(
            $"Agent run timed out after {minutes} minutes with no completion signal",
            request.AgentProvider, ExecutionModeNames.GitHubActions);
        SetResult(context, sentinel, AgentRunFailure.TimedOut);
        EmitFailed(context, AgentRunFailure.TimedOut, Elapsed(context));
        EmitWait(context, AgentRunWaitEventTypes.TimedOut, new() { ["deadlineMinutes"] = minutes },
            AgentRunFailure.Describe(AgentRunFailure.TimedOut));
        await context.CompleteActivityWithOutcomesAsync(OutcomeTimeout);
    }

    /// <summary>
    /// Read the completion payload (fail-closed), collect, set outputs, take <c>Received</c>.
    /// Reads only — the input dictionary is never mutated.
    /// </summary>
    /// <returns>False when the signal was a late copy of a stopped run and was ignored.</returns>
    private async ValueTask<bool> CompleteFromSignalAsync(
        ActivityExecutionContext context, IDictionary<string, object>? input, bool viaResultBookmark = false)
    {
        var request = BuildRequest(context);
        AgentExecutionResult result;
        // Set when Tamma itself could not get the result; else the result says why it failed.
        string? reason = null;

        var readable = AgentRunCompletionSignal.TryRead(input, out var monitorResult);
        if (readable && monitorResult.WorkflowRunId != 0
            && context.GetProperty<object?>(LimitRunIdProperty)?.ToString()
               == monitorResult.WorkflowRunId.ToString(CultureInfo.InvariantCulture))
        {
            // A late copy of the run that stopped at the limit; the re-dispatched run is still going.
            _logger?.LogInformation("Ignoring a repeated completion of run {RunId} for session {SessionId}",
                monitorResult.WorkflowRunId, request.SessionId);
            // The late copy burned the result bookmark the next run's completion needs: arm it again.
            if (viaResultBookmark)
                context.CreateBookmark(new CreateBookmarkArgs
                {
                    BookmarkName = ComputeBookmarkName(context),
                    Callback = OnResumeAsync,
                    AutoBurn = true,
                    IncludeActivityInstanceId = false,
                });
            return false;
        }
        if (!readable)
        {
            _logger?.LogWarning("Unreadable agent-run completion payload for session {SessionId} — failing closed", request.SessionId);
            reason = AgentRunFailure.SignalUnreadable;
            result = AgentExecutionResult.Failed(
                "Agent-run completion signal was missing or unreadable",
                request.AgentProvider, ExecutionModeNames.GitHubActions);
        }
        else
        {
            var collector = context.GetService<IAgentResultCollectorService>();
            if (collector is null)
            {
                reason = AgentRunFailure.NotConfigured;
                result = AgentExecutionResult.Failed(
                    "IAgentResultCollectorService not registered — WaitForAgentRunActivity requires DI.",
                    request.AgentProvider, ExecutionModeNames.GitHubActions);
            }
            else
            {
                try
                {
                    result = await collector.CollectAsync(request, monitorResult, context.CancellationToken);
                }
                catch (Exception ex)
                {
                    _logger?.LogError("Collect failed for {Repository}/{Branch} ({ErrorType})",
                        request.Repository, request.BranchName, ex.GetType().Name);
                    reason = AgentRunFailure.CollectFailed;
                    result = AgentExecutionResult.Failed(
                        $"Collect failed: {ex.Message}", request.AgentProvider, ExecutionModeNames.GitHubActions);
                }
            }
        }

        EmitReceived(context, result, AgentRunCompletionSignal.ReadWakePath(input),
            readable ? monitorResult.WorkflowRunId : null, readable ? monitorResult.Conclusion : null);
        if (!result.Success
            && await TryContinueAfterProviderLimitAsync(context, request, result, readable ? monitorResult.WorkflowRunId : null))
            return true;
        if (!result.Success && result.FailureKind == AgentFailureKinds.MissingTool
            && TryAskAboutMissingTool(context, request, result, readable ? monitorResult.WorkflowRunId : null))
            return true;
        if (!result.Success && result.FailureKind == AgentFailureKinds.WaitingOnPerson
            && await TryParkOnAgentQuestionAsync(context, request, result, readable ? monitorResult.WorkflowRunId : null))
            return true;

        SetResult(context, result, reason);
        EmitEnd(context, result, Elapsed(context), reason);
        await context.CompleteActivityWithOutcomesAsync(OutcomeReceived);
        return true;
    }

    /// <summary>
    /// A run that stopped at a provider limit does not end the task while another way exists
    /// (<see cref="ProviderLimitRetry"/>): switch provider and re-dispatch now, or wait and
    /// re-dispatch on the same provider. Each step is an event. Returns false when a person
    /// decides (the usual <c>Received</c> failure path) or the failure is not a provider limit.
    /// </summary>
    private async ValueTask<bool> TryContinueAfterProviderLimitAsync(
        ActivityExecutionContext context, AgentExecutionRequest request, AgentExecutionResult result, long? runId)
    {
        var waits = ReadInt(context, LimitWaitsProperty);
        var waited = TimeSpan.FromSeconds(ReadInt(context, LimitWaitedSecondsProperty));
        // Providers already stopped by a limit since the last wait, so two limited providers
        // never hand the task back and forth: once all are tried, the task waits.
        var tried = (context.GetProperty<object?>(LimitTriedProperty)?.ToString() ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries).Append(request.AgentProvider).Distinct().ToArray();
        var now = DateTimeOffset.UtcNow;
        var step = ProviderLimitRetry.Decide(
            result.FailureKind, request.AgentProvider, RunnerAgentProviders.Untried(tried),
            (int)waits, waited, ProviderLimitRetry.ResetAt(result.ErrorMessage, now), now);
        if (step is null) return false;

        var data = new Dictionary<string, object?>
        {
            ["failureKind"] = result.FailureKind,
            ["step"] = step.Kind,
            ["agentProvider"] = request.AgentProvider,
            ["nextProvider"] = step.Kind == ProviderLimitRetry.Person ? null : step.Provider,
            ["waits"] = waits,
            ["waitedSeconds"] = (long)waited.TotalSeconds,
            ["reason"] = step.Reason,
        };

        if (step.Kind == ProviderLimitRetry.Person && result.FailureKind == AgentFailureKinds.ModelUnavailable)
        {
            HoldForRerun(context, request, runId, data, step.Reason);
            return true;
        }

        if (step.Kind == ProviderLimitRetry.Person)
        {
            _logger?.LogWarning("Provider limit for session {SessionId}: {Reason}", request.SessionId, step.Reason);
            EmitWait(context, ProviderLimitEventTypes.Escalated, data, step.Reason);
            return false;
        }

        // Every bookmark of the stopped run (result, deadline, reconcile timer) belongs to it; the
        // next run arms its own, so a late copy of the old completion has nothing to resume.
        DropRunBookmarks(context);
        context.SetProperty(ProviderProperty, step.Provider);
        if (runId is { } id) context.SetProperty(LimitRunIdProperty, id.ToString(CultureInfo.InvariantCulture));

        if (step.Kind == ProviderLimitRetry.Switch)
        {
            context.SetProperty(LimitTriedProperty, string.Join(',', tried));
            _logger?.LogInformation("Provider limit for session {SessionId}: {Reason}", request.SessionId, step.Reason);
            EmitWait(context, ProviderLimitEventTypes.Redispatched, data);
            await RedispatchAsync(context);
            return true;
        }

        // waits and waitedSeconds on every provider-limit event count this wait.
        var resumeAt = DateTimeOffset.UtcNow + step.Delay;
        waits += 1;
        waited += step.Delay;
        data["waits"] = waits;
        data["waitedSeconds"] = (long)waited.TotalSeconds;
        data["delaySeconds"] = (long)step.Delay.TotalSeconds;
        data["basis"] = step.Basis;
        data["resumeAt"] = resumeAt.ToString("O", CultureInfo.InvariantCulture);
        context.SetProperty(LimitTriedProperty, "");
        context.SetProperty(LimitWaitsProperty, waits.ToString(CultureInfo.InvariantCulture));
        context.SetProperty(LimitWaitedSecondsProperty,
            ((long)waited.TotalSeconds).ToString(CultureInfo.InvariantCulture));
        _logger?.LogInformation("Provider limit for session {SessionId}: waiting {Delay} ({Basis}) — {Reason}",
            request.SessionId, step.Delay, step.Basis, step.Reason);
        EmitWait(context, ProviderLimitEventTypes.Waiting, data);
        context.DelayFor(step.Delay, OnLimitWaitOverAsync);
        return true;
    }

    /// <summary>
    /// The model is not available to the key and no other provider can take the task: waiting
    /// will not help, so the task is held for a person (the Desktop's held step, run again by
    /// the person). The person fixes the key or the model, then asks for a re-run
    /// (<c>POST /api/adl/agent-run/rerun</c> → the <see cref="LifecycleBookmarks.ForAgentRunRerun"/>
    /// bookmark). With no re-run within <see cref="ProviderLimitRetry.RerunHold"/>, the task
    /// ends as failed, as it did before the hold existed.
    /// </summary>
    private void HoldForRerun(
        ActivityExecutionContext context, AgentExecutionRequest request, long? runId,
        Dictionary<string, object?> data, string reason)
    {
        DropRunBookmarks(context);
        if (runId is { } id) context.SetProperty(LimitRunIdProperty, id.ToString(CultureInfo.InvariantCulture));
        context.SetProperty(HoldReasonProperty, reason);

        // The task's own branch, as on its events (tags.branchName), so the person re-runs it
        // with what the ESCALATED event shows. A re-run is never matched against a platform
        // run's ref, so the dispatch ref (WorkflowRef) plays no part.
        var rerunBookmark = LifecycleBookmarks.ForAgentRunRerun(
            TenantId.GetOrDefault(context), Repository.Get(context), BranchName.Get(context), SessionId.Get(context));
        var holdUntil = DateTimeOffset.UtcNow + ProviderLimitRetry.RerunHold;
        data["heldForRerun"] = true;
        data["rerunBookmark"] = rerunBookmark;
        data["holdUntil"] = holdUntil.ToString("O", CultureInfo.InvariantCulture);

        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = rerunBookmark,
            Callback = OnRerunAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        context.DelayFor(ProviderLimitRetry.RerunHold, OnRerunDeadlineAsync);

        _logger?.LogWarning("Provider limit for session {SessionId}: {Reason} Held for a re-run until {HoldUntil}",
            request.SessionId, reason, holdUntil);
        EmitWait(context, ProviderLimitEventTypes.Escalated, data, reason);
    }

    /// <summary>A person asked for a re-run: dispatch the task again on the same provider, from the pushed work.</summary>
    private async ValueTask OnRerunAsync(ActivityExecutionContext context)
    {
        // Reads no tenant provider breaker: it re-dispatches the same agent provider. The API's
        // rerun route relies on that to lift the tenant's refusal holds after this runs
        // (tamma-desktop #897, AdlEndpoints.RerunAgentRun); keep it so, or move that lift first.
        DropRunBookmarks(context);
        // The person stopped the held task: it ends as failed now, as it would at the hold's
        // deadline, and is not run again.
        if (string.Equals(context.WorkflowInput.TryGetValue("answer", out var stop) ? stop?.ToString()?.Trim() : null,
                "stop", StringComparison.OrdinalIgnoreCase))
        {
            var stopped = BuildRequest(context);
            var reason = context.GetProperty<object?>(HoldReasonProperty)?.ToString()
                         ?? "The model is not available to the key.";
            var failed = AgentExecutionResult.Failed($"{reason} The person stopped the task.",
                    stopped.AgentProvider, ExecutionModeNames.GitHubActions)
                with { FailureKind = AgentFailureKinds.ModelUnavailable };
            var stoppedBy = Actor(context.WorkflowInput.TryGetValue("requestedBy", out var who) ? who?.ToString() : null);
            // Who stopped it, as the other holds' ANSWERED events record an answer.
            EmitWait(context, ProviderLimitEventTypes.Answered, new()
            {
                ["step"] = ProviderLimitRetry.Rerun,
                ["failureKind"] = AgentFailureKinds.ModelUnavailable,
                ["answer"] = "stop",
                ["requestedBy"] = stoppedBy,
                ["agentProvider"] = stopped.AgentProvider,
            });
            _logger?.LogInformation("Held session {SessionId} was stopped by {RequestedBy}", stopped.SessionId,
                stoppedBy ?? "<unknown>");
            SetResult(context, failed, AgentRunFailure.StoppedByPerson);
            EmitEnd(context, failed, Elapsed(context), AgentRunFailure.StoppedByPerson);
            await context.CompleteActivityWithOutcomesAsync(OutcomeReceived);
            return;
        }
        context.SetProperty(LimitTriedProperty, "");
        var request = BuildRequest(context);
        var requestedBy = Actor(context.WorkflowInput.TryGetValue("requestedBy", out var by) ? by?.ToString() : null);
        EmitWait(context, ProviderLimitEventTypes.Redispatched, new()
        {
            ["step"] = ProviderLimitRetry.Rerun,
            ["failureKind"] = AgentFailureKinds.ModelUnavailable,
            ["agentProvider"] = request.AgentProvider,
            ["nextProvider"] = request.AgentProvider,
            ["requestedBy"] = requestedBy,
            ["waits"] = ReadInt(context, LimitWaitsProperty),
            ["waitedSeconds"] = ReadInt(context, LimitWaitedSecondsProperty),
        });
        _logger?.LogInformation("Re-run of held session {SessionId} requested by {RequestedBy}",
            request.SessionId, requestedBy ?? "<unknown>");
        await RedispatchAsync(context);
    }

    /// <summary>No re-run within <see cref="ProviderLimitRetry.RerunHold"/>: the task ends as failed (<c>Received</c>).</summary>
    private async ValueTask OnRerunDeadlineAsync(ActivityExecutionContext context)
    {
        DropRunBookmarks(context);
        var request = BuildRequest(context);
        var reason = context.GetProperty<object?>(HoldReasonProperty)?.ToString()
                     ?? "The model is not available to the key.";
        var result = AgentExecutionResult.Failed(
                $"{reason} No re-run was asked for within {ProviderLimitRetry.RerunHold.TotalDays:0} days.",
                request.AgentProvider, ExecutionModeNames.GitHubActions)
            with { FailureKind = AgentFailureKinds.ModelUnavailable };
        SetResult(context, result);
        EmitEnd(context, result, Elapsed(context));
        await context.CompleteActivityWithOutcomesAsync(OutcomeReceived);
    }

    /// <summary>
    /// The agent needed a program it could not install (<see cref="MissingTool"/>, port of
    /// tamma-desktop #538). Tamma asks the person once: the task is held on the re-run bookmark
    /// (<c>POST /api/adl/agent-run/rerun</c> with <c>answer</c> skip | alternative | stop and an
    /// optional <c>note</c>). A program missing again after the answer, whatever it is called,
    /// is not asked about: the task ends (the usual <c>Received</c> failure path). Returns false
    /// then, and when the stop names no program.
    /// </summary>
    private bool TryAskAboutMissingTool(
        ActivityExecutionContext context, AgentExecutionRequest request, AgentExecutionResult result, long? runId)
    {
        if (!MissingTool.TryRead(result.ErrorMessage, out var program, out var why)) return false;
        var data = new Dictionary<string, object?>
        {
            ["program"] = program,
            ["agentProvider"] = request.AgentProvider,
        };

        if (context.GetProperty<object?>(MissingAnswerProperty) is not null)
        {
            data["reason"] = MissingTool.AfterAnswerReason;
            _logger?.LogWarning("A program is missing for session {SessionId} after the person's answer", request.SessionId);
            EmitWait(context, MissingToolEventTypes.Escalated, data, AgentRunFailure.Describe(MissingTool.AfterAnswerReason));
            return false;
        }

        DropRunBookmarks(context);
        if (runId is { } id) context.SetProperty(LimitRunIdProperty, id.ToString(CultureInfo.InvariantCulture));
        context.SetProperty(MissingProgramProperty, program);
        context.SetProperty(MissingWhyProperty, why);

        var rerunBookmark = LifecycleBookmarks.ForAgentRunRerun(
            TenantId.GetOrDefault(context), Repository.Get(context), BranchName.Get(context), SessionId.Get(context));
        var holdUntil = DateTimeOffset.UtcNow + ProviderLimitRetry.RerunHold;
        // The question itself: the person must see which program and why. No other event repeats the why.
        data["why"] = why;
        data["choices"] = MissingTool.Choices;
        data["rerunBookmark"] = rerunBookmark;
        data["holdUntil"] = holdUntil.ToString("O", CultureInfo.InvariantCulture);

        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = rerunBookmark,
            Callback = OnMissingToolAnswerAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        context.DelayFor(ProviderLimitRetry.RerunHold, OnMissingToolDeadlineAsync);

        _logger?.LogWarning("A program is missing for session {SessionId}. Asking the person until {HoldUntil}",
            request.SessionId, holdUntil);
        EmitWait(context, MissingToolEventTypes.Asked, data);
        return true;
    }

    /// <summary>
    /// The person answered the missing-program question. Stop ends the task; skip and an
    /// alternative dispatch it again with the answer in the plan (<c>missingTool</c>), which
    /// the runner puts in the agent's instructions. No answer, or an unknown one, is an
    /// alternative with no words: try again.
    /// </summary>
    private async ValueTask OnMissingToolAnswerAsync(ActivityExecutionContext context)
    {
        DropRunBookmarks(context);
        var request = BuildRequest(context);
        var program = context.GetProperty<object?>(MissingProgramProperty)?.ToString() ?? string.Empty;
        var why = context.GetProperty<object?>(MissingWhyProperty)?.ToString() ?? string.Empty;
        var input = context.WorkflowInput;
        var requestedBy = Actor(input.TryGetValue("requestedBy", out var by) ? by?.ToString() : null);
        var answer = MissingTool.NormalizeAnswer(input.TryGetValue("answer", out var a) ? a?.ToString() : null)
                     ?? MissingTool.Alternative;
        var note = MissingTool.OneLine(input.TryGetValue("note", out var n) ? n?.ToString() : null, MissingTool.MaxNoteChars);

        EmitWait(context, MissingToolEventTypes.Answered, new()
        {
            ["program"] = program,
            ["answer"] = answer,
            ["note"] = note.Length == 0 ? null : note,
            ["requestedBy"] = requestedBy,
            ["agentProvider"] = request.AgentProvider,
        });
        _logger?.LogInformation("The missing program question for session {SessionId} was answered: {Answer} (by {RequestedBy})",
            request.SessionId, answer, requestedBy ?? "<unknown>");

        if (answer == MissingTool.Stop)
        {
            await EndMissingToolAsync(context, request,
                $"The person stopped the task: {program} is missing.{(why.Length > 0 ? $" {why}" : "")}", AgentRunFailure.StoppedByPerson);
            return;
        }

        context.SetProperty(MissingAnswerProperty, JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["program"] = program,
            ["answer"] = answer,
            ["note"] = note.Length == 0 ? null : note,
        }));
        if (!await DispatchAndSuspendAsync(context, BuildRequest(context), DateTime.UtcNow)
            && context.GetVariable<object?>("LastAgentExecutionResult") is AgentExecutionResult failed)
        {
            EmitWait(context, MissingToolEventTypes.Escalated, new()
            {
                ["program"] = program,
                ["agentProvider"] = request.AgentProvider,
                ["reason"] = AgentRunFailure.NotDispatched,
                ["errorCode"] = AgentRunFailure.Code(failed.ErrorCode),
            }, "The task could not be dispatched again after the person's answer about a missing program.");
        }
    }

    /// <summary>No answer within <see cref="ProviderLimitRetry.RerunHold"/>: the task ends as failed (<c>Received</c>).</summary>
    private async ValueTask OnMissingToolDeadlineAsync(ActivityExecutionContext context)
    {
        DropRunBookmarks(context);
        var program = context.GetProperty<object?>(MissingProgramProperty)?.ToString() ?? string.Empty;
        var why = context.GetProperty<object?>(MissingWhyProperty)?.ToString() ?? string.Empty;
        var request = BuildRequest(context);
        var message = $"{program} is missing.{(why.Length > 0 ? $" {why}" : "")} No answer was given within {ProviderLimitRetry.RerunHold.TotalDays:0} days.";
        EmitWait(context, MissingToolEventTypes.Escalated, new()
        {
            ["program"] = program,
            ["agentProvider"] = request.AgentProvider,
            ["reason"] = MissingTool.NoAnswerReason,
        }, AgentRunFailure.Describe(AgentRunFailure.NoAnswer));
        await EndMissingToolAsync(context, request, message, AgentRunFailure.NoAnswer);
    }

    /// <summary>
    /// The agent asked a question the Orchestrator sent to a person (<see cref="AgentQuestion"/>,
    /// port of tamma-desktop #578). The run ended cleanly with its work pushed; the task parks
    /// on the re-run bookmark with no deadline (Tamma does not guess, and work runs until done)
    /// until the person answers (<c>POST /api/adl/agent-run/rerun</c> with <c>answer</c> reply
    /// and the reply in <c>note</c>, or stop). Every question is asked. Returns false when the
    /// stop holds no question (the usual <c>Received</c> failure path).
    /// </summary>
    private async ValueTask<bool> TryParkOnAgentQuestionAsync(
        ActivityExecutionContext context, AgentExecutionRequest request, AgentExecutionResult result, long? runId)
    {
        if (!AgentQuestion.TryRead(result.ErrorMessage, out var question)) return false;

        DropRunBookmarks(context);
        if (runId is { } id) context.SetProperty(LimitRunIdProperty, id.ToString(CultureInfo.InvariantCulture));
        context.SetProperty(QuestionProperty, question);

        var rerunBookmark = ArmQuestionBookmark(context);

        _logger?.LogInformation("The agent for session {SessionId} asked a person; the task waits for the answer", request.SessionId);
        EmitWait(context, AgentQuestionEventTypes.Asked, new()
        {
            ["question"] = question,
            ["routing"] = new Dictionary<string, object?>
            {
                ["to"] = "person",
                ["rule"] = AgentQuestion.RuleAgentQuestion,
                ["kind"] = AgentQuestion.RuleAgentQuestion,
            },
            ["role"] = request.Role,
            ["action"] = request.Action,
            ["choices"] = new[] { AgentQuestion.Reply, AgentQuestion.Stop },
            ["rerunBookmark"] = rerunBookmark,
            ["agentProvider"] = request.AgentProvider,
            // The chat leaves out a question whose workflow has ended (cancelled, failed).
            ["workflowInstanceId"] = context.WorkflowExecutionContext.Id,
        });
        // Saved before the person can see the question: the chat finds it on the stream.
        await EventPersistenceMiddleware.DrainAsync(context);
        await SendQuestionToOrchestratorAsync(context, question);
        return true;
    }

    /// <summary>
    /// The question goes to the tenant's Orchestrator (<see cref="AgentQuestionAsked"/>), which
    /// routes it to a person in the main chat. Best effort: the publisher never throws, and the
    /// wait and its Asked event stand either way (the person can still answer through
    /// <c>POST /api/adl/agent-run/rerun</c>).
    /// </summary>
    private async ValueTask SendQuestionToOrchestratorAsync(ActivityExecutionContext context, string question)
    {
        var publisher = context.GetService<IEngineChannelPublisher>();
        if (publisher is null || DocumentEvents.ParseTenantId(TenantId.GetOrDefault(context)) is not Guid tenant || tenant == Guid.Empty)
        {
            _logger?.LogWarning("The agent's question for session {SessionId} was not sent to the Orchestrator: no channel publisher or tenant",
                SessionId.Get(context));
            return;
        }
        var message = new Tamma.Core.Documents.Channels.AgentQuestionAsked(
            Repository.Get(context), BranchName.Get(context), SessionId.Get(context), IssueNumber.Get(context), question);
        await publisher.PublishAsync(new Tamma.Core.Documents.Channels.ChannelEnvelope(
            Tamma.Core.Documents.UuidV7.NewGuid(), tenant, Tamma.Core.Documents.Channels.ChannelAudience.Orchestrator, null, message, DateTimeOffset.UtcNow),
            context.CancellationToken);
    }

    /// <summary>The wait for the person's answer: the re-run bookmark, with no deadline.</summary>
    private string ArmQuestionBookmark(ActivityExecutionContext context)
    {
        var rerunBookmark = LifecycleBookmarks.ForAgentRunRerun(
            TenantId.GetOrDefault(context), Repository.Get(context), BranchName.Get(context), SessionId.Get(context));
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = rerunBookmark,
            Callback = OnAgentQuestionAnswerAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        return rerunBookmark;
    }

    /// <summary>
    /// The person answered the agent's question. Stop ends the task; a reply dispatches the
    /// step again from the pushed work, with every answer so far in the plan
    /// (<c>agentAnswers</c>), which the runner puts in the agent's instructions.
    /// </summary>
    private async ValueTask OnAgentQuestionAnswerAsync(ActivityExecutionContext context)
    {
        var request = BuildRequest(context);
        var question = context.GetProperty<object?>(QuestionProperty)?.ToString() ?? string.Empty;
        var input = context.WorkflowInput;
        var requestedBy = Actor(input.TryGetValue("requestedBy", out var by) ? by?.ToString() : null);
        var answer = AgentQuestion.NormalizeAnswer(input.TryGetValue("answer", out var a) ? a?.ToString() : null)
                     ?? AgentQuestion.Reply;
        var reply = MissingTool.OneLine(input.TryGetValue("note", out var n) ? n?.ToString() : null, AgentQuestion.MaxAnswerChars);
        if (answer != AgentQuestion.Stop && reply.Length == 0)
        {
            // A reply with nothing in it answers nothing: the question stays open.
            _logger?.LogWarning("An empty reply to the agent's question for session {SessionId} was ignored; the task still waits", request.SessionId);
            ArmQuestionBookmark(context);
            return;
        }
        DropRunBookmarks(context);

        EmitWait(context, AgentQuestionEventTypes.Answered, new()
        {
            ["answer"] = answer,
            ["requestedBy"] = requestedBy,
            ["agentProvider"] = request.AgentProvider,
        });
        _logger?.LogInformation("The agent's question for session {SessionId} was answered: {Answer} (by {RequestedBy})",
            request.SessionId, answer, requestedBy ?? "<unknown>");

        if (answer == AgentQuestion.Stop)
        {
            var stopped = AgentExecutionResult.Failed(
                    "The person stopped the task when the agent asked a question.", request.AgentProvider, ExecutionModeNames.GitHubActions)
                with { FailureKind = AgentFailureKinds.WaitingOnPerson };
            SetResult(context, stopped, AgentRunFailure.StoppedByPerson);
            EmitEnd(context, stopped, Elapsed(context), AgentRunFailure.StoppedByPerson);
            await context.CompleteActivityWithOutcomesAsync(OutcomeReceived);
            return;
        }

        var answers = ReadAnswers(context);
        answers.Add(new JsonObject { ["question"] = question, ["answer"] = reply });
        context.SetProperty(AnswersProperty, KeepLatestAnswers(answers));

        if (!await DispatchAndSuspendAsync(context, BuildRequest(context), DateTime.UtcNow)
            && context.GetVariable<object?>("LastAgentExecutionResult") is AgentExecutionResult failed)
        {
            EmitWait(context, AgentQuestionEventTypes.Escalated, new()
            {
                ["agentProvider"] = request.AgentProvider,
                ["reason"] = AgentRunFailure.NotDispatched,
                ["errorCode"] = AgentRunFailure.Code(failed.ErrorCode),
            }, "The task could not be dispatched again after the person answered the agent's question.");
        }
    }

    private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The answers the next run gets: the latest <see cref="AgentQuestion.MaxAnswers"/>, within
    /// <see cref="AgentQuestion.MaxAnswersBytes"/> (the plan travels in the dispatch inputs,
    /// which GitHub caps at 65,535 bytes), dropping the oldest first. The latest is always kept.
    /// </summary>
    internal static string KeepLatestAnswers(JsonArray answers)
    {
        while (answers.Count > AgentQuestion.MaxAnswers) answers.RemoveAt(0);
        var json = answers.ToJsonString(RelaxedJson);
        while (answers.Count > 1 && System.Text.Encoding.UTF8.GetByteCount(json) > AgentQuestion.MaxAnswersBytes)
        {
            answers.RemoveAt(0);
            json = answers.ToJsonString(RelaxedJson);
        }
        return json;
    }

    private static JsonArray ReadAnswers(ActivityExecutionContext context)
    {
        var raw = context.GetProperty<object?>(AnswersProperty)?.ToString();
        if (string.IsNullOrEmpty(raw)) return new JsonArray();
        try { return JsonNode.Parse(raw) as JsonArray ?? new JsonArray(); }
        catch (JsonException) { return new JsonArray(); }
    }

    private async ValueTask EndMissingToolAsync(ActivityExecutionContext context, AgentExecutionRequest request, string message, string reason)
    {
        var result = AgentExecutionResult.Failed(message, request.AgentProvider, ExecutionModeNames.GitHubActions)
            with { FailureKind = AgentFailureKinds.MissingTool };
        SetResult(context, result, reason);
        EmitEnd(context, result, Elapsed(context), reason);
        await context.CompleteActivityWithOutcomesAsync(OutcomeReceived);
    }

    /// <summary>
    /// The plan to dispatch: the input plan, with the person's answer about a missing program
    /// (<c>missingTool</c>) and the person's answers to the agent's questions
    /// (<c>agentAnswers</c>) once this activity has them. The input plan comes from an LLM that
    /// read an untrusted issue, so a <c>missingTool</c> or <c>agentAnswers</c> it carries is
    /// removed: only the person's answers reach the runner. A plan that is not a JSON object is
    /// sent as it is.
    /// </summary>
    private string PlanWithAnswer(ActivityExecutionContext context) =>
        PlanWithAnswers(
            PlanJson.Get(context),
            context.GetProperty<object?>(MissingAnswerProperty)?.ToString(),
            context.GetProperty<object?>(AnswersProperty)?.ToString());

    /// <summary>
    /// The plan rebuilt property by property, every time: a <c>missingTool</c> or
    /// <c>agentAnswers</c> the input carries is dropped however it is spelled (an escaped name
    /// such as <c>\u0061gentAnswers</c> reads as <c>agentAnswers</c> on the runner) and however
    /// often it appears, and then the recorded answers are added. A plan that is not a JSON
    /// object is sent as it is.
    /// </summary>
    internal static string PlanWithAnswers(string? plan, string? missingToolAnswer, string? agentAnswers)
    {
        if (string.IsNullOrWhiteSpace(plan)) return plan ?? string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(plan);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return plan;
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("missingTool") || property.NameEquals("agentAnswers")) continue;
                    property.WriteTo(writer);
                }
                if (!string.IsNullOrEmpty(missingToolAnswer))
                {
                    using var answer = JsonDocument.Parse(missingToolAnswer);
                    writer.WritePropertyName("missingTool");
                    answer.RootElement.WriteTo(writer);
                }
                if (!string.IsNullOrEmpty(agentAnswers))
                {
                    using var answers = JsonDocument.Parse(agentAnswers);
                    writer.WritePropertyName("agentAnswers");
                    answers.RootElement.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return plan;
        }
    }

    /// <summary>The provider-limit wait is over: re-dispatch on the same provider from the pushed work.</summary>
    private async ValueTask OnLimitWaitOverAsync(ActivityExecutionContext context)
    {
        var request = BuildRequest(context);
        EmitWait(context, ProviderLimitEventTypes.Redispatched, new()
        {
            ["step"] = ProviderLimitRetry.Wait,
            ["agentProvider"] = request.AgentProvider,
            ["nextProvider"] = request.AgentProvider,
            ["waits"] = ReadInt(context, LimitWaitsProperty),
            ["waitedSeconds"] = ReadInt(context, LimitWaitedSecondsProperty),
        });
        await RedispatchAsync(context);
    }

    /// <summary>
    /// Dispatch the task again after a provider limit. A dispatch that fails here also records
    /// <see cref="ProviderLimitEventTypes.Escalated"/>, so the trail says the limit led to it.
    /// </summary>
    private async ValueTask RedispatchAsync(ActivityExecutionContext context)
    {
        var request = BuildRequest(context);
        if (!await DispatchAndSuspendAsync(context, request, DateTime.UtcNow)
            && context.GetVariable<object?>("LastAgentExecutionResult") is AgentExecutionResult failed)
        {
            EmitWait(context, ProviderLimitEventTypes.Escalated, new()
            {
                ["step"] = ProviderLimitRetry.Person,
                ["agentProvider"] = request.AgentProvider,
                ["waits"] = ReadInt(context, LimitWaitsProperty),
                ["waitedSeconds"] = ReadInt(context, LimitWaitedSecondsProperty),
                ["reason"] = AgentRunFailure.NotDispatched,
                ["errorCode"] = AgentRunFailure.Code(failed.ErrorCode),
            }, "The task could not be dispatched again after a provider limit.");
        }
    }

    /// <summary>Remove every bookmark this activity holds (the stopped run's result, deadline and timer).</summary>
    private static void DropRunBookmarks(ActivityExecutionContext context)
    {
        context.ClearBookmarks();
        var bookmarks = context.WorkflowExecutionContext.Bookmarks;
        foreach (var b in bookmarks.Where(b => b.ActivityInstanceId == context.Id).ToList())
            bookmarks.Remove(b);
    }

    private static long ReadInt(ActivityExecutionContext context, string property)
        => long.TryParse(context.GetProperty<object?>(property)?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private async ValueTask FailAsync(
        ActivityExecutionContext context, AgentExecutionRequest request, DateTime startedAt, string mode, string reason,
        string message, string? errorCode = null)
    {
        _logger?.LogError("WaitForAgentRunActivity failed for {Repository}/{Branch}: {Reason} ({Code})",
            request.Repository, request.BranchName, reason, AgentRunFailure.Code(errorCode) ?? "none");
        SetResult(context, AgentExecutionResult.Failed(message, request.AgentProvider, mode) with { ErrorCode = errorCode }, reason);
        EmitFailed(context, reason, DateTime.UtcNow - startedAt, errorCode);
        await context.CompleteActivityWithOutcomesAsync(OutcomeFailed);
    }

    private void EmitEnd(ActivityExecutionContext context, AgentExecutionResult result, TimeSpan elapsed, string? reason = null)
    {
        if (result.Success)
            TammaEventEmitter.EmitSuccess(context, this, this, _logger, elapsed);
        else
            EmitFailed(context, reason ?? AgentRunFailure.ReasonOf(result), elapsed);
    }

    /// <summary>The activity's failure event: the reason code and its fixed words
    /// (<see cref="AgentRunFailure"/>), never the text of the agent, a provider or the platform.</summary>
    private void EmitFailed(ActivityExecutionContext context, string reason, TimeSpan elapsed, string? errorCode = null)
    {
        var data = BuildEndData(context);
        data["reason"] = reason;
        if (AgentRunFailure.Code(errorCode) is { } code) data["errorCode"] = code;
        TammaEventEmitter.Emit(context, this, _logger, new TammaEvent
        {
            EventType = $"{EventType}.FAILED",
            Status = "error",
            Error = AgentRunFailure.Describe(reason),
            Duration = elapsed,
            Data = data,
            Tags = ((ITammaActivity)this).BuildTags(context),
        });
    }

    private void EmitReceived(
        ActivityExecutionContext context, AgentExecutionResult result, string wakePath, long? workflowRunId, string? conclusion)
    {
        EmitWait(context, AgentRunWaitEventTypes.Received, new()
        {
            ["wakePath"] = wakePath,
            ["success"] = result.Success,
            ["workflowRunId"] = workflowRunId,
            ["conclusion"] = conclusion,
            ["commitSha"] = result.CommitSha,
            ["commitsCount"] = result.CommitsCount,
            ["filesChanged"] = result.FilesChanged,
            // Run timing: how long each runner phase took, and which agent CLI ran.
            ["phases"] = result.Phases,
            ["durationSeconds"] = result.DurationSeconds,
            ["agentProvider"] = result.AgentProvider,
            ["agentVersion"] = result.AgentVersion,
            ["agentModel"] = result.AgentModel,
            // A provider limit here may not end the task: AGENT_RUN.PROVIDER_LIMIT.* follows.
            ["failureKind"] = result.FailureKind,
            // What the agent's job could not run, so the timeline says why it is not proven here.
            ["unavailable"] = result.Unavailable,
            // What it could not reach: a person can add it to TAMMA_ALLOWED_HOSTS.
            ["refusedAddresses"] = result.RefusedAddresses,
        });
        // Each phase of the tests the runner measured (after red, after green) is its own row,
        // tagged like the run's wait events, so a refusal can be replayed from the stream.
        foreach (var t in result.Tests ?? Array.Empty<AgentTestMeasurement>())
            EmitWait(context, AgentRunTestEventTypes.Measured, new()
            {
                ["workflowRunId"] = workflowRunId,
                ["phase"] = t.Phase,
                ["source"] = t.Source,
                ["reason"] = t.Reason,
                ["format"] = t.Format,
                ["exitCode"] = t.ExitCode,
                ["timedOut"] = t.TimedOut,
                ["passedCount"] = t.PassedCount,
                ["failedCount"] = t.FailedCount,
                ["skippedCount"] = t.SkippedCount,
                ["passed"] = t.Passed,
                ["failed"] = t.Failed,
                ["skipped"] = t.Skipped,
                ["tail"] = t.Tail,
            });
        // The runner's red and green checks: one row, an error when red was refused or green
        // failed, partial when nothing could be measured (never a quiet success).
        if (result.TestCheck is { } check)
        {
            var row = BuildWaitEvent(
                AgentRunTestEventTypes.Checked,
                SessionId.Get(context),
                IssueNumber.Get(context),
                Repository.Get(context),
                BranchName.Get(context),
                DocumentEvents.ParseTenantId(TenantId.GetOrDefault(context)),
                TaskIndex.GetOrDefault(context),
                TaskId.GetOrDefault(context),
                new Dictionary<string, object?>
                {
                    ["workflowRunId"] = workflowRunId,
                    ["red"] = check.Red,
                    ["green"] = check.Green,
                });
            row.Status = AgentRunTestEventTypes.StatusFor(check);
            TammaEventEmitter.Emit(context, this, _logger, row);
        }
        // Final acceptance: one row per exact string, by id (never the string itself).
        foreach (var x in result.ExactCheck ?? Array.Empty<AgentExactCheck>())
        {
            var row = BuildWaitEvent(
                AgentRunTestEventTypes.ExactStringChecked,
                SessionId.Get(context),
                IssueNumber.Get(context),
                Repository.Get(context),
                BranchName.Get(context),
                DocumentEvents.ParseTenantId(TenantId.GetOrDefault(context)),
                TaskIndex.GetOrDefault(context),
                TaskId.GetOrDefault(context),
                new Dictionary<string, object?>
                {
                    ["workflowRunId"] = workflowRunId,
                    ["id"] = x.Id,
                    ["outcome"] = x.Outcome,
                    ["places"] = x.Places,
                    ["capHit"] = x.CapHit,
                    ["runs"] = x.Runs,
                    // For reuse: the next verify run keeps this verdict for the same change
                    // (test command and whole diff) while these files are unchanged.
                    ["textSha256"] = x.TextSha256,
                    ["changeSha256"] = x.ChangeSha256,
                    ["files"] = x.Files ?? Array.Empty<AgentExactFile>(),
                    ["reused"] = x.Reused,
                    ["inTests"] = x.InTests,
                });
            row.Status = AgentRunTestEventTypes.StatusFor(x);
            TammaEventEmitter.Emit(context, this, _logger, row);
        }
    }

    /// <summary>Story 40-6 — emit one <see cref="AgentRunWaitEventTypes"/> row for this wait.</summary>
    private void EmitWait(
        ActivityExecutionContext context, string type, Dictionary<string, object?> data, string? error = null)
        => TammaEventEmitter.Emit(context, this, _logger, BuildWaitEvent(
            type,
            SessionId.Get(context),
            IssueNumber.Get(context),
            Repository.Get(context),
            BranchName.Get(context),
            DocumentEvents.ParseTenantId(TenantId.GetOrDefault(context)),
            TaskIndex.GetOrDefault(context),
            TaskId.GetOrDefault(context),
            data,
            error));

    /// <summary>
    /// Story 40-6 (AC3) — build one wait-lifecycle event. Pure; public so the save-and-query
    /// test can push the exact engine row through the API. Tagged so the 4-7 query by
    /// (tenant, type, issue) finds it, and correlated by the per-task session id that 40-4
    /// joins on. The row's tenant scope is set when it is saved
    /// (<see cref="EventPersistenceMiddleware"/>); the tag here is the same value.
    /// </summary>
    public static TammaEvent BuildWaitEvent(
        string type,
        string sessionId,
        int issueNumber,
        string repository,
        string branchName,
        Guid? tenantId,
        int? taskIndex,
        string? taskId,
        IReadOnlyDictionary<string, object?>? extra = null,
        string? error = null)
    {
        var tags = new Dictionary<string, object?>
        {
            ["correlationId"] = sessionId,
            ["issueNumber"] = issueNumber.ToString(CultureInfo.InvariantCulture),
            ["repository"] = repository,
            ["branchName"] = branchName,
        };
        if (tenantId is Guid tid) tags["tenantId"] = tid.ToString("D");

        var data = new Dictionary<string, object?>
        {
            ["issueNumber"] = issueNumber,
            ["sessionId"] = sessionId,
            ["taskIndex"] = taskIndex,
            ["taskId"] = taskId,
        };
        if (extra is not null)
            foreach (var kv in extra) data[kv.Key] = kv.Value;

        return new TammaEvent
        {
            EventType = type,
            Status = ProviderLimitEventTypes.All.Contains(type) ? ProviderLimitEventTypes.StatusFor(type)
                : MissingToolEventTypes.All.Contains(type) ? MissingToolEventTypes.StatusFor(type)
                : AgentQuestionEventTypes.All.Contains(type) ? AgentQuestionEventTypes.StatusFor(type)
                : AgentRunWaitEventTypes.StatusFor(type),
            Error = error,
            Tags = tags,
            Data = data,
        };
    }

    private static TimeSpan Elapsed(ActivityExecutionContext context)
    {
        var raw = context.GetProperty<object?>(DispatchedAtProperty)?.ToString();
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? DateTime.UtcNow - at
            : TimeSpan.Zero;
    }

    private AgentExecutionRequest BuildRequest(ActivityExecutionContext context)
    {
        var tenantRaw = TenantId.GetOrDefault(context);
        return new AgentExecutionRequest(
            Repository: Repository.Get(context),
            BranchName: BranchName.Get(context),
            IssueNumber: IssueNumber.Get(context),
            IssueTitle: IssueTitle.Get(context) ?? string.Empty,
            Task: Task.Get(context),
            PlanJson: PlanWithAnswer(context),
            SessionId: SessionId.Get(context),
            AgentProvider: context.GetProperty<object?>(ProviderProperty)?.ToString() is { Length: > 0 } switched
                ? switched
                : AgentProvider.Get(context),
            AgentConfigJson: AgentConfigJson.GetOrDefault(context),
            WorkflowFileName: "tamma-agent.yml",
            TimeoutMinutes: TimeoutMinutes.Get(context),
            TenantId: TenantRunScope.Require(tenantRaw),
            WorkflowRef: WorkflowRef.GetOrDefault(context),
            Role: Role.GetOrDefault(context),
            Action: Action.GetOrDefault(context));
    }

    private void SetResult(ActivityExecutionContext context, AgentExecutionResult r, string? reason = null)
    {
        Success.Set(context, r.Success);
        ExecutionMode.Set(context, r.ExecutionMode);
        PrNumber.Set(context, r.PrNumber);
        PrUrl.Set(context, r.PrUrl);
        CommitSha.Set(context, r.CommitSha);
        CommitShaFromResult.Set(context, r.CommitShaFromResult);
        FilesChangedJson.Set(context, System.Text.Json.JsonSerializer.Serialize(r.FilesChanged));
        CommitsCount.Set(context, r.CommitsCount);
        ChecksPassed.Set(context, r.ChecksPassed);
        TokensUsed.Set(context, r.TokensUsed);
        DurationSeconds.Set(context, r.DurationSeconds);
        ErrorMessage.Set(context, r.ErrorMessage);
        FailureText.Set(context, r.Success ? null : AgentRunFailure.Text(reason ?? AgentRunFailure.ReasonOf(r), r.ErrorCode));
        ErrorCode.Set(context, r.ErrorCode);
        AgentLogSummary.Set(context, r.AgentLogSummary);
        ReviewDecision.Set(context, r.ReviewDecision);
        ReviewSummary.Set(context, r.ReviewSummary);
        ReviewCommentsJson.Set(context, r.ReviewCommentsJson);
        SecurityScanJson.Set(context, r.SecurityScanJson);
        ReportJson.Set(context, r.ReportJson);
        FailureKind.Set(context, r.FailureKind);
        ExactCheckJson.Set(context, r.ExactCheck is null ? null : System.Text.Json.JsonSerializer.Serialize(r.ExactCheck));
        // A run that reports no model (failed, timed out, older runner) keeps the earlier one.
        AgentModel.Set(context, string.IsNullOrWhiteSpace(r.AgentModel) ? AgentModelFallback.GetOrDefault(context) : r.AgentModel);
        context.SetVariable("LastAgentExecutionResult", r);
    }
}
