using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using Medallion.Threading;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A bridge result: a value, or a status code + log-safe error code.</summary>
public sealed record BrainCellResult<T>(T? Value, int StatusCode, string? Error)
{
    public bool Ok => Value is not null;
    public static BrainCellResult<T> Success(T value) => new(value, 200, null);
    public static BrainCellResult<T> Fail(int status, string error) => new(default, status, error);
}

/// <summary>The operations a tamma-brain cell serves (<c>/internal/brain/v1/*</c>).</summary>
public interface IBrainCellBridgeService
{
    Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest request, CancellationToken ct);
    Task<BrainCellResult<RunEventsResponse>> EventsAsync(InternalCellEventsRequest request, CancellationToken ct);
    Task<BrainCellResult<EvaluateResponse>> EvaluateAsync(InternalCellEvaluateRequest request, CancellationToken ct);
    Task<BrainCellResult<OrcDecideResponse>> OrcDecideAsync(InternalCellOrcRequest request, CancellationToken ct);
}

/// <summary>Serialises resumes of one instance inside this process (the bookmark claim covers other processes).</summary>
public sealed class BrainCellInstanceLocks
{
    private readonly Dictionary<string, Entry> _locks = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    /// <summary>Entries are reference-counted and removed when unused, so the map stays small.</summary>
    public int Count
    {
        get { lock (_sync) return _locks.Count; }
    }

    public async Task<IDisposable> AcquireAsync(string instanceId, CancellationToken ct)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_locks.TryGetValue(instanceId, out entry!))
                _locks[instanceId] = entry = new Entry();
            entry.Refs++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Release(instanceId, entry, held: false);
            throw;
        }
        return new Releaser(this, instanceId, entry);
    }

    private void Release(string instanceId, Entry entry, bool held)
    {
        if (held) entry.Gate.Release();
        lock (_sync)
        {
            if (--entry.Refs == 0) _locks.Remove(instanceId);
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Refs { get; set; }
    }

    private sealed class Releaser(BrainCellInstanceLocks owner, string instanceId, Entry entry) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(instanceId, entry, held: true);
        }
    }
}

/// <summary>
/// Runs the brain-cell workflows on the REAL Elsa runtime (<see cref="IWorkflowRuntime"/>):
/// instances, bookmarks and the step mailbox live in the configured workflow-runtime stores
/// (Postgres in a deployed cell, Elsa's in-memory stores in tests). Nothing is held in memory
/// between calls except the per-instance resume lock.
///
/// <para>Ownership: every instance carries the starting caller's tenant and this cell's pool as
/// instance properties; a request naming an instance owned by anyone else gets 404, so
/// instance ids leak nothing. The <c>bookmark_token</c> is the Elsa bookmark id the step mailbox
/// names; a stale token is 409.</para>
/// </summary>
public sealed class ElsaBrainCellBridgeService : IBrainCellBridgeService
{
    public const string PropTenant = "Tamma:BrainCell:TenantId";
    public const string PropSeat = "Tamma:BrainCell:SeatId";
    public const string PropPool = "Tamma:BrainCell:Pool";
    public const string PropRunId = "Tamma:BrainCell:RunId";
    public const string PropWorkflowId = "Tamma:BrainCell:WorkflowId";
    public const string PropWorkflowVersion = "Tamma:BrainCell:WorkflowVersion";
    public const string PropPackVersion = "Tamma:BrainCell:PackVersion";
    public const string PropParentInstance = "Tamma:BrainCell:ParentInstanceId";
    public const string PropIssueJson = "Tamma:BrainCell:IssueJson";
    public const string PropProtocolVersion = "Tamma:BrainCell:ProtocolVersion";

    /// <summary>Brain workflow id → Elsa definition id, for workflows a client may start.</summary>
    public static readonly IReadOnlyDictionary<string, string> RootWorkflows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [DesktopCyclePolicy.RootWorkflowId] = DesktopIssueCycleWorkflow.WorkflowDefinitionId,
        [DesktopTriagePolicy.WorkflowId] = DesktopTriageWorkflow.WorkflowDefinitionId,
        [RepoGitPolicy.GitCommitPushId] = GitCommitPushWorkflow.WorkflowDefinitionId,
        [RepoGitPolicy.RepoHygieneId] = RepoHygieneWorkflow.WorkflowDefinitionId,
    };

    /// <summary>Brain workflow id → Elsa definition id, for workflows only a fan-out may start.</summary>
    public static readonly IReadOnlyDictionary<string, string> ChildWorkflows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [DesktopCyclePolicy.ChildWorkflowId] = DesktopSubtaskWorkflow.WorkflowDefinitionId,
    };

    private readonly IWorkflowRuntime _runtime;
    private readonly IBookmarkStore _bookmarks;
    private readonly IWorkflowInstanceStore _instances;
    private readonly BrainCellOptions _options;
    private readonly BrainCellInstanceLocks _locks;
    private readonly ILogger<ElsaBrainCellBridgeService> _logger;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly TimeSpan _lockTimeout;

    public ElsaBrainCellBridgeService(
        IWorkflowRuntime runtime,
        IBookmarkStore bookmarks,
        IWorkflowInstanceStore instances,
        BrainCellOptions options,
        BrainCellInstanceLocks locks,
        ILogger<ElsaBrainCellBridgeService> logger,
        IDistributedLockProvider? distributedLocks = null,
        Microsoft.Extensions.Options.IOptions<Elsa.Common.DistributedHosting.DistributedLockingOptions>? lockingOptions = null)
    {
        // Unwrap DistributedLockingWorkflowRuntime: the bridge explicitly acquires
        // `workflow-instance:{id}` around every mutating operation and executes against the raw
        // runtime directly, so no ambient/AsyncLocal re-entrancy state is ever needed or leaked
        // into DelayFor timers scheduled during a run.
        _runtime = runtime is DistributedLockingWorkflowRuntime wrapped ? wrapped.Inner : runtime;
        _bookmarks = bookmarks;
        _instances = instances;
        _options = options;
        _locks = locks;
        _logger = logger;
        _distributedLocks = distributedLocks;
        _lockTimeout = lockingOptions?.Value.LockAcquisitionTimeout is { } t && t > TimeSpan.Zero
            ? t
            : runtime is DistributedLockingWorkflowRuntime w
                ? w.LockTimeout
                : WorkflowInstanceLock.DefaultTimeout;
    }

    private Task<T> WithLockAsync<T>(string lockName, CancellationToken ct, Func<Task<T>> action)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, lockName, _lockTimeout, ct, action);

    private Task<T> WithInstanceLockAsync<T>(string instanceId, CancellationToken ct, Func<Task<T>> action)
        => WithLockAsync(WorkflowInstanceLock.KeyForInstance(instanceId), ct, action);

    private Task WithInstanceLockAsync(string instanceId, CancellationToken ct, Func<Task> action)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId), _lockTimeout, ct, action);

    // ── start ───────────────────────────────────────────────────────────

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(
        InternalCellStartRequest request, CancellationToken ct)
    {
        if (!RootWorkflows.TryGetValue(request.WorkflowId, out var definitionId))
            return _options.Pool == CellPool.Desktop
                ? BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "CELL.UNSUPPORTED_IN_POOL")
                : BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_workflow");
        if (!IsValidIssue(request.Issue))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_issue");
        if (RepoGitPolicy.IsRepoWorkflow(request.WorkflowId)
            && !string.Equals(request.ProtocolVersion, "v2", StringComparison.OrdinalIgnoreCase))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "protocol_v2_required");
        if (request.WorkflowId == RepoGitPolicy.GitCommitPushId
            && request.Trigger is not (null or RepoGitPolicy.AgentCommitTrigger or RepoGitPolicy.AgentPushTrigger))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_trigger");

        // Start is idempotent per (pool, tenant, run_id): a replayed or retried start answers
        // the run's current step instead of creating a second instance.
        return await WithLockAsync($"tamma:brain-cell:start:{request.Caller.TenantId}:{request.RunId}", ct, async () =>
        {
            var existing = await FindRunRootAsync(request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!string.Equals(existing.DefinitionId, definitionId, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_id_conflict");
                var existingClient = await _runtime.CreateClientAsync(existing.Id, ct).ConfigureAwait(false);
                var existingState = await existingClient.ExportStateAsync(ct).ConfigureAwait(false);
                _logger.LogDebug("Brain cell start replay for run {RunId} -> instance {InstanceId}",
                    request.RunId, existingState.Id);
                return await RespondAsync(existingClient, existingState, ct).ConfigureAwait(false);
            }

            var protocolVersion = string.Equals(request.ProtocolVersion, "v2", StringComparison.OrdinalIgnoreCase)
                ? "v2"
                : BrainCellWire.ProtocolVersion;
            var issueJson = request.WorkflowId == DesktopTriagePolicy.WorkflowId
                ? DesktopTriagePolicy.SafeIssueJson(request.Issue)
                : BrainCellWire.Serialize(request.Issue);
            var input = new Dictionary<string, object>
            {
                [DesktopCycleWorkflowBase.InputIssueJson] = issueJson,
                [DesktopCycleWorkflowBase.InputProtocolVersion] = protocolVersion,
            };
            if (request.WorkflowId == RepoGitPolicy.GitCommitPushId)
                input[RepoGitPolicy.TriggerInput] = request.Trigger ?? RepoGitPolicy.AgentCommitTrigger;
            var client = await _runtime.CreateClientAsync(ct).ConfigureAwait(false);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(definitionId, Elsa.Common.Models.VersionOptions.Published),
                CorrelationId = request.RunId,
                Input = input,
                Properties = new Dictionary<string, object>
                {
                    [PropTenant] = request.Caller.TenantId,
                    [PropSeat] = request.Caller.SeatId,
                    [PropPool] = _options.Pool.ToWire(),
                    [PropRunId] = request.RunId,
                    [PropWorkflowId] = request.WorkflowId,
                    [PropPackVersion] = _options.PackVersion,
                    [PropIssueJson] = issueJson,
                    [PropProtocolVersion] = protocolVersion,
                },
            }, ct).ConfigureAwait(false);

            var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
            _logger.LogDebug(
                "Brain cell started {WorkflowId} instance {InstanceId} for run {RunId}",
                request.WorkflowId, state.Id, request.RunId);

            var response = await RespondAsync(client, state, ct).ConfigureAwait(false);
            if (response.Ok && response.Value!.Decision is not InternalCellDecision.Execute
                && !(request.WorkflowId == DesktopTriagePolicy.WorkflowId
                    && response.Value.Decision is InternalCellDecision.Complete))
            {
                // The contract: a start answers with the first step.
                _logger.LogError("Brain cell start of {WorkflowId} did not suspend on a first step", request.WorkflowId);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "start_without_step");
            }
            return response;
        }).ConfigureAwait(false);
    }

    // ── next-step ───────────────────────────────────────────────────────

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(
        InternalCellNextStepRequest request, CancellationToken ct)
    {
        if (request.Receipt.ChildSummaries is { Count: > 0 })
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "raw_child_summaries_forwarded");

        return await WithInstanceLockAsync(request.ElsaInstanceId, ct, async () =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
                .ConfigureAwait(false);
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (state!.Status == WorkflowStatus.Finished)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");

            var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
            if (directive?.BookmarkId is null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "no_pending_step");
            if (directive.Kind == DesktopDirectiveKinds.AwaitHuman)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "awaiting_human");
            if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");
            if (!string.Equals(directive.StageId, request.StageId, StringComparison.Ordinal))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stage_mismatch");

            var input = new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputReceipt] = directive.StageId == DesktopCyclePolicy.Accept
                    ? DesktopCyclePolicy.AcceptanceReceiptJson(request.Receipt)
                    : PropString(state, PropWorkflowId) switch
                    {
                        DesktopTriagePolicy.WorkflowId => DesktopTriagePolicy.ReceiptJsonFor(request.Receipt),
                        var id when RepoGitPolicy.IsRepoWorkflow(id) => RepoGitPolicy.ReceiptJsonFor(directive.StageId!, request.Receipt),
                        _ => BrainCellWire.Serialize(request.Receipt),
                    },
            };

            switch (directive.Kind)
            {
                case DesktopDirectiveKinds.Execute:
                    if (request.Children is { Count: > 0 })
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "children_only_at_fan_in");
                    break;

                case DesktopDirectiveKinds.AwaitChildren:
                    var fanIn = await VerifyFanInAsync(state, directive, request, ct).ConfigureAwait(false);
                    if (fanIn.Error is not null)
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(fanIn.Error.Value.Status, fanIn.Error.Value.Code);
                    input[DesktopStepMailbox.InputChildren] = JsonSerializer.Serialize(fanIn.Results, DesktopStepMailbox.Json);
                    break;

                default:
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "no_pending_step");
            }

            var resumed = await ResumeAsync(client!, state, directive.BookmarkId, input, ct).ConfigureAwait(false);
            if (resumed is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumed.Value.Status, resumed.Value.Code);

            var next = await client!.ExportStateAsync(ct).ConfigureAwait(false);
            return await RespondAsync(client, next, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // ── respond (human / orchestrator decision wait) ────────────────────

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(
        InternalCellRespondRequest request, CancellationToken ct)
    {
        if (request.ResumeState is not null)
        {
            if (!string.IsNullOrWhiteSpace(request.WaitId) || !string.IsNullOrWhiteSpace(request.Choice))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_response");
        }
        else if (string.IsNullOrWhiteSpace(request.WaitId) || string.IsNullOrWhiteSpace(request.Choice))
        {
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_response");
        }

        return await WithInstanceLockAsync(request.ElsaInstanceId, ct, async () =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
                .ConfigureAwait(false);
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            var directive = DesktopStepMailbox.Read(Prop(state!, DesktopStepMailbox.DirectiveProperty));

            // Client-suspended / interrupted resume (no wait id):
            //  - When the gateway reports the suspension window has expired (`expired: true`),
            //    close/cancel any spawned fan-out children and resume the parked bookmark with
            //    the expired signal so Elsa closes the instance cleanly (`wait_expired` /
            //    `run_expired`, `run.finished`, bookmarks burned) instead of leaving instances parked.
            //  - Otherwise re-emit the active Execute step with its existing bookmark token.
            if (request.ResumeState is { } resumeState)
            {
                if (state!.Status == WorkflowStatus.Finished)
                {
                    if (directive is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: "wait_expired" or "run_expired" })
                        return await RespondAsync(client!, state, ct).ConfigureAwait(false);
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
                }

                if (request.Expired)
                {
                    if (directive is null || directive.BookmarkId is null
                        || (directive.Kind != DesktopDirectiveKinds.Execute && directive.Kind != DesktopDirectiveKinds.AwaitChildren))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "not_resumable");
                    if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");

                    _logger.LogDebug(
                        "Brain cell expiring {ResumeState} instance {InstanceId} at stage {Stage}",
                        resumeState, state.Id, directive.StageId);

                    if (directive.Kind == DesktopDirectiveKinds.AwaitChildren && directive.ChildInstanceIds is { Count: > 0 })
                    {
                        await CloseExpiredChildrenAsync(state, directive.ChildInstanceIds, ct).ConfigureAwait(false);
                    }

                    var expiredInput = new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputStepExpired] = "true",
                    };
                    var expiredResume = await ResumeAsync(client!, state, directive.BookmarkId, expiredInput, ct)
                        .ConfigureAwait(false);
                    if (expiredResume is not null)
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(expiredResume.Value.Status, expiredResume.Value.Code);

                    var finished = await client!.ExportStateAsync(ct).ConfigureAwait(false);
                    return await RespondAsync(client, finished, ct).ConfigureAwait(false);
                }

                if (directive is null || directive.Kind != DesktopDirectiveKinds.Execute
                    || directive.BookmarkId is null || directive.StepJson is null)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "not_resumable");
                if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");

                _logger.LogDebug(
                    "Brain cell resuming {ResumeState} instance {InstanceId} at stage {Stage}",
                    resumeState, state.Id, directive.StageId);
                return Envelope(state, directive.BookmarkId,
                    new InternalCellDecision.Execute(BrainCellWire.Deserialize<InternalStep>(directive.StepJson)));
            }

            // If Elsa's durable DelayFor timer already fired and ended the run with expiry,
            // surface that clear terminal outcome to the caller instead of an opaque 409.
            if (state!.Status == WorkflowStatus.Finished)
            {
                if (directive is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: "wait_expired" or "run_expired" })
                    return await RespondAsync(client!, state, ct).ConfigureAwait(false);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
            }

            if (directive is null || directive.Kind != DesktopDirectiveKinds.AwaitHuman || directive.BookmarkId is null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "not_awaiting_human");
            if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");
            if (!string.Equals(directive.WaitId, request.WaitId, StringComparison.Ordinal))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "wait_id_mismatch");

            var choice = request.Choice!.Trim().ToLowerInvariant();
            if (directive.Options is { Count: > 0 }
                && !directive.Options.Any(o => string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_choice");

            if (directive.StageId == DesktopCyclePolicy.Accept && choice == "accept" && request.AnsweredBy != AnsweredBy.User)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "accept_requires_user");

            var input = new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputHumanWaitId] = request.WaitId!,
                [DesktopStepMailbox.InputHumanChoice] = choice,
                [DesktopStepMailbox.InputHumanAnsweredBy] = request.AnsweredBy == AnsweredBy.Auto ? "auto" : "user",
            };
            if (directive.StageId != DesktopCyclePolicy.Accept && request.Answer is not null
                && PropString(state, PropWorkflowId) != DesktopTriagePolicy.WorkflowId)
                input[DesktopStepMailbox.InputHumanAnswer] = request.Answer;

            var resumed = await ResumeAsync(client!, state, directive.BookmarkId, input, ct).ConfigureAwait(false);
            if (resumed is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumed.Value.Status, resumed.Value.Code);

            var next = await client!.ExportStateAsync(ct).ConfigureAwait(false);
            return await RespondAsync(client, next, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // ── run / stage events (owning seat only) ───────────────────────────

    public async Task<BrainCellResult<RunEventsResponse>> EventsAsync(
        InternalCellEventsRequest request, CancellationToken ct)
    {
        var (_, state, error) = await LoadOwnedAsync(
                request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
            .ConfigureAwait(false);
        if (error is not null) return BrainCellResult<RunEventsResponse>.Fail(error.Value.Status, error.Value.Code);

        var events = DesktopEventLedger.ReadEvents(state!, request.AfterSeq)
            .Select(e => new RunEventDto
            {
                Seq = e.Seq,
                AtMs = e.AtMs,
                Kind = e.Kind,
                StageId = e.StageId,
                FromStage = e.FromStage,
                ToStage = e.ToStage,
                ActionKey = e.ActionKey,
                ActionOutcome = e.ActionOutcome,
                WaitId = e.WaitId,
                Choice = e.Choice,
                AnsweredBy = ParseAnsweredBy(e.AnsweredBy),
                Outcome = e.Outcome,
                ReasonCode = e.ReasonCode,
            })
            .ToList();

        return BrainCellResult<RunEventsResponse>.Success(new RunEventsResponse
        {
            ProtocolVersion = BrainCellWire.ProtocolVersion,
            RunId = request.RunId,
            WorkflowVersion = WorkflowVersionOf(state!),
            Events = events,
        });
    }

    // ── evaluate / orc ──────────────────────────────────────────────────

    public async Task<BrainCellResult<EvaluateResponse>> EvaluateAsync(
        InternalCellEvaluateRequest request, CancellationToken ct)
    {
        if (request.Kind != EvaluateKind.Ambiguity && request.Receipt is null)
            return BrainCellResult<EvaluateResponse>.Fail(400, "receipt_required");
        if (request.Issue is not null && !IsValidIssue(request.Issue))
            return BrainCellResult<EvaluateResponse>.Fail(400, "invalid_issue");

        var (_, state, error) = await LoadOwnedAsync(
            request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct).ConfigureAwait(false);
        if (error is not null) return BrainCellResult<EvaluateResponse>.Fail(error.Value.Status, error.Value.Code);
        if (!TokenMatches(state!, request.BookmarkToken))
            return BrainCellResult<EvaluateResponse>.Fail(409, "stale_bookmark");

        var bound = BrainCellWire.Deserialize<IssueContext>(PropString(state!, PropIssueJson) ?? "{\"title\":\"\"}");
        return BrainCellResult<EvaluateResponse>.Success(
            BrainCellEvaluator.Evaluate(request.Kind, request.Autonomy, request.Issue, request.Receipt, bound));
    }

    public async Task<BrainCellResult<OrcDecideResponse>> OrcDecideAsync(
        InternalCellOrcRequest request, CancellationToken ct)
    {
        var (_, state, error) = await LoadOwnedAsync(
            request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct).ConfigureAwait(false);
        if (error is not null) return BrainCellResult<OrcDecideResponse>.Fail(error.Value.Status, error.Value.Code);
        if (state!.Status == WorkflowStatus.Finished)
            return BrainCellResult<OrcDecideResponse>.Fail(409, "instance_finished");
        if (!TokenMatches(state, request.BookmarkToken))
            return BrainCellResult<OrcDecideResponse>.Fail(409, "stale_bookmark");

        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))!;
        var (role, tier) = directive.Kind == DesktopDirectiveKinds.Execute && directive.StepJson is { } stepJson
            ? StepRoleTier(stepJson)
            : (BrainRole.Orchestrator, ModelTier.Fast);

        return BrainCellResult<OrcDecideResponse>.Success(BrainCellOrc.Decide(
            directive.StageId, role, tier, request.Providers, request.Budget, request.PreviousProvider));
    }

    // ── response building ───────────────────────────────────────────────

    /// <summary>
    /// Turns the committed state of an instance into the wire response. A pending
    /// <c>spawn_request</c> is served here: the children are started (each runs to its first
    /// step), the parent is resumed onto its fan-in bookmark, and the response is the
    /// <c>spawn_sub_workflows</c> decision.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct)
    {
        if (state.Status == WorkflowStatus.Finished && state.SubStatus != WorkflowSubStatus.Finished)
            return Faulted(state);
        if (state.SubStatus == WorkflowSubStatus.Faulted || state.Incidents.Count > 0)
            return Faulted(state);

        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        if (directive is null)
            return Faulted(state);

        if (state.Status == WorkflowStatus.Finished)
        {
            if (!DesktopDirectiveKinds.IsTerminal(directive.Kind)) return Faulted(state);
            return Envelope(state, TerminalToken(state), directive.Kind switch
            {
                DesktopDirectiveKinds.Complete => new InternalCellDecision.Complete(),
                DesktopDirectiveKinds.NotDelivered => new InternalCellDecision.NotDelivered(),
                DesktopDirectiveKinds.Halt => new InternalCellDecision.Halt(new HaltReason
                {
                    Code = ParseHaltCode(directive.ReasonCode),
                    Message = directive.Message ?? "halted",
                }),
                _ => new InternalCellDecision.Escalate(new EscalationDirective
                {
                    StageId = directive.StageId,
                    ReasonCode = directive.ReasonCode ?? "escalated",
                    Message = directive.Message ?? "escalated",
                }),
            });
        }

        if (state.SubStatus != WorkflowSubStatus.Suspended || directive.BookmarkId is null
            || state.Bookmarks.All(b => b.Id != directive.BookmarkId))
            return Faulted(state);

        switch (directive.Kind)
        {
            case DesktopDirectiveKinds.Execute when directive.StepJson is not null:
                return Envelope(state, directive.BookmarkId,
                    new InternalCellDecision.Execute(BrainCellWire.Deserialize<InternalStep>(directive.StepJson)));

            case DesktopDirectiveKinds.SpawnRequest when directive.ChildRequests is { Count: > 0 }:
                return await SpawnAsync(client, state, directive, ct).ConfigureAwait(false);

            case DesktopDirectiveKinds.AwaitHuman when directive.WaitId is not null:
                return Envelope(state, directive.BookmarkId, new InternalCellDecision.AwaitHuman(new InternalAwaitHuman
                {
                    WaitId = directive.WaitId,
                    StageId = directive.StageId,
                    Kind = ParseWaitKind(directive.WaitKind),
                    ReasonCode = directive.WaitReasonCode,
                    Question = directive.Question ?? string.Empty,
                    Options = directive.Options?
                        .Select(o => new WaitOption { Id = o.Id, Label = o.Label })
                        .ToList() ?? new List<WaitOption>(),
                    ActionKey = directive.ActionKey,
                    ExpiresAtMs = directive.ExpiresAtMs ?? 0,
                }));

            default:
                return Faulted(state);
        }
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> SpawnAsync(
        IWorkflowClient parent, WorkflowState parentState, DesktopStepDirective directive, CancellationToken ct)
    {
        var spawned = new List<InternalChildSpawn>();
        var started = new List<IWorkflowClient>();
        try
        {
            foreach (var child in directive.ChildRequests!)
            {
                if (!ChildWorkflows.TryGetValue(child.WorkflowId, out var definitionId)
                    || !Enum.TryParse<BrainRole>(child.Role, ignoreCase: true, out var role))
                    throw new InvalidOperationException("fan-out names an unknown child workflow or role");

                var parentProtocol = PropString(parentState, PropProtocolVersion) ?? BrainCellWire.ProtocolVersion;
                var childClient = await _runtime.CreateClientAsync(ct).ConfigureAwait(false);
                started.Add(childClient);
                await childClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(definitionId, Elsa.Common.Models.VersionOptions.Published),
                    ParentId = parentState.Id,
                    CorrelationId = parentState.CorrelationId,
                    Input = new Dictionary<string, object>
                    {
                        [DesktopCycleWorkflowBase.InputIssueJson] = child.IssueJson,
                        [DesktopCycleWorkflowBase.InputProtocolVersion] = parentProtocol,
                    },
                    Properties = new Dictionary<string, object>
                    {
                        [PropTenant] = PropString(parentState, PropTenant)!,
                        [PropSeat] = PropString(parentState, PropSeat) ?? string.Empty,
                        [PropPool] = PropString(parentState, PropPool)!,
                        [PropRunId] = PropString(parentState, PropRunId) ?? string.Empty,
                        [PropWorkflowId] = child.WorkflowId,
                        // Children are pinned to the PARENT's versions (the gateway checks this).
                        [PropWorkflowVersion] = WorkflowVersionOf(parentState),
                        [PropPackVersion] = PackVersionOf(parentState),
                        [PropParentInstance] = parentState.Id,
                        [PropIssueJson] = child.IssueJson,
                        [PropProtocolVersion] = parentProtocol,
                    },
                }, ct).ConfigureAwait(false);

                var childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                var childDirective = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
                if (childState.SubStatus != WorkflowSubStatus.Suspended
                    || childDirective is not { Kind: DesktopDirectiveKinds.Execute, BookmarkId: not null, StepJson: not null })
                    throw new InvalidOperationException("child did not suspend on a first step");

                spawned.Add(new InternalChildSpawn
                {
                    ElsaInstanceId = childState.Id,
                    BookmarkToken = childDirective.BookmarkId,
                    WorkflowId = child.WorkflowId,
                    Role = role,
                    Step = BrainCellWire.Deserialize<InternalStep>(childDirective.StepJson),
                });
            }

            var resumed = await ResumeAsync(parent, parentState, directive.BookmarkId!, new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputSpawnedChildIds] = JsonSerializer.Serialize(spawned.Select(c => c.ElsaInstanceId)),
            }, ct).ConfigureAwait(false);
            if (resumed is not null) throw new InvalidOperationException($"parent fan-out resume failed: {resumed.Value.Code}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Brain cell fan-out of instance {InstanceId} failed; cancelling started children", parentState.Id);
            foreach (var c in started)
            {
                try { await c.CancelAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cancelEx) { _logger.LogWarning(cancelEx, "Cancelling a fan-out child failed"); }
            }
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "fan_out_failed");
        }

        var after = await parent.ExportStateAsync(ct).ConfigureAwait(false);
        var awaiting = DesktopStepMailbox.Read(Prop(after, DesktopStepMailbox.DirectiveProperty));
        if (awaiting is not { Kind: DesktopDirectiveKinds.AwaitChildren, BookmarkId: not null })
            return Faulted(after);

        return Envelope(after, awaiting.BookmarkId, new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
        {
            StageId = awaiting.StageId,
            AwaitAll = awaiting.AwaitAll,
            Children = spawned,
        }));
    }

    // ── fan-in verification ─────────────────────────────────────────────

    private async Task<(List<DesktopChildResult> Results, (int Status, string Code)? Error)> VerifyFanInAsync(
        WorkflowState parent, DesktopStepDirective directive, InternalCellNextStepRequest request, CancellationToken ct)
    {
        var reported = request.Children ?? new List<InternalChildResult>();
        var expected = directive.ChildInstanceIds ?? Array.Empty<string>();
        if (reported.Count == 0)
            return (new(), (409, "awaiting_children"));

        var reportedIds = reported.Select(c => c.ElsaInstanceId).ToList();
        if (reportedIds.Distinct(StringComparer.Ordinal).Count() != reportedIds.Count
            || reportedIds.Any(id => !expected.Contains(id, StringComparer.Ordinal)))
            return (new(), (409, "fan_in_mismatch"));
        if (directive.AwaitAll && reportedIds.Count != expected.Count)
            return (new(), (409, "awaiting_children"));

        var results = new List<DesktopChildResult>();
        foreach (var child in reported)
        {
            var (_, childState, error) = await LoadOwnedAsync(
                    child.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
                .ConfigureAwait(false);
            if (error is not null
                || !string.Equals(PropString(childState!, PropParentInstance), parent.Id, StringComparison.Ordinal))
                return (new(), (409, "fan_in_mismatch"));
            if (childState!.Status != WorkflowStatus.Finished)
                return (new(), (409, "child_not_finished"));

            var actual = childState.Output.TryGetValue(DesktopStepMailbox.OutcomeOutput, out var o) ? o?.ToString() : null;
            var claimed = JsonSerializer.Serialize(child.Outcome, BrainCellWire.Options).Trim('"');
            if (!string.Equals(actual, claimed, StringComparison.Ordinal))
                return (new(), (409, "child_outcome_mismatch"));
            results.Add(new DesktopChildResult(child.ElsaInstanceId, claimed));
        }

        if (!directive.AwaitAll)
        {
            // Not every child reported: the missing ones count as not completed for routing.
            foreach (var missing in expected.Except(reportedIds, StringComparer.Ordinal))
                results.Add(new DesktopChildResult(missing, "escalated"));
        }
        return (results, null);
    }

    /// <summary>
    /// Closes or cancels every spawned fan-out child still parked when its parent's suspension
    /// window expires, so no child workflow or bookmark is left orphaned in Postgres.
    /// </summary>
    private async Task CloseExpiredChildrenAsync(
        WorkflowState parent, IReadOnlyList<string> childInstanceIds, CancellationToken ct)
    {
        var tenantId = PropString(parent, PropTenant) ?? string.Empty;
        var seatId = PropString(parent, PropSeat) ?? string.Empty;

        foreach (var childId in childInstanceIds)
        {
            if (string.IsNullOrWhiteSpace(childId)) continue;
            await WithInstanceLockAsync(childId, ct, async () =>
            {
                var (childClient, childState, childError) = await LoadOwnedAsync(childId, tenantId, seatId, ct)
                    .ConfigureAwait(false);
                if (childError is not null || childClient is null || childState is null)
                    return;
                if (!string.Equals(PropString(childState, PropParentInstance), parent.Id, StringComparison.Ordinal))
                    return;
                if (childState.Status == WorkflowStatus.Finished)
                    return;

                var childDirective = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
                var closedViaResume = false;
                if (childDirective?.BookmarkId is not null
                    && (childDirective.Kind == DesktopDirectiveKinds.Execute || childDirective.Kind == DesktopDirectiveKinds.AwaitChildren))
                {
                    var expiredInput = new Dictionary<string, object>
                    {
                        [DesktopStepMailbox.InputStepExpired] = "true",
                    };
                    var res = await ResumeAsync(childClient, childState, childDirective.BookmarkId, expiredInput, ct)
                        .ConfigureAwait(false);
                    if (res is null)
                    {
                        var updated = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                        closedViaResume = updated.Status == WorkflowStatus.Finished;
                    }
                }

                if (!closedViaResume)
                {
                    await childClient.CancelAsync(ct).ConfigureAwait(false);
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, ct)
                        .ConfigureAwait(false);
                }

                _logger.LogDebug(
                    "Closed expired fan-out child instance {ChildInstanceId} for parent {ParentInstanceId}",
                    childId, parent.Id);
            }).ConfigureAwait(false);
        }
    }

    // ── Elsa plumbing ───────────────────────────────────────────────────

    /// <summary>
    /// Resumes <paramref name="bookmarkId"/> exactly once: wait until the stored state can
    /// continue it (<see cref="ResumeGuard"/>), claim it atomically in the bookmark store, run.
    /// </summary>
    private async Task<(int Status, string Code)?> ResumeAsync(
        IWorkflowClient client, WorkflowState state, string bookmarkId, IDictionary<string, object> input,
        CancellationToken ct)
    {
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmarkId, ct).ConfigureAwait(false))
            return (409, "instance_state_not_ready");

        // Fail closed: resume only when this call's delete removed the stored bookmark row.
        // A missing row means another delivery already claimed it.
        var stored = (await _bookmarks.FindManyAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct)
            .ConfigureAwait(false)).FirstOrDefault();
        if (stored is null) return (409, "bookmark_claimed");
        var claimed = await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct)
            .ConfigureAwait(false) > 0;
        if (!claimed) return (409, "bookmark_claimed");

        try
        {
            var response = await client.RunInstanceAsync(
                new RunWorkflowInstanceRequest { BookmarkId = bookmarkId, Input = input }, ct).ConfigureAwait(false);
            if (response.Status == WorkflowStatus.Finished && response.SubStatus == WorkflowSubStatus.Faulted)
                _logger.LogError("Brain cell instance {InstanceId} faulted on resume", state.Id);
        }
        catch
        {
            await _bookmarks.SaveAsync(stored, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return null;
    }

    private async Task<(IWorkflowClient? Client, WorkflowState? State, (int Status, string Code)? Error)> LoadOwnedAsync(
        string instanceId, string tenantId, string seatId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.Length > 128)
            return (null, null, (404, "unknown_instance"));

        IWorkflowClient client;
        WorkflowState state;
        try
        {
            client = await _runtime.CreateClientAsync(instanceId, ct).ConfigureAwait(false);
            state = await client.ExportStateAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null, (404, "unknown_instance"));
        }

        // Same 404 for "missing" and "someone else's": an instance id discloses nothing.
        // Note: pre-#588 instances did not stamp PropSeat; allow empty ownerSeat only for
        // backward compatibility with in-flight instances started before this upgrade (all new
        // runs stamp PropSeat at StartAsync and enforce exact seat equality).
        var ownerSeat = PropString(state, PropSeat);
        if (!string.Equals(PropString(state, PropTenant), tenantId, StringComparison.Ordinal)
            || !string.Equals(PropString(state, PropPool), _options.Pool.ToWire(), StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(ownerSeat) && !string.Equals(ownerSeat, seatId, StringComparison.Ordinal)))
            return (null, null, (404, "unknown_instance"));

        return (client, state, null);
    }

    private static bool TokenMatches(WorkflowState state, string token)
    {
        if (state.Status == WorkflowStatus.Finished)
            return string.Equals(token, TerminalToken(state), StringComparison.Ordinal);
        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        return directive?.BookmarkId is { } id && string.Equals(id, token, StringComparison.Ordinal);
    }

    private BrainCellResult<InternalCellDirectiveResponse> Envelope(
        WorkflowState state, string bookmarkToken, InternalCellDecision decision)
        => BrainCellResult<InternalCellDirectiveResponse>.Success(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = state.Id,
            BookmarkToken = bookmarkToken,
            WorkflowVersion = WorkflowVersionOf(state),
            PackVersion = PackVersionOf(state),
            Decision = decision,
        });

    private BrainCellResult<InternalCellDirectiveResponse> Faulted(WorkflowState state)
    {
        _logger.LogError(
            "Brain cell instance {InstanceId} is in no answerable state ({Status}/{SubStatus}, {Incidents} incidents)",
            state.Id, state.Status, state.SubStatus, state.Incidents.Count);
        return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "instance_faulted");
    }

    /// <summary>A finished instance has no bookmark; its token is a fixed, non-empty marker.</summary>
    public static string TerminalToken(WorkflowState state) => "done:" + state.Id;

    /// <summary>Pinned at start; a child carries its parent's.</summary>
    private static string WorkflowVersionOf(WorkflowState state)
        => PropString(state, PropWorkflowVersion) is { Length: > 0 } pinned
            ? pinned
            : $"{state.DefinitionId}@{state.DefinitionVersion}";

    private string PackVersionOf(WorkflowState state)
        => PropString(state, PropPackVersion) is { Length: > 0 } pinned ? pinned : _options.PackVersion;

    private static HaltCode ParseHaltCode(string? code) => code switch
    {
        "run_expired" => HaltCode.RunExpired,
        "wait_expired" => HaltCode.WaitExpired,
        "policy_violation" => HaltCode.PolicyViolation,
        _ => HaltCode.StepBudgetExhausted,
    };

    private static HumanWaitKind ParseWaitKind(string? kind) => kind switch
    {
        "plan_decision" => HumanWaitKind.PlanDecision,
        "action_approval" => HumanWaitKind.ActionApproval,
        "escalation" => HumanWaitKind.Escalation,
        _ => HumanWaitKind.Question,
    };

    private static AnsweredBy? ParseAnsweredBy(string? raw) => raw switch
    {
        "auto" => AnsweredBy.Auto,
        "user" => AnsweredBy.User,
        _ => null,
    };

    private static (BrainRole, ModelTier) StepRoleTier(string stepJson)
    {
        var step = BrainCellWire.Deserialize<InternalStep>(stepJson);
        return (step.Role, step.RecommendedTier);
    }

    /// <summary>The root instance this tenant already started in this pool for <paramref name="runId"/>, if any.</summary>
    private async Task<Elsa.Workflows.Management.Entities.WorkflowInstance?> FindRunRootAsync(
        string tenantId, string runId, CancellationToken ct)
    {
        var candidates = await _instances.FindManyAsync(new WorkflowInstanceFilter { CorrelationId = runId }, ct)
            .ConfigureAwait(false);
        return candidates.FirstOrDefault(i =>
            string.IsNullOrEmpty(i.ParentWorkflowInstanceId)
            && string.Equals(PropString(i.WorkflowState, PropTenant), tenantId, StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropPool), _options.Pool.ToWire(), StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropRunId), runId, StringComparison.Ordinal));
    }

    private static object? Prop(WorkflowState state, string key)
        => state.Properties.TryGetValue(key, out var v) ? v : null;

    private static string? PropString(WorkflowState state, string key) => Prop(state, key) switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        var other => other.ToString(),
    };

    /// <summary><c>tamma_brain_protocol::limits</c> bounds (the gateway checks them too).</summary>
    private static bool IsValidIssue(IssueContext issue)
        => !string.IsNullOrWhiteSpace(issue.Title)
           && issue.Title.Length <= 256
           && (issue.Summary?.Length ?? 0) <= 4_000
           && (issue.Labels?.Count ?? 0) <= 16
           && (issue.Labels ?? new()).All(l => l is not null && l.Length <= 64)
           && (issue.Language?.Length ?? 0) <= 64;
}
