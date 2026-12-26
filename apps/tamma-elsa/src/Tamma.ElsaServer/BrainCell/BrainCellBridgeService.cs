using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using Medallion.Threading;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A bridge result: a value, or a status code + log-safe error code.</summary>
public sealed record BrainCellResult<T>(
    T? Value, int StatusCode, string? Error,
    int? RequiredEngine = null, string? Reason = null,
    bool? Repeated = null, string? StartDevice = null,
    string? RunId = null)
{
    public bool Ok => Value is not null;
    public static BrainCellResult<T> Success(T value) => new(value, 200, null);
    public static BrainCellResult<T> Fail(int status, string error) => new(default, status, error);
    public static BrainCellResult<T> RunAlreadyAdvanced(string? startDevice)
        => new(default, 409, "run_already_advanced", Repeated: true, StartDevice: startDevice);
    public static BrainCellResult<T> RunOwnedByOtherDevice(string runId)
        => new(default, 409, "run_owned_by_other_device", RunId: runId);

    /// <summary>409 <c>needs_newer_cell</c>: the run or flow needs cell engine <paramref name="requiredEngine"/> or later.</summary>
    public static BrainCellResult<T> NeedsNewerCell(int requiredEngine) => new(default, 409, "needs_newer_cell", requiredEngine);

    /// <summary>503 <c>flow_unavailable</c>: this cell has no valid version of the flow (<see cref="BrainFlowReasons"/> says why).</summary>
    public static BrainCellResult<T> FlowUnavailable(string reason) => new(default, 503, "flow_unavailable", Reason: reason);

    /// <summary>
    /// 409 <c>run_unreadable</c>: what the run waits for (its step, its wait or its directive) cannot be read by this cell,
    /// written by a newer engine before a rollback or a corrupt row. Nothing was changed; a cell that reads it can go on.
    /// </summary>
    public static BrainCellResult<T> RunUnreadable(UnreadableReason reason)
        => new(default, 409, "run_unreadable", Reason: reason == UnreadableReason.NotDecodable ? "not_decodable" : "not_readable");

    /// <summary>503 <c>subflow_unavailable</c>: the same, for a flow that the flow runs.</summary>
    public static BrainCellResult<T> SubFlowUnavailable(string reason) => new(default, 503, "subflow_unavailable", Reason: reason);
}

/// <summary>
/// Minimal seam for checking whether a seat currently has an active erasure mark (wired to the
/// pool erasure store once merged). Kept separate from <see cref="IBrainCellSeatLock"/>.
/// </summary>
public interface IBrainCellSeatEraseMark
{
    Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct);
}

/// <summary>The operations a tamma-brain cell serves (<c>/internal/brain/v1/*</c>).</summary>
public interface IBrainCellBridgeService
{
    Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> StartOnceAsync(InternalCellStartRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest request, CancellationToken ct);
    Task<BrainCellResult<RunEventsResponse>> EventsAsync(InternalCellEventsRequest request, CancellationToken ct);
    Task<BrainCellResult<EvaluateResponse>> EvaluateAsync(InternalCellEvaluateRequest request, CancellationToken ct);
    Task<BrainCellResult<OrcDecideResponse>> OrcDecideAsync(InternalCellOrcRequest request, CancellationToken ct);
    Task<BrainCellResult<WorkflowCatalogResponse>> CatalogAsync(InternalCellCatalogRequest request, CancellationToken ct);
    Task<BrainCellResult<ActiveRunsResponse>> ActiveAsync(InternalCellActiveRequest request, CancellationToken ct);
    Task<BrainCellResult<OpenRunsResponse>> OpenRunsAsync(InternalCellOpenRunsRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(InternalCellCancelRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellTriggerDecision>> FireTriggerAsync(InternalCellFireTriggerRequest request, CancellationToken ct);
    Task<BrainCellResult<PendingTriggersResponse>> PendingTriggersAsync(InternalCellPendingTriggersRequest request, CancellationToken ct);
    Task<BrainCellResult<InternalCellDirectiveResponse>> InterveneAsync(InternalCellInterveneRequest request, CancellationToken ct);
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
    public const string PropTenant = Tamma.Activities.Core.EventPersistenceMiddleware.BrainCellTenantProperty;
    public const string PropSeat = "Tamma:BrainCell:SeatId";
    public const string PropPool = "Tamma:BrainCell:Pool";
    public const string PropRunId = "Tamma:BrainCell:RunId";
    public const string PropWorkflowId = "Tamma:BrainCell:WorkflowId";
    public const string PropWorkflowVersion = "Tamma:BrainCell:WorkflowVersion";
    public const string PropPackVersion = "Tamma:BrainCell:PackVersion";
    public const string PropParentInstance = "Tamma:BrainCell:ParentInstanceId";
    public const string PropIssueJson = "Tamma:BrainCell:IssueJson";
    public const string PropProtocolVersion = "Tamma:BrainCell:ProtocolVersion";
    public const string PropRunContext = "Tamma:BrainCell:RunContext";

    /// <summary>The cell engine API version the run's flow version needs (<see cref="BrainEngine.ApiVersion"/>).</summary>
    public const string PropRequiresEngine = "Tamma:BrainCell:RequiresEngine";

    /// <summary>SHA-256 of the definition file the run started on.</summary>
    public const string PropFlowSha256 = "Tamma:BrainCell:FlowSha256";

    /// <summary>
    /// "true" when the version the run started on declares a catalog spec, so <see cref="CatalogFlowPolicy"/>
    /// drives it whatever its id. An older version of the same id keeps its own C# policy.
    /// </summary>
    public const string PropCatalogFlow = "Tamma:BrainCell:CatalogFlow";

    /// <summary>Sub-flow versions resolved at start from the flow's pinned ranges: <c>{ id: { version, definition_version_id, requires_engine, sha256 } }</c>.</summary>
    public const string PropSubflows = "Tamma:BrainCell:Subflows";

    /// <summary>"true" when the client declared <c>file_issue</c>; fan-out children inherit it.</summary>
    public const string PropFileIssue = "Tamma:BrainCell:FileIssue";
    /// <summary>"true" when the flow, or a pinned child flow, has a <c>for_each</c> stage with a step of its own: only a client that knows it gets the run's steps.</summary>
    public const string PropForEach = "Tamma:BrainCell:ForEach";
    /// <summary>Set once a person refused a push, a pull request or a merge in this run or below it (<see cref="CatalogFlowPolicy.RefusalOf"/>).</summary>
    public const string PropDeliveryRefused = "Tamma:BrainCell:DeliveryRefused";
    /// <summary>"true" when the flow, or a pinned child flow, has calls, text to fill or questions that only a newer client knows.</summary>
    public const string PropCallsAndFill = "Tamma:BrainCell:CallsAndFill";
    /// <summary>"true" when the flow, or a pinned child flow, has a review with <c>seats</c>: only a client that knows them gets the run's steps.</summary>
    public const string PropSeats = "Tamma:BrainCell:Seats";
    /// <summary>"true" when the flow, or a pinned child flow, has a stage that runs a flow per target.</summary>
    public const string PropForEachFlows = "Tamma:BrainCell:ForEachFlows";
    /// <summary>The prompts that the flow and its pinned child flows name, each with the hash of its text at start: <c>{ "role/action": sha256 }</c>.</summary>
    public const string PropPrompts = "Tamma:BrainCell:Prompts";
    /// <summary>"true" when the flow, or a pinned child flow, has a call that only a client with <c>data_calls</c> can make.</summary>
    public const string PropDataCalls = "Tamma:BrainCell:DataCalls";
    /// <summary>"true" when the flow, or a pinned child flow, publishes a release.</summary>
    public const string PropReleasePublish = "Tamma:BrainCell:ReleasePublish";
    /// <summary>"true" when the flow, or a pinned child flow, has a <c>read_only</c> stage: only a client that keeps to it gets the run's steps.</summary>
    public const string PropReadOnlySteps = "Tamma:BrainCell:ReadOnlySteps";
    /// <summary>"true" when the flow, or a pinned child flow, merges a pull request on the code host or waits for the checks of one.</summary>
    public const string PropPrDelivery = "Tamma:BrainCell:PrDelivery";
    /// <summary>"true" when the flow, or a pinned child flow, takes a preview environment down.</summary>
    public const string PropPreviewTeardown = "Tamma:BrainCell:PreviewTeardown";
    /// <summary>"true" when the flow, or a pinned child flow, is requirements without a limit on question rounds.</summary>
    public const string PropRequirementsSettledBy = "Tamma:BrainCell:RequirementsSettledBy";
    /// <summary>
    /// The capabilities of the shared flows of the client, and of the calls with one of their own, that the flow or a pinned
    /// child flow has, with a space between. Not set without one. The stored name is from engine 19.
    /// </summary>
    public const string PropCallCapabilities = "Tamma:BrainCell:LocalFlows";
    /// <summary>Set when the client declared any capability at start (Desktop v0.1.68+ always sends <c>answered_by</c>; only v0.1.60–v0.1.65 <c>desktop-requirements</c> sent neither).</summary>
    public const string PropClientDeclaredCapabilities = "Tamma:BrainCell:ClientDeclaredCapabilities";
    /// <summary>Set when the client declared <see cref="BrainCellCapabilities.MarkedAnswers"/>.</summary>
    public const string PropMarkedAnswers = "Tamma:BrainCell:MarkedAnswers";
    /// <summary>Set on runs started with #910 rules: automatic retries keep counts and same-result rules apply across all coded flows. Absent on old runs; <c>"false"</c> on children of old parents.</summary>
    public const string PropKeepCountsOnAutoRetry = DesktopStepMailbox.KeepCountsOnAutoRetryProperty;
    /// <summary>Set to <c>"true"</c> at start when the client declared <see cref="BrainCellCapabilities.TemporaryErrorRetry"/> on an engine-27 cell; inherited across the whole tree and never enabled retroactively on existing runs.</summary>
    public const string PropTemporaryErrorRetryEligible = "Tamma:BrainCell:TempRetryEligible";
    /// <summary>Set when the client declared <see cref="BrainCellCapabilities.ApprovalChanges"/> and the run, or one below it, asks for approvals. Fixed for the run.</summary>
    public const string PropApprovalChanges = "Tamma:BrainCell:ApprovalChanges";
    /// <summary><c>"true"</c> while the client can dispute refusals; <c>"false"</c> once it stopped declaring it.</summary>
    public const string PropRefusalDispute = "Tamma:BrainCell:RefusalDispute";
    /// <summary>
    /// <c>true</c> when the client can run the flows a disputed refusal starts (<see cref="BrainCellCapabilities.RefusalFlows"/>) and
    /// has what they need; <c>false</c> once it said no longer. On a child also only while another level fits below it.
    /// </summary>
    public const string PropRefusalFlows = "Tamma:BrainCell:RefusalFlows";
    /// <summary>Set on a catalog run when a person's choice ended it directly.</summary>
    public const string PropEndedByPerson = "Tamma:BrainCell:EndedByPerson";
    /// <summary>Set on a catalog run once a person answered a question in it.</summary>
    public const string PropAnsweredByPerson = "Tamma:BrainCell:AnsweredByPerson";

    /// <summary>The flows a run a client started may offer at its end, each with the version pinned at start: <c>{ id: version }</c>.</summary>
    public const string PropNextFlows = "Tamma:BrainCell:NextFlows";
    /// <summary><c>true</c> or <c>false</c>, fixed at start: the flow, or one it starts, can change something outside the run's worktree.</summary>
    public const string PropDeliversChanges = "Tamma:BrainCell:DeliversChanges";
    /// <summary>Set when the run started as protocol v3 with <c>full_v3</c> granted (intervene needs it).</summary>
    public const string PropFullV3 = "Tamma:BrainCell:FullV3";

    /// <summary>Set on a child a <c>sub_flow</c> stage started: its level (the run a client started is 1).</summary>
    public const string PropDepth = "Tamma:BrainCell:Depth";

    /// <summary>The level of a child a coded flow started. Apart from <see cref="PropDepth"/>, which marks a run of the catalog engine.</summary>
    public const string PropLevel = "Tamma:BrainCell:Level";

    /// <inheritdoc cref="DesktopStepMailbox.AnsweredAtProperty"/>
    public const string PropAnsweredAt = DesktopStepMailbox.AnsweredAtProperty;

    /// <summary>
    /// Until when a run of any flow may wait without a sign of life; null when it is at no such wait. This is the one place
    /// that decides how long the sweeps spare a run: a wait for a person without a deadline, or for a pull request's
    /// checks without one, or a step that waits for a person on the computer, for as long as it takes (<see cref="DateTimeOffset.MaxValue"/>), so only the answer, the
    /// receipt or a cancel ends it; a wait for checks with <c>deadline_minutes</c> until that long after its step was sent.
    /// </summary>
    internal static DateTimeOffset? OpenWaitEndsAt(WorkflowState state)
    {
        if (state.Status != WorkflowStatus.Running
            || DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty)) is not { } directive) return null;
        if (directive is { Kind: DesktopDirectiveKinds.AwaitHuman, ExpiresAtMs: null }) return DateTimeOffset.MaxValue;
        if (directive is { Kind: DesktopDirectiveKinds.RetryWait })
            return directive.RetryAtMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(directive.RetryAtMs.Value) : DateTimeOffset.MaxValue;
        if (StepWaitsSince(state, directive) is not null) return DateTimeOffset.MaxValue;
        if (ChecksWaitOf(directive) is not { } wait) return null;
        return wait.DeadlineMinutes is { } minutes && directive.SentAtMs is { } sent
            ? DateTimeOffset.FromUnixTimeMilliseconds(sent).AddMinutes(minutes) : DateTimeOffset.MaxValue;
    }

    /// <summary>Since when the step the run is at waits for a person on the computer, as its client reported; null when it does not.</summary>
    private static long? StepWaitsSince(WorkflowState state, DesktopStepDirective? directive)
        => directive is { Kind: DesktopDirectiveKinds.Execute, BookmarkId: { } bookmark }
           && PropString(state, DesktopStepMailbox.StepWaitProperty)?.Split('|') is [var at, var since] && at == bookmark
           && long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? ms : null;

    /// <summary>
    /// Notes what the client says about its step. Safe to repeat: the first time counts. When the wait ends, both the
    /// deadline of a quiet run and retention count again from now. A lost report of that does no harm, the receipt ends it too.
    /// </summary>
    private async Task<WorkflowState> NoteStepWaitAsync(IWorkflowClient client, WorkflowState state, DesktopStepDirective directive, bool waits, CancellationToken ct)
    {
        if (StepWaitsSince(state, directive) is not null == waits) return state;
        // An import keeps the time the state has, and the sweeps read that.
        state.UpdatedAt = _time.GetUtcNow();
        var now = state.UpdatedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (waits) state.Properties[DesktopStepMailbox.StepWaitProperty] = $"{directive.BookmarkId}|{now}";
        else
        {
            state.Properties.Remove(DesktopStepMailbox.StepWaitProperty);
            state.Properties[PropAnsweredAt] = now;
        }
        await client.ImportStateAsync(state, ct).ConfigureAwait(false);
        return state;
    }

    /// <summary>The run is at a wait of <see cref="OpenWaitEndsAt"/>.</summary>
    /// <param name="idleBefore">Of a sweep: a wait that ended before this no longer counts, so the sweep's window starts at the end of the wait.</param>
    internal static bool IsOpenEndedWait(WorkflowState state, DateTimeOffset? idleBefore = null)
        => OpenWaitEndsAt(state) is { } end && !(end < idleBefore);

    private sealed record ChecksWait(int? DeadlineMinutes);

    private static bool IsWaitingForChecks(DesktopStepDirective directive) => ChecksWaitOf(directive) is not null;

    /// <summary>The step's wait for checks; null when it has none. Reads only what it needs: a sweep also meets steps of a newer cell, which this one may not understand.</summary>
    private static ChecksWait? ChecksWaitOf(DesktopStepDirective directive)
    {
        if (directive is not { Kind: DesktopDirectiveKinds.Execute, StepJson: { } step } || !step.Contains(CatalogCalls.PrChecksWait, StringComparison.Ordinal)) return null;
        using var doc = JsonDocument.Parse(step);
        if (!doc.RootElement.TryGetProperty("exact_calls", out var calls)) return null;
        foreach (var call in calls.EnumerateArray())
        {
            if (!call.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String || action.GetString() != CatalogCalls.PrChecksWait) continue;
            return new ChecksWait(call.TryGetProperty("params", out var given) && given.TryGetProperty(CatalogCalls.DeadlineMinutes, out var minutes) && minutes.TryGetInt32(out var n) ? n : null);
        }
        return null;
    }

    internal static DateTimeOffset? AnsweredAtOf(WorkflowState state)
        => long.TryParse(PropString(state, PropAnsweredAt), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>The level of the run with these properties.</summary>
    public static int DepthOf(IDictionary<string, object> properties)
        => (properties.TryGetValue(PropDepth, out var raw) || properties.TryGetValue(PropLevel, out raw))
           && int.TryParse(DesktopStepMailbox.ExtractString(raw), NumberStyles.None, CultureInfo.InvariantCulture, out var depth)
            ? depth
            : 1;

    /// <summary>Most runs <c>/workflows/active</c> returns.</summary>
    public const int MaxActiveRuns = 50;

    /// <summary>Most runs <c>/workflows/open</c> returns.</summary>
    public const int MaxOpenRuns = 100;

    /// <summary>Brain workflow id → Elsa definition id, for workflows a client may start.</summary>
    public static readonly IReadOnlyDictionary<string, string> RootWorkflows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [DesktopCyclePolicy.RootWorkflowId] = DesktopCyclePolicy.RootWorkflowId,
        [DesktopTriagePolicy.WorkflowId] = DesktopTriagePolicy.WorkflowId,
        [DesktopRequirementsPolicy.WorkflowId] = DesktopRequirementsPolicy.WorkflowId,
        [DesktopCodingPolicy.WorkflowId] = DesktopCodingPolicy.WorkflowId,
        [DesktopDebugPolicy.WorkflowId] = DesktopDebugPolicy.WorkflowId,
        [RepoGitPolicy.GitCommitPushId] = RepoGitPolicy.GitCommitPushId,
        [RepoGitPolicy.RepoHygieneId] = RepoGitPolicy.RepoHygieneId,
    };

    /// <summary>Roots a cell in the Desktop pool serves and any other pool refuses.</summary>
    public static readonly IReadOnlySet<string> DesktopOnlyRoots = new HashSet<string>(StringComparer.Ordinal)
    {
        DesktopRequirementsPolicy.WorkflowId,
        DesktopCodingPolicy.WorkflowId,
        DesktopDebugPolicy.WorkflowId,
    };

    /// <summary>Roots that keep the request on the computer: the cell never stores the text of an answer to their waits.</summary>
    public static readonly IReadOnlySet<string> RequestOnDeviceRoots = new HashSet<string>(StringComparer.Ordinal)
    {
        DesktopTriagePolicy.WorkflowId,
        DesktopRequirementsPolicy.WorkflowId,
        DesktopDebugPolicy.WorkflowId,
    };

    /// <summary>Brain workflow id → Elsa definition id, for workflows only a fan-out may start.</summary>
    public static readonly IReadOnlyDictionary<string, string> ChildWorkflows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [DesktopCyclePolicy.ChildWorkflowId] = DesktopCyclePolicy.ChildWorkflowId,
        [DesktopCodingPolicy.WorkflowId] = DesktopCodingPolicy.WorkflowId,
    };

    public const string SeatErasedError = "invalid_caller";

    private readonly IWorkflowRuntime _runtime;
    private readonly IBookmarkStore _bookmarks;
    private readonly IWorkflowInstanceStore _instances;
    private readonly BrainCellOptions _options;
    private readonly BrainCellInstanceLocks _locks;
    private readonly ILogger<ElsaBrainCellBridgeService> _logger;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly TimeSpan _lockTimeout;
    private readonly TimeProvider _time;
    private readonly IWorkflowDefinitionStore _definitions;
    private readonly BrainFlowStoreState _flowStore;
    private readonly TammaApiClient? _events;
    private readonly ICellCapabilityPolicy? _capabilities;
    private readonly BrainPrompts? _prompts;
    private readonly IRunClaimFence? _runClaimFence;
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly IWorkflowStartLedger? _startLedger;
    private readonly IBrainCellSeatLock? _seatLock;
    private readonly IBrainCellSeatEraseMark? _seatEraseMark;

    public ElsaBrainCellBridgeService(
        IWorkflowRuntime runtime,
        IBookmarkStore bookmarks,
        IWorkflowInstanceStore instances,
        IWorkflowDefinitionStore definitions,
        BrainFlowStoreState flowStore,
        BrainCellOptions options,
        BrainCellInstanceLocks locks,
        ILogger<ElsaBrainCellBridgeService> logger,
        IDistributedLockProvider? distributedLocks = null,
        Microsoft.Extensions.Options.IOptions<Elsa.Common.DistributedHosting.DistributedLockingOptions>? lockingOptions = null,
        TimeProvider? time = null,
        TammaApiClient? events = null,
        ICellCapabilityPolicy? capabilities = null,
        BrainPrompts? prompts = null,
        IRunClaimFence? runClaimFence = null,
        IWorkflowScheduler? workflowScheduler = null,
        IWorkflowStartLedger? startLedger = null,
        IBrainCellSeatLock? seatLock = null,
        IBrainCellSeatEraseMark? seatEraseMark = null)
    {
        _events = events;
        _prompts = prompts;
        _capabilities = capabilities;
        _runClaimFence = runClaimFence;
        _workflowScheduler = workflowScheduler;
        _startLedger = startLedger;
        _seatLock = seatLock;
        _seatEraseMark = seatEraseMark;
        _flowStore = flowStore;
        _time = time ?? TimeProvider.System;
        _definitions = definitions;
        // Unwrap DistributedLockingWorkflowRuntime: the bridge explicitly acquires
        // `workflow-instance:{id}` around every mutating operation and executes against the raw
        // runtime directly, so no ambient/AsyncLocal re-entrancy state is ever needed or leaked
        // into DelayFor timers scheduled during a run. Inherit the decorator's lock providers
        // so the bridge and DelayFor timers always serialize on the exact same lock.
        var wrappedRuntime = runtime as DistributedLockingWorkflowRuntime;
        _runtime = wrappedRuntime is not null ? wrappedRuntime.Inner : runtime;
        _bookmarks = bookmarks;
        _instances = instances;
        _options = options;
        _locks = wrappedRuntime?.LocalLocks ?? locks;
        _logger = logger;
        _distributedLocks = wrappedRuntime is not null ? wrappedRuntime.DistributedLocks : distributedLocks;
        _lockTimeout = lockingOptions?.Value.LockAcquisitionTimeout is { } t && t > TimeSpan.Zero
            ? t
            : runtime is DistributedLockingWorkflowRuntime w
                ? w.LockTimeout
                : WorkflowInstanceLock.DefaultTimeout;
    }

    private Task<T> WithLockAsync<T>(string lockName, CancellationToken ct, Func<Task<T>> action)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, lockName, _lockTimeout, ct, action, _runClaimFence);

    private Task<T> WithInstanceLockAsync<T>(string instanceId, CancellationToken ct, Func<Task<T>> action, bool createClaimIfMissing = false)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId), _lockTimeout, ct, action, _runClaimFence, createClaimIfMissing);

    private Task<T> WithInstanceLockAsync<T>(string instanceId, CancellationToken ct, Func<CancellationToken, Task<T>> action, bool createClaimIfMissing = false)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId), _lockTimeout, ct, action, _runClaimFence, createClaimIfMissing);

    private Task WithInstanceLockAsync(string instanceId, CancellationToken ct, Func<Task> action)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId), _lockTimeout, ct, action, _runClaimFence);

    /// <summary>
    /// Runs an endpoint action under <c>workflow-instance:{id}</c> with durable claim fencing and
    /// lock-loss cancellation. A lost lock, fenced-out write, or lock-wait timeout answers with the
    /// existing retryable <c>503 instance_unavailable</c>.
    /// </summary>
    private async Task<BrainCellResult<T>> WithInstanceLockResultAsync<T>(
        string instanceId, CancellationToken ct, Func<CancellationToken, Task<BrainCellResult<T>>> action, bool createClaimIfMissing = false)
    {
        try
        {
            return await WorkflowInstanceLock.RunAsync(
                _distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId),
                _lockTimeout, ct, action, _runClaimFence, createClaimIfMissing).ConfigureAwait(false);
        }
        catch (RunClaimLostException ex)
        {
            _logger.LogWarning(
                "Brain cell lost durable claim for instance {InstanceId} (gen {Expected} -> {Actual}); returning 503",
                ex.InstanceId, ex.ExpectedGeneration, ex.ActualGeneration);
            return BrainCellResult<T>.Fail(503, "instance_unavailable");
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Brain cell timed out waiting for lock on instance {InstanceId}; returning 503", instanceId);
            return BrainCellResult<T>.Fail(503, "instance_unavailable");
        }
    }

    private static readonly TimeSpan SeatLockTimeout = TimeSpan.FromSeconds(2);

    private async Task<BrainCellResult<T>> WithStartLockResultAsync<T>(
        string tenantId, string runId, CancellationToken ct, Func<CancellationToken, Task<BrainCellResult<T>>> action)
    {
        try
        {
            return await WorkflowInstanceLock.RunAsync(
                _distributedLocks, _locks, StartLockKey(tenantId, runId),
                _lockTimeout, ct, action, claimFence: null).ConfigureAwait(false);
        }
        catch (RunClaimLostException)
        {
            return BrainCellResult<T>.Fail(503, "instance_unavailable");
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Brain cell timed out waiting for start lock on run {RunId}; returning 503", runId);
            return BrainCellResult<T>.Fail(503, "instance_unavailable");
        }
    }

    /// <summary>Deterministic root instance id derived from (pool, tenant, run_id).</summary>
    internal static string RootInstanceId(CellPool pool, string tenantId, string runId)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"root:{pool.ToWire()}:{tenantId.Length}:{tenantId}:{runId}")))[..32].ToLowerInvariant();

    /// <summary>Canonical start lock key scoping root creation per (tenant, run_id).</summary>
    internal static string StartLockKey(string tenantId, string runId)
        => $"tamma:brain-cell:start:{tenantId}:{runId}";

    /// <summary>True when a running instance has no stored directive property at all.</summary>
    internal static bool IsHalfMade(WorkflowState state)
        => state.Status == WorkflowStatus.Running
           && (!state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
               || raw is null
               || string.IsNullOrWhiteSpace(DesktopStepMailbox.ExtractString(raw)));

    internal static bool IsBrainCellRun(WorkflowState state)
        => PropString(state, PropTenant) is { Length: > 0 }
           || PropString(state, PropPool) is { Length: > 0 };

    internal static bool IsBrainCellRoot(WorkflowState state)
        => IsBrainCellRun(state) && string.IsNullOrEmpty(PropString(state, PropParentInstance));

    private static bool IsUniqueViolation(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
                return true;
        }
        return false;
    }

    /// <summary>
    /// Marks start ledger records ended with one retry so a transient ledger error never blocks
    /// a cancel or run completion.
    /// </summary>
    internal static async Task TryMarkEndedBestEffortAsync(
        IWorkflowStartLedger? startLedger, IReadOnlyCollection<string> instanceIds, ILogger? logger, CancellationToken ct)
    {
        if (startLedger is null || instanceIds.Count == 0) return;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await startLedger.MarkEndedByInstanceIdsAsync(instanceIds, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 1)
                {
                    try { await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                logger?.LogWarning(
                    "Brain cell start ledger could not mark {Count} instance(s) ended ({Error}); keeping run outcome.",
                    instanceIds.Count, ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Adopts a pre-ledger Brain root or marks its existing ledger record ended with one retry,
    /// without failing normal completion.
    /// </summary>
    internal static async Task TryAdoptOrMarkEndedBestEffortAsync(
        IWorkflowStartLedger? startLedger, WorkflowState state, ILogger? logger, CancellationToken ct,
        DateTimeOffset? createdAt = null, string? definitionVersionId = null)
    {
        if (startLedger is null || !IsBrainCellRoot(state)) return;
        var pool = PropString(state, PropPool);
        var tenant = PropString(state, PropTenant);
        var runId = PropString(state, PropRunId) ?? state.CorrelationId;
        var seat = PropString(state, PropSeat) ?? string.Empty;
        if (string.IsNullOrEmpty(pool) || string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(runId))
        {
            await TryMarkEndedBestEffortAsync(startLedger, new[] { state.Id }, logger, ct).ConfigureAwait(false);
            return;
        }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await startLedger.AdoptOrMarkEndedAsync(
                    pool, tenant, runId, seat, state.Id,
                    createdAt ?? DateTimeOffset.UtcNow, definitionVersionId, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 1)
                {
                    try { await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                logger?.LogWarning(
                    "Brain cell start ledger could not mark root {InstanceId} ended ({Error}); keeping run outcome.",
                    state.Id, ex.GetType().Name);
            }
        }
    }

    private Task MarkRootEndedIfFinishedAsync(WorkflowState state, CancellationToken ct)
        => state.Status == WorkflowStatus.Finished && IsBrainCellRoot(state)
            ? TryAdoptOrMarkEndedBestEffortAsync(_startLedger, state, _logger, ct)
            : Task.CompletedTask;

    internal static List<string> NormalizeCapabilities(IEnumerable<string>? capabilities)
        => capabilities is null
            ? new List<string>()
            : capabilities
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    internal static List<string> ExtractCapabilitiesFromState(WorkflowState state)
    {
        var caps = new List<string>();
        void Add(string cap)
        {
            if (!caps.Contains(cap, StringComparer.OrdinalIgnoreCase))
                caps.Add(cap);
        }
        if (PropString(state, PropForEach) is not null) Add(BrainCellCapabilities.ForEach);
        if (PropString(state, PropCallsAndFill) is not null) Add(BrainCellCapabilities.CallsAndFill);
        if (PropString(state, PropSeats) is not null) Add(BrainCellCapabilities.Seats);
        if (PropString(state, PropForEachFlows) is not null) Add(BrainCellCapabilities.ForEachFlows);
        if (PropString(state, PropPrompts) is not null) Add(BrainCellCapabilities.StagePrompts);
        if (PropString(state, PropDataCalls) is not null) Add(BrainCellCapabilities.DataCalls);
        if (PropString(state, PropReleasePublish) is not null) Add(BrainCellCapabilities.ReleasePublish);
        if (PropString(state, PropReadOnlySteps) is not null) Add(BrainCellCapabilities.ReadOnlySteps);
        if (PropString(state, PropPrDelivery) is not null) Add(BrainCellCapabilities.PrDelivery);
        if (PropString(state, PropPreviewTeardown) is not null) Add(BrainCellCapabilities.PreviewTeardown);
        if (PropString(state, PropRequirementsSettledBy) is not null) Add(BrainCellCapabilities.RequirementsSettledBy);
        if (PropString(state, PropCallCapabilities) is { Length: > 0 } rawCalls)
            foreach (var c in rawCalls.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Add(c);
        if (PropString(state, PropTemporaryErrorRetryEligible) == "true") Add(BrainCellCapabilities.TemporaryErrorRetry);
        if (PropString(state, PropApprovalChanges) == "true") Add(BrainCellCapabilities.ApprovalChanges);
        if (PropString(state, PropFullV3) == "true") Add(BrainCellCapabilities.FullV3);
        if (PropString(state, PropFileIssue) == "true") Add(BrainCellCapabilities.FileIssue);
        if (PropString(state, PropRefusalDispute) == "true") Add(BrainCellCapabilities.RefusalDispute);
        if (PropString(state, PropRefusalFlows) == "true") Add(BrainCellCapabilities.RefusalFlows);
        if (PropString(state, PropMarkedAnswers) == "true") Add(BrainCellCapabilities.MarkedAnswers);
        return caps;
    }

    /// <summary>
    /// Single place attaching replay and ownership metadata (<c>repeated</c>, <c>start_device</c>,
    /// <c>capabilities</c>, <c>protocol_version</c>, <c>owner_since</c>) to every authorized
    /// START-once / hashed START answer.
    /// </summary>
    private static BrainCellResult<InternalCellDirectiveResponse> WithReplayMetadata(
        BrainCellResult<InternalCellDirectiveResponse> result,
        bool hasStartHash,
        bool repeated,
        string? startDevice,
        IReadOnlyList<string>? capabilities = null,
        string? protocolVersion = null,
        long? ownerSince = null,
        WorkflowState? state = null)
    {
        if (!hasStartHash) return result;
        if (result.Ok)
        {
            result.Value!.Repeated = repeated;
            result.Value.StartDevice = startDevice;
            result.Value.Capabilities = capabilities is not null
                ? capabilities.ToList()
                : state is not null ? ExtractCapabilitiesFromState(state) : new List<string>();
            result.Value.ProtocolVersion = protocolVersion
                ?? (state is not null ? PropString(state, PropProtocolVersion) : null)
                ?? BrainCellProtocolVersion.V1;
            result.Value.OwnerSince = ownerSince ?? 0;
            return result;
        }
        if (result.StatusCode == 409
            && result.Error is "start_request_mismatch" or "instance_finished" or "run_already_advanced")
        {
            return result with { Repeated = repeated, StartDevice = startDevice };
        }
        return result;
    }

    /// <summary>
    /// Classifies a known start record in order:
    /// (1) seat -> <c>409 run_id_conflict</c> (no replay metadata);
    /// (2) hash -> <c>409 start_request_mismatch</c>;
    /// (3) ended -> <c>409 instance_finished</c>.
    /// Device ownership is checked under the instance lock after verifying the instance is still live.
    /// </summary>
    private static BrainCellResult<InternalCellDirectiveResponse>? ClassifyKnownRecord(
        StartLedgerRecord record,
        InternalCellStartRequest request,
        bool hasStartHash)
    {
        // Step 1 (seat): another seat or empty seat gets 409 run_id_conflict with no replay metadata.
        if (string.IsNullOrEmpty(record.SeatId)
            || !string.Equals(record.SeatId, request.Caller.SeatId, StringComparison.Ordinal))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_id_conflict");

        if (!hasStartHash)
            return null;

        // Step 2 (hash): compare start_hash only when a hash is stored (adopted records have StartHash = null).
        if (record.StartHash is not null
            && !string.Equals(record.StartHash, request.StartHash, StringComparison.Ordinal))
        {
            return WithReplayMetadata(
                BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "start_request_mismatch"),
                hasStartHash: true, repeated: true, record.StartDevice);
        }

        // Step 3 (ended): ended -> 409 instance_finished.
        if (record.State == StartLedgerState.Ended)
        {
            return WithReplayMetadata(
                BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                hasStartHash: true, repeated: true, record.StartDevice);
        }

        return null;
    }

    /// <summary>
    /// Checks device ownership: another device tag than the record gets 409 <c>run_owned_by_other_device</c>
    /// with <c>run_id</c> and no directive, except when the record is still <c>creating</c> (nothing handed out yet).
    /// </summary>
    private static BrainCellResult<InternalCellDirectiveResponse>? CheckDeviceOwnership(
        StartLedgerRecord record,
        InternalCellStartRequest request,
        bool enforceDeviceOwner)
    {
        if (!enforceDeviceOwner) return null;
        if (record.State == StartLedgerState.Creating) return null;
        if (string.IsNullOrEmpty(record.StartDevice)) return null;
        if (!string.Equals(record.StartDevice, request.StartDevice, StringComparison.Ordinal))
            return BrainCellResult<InternalCellDirectiveResponse>.RunOwnedByOtherDevice(request.RunId);
        return null;
    }

    // ── start ───────────────────────────────────────────────────────────

    public Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(
        InternalCellStartRequest request, CancellationToken ct)
        => StartCoreAsync(request, isStartOnce: false, ct);

    public Task<BrainCellResult<InternalCellDirectiveResponse>> StartOnceAsync(
        InternalCellStartRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.StartHash))
            return Task.FromResult(BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_start_hash"));
        if (string.IsNullOrWhiteSpace(request.StartDevice))
            return Task.FromResult(BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_start_device"));
        return StartCoreAsync(request, isStartOnce: true, ct);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> StartCoreAsync(
        InternalCellStartRequest request, bool isStartOnce, CancellationToken ct)
    {
        var definitionId = RootWorkflows.GetValueOrDefault(request.WorkflowId, request.WorkflowId);
        // The pools of a catalog flow are in its file, so they are checked below: a start sent again must still
        // find its run after a newer version left this pool.
        if (!BrainCellFlowRegistry.IsCatalogFlow(request.WorkflowId) && !BrainCellFlowRegistry.CodedRootRunsIn(request.WorkflowId, _options.Pool))
            return NotStartableHere(isStartOnce, request.WorkflowId, flows: null);
        if (!IsValidIssue(request.Issue))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_issue");
        if (!BrainCellValidation.IsValidAutonomyDial(request.ClientFacts?.AutonomyDial))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_autonomy_dial");
        if (request.RunContext is not null && !RunContextRules.IsValid(request.RunContext))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, RunContextRules.InvalidCode);
        // A follow-up run starts with the run id its parent handed out, so starting it twice replays it.
        if (request.FollowUpOf is { } followUpOf
            && !await IsHandedOutFollowUpAsync(request.Caller.TenantId, request.RunId, followUpOf, ct).ConfigureAwait(false)
            && await FindRunRootAsync(request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false) is null
            && (_startLedger is null || await _startLedger.FindAsync(_options.Pool.ToWire(), request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false) is null))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_follow_up");
        if (DesktopThreadProblem(request, file: null) is { } codedProblem) return codedProblem;
        if (request.WorkflowId == RepoGitPolicy.GitCommitPushId
            && request.Trigger is not (null or RepoGitPolicy.AgentCommitTrigger or RepoGitPolicy.AgentPushTrigger))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_trigger");
        if (!CatalogFlowPolicy.AreWellFormedInputs(request.Inputs))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_inputs");
        if (request.MeasuredFailure is { } failure)
        {
            if (request.WorkflowId != DesktopDebugPolicy.WorkflowId)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "unexpected_measured_failure");
            if (!DesktopRefusals.IsMeasuredFailure(failure))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "no_measured_failure");
        }

        // Refuse starts while a seat erasure mark is active.
        if (_seatEraseMark is not null && !string.IsNullOrEmpty(request.Caller.SeatId)
            && await _seatEraseMark.IsSeatErasedAsync(_options.Pool.ToWire(), request.Caller.TenantId, request.Caller.SeatId, ct)
                .ConfigureAwait(false))
        {
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, SeatErasedError);
        }

        // Lock order: seat lock (shared) -> start lock -> instance lock (parent -> child).
        IAsyncDisposable? seatHandle = null;
        if (_seatLock is not null && !string.IsNullOrEmpty(request.Caller.SeatId))
        {
            try
            {
                seatHandle = await _seatLock.AcquireSharedAsync(
                    _options.Pool, request.Caller.TenantId, request.Caller.SeatId, SeatLockTimeout, ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, BrainCellSeatEraser.BusyError);
            }
        }

        try
        {
            var poolWire = _options.Pool.ToWire();
            var hasStartHash = isStartOnce || !string.IsNullOrEmpty(request.StartHash);
            var enforceDeviceOwner = isStartOnce || !string.IsNullOrEmpty(request.StartDevice);
            var deterministicRootId = RootInstanceId(_options.Pool, request.Caller.TenantId, request.RunId);

            return await WithStartLockResultAsync(request.Caller.TenantId, request.RunId, ct, async startCt =>
            {
                if (_seatEraseMark is not null && !string.IsNullOrEmpty(request.Caller.SeatId)
                    && await _seatEraseMark.IsSeatErasedAsync(poolWire, request.Caller.TenantId, request.Caller.SeatId, startCt)
                        .ConfigureAwait(false))
                {
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, SeatErasedError);
                }

                var record = _startLedger is not null
                    ? await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, startCt).ConfigureAwait(false)
                    : null;
                if (record is not null)
                    return await HandleKnownStartAsync(record, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, startCt).ConfigureAwait(false);

                // Runs from before the start ledger have no record: find and adopt on touch.
                var existing = await FindRunRootAsync(request.Caller.TenantId, request.RunId, startCt).ConfigureAwait(false);
                if (existing is not null)
                    return await HandleLegacyExistingStartAsync(existing, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, startCt).ConfigureAwait(false);

                if (request.OnlyExisting == true)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_start");

                var prepared = await PrepareNewStartAsync(request, definitionId, admittedVersionId: null, isStartOnce, startCt).ConfigureAwait(false);
                if (prepared.Error is not null) return prepared.Error;

                if (_startLedger is not null)
                {
                    var (createdRecord, inserted) = await _startLedger.TryCreateAsync(
                        poolWire,
                        request.Caller.TenantId,
                        request.RunId,
                        request.Caller.SeatId,
                        request.StartHash,
                        request.StartDevice,
                        deterministicRootId,
                        prepared.DefinitionVersionId,
                        prepared.Capabilities,
                        prepared.ProtocolVersion,
                        startCt).ConfigureAwait(false);
                    if (!inserted)
                        return await HandleKnownStartAsync(createdRecord, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, startCt).ConfigureAwait(false);
                }

                return await CreateAndFinalizeStartAsync(
                    deterministicRootId,
                    prepared,
                    request,
                    hasStartHash,
                    enforceDeviceOwner,
                    isStartOnce,
                    recordStartDevice: request.StartDevice,
                    startCt).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            if (seatHandle is not null)
                await seatHandle.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record PreparedStart(
        WorkflowDefinitionHandle Handle,
        string DefinitionVersionId,
        Dictionary<string, object> Input,
        Dictionary<string, object> Properties,
        bool IsCatalog,
        bool FullV3Active,
        string ProtocolVersion,
        IReadOnlyList<string> Capabilities,
        BrainCellResult<InternalCellDirectiveResponse>? Error = null);

    private async Task<PreparedStart> PrepareNewStartAsync(
        InternalCellStartRequest request, string definitionId, string? admittedVersionId, bool isStartOnce, CancellationToken ct,
        IDictionary<string, object>? preservedProperties = null)
    {
        var (protocolVersion, fullV3Active) = ProtocolOf(_options, request.ProtocolVersion, request.Capabilities);
        var normalizedCaps = NormalizeCapabilities(request.Capabilities);
        var flows = _flowStore.Active;

        WorkflowDefinition? flowRow = null;
        BrainFlowFile? flowFile = null;
        int flowRequiresEngine = 1;
        string? flowVersion = null;
        ResolvedFlow? resolvedFlow = null;

        PreparedStart FailPrepared(BrainCellResult<InternalCellDirectiveResponse> err)
            => new(default!, string.Empty, new(), new(), false, false, protocolVersion, normalizedCaps, err);

        if (!string.IsNullOrEmpty(admittedVersionId))
        {
            // Cannot load active flow set right now -> retryable 503; never skip validation/pins/capabilities.
            if (flows is null)
            {
                var reason = _flowStore.ReasonFor(definitionId);
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.FlowUnavailable(reason));
            }

            try
            {
                flowRow = await _definitions.FindAsync(new WorkflowDefinitionFilter { Id = admittedVersionId }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell could not load admitted version {VersionId} ({Error}); returning 503",
                    admittedVersionId, ex.GetType().Name);
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable"));
            }

            if (flowRow is not null)
            {
                flowVersion = WorkflowSeeder.FlowVersionOf(flowRow);
                var rowSha = WorkflowSeeder.ReadCustomString(flowRow.CustomProperties, BrainFlowKeys.FileSha256);
                flowFile = flows.Files.FirstOrDefault(f =>
                    string.Equals(f.FlowId, definitionId, StringComparison.Ordinal)
                    && (flowVersion is null || string.Equals(f.Version.ToString(), flowVersion, StringComparison.Ordinal))
                    && (rowSha is null || string.Equals(f.Sha256, rowSha, StringComparison.Ordinal)));

                if (flowFile is not null)
                {
                    flowRequiresEngine = flowFile.RequiresEngine;
                    resolvedFlow = new ResolvedFlow(flowRow, flowVersion, flowRequiresEngine, flowFile);
                }
                else
                {
                    // Admitted version is gone from the active flow set: re-admit via normal admission
                    // with all checks and update the creating record with the newly admitted version.
                    flowRow = null;
                    flowVersion = null;
                    preservedProperties = null;
                }
            }
            else
            {
                preservedProperties = null;
            }
        }

        if (flowRow is null)
        {
            if (!BrainCellFlowRegistry.MayStart(flows, request.WorkflowId, _options.Pool))
                return FailPrepared(NotStartableHere(isStartOnce, request.WorkflowId, flows));
            if (IsSwitchedOff(flows, definitionId))
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "WORKFLOW.NOT_AVAILABLE"));
            var flow = await ResolveFlowAsync(flows, definitionId, range: null, ct, settlesRequirements: SettlesRequirements(request.Capabilities)).ConfigureAwait(false);
            if (flow is { Row: null })
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(flow.RequiresEngine));
            if (flow is not { Row: { } row })
            {
                var reason = _flowStore.ReasonFor(definitionId);
                _logger.LogWarning("Brain cell cannot start {Flow}: {Reason}", definitionId, reason);
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.FlowUnavailable(reason));
            }
            if (await SwitchedOffBelowAsync(flows, flow, ct, settlesRequirements: SettlesRequirements(request.Capabilities)).ConfigureAwait(false) is { } off)
            {
                _logger.LogWarning("Brain cell cannot start {Flow}: {Sub}, which it runs, is switched off", definitionId, off);
                return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "WORKFLOW.NOT_AVAILABLE"));
            }
            resolvedFlow = flow;
            flowRow = row;
            flowFile = flow.File;
            flowRequiresEngine = flow.RequiresEngine;
            flowVersion = flow.Version;
        }

        if (DesktopThreadProblem(request, flowFile) is { } problem)
            return FailPrepared(problem);
        var isCatalog = BrainCellFlowRegistry.IsCatalogFlow(request.WorkflowId) || DeclaresCatalogSpec(flowRow);
        var inputsError = CatalogFlowPolicy.InputsProblem(isCatalog && flowFile is not null ? CatalogFlowPolicy.EffectiveSpecOf(flowFile) : null, request.Inputs);
        if (inputsError is not null)
            return FailPrepared(BrainCellResult<InternalCellDirectiveResponse>.Fail(400, inputsError));

        var issue = DesktopAssumptions.On(request.Issue, request.Issue.Assumptions);
        var issueJson = request.WorkflowId switch
        {
            _ when isCatalog => CatalogFlowPolicy.SafeIssueJson(),
            DesktopTriagePolicy.WorkflowId => DesktopTriagePolicy.SafeIssueJson(issue),
            DesktopRequirementsPolicy.WorkflowId => DesktopRequirementsPolicy.SafeIssueJson(issue),
            DesktopDebugPolicy.WorkflowId => DesktopDebugPolicy.SafeIssueJson(issue),
            _ => BrainCellWire.Serialize(issue),
        };
        var input = new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputIssueJson] = issueJson,
            [DesktopStepMailbox.InputProtocolVersion] = protocolVersion,
        };
        if (CatalogFlowPolicy.ClosedInputsJson(request.Inputs) is { } flowInputs)
            input[CatalogFlowPolicy.FlowInputs] = flowInputs;
        if (request.RunContext is { } runContext)
            input[DesktopStepMailbox.InputRunContext] = RunContextRules.Serialize(runContext);
        if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.Acceptance))
            input[DesktopStepMailbox.InputAcceptanceSupported] = true;
        if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RedTestsEdited))
            input[DesktopStepMailbox.InputRedTestsEditedSupported] = true;
        if (request.MeasuredFailure is not null)
            input[DesktopStepMailbox.InputMeasuredFailure] = BrainCellWire.Serialize(request.MeasuredFailure);
        if (request.FollowUpOf is { } of)
            input[DesktopFileIssue.InputFollowUpOf] = BrainCellWire.Serialize(of);
        if (request.WorkflowId == RepoGitPolicy.GitCommitPushId)
            input[RepoGitPolicy.TriggerInput] = request.Trigger ?? RepoGitPolicy.AgentCommitTrigger;

        if (preservedProperties is not null)
        {
            var props = NormalizeProperties(preservedProperties);
            props.Remove(DesktopStepMailbox.EventsProperty);
            props.Remove(DesktopStepMailbox.UnreadableEventsProperty);
            props.Remove(DesktopStepMailbox.RoundProperty);
            props.Remove(DesktopStepMailbox.DirectiveProperty);
            if (props.TryGetValue(PropProtocolVersion, out var savedProto) && savedProto is string sp && sp.Length > 0)
            {
                protocolVersion = sp;
                input[DesktopStepMailbox.InputProtocolVersion] = sp;
            }
            if (props.TryGetValue(PropIssueJson, out var savedIssue) && savedIssue is string si)
                input[DesktopStepMailbox.InputIssueJson] = si;
            // Same seat finishing 'creating' from another device keeps context aligned with the finishing device.
            if (request.RunContext is not null)
                props[PropRunContext] = input[DesktopStepMailbox.InputRunContext];
            else if (props.TryGetValue(PropRunContext, out var savedCtx) && savedCtx is string sc)
                input[DesktopStepMailbox.InputRunContext] = sc;
            if (props.ContainsKey(PropRefusalDispute)) input[DesktopStepMailbox.InputRefusalDisputeSupported] = true;
            if (props.ContainsKey(PropFileIssue)) input[DesktopFileIssue.InputSupported] = true;
            if (props.ContainsKey(PropApprovalChanges)) input[ApprovalChanges.InputSupported] = true;
            if (props.ContainsKey(PropRefusalFlows))
            {
                input[DesktopStepMailbox.InputRefusalFlowsSupported] = true;
                if (resolvedFlow is not null && HasMissingToolRules(resolvedFlow))
                    input[DesktopStepMailbox.InputMissingToolRulesSupported] = true;
            }
            fullV3Active = props.TryGetValue(PropFullV3, out var fv3) && string.Equals(fv3?.ToString(), "true", StringComparison.Ordinal);
            return new PreparedStart(WorkflowDefinitionHandle.ByDefinitionVersionId(flowRow.Id), flowRow.Id, input, props, isCatalog, fullV3Active, protocolVersion, normalizedCaps);
        }

        var properties = new Dictionary<string, object>
        {
            [PropTenant] = request.Caller.TenantId,
            [PropSeat] = request.Caller.SeatId,
            [PropPool] = _options.Pool.ToWire(),
            [PropRunId] = request.RunId,
            [PropWorkflowId] = request.WorkflowId,
            [PropPackVersion] = _options.PackVersion,
            [PropIssueJson] = issueJson,
            [PropProtocolVersion] = protocolVersion,
        };
        if (request.RunContext is not null)
            properties[PropRunContext] = input[DesktopStepMailbox.InputRunContext];
        if (fullV3Active)
            properties[PropFullV3] = "true";
        if (isCatalog)
            properties[PropCatalogFlow] = "true";
        if (BrainCellProtocolVersion.IsAtLeastV2(protocolVersion) && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RefusalDispute))
        {
            input[DesktopStepMailbox.InputRefusalDisputeSupported] = true;
            properties[PropRefusalDispute] = "true";
        }
        // file_issue is a v2+ directive: a v1 run never gets it, whatever the client declared.
        if (BrainCellProtocolVersion.IsAtLeastV2(protocolVersion) && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.FileIssue))
        {
            input[DesktopFileIssue.InputSupported] = true;
            properties[PropFileIssue] = "true";
        }
        if (request.Capabilities is { Count: > 0 })
            properties[PropClientDeclaredCapabilities] = "true";
        if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.MarkedAnswers))
            properties[PropMarkedAnswers] = "true";
        var tempRetryEligible = BrainCellProtocolVersion.IsAtLeastV2(protocolVersion)
            && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
        if (tempRetryEligible)
            properties[PropTemporaryErrorRetryEligible] = "true";
        properties[PropKeepCountsOnAutoRetry] = "true";
        properties[DesktopStepMailbox.FlowIdProperty] = definitionId;
        var handle = WorkflowDefinitionHandle.ByDefinitionVersionId(flowRow.Id);
        if (flowVersion is not null) properties[DesktopStepMailbox.FlowVersionProperty] = flowVersion;
        properties[PropRequiresEngine] = flowRequiresEngine.ToString(CultureInfo.InvariantCulture);
        if (WorkflowSeeder.ReadCustomString(flowRow.CustomProperties, BrainFlowKeys.FileSha256) is { } flowSha256)
            properties[PropFlowSha256] = flowSha256;
        var (needs, refused) = await CheckNeedsAsync(flows, resolvedFlow!, request.Capabilities, ct).ConfigureAwait(false);
        if (needs is null)
            return FailPrepared(refused!);
        if (needs.Subflows.Count > 0)
        {
            properties[PropSubflows] = JsonSerializer.Serialize(needs.Subflows, BrainCellWire.Options);
            properties[PropRequiresEngine] = Math.Max(flowRequiresEngine, needs.Subflows.Values.Max(s => s.RequiresEngine))
                .ToString(CultureInfo.InvariantCulture);
        }
        if (tempRetryEligible)
        {
            var reqEng = int.TryParse(DesktopStepMailbox.ExtractString(properties[PropRequiresEngine]), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1;
            properties[PropRequiresEngine] = Math.Max(reqEng, BrainEngine.EngineTemporaryErrorRetry).ToString(CultureInfo.InvariantCulture);
        }
        foreach (var property in needs.Properties) properties[property] = "true";
        if (BrainCellProtocolVersion.IsAtLeastV2(protocolVersion) && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ApprovalChanges)
            && AsksForApprovals(definitionId, needs.Subflows))
        {
            input[ApprovalChanges.InputSupported] = true;
            properties[PropApprovalChanges] = "true";
            properties[PropRequiresEngine] = Math.Max(ApprovalChanges.SinceEngine, int.Parse((string)properties[PropRequiresEngine], CultureInfo.InvariantCulture))
                .ToString(CultureInfo.InvariantCulture);
        }
        if (needs.RefusalFlows && properties.ContainsKey(PropRefusalDispute))
        {
            input[DesktopStepMailbox.InputRefusalFlowsSupported] = true;
            if (HasMissingToolRules(resolvedFlow!)) input[DesktopStepMailbox.InputMissingToolRulesSupported] = true;
            properties[PropRefusalFlows] = "true";
        }
        if (needs.CallCapabilities is { } callCapabilities) properties[PropCallCapabilities] = string.Join(' ', callCapabilities);
        if (needs.Prompts is { } prompts) properties[PropPrompts] = JsonSerializer.Serialize(prompts);
        properties[PropDeliversChanges] = needs.DeliversChanges ? "true" : "false";
        if (flowFile is not null && BrainFlowSubflows.NextFlowsOf(flowFile) is { Count: > 0 } next)
            properties[PropNextFlows] = JsonSerializer.Serialize(next.ToDictionary(n => n.Key, n => n.Value.ToString()));

        return new PreparedStart(handle, flowRow.Id, input, properties, isCatalog, fullV3Active, protocolVersion, normalizedCaps);
    }

    private static Dictionary<string, object> NormalizeProperties(IDictionary<string, object> source)
    {
        var copy = new Dictionary<string, object>(source.Count, StringComparer.Ordinal);
        foreach (var (k, v) in source)
        {
            if (v is null) continue;
            copy[k] = v is JsonElement { ValueKind: JsonValueKind.String } el ? el.GetString()! : v;
        }
        return copy;
    }

    private static BrainCellResult<InternalCellDirectiveResponse>? CheckReplayCapabilities(
        WorkflowState state, IReadOnlyList<string>? capabilities, string? requestProtocolVersion = null)
    {
        if (NeedsNewerCell(state) is { } tooOld) return tooOld;
        if (PropString(state, PropFullV3) == "true"
            && (!BrainCellProtocolVersion.IsAtLeastV3(BrainCellProtocolVersion.Normalize(requestProtocolVersion))
                || !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.FullV3)))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropForEach) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ForEach))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropCallsAndFill) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.CallsAndFill))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropSeats) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.Seats))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropForEachFlows) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ForEachFlows))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropPrompts) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.StagePrompts))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropDataCalls) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.DataCalls))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropReleasePublish) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ReleasePublish))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropReadOnlySteps) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ReadOnlySteps))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropPrDelivery) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.PrDelivery))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropPreviewTeardown) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.PreviewTeardown))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropRequirementsSettledBy) is not null && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RequirementsSettledBy))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (PropString(state, PropCallCapabilities)?.Split(' ').Any(c => !BrainCellCapabilities.Has(capabilities, c)) == true)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (LostTempRetryCapability(state, capabilities))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        if (LacksApprovalChanges(state, BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ApprovalChanges)))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
        return null;
    }

    /// <summary>
    /// Finishes any accepted stored claim under the instance lock. If the stored claim cannot be
    /// finished (throws or leaves the claimed bookmark unconsumed), returns a retryable 503 error
    /// so the caller never receives the old already-accepted step.
    /// </summary>
    private async Task<(WorkflowState? State, bool ClaimWasPending, BrainCellResult<InternalCellDirectiveResponse>? Error)> TryFinishStoredClaimOrFailAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct)
    {
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(state.Id);
        if (lease is not { PreviousClaimedBookmarkId.Length: > 0 })
            return (state, false, null);

        var claimedBm = lease.PreviousClaimedBookmarkId;
        var stillPending = state.Status != WorkflowStatus.Finished
            && state.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal));
        if (!stillPending)
        {
            if (lease.Fence is InMemoryRunClaimFence)
                await lease.Fence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
            return (state, false, null);
        }

        if (string.IsNullOrEmpty(lease.PreviousClaimedInputJson))
            return (null, true, BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable"));

        try
        {
            var (updated, _) = await FinishStoredClaimAsync(client, state, ct).ConfigureAwait(false);
            if (updated.Status != WorkflowStatus.Finished
                && updated.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal)))
            {
                _logger.LogWarning("Brain cell could not consume stored claim for instance {InstanceId}; returning 503", state.Id);
                return (null, true, BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable"));
            }
            return (updated, true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Brain cell failed to finish stored claim for instance {InstanceId} ({Error}); returning 503",
                state.Id, ex.GetType().Name);
            return (null, true, BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable"));
        }
    }

    internal static bool HasProgressEvents(WorkflowState state)
        => DesktopEventLedger.ReadEvents(state).Any(e =>
            (e.Kind == DesktopRunEventKinds.StageChanged && e.FromStage is not null)
            || e.Kind is
                DesktopRunEventKinds.ActionOutcome
                or DesktopRunEventKinds.Resumed
                or DesktopRunEventKinds.HumanWaitExpired
                or DesktopRunEventKinds.RetryScheduled
                or DesktopRunEventKinds.RetryReady
                or DesktopRunEventKinds.RetryExhausted
                or DesktopRunEventKinds.Cancelled
                or DesktopRunEventKinds.ParkedExpired
                or DesktopRunEventKinds.RunFinished);

    /// <summary>
    /// Replaces an instance ONLY when the start record is <c>creating</c>, its directive is absent,
    /// and it has no accepted stored claim, no progress events, and no child instances.
    /// </summary>
    private async Task<bool> CanReplaceHalfMadeAsync(StartLedgerRecord? record, WorkflowState fresh, CancellationToken ct)
    {
        if (_startLedger is not null && record is not { State: StartLedgerState.Creating })
            return false;
        if (!IsHalfMade(fresh))
            return false;
        if (WorkflowRunClaimContext.CurrentLeaseFor(fresh.Id) is { PreviousClaimedBookmarkId.Length: > 0 })
            return false;
        if (HasProgressEvents(fresh))
            return false;
        var children = await ChildrenOfAsync(new[] { fresh.Id }, ct).ConfigureAwait(false);
        return children.Count == 0;
    }

    private bool HasNoReadableDirective(WorkflowState state)
        => state.Status == WorkflowStatus.Running
           && (IsHalfMade(state) || UnreadablePending(state, "start") is not null);

    /// <summary>
    /// Walks all descendants of <paramref name="parent"/> in strict parent -> child lock order,
    /// checking ownership/engine/readability guards and finishing any pending stored claims before
    /// START decides whether the run is still at its first directive.
    /// </summary>
    private async Task<(bool AnyProgressed, bool Failed)> ReconcileDescendantsForStartAsync(
        WorkflowState parent, CancellationToken ct)
    {
        var childIdSet = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var child in await ChildrenOfAsync(new[] { parent.Id }, ct).ConfigureAwait(false))
            childIdSet.Add(child.Id);
        if (DirectiveOf(parent)?.ChildInstanceIds is { Count: > 0 } listed)
        {
            foreach (var cid in listed)
                if (!string.IsNullOrEmpty(cid)) childIdSet.Add(cid);
        }

        if (childIdSet.Count == 0)
            return (false, false);

        var anyProgressed = false;
        foreach (var childId in childIdSet)
        {
            try
            {
                var (progressed, failed) = await WithInstanceLockAsync(childId, ct, async childCt =>
                {
                    IWorkflowClient childClient;
                    WorkflowState childState;
                    try
                    {
                        childClient = await _runtime.CreateClientAsync(childId, childCt).ConfigureAwait(false);
                        childState = await childClient.ExportStateAsync(childCt).ConfigureAwait(false);
                    }
                    catch (WorkflowInstanceNotFoundException)
                    {
                        return (true, false);
                    }

                    if (childState.Status == WorkflowStatus.Finished)
                        return (true, false);

                    // Check ownership, engine version, and readability before mutating or classifying.
                    if (NeedsNewerCell(childState) is not null
                        || UnreadablePending(childState, "start") is not null
                        || !IsRunOf(childState, _options.Pool)
                        || !string.Equals(PropString(childState, PropPool), PropString(parent, PropPool), StringComparison.Ordinal)
                        || !string.Equals(PropString(childState, PropTenant), PropString(parent, PropTenant), StringComparison.Ordinal)
                        || !string.Equals(PropString(childState, PropSeat) ?? string.Empty, PropString(parent, PropSeat) ?? string.Empty, StringComparison.Ordinal)
                        || !string.Equals(PropString(childState, PropParentInstance), parent.Id, StringComparison.Ordinal))
                        return (false, true);

                    var (claimedChild, claimWasPending, claimErr) = await TryFinishStoredClaimOrFailAsync(childClient, childState, childCt)
                        .ConfigureAwait(false);
                    if (claimErr is not null)
                        return (false, true);
                    childState = claimedChild!;

                    var childProgressed = claimWasPending
                        || childState.Status == WorkflowStatus.Finished
                        || HasProgressEvents(childState);

                    if (!childProgressed)
                    {
                        var childDir = DirectiveOf(childState);
                        if (childDir?.BookmarkId is { Length: > 0 } cBm
                            && !childState.Bookmarks.Any(b => string.Equals(b.Id, cBm, StringComparison.Ordinal)))
                        {
                            childProgressed = true;
                        }
                    }

                    var (subProgressed, subFailed) = await ReconcileDescendantsForStartAsync(childState, childCt)
                        .ConfigureAwait(false);
                    if (subFailed)
                        return (false, true);

                    return (childProgressed || subProgressed, false);
                }).ConfigureAwait(false);

                if (failed) return (false, true);
                if (progressed) anyProgressed = true;
            }
            catch (Exception ex) when (ex is TimeoutException or RunClaimLostException)
            {
                _logger.LogWarning("Brain cell could not lock child {ChildId} during start replay ({Error}); returning 503",
                    childId, ex.GetType().Name);
                return (false, true);
            }
        }

        return (anyProgressed, false);
    }

    private static bool IsStillAtFirstDirective(WorkflowState state, string? firstBookmarkId, bool descendantsProgressed)
    {
        if (descendantsProgressed
            || string.IsNullOrEmpty(firstBookmarkId)
            || state.Status != WorkflowStatus.Running
            || state.SubStatus != WorkflowSubStatus.Suspended)
            return false;
        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        if (directive is null || !string.Equals(directive.BookmarkId, firstBookmarkId, StringComparison.Ordinal))
            return false;
        if (directive.Kind == DesktopDirectiveKinds.RetryWait)
            return false;
        // Never hand out a directive whose bookmark a started cancel or claim already removed.
        return state.Bookmarks.Any(b => string.Equals(b.Id, firstBookmarkId, StringComparison.Ordinal));
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> HandleKnownStartAsync(
        StartLedgerRecord initialRecord,
        InternalCellStartRequest request,
        string definitionId,
        bool hasStartHash,
        bool enforceDeviceOwner,
        bool isStartOnce,
        CancellationToken ct)
    {
        if (ClassifyKnownRecord(initialRecord, request, hasStartHash) is { } early)
            return early;

        var createClaim = initialRecord.State == StartLedgerState.Creating;
        return await WithInstanceLockResultAsync(
            initialRecord.InstanceId,
            ct,
            lockCt => HandleKnownLockedAsync(initialRecord, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt),
            createClaimIfMissing: createClaim).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs under the start lock and <c>workflow-instance:{instanceId}</c>. Always re-reads the
    /// start ledger record after taking the instance lock and checks in order:
    /// seat -> hash -> ended -> device -> unfinished start -> accepted receipts -> capability -> first directive.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> HandleKnownLockedAsync(
        StartLedgerRecord initialRecord,
        InternalCellStartRequest request,
        string definitionId,
        bool hasStartHash,
        bool enforceDeviceOwner,
        bool isStartOnce,
        CancellationToken lockCt)
    {
        var poolWire = _options.Pool.ToWire();
        var record = _startLedger is not null
            ? await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, lockCt).ConfigureAwait(false)
            : initialRecord;
        if (record is null)
            return await RecordMissingResultAsync(request.Caller, lockCt).ConfigureAwait(false);

        // Steps 1-3: seat, hash, ended (in ledger).
        if (ClassifyKnownRecord(record, request, hasStartHash) is { } classified)
            return classified;

        var existingRow = await _instances.FindAsync(new WorkflowInstanceFilter { Id = record.InstanceId }, lockCt)
            .ConfigureAwait(false);

        // Step 3 (ended): missing instance after creation or finished instance beats device check.
        if (existingRow is null && record.State != StartLedgerState.Creating)
        {
            await TryMarkEndedBestEffortAsync(_startLedger, new[] { record.InstanceId }, _logger, lockCt)
                .ConfigureAwait(false);
            return WithReplayMetadata(
                BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                hasStartHash, repeated: true, record.StartDevice);
        }

        if (existingRow is not null && existingRow.Status == WorkflowStatus.Finished)
        {
            await MarkRootEndedIfFinishedAsync(existingRow.WorkflowState, lockCt).ConfigureAwait(false);
            await ResendEndEventsAsync(existingRow.WorkflowState, lockCt).ConfigureAwait(false);
            if (hasStartHash)
            {
                return WithReplayMetadata(
                    BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                    hasStartHash: true, repeated: true, record.StartDevice);
            }
            var finishedClient = await _runtime.CreateClientAsync(record.InstanceId, lockCt).ConfigureAwait(false);
            return await RespondAlreadyLockedAsync(finishedClient, existingRow.WorkflowState, lockCt, IsTempRetryEnabled(existingRow.WorkflowState, request.Capabilities))
                .ConfigureAwait(false);
        }

        // Step 4 (device): another device tag than the record -> 409 run_owned_by_other_device with run_id.
        // Exception: 'creating' without handed-out work lets the caller become owner.
        if (CheckDeviceOwnership(record, request, enforceDeviceOwner) is { } foreignDevice)
            return foreignDevice;

        // Step 5 (unfinished start): 'creating' without an instance row -> create under same id.
        if (existingRow is null)
        {
            var prepared = await PrepareNewStartAsync(request, definitionId, record.DefinitionVersionId, isStartOnce, lockCt)
                .ConfigureAwait(false);
            if (prepared.Error is not null) return prepared.Error;
            return await CreateAndFinalizeLockedAsync(
                record.InstanceId, prepared, request, hasStartHash, enforceDeviceOwner, isStartOnce,
                recordStartDevice: record.StartDevice, lockCt)
                .ConfigureAwait(false);
        }

        if (!hasStartHash && !string.Equals(existingRow.DefinitionId, definitionId, StringComparison.Ordinal))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_id_conflict");

        var client = await _runtime.CreateClientAsync(record.InstanceId, lockCt).ConfigureAwait(false);
        var fresh = await client.ExportStateAsync(lockCt).ConfigureAwait(false);

        if (HasNoReadableDirective(fresh))
        {
            if (await CanReplaceHalfMadeAsync(record, fresh, lockCt).ConfigureAwait(false))
            {
                if (CheckReplayCapabilities(fresh, request.Capabilities, request.ProtocolVersion) is { } replaceCapErr)
                    return replaceCapErr;

                var admittedVer = !string.IsNullOrEmpty(existingRow.DefinitionVersionId)
                    ? existingRow.DefinitionVersionId
                    : record.DefinitionVersionId;
                var prepared = await PrepareNewStartAsync(
                    request, definitionId, admittedVer, isStartOnce, lockCt, preservedProperties: fresh.Properties).ConfigureAwait(false);
                if (prepared.Error is not null) return prepared.Error;

                using (WorkflowStartLedgerContext.SuppressEndOnDelete())
                {
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = record.InstanceId }, lockCt)
                        .ConfigureAwait(false);
                    await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = record.InstanceId }, lockCt)
                        .ConfigureAwait(false);
                }

                return await CreateAndFinalizeLockedAsync(
                    record.InstanceId, prepared, request, hasStartHash, enforceDeviceOwner, isStartOnce,
                    recordStartDevice: record.StartDevice, lockCt)
                    .ConfigureAwait(false);
            }

            // Not replaceable (already created, or has claim/progress/child, or corrupt directive): keep untouched and return 503.
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
        }

        // Step 6 (accepted receipts): finish any accepted stored claim on root AND all descendants (parent -> child).
        var (claimedState, rootClaimWasPending, claimErr) = await TryFinishStoredClaimOrFailAsync(client, fresh, lockCt)
            .ConfigureAwait(false);
        if (claimErr is not null) return claimErr;
        fresh = claimedState!;

        var (descendantsProgressed, descendantFailed) = await ReconcileDescendantsForStartAsync(fresh, lockCt)
            .ConfigureAwait(false);
        if (descendantFailed)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

        if (fresh.Status == WorkflowStatus.Finished)
        {
            await MarkRootEndedIfFinishedAsync(fresh, lockCt).ConfigureAwait(false);
            await ResendEndEventsAsync(fresh, lockCt).ConfigureAwait(false);
            if (hasStartHash)
            {
                return WithReplayMetadata(
                    BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                    hasStartHash: true, repeated: true, record.StartDevice);
            }
            return await RespondAlreadyLockedAsync(client, fresh, lockCt, IsTempRetryEnabled(fresh, request.Capabilities))
                .ConfigureAwait(false);
        }

        // Step 7 (capability): a caller lacking a capability the run needs gets 422 and changes nothing.
        if (CheckReplayCapabilities(fresh, request.Capabilities, request.ProtocolVersion) is { } capError)
            return capError;

        // Legacy caller without start_hash: replay current directive after finishing root & child claims.
        if (!hasStartHash)
        {
            if (DirectiveOf(fresh)?.BookmarkId is { Length: > 0 } legacyBm
                && !fresh.Bookmarks.Any(b => string.Equals(b.Id, legacyBm, StringComparison.Ordinal)))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

            if (LostBy(fresh, request.Capabilities ?? new()) is var legacyLost and not LostSupport.Nothing)
                fresh = (await EndDisputesAsync(fresh.Id, legacyLost, lockCt).ConfigureAwait(false)).State;

            var legacyAnswer = await RespondAlreadyLockedAsync(client, fresh, lockCt, IsTempRetryEnabled(fresh, request.Capabilities))
                .ConfigureAwait(false);
            if (legacyAnswer.Ok && record.State == StartLedgerState.Creating && _startLedger is not null)
            {
                var moved = await _startLedger.TryMarkCreatedAsync(
                    poolWire, request.Caller.TenantId, request.RunId, fresh.Id, legacyAnswer.Value!.BookmarkToken, lockCt)
                    .ConfigureAwait(false);
                if (!moved)
                    return await ResolveFailedMarkCreatedAsync(
                        fresh.Id, createdInstanceHere: false, request, hasStartHash: false, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
            }
            await MarkRootEndedIfFinishedAsync(fresh, lockCt).ConfigureAwait(false);
            return legacyAnswer;
        }

        // Step 8 (first directive): finalize an interrupted 'creating' start or check first directive on 'created'.
        if (record.State == StartLedgerState.Creating)
        {
            if (rootClaimWasPending || descendantsProgressed || HasProgressEvents(fresh))
            {
                if (enforceDeviceOwner && !string.IsNullOrEmpty(record.StartDevice)
                    && !string.Equals(record.StartDevice, request.StartDevice, StringComparison.Ordinal))
                {
                    return BrainCellResult<InternalCellDirectiveResponse>.RunOwnedByOtherDevice(request.RunId);
                }

                if (_startLedger is not null)
                {
                    var moved = await _startLedger.TryMarkCreatedAsync(
                        poolWire, request.Caller.TenantId, request.RunId, fresh.Id, firstBookmarkId: null, lockCt)
                        .ConfigureAwait(false);
                    if (!moved)
                    {
                        var cur = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, lockCt)
                            .ConfigureAwait(false);
                        if (cur is not null && ClassifyKnownRecord(cur, request, hasStartHash: true) is { } curClass)
                            return curClass;
                        if (cur is not null && CheckDeviceOwnership(cur, request, enforceDeviceOwner) is { } curDev)
                            return curDev;
                    }
                }
                return WithReplayMetadata(
                    BrainCellResult<InternalCellDirectiveResponse>.RunAlreadyAdvanced(record.StartDevice),
                    hasStartHash: true, repeated: true, record.StartDevice);
            }

            // Previous attempt stored a usable first directive before stopping prior to marking 'created'.
            // Nothing was handed out yet: the caller becomes the owner, and record + stored context align.
            if (DirectiveOf(fresh)?.BookmarkId is { Length: > 0 } creatingBm
                && !fresh.Bookmarks.Any(b => string.Equals(b.Id, creatingBm, StringComparison.Ordinal)))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

            var finishingDevice = request.StartDevice ?? record.StartDevice;
            if (request.RunContext is not null
                && !string.Equals(finishingDevice, record.StartDevice, StringComparison.Ordinal))
            {
                fresh.Properties[PropRunContext] = RunContextRules.Serialize(request.RunContext);
                await client.ImportStateAsync(fresh, lockCt).ConfigureAwait(false);
            }

            if (LostBy(fresh, request.Capabilities ?? new()) is var lostCreating and not LostSupport.Nothing)
                fresh = (await EndDisputesAsync(fresh.Id, lostCreating, lockCt).ConfigureAwait(false)).State;
            var answer = await RespondAlreadyLockedAsync(client, fresh, lockCt, IsTempRetryEnabled(fresh, request.Capabilities))
                .ConfigureAwait(false);
            if (!answer.Ok) return answer;
            var after = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
            var runCaps = record.Capabilities ?? ExtractCapabilitiesFromState(after);
            var runProto = record.ProtocolVersion ?? PropString(after, PropProtocolVersion) ?? BrainCellProtocolVersion.V1;
            var movedToCreated = _startLedger is null
                || await _startLedger.TryMarkCreatedAsync(
                    poolWire, request.Caller.TenantId, request.RunId, after.Id, answer.Value!.BookmarkToken, lockCt,
                    startDevice: finishingDevice, capabilities: runCaps, protocolVersion: runProto)
                    .ConfigureAwait(false);
            if (!movedToCreated)
                return await ResolveFailedMarkCreatedAsync(
                    after.Id, createdInstanceHere: false, request, hasStartHash: true, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
            if (after.Status == WorkflowStatus.Finished)
                await MarkRootEndedIfFinishedAsync(after, lockCt).ConfigureAwait(false);
            return WithReplayMetadata(answer, hasStartHash: true, repeated: false, finishingDevice, runCaps, runProto, record.OwnerSince, after);
        }

        // 'created': still at its first directive -> 200 (repeated: true); moved on -> 409 run_already_advanced.
        if (rootClaimWasPending || !IsStillAtFirstDirective(fresh, record.FirstBookmarkId, descendantsProgressed))
        {
            return WithReplayMetadata(
                BrainCellResult<InternalCellDirectiveResponse>.RunAlreadyAdvanced(record.StartDevice),
                hasStartHash: true, repeated: true, record.StartDevice);
        }

        if (LostBy(fresh, request.Capabilities ?? new()) is var lost and not LostSupport.Nothing)
            fresh = (await EndDisputesAsync(fresh.Id, lost, lockCt).ConfigureAwait(false)).State;

        var replay = await RespondAlreadyLockedAsync(client, fresh, lockCt, IsTempRetryEnabled(fresh, request.Capabilities))
            .ConfigureAwait(false);
        return WithReplayMetadata(
            replay, hasStartHash: true, repeated: true, record.StartDevice,
            record.Capabilities, record.ProtocolVersion, record.OwnerSince, fresh);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> HandleLegacyExistingStartAsync(
        WorkflowInstance existing, InternalCellStartRequest request, string definitionId,
        bool hasStartHash, bool enforceDeviceOwner, bool isStartOnce, CancellationToken ct)
    {
        if (!string.Equals(PropString(existing.WorkflowState, PropSeat), request.Caller.SeatId, StringComparison.Ordinal)
            || (!hasStartHash && !string.Equals(existing.DefinitionId, definitionId, StringComparison.Ordinal)))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_id_conflict");

        var poolWire = _options.Pool.ToWire();
        return await WithInstanceLockResultAsync(existing.Id, ct, async lockCt =>
        {
            // Re-read the ledger after taking the instance lock: another caller or sweep may have adopted or ended it.
            if (_startLedger is not null)
            {
                var alreadyAdopted = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, lockCt)
                    .ConfigureAwait(false);
                if (alreadyAdopted is not null)
                    return await HandleKnownLockedAsync(alreadyAdopted, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt)
                        .ConfigureAwait(false);
            }

            var freshRow = await _instances.FindAsync(new WorkflowInstanceFilter { Id = existing.Id }, lockCt)
                .ConfigureAwait(false);
            if (freshRow is null)
            {
                if (_startLedger is not null)
                {
                    await _startLedger.AdoptOrMarkEndedAsync(
                        poolWire, request.Caller.TenantId, request.RunId, request.Caller.SeatId,
                        existing.Id, existing.CreatedAt, existing.DefinitionVersionId, lockCt).ConfigureAwait(false);
                }
                return WithReplayMetadata(
                    BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                    hasStartHash, repeated: true, startDevice: null);
            }

            // Adopt pre-ledger run into the ledger (start_hash = null, preserving CreatedAt) and classify uniformly.
            if (_startLedger is not null)
            {
                var (adoptState, adoptFirstBm) = WorkflowStartLedgerAdoption.ClassifyForAdoption(freshRow.WorkflowState);
                var adopted = await _startLedger.TryAdoptAsync(
                    poolWire, request.Caller.TenantId, request.RunId, request.Caller.SeatId,
                    freshRow.Id, adoptFirstBm, adoptState, freshRow.CreatedAt, freshRow.DefinitionVersionId, lockCt,
                    capabilities: ExtractCapabilitiesFromState(freshRow.WorkflowState),
                    protocolVersion: PropString(freshRow.WorkflowState, PropProtocolVersion))
                    .ConfigureAwait(false);
                return await HandleKnownLockedAsync(adopted, request, definitionId, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt)
                    .ConfigureAwait(false);
            }

            if (CheckReplayCapabilities(freshRow.WorkflowState, request.Capabilities, request.ProtocolVersion) is { } capError)
                return capError;

            var client = await _runtime.CreateClientAsync(existing.Id, lockCt).ConfigureAwait(false);
            var fresh = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
            if (HasNoReadableDirective(fresh))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

            var (claimedState, _, claimErr) = await TryFinishStoredClaimOrFailAsync(client, fresh, lockCt).ConfigureAwait(false);
            if (claimErr is not null) return claimErr;
            fresh = claimedState!;

            var (_, descendantFailed) = await ReconcileDescendantsForStartAsync(fresh, lockCt).ConfigureAwait(false);
            if (descendantFailed)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

            await ResendEndEventsAsync(fresh, lockCt).ConfigureAwait(false);
            if (LostBy(fresh, request.Capabilities ?? new()) is var lost and not LostSupport.Nothing)
                fresh = (await EndDisputesAsync(fresh.Id, lost, lockCt).ConfigureAwait(false)).State;

            _logger.LogDebug("Brain cell start replay for run {RunId} -> instance {InstanceId}",
                request.RunId, fresh.Id);
            return await RespondAlreadyLockedAsync(client, fresh, lockCt, IsTempRetryEnabled(fresh, request.Capabilities))
                .ConfigureAwait(false);
        }, createClaimIfMissing: false).ConfigureAwait(false);
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> CreateAndFinalizeStartAsync(
        string instanceId,
        PreparedStart prepared,
        InternalCellStartRequest request,
        bool hasStartHash,
        bool enforceDeviceOwner,
        bool isStartOnce,
        string? recordStartDevice,
        CancellationToken ct)
        => WithInstanceLockResultAsync(
            instanceId,
            ct,
            lockCt => CreateAndFinalizeLockedAsync(
                instanceId, prepared, request, hasStartHash, enforceDeviceOwner, isStartOnce, recordStartDevice, lockCt),
            createClaimIfMissing: true);

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> CreateAndFinalizeLockedAsync(
        string instanceId,
        PreparedStart prepared,
        InternalCellStartRequest request,
        bool hasStartHash,
        bool enforceDeviceOwner,
        bool isStartOnce,
        string? recordStartDevice,
        CancellationToken lockCt)
    {
        var poolWire = _options.Pool.ToWire();

        // Always re-read the ledger after taking the instance lock: only create/replace while 'creating'.
        StartLedgerRecord? record = null;
        if (_startLedger is not null)
        {
            record = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, lockCt)
                .ConfigureAwait(false);
            if (record is null)
                return await RecordMissingResultAsync(request.Caller, lockCt).ConfigureAwait(false);
            if (ClassifyKnownRecord(record, request, hasStartHash) is { } early)
                return early;
            if (record.State != StartLedgerState.Creating)
            {
                return await HandleKnownLockedAsync(
                    record, request, RootWorkflows.GetValueOrDefault(request.WorkflowId, request.WorkflowId),
                    hasStartHash, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
            }
            recordStartDevice = record.StartDevice;
        }

        IWorkflowClient client;
        WorkflowState state;
        var createdInstanceHere = false;
        var effectiveStartDevice = request.StartDevice ?? recordStartDevice;
        var effectiveDefVer = prepared.DefinitionVersionId;
        var effectiveCaps = prepared.Capabilities;
        var effectiveProto = prepared.ProtocolVersion;

        // Re-check inside the instance lock: if another cell already committed this deterministic id
        // (for example, a late INSERT committed before we acquired the lock), reuse it instead of
        // creating a duplicate.
        var already = await _instances.FindAsync(new WorkflowInstanceFilter { Id = instanceId }, lockCt)
            .ConfigureAwait(false);
        if (already is not null && !HasNoReadableDirective(already.WorkflowState))
        {
            client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
            state = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
            // Existing instance keeps its stored context device (so record keeps original StartDevice).
            effectiveStartDevice = recordStartDevice;
            effectiveDefVer = !string.IsNullOrEmpty(already.DefinitionVersionId) ? already.DefinitionVersionId : record?.DefinitionVersionId ?? effectiveDefVer;
            effectiveCaps = record?.Capabilities ?? ExtractCapabilitiesFromState(state);
            effectiveProto = record?.ProtocolVersion ?? PropString(state, PropProtocolVersion) ?? effectiveProto;
        }
        else
        {
            if (already is not null)
            {
                if (!await CanReplaceHalfMadeAsync(record, already.WorkflowState, lockCt).ConfigureAwait(false))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

                using (WorkflowStartLedgerContext.SuppressEndOnDelete())
                {
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = instanceId }, lockCt)
                        .ConfigureAwait(false);
                    await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = instanceId }, lockCt)
                        .ConfigureAwait(false);
                }
            }

            // Persist finishing device / re-admitted definition version / capabilities into the 'creating' record before saving.
            if (_startLedger is not null && record is not null
                && (!string.Equals(record.StartDevice, effectiveStartDevice, StringComparison.Ordinal)
                    || !string.Equals(record.DefinitionVersionId, effectiveDefVer, StringComparison.Ordinal)
                    || !string.Equals(record.ProtocolVersion, effectiveProto, StringComparison.Ordinal)))
            {
                var stillCreating = await _startLedger.TryUpdateCreatingAsync(
                    poolWire, request.Caller.TenantId, request.RunId, effectiveStartDevice, effectiveDefVer, lockCt,
                    capabilities: effectiveCaps, protocolVersion: effectiveProto)
                    .ConfigureAwait(false);
                if (!stillCreating)
                {
                    return await ResolveFailedMarkCreatedAsync(
                        instanceId, createdInstanceHere: false, request, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
                }
            }

            client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
            try
            {
                await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = prepared.Handle,
                    CorrelationId = request.RunId,
                    Input = prepared.Input,
                    Properties = prepared.Properties,
                }, lockCt).ConfigureAwait(false);
                createdInstanceHere = true;
            }
            catch (Exception ex) when (IsUniqueViolation(ex))
            {
                // A late INSERT of an earlier attempt committed under the same deterministic primary key.
                // Read that winning row and proceed with it instead of failing or duplicating.
                _logger.LogInformation("Brain cell start hit primary-key conflict on {InstanceId}; reading winning row", instanceId);
                effectiveStartDevice = recordStartDevice;
            }

            state = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
        }

        _logger.LogDebug(
            "Brain cell started {WorkflowId} instance {InstanceId} for run {RunId}",
            request.WorkflowId, state.Id, request.RunId);

        // If the workflow already completed on start, transition creating -> created BEFORE
        // RespondAlreadyLockedAsync marks it ended so the state machine always follows
        // creating -> created -> ended and this first call gets repeated=false.
        bool? preMovedToCreated = null;
        if (state.Status == WorkflowStatus.Finished && _startLedger is not null)
        {
            preMovedToCreated = await _startLedger.TryMarkCreatedAsync(
                poolWire, request.Caller.TenantId, request.RunId, state.Id, firstBookmarkId: null, lockCt,
                startDevice: effectiveStartDevice, definitionVersionId: effectiveDefVer,
                capabilities: effectiveCaps, protocolVersion: effectiveProto)
                .ConfigureAwait(false);
            if (!preMovedToCreated.Value)
            {
                return await ResolveFailedMarkCreatedAsync(
                    state.Id, createdInstanceHere, request, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
            }
        }

        var response = await RespondAlreadyLockedAsync(client, state, lockCt, IsTempRetryEnabled(state, request.Capabilities))
            .ConfigureAwait(false);
        var startDecisionAllowed = !response.Ok
            || response.Value!.Decision is InternalCellDecision.Execute
            || (request.WorkflowId == DesktopTriagePolicy.WorkflowId
                && response.Value.Decision is InternalCellDecision.Complete)
            || (prepared.IsCatalog
                && response.Value.Decision is InternalCellDecision.AwaitHuman or InternalCellDecision.Complete
                    or InternalCellDecision.SpawnSubWorkflows)
            || (prepared.FullV3Active && response.Value.Decision is InternalCellDecision.AwaitHuman
                or InternalCellDecision.Halt or InternalCellDecision.Complete);
        if (!startDecisionAllowed)
        {
            _logger.LogError("Brain cell start of {WorkflowId} did not suspend on a first step", request.WorkflowId);
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "start_without_step");
        }

        if (response.Ok)
        {
            var after = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
            var firstBm = after.Status == WorkflowStatus.Finished ? null : response.Value!.BookmarkToken;
            var movedToCreated = preMovedToCreated ?? (_startLedger is null
                || await _startLedger.TryMarkCreatedAsync(
                    poolWire, request.Caller.TenantId, request.RunId, after.Id, firstBm, lockCt,
                    startDevice: effectiveStartDevice, definitionVersionId: effectiveDefVer,
                    capabilities: effectiveCaps, protocolVersion: effectiveProto)
                    .ConfigureAwait(false));
            if (!movedToCreated)
            {
                return await ResolveFailedMarkCreatedAsync(
                    after.Id, createdInstanceHere, request, hasStartHash, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
            }
            if (after.Status == WorkflowStatus.Finished)
                await MarkRootEndedIfFinishedAsync(after, lockCt).ConfigureAwait(false);
            return WithReplayMetadata(
                response, hasStartHash, repeated: false, effectiveStartDevice,
                effectiveCaps, effectiveProto, record?.OwnerSince ?? 0, after);
        }
        return response;
    }

    /// <summary>
    /// Handles a failed <c>creating -> created</c> transition: never answers 200 blindly.
    /// If the record is now gone (seat erased) or <c>ended</c>, removes any instance just created
    /// by this call and answers from the current state. If another cell already moved it to
    /// <c>created</c>, classifies from the winning record and instance state.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> ResolveFailedMarkCreatedAsync(
        string instanceId,
        bool createdInstanceHere,
        InternalCellStartRequest request,
        bool hasStartHash,
        bool enforceDeviceOwner,
        bool isStartOnce,
        CancellationToken lockCt)
    {
        if (_startLedger is null)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

        var current = await _startLedger.FindAsync(_options.Pool.ToWire(), request.Caller.TenantId, request.RunId, lockCt)
            .ConfigureAwait(false);
        if (current is null)
        {
            if (createdInstanceHere)
                await DeleteOrphanCreatedInstanceBestEffortAsync(instanceId, lockCt).ConfigureAwait(false);
            return await RecordMissingResultAsync(request.Caller, lockCt).ConfigureAwait(false);
        }

        if (current.State == StartLedgerState.Ended)
        {
            if (createdInstanceHere)
                await DeleteOrphanCreatedInstanceBestEffortAsync(instanceId, lockCt).ConfigureAwait(false);

            if (ClassifyKnownRecord(current, request, hasStartHash) is { } endedResult)
                return endedResult;
            return WithReplayMetadata(
                BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished"),
                hasStartHash, repeated: true, current.StartDevice);
        }

        // Another cell won creating -> created: classify from the winning record and instance.
        return await HandleKnownLockedAsync(
            current, request, RootWorkflows.GetValueOrDefault(request.WorkflowId, request.WorkflowId),
            hasStartHash, enforceDeviceOwner, isStartOnce, lockCt).ConfigureAwait(false);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> RecordMissingResultAsync(
        InternalCaller caller, CancellationToken ct)
    {
        if (_seatEraseMark is not null && !string.IsNullOrEmpty(caller.SeatId)
            && await _seatEraseMark.IsSeatErasedAsync(_options.Pool.ToWire(), caller.TenantId, caller.SeatId, ct)
                .ConfigureAwait(false))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, SeatErasedError);
        return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
    }

    private async Task DeleteOrphanCreatedInstanceBestEffortAsync(string instanceId, CancellationToken ct)
    {
        try
        {
            await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = instanceId }, ct)
                .ConfigureAwait(false);
            await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = instanceId }, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not remove orphaned instance {InstanceId} after creating -> created failed ({Error})",
                instanceId, ex.GetType().Name);
        }
    }

    /// <summary>Builds the start response while the caller already holds <c>workflow-instance:{state.Id}</c>.</summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAlreadyLockedAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken lockCt, bool tempRetryOn = false)
    {
        var response = await RespondAsync(client, state, lockCt, tempRetryOn).ConfigureAwait(false);
        if (response.Value is { } answer)
        {
            if (PropString(state, PropDeliversChanges) is { } delivers) answer.DeliversChanges = delivers == "true";
            if (PropString(state, PropApprovalChanges) == "true") answer.ApprovalChanges = true;
        }
        return response;
    }

    // ── what a client may start: shared by a start and the catalog ──────

    private BrainCellResult<InternalCellDirectiveResponse> NotStartableHere(bool isStartOnce, string workflowId, BrainFlowSet? flows)
    {
        if (isStartOnce)
        {
            var isKnownFlow = BrainCellFlowRegistry.IsCodedRoot(workflowId)
                || (flows is not null && flows.Index.FlowIds.Contains(workflowId));
            if (!isKnownFlow || _options.Pool != CellPool.Desktop)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "workflow_not_found");
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "CELL.UNSUPPORTED_IN_POOL");
        }
        return _options.Pool == CellPool.Desktop
            ? BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "CELL.UNSUPPORTED_IN_POOL")
            : BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_workflow");
    }

    /// <summary>Desktop-only flows belong to a Desktop thread: they need its run context and protocol v2 or later.</summary>
    /// <param name="file">The version that starts; null before it is known, which only a coded root can do without.</param>
    private static BrainCellResult<InternalCellDirectiveResponse>? DesktopThreadProblem(InternalCellStartRequest request, BrainFlowFile? file)
        => BrainCellFlowRegistry.IsDesktopOnly(request.WorkflowId, file) && request.RunContext is null
            ? BrainCellResult<InternalCellDirectiveResponse>.Fail(400, RunContextRules.InvalidCode)
            : SpeaksProtocolOf(request.WorkflowId, file, request.ProtocolVersion) ? null
            : BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "protocol_v2_required");

    /// <summary>Desktop-only flows and the repo flows need protocol v2 or later.</summary>
    private static bool SpeaksProtocolOf(string workflowId, BrainFlowFile? file, string? protocolVersion)
        => BrainCellProtocolVersion.IsAtLeastV2(protocolVersion)
           || !(BrainCellFlowRegistry.IsDesktopOnly(workflowId, file) || RepoGitPolicy.IsRepoWorkflow(workflowId));

    private static bool IsSwitchedOff(BrainFlowSet? flows, string definitionId) => flows?.Index.Disabled.Contains(definitionId) == true;

    /// <summary>
    /// The first flow a new run of <paramref name="flow"/> would start, at any depth, that is switched off; null when
    /// there is none. A run already going keeps the versions it pinned, and is not asked.
    /// </summary>
    private async Task<string?> SwitchedOffBelowAsync(
        BrainFlowSet? flows, ResolvedFlow flow, CancellationToken ct, ILookup<string, WorkflowDefinition>? loaded = null, HashSet<string>? seen = null,
        bool settlesRequirements = true)
    {
        if (flows is null || flows.Index.Disabled.Count == 0 || flow.File is not { } file) return null;
        seen ??= new HashSet<string>(StringComparer.Ordinal);
        if (!seen.Add(file.Key)) return null;
        var spec = FactsOf(flow)?.Spec;
        foreach (var (subId, declared) in file.Subflows)
        {
            if (BrainFlowSubflows.IsOnlyOffered(file, spec, subId)) continue;
            if (IsSwitchedOff(flows, subId)) return subId;
            var range = BrainFlowSubflows.PinOf(file, spec, subId) is { } exact ? FlowVersionRange.Parse(exact.ToString()!) : declared;
            if (await ResolveFlowAsync(flows, subId, range, ct, loaded, settlesRequirements).ConfigureAwait(false) is { } sub
                && await SwitchedOffBelowAsync(flows, sub, ct, loaded, seen, settlesRequirements).ConfigureAwait(false) is { } below) return below;
        }
        return null;
    }

    /// <param name="Properties">The run property of each capability it needs; the client has them all.</param>
    /// <param name="RefusalFlows">The client can run every flow a disputed refusal starts. When it cannot, those outcomes stay the person's and the run starts all the same.</param>
    /// <param name="CallCapabilities">The capabilities of the shared flows of the client and of the calls with one of their own; the client has them all. Null without one.</param>
    private sealed record StartNeeds(Dictionary<string, PinnedSubflow> Subflows, IReadOnlyList<string> Properties, bool DeliversChanges, Dictionary<string, string>? Prompts,
        List<string>? CallCapabilities, bool RefusalFlows);

    /// <summary>Pins the flows below <paramref name="flow"/> and checks that the client has every capability any of them needs.</summary>
    private async Task<(StartNeeds? Needs, BrainCellResult<InternalCellDirectiveResponse>? Refused)> CheckNeedsAsync(
        BrainFlowSet? flows, ResolvedFlow flow, IReadOnlyList<string>? capabilities, CancellationToken ct, ILookup<string, WorkflowDefinition>? loaded = null)
    {
        var (subflows, unavailable) = await PinSubflowsAsync(flows, flow, ct, loaded: loaded, settlesRequirements: SettlesRequirements(capabilities)).ConfigureAwait(false);
        if (unavailable is not null) return (null, unavailable);
        // The flows of a refusal are left out: without them the run is as good for an older client as it was.
        var below = subflows.Values.Where(s => !s.RefusalFlow).ToList();
        var prompts = PromptsOf(flows, flow, below);
        var needed = new (bool Needed, string Property, string Capability)[]
        {
            (RepeatsPerTarget(flow) || below.Any(s => s.ForEach), PropForEach, BrainCellCapabilities.ForEach),
            (NeedsCallsAndFill(flow) || below.Any(s => s.CallsAndFill), PropCallsAndFill, BrainCellCapabilities.CallsAndFill),
            (HasSeats(flow) || below.Any(s => s.Seats), PropSeats, BrainCellCapabilities.Seats),
            (RunsFlowPerTarget(flow) || below.Any(s => s.ForEachFlows), PropForEachFlows, BrainCellCapabilities.ForEachFlows),
            (prompts is not null, PropPrompts, BrainCellCapabilities.StagePrompts),
            (NeedsDataCalls(flow) || below.Any(s => s.DataCalls), PropDataCalls, BrainCellCapabilities.DataCalls),
            (PublishesRelease(flow) || below.Any(s => s.ReleasePublish), PropReleasePublish, BrainCellCapabilities.ReleasePublish),
            (HasReadOnlySteps(flow) || below.Any(s => s.ReadOnlySteps), PropReadOnlySteps, BrainCellCapabilities.ReadOnlySteps),
            (NeedsPrDelivery(flow) || below.Any(s => s.PrDelivery), PropPrDelivery, BrainCellCapabilities.PrDelivery),
            (TearsDownPreview(flow) || below.Any(s => s.PreviewTeardown), PropPreviewTeardown, BrainCellCapabilities.PreviewTeardown),
            (AsksUntilAnswered(flow) || below.Any(s => s.AsksUntilAnswered), PropRequirementsSettledBy, BrainCellCapabilities.RequirementsSettledBy),
        }.Where(n => n.Needed).ToList();
        var calls = CallCapabilitiesOf(flow, below);
        if (needed.Select(n => n.Capability).Concat(calls ?? new()).Any(c => !BrainCellCapabilities.Has(capabilities, c)))
            return (null, BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required"));
        return (new StartNeeds(subflows, needed.Select(n => n.Property).ToList(), Delivers(flow) || subflows.Values.Any(s => s.DeliversChanges), prompts, calls,
            BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RefusalFlows)
            && RefusalFlowsIn(subflows.Values).SelectMany(CapabilitiesOf).All(c => BrainCellCapabilities.Has(capabilities, c))), null);
    }

    private static IEnumerable<PinnedSubflow> RefusalFlowsIn(IEnumerable<PinnedSubflow> pins)
        => pins.SelectMany(p => p.RefusalFlow ? new[] { p } : RefusalFlowsIn(p.Subflows?.Values ?? Enumerable.Empty<PinnedSubflow>()));

    /// <summary>What a pinned flow, with the ones below it, needs of the client.</summary>
    private static IEnumerable<string> CapabilitiesOf(PinnedSubflow s)
        => new (bool Needed, string Capability)[]
            {
                (s.ForEach, BrainCellCapabilities.ForEach), (s.CallsAndFill, BrainCellCapabilities.CallsAndFill), (s.Seats, BrainCellCapabilities.Seats),
                (s.ForEachFlows, BrainCellCapabilities.ForEachFlows), (s.Prompts is not null, BrainCellCapabilities.StagePrompts),
                (s.DataCalls, BrainCellCapabilities.DataCalls), (s.ReleasePublish, BrainCellCapabilities.ReleasePublish),
                (s.ReadOnlySteps, BrainCellCapabilities.ReadOnlySteps), (s.PrDelivery, BrainCellCapabilities.PrDelivery),
                (s.PreviewTeardown, BrainCellCapabilities.PreviewTeardown), (s.AsksUntilAnswered, BrainCellCapabilities.RequirementsSettledBy),
            }.Where(n => n.Needed).Select(n => n.Capability).Concat(s.CallCapabilities ?? new());

    public async Task<BrainCellResult<WorkflowCatalogResponse>> CatalogAsync(InternalCellCatalogRequest request, CancellationToken ct)
    {
        if (_flowStore.Unavailable is { } reason)
        {
            _logger.LogWarning("Brain cell cannot list its flows: {Reason}", reason);
            return BrainCellResult<WorkflowCatalogResponse>.Fail(503, "flow_unavailable");
        }
        // One set for the whole answer, as for a start.
        var flows = _flowStore.Active!;
        var (protocolVersion, _) = ProtocolOf(_options, request.ProtocolVersion, request.Capabilities);
        // The rows of every flow at once, children too: the checks below then read memory only.
        var loaded = (await _definitions.FindManyAsync(new WorkflowDefinitionFilter { DefinitionIds = flows.Files.Select(f => f.FlowId).Distinct().ToList() }, ct)
            .ConfigureAwait(false)).ToLookup(r => r.DefinitionId, StringComparer.Ordinal);
        var workflows = new List<WorkflowCatalogEntry>();
        foreach (var id in flows.Index.FlowIds.Order(StringComparer.Ordinal))
        {
            if (!BrainCellFlowRegistry.MayStart(flows, id, _options.Pool)) continue;
            if (await ResolveFlowAsync(flows, id, range: null, ct, loaded, SettlesRequirements(request.Capabilities)).ConfigureAwait(false) is not { Row: { } row, File: { } file } flow) continue;
            if (!SpeaksProtocolOf(id, file, request.ProtocolVersion)) continue;
            if ((await CheckNeedsAsync(flows, flow, request.Capabilities, ct, loaded).ConfigureAwait(false)).Needs is not { } needs) continue;
            workflows.Add(new WorkflowCatalogEntry
            {
                Id = id,
                Title = row.Name is { Length: > 0 } name ? name : id,
                WorkflowVersion = VersionText(row.DefinitionId, row.Version),
                DeliversChanges = needs.DeliversChanges,
                Roles = _flowStore.FactsOf(file).RolesFor(protocolVersion),
                Available = !IsSwitchedOff(flows, id) && await SwitchedOffBelowAsync(flows, flow, ct, loaded, settlesRequirements: SettlesRequirements(request.Capabilities)).ConfigureAwait(false) is null,
            });
        }
        return BrainCellResult<WorkflowCatalogResponse>.Success(new WorkflowCatalogResponse { PackVersion = _options.PackVersion, Workflows = workflows });
    }

    // ── disputed refusals of a client that stops supporting them ────────

    /// <summary>Test seam: runs after the support was taken off a run and before what was open is ended.</summary>
    internal Action? AfterSupportTakenOffForTesting { get; set; }

    private enum LostSupport { Nothing, Flows, Disputes }

    /// <summary>
    /// The run was started by a client that can change something at an approval, and this request did not explicitly declare it:
    /// an older client (or a rolled-back gateway that omits the flag) would show a question with a choice it does not know, or send
    /// an old result again for new work. The run stays as it is. Runs that never opted in are unaffected.
    /// </summary>
    /// <param name="state">The run.</param>
    /// <param name="declared">Whether the client declared <c>approval_changes</c>; must be explicitly <c>true</c> for opted-in unfinished runs.</param>
    private static bool LacksApprovalChanges(WorkflowState state, bool? declared)
        => declared != true && state.Status != WorkflowStatus.Finished && PropString(state, PropApprovalChanges) == "true";

    /// <summary>True for the coded flows that commit or deliver, and for a flow that has one of them below it.</summary>
    private static bool AsksForApprovals(string flowId, IReadOnlyDictionary<string, PinnedSubflow>? below)
        => flowId is DesktopCyclePolicy.RootWorkflowId or DesktopCyclePolicy.ChildWorkflowId or DesktopCodingPolicy.WorkflowId or DesktopDebugPolicy.WorkflowId
           || below?.Any(f => AsksForApprovals(f.Key, f.Value.Subflows)) == true;

    /// <summary>What the client stopped supporting. Also when an earlier request took it off and was cut off before it ended what was open.</summary>
    /// <param name="capabilities">Null when the client did not say.</param>
    private static LostSupport LostBy(WorkflowState state, IReadOnlyList<string>? capabilities)
    {
        if (capabilities is null) return LostSupport.Nothing;
        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        return Lost(PropRefusalDispute, BrainCellCapabilities.RefusalDispute, IsAtRefusalFlow(directive) || IsAboutADispute(directive)) ? LostSupport.Disputes
            : Lost(PropRefusalFlows, BrainCellCapabilities.RefusalFlows, IsAtRefusalFlow(directive)) ? LostSupport.Flows : LostSupport.Nothing;

        bool Lost(string property, string capability, bool open)
            => !BrainCellCapabilities.Has(capabilities, capability) && PropString(state, property) is var on && (on == "true" || (on == "false" && open));
    }

    /// <summary>
    /// While a flow of a disputed refusal runs, the client names that flow's run, or one below it. Without the support the coding run
    /// above it goes on without the flow, which is cancelled. The caller holds no lock: this takes the coding run's first and those
    /// below it after, the order every other request has.
    /// </summary>
    private async Task<(int Status, string Code)?> EndRefusalFlowAboveAsync(string instanceId, InternalCaller caller, IReadOnlyList<string>? capabilities, CancellationToken ct)
    {
        if (capabilities is null || (BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RefusalDispute) && BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RefusalFlows)))
            return null;
        var (_, below, error) = await LoadOwnedAsync(instanceId, caller.TenantId, caller.SeatId, ct).ConfigureAwait(false);
        if (error is null && LostTempRetryCapability(below!, capabilities))
            return (422, "client_update_required");
        while (error is null && PropString(below!, PropParentInstance) is { Length: > 0 } parentId)
        {
            var childId = below!.Id;
            (_, below, error) = await LoadOwnedAsync(parentId, caller.TenantId, caller.SeatId, ct).ConfigureAwait(false);
            if (error is null && LostTempRetryCapability(below!, capabilities))
                return (422, "client_update_required");
            if (error is not null || !IsAtFlow(below!, childId)) continue;
            return await WithInstanceLockAsync(parentId, ct, async () =>
            {
                var (parentClient, parent, gone) = await LoadOwnedAsync(parentId, caller.TenantId, caller.SeatId, ct).ConfigureAwait(false);
                if (gone is null && LostTempRetryCapability(parent!, capabilities))
                    return (422, "client_update_required");
                // It may have moved on before the lock. A run for a newer cell stays as it is.
                if (gone is null && NeedsNewerCell(parent!) is null)
                {
                    (parent, _) = await FinishStoredClaimAsync(parentClient!, parent!, ct).ConfigureAwait(false);
                    if (IsAtFlow(parent, childId) && LostBy(parent, capabilities) is var lost and not LostSupport.Nothing)
                        await EndDisputesAsync(parentId, lost, ct).ConfigureAwait(false);
                }
                return Unavailable(gone);
            }).ConfigureAwait(false);
        }
        return Unavailable(error);

        static (int Status, string Code)? Unavailable((int Status, string Code)? e) => e is { Status: 503 } ? e : null;

        bool IsAtFlow(WorkflowState parent, string childId)
            => parent.Status != WorkflowStatus.Finished && PropString(parent, PropWorkflowId) == DesktopCodingPolicy.WorkflowId && !IsCatalogRun(parent)
               && DesktopStepMailbox.Read(Prop(parent, DesktopStepMailbox.DirectiveProperty)) is var directive
               && IsAtRefusalFlow(directive) && OpenChildIds(parent, directive).Contains(childId, StringComparer.Ordinal);
    }

    /// <summary>The run waits for the flow a disputed refusal started, or is about to start it.</summary>
    private static bool IsAtRefusalFlow(DesktopStepDirective? directive)
        => directive is { SubFlow: true, StageId: DesktopCodingPolicy.RefusalFlow };

    /// <summary>The run waits on the check of a disputed refusal, or on the decision about it.</summary>
    private static bool IsAboutADispute(DesktopStepDirective? directive)
        => directive is { Kind: DesktopDirectiveKinds.AwaitHuman, WaitReasonCode: DesktopCodingPolicy.RefusalDisputed }
            or { Kind: DesktopDirectiveKinds.Execute, StageId: DesktopCodingPolicy.VerifyRefusal };

    /// <summary>
    /// Switches disputes, or only the flows they start, off for the rest of the run and the runs below it. An open one ends,
    /// with its flow: the refusal stands, and the stage runs again as a normal retry. The caller holds the run's lock.
    /// </summary>
    /// <returns>The run as it is now, and whether it moved on from the step or question it was at.</returns>
    private async Task<(WorkflowState State, bool Moved)> EndDisputesAsync(string instanceId, LostSupport lost, CancellationToken ct)
    {
        var client = await _runtime.CreateClientAsync(instanceId, ct).ConfigureAwait(false);
        var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
        if (state.Status == WorkflowStatus.Finished) return (state, false);
        // Finish any already-accepted stored input BEFORE turning dispute support off or recursing
        // into children, so an accepted choice (e.g. abort) executes under the capabilities it was accepted with.
        var (afterStored, finishedStored) = await FinishStoredClaimAsync(client, state, ct).ConfigureAwait(false);
        state = afterStored;
        if (state.Status == WorkflowStatus.Finished) return (state, finishedStored is not null);
        // The ones below first, so a request that is cut off here comes back for them.
        foreach (var child in await ChildrenOfAsync(new[] { instanceId }, ct).ConfigureAwait(false))
            await WithInstanceLockAsync(child.Id, ct, () => EndDisputesAsync(child.Id, lost, ct)).ConfigureAwait(false);
        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        var moves = PropString(state, PropWorkflowId) == DesktopCodingPolicy.WorkflowId && !IsCatalogRun(state)
                    && directive?.BookmarkId is not null && (IsAtRefusalFlow(directive) || (lost == LostSupport.Disputes && IsAboutADispute(directive)));
        state.Properties[PropRefusalFlows] = "false";
        if (lost == LostSupport.Disputes) state.Properties[PropRefusalDispute] = "false";
        await client.ImportStateAsync(state, ct).ConfigureAwait(false);
        if (!moves) return (state, finishedStored is not null);
        AfterSupportTakenOffForTesting?.Invoke();
        _logger.LogInformation("Brain cell ends the disputed refusal of instance {InstanceId}: its client no longer supports it", instanceId);
        if (IsAtRefusalFlow(directive))
            foreach (var childId in OpenChildIds(state, directive))
                await CancelChildAsync(state, childId, Ending.ClientUnsupported, ct).ConfigureAwait(false);
        var input = directive!.Kind == DesktopDirectiveKinds.AwaitHuman
            ? new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputHumanWaitId] = directive.WaitId!,
                [DesktopStepMailbox.InputHumanChoice] = DesktopCodingPolicy.ChoiceUnsupported,
                [DesktopStepMailbox.InputHumanAnsweredBy] = "auto",
            }
            : new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputReceipt] = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed }),
                // At a flow: it has no result, or never started.
                [DesktopStepMailbox.InputChildren] = "[]",
                [DesktopStepMailbox.InputSpawnedChildIds] = "[]",
            };
        if (await ResumeAsync(client, state, directive.BookmarkId!, input, ct, allowUnclaimedWithoutSwitch: true).ConfigureAwait(false) is { } failed)
            throw new InvalidOperationException($"the disputed refusal could not be ended: {failed.Code}");
        return (await client.ExportStateAsync(ct).ConfigureAwait(false), true);
    }

    // ── next-step ───────────────────────────────────────────────────────

    private async Task<bool> IsOwnerSinceStalePreCheckAsync(
        string tenantId, string runId, long? requestOwnerSince, CancellationToken ct)
    {
        if (requestOwnerSince is null || _startLedger is null || string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(runId))
            return false;
        var record = await _startLedger.FindAsync(_options.Pool.ToWire(), tenantId, runId, ct).ConfigureAwait(false);
        return record is not null && requestOwnerSince.Value < record.OwnerSince;
    }

    /// <summary>
    /// Enforces monotonic ownership on next-step, respond, and cancel-by-token under the
    /// instance lock before any new claim is written. For children, reads the root's start record.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>?> CheckOwnerSinceAsync(
        WorkflowState state, long? requestOwnerSince, CancellationToken ct)
    {
        if (requestOwnerSince is null || _startLedger is null) return null;
        var pool = PropString(state, PropPool) ?? _options.Pool.ToWire();
        var tenant = PropString(state, PropTenant);
        var runId = PropString(state, PropRunId) ?? state.CorrelationId;
        if (string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(runId)) return null;
        var record = await _startLedger.FindAsync(pool, tenant, runId, ct).ConfigureAwait(false);
        if (record is not null && requestOwnerSince.Value < record.OwnerSince)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_replaced");
        return null;
    }

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(
        InternalCellNextStepRequest request, CancellationToken ct)
    {
        if (request.Receipt is { } receipt)
        {
            if (receipt.ChildSummaries is { Count: > 0 })
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "raw_child_summaries_forwarded");
            if (!BrainCellValidation.IsValidAutonomyDial(receipt.AutonomyDial))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_autonomy_dial");
            if (BrainCellValidation.ValidateHygieneCounts(receipt.Hygiene) is { } hygieneErr)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, hygieneErr);
            if (receipt.Result is { } result && !CatalogIds.IsValid(result))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_result");
            if (receipt.Report is { } report && !CatalogReport.IsWellFormed(report))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_report");
            if (receipt.Hashes is { } hashes && !CatalogFlowPolicy.AreWellFormedHashes(hashes))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_hashes");
        }

        if (!await IsOwnerSinceStalePreCheckAsync(request.Caller.TenantId, request.RunId, request.OwnerSince, ct).ConfigureAwait(false)
            && await EndRefusalFlowAboveAsync(request.ElsaInstanceId, request.Caller, request.Capabilities, ct).ConfigureAwait(false) is { } unavailable)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(unavailable.Status, unavailable.Code);
        return await WithInstanceLockResultAsync(request.ElsaInstanceId, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (state!.Status == WorkflowStatus.Finished)
            {
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
            }
            if (LacksApprovalChanges(state, request.ApprovalChanges))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
            // Before anything changes: the run stays as it is for a cell that can read it.
            if (UnreadablePending(state, "next-step") is { } unreadable)
                return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(unreadable);

            // Round-4 Point 6: a call without temporary_error_retry on an eligible run answers 422 client_update_required
            // BEFORE finishing any stored claim, changing anything, or showing new choices (cancelling stays possible).
            if (LostTempRetryCapability(state, request.Capabilities))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");

            if (StoredClaimFinisher.HasPending(state.Id))
            {
                Dictionary<string, object>? incomingInput = null;
                if (string.Equals(WorkflowRunClaimContext.CurrentLeaseFor(state.Id)?.PreviousClaimedBookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                    (incomingInput, _) = await TryBuildNextStepInputAsync(state, DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty)), request, lockCt).ConfigureAwait(false);
                FinishedStoredClaim? finished;
                (state, finished) = await FinishStoredClaimAsync(client!, state, lockCt).ConfigureAwait(false);
                if (finished is not null && incomingInput is not null
                    && string.Equals(finished.BookmarkId, request.BookmarkToken, StringComparison.Ordinal)
                    && ClaimInputCodec.InputsMatch(finished.StoredInputJson, incomingInput))
                    return await RespondAsync(client!, state, lockCt, IsTempRetryEnabled(state, request.Capabilities)).ConfigureAwait(false);
                if (state.Status == WorkflowStatus.Finished)
                {
                    await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
                }
            }

            // Reject stale owner_since under the instance lock before any state change or claim write.
            if (await CheckOwnerSinceAsync(state, request.OwnerSince, lockCt).ConfigureAwait(false) is { } replaced)
                return replaced;

            if (LostBy(state, request.Capabilities) is var lost and not LostSupport.Nothing)
            {
                var (updated, moved) = await EndDisputesAsync(state.Id, lost, lockCt).ConfigureAwait(false);
                // Its step was about the dispute, which is over: the client gets what the run asks now.
                if (moved) return await RespondAsync(client!, updated, lockCt, IsTempRetryEnabled(updated, request.Capabilities)).ConfigureAwait(false);
                state = updated;
            }
            var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
            var (input, inputError) = await TryBuildNextStepInputAsync(state, directive, request, lockCt).ConfigureAwait(false);
            if (inputError is not null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(inputError.Value.Status, inputError.Value.Code);

            var resumed = await ResumeAsync(client!, state, directive!.BookmarkId!, input!, lockCt).ConfigureAwait(false);
            if (resumed is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumed.Value.Status, resumed.Value.Code);

            var next = await client!.ExportStateAsync(lockCt).ConfigureAwait(false);
            return await RespondAsync(client, next, lockCt, IsTempRetryEnabled(next, request.Capabilities)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task<(Dictionary<string, object>? Input, (int Status, string Code)? Error)> TryBuildNextStepInputAsync(
        WorkflowState state, DesktopStepDirective? directive, InternalCellNextStepRequest request, CancellationToken ct)
    {
        if (directive?.BookmarkId is null)
            return (null, (409, "no_pending_step"));
        if (directive.Kind == DesktopDirectiveKinds.AwaitHuman)
            return (null, (409, "awaiting_human"));
        var tempRetryOn = IsTempRetryEnabled(state, request.Capabilities);
        if (directive.Kind == DesktopDirectiveKinds.RetryWait)
            return (null, (409, tempRetryOn ? "retry_waiting" : "no_pending_step"));
        if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
            return (null, (409, "stale_bookmark"));
        if (!string.Equals(directive.StageId, request.StageId, StringComparison.Ordinal))
            return (null, (409, "stage_mismatch"));
        // Every workflow but a catalog flow would keep it as it is, so it must be a closed code, where it means something.
        if (request.Receipt.ReasonCode is { } reasonCode
            && !((CatalogFillReasons.IsKnown(reasonCode) || reasonCode == CatalogFlowPolicy.ReasonPromptInvalid) && IsCatalogRun(state))
            && !(tempRetryOn && StepErrorClassifier.IsKnownReasonCode(reasonCode)))
            return (null, (400, "invalid_reason_code"));
        // Contract: retry_after_ms only on temporary failures, not negative.
        if (request.Receipt.RetryAfterMs is { } raMs
            && (!tempRetryOn || raMs < 0 || request.Receipt.Status != ReceiptStatus.Failed || !StepErrorClassifier.IsTemporaryCode(request.Receipt.ReasonCode)))
            return (null, (400, "invalid_receipt"));
        if (UnaskedField(directive, request.Receipt) is { } unasked)
            return (null, (400, unasked));

        var workflowId = PropString(state, PropWorkflowId);
        if (request.Receipt is not { Refusal: null, Dispute: null, Verification: null } && (workflowId != DesktopCodingPolicy.WorkflowId || IsCatalogRun(state)))
            return (null, (400, "unexpected_dispute"));
        var receiptJson = workflowId switch
        {
            // First: the version decides, not the id. A catalog flow may also name any stage "accept".
            _ when IsCatalogRun(state) => CatalogFlowPolicy.ReceiptJsonFor(request.Receipt),
            DesktopRequirementsPolicy.WorkflowId => DesktopRequirementsPolicy.ReceiptJsonFor(request.Receipt),
            DesktopCodingPolicy.WorkflowId => DesktopCodingPolicy.ReceiptJsonFor(directive.StageId, request.Receipt),
            DesktopDebugPolicy.WorkflowId => DesktopDebugPolicy.ReceiptJsonFor(request.Receipt, directive.StageId, PropString(state, PropApprovalChanges) == "true"),
            _ when directive.StageId == DesktopCyclePolicy.Accept => DesktopCyclePolicy.AcceptanceReceiptJson(request.Receipt),
            DesktopTriagePolicy.WorkflowId => DesktopTriagePolicy.ReceiptJsonFor(request.Receipt, directive.StageId),
            var id when RepoGitPolicy.IsRepoWorkflow(id) => RepoGitPolicy.ReceiptJsonFor(directive.StageId!, request.Receipt),
            _ => BrainCellWire.Serialize(request.Receipt),
        };
        if (receiptJson is null)
            return (null, (400, "invalid_receipt"));
        if (tempRetryOn)
            receiptJson = AttachRetryReceiptFields(receiptJson, request.Receipt);
        var input = new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputReceipt] = receiptJson,
        };
        // Leave temporary_error_retry input keys out when off so stored claims match without them.
        if (tempRetryOn)
        {
            input[DesktopStepMailbox.InputTemporaryErrorRetry] = "true";
            input[DesktopStepMailbox.InputReceiptAcceptedAtMs] = _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            var preClassified = StepErrorClassifier.Classify(BrainCellWire.Serialize(request.Receipt));
            input[DesktopStepMailbox.InputPreClassifiedError] = JsonSerializer.Serialize(preClassified, BrainCellWire.Options);
        }

        switch (directive.Kind)
        {
            case DesktopDirectiveKinds.Execute:
                if (request.Children is { Count: > 0 })
                    return (null, (400, "children_only_at_fan_in"));
                break;

            case DesktopDirectiveKinds.AwaitChildren:
                var fanIn = await VerifyFanInAsync(state, directive, request, ct).ConfigureAwait(false);
                if (fanIn.Error is not null)
                    return (null, fanIn.Error);
                input[DesktopStepMailbox.InputChildren] = JsonSerializer.Serialize(fanIn.Results, DesktopStepMailbox.Json);
                if (directive is { SubFlow: true, ForEachJson: not null })
                    input[DesktopStepMailbox.InputReceipt] = CatalogFlowPolicy.ChildrenReceiptJson(
                        request.Receipt, directive.ChildRequests!, directive.ChildInstanceIds!, fanIn.Results);
                else if (directive.SubFlow)
                    input[DesktopStepMailbox.InputReceipt] = CatalogFlowPolicy.ChildReceiptJson(request.Receipt, fanIn.Results.Single());
                break;

            default:
                return (null, (409, "no_pending_step"));
        }

        return (input, null);
    }

    /// <summary>
    /// Only a step with <c>for_each</c> reports items, and only a well-formed list, and so do the children of a
    /// stage with <c>for_each</c>; only one with <c>count_targets</c> reports a number of targets, one with
    /// <c>output</c> has a report, and one with <c>hash</c> has hashes. What is left out is the policy's to judge.
    /// </summary>
    private static string? UnaskedField(DesktopStepDirective directive, StepReceipt receipt)
    {
        var perTarget = directive is { Kind: DesktopDirectiveKinds.AwaitChildren, SubFlow: true, ForEachJson: not null };
        if (perTarget)
        {
            if (receipt.Items is not { } ended || !CatalogTargets.AreValidFor(ended, directive.ChildRequests!.Select(c => c.Target!.Value).ToList())) return "invalid_items";
            // A failure without a part that failed: the cell could not say what a person should start again.
            if (ended.All(i => i.Status == CatalogTargets.Succeeded)
                && WaitForDesktopStepActivity.OutcomeForReceipt(BrainCellWire.Serialize(receipt)) != WaitForDesktopStepActivity.OutcomeSucceeded) return "invalid_items";
        }
        var promptReason = receipt.ReasonCode == CatalogFlowPolicy.ReasonPromptInvalid;
        if (!promptReason && receipt is { Items: null, Report: null, Hashes: null, Calls: null, Votes: null, Targets: null }) return null;
        var step = directive is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } json } ? BrainCellWire.Deserialize<InternalStep>(json) : null;
        if (promptReason && (receipt.Status != ReceiptStatus.Failed || step?.Prompt is null)) return "unexpected_reason_code";
        if (receipt.Targets is { } targets)
        {
            if ((step?.CountTargets ?? directive.CountTargets) != true) return "unexpected_targets";
            if (targets is < 0 or > CatalogReport.MaxCount) return "invalid_targets";
        }
        if (receipt.Items is { } items && !perTarget)
        {
            if (step?.ForEach is not { } each) return "unexpected_items";
            if (!CatalogTargets.AreValid(items, each.Max)) return "invalid_items";
        }
        if (receipt.Calls is { } calls)
        {
            if (step?.AfterCalls is not { } count) return "unexpected_calls";
            if (!CatalogCalls.AreValid(calls, count)) return "invalid_calls";
        }
        if (receipt.Votes is { } votes)
        {
            if (step?.Seats is not { } seats) return "unexpected_votes";
            if (!votes.Fits(seats.Count)) return "invalid_votes";
        }
        if (receipt.Report is not null && step?.Output is null) return "unexpected_report";
        return receipt.Hashes is not null && step?.Hash is null ? "unexpected_hashes" : null;
    }

    // ── respond (human / orchestrator decision wait) ────────────────────

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(
        InternalCellRespondRequest request, CancellationToken ct)
    {
        if (request.ResumeState is not null)
        {
            if (!string.IsNullOrWhiteSpace(request.WaitId) || !string.IsNullOrWhiteSpace(request.Choice) || request.ReasonCode is not null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_response");
        }
        else if (string.IsNullOrWhiteSpace(request.WaitId) || string.IsNullOrWhiteSpace(request.Choice) == request.ReasonCode is null
                 || (request.ReasonCode is not null && request.Answer is not null) || request.StepWaitsForPerson is not null)
        {
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_response");
        }

        // Refuse a malformed automatic direction BEFORE any state change (including cancelling a refusal child
        // above or processing lost refusal capabilities). Check under the instance lock that it is this run's
        // own, current open wait first, then validate the form.
        if (request.ResumeState is null && request.ReasonCode is null && request.AnsweredBy != AnsweredBy.User
            && !string.IsNullOrWhiteSpace(request.Answer)
            && request.Capabilities is not null
            && !(BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RefusalDispute)
                 && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RefusalFlows)))
        {
            var preCheck = await WithInstanceLockAsync(request.ElsaInstanceId, ct, async () =>
            {
                var (_, preState, preError) = await LoadOwnedAsync(
                        request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
                    .ConfigureAwait(false);
                if (preError is null && NeedsNewerCell(preState!) is { } preTooOld) return preTooOld;
                if (preError is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(preError.Value.Status, preError.Value.Code);
                if (UnreadablePending(preState!, "respond") is { } preUnreadable)
                    return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(preUnreadable);
                if (LostTempRetryCapability(preState!, request.Capabilities))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                var preDirective = DesktopStepMailbox.Read(Prop(preState!, DesktopStepMailbox.DirectiveProperty));
                return ValidateAutomaticDirectionAnswer(preState!, preDirective, request);
            }).ConfigureAwait(false);
            if (preCheck is not null) return preCheck;
        }

        if (!await IsOwnerSinceStalePreCheckAsync(request.Caller.TenantId, request.RunId, request.OwnerSince, ct).ConfigureAwait(false)
            && await EndRefusalFlowAboveAsync(request.ElsaInstanceId, request.Caller, request.Capabilities, ct).ConfigureAwait(false) is { } unavailable)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(unavailable.Status, unavailable.Code);
        return await WithInstanceLockResultAsync(request.ElsaInstanceId, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
            if (LacksApprovalChanges(state!, request.ApprovalChanges))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
            // Before anything changes, an expiry too: the run stays as it is for a cell that can read it.
            if (UnreadablePending(state!, "respond") is { } unreadable)
                return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(unreadable);

            // Round-4 Point 6: a call without temporary_error_retry on an eligible run answers 422 client_update_required
            // BEFORE finishing any stored claim, changing anything, accepting any old resume bookmark, or showing new choices.
            if (LostTempRetryCapability(state!, request.Capabilities))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");

            // Check the run's own, current open wait and automatic direction form BEFORE finishing stored claims or processing lost refusal capabilities.
            var currentDirective = DesktopStepMailbox.Read(Prop(state!, DesktopStepMailbox.DirectiveProperty));
            if (ValidateAutomaticDirectionAnswer(state!, currentDirective, request) is { } invalidDirection)
                return invalidDirection;

            if (StoredClaimFinisher.HasPending(state!.Id) && state.Status != WorkflowStatus.Finished)
            {
                Dictionary<string, object>? incomingInput = null;
                if (request.ResumeState is null
                    && string.Equals(WorkflowRunClaimContext.CurrentLeaseFor(state.Id)?.PreviousClaimedBookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                    (incomingInput, _) = TryBuildHumanAnswerInput(state, DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty)), request);
                FinishedStoredClaim? finished;
                (state, finished) = await FinishStoredClaimAsync(client!, state, lockCt).ConfigureAwait(false);
                if (finished is not null && request.ResumeState is null
                    && string.Equals(finished.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                {
                    if (incomingInput is not null && ClaimInputCodec.InputsMatch(finished.StoredInputJson, incomingInput))
                        return await RespondAsync(client!, state, lockCt, IsTempRetryEnabled(state, request.Capabilities)).ConfigureAwait(false);
                    if (state.Status == WorkflowStatus.Finished)
                    {
                        await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
                    }
                }
            }

            // Reject stale owner_since under the instance lock before any state change or claim write.
            if (await CheckOwnerSinceAsync(state!, request.OwnerSince, lockCt).ConfigureAwait(false) is { } replaced)
                return replaced;

            if (LostBy(state!, request.Capabilities) is var lost and not LostSupport.Nothing)
            {
                var (updated, moved) = await EndDisputesAsync(state!.Id, lost, lockCt).ConfigureAwait(false);
                if (moved) return await RespondAsync(client!, updated, lockCt, IsTempRetryEnabled(updated, request.Capabilities)).ConfigureAwait(false);
                state = updated;
            }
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
                    await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                    // A resume asks where the run stands and brings nothing new, so it always hears how the run ended.
                    if (IsReplayableEnding(directive) || HasEnding(state))
                        return await RespondAsync(client!, state, lockCt, IsTempRetryEnabled(state, request.Capabilities)).ConfigureAwait(false);
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
                }

                // A wait for checks may outlast any window: the client gets its step again below.
                if (request.Expired && !(directive is not null && IsWaitingForChecks(directive)))
                {
                    if (directive?.BookmarkId is null || !IsAtClientStep(directive))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "not_resumable");
                    if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");
                    if (StepWaitsSince(state, directive) is not null)
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "awaiting_human");
                    if (BeforeChildLocksForTesting is { } hook) await hook().ConfigureAwait(false);
                    // A child's next-step and respond lock only the child. With every lock below held, no wait
                    // can open between the check and the close.
                    var refused = await WithTreeLockedAsync(new[] { state.Id }, new HashSet<string>(StringComparer.Ordinal), lockCt, async held =>
                    {
                        await FinishStoredClaimsBelowAsync(held, lockCt).ConfigureAwait(false);

                        // Somewhere below, a person has all the time there is. Only a cancel ends that.
                        if (await HasOpenEndedWaitBelowAsync(state.Id, lockCt).ConfigureAwait(false)) return (409, "awaiting_human");

                        // Check parent's bookmark & claim AND every open child recursively BEFORE closing the first child
                        // so a refusal anywhere in the tree leaves every child untouched.
                        if (await CanClaimOrReplayBookmarkAsync(client!, state, directive.BookmarkId,
                                allowUnclaimedWithoutSwitch: IsSpawningSubFlow(directive), lockCt)
                                .ConfigureAwait(false) is { } parentRefused)
                            return parentRefused;
                        if (await CloseExpiredChildrenAsync(state, OpenChildIds(state, directive), held, lockCt, checkOnly: true)
                                .ConfigureAwait(false) is { } childRefused)
                            return childRefused;

                        _logger.LogDebug(
                            "Brain cell expiring {ResumeState} instance {InstanceId} at stage {Stage}",
                            resumeState, state.Id, directive.StageId);
                        // Nothing of this run is closed yet, so the client may ask again.
                        if (await CloseExpiredChildrenAsync(state, OpenChildIds(state, directive), held, lockCt).ConfigureAwait(false) is { } notClosed) return notClosed;
                        var expiredInput = await ExpiredInputAsync(state, directive, lockCt).ConfigureAwait(false);
                        return await ResumeAsync(client!, state, directive.BookmarkId, expiredInput, lockCt,
                            allowUnclaimedWithoutSwitch: IsSpawningSubFlow(directive)).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    if (refused is not null)
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(refused.Value.Status, refused.Value.Code);

                    var finished = await client!.ExportStateAsync(lockCt).ConfigureAwait(false);
                    return await RespondAsync(client, finished, lockCt, IsTempRetryEnabled(finished, request.Capabilities)).ConfigureAwait(false);
                }

                var resumeTempRetryOn = IsTempRetryEnabled(state, request.Capabilities);
                // The client lost the answer that started a child: answer it again.
                if (directive is { SubFlow: true, BookmarkId: not null } && request.StepWaitsForPerson is null)
                    return string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal)
                        ? await RespondAsync(client!, state, lockCt, resumeTempRetryOn).ConfigureAwait(false)
                        : BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");

                // Waiting on a durable retry backoff timer: only return if eligible AND caller declared capability!
                if (directive is { Kind: DesktopDirectiveKinds.RetryWait, BookmarkId: not null } && request.StepWaitsForPerson is null)
                {
                    if (!resumeTempRetryOn)
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                    if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");
                    return Envelope(state, directive.BookmarkId, WaitRetryOf(directive));
                }

                if (directive is null || directive.Kind != DesktopDirectiveKinds.Execute
                    || directive.BookmarkId is null || directive.StepJson is null)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "not_resumable");
                if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");

                _logger.LogDebug(
                    "Brain cell resuming {ResumeState} instance {InstanceId} at stage {Stage}",
                    resumeState, state.Id, directive.StageId);
                if (request.StepWaitsForPerson is { } waits)
                    state = await NoteStepWaitAsync(client!, state, directive, waits, lockCt).ConfigureAwait(false);
                return Envelope(state, directive.BookmarkId,
                    new InternalCellDecision.Execute(await StepOfAsync(state, directive.StepJson, lockCt).ConfigureAwait(false)));
            }

            // If Elsa's durable DelayFor timer already fired and ended the run with expiry,
            // surface that clear terminal outcome to the caller instead of an opaque 409.
            if (state!.Status == WorkflowStatus.Finished)
            {
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                if (IsReplayableEnding(directive) || EndedByCell(state))
                    return await RespondAsync(client!, state, lockCt, IsTempRetryEnabled(state, request.Capabilities)).ConfigureAwait(false);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
            }

            var (input, inputError) = TryBuildHumanAnswerInput(state, directive, request);
            if (inputError is not null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(inputError.Value.Status, inputError.Value.Code);

            var resumed = await ResumeAsync(client!, state, directive!.BookmarkId!, input!, lockCt).ConfigureAwait(false);
            if (resumed is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumed.Value.Status, resumed.Value.Code);

            var next = await client!.ExportStateAsync(lockCt).ConfigureAwait(false);
            return await RespondAsync(client, next, lockCt, IsTempRetryEnabled(next, request.Capabilities)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private (Dictionary<string, object>? Input, (int Status, string Code)? Error) TryBuildHumanAnswerInput(
        WorkflowState state, DesktopStepDirective? directive, InternalCellRespondRequest request)
    {
        if (directive is null || directive.Kind != DesktopDirectiveKinds.AwaitHuman || directive.BookmarkId is null)
            return (null, (409, "not_awaiting_human"));
        if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
            return (null, (409, "stale_bookmark"));
        if (!string.Equals(directive.WaitId, request.WaitId, StringComparison.Ordinal))
            return (null, (409, "wait_id_mismatch"));

        // Not an answer: the client could not show the question, so nobody was asked.
        if (request.ReasonCode is { } notShown)
        {
            if (!CatalogFillReasons.IsKnown(notShown))
                return (null, (400, "invalid_reason_code"));
            if (!IsCatalogRun(state) || CatalogAnswerRules.TextFor(PropString(state, CatalogAnswerRules.Property), directive.WaitId) is null)
                return (null, (400, "unexpected_reason_code"));
        }

        var choice = (request.ReasonCode ?? request.Choice!).Trim().ToLowerInvariant();
        if (request.ReasonCode is null && directive.Options is { Count: > 0 }
            && !directive.Options.Any(o => string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)))
            return (null, (400, IsAboutADispute(directive) ? "outcome_not_allowed" : "invalid_choice"));

        var isCatalog = IsCatalogRun(state);
        var options = OptionsOf(state, directive);
        if (!isCatalog && (PropString(state, PropMarkedAnswers) == "true" || IsAboutADispute(directive)) && !AutomaticAnswers.Allows(options, request.AnsweredBy, choice))
            return (null, (400, "approval_requires_user"));
        if (!isCatalog && directive.StageId == DesktopCyclePolicy.Accept && choice == "accept" && request.AnsweredBy != AnsweredBy.User)
            return (null, (400, "accept_requires_user"));

        var workflowId = PropString(state, PropWorkflowId) ?? string.Empty;
        var keepCounts = PropString(state, PropKeepCountsOnAutoRetry) == "true";
        if (!isCatalog && DesktopCyclePolicy.OnlyAPersonAnswers(workflowId, directive.WaitReasonCode, keepCountsOnAutoRetry: keepCounts)
            && request.AnsweredBy != AnsweredBy.User)
            return (null, (400, "approval_requires_user"));
        // To want something else before the work goes out is the person's wish, also in a client that does not read the marks.
        if (!isCatalog && ApprovalChanges.IsChoice(choice) && request.AnsweredBy != AnsweredBy.User)
            return (null, (400, "approval_requires_user"));
        // Once the Orchestrator handed a question over, only the person answers it. An older client says "auto", so it can say "user".
        if (!isCatalog && request.AnsweredBy != AnsweredBy.User && PropString(state, AutomaticAnswers.HandedOverProperty) == "true")
            return (null, (400, "approval_requires_user"));
        // On a person-only wait, a missing author (answered_by: null) must not bypass the person-only guard.
        // Only stopping the run (authorless stop choice) or pre-v0.1.66 desktop-requirements clients
        // (TammaDesktop v0.1.59-v0.1.65 crates/tamma-brain-client/src/requirements.rs:106 hardcoded answered_by: None
        // with no declared capabilities) reach the policy; AutomaticAnswers.HandOver hands over non-stop
        // authorless retries on PersonOnly waits so they are limited like automatic retries (never unlimited).
        if (!isCatalog && request.AnsweredBy is null && PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true"
            && !AutomaticAnswers.IsStopChoice(choice)
            && !(workflowId == DesktopRequirementsPolicy.WorkflowId && PropString(state, PropClientDeclaredCapabilities) != "true"))
            return (null, (400, "approval_requires_user"));
        // Whether the person or the Orchestrator goes on decides who is asked next, so here the client has to say. Without it
        // the same wait would come back for ever. Once the Orchestrator handed it over it is the person's, for every client.
        if (!isCatalog && workflowId == DesktopRequirementsPolicy.WorkflowId && directive.WaitReasonCode == DesktopRequirementsPolicy.ReasonUnsettled
            && (request.AnsweredBy is null || (request.AnsweredBy != AnsweredBy.User && PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true")))
            return (null, (400, "approval_requires_user"));
        if (!isCatalog && workflowId == DesktopRequirementsPolicy.WorkflowId
            && choice == DesktopRequirementsPolicy.ChoiceProceed
            && request.AnsweredBy == AnsweredBy.Auto)
            return (null, (400, "proceed_requires_user"));

        var catalogRule = directive.WaitReasonCode == StepErrorClassifier.AccountLimit
            ? (PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true"
                ? CatalogAnswerRules.PersonOnly
                : CatalogAnswerRules.Orchestrator)
            : CatalogAnswerRules.For(PropString(state, CatalogAnswerRules.Property), directive.WaitId);
        if (isCatalog && request.ReasonCode is null
            && !CatalogAnswerRules.Allows(
                catalogRule, request.AnsweredBy, choice,
                options?.Any(o => o.Orchestrator && string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)) == true))
            return (null, (400, "approval_requires_user"));

        var isLoopDirectionWait = !isCatalog && DesktopLoopSettle.IsLoopDirectionWait(workflowId, directive)
            && choice == DesktopLoopSettle.ChoiceRetry;

        var input = new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputHumanWaitId] = request.WaitId!,
            [DesktopStepMailbox.InputHumanChoice] = choice,
            [DesktopStepMailbox.InputHumanAcceptedAtMs] = _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        };
        // Left out when the client did not say: nobody downstream may take that for the person.
        if (request.ReasonCode is not null || request.AnsweredBy is not null)
            input[DesktopStepMailbox.InputHumanAnsweredBy] = request.ReasonCode is null && request.AnsweredBy == AnsweredBy.User ? "user" : "auto";
        // A validated AUTOMATIC direction document hash becomes Tamma's local-direction sentence so the salted hash never enters
        // state, briefs, events, logs, or Said. A person's text is NEVER replaced or refused, even if it looks like the form.
        if (isLoopDirectionWait && request.AnsweredBy != AnsweredBy.User && DesktopLoopSettle.IsDirectionDocument(request.Answer))
            input[DesktopStepMailbox.InputHumanAnswer] = DesktopLoopSettle.DirectionIsLocal;
        // Triage, requirements, debug, catalog declarative flows, and waits with answer_stays_local
        // keep free-text answers on the computer; the cell keeps only the choice.
        else if (directive.StageId != DesktopCyclePolicy.Accept && request.Answer is not null
            && !directive.AnswerStaysLocal && !(workflowId is not null && RequestOnDeviceRoots.Contains(workflowId))
            && !isCatalog && !ApprovalChanges.IsChoice(choice))
            input[DesktopStepMailbox.InputHumanAnswer] = request.Answer;
        // A stuck fix review needs to know that a direction was given. Its words stay there.
        else if (workflowId == DesktopDebugPolicy.WorkflowId && choice == DesktopLoopSettle.ChoiceRetry && !string.IsNullOrWhiteSpace(request.Answer))
            input[DesktopStepMailbox.InputHumanAnswer] = DesktopLoopSettle.DirectionIsLocal;

        return (input, null);
    }

    /// <summary>
    /// Validates the closed automatic direction-document form against the run's own, current open wait
    /// BEFORE any state change (including cancelling a refusal child or ending disputes on lost capabilities).
    /// A person's answer is never refused here. Existing option/author refusals (e.g. <c>approval_requires_user</c>
    /// on the cycle or on a person-only wait) take precedence unchanged.
    /// </summary>
    private BrainCellResult<InternalCellDirectiveResponse>? ValidateAutomaticDirectionAnswer(
        WorkflowState state, DesktopStepDirective? directive, InternalCellRespondRequest request)
    {
        if (request.ResumeState is not null || request.ReasonCode is not null || request.AnsweredBy == AnsweredBy.User)
            return null;
        if (state.Status == WorkflowStatus.Finished
            || directive is not { Kind: DesktopDirectiveKinds.AwaitHuman, BookmarkId: not null }
            || !string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal)
            || !string.Equals(directive.WaitId, request.WaitId, StringComparison.Ordinal))
            return null;

        var choice = request.Choice!.Trim().ToLowerInvariant();
        if (directive.Options is { Count: > 0 }
            && !directive.Options.Any(o => string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)))
            return null;

        var isCatalog = IsCatalogRun(state);
        var options = OptionsOf(state, directive);
        var workflowId = PropString(state, PropWorkflowId) ?? string.Empty;
        var isLoopDirectionWait = !isCatalog && DesktopLoopSettle.IsLoopDirectionWait(workflowId, directive)
            && choice == DesktopLoopSettle.ChoiceRetry;
        // A direction only the person may give is refused here too, or processing lost capabilities changes the run first.
        var notAllowed = (isLoopDirectionWait && !string.IsNullOrWhiteSpace(request.Answer))
            || DesktopLoopSettle.StartsWithDirectionDocumentPrefix(request.Answer)
                ? BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "approval_requires_user")
                : null;
        if (!isCatalog && (PropString(state, PropMarkedAnswers) == "true" || IsAboutADispute(directive))
            && !AutomaticAnswers.Allows(options, request.AnsweredBy, choice))
            return notAllowed;
        if (!isCatalog && DesktopCyclePolicy.OnlyAPersonAnswers(workflowId, directive.WaitReasonCode,
                keepCountsOnAutoRetry: PropString(state, PropKeepCountsOnAutoRetry) == "true"))
            return notAllowed;
        if (!isCatalog && PropString(state, AutomaticAnswers.HandedOverProperty) == "true")
            return notAllowed;
        // An answer without an author on a person-only wait is refused below as well (see TryBuildHumanAnswerInput).
        if (!isCatalog && request.AnsweredBy is null && PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true"
            && !AutomaticAnswers.IsStopChoice(choice)
            && !(workflowId == DesktopRequirementsPolicy.WorkflowId && PropString(state, PropClientDeclaredCapabilities) != "true"))
            return notAllowed;
        if (isCatalog && !CatalogAnswerRules.Allows(
                CatalogAnswerRules.For(PropString(state, CatalogAnswerRules.Property), directive.WaitId), request.AnsweredBy, choice,
                options?.Any(o => o.Orchestrator && string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)) == true))
            return notAllowed;

        if (isLoopDirectionWait)
        {
            if (!string.IsNullOrWhiteSpace(request.Answer) && !DesktopLoopSettle.IsDirectionDocument(request.Answer))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_direction_answer");
            return null;
        }

        // Anywhere except a coding/debug stuck review loop: an automatic answer beginning with "direction document "
        // is refused with 400 and never stored (e.g. blocked, needs_debug, cycle, triage, requirements, catalog).
        if (DesktopLoopSettle.StartsWithDirectionDocumentPrefix(request.Answer))
        {
            var code = !isCatalog && workflowId == DesktopCodingPolicy.WorkflowId && directive.WaitReasonCode == "needs_debug"
                ? "invalid_root_cause_answer"
                : "invalid_direction_answer";
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, code);
        }

        return null;
    }

    /// <summary>
    /// An ending the cell can reach on its own timer, so a late caller gets the result and not a bare 409.
    /// An unanswered undo approval ends as <see cref="CatalogFlowPolicy.ReasonUndoFailed"/>. A flow with
    /// routes can end in any way after a wait, so it marks its endings itself.
    /// </summary>
    private static bool IsReplayableEnding(DesktopStepDirective? directive)
        => directive is { ReplayEnding: true }
            or { Kind: DesktopDirectiveKinds.Halt, ReasonCode: "wait_expired" or "run_expired" }
            or { Kind: DesktopDirectiveKinds.Escalate, ReasonCode: CatalogFlowPolicy.ReasonUndoFailed };

    /// <summary>The run is finished and says how. A faulted run does not, nor does one whose cancel stopped half way.</summary>
    private static bool HasEnding(WorkflowState state)
        => IsCancelledRun(state) || IsParkedExpiredRun(state)
           || (state is { Status: WorkflowStatus.Finished, SubStatus: WorkflowSubStatus.Finished, Incidents.Count: 0 }
               && DesktopDirectiveKinds.IsTerminal(DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))?.Kind));

    /// <summary>The cell ended the run, so no receipt or answer with this ending is on its way to the client.</summary>
    private static bool EndedByCell(WorkflowState state)
        => IsCancelledRun(state) || IsParkedExpiredRun(state)
           || (HasEnding(state) && PropString(state, DesktopStepMailbox.RanOutProperty) == "true");

    // ── run / stage events (owning seat only) ───────────────────────────

    public async Task<BrainCellResult<RunEventsResponse>> EventsAsync(
        InternalCellEventsRequest request, CancellationToken ct)
    {
        var (_, state, error) = await LoadOwnedAsync(
                request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
            .ConfigureAwait(false);
        if (error is not null) return BrainCellResult<RunEventsResponse>.Fail(error.Value.Status, error.Value.Code);
        // The run may never have another event, so this is an answer and not an error. What is stored stays as it is.
        var stored = DesktopEventLedger.TryReadEvents(state!, request.AfterSeq);
        if (stored is null) _logger.LogError("Brain cell cannot read the stored events of instance {InstanceId}", state!.Id);
        await ResendEndEventsAsync(state!, ct).ConfigureAwait(false);

        // Read-only: never return 422 on /events; omit new retry events and project retry-only reasons only for eligible runs viewed without the capability.
        var tempRetryEligible = IsTempRetryEligible(state!);
        var tempRetryOn = IsTempRetryEnabled(state!, request.Capabilities);
        var isCatalog = IsCatalogRun(state!);
        var events = (stored ?? new())
            .Where(e => tempRetryOn || e.Kind is not (DesktopRunEventKinds.RetryScheduled or DesktopRunEventKinds.RetryReady
                or DesktopRunEventKinds.RetryExhausted))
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
                ReasonCode = ProjectReasonCode(e.ReasonCode, tempRetryEligible, tempRetryOn, isCatalog),
                Origin = e.Origin,
                Acceptance = e.Acceptance,
                FlowId = e.FlowId,
                FlowVersion = e.FlowVersion,
            })
            .ToList();

        return BrainCellResult<RunEventsResponse>.Success(new RunEventsResponse
        {
            ProtocolVersion = BrainCellWire.ProtocolVersion,
            RunId = request.RunId,
            WorkflowVersion = WorkflowVersionOf(state!),
            FlowId = PropString(state!, DesktopStepMailbox.FlowIdProperty) is { Length: > 0 } flowId ? flowId : null,
            FlowVersion = PropString(state!, DesktopStepMailbox.FlowVersionProperty) is { Length: > 0 } flowVersion ? flowVersion : null,
            Events = events,
            HistoryIncomplete = stored is null || DesktopEventLedger.IsHistoryIncomplete(state!) ? true : null,
            RunContext = RunContextOf(state!),
        });
    }

    // ── evaluate / orc ──────────────────────────────────────────────────

    public async Task<BrainCellResult<EvaluateResponse>> EvaluateAsync(
        InternalCellEvaluateRequest request, CancellationToken ct)
    {
        if (request.Kind != EvaluateKind.Ambiguity && request.Receipt is null)
            return BrainCellResult<EvaluateResponse>.Fail(400, "receipt_required");
        if (!BrainCellValidation.IsValidAutonomyDial(request.Receipt?.AutonomyDial))
            return BrainCellResult<EvaluateResponse>.Fail(400, "invalid_autonomy_dial");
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
        if (UnreadablePending(state, "orc") is { } unreadable)
            return BrainCellResult<OrcDecideResponse>.RunUnreadable(unreadable);

        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))!;
        var (role, tier, reviewVote) = directive.Kind == DesktopDirectiveKinds.Execute && directive.StepJson is { } stepJson
            ? StepRoleTier(stepJson)
            : (BrainRole.Orchestrator, ModelTier.Fast, false);

        return BrainCellResult<OrcDecideResponse>.Success(BrainCellOrc.Decide(
            directive.StageId, role, tier, request.Providers, request.Budget, request.PreviousProvider, reviewVote));
    }

    /// <summary>
    /// The instance is a brain run (or a child in one) of this pool. Told by what the bridge stores on every
    /// instance it creates, so it also holds for a flow the index no longer has, and before the flows are loaded.
    /// </summary>
    internal static bool IsRunOf(WorkflowState state, CellPool pool)
        => PropString(state, PropTenant) is { Length: > 0 }
           && string.Equals(PropString(state, PropPool), pool.ToWire(), StringComparison.Ordinal);

    // ── active runs (resume after a client restart) ─────────────────────

    /// <summary>
    /// The caller's unfinished root runs in this pool, newest first, with what each waits for.
    /// Ownership is tenant + seat: any other caller gets an empty list. The optional device,
    /// thread and project filters narrow the list; they never widen it. Reads only — nothing resumes.
    /// </summary>
    public async Task<BrainCellResult<ActiveRunsResponse>> ActiveAsync(
        InternalCellActiveRequest request, CancellationToken ct)
    {
        if ((request.DeviceId is not null && !RunContextRules.IsValidId(request.DeviceId))
            || (request.ThreadId is not null && !RunContextRules.IsValidId(request.ThreadId))
            || (request.ProjectId is not null && !RunContextRules.IsValidProjectId(request.ProjectId)))
            return BrainCellResult<ActiveRunsResponse>.Fail(400, RunContextRules.InvalidCode);

        var instances = await _instances.FindManyAsync(new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Running,
        }, ct).ConfigureAwait(false);

        var tempRetryOn = BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
        var runs = new List<ActiveRunDto>();
        var more = false;
        foreach (var instance in instances.OrderByDescending(i => i.UpdatedAt))
        {
            var state = instance.WorkflowState;
            if (!string.IsNullOrEmpty(instance.ParentWorkflowInstanceId)
                || !string.Equals(PropString(state, PropTenant), request.Caller.TenantId, StringComparison.Ordinal)
                || !string.Equals(PropString(state, PropSeat), request.Caller.SeatId, StringComparison.Ordinal)
                || !IsRunOf(state, _options.Pool))
                continue;

            var (context, contextUnreadable) = RunContextRules.TryRead(Prop(state, PropRunContext));
            var hasFilter = request.DeviceId is not null || request.ThreadId is not null || request.ProjectId is not null;
            if (hasFilter)
            {
                if (contextUnreadable)
                {
                    more = true;
                    continue;
                }
                if ((request.DeviceId is not null && context?.DeviceId != request.DeviceId)
                    || (request.ThreadId is not null && context?.ThreadId != request.ThreadId)
                    || (request.ProjectId is not null && context?.ProjectId != request.ProjectId))
                    continue;
            }

            if (runs.Count >= MaxActiveRuns)
            {
                more = true;
                break;
            }

            var activeRun = await ActiveRunOfAsync(instance, state, context, withPrompts: false, ct,
                tempRetryOn: tempRetryOn && IsTempRetryEligible(state), approvalChanges: request.ApprovalChanges).ConfigureAwait(false);
            if (activeRun is not null)
                runs.Add(activeRun);
            else
                more = true;
        }

        return BrainCellResult<ActiveRunsResponse>.Success(new ActiveRunsResponse { Runs = runs, More = more });
    }

    /// <summary>
    /// Every unfinished root run of the seat in this pool, the longest waiting first, for a person who wants to see
    /// and end what still waits. Unlike <see cref="ActiveAsync"/> it leaves out no run, whatever state it is in: a run at
    /// a question is kept until it is answered or cancelled, so one that is not listed could never be ended.
    /// </summary>
    public async Task<BrainCellResult<OpenRunsResponse>> OpenRunsAsync(InternalCellOpenRunsRequest request, CancellationToken ct)
    {
        // A run with no recorded seat is nobody's, as for a cancel.
        if (string.IsNullOrEmpty(request.Caller.TenantId) || string.IsNullOrEmpty(request.Caller.SeatId))
            return BrainCellResult<OpenRunsResponse>.Success(new OpenRunsResponse());
        var running = (await _instances.FindManyAsync(new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Running }, ct)
            .ConfigureAwait(false)).Where(i => IsOwnedBy(i.WorkflowState, request.Caller)).ToList();
        var parents = running.ToDictionary(i => i.Id, i => i.ParentWorkflowInstanceId, StringComparer.Ordinal);

        // The oldest question of each run. One below a parent that has ended belongs to no open run.
        var asked = new Dictionary<string, (DateTimeOffset At, DesktopStepDirective Wait, bool IsCatalog)>(StringComparer.Ordinal);
        foreach (var asking in running)
        {
            var wait = DirectiveOf(asking.WorkflowState);
            var since = wait?.Kind == DesktopDirectiveKinds.AwaitHuman ? asking.UpdatedAt
                : StepWaitsSince(asking.WorkflowState, wait) is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
            if (since is not { } at) continue;
            var root = asking.Id;
            while (parents.TryGetValue(root, out var above) && !string.IsNullOrEmpty(above)) root = above;
            if (!asked.TryGetValue(root, out var before) || at < before.At) asked[root] = (at, wait!, IsCatalogRun(asking.WorkflowState));
        }

        // Ordered by what the caller sees, so that the last entry of a page says where the next one starts.
        var tempRetryOn = BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
        var after = request.After;
        var open = running.Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId))
            .Select(i => asked.TryGetValue(i.Id, out var q)
                ? OpenRunOf(i, q.At, q.Wait, tempRetryOn: tempRetryOn && IsTempRetryEligible(i.WorkflowState), questionIsCatalog: q.IsCatalog, approvalChanges: request.ApprovalChanges)
                : OpenRunOf(i, i.UpdatedAt, null, tempRetryOn: tempRetryOn && IsTempRetryEligible(i.WorkflowState), approvalChanges: request.ApprovalChanges))
            .Where(r => after is null || r.WaitingSinceMs > after.WaitingSinceMs
                        || (r.WaitingSinceMs == after.WaitingSinceMs && string.CompareOrdinal(r.RunId, after.RunId) > 0))
            .OrderBy(r => r.WaitingSinceMs).ThenBy(r => r.RunId, StringComparer.Ordinal).ToList();
        return BrainCellResult<OpenRunsResponse>.Success(new OpenRunsResponse
        {
            Runs = open.Take(MaxOpenRuns).ToList(),
            More = open.Count > MaxOpenRuns,
        });
    }

    private bool IsOwnedBy(WorkflowState state, InternalCaller caller)
        => string.Equals(PropString(state, PropTenant), caller.TenantId, StringComparison.Ordinal)
           && string.Equals(PropString(state, PropSeat), caller.SeatId, StringComparison.Ordinal)
           && IsRunOf(state, _options.Pool);

    /// <summary>
    /// Read-only projection for pre-upgrade exhausted <c>needs_debug</c> waits so <c>/active</c>, <c>/open</c>,
    /// <c>/continue</c>, and start replay show the person-question form without mutating stored workflow state.
    /// </summary>
    private static DesktopStepDirective? ProjectWaitDirective(WorkflowState state, DesktopStepDirective? directive)
        => directive is null
            ? null
            : DesktopCodingPolicy.ProjectExhaustedNeedsDebug(
                PropString(state, PropWorkflowId),
                PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true",
                directive);

    /// <summary>What the run waits for; null for none yet and for one this engine cannot read.</summary>
    private static DesktopStepDirective? DirectiveOf(WorkflowState state)
    {
        try { return ProjectWaitDirective(state, DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))); }
        catch (JsonException) { return null; }
    }

    /// <param name="since">When <paramref name="question"/> was asked; without one, when the run last moved.</param>
    /// <param name="question">The oldest open question of the run or of a run below it, or the step that waits for a person on the computer.</param>
    private OpenRunDto OpenRunOf(WorkflowInstance instance, DateTimeOffset since, DesktopStepDirective? question, bool tempRetryOn = false, bool? questionIsCatalog = null, bool? approvalChanges = true)
    {
        var state = instance.WorkflowState;
        var directive = DirectiveOf(state);
        var workflowId = PropString(state, PropWorkflowId) ?? string.Empty;
        var isCatalog = IsCatalogRun(state);
        var waitingFor = directive?.Kind switch
        {
            DesktopDirectiveKinds.AwaitHuman => "human",
            DesktopDirectiveKinds.RetryWait when tempRetryOn => "retry_wait",
            DesktopDirectiveKinds.AwaitChildren => "children",
            _ when directive is not null && IsSpawningSubFlow(directive) => "children",
            _ => "step",
        };
        var stageId = directive?.StageId ?? string.Empty;
        var tempRetryEligible = IsTempRetryEligible(state);
        var rawReason = question?.WaitReasonCode ?? (waitingFor == "retry_wait" ? directive?.WaitReasonCode : null);
        var hideWait = LacksApprovalChanges(state, approvalChanges);
        return new OpenRunDto
        {
            RunId = PropString(state, PropRunId) ?? instance.CorrelationId ?? string.Empty,
            WorkflowId = workflowId,
            WorkflowVersion = WorkflowVersionOf(state),
            FlowId = PropString(state, DesktopStepMailbox.FlowIdProperty) is { Length: > 0 } flowId ? flowId : null,
            StageId = stageId,
            StageLabel = waitingFor == "retry_wait" ? "Waiting to retry"
                : StageLabelOf(isCatalog ? string.Empty : workflowId, stageId, waitingFor == "human", hideWait ? null : ProjectReasonCode(directive?.WaitReasonCode, tempRetryEligible, tempRetryOn, isCatalog)),
            WaitingFor = waitingFor,
            WaitsForPerson = question is not null,
            WaitKind = hideWait ? null : question?.WaitKind,
            ReasonCode = hideWait ? null : ProjectReasonCode(rawReason, tempRetryEligible, tempRetryOn, questionIsCatalog ?? isCatalog),
            ActionKey = hideWait ? null : question?.ActionKey,
            WaitId = hideWait ? null : question?.WaitId,
            WaitingSinceMs = since.ToUnixTimeMilliseconds(),
            StartedAtMs = instance.CreatedAt.ToUnixTimeMilliseconds(),
            RunContext = RunContextOf(state),
        };
    }

    private async Task<ActiveRunDto?> ActiveRunOfAsync(
        Elsa.Workflows.Management.Entities.WorkflowInstance instance, WorkflowState state, RunContext? context, bool withPrompts, CancellationToken ct, bool tempRetryOn = false, bool? approvalChanges = true)
    {
        if (state.SubStatus != WorkflowSubStatus.Suspended) return null;

        var rawDirective = Prop(state, DesktopStepMailbox.DirectiveProperty);
        DesktopStepDirective? directive = null;
        var corruptDirective = false;
        try
        {
            directive = ProjectWaitDirective(state, DesktopStepMailbox.Read(rawDirective));
            if (directive is null && !string.IsNullOrWhiteSpace(DesktopStepMailbox.ExtractString(rawDirective)))
                corruptDirective = true;
        }
        catch (JsonException)
        {
            corruptDirective = true;
        }

        var waitingForRaw = directive?.BookmarkId is null ? null : directive.Kind switch
        {
            DesktopDirectiveKinds.AwaitHuman when directive.WaitId is not null => "human",
            DesktopDirectiveKinds.RetryWait when tempRetryOn => "retry_wait",
            DesktopDirectiveKinds.RetryWait => "step",
            DesktopDirectiveKinds.Execute when directive.StepJson is not null => "step",
            DesktopDirectiveKinds.AwaitChildren => "children",
            _ when IsSpawningSubFlow(directive) => "children",
            _ => null,
        };

        var waitingFor = waitingForRaw ?? "step";
        var stageId = directive?.StageId ?? string.Empty;
        var runId = PropString(state, PropRunId) ?? instance.CorrelationId ?? string.Empty;
        var hideDecision = LacksApprovalChanges(state, approvalChanges);
        // Each run is read on its own: a step or wait this engine cannot read (stored by a newer engine
        // before a rollback, or a corrupt/missing directive) leaves out only that run's decision, never the run or the list.
        InternalCellDecision? decision = null;
        UnreadableReason? unreadable = null;
        if (corruptDirective)
        {
            unreadable = UnreadableReason.NotDecodable;
        }
        else if (waitingForRaw is null)
        {
            unreadable = UnreadableReason.NotReadable;
        }
        else if (waitingFor != "children" && !hideDecision)
        {
            try
            {
                decision = directive!.Kind switch
                {
                    DesktopDirectiveKinds.AwaitHuman => AwaitHumanOf(state, directive, tempRetryOn),
                    DesktopDirectiveKinds.RetryWait when tempRetryOn => WaitRetryOf(directive),
                    DesktopDirectiveKinds.RetryWait => null,
                    _ => new InternalCellDecision.Execute(withPrompts ? DecodeStep(state, directive.StepJson!) : StepWithoutPromptOf(state, directive.StepJson!)),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unreadable = Unreadable(state, "active", ex.GetType());
            }
            if (withPrompts && decision is InternalCellDecision.Execute execute)
                decision = new InternalCellDecision.Execute(await WithPromptTextsAsync(state, execute.Step, ct).ConfigureAwait(false));
        }

        // A client that lost the spawn response still gets each child's pending step and token.
        List<ActiveRunDto>? children = null;
        List<ChildStateDto>? childStates = null;
        if (waitingForRaw == "children" && unreadable is null && directive is not null)
            (children, childStates) = await UnfinishedChildrenAsync(state, directive, context, withPrompts, ct, tempRetryOn, approvalChanges).ConfigureAwait(false);

        var workflowId = PropString(state, PropWorkflowId) ?? string.Empty;
        var round = Prop(state, DesktopStepMailbox.RoundProperty) switch
        {
            int i => i,
            long l => (int)l,
            JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
            var other when int.TryParse(other?.ToString(), out var n) => n,
            _ => 0,
        };

        return new ActiveRunDto
        {
            RunId = runId,
            ElsaInstanceId = state.Id,
            WorkflowId = workflowId,
            FlowId = PropString(state, DesktopStepMailbox.FlowIdProperty) is { Length: > 0 } flowId ? flowId : null,
            FlowVersion = PropString(state, DesktopStepMailbox.FlowVersionProperty) is { Length: > 0 } flowVersion ? flowVersion : null,
            WorkflowVersion = WorkflowVersionOf(state),
            StageId = stageId,
            // A catalog version has its own stages, so the coded labels of its id do not apply.
            StageLabel = waitingFor == "retry_wait" ? "Waiting to retry"
                : StageLabelOf(IsCatalogRun(state) ? string.Empty : workflowId, stageId, waitingFor == "human",
                    hideDecision || unreadable is not null ? null : ProjectReasonCode(directive?.WaitReasonCode, IsTempRetryEligible(state), tempRetryOn, IsCatalogRun(state))),
            WaitingFor = waitingFor,
            StepWaitsSinceMs = unreadable is not null ? null : StepWaitsSince(state, directive),
            Decision = decision,
            DecisionUnreadable = unreadable is null ? null : true,
            DecisionUnreadableReason = unreadable,
            ChildInstanceIds = waitingForRaw == "children" ? directive?.ChildInstanceIds?.ToList() : null,
            Children = children,
            ChildStates = childStates,
            Round = (uint)Math.Max(0, round),
            BookmarkToken = directive?.BookmarkId ?? string.Empty,
            RunContext = context,
            StartedAtMs = instance.CreatedAt.ToUnixTimeMilliseconds(),
            UpdatedAtMs = instance.UpdatedAt.ToUnixTimeMilliseconds(),
        };
    }

    /// <summary>
    /// The unfinished children of a waiting parent: those that wait for something, and what each is doing. Of a
    /// stage with a flow per target the states have the finished ones too, since the report names each by its target.
    /// </summary>
    private async Task<(List<ActiveRunDto> Waiting, List<ChildStateDto> States)> UnfinishedChildrenAsync(
        WorkflowState parent, DesktopStepDirective directive, RunContext? context, bool withPrompts, CancellationToken ct, bool tempRetryOn = false, bool? approvalChanges = true)
    {
        var waiting = new List<ActiveRunDto>();
        var states = new List<ChildStateDto>();
        foreach (var (childId, i) in (directive.ChildInstanceIds ?? Array.Empty<string>()).Select((id, i) => (id, i)))
        {
            var child = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false))
                .FirstOrDefault();
            if (child is null || (child.Status == WorkflowStatus.Finished && directive.ForEachJson is null)
                || !string.Equals(child.ParentWorkflowInstanceId, parent.Id, StringComparison.Ordinal))
                continue;
            var ended = child.Status == WorkflowStatus.Finished;
            var childTempRetry = tempRetryOn && IsTempRetryEligible(child.WorkflowState);
            var run = ended ? null : await ActiveRunOfAsync(child, child.WorkflowState, context, withPrompts, ct, childTempRetry, approvalChanges).ConfigureAwait(false);
            if (run is not null) waiting.Add(run);
            var isChildRetry = childTempRetry && run?.WaitingFor == "retry_wait";
            states.Add(new ChildStateDto
            {
                ChildRunId = childId,
                State = ended ? ChildRunState.Ended : run?.WaitingFor == "human" || run?.ChildStates?.Any(s => s.State == ChildRunState.WaitingForPerson) == true
                    ? ChildRunState.WaitingForPerson
                    : ChildRunState.Running,
                Target = directive.ForEachJson is not null ? TargetIdOf(directive.ChildRequests![i]) : null,
                WaitingFor = isChildRetry ? run!.WaitingFor : null,
                BookmarkToken = isChildRetry ? run!.BookmarkToken : null,
                Decision = isChildRetry ? run!.Decision : null,
            });
        }
        return (waiting, states);
    }

    /// <summary>A short, plain label for a stage, for the client's thread view.</summary>
    public static string StageLabelOf(string workflowId, string stageId, bool waitingForHuman, string? waitReason = null)
    {
        if (workflowId == DesktopRequirementsPolicy.WorkflowId)
            return DesktopRequirementsPolicy.StageLabel(stageId, waitingForHuman);
        if (workflowId == DesktopCodingPolicy.WorkflowId)
            return DesktopCodingPolicy.StageLabel(stageId, waitingForHuman, waitReason);
        if (workflowId == DesktopDebugPolicy.WorkflowId)
            return DesktopDebugPolicy.StageLabel(stageId, waitingForHuman);
        if (waitingForHuman) return "Waiting for you";
        return stageId switch
        {
            DesktopCyclePolicy.Plan => "Planning",
            DesktopCyclePolicy.Implement => "Implementing",
            DesktopCyclePolicy.Verify => "Running checks",
            DesktopCyclePolicy.Repair => "Fixing failures",
            DesktopCyclePolicy.Sync => "Updating the branch",
            DesktopCyclePolicy.Review => "Reviewing",
            DesktopCyclePolicy.Accept => "Final acceptance",
            DesktopCyclePolicy.FileIssue => "Filing the deferred issue",
            DesktopCyclePolicy.Push => "Pushing",
            DesktopCyclePolicy.OpenPr => "Opening a pull request",
            DesktopCyclePolicy.Merge => "Merging",
            DesktopCyclePolicy.SettleOrchestrator => "Deciding how the review goes on",
            _ => stageId,
        };
    }

    // ── cancel (owning seat) ────────────────────────────────────────────

    /// <summary>
    /// Ends a run for the owning seat: a root or a fan-out child (a <c>desktop-coding</c> child of
    /// <c>desktop-issue-cycle</c>, say). Cancels the Elsa instance and every child it started,
    /// removes their bookmarks, and records <c>run.cancelled</c> + <c>run.finished</c>. Anyone
    /// else gets 404. Idempotent: a cancelled run answers the same halt, and a run that already
    /// finished another way answers its own terminal directive.
    ///
    /// <para>A cancelled child ends with outcome <c>halted</c>, so its parent's fan-in accepts it
    /// as a child that did not complete (the parent escalates <c>child_not_completed</c>) instead
    /// of waiting on it. Only the child's lock is taken, never its parent's: a parent cancel holds
    /// the parent lock and then takes each child's, so the order stays parent → child.</para>
    /// </summary>
    public async Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(
        InternalCellCancelRequest request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.RunId) && request.ElsaInstanceId is null)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_cancel");
        if (request.ElsaInstanceId is { } directId)
            return await CancelInstanceAsync(directId, request, ct).ConfigureAwait(false);

        // Cancelling by run_id acquires the start lock first (start lock -> instance lock order) so
        // cancel waits for and wins over a concurrent creation of the same run.
        return await WithStartLockResultAsync(request.Caller.TenantId, request.RunId, ct, async startCt =>
        {
            var instanceId = (await FindRunRootAsync(request.Caller.TenantId, request.RunId, startCt).ConfigureAwait(false))?.Id;
            if (instanceId is null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
            var answer = await CancelInstanceAsync(instanceId, request, startCt).ConfigureAwait(false);
            // Read after the end: nothing is added to the run from here on.
            if (answer.Value is { } ended) ended.DoneActions = await DoneActionsAsync(instanceId, startCt).ConfigureAwait(false);
            return answer;
        }).ConfigureAwait(false);
    }

    /// <summary>The actions that the receipts of the run and of the runs below it reported as done; null for none.</summary>
    private async Task<List<string>?> DoneActionsAsync(string rootId, CancellationToken ct)
    {
        var done = new SortedSet<string>(StringComparer.Ordinal);
        for (var level = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = rootId }, ct).ConfigureAwait(false)).ToList(); level.Count > 0;
             level = await ChildrenOfAsync(level.Select(i => i.Id), ct).ConfigureAwait(false))
            done.UnionWith(level.SelectMany(i => DesktopEventLedger.ReadEvents(i.WorkflowState))
                .Where(e => e is { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: not null }).Select(e => e.ActionKey!));
        return done.Count > 0 ? done.ToList() : null;
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> CancelInstanceAsync(string instanceId, InternalCellCancelRequest request, CancellationToken ct)
        => await WithInstanceLockResultAsync(instanceId, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    instanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null)
            {
                _logger.LogInformation("Brain cell cancel refused: {Code}", error.Value.Code);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
            }
            // Cancel is for the owning seat only: no legacy unseated fallback here (an empty
            // recorded seat matches nobody, not even an empty caller seat).
            var ownerSeat = PropString(state!, PropSeat);
            if (string.IsNullOrEmpty(ownerSeat) || !string.Equals(ownerSeat, request.Caller.SeatId, StringComparison.Ordinal))
            {
                _logger.LogInformation("Brain cell cancel refused: {Code}", "unknown_instance");
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
            }
            // Cancel by token refuses a stale owner_since before cancelling anything.
            if (request.ElsaInstanceId is not null
                && await CheckOwnerSinceAsync(state!, request.OwnerSince, lockCt).ConfigureAwait(false) is { } replaced)
                return replaced;
            var isChild = !string.IsNullOrEmpty(PropString(state!, PropParentInstance));
            if (IsCancelledRun(state!))
            {
                _logger.LogDebug("Brain cell cancel replay for instance {InstanceId}", state!.Id);
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                return CancelledEnvelope(state!);
            }
            // An earlier cancel that stopped after Elsa cancelled the instance is finished here.
            // A run the cell closed at its deadline is finished another way, not half-cancelled.
            var halfCancelled = state!.Status == WorkflowStatus.Finished && state.SubStatus == WorkflowSubStatus.Cancelled
                                && !IsParkedExpiredRun(state);
            if (state.Status == WorkflowStatus.Finished && !halfCancelled)
            {
                // Finished another way (complete, escalate, halt): nothing to end. Answer how it ended.
                _logger.LogInformation("Brain cell cancel of finished instance {InstanceId} answered its final state", state.Id);
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                return await RespondAsync(client!, state, lockCt).ConfigureAwait(false);
            }

            var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
            var stageId = directive?.StageId ?? "done";
            // Every child this run started, not only the ones a fan-in recorded.
            var children = await ChildrenOfAsync(new[] { state.Id }, lockCt).ConfigureAwait(false);
            foreach (var child in children)
                await CancelChildAsync(state, child.Id, Ending.ParentCancelled, lockCt).ConfigureAwait(false);

            await EndAndMarkAsync(client!, stageId, alreadyCancelled: halfCancelled, Ending.Cancelled, lockCt).ConfigureAwait(false);
            var cancelled = await client!.ExportStateAsync(lockCt).ConfigureAwait(false);
            _logger.LogInformation(
                "Brain cell {Kind} run {InstanceId} cancelled by its seat at stage {Stage} ({Children} children)",
                isChild ? "child" : "root", cancelled.Id, stageId, children.Count);
            return CancelledEnvelope(cancelled);
        }).ConfigureAwait(false);

    /// <summary>
    /// Where the run stands, for its owning seat, which goes on with a new token: the same step, question or parts again,
    /// or how the run ended. Works by <c>elsa_instance_id</c> or by <c>run_id</c> alone. Under the run's instance lock,
    /// updates <c>start_device</c> (when sent) and raises <c>owner_since</c> monotonically in one transaction,
    /// returning <c>owner_since</c>, <c>capabilities</c>, <c>protocol_version</c>, and any open children.
    /// </summary>
    public async Task<BrainCellResult<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest request, CancellationToken ct)
    {
        var poolWire = _options.Pool.ToWire();
        string targetInstanceId;
        if (string.IsNullOrWhiteSpace(request.ElsaInstanceId))
        {
            if (string.IsNullOrWhiteSpace(request.RunId))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_continue");

            string? resolved = null;
            if (_startLedger is not null)
            {
                var rec = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false);
                if (rec is not null)
                {
                    if (string.IsNullOrEmpty(rec.SeatId)
                        || !string.Equals(rec.SeatId, request.Caller.SeatId, StringComparison.Ordinal))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
                    resolved = rec.InstanceId;
                }
            }

            if (resolved is null)
            {
                var root = await FindRunRootAsync(request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false);
                if (root is null
                    || string.IsNullOrEmpty(PropString(root.WorkflowState, PropSeat))
                    || !string.Equals(PropString(root.WorkflowState, PropSeat), request.Caller.SeatId, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
                resolved = root.Id;
            }
            targetInstanceId = resolved;
        }
        else
        {
            targetInstanceId = request.ElsaInstanceId;
        }

        return await WithInstanceLockResultAsync(targetInstanceId, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(targetInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt).ConfigureAwait(false);
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
            // As for a cancel, a run without a recorded seat is nobody's.
            if (string.IsNullOrEmpty(PropString(state!, PropSeat))) return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
            if (NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (LacksApprovalChanges(state!, request.ApprovalChanges))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
            if (UnreadablePending(state!, "continue") is { } unreadable) return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(unreadable);
            if (LostTempRetryCapability(state!, request.Capabilities))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");

            // Finish any previously accepted stored input first so /continue answers with the step
            // AFTER it and never re-hands out a step or wait whose answer was already accepted.
            (state, _) = await FinishStoredClaimAsync(client!, state!, lockCt).ConfigureAwait(false);

            var tempRetryOn = IsTempRetryEnabled(state!, request.Capabilities);
            var rootRunId = PropString(state!, PropRunId) ?? request.RunId;
            var fallbackCaps = ExtractCapabilitiesFromState(state!);
            var fallbackProto = PropString(state!, PropProtocolVersion) ?? BrainCellProtocolVersion.V1;

            if (state!.Status == WorkflowStatus.Finished)
            {
                await MarkRootEndedIfFinishedAsync(state, lockCt).ConfigureAwait(false);
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                if (!IsReplayableEnding(DirectiveOf(state)) && !HasEnding(state))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
                var endedResp = await RespondAsync(client!, state, lockCt, tempRetryOn).ConfigureAwait(false);
                if (endedResp.Value is { } endedVal)
                {
                    var rec = _startLedger is not null && !string.IsNullOrEmpty(rootRunId)
                        ? await _startLedger.FindAsync(poolWire, request.Caller.TenantId, rootRunId, lockCt).ConfigureAwait(false)
                        : null;
                    endedVal.OwnerSince = rec?.OwnerSince ?? 0;
                    endedVal.StartDevice = rec?.StartDevice;
                    endedVal.Capabilities = rec?.Capabilities?.ToList() ?? fallbackCaps;
                    endedVal.ProtocolVersion = rec?.ProtocolVersion ?? fallbackProto;
                    if (PropString(state, PropDeliversChanges) is { } d) endedVal.DeliversChanges = d == "true";
                    if (PropString(state, PropApprovalChanges) == "true") endedVal.ApprovalChanges = true;
                }
                return endedResp;
            }

            var answer = await RespondAsync(client!, state, lockCt, tempRetryOn).ConfigureAwait(false);
            if (!answer.Ok) return answer;

            // Read again: starting the parts of a run that was cut off there moves it on to wait for them.
            state = await client!.ExportStateAsync(lockCt).ConfigureAwait(false);
            // Repair any Elsa.Delay bookmark row lost to an earlier mid-resume kill so timed waits still expire.
            try
            {
                await EnsureDelayBookmarkAsync(state, lockCt).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not RunClaimLostException and not OperationCanceledException)
            {
                _logger.LogWarning("Brain cell delay-bookmark repair during continue failed for {InstanceId} ({Error}); continuing",
                    state.Id, ex.GetType().Name);
            }
            // An import keeps the time the state has, so the run is not younger for this.
            DesktopEventLedger.AppendTo(state.Properties, new DesktopRunEvent
            {
                AtMs = _time.GetUtcNow().ToUnixTimeMilliseconds(), Kind = DesktopRunEventKinds.Continued, StageId = DirectiveOf(state)?.StageId,
            }, _logger, state.Id);
            await client.ImportStateAsync(state, lockCt).ConfigureAwait(false);

            var resp = answer.Value!;
            if (PropString(state, PropDeliversChanges) is { } delivers) resp.DeliversChanges = delivers == "true";
            if (PropString(state, PropApprovalChanges) == "true") resp.ApprovalChanges = true;

            // For a root run, adopt pre-ledger runs first and atomically update start_device + owner_since
            // under this same instance lock.
            if (IsBrainCellRoot(state) && _startLedger is not null && !string.IsNullOrEmpty(rootRunId))
            {
                var existingRec = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, rootRunId, lockCt)
                    .ConfigureAwait(false);
                if (existingRec is null)
                {
                    var instRow = await _instances.FindAsync(new WorkflowInstanceFilter { Id = state.Id }, lockCt)
                        .ConfigureAwait(false);
                    var (adoptState, adoptFirstBm) = WorkflowStartLedgerAdoption.ClassifyForAdoption(state);
                    await _startLedger.TryAdoptAsync(
                        poolWire, request.Caller.TenantId, rootRunId, request.Caller.SeatId,
                        state.Id, adoptFirstBm, adoptState,
                        instRow?.CreatedAt ?? _time.GetUtcNow(), instRow?.DefinitionVersionId, lockCt,
                        capabilities: fallbackCaps, protocolVersion: fallbackProto,
                        startDevice: request.StartDevice, ownerSince: 0).ConfigureAwait(false);
                }

                var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                var updated = await _startLedger.AdvanceOwnershipAsync(
                    poolWire, request.Caller.TenantId, rootRunId,
                    request.StartDevice, nowMs, request.OwnerSince,
                    DirectiveOf(state)?.BookmarkId, lockCt).ConfigureAwait(false);
                if (updated is null)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");

                resp.OwnerSince = updated.OwnerSince;
                resp.StartDevice = updated.StartDevice;
                resp.Capabilities = updated.Capabilities?.ToList() ?? fallbackCaps;
                resp.ProtocolVersion = updated.ProtocolVersion ?? fallbackProto;
            }
            else if (_startLedger is not null && !string.IsNullOrEmpty(rootRunId))
            {
                var rootRec = await _startLedger.FindAsync(poolWire, request.Caller.TenantId, rootRunId, lockCt)
                    .ConfigureAwait(false);
                resp.OwnerSince = rootRec?.OwnerSince ?? 0;
                resp.StartDevice = rootRec?.StartDevice;
                resp.Capabilities = rootRec?.Capabilities?.ToList() ?? fallbackCaps;
                resp.ProtocolVersion = rootRec?.ProtocolVersion ?? fallbackProto;
            }
            else
            {
                resp.OwnerSince = WorkflowStartLedgerAdoption.ComputeNextOwnerSince(
                    _time.GetUtcNow().ToUnixTimeMilliseconds(), 0, request.OwnerSince);
                resp.StartDevice = request.StartDevice;
                resp.Capabilities = fallbackCaps;
                resp.ProtocolVersion = fallbackProto;
            }

            return answer;
        }).ConfigureAwait(false);
    }

    // ── Protocol v3 triggers & intervention (D14-1) ─────────────────────

    public Task<BrainCellResult<InternalCellTriggerDecision>> FireTriggerAsync(
        InternalCellFireTriggerRequest request, CancellationToken ct)
    {
        if (BrainCellValidation.ValidateFireTrigger(request) is { } validationError)
            return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Fail(400, validationError));
        if (!RunContextRules.IsValid(request.RunContext))
            return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Fail(400, RunContextRules.InvalidCode));
        if (!_options.EnableFullV3)
            return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Fail(422, "full_v3_disabled"));
        if (!BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.FullV3))
            return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Fail(422, "full_v3_capability_required"));

        if (request.Trigger == TriggerKind.RepoPulled && request.PullFacts is { } pull)
        {
            var relevant = pull.CommitsReceived > 0
                && (pull.IgnoreFilesChanged || pull.HygieneRelevantFilesChanged || pull.TrackedFilesAdded);
            if (!relevant)
            {
                return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Success(
                    new InternalCellTriggerDecision.NoOp("no_hygiene_relevant_changes")));
            }
        }

        if (request.Trigger == TriggerKind.ProjectRemoved)
        {
            return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Success(
                new InternalCellTriggerDecision.NoOp("project_removed")));
        }

        return Task.FromResult(BrainCellResult<InternalCellTriggerDecision>.Success(
            new InternalCellTriggerDecision.NoOp("trigger_not_configured")));
    }

    public Task<BrainCellResult<PendingTriggersResponse>> PendingTriggersAsync(
        InternalCellPendingTriggersRequest request, CancellationToken ct)
    {
        if (request.ProjectIds is null || !RunContextRules.IsValidId(request.DeviceId)
            || request.ProjectIds.Count > BrainCellValidation.MaxProjectIds
            || request.ProjectIds.Any(p => !RunContextRules.IsValidProjectId(p)))
            return Task.FromResult(BrainCellResult<PendingTriggersResponse>.Fail(400, RunContextRules.InvalidCode));
        if (!_options.EnableFullV3)
            return Task.FromResult(BrainCellResult<PendingTriggersResponse>.Fail(422, "full_v3_disabled"));

        return Task.FromResult(BrainCellResult<PendingTriggersResponse>.Success(new PendingTriggersResponse
        {
            ProtocolVersion = BrainCellProtocolVersion.V3,
            Due = new List<DueTrigger>(),
            NextPollMs = 30_000,
        }));
    }

    /// <summary>
    /// <c>/workflows/intervene</c>. The request is checked in full (gate, owner, protocol v3 with
    /// <c>full_v3</c>, the pending bookmark), but no intervention has an effect yet: the answer is
    /// <c>422 not_implemented</c> and nothing is written, so a retry with the same
    /// <c>client_request_id</c> gets the same answer and leaves no duplicate events. Recording
    /// <c>intervention.applied</c> / <c>step.skipped</c> comes with the effect itself.
    /// </summary>
    public async Task<BrainCellResult<InternalCellDirectiveResponse>> InterveneAsync(
        InternalCellInterveneRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Instruction) || request.Instruction.Length > 4096)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_instruction");
        if (request.ClientRequestId is not null && !BrainCellValidation.IsValidClientRequestId(request.ClientRequestId))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_client_request_id");
        if (!_options.EnableFullV3)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "full_v3_disabled");

        return await WithInstanceLockResultAsync(request.ElsaInstanceId, ct, async lockCt =>
        {
            var (_, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (state!.Status == WorkflowStatus.Finished)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");

            if (!BrainCellProtocolVersion.IsAtLeastV3(PropString(state, PropProtocolVersion)))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "protocol_v3_required");
            if (PropString(state, PropFullV3) != "true")
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "full_v3_capability_required");

            var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
            if (directive?.BookmarkId is null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "no_pending_step");
            if (!string.Equals(directive.BookmarkId, request.BookmarkToken, StringComparison.Ordinal))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "stale_bookmark");

            return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "not_implemented");
        }).ConfigureAwait(false);
    }

    private async Task CancelChildAsync(WorkflowState parent, string childId, Ending ending, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(childId)) return;
        await WithInstanceLockAsync(childId, ct, async () =>
        {
            // What the child started ends first: once the child is marked, a retry stops at it.
            var child = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false)).FirstOrDefault();
            if (child is not null)
                foreach (var grandchild in await ChildrenOfAsync(new[] { childId }, ct).ConfigureAwait(false))
                    await CancelChildAsync(child.WorkflowState, grandchild.Id, ending, ct).ConfigureAwait(false);
            await EndChildLockedAsync(parent, childId, ending, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Every run these runs started, finished ones too.</summary>
    private async Task<List<WorkflowInstance>> ChildrenOfAsync(IEnumerable<string> parentIds, CancellationToken ct)
        => (await _instances.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = parentIds.ToList() }, ct).ConfigureAwait(false)).ToList();

    /// <summary>Ends one child of <paramref name="parent"/>. The caller holds the child's lock.</summary>
    private async Task EndChildLockedAsync(WorkflowState parent, string childId, Ending ending, CancellationToken ct)
    {
        // The child came from the parent's own child list, so a read failure is a storage
        // error, not "someone else's": let it fail the parent cancel (the parent is marked
        // last, so a retry walks the children again) instead of skipping a live child.
        var childClient = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
        var childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
        if (!string.Equals(PropString(childState, PropParentInstance), parent.Id, StringComparison.Ordinal)
            || !string.Equals(PropString(childState, PropTenant), PropString(parent, PropTenant), StringComparison.Ordinal)
            || !string.Equals(PropString(childState, PropPool), PropString(parent, PropPool), StringComparison.Ordinal))
            return;
        if (IsCancelledRun(childState) || IsParkedExpiredRun(childState))
        {
            // An earlier try may have stopped between saving this and sending it.
            await SendEndEventsAsync(childState).ConfigureAwait(false);
            return;
        }
        // An earlier cancel that stopped after Elsa cancelled the child is finished here.
        var halfCancelled = childState.Status == WorkflowStatus.Finished && childState.SubStatus == WorkflowSubStatus.Cancelled;
        if (childState.Status == WorkflowStatus.Finished && !halfCancelled) return;
        var childDirective = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
        if (ending == Ending.ParentExpired && await EndRefusedAsync(childClient, childState, childDirective, ct).ConfigureAwait(false)) return;
        await EndAndMarkAsync(childClient, childDirective?.StageId ?? "done", halfCancelled, ending, ct)
            .ConfigureAwait(false);
        _logger.LogInformation("Brain cell child run {InstanceId} ended ({Reason}) with its parent {ParentId}",
            childId, ending.EventReason, parent.Id);
    }

    /// <summary>How the cell ends a run from outside it: the halt code, its message and the events it records.</summary>
    private sealed record Ending(string HaltCode, string Message, string EventKind, string EventReason, string FinishedOutcome)
    {
        /// <summary>The seat cancelled the run.</summary>
        public static readonly Ending Cancelled = new(
            CancelledCode, "Cancelled by the user.", DesktopRunEventKinds.Cancelled, CancelledCode, CancelledCode);

        /// <summary>The run's parent was cancelled.</summary>
        public static readonly Ending ParentCancelled = new(
            CancelledCode, "Cancelled by the user.", DesktopRunEventKinds.Cancelled, ParentCancelledCode, CancelledCode);

        /// <summary>The client said that it can no longer run this flow, which a disputed refusal started.</summary>
        public static readonly Ending ClientUnsupported = new(
            CancelledCode, "The client can no longer run this flow.", DesktopRunEventKinds.Cancelled, "client_unsupported", CancelledCode);

        /// <summary>No client came back to the run's step before the cell's deadline.</summary>
        public static readonly Ending Expired = new(
            RunExpiredCode, "There was no news from the computer for too long, so the run was closed.",
            DesktopRunEventKinds.ParkedExpired, CellDeadlineCode, "halted");

        /// <summary>The run's parent passed the cell's deadline.</summary>
        public static readonly Ending ParentExpired = new(
            RunExpiredCode, "The parent run passed the cell's deadline.",
            DesktopRunEventKinds.ParkedExpired, ParentExpiredCode, "halted");
    }

    /// <summary>
    /// Cancels the instance in Elsa, drops its bookmarks (and timers), and writes the halt
    /// directive and events of <paramref name="ending"/>. For a cancel, <c>run.cancelled</c>
    /// says who ended it: <c>cancelled</c> (the seat) or <c>parent_cancelled</c> (its parent run
    /// was cancelled). For a deadline, <c>run.parked_expired</c> carries <c>cell_deadline</c>
    /// or <c>parent_expired</c>, and the run ends <c>run_expired</c>. It is not
    /// <c>run.human_wait_expired</c>: no person's question expired, the client stopped coming back.
    /// </summary>
    private async Task EndAndMarkAsync(
        IWorkflowClient client, string stageId, bool alreadyCancelled, Ending ending, CancellationToken ct)
    {
        if (!alreadyCancelled) await client.CancelAsync(ct).ConfigureAwait(false);
        var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
        await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = state.Id }, ct).ConfigureAwait(false);

        var atMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var openActions = await OpenActionsAsync(state, ct).ConfigureAwait(false);
        state.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt,
            StageId = stageId,
            ReasonCode = ending.HaltCode,
            Message = ending.Message,
            OpenActions = openActions.Count > 0 ? openActions : null,
        });
        DesktopEventLedger.AppendTo(state.Properties, new DesktopRunEvent
        {
            AtMs = atMs, Kind = ending.EventKind, StageId = stageId, ReasonCode = ending.EventReason,
        }, _logger, state.Id);
        DesktopEventLedger.AppendTo(state.Properties, new DesktopRunEvent
        {
            AtMs = atMs, Kind = DesktopRunEventKinds.RunFinished, StageId = stageId, Outcome = ending.FinishedOutcome, ReasonCode = ending.HaltCode,
        }, _logger, state.Id);
        state.Output[DesktopStepMailbox.OutcomeOutput] = "halted";
        if (IsCatalogRun(state)) state.Properties[BrainRunEndEvent.EndProperty] = string.Empty;
        // Saved first: the event says what the run keeps, and can go out again from there.
        await client.ImportStateAsync(state, ct).ConfigureAwait(false);
        if (_runClaimFence is InMemoryRunClaimFence && WorkflowRunClaimContext.CurrentLeaseFor(state.Id) is { } lease)
            await _runClaimFence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
        await MarkRootEndedIfFinishedAsync(state, ct).ConfigureAwait(false);
        await SendEndEventsAsync(state).ConfigureAwait(false);
    }

    /// <summary>The actions handed out and not reported back, of a run that is being ended and of the runs below it, which ended just before it.</summary>
    private async Task<List<string>> OpenActionsAsync(WorkflowState state, CancellationToken ct)
    {
        IEnumerable<string> open = Array.Empty<string>();
        // A step this engine cannot read does not stop the run from being ended.
        try { if (DirectiveOf(state) is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } step }) open = WaitForDesktopStepActivity.ActionKeysOf(step); }
        catch (JsonException) { }
        // Not of one that was ended before, on its own: the run went on after that, and may have done the action since.
        var below = (await ChildrenOfAsync(new[] { state.Id }, ct).ConfigureAwait(false))
            .Where(c => DesktopEventLedger.ReadEvents(c.WorkflowState).Any(e => e.ReasonCode is ParentCancelledCode or ParentExpiredCode))
            .SelectMany(c => DirectiveOf(c.WorkflowState)?.OpenActions ?? Array.Empty<string>());
        return open.Concat(below).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    private static readonly TimeSpan EndEventTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Sends the end events of finished catalog runs from outside their workflow. An event is built from what
    /// was saved, and its id is fixed, so sending it again adds nothing. Never fails the request.
    /// </summary>
    private async Task SendEndEventsAsync(params WorkflowState[] states)
    {
        if (!SendsEvents) return;
        try
        {
            if (WorkflowRunClaimContext.IsAnyLeaseLost
                || !await WorkflowRunClaimContext.VerifyCurrentAsync(CancellationToken.None).ConfigureAwait(false))
                return;
            var ends = states.Select(s => BrainRunEndEvent.From(s.Id, s.Properties)).OfType<TammaEvent>().Select(EventPersistenceMiddleware.ToWireRecord).ToList();
            if (ends.Count == 0) return;
            using var timeout = new CancellationTokenSource(EndEventTimeout);
            if (await _events!.AppendEventsAsync(ends, EventPersistenceMiddleware.CellTenant(states[0].Properties), timeout.Token).ConfigureAwait(false)) return;
            _logger.LogWarning("Brain cell end event of instance {InstanceId} was not saved", states[0].Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Brain cell end event of instance {InstanceId} failed ({Error})", states[0].Id, ex.GetType().Name);
        }
    }

    private bool SendsEvents => _events is not null && _capabilities is not { AllowsRemoteEventDrain: false };

    /// <summary>
    /// A client asks about a finished run: its end event goes out again, with those of the runs below it, in
    /// case the first try did not arrive. Nobody asks about a child once its parent has ended.
    /// </summary>
    private async Task ResendEndEventsAsync(WorkflowState state, CancellationToken ct)
    {
        if (state.Status == WorkflowStatus.Finished)
            await MarkRootEndedIfFinishedAsync(state, ct).ConfigureAwait(false);
        if (!SendsEvents || state.Status != WorkflowStatus.Finished || !state.Properties.ContainsKey(BrainRunEndEvent.EndProperty)) return;
        var states = new List<WorkflowState> { state };
        try
        {
            for (var level = await ChildrenOfAsync(new[] { state.Id }, ct).ConfigureAwait(false); level.Count > 0;
                 level = await ChildrenOfAsync(level.Select(c => c.Id), ct).ConfigureAwait(false))
                states.AddRange(level.Select(c => c.WorkflowState));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Brain cell could not read the runs below {InstanceId} ({Error})", state.Id, ex.GetType().Name);
        }
        await SendEndEventsAsync(states.ToArray()).ConfigureAwait(false);
    }

    private static string StageOf(WorkflowState state) => DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))?.StageId ?? "done";

    private static bool IsCancelledWithoutEnding(WorkflowState state)
        => state is { Status: WorkflowStatus.Finished, SubStatus: WorkflowSubStatus.Cancelled }
           && DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty)) is { } directive && !DesktopDirectiveKinds.IsTerminal(directive.Kind);

    private const string CancelledCode = "cancelled";
    private const string ParentCancelledCode = "parent_cancelled";
    public const string RunExpiredCode = "run_expired";
    public const string CellDeadlineCode = "cell_deadline";
    public const string ParentExpiredCode = "parent_expired";

    private static bool IsParkedExpiredRun(WorkflowState state)
        => state.Status == WorkflowStatus.Finished
           && state.SubStatus == WorkflowSubStatus.Cancelled
           && DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))
               is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: RunExpiredCode };

    /// <summary>
    /// Closes a run no client came back to: the root is parked at a client step (an
    /// <c>execute</c> or a fan-in), and neither it nor any run below it was updated since
    /// <paramref name="idleBefore"/>. Its children are ended first (<c>parent_expired</c>), then
    /// the root ends <c>run_expired</c>; a client that comes back later gets that halt. When a person refused a
    /// delivery in a flow the run started, it ends <c>not_delivered</c> instead.
    ///
    /// <para>A run waiting on a person (an <c>await_human</c> at the root or in a child) is never
    /// closed here: a question waits until it is answered, or until its own timeout. Neither is one that
    /// waits for a pull request's checks, until its deadline when it has one. Returns true
    /// when the run was closed; false when it no longer qualifies (re-checked under the root's lock).</para>
    /// </summary>
    public async Task<bool> ExpireParkedRunAsync(string rootId, DateTimeOffset idleBefore, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rootId)) return false;
        return await WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(rootId), _lockTimeout, ct, async lockCt =>
        {
            var root = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = rootId }, lockCt).ConfigureAwait(false))
                .FirstOrDefault();
            if (root is null || root.Status != WorkflowStatus.Running
                || !string.IsNullOrEmpty(root.ParentWorkflowInstanceId)
                || !string.Equals(PropString(root.WorkflowState, PropPool), _options.Pool.ToWire(), StringComparison.Ordinal)
                || RequiresEngineOf(root.WorkflowState) > BrainEngine.ApiVersion)
                return false;

            var client = await _runtime.CreateClientAsync(rootId, lockCt).ConfigureAwait(false);
            var (_, finishedRoot) = await FinishStoredClaimAsync(client, root.WorkflowState, lockCt).ConfigureAwait(false);
            if (finishedRoot is not null)
                return false;

            if (root.UpdatedAt >= idleBefore)
                return false;
            var directive = DesktopStepMailbox.Read(Prop(root.WorkflowState, DesktopStepMailbox.DirectiveProperty));
            if (!IsAtClientStep(directive) || IsOpenEndedWait(root.WorkflowState, idleBefore)) return false;

            // Every level below the root, parents before their children.
            var children = new List<WorkflowInstance>();
            for (var level = await ChildrenOfAsync(new[] { rootId }, lockCt).ConfigureAwait(false); level.Count > 0;
                 level = await ChildrenOfAsync(level.Select(c => c.Id), lockCt).ConfigureAwait(false))
                children.AddRange(level.OrderBy(c => c.Id, StringComparer.Ordinal));
            if (children.Any(c => !IsIdleChild(c, idleBefore))) return false;
            // A run with any part pinned to a flow version this cell cannot run waits for a newer cell.
            if (children.Any(c => RequiresEngineOf(c.WorkflowState) > BrainEngine.ApiVersion)) return false;
            if (BeforeChildLocksForTesting is { } hook) await hook().ConfigureAwait(false);

            // A child's next-step and respond lock only the child, so the root's lock does not
            // stop a child from moving. Take every child's lock (fixed order, each after its parent's,
            // as a cancel does), finish any pending stored claim on a child, re-read each one, and end none if any moved.
            var before = children.ToDictionary(c => c.Id, c => c.UpdatedAt, StringComparer.Ordinal);
            var childIds = children.Select(c => c.Id).ToList();
            var parents = children.Append(root).ToDictionary(c => c.Id, c => c.WorkflowState, StringComparer.Ordinal);
            var childrenEnded = await WithEveryInstanceLockAsync(childIds, lockCt, async () =>
            {
                if (childIds.Count == 0) return true;
                var now = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = childIds }, lockCt).ConfigureAwait(false)).ToList();
                var anyChildMoved = false;
                foreach (var child in now)
                {
                    if (!StoredClaimFinisher.HasPending(child.Id)) continue;
                    var childClient = await _runtime.CreateClientAsync(child.Id, lockCt).ConfigureAwait(false);
                    var (_, finishedChild) = await FinishStoredClaimAsync(childClient, child.WorkflowState, lockCt).ConfigureAwait(false);
                    if (finishedChild is not null) anyChildMoved = true;
                }
                if (anyChildMoved) return false;
                if (now.Count != childIds.Count
                    || now.Any(c => !IsIdleChild(c, idleBefore) || c.UpdatedAt != before[c.Id]))
                    return false;
                foreach (var child in Enumerable.Reverse(children))
                    await EndChildLockedAsync(parents[child.ParentWorkflowInstanceId!], child.Id, Ending.ParentExpired, lockCt).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (!childrenEnded)
            {
                _logger.LogInformation("Brain cell run {InstanceId} left open: a child moved while its deadline was checked", rootId);
                return false;
            }

            if (await EndRefusedAsync(client, await client.ExportStateAsync(lockCt).ConfigureAwait(false), directive, lockCt).ConfigureAwait(false))
            {
                _logger.LogInformation("Brain cell run {InstanceId} closed not_delivered at the deadline: a delivery below it was refused", rootId);
                return true;
            }
            await EndAndMarkAsync(client, directive!.StageId ?? "done", alreadyCancelled: false, Ending.Expired, lockCt).ConfigureAwait(false);
            _logger.LogInformation(
                "Brain cell run {InstanceId} closed run_expired at stage {Stage}: no client came back before the deadline ({Children} children)",
                rootId, directive!.StageId, children.Count);
            return true;
        }, _runClaimFence).ConfigureAwait(false);
    }

    /// <summary>A child that has not moved since <paramref name="idleBefore"/> and is not waiting on a person or for checks.</summary>
    private static bool IsIdleChild(WorkflowInstance child, DateTimeOffset idleBefore)
        => child.UpdatedAt < idleBefore
           && !IsOpenEndedWait(child.WorkflowState, idleBefore)
           && !(child.Status == WorkflowStatus.Running
                && DesktopStepMailbox.Read(Prop(child.WorkflowState, DesktopStepMailbox.DirectiveProperty))
                    is { Kind: DesktopDirectiveKinds.AwaitHuman });

    /// <summary>Runs <paramref name="action"/> holding every lock in <paramref name="instanceIds"/>, taken in order.</summary>
    private Task<bool> WithEveryInstanceLockAsync(IReadOnlyList<string> instanceIds, CancellationToken ct, Func<Task<bool>> action, int next = 0)
        => next >= instanceIds.Count
            ? action()
            : WithInstanceLockAsync(instanceIds[next], ct, () => WithEveryInstanceLockAsync(instanceIds, ct, action, next + 1));

    /// <summary>
    /// Test seam: runs before the locks of a run's children are taken, when the cell's deadline
    /// (<see cref="ExpireParkedRunAsync"/>) or the client expires the run, so a test can move a child there.
    /// </summary>
    internal Func<Task>? BeforeChildLocksForTesting { get; set; }

    private static bool IsCancelledRun(WorkflowState state)
        => state.Status == WorkflowStatus.Finished
           && state.SubStatus == WorkflowSubStatus.Cancelled
           && DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))
               is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: CancelledCode };

    private BrainCellResult<InternalCellDirectiveResponse> CancelledEnvelope(WorkflowState state)
        => Envelope(state, TerminalToken(state), new InternalCellDecision.Halt(new HaltReason
        {
            Code = HaltCode.Cancelled,
            Message = "Cancelled by the user.",
            OpenActions = DirectiveOf(state)?.OpenActions?.ToList(),
        }));

    private static RunContext? RunContextOf(WorkflowState state) => RunContextRules.Read(Prop(state, PropRunContext));

    // ── response building ───────────────────────────────────────────────

    /// <summary>
    /// Turns the committed state of an instance into the wire response. A pending
    /// <c>spawn_request</c> is served here: the children are started (each runs to its first
    /// step), the parent is resumed onto its fan-in bookmark, and the response is the
    /// <c>spawn_sub_workflows</c> decision.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct, bool tempRetryOn = false)
    {
        if (IsCancelledRun(state))
            return CancelledEnvelope(state);
        if (IsParkedExpiredRun(state))
            return Envelope(state, TerminalToken(state), new InternalCellDecision.Halt(new HaltReason
            {
                Code = HaltCode.RunExpired,
                Message = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))?.Message ?? RunExpiredCode,
                ReasonCode = HaltReason.NoNews,
                OpenActions = DirectiveOf(state)?.OpenActions?.ToList(),
            }));
        if (state.Status == WorkflowStatus.Finished && state.SubStatus != WorkflowSubStatus.Finished)
            return Faulted(state);
        if (state.SubStatus == WorkflowSubStatus.Faulted || state.Incidents.Count > 0)
            return Faulted(state);

        var directive = DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty));
        if (directive is null)
            return Faulted(state);

        if (state.Status == WorkflowStatus.Finished)
        {
            await MarkRootEndedIfFinishedAsync(state, ct).ConfigureAwait(false);
            if (!DesktopDirectiveKinds.IsTerminal(directive.Kind)) return Faulted(state);
            if (directive is { Kind: DesktopDirectiveKinds.Complete, NextFlowId: { } nextId }
                && await NextFlowOfAsync(state, nextId, ct).ConfigureAwait(false) is { } next)
                return Envelope(state, TerminalToken(state), new InternalCellDecision.Complete(new CompleteBody { StageId = directive.StageId, NextFlow = next }));
            return Envelope(state, TerminalToken(state), directive.Kind switch
            {
                DesktopDirectiveKinds.Complete => new InternalCellDecision.Complete(CompleteBodyOf(directive)),
                DesktopDirectiveKinds.NotDelivered => new InternalCellDecision.NotDelivered(
                    directive.ReasonCode == CatalogFlowPolicy.ReasonUndoFailed ? new NotDeliveredBody { ReasonCode = CatalogFlowPolicy.ReasonUndoFailed } : null),
                DesktopDirectiveKinds.Halt => new InternalCellDecision.Halt(new HaltReason
                {
                    Code = ParseHaltCode(directive.ReasonCode),
                    Message = directive.Message ?? "halted",
                }),
                _ => new InternalCellDecision.Escalate(new EscalationDirective
                {
                    StageId = directive.StageId,
                    ReasonCode = ProjectReasonCode(directive.ReasonCode, IsTempRetryEligible(state), tempRetryOn, IsCatalogRun(state)) ?? "escalated",
                    Message = directive.Message ?? "escalated",
                }),
            });
        }

        if (state.SubStatus != WorkflowSubStatus.Suspended || directive.BookmarkId is null
            || (directive.Kind != DesktopDirectiveKinds.RetryWait && state.Bookmarks.All(b => b.Id != directive.BookmarkId)))
            return Faulted(state);

        switch (directive.Kind)
        {
            case DesktopDirectiveKinds.Execute when directive.StepJson is not null:
                return Envelope(state, directive.BookmarkId,
                    new InternalCellDecision.Execute(await StepOfAsync(state, directive.StepJson, ct).ConfigureAwait(false)));

            case DesktopDirectiveKinds.RetryWait:
                return tempRetryOn
                    ? Envelope(state, directive.BookmarkId, WaitRetryOf(directive))
                    : BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");

            case DesktopDirectiveKinds.SpawnRequest when directive is { SubFlow: true, ChildRequests.Count: > 0 }:
                return await SpawnSubFlowAsync(client, state, directive, ct, tempRetryOn).ConfigureAwait(false);

            case DesktopDirectiveKinds.AwaitChildren when directive is { SubFlow: true, ChildRequests.Count: > 0 }:
                return await SubFlowEnvelopeAsync(state, directive, ct, tempRetryOn).ConfigureAwait(false);

            case DesktopDirectiveKinds.SpawnRequest when directive.ChildRequests is { Count: > 0 }:
                return await SpawnAsync(client, state, directive, ct).ConfigureAwait(false);

            // Its answer was lost, and the client asks where the run stands (continue).
            case DesktopDirectiveKinds.AwaitChildren when directive.ChildInstanceIds is { Count: > 0 }:
                return await FanOutEnvelopeAsync(state, directive, ct, tempRetryOn).ConfigureAwait(false);

            case DesktopDirectiveKinds.AwaitHuman when directive.WaitId is not null:
                return Envelope(state, directive.BookmarkId, AwaitHumanOf(state, directive, tempRetryOn));

            default:
                return Faulted(state);
        }
    }

    /// <summary>The wait's options as the client gets them: a catalog flow marks its own, a coded flow's are marked here.</summary>
    private IReadOnlyList<DesktopWaitOption>? OptionsOf(WorkflowState state, DesktopStepDirective wait)
    {
        if (IsCatalogRun(state)) return wait.Options;
        wait = wait with { Options = WaitApprovals.Mark(wait) };
        return PropString(state, PropMarkedAnswers) != "true" ? wait.Options
            : AutomaticAnswers.Mark(PropString(state, PropWorkflowId), wait, DesktopAssumptions.Read(PropString(state, DesktopAssumptions.WaitProperty)),
                PropString(state, AutomaticAnswers.RoundProperty) == "true", PropString(state, AutomaticAnswers.PersonOnlyProperty) == "true");
    }

    private static InternalCellDecision.WaitRetry WaitRetryOf(DesktopStepDirective directive)
        => new(new RetryWaitBody
        {
            StageId = directive.StageId,
            ReasonCode = directive.WaitReasonCode ?? StepErrorClassifier.TemporaryErrorExhausted,
            RetryAtMs = directive.RetryAtMs ?? 0,
            Attempt = directive.RetryAttempt ?? 1,
            MaxAttempts = directive.RetryMaxAttempts ?? RetryBackoffSchedule.Default.PausesSeconds.Count,
        });

    private static bool IsTempRetryEligible(WorkflowState state)
        => PropString(state, PropTemporaryErrorRetryEligible) == "true";

    private static bool LostTempRetryCapability(WorkflowState state, IReadOnlyList<string>? capabilities)
        => IsTempRetryEligible(state) && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.TemporaryErrorRetry);

    private static bool IsTempRetryEnabled(WorkflowState state, IReadOnlyList<string>? capabilities)
        => IsTempRetryEligible(state) && BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.TemporaryErrorRetry);

    private static string? ProjectReasonCode(string? reasonCode, bool tempRetryEligible, bool tempRetryOn, bool isCatalog)
        => tempRetryEligible && !tempRetryOn && reasonCode is StepErrorClassifier.AccountLimit
               or StepErrorClassifier.TemporaryErrorExhausted
               or StepErrorClassifier.RetryAfterExceedsWindow
            ? (isCatalog ? "stage_failed" : "step_failed")
            : reasonCode;

    /// <summary>
    /// Attaches validated closed retry fields (<c>reason_code</c>, <c>retry_after_ms</c>)
    /// onto the sanitized receipt JSON so <see cref="WaitForDesktopStepActivity"/> can classify temporary errors
    /// across every flow. Never called when <c>temporary_error_retry</c> is off.
    /// </summary>
    private static string AttachRetryReceiptFields(string receiptJson, StepReceipt receipt)
    {
        if (receipt.ReasonCode is null && receipt.RetryAfterMs is null)
            return receiptJson;
        if (System.Text.Json.Nodes.JsonNode.Parse(receiptJson) is not System.Text.Json.Nodes.JsonObject obj)
            return receiptJson;
        if (receipt.ReasonCode is { } rc && obj["reason_code"] is null) obj["reason_code"] = rc;
        if (receipt.RetryAfterMs is { } ra && obj["retry_after_ms"] is null) obj["retry_after_ms"] = ra;
        return obj.ToJsonString(BrainCellWire.Options);
    }

    private InternalCellDecision.AwaitHuman AwaitHumanOf(WorkflowState state, DesktopStepDirective directive, bool tempRetryOn = true)
    {
        directive = ProjectWaitDirective(state, directive)!;
        var text = CatalogAnswerRules.TextFor(PropString(state, CatalogAnswerRules.Property), directive.WaitId);
        return new(new InternalAwaitHuman
        {
            QuestionFill = text?.Question,
            QuestionsFrom = text?.QuestionsFrom,
            ReadsStages = text?.ReadsStages,
            WaitId = directive.WaitId!,
            StageId = directive.StageId,
            Kind = ParseWaitKind(directive.WaitKind),
            ReasonCode = ProjectReasonCode(directive.WaitReasonCode, IsTempRetryEligible(state), tempRetryOn, IsCatalogRun(state)),
            Question = directive.Question ?? string.Empty,
            Options = OptionsOf(state, directive)?
                .Select(o => new WaitOption { Id = o.Id, Label = o.Label, Orchestrator = o.Orchestrator, Approves = o.Approves, ActionKey = o.ActionKey })
                .ToList() ?? new List<WaitOption>(),
            Purpose = PropString(state, WaitPurposes.Property) is { } purpose && WaitPurposes.IsKnown(purpose) ? purpose : null,
            ActionKey = directive.ActionKey,
            Assumed = directive.Assumed == true ? true : null,
            AssumptionReason = directive.Assumed == true ? directive.AssumptionReason : null,
            Assumptions = DesktopAssumptions.Read(PropString(state, DesktopAssumptions.WaitProperty)),
            ExpiresAtMs = directive.ExpiresAtMs ?? 0,
            MeasuredFailure = PropString(state, PropRefusalDispute) == "true" && PropString(state, DesktopRefusalEvents.MeasuredFailureProperty) is { } failure
                ? BrainCellWire.Deserialize<MeasuredFailure>(failure) : null,
            Binds = CatalogAnswerRules.BindingFor(PropString(state, CatalogAnswerRules.Property), directive.WaitId),
            Questions = directive.Questions is { Count: > 0 } qs
                ? qs.Select(q => new WaitQuestion { Id = q.Id, Text = q.Text, Options = q.Options.ToList() }).ToList()
                : null,
            AllowAutoAnswer = directive.AllowAutoAnswer,
            AnswerStaysLocal = directive.AnswerStaysLocal || text?.QuestionsFrom is not null,
            PollIntervalMs = directive.PollIntervalMs,
        });
    }

    /// <summary>
    /// Only a run that finished with a document (desktop-requirements, desktop-debug), a coding
    /// result (desktop-coding), or that names the next workflow (desktop-triage routing a bug to
    /// desktop-debug) gets a complete body.
    /// </summary>
    private static CompleteBody? CompleteBodyOf(DesktopStepDirective directive)
    {
        var deferral = directive.DeferralJson is { } d ? BrainCellWire.Deserialize<DeferralResult>(d) : null;
        var childDeferrals = directive.ChildDeferralsJson is { } cd ? BrainCellWire.Deserialize<List<DeferralResult>>(cd) : null;
        var assumptions = DesktopAssumptions.Read(directive.AssumptionsJson);
        if (directive.CodingResultJson is { } coding)
            return new CompleteBody
            {
                StageId = directive.StageId, Coding = BrainCellWire.Deserialize<CodingResult>(coding),
                Deferral = deferral, ChildDeferrals = childDeferrals, Assumptions = assumptions,
            };
        if (directive.Document is null && directive.NextWorkflowId is null)
            // The issue cycle has no body, unless it or its children deferred review findings or assumed something.
            return deferral is null && childDeferrals is null && assumptions is null
                ? null
                : new CompleteBody { StageId = directive.StageId, Deferral = deferral, ChildDeferrals = childDeferrals, Assumptions = assumptions };
        return new CompleteBody
        {
            StageId = directive.StageId,
            Document = SummaryOf(directive.Document),
            Assumed = directive.Assumed == true,
            Assumptions = assumptions,
            NextWorkflowId = directive.NextWorkflowId,
            Fix = SummaryOf(directive.Fix),
            RegressionTest = SummaryOf(directive.RegressionTest),
            Deferral = deferral,
            ChildDeferrals = childDeferrals,
        };
    }

    /// <summary>
    /// The flow a finished run offers, on the version pinned at start. Nothing when a client could not start
    /// that version here now, and nothing for a child. The cell itself never starts it.
    /// </summary>
    private async Task<NextFlow?> NextFlowOfAsync(WorkflowState state, string id, CancellationToken ct)
    {
        if (PropString(state, PropParentInstance) is { Length: > 0 } || PropString(state, PropNextFlows) is not { Length: > 0 } json
            || JsonSerializer.Deserialize<Dictionary<string, string>>(json)?.GetValueOrDefault(id) is not { } version) return null;
        var flows = _flowStore.Active;
        if (flows is null || !BrainCellFlowRegistry.MayStart(flows, id, _options.Pool) || IsSwitchedOff(flows, id)) return null;
        return await ResolveFlowAsync(flows, id, FlowVersionRange.Parse(version), ct).ConfigureAwait(false) is { Row: not null } flow
               && await SwitchedOffBelowAsync(flows, flow, ct).ConfigureAwait(false) is null
            ? new NextFlow { WorkflowId = id, Version = version }
            : null;
    }

    private static DocumentSummary? SummaryOf(DesktopDocumentRef? doc)
        => doc is null
            ? null
            : new DocumentSummary
            {
                Kind = JsonSerializer.Deserialize<DocumentKind>($"\"{doc.Kind}\"", BrainCellWire.Options),
                Sha256 = doc.Sha256,
                ByteLen = doc.ByteLen,
            };

    /// <summary>
    /// Deterministic child id for a coded fan-out (<c>SpawnRequest</c>), derived from the parent
    /// instance, the fan-out bookmark, and child index: retrying or calling <c>continue</c> after a
    /// crash finds the children already created instead of spawning duplicates. Runs already at
    /// <c>AwaitChildren</c> read <see cref="DesktopStepDirective.ChildInstanceIds"/> and keep their
    /// existing ids unchanged.
    /// </summary>
    private static string FanOutChildId(WorkflowState parent, DesktopStepDirective directive, int index)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{parent.Id}:{directive.BookmarkId}:fanout:{index}")))[..32].ToLowerInvariant();

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> SpawnAsync(
        IWorkflowClient parent, WorkflowState parentState, DesktopStepDirective directive, CancellationToken ct)
    {
        // Check parent's bookmark & claim BEFORE creating any children so a refusal changes nothing.
        if (await CanClaimOrReplayBookmarkAsync(parent, parentState, directive.BookmarkId!, allowUnclaimedWithoutSwitch: false, ct)
                .ConfigureAwait(false) is { } parentRefused)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(parentRefused.Status, parentRefused.Code);

        var spawned = new List<InternalChildSpawn>();
        (int Status, string Code)? resumedRefusal = null;
        try
        {
            for (var i = 0; i < directive.ChildRequests!.Count; i++)
            {
                var child = directive.ChildRequests[i];
                if (!ChildWorkflows.TryGetValue(child.WorkflowId, out var definitionId)
                    || !BrainRoles.TryParseWire(child.Role, out var role))
                    throw new InvalidOperationException("fan-out names an unknown child workflow or role");

                var childId = FanOutChildId(parentState, directive, i);
                var childState = await WithInstanceLockAsync(childId, ct, async childCt =>
                {
                    var existing = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, childCt).ConfigureAwait(false)).FirstOrDefault();
                    if (existing is not null && IsHalfMade(existing.WorkflowState))
                    {
                        // Interrupted before its first directive was saved: remove and recreate under the same id.
                        await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, childCt).ConfigureAwait(false);
                        await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = childId }, childCt).ConfigureAwait(false);
                        existing = null;
                    }

                    if (existing is null)
                    {
                        var childClient = await _runtime.CreateClientAsync(childId, childCt).ConfigureAwait(false);
                        try
                        {
                            await childClient.CreateAndRunInstanceAsync(ChildRequestOf(parentState, child, definitionId), childCt).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsUniqueViolation(ex))
                        {
                            _logger.LogInformation("Brain cell fan-out child {ChildId} already committed; reading winning row", childId);
                        }
                        return await childClient.ExportStateAsync(childCt).ConfigureAwait(false);
                    }

                    var existingClient = await _runtime.CreateClientAsync(childId, childCt).ConfigureAwait(false);
                    var loaded = await existingClient.ExportStateAsync(childCt).ConfigureAwait(false);
                    (loaded, _) = await FinishStoredClaimAsync(existingClient, loaded, childCt).ConfigureAwait(false);
                    return loaded;
                }, createClaimIfMissing: true).ConfigureAwait(false);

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
                    Step = await StepOfAsync(childState, childDirective.StepJson, ct).ConfigureAwait(false),
                });
            }

            if (BeforeFanOutResumeForTesting is { } hook) await hook().ConfigureAwait(false);

            resumedRefusal = await ResumeAsync(parent, parentState, directive.BookmarkId!, new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputSpawnedChildIds] = JsonSerializer.Serialize(spawned.Select(c => c.ElsaInstanceId)),
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RunClaimLostException)
        {
            // Keep already-started suspended children (matching SpawnSubFlowAsync): their ids are
            // deterministic, so the next retry or continue picks them up instead of failing forever.
            _logger.LogError(ex, "Brain cell fan-out of instance {InstanceId} failed; keeping started children for retry", parentState.Id);
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "fan_out_failed");
        }
        if (resumedRefusal is not null)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumedRefusal.Value.Status, resumedRefusal.Value.Code);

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

    /// <summary>How a child of <paramref name="parentState"/> starts: on the version the parent pinned, with the parent's owner.</summary>
    private CreateAndRunWorkflowInstanceRequest ChildRequestOf(WorkflowState parentState, DesktopChildRequest child, string definitionId)
    {
        var parentProtocol = PropString(parentState, PropProtocolVersion) ?? BrainCellWire.ProtocolVersion;
        // The child runs the sub-flow version the parent pinned at start; a parent from before
        // flow versions (no pin) keeps the published one.
        var pin = PinnedSubflowsOf(parentState).TryGetValue(definitionId, out var p) ? p : null;
        // The request's text stays on the computer in a catalog flow, as a child too.
        var childIssueJson = pin is { Catalog: true } ? CatalogFlowPolicy.SafeIssueJson() : child.IssueJson;
        var childInput = new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputIssueJson] = childIssueJson,
            [DesktopStepMailbox.InputProtocolVersion] = parentProtocol,
        };
        if (pin is { Catalog: true } && CatalogFlowPolicy.ClosedInputsJson(child.Inputs) is { } flowInputs)
            childInput[CatalogFlowPolicy.FlowInputs] = flowInputs;
        var fileIssue = PropString(parentState, PropFileIssue) == "true";
        if (fileIssue) childInput[DesktopFileIssue.InputSupported] = true;
        // The published row can be anything (a Studio edit, another version): never start a new run's child on it.
        if (pin is null && PropString(parentState, PropFlowSha256) is not null)
            throw new InvalidOperationException($"the flow starts {definitionId} but does not list it in requires.flows");
        var childFlow = new Dictionary<string, object> { [DesktopStepMailbox.FlowIdProperty] = definitionId };
        if (PropString(parentState, PropMarkedAnswers) is { } marked) childFlow[PropMarkedAnswers] = marked;
        // Parent and child always agree on one saved #910 rule: an old parent (missing property) explicitly marks its child "false".
        childFlow[PropKeepCountsOnAutoRetry] = PropString(parentState, PropKeepCountsOnAutoRetry) == "true" ? "true" : "false";
        var parentTempRetry = IsTempRetryEligible(parentState);
        if (parentTempRetry) childFlow[PropTemporaryErrorRetryEligible] = "true";
        var approvalChanges = PropString(parentState, PropApprovalChanges) == "true";
        if (approvalChanges)
        {
            childInput[ApprovalChanges.InputSupported] = true;
            childFlow[PropApprovalChanges] = "true";
        }
        if (PropString(parentState, PropRefusalDispute) == "true")
        {
            childInput[DesktopStepMailbox.InputRefusalDisputeSupported] = true;
            childFlow[PropRefusalDispute] = "true";
        }
        var level = DepthOf(parentState.Properties) + 1;
        if (PropString(parentState, PropRefusalFlows) == "true" && level < BrainFlowSubflows.MaxDepth)
        {
            childInput[DesktopStepMailbox.InputRefusalFlowsSupported] = true;
            if (pin is { MissingToolRules: true }) childInput[DesktopStepMailbox.InputMissingToolRulesSupported] = true;
            childFlow[PropRefusalFlows] = "true";
        }
        if (pin is not null)
        {
            if (pin.Version is { } pv) childFlow[DesktopStepMailbox.FlowVersionProperty] = pv;
            if (pin.Sha256 is { } sha256) childFlow[PropFlowSha256] = sha256;
            if (pin.Catalog) childFlow[PropCatalogFlow] = "true";
            if (pin.Prompts is { } prompts) childFlow[PropPrompts] = JsonSerializer.Serialize(prompts);
            var requiredEngine = Math.Max(pin.RequiresEngine,
                Math.Max(parentTempRetry ? BrainEngine.EngineTemporaryErrorRetry : 0, approvalChanges ? ApprovalChanges.SinceEngine : 0));
            childFlow[PropRequiresEngine] = requiredEngine.ToString(CultureInfo.InvariantCulture);
            if (pin.Subflows is { Count: > 0 } own) childFlow[PropSubflows] = JsonSerializer.Serialize(own, BrainCellWire.Options);
        }
        else if (parentTempRetry || approvalChanges)
        {
            childFlow[PropRequiresEngine] = Math.Max(
                parentTempRetry ? BrainEngine.EngineTemporaryErrorRetry : 0,
                approvalChanges ? ApprovalChanges.SinceEngine : 0).ToString(CultureInfo.InvariantCulture);
        }
        return new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = pin is not null
                ? WorkflowDefinitionHandle.ByDefinitionVersionId(pin.DefinitionVersionId)
                : WorkflowDefinitionHandle.ByDefinitionId(definitionId, Elsa.Common.Models.VersionOptions.Published),
            ParentId = parentState.Id,
            CorrelationId = parentState.CorrelationId,
            Input = childInput,
            Properties = new Dictionary<string, object>(childFlow)
            {
                [PropFileIssue] = fileIssue ? "true" : string.Empty,
                // A v3 parent's children are v3 with full_v3 too (intervene checks both).
                [PropFullV3] = PropString(parentState, PropFullV3) == "true" ? "true" : string.Empty,
                [PropTenant] = PropString(parentState, PropTenant)!,
                [PropSeat] = PropString(parentState, PropSeat) ?? string.Empty,
                [PropPool] = PropString(parentState, PropPool)!,
                [PropRunId] = PropString(parentState, PropRunId) ?? string.Empty,
                [PropWorkflowId] = child.WorkflowId,
                // Children are pinned to the PARENT's versions (the gateway checks this).
                [PropWorkflowVersion] = WorkflowVersionOf(parentState),
                [PropPackVersion] = PackVersionOf(parentState),
                [PropParentInstance] = parentState.Id,
                [PropLevel] = level.ToString(CultureInfo.InvariantCulture),
                [PropIssueJson] = childIssueJson,
                [PropProtocolVersion] = parentProtocol,
                [PropRunContext] = PropString(parentState, PropRunContext) ?? string.Empty,
            },
        };
    }

    // ── sub_flow: the child of a catalog stage, or one per target ───────

    /// <summary>
    /// A run of the catalog engine: a version with a catalog spec, or any flow a <c>sub_flow</c> stage started.
    /// A run from before the stamp is one exactly when its id is.
    /// </summary>
    private bool IsCatalogRun(WorkflowState state)
        => PropString(state, PropCatalogFlow) == "true" || Prop(state, PropDepth) is not null
           || BrainCellFlowRegistry.IsCatalogFlow(PropString(state, PropWorkflowId) ?? string.Empty);

    private static bool IsSpawningSubFlow(DesktopStepDirective? directive)
        => directive is { Kind: DesktopDirectiveKinds.SpawnRequest, SubFlow: true };

    /// <summary>The run waits on its client: a step, its children, or a child whose start was cut off.</summary>
    internal static bool IsAtClientStep(DesktopStepDirective? directive)
        => directive is { Kind: DesktopDirectiveKinds.Execute or DesktopDirectiveKinds.AwaitChildren } || IsSpawningSubFlow(directive);

    /// <summary>The children a waiting run may have, also one whose start was cut off.</summary>
    private static IReadOnlyList<string> OpenChildIds(WorkflowState state, DesktopStepDirective? directive)
        => IsSpawningSubFlow(directive) ? directive!.ChildRequests!.Select(c => SubFlowChildId(state, directive, c)).ToList()
            : directive is { Kind: DesktopDirectiveKinds.SpawnRequest, ChildRequests.Count: > 0 } ? directive.ChildRequests.Select((_, i) => FanOutChildId(state, directive, i)).ToList()
            : directive is { Kind: DesktopDirectiveKinds.AwaitChildren, ChildInstanceIds: { } ids } ? ids
            : Array.Empty<string>();

    /// <summary>
    /// The child's id follows from the wait that asks for it, which is saved before the child starts:
    /// asking again after a crash finds the same child, and coming back to the stage makes a new one.
    /// </summary>
    private static string SubFlowChildId(WorkflowState parent, DesktopStepDirective directive, DesktopChildRequest child)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{parent.Id}:{directive.BookmarkId}{(child.Target is { } n ? $":{n}" : "")}")))[..32].ToLowerInvariant();

    private static string? TargetIdOf(DesktopChildRequest child) => child.Target is { } n ? CatalogTargets.IdOf(n) : null;

    /// <summary>Test seam: runs after a <c>sub_flow</c> child was saved and before its parent knows it.</summary>
    internal Func<Task>? BeforeFanOutResumeForTesting { get; set; }

    /// <summary>
    /// Starts each child of a <c>sub_flow</c> stage, or finds the one an earlier try started, and moves the
    /// parent on to wait for them. When it fails, the children stay: the next try picks them up.
    /// The caller holds the parent's lock.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> SpawnSubFlowAsync(
        IWorkflowClient parent, WorkflowState parentState, DesktopStepDirective directive, CancellationToken ct, bool tempRetryOn = false)
    {
        // Check parent's bookmark & claim BEFORE creating any children so a refusal changes nothing.
        if (await CanClaimOrReplayBookmarkAsync(parent, parentState, directive.BookmarkId!, allowUnclaimedWithoutSwitch: true, ct)
                .ConfigureAwait(false) is { } parentRefused)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(parentRefused.Status, parentRefused.Code);

        var childIds = directive.ChildRequests!.Select(c => SubFlowChildId(parentState, directive, c)).ToList();
        (int Status, string Code)? resumedRefusal = null;
        try
        {
            foreach (var (child, childId) in directive.ChildRequests!.Zip(childIds)) await StartOrFindAsync(child, childId).ConfigureAwait(false);
            if (BeforeFanOutResumeForTesting is { } hook) await hook().ConfigureAwait(false);

            resumedRefusal = await ResumeAsync(parent, parentState, directive.BookmarkId!, new Dictionary<string, object>
            {
                [DesktopStepMailbox.InputSpawnedChildIds] = JsonSerializer.Serialize(childIds),
            }, ct, allowUnclaimedWithoutSwitch: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RunClaimLostException)
        {
            _logger.LogError(ex, "Brain cell could not start the sub-flow of instance {InstanceId}; the next request tries again", parentState.Id);
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "fan_out_failed");
        }
        if (resumedRefusal is not null)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(resumedRefusal.Value.Status, resumedRefusal.Value.Code);

        var after = await parent.ExportStateAsync(ct).ConfigureAwait(false);
        return DesktopStepMailbox.Read(Prop(after, DesktopStepMailbox.DirectiveProperty)) is { Kind: DesktopDirectiveKinds.AwaitChildren, BookmarkId: not null } awaiting
            ? await SubFlowEnvelopeAsync(after, awaiting, ct, tempRetryOn).ConfigureAwait(false)
            : Faulted(after);

        async Task StartOrFindAsync(DesktopChildRequest child, string childId)
        {
            await WithInstanceLockAsync(childId, ct, async childCt =>
            {
                var existing = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, childCt).ConfigureAwait(false)).FirstOrDefault();
                if (existing is not null && IsHalfMade(existing.WorkflowState))
                {
                    // Interrupted before its first directive was saved: remove and recreate under the same id.
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, childCt).ConfigureAwait(false);
                    await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = childId }, childCt).ConfigureAwait(false);
                    existing = null;
                }
                if (existing is null)
                {
                    var request = ChildRequestOf(parentState, child, child.WorkflowId);
                    request.Properties![PropDepth] = (DepthOf(parentState.Properties) + 1).ToString(CultureInfo.InvariantCulture);
                    var childClient = await _runtime.CreateClientAsync(childId, childCt).ConfigureAwait(false);
                    try
                    {
                        await childClient.CreateAndRunInstanceAsync(request, childCt).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsUniqueViolation(ex))
                    {
                        _logger.LogInformation("Brain cell sub-flow child {ChildId} already committed; reading winning row", childId);
                    }
                    var childState = await childClient.ExportStateAsync(childCt).ConfigureAwait(false);
                    if (DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty)) is null)
                        throw new InvalidOperationException("child did not reach a first step");
                }
                return true;
            }, createClaimIfMissing: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The unfinished parts of an issue cycle that waits for them, each where it is now. A part at a question has no step, only its
    /// state; the client asks for it by its own id. An ended part is left out, so the list can be empty.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> FanOutEnvelopeAsync(
        WorkflowState parent, DesktopStepDirective directive, CancellationToken ct, bool tempRetryOn = false)
    {
        var (waiting, states) = await UnfinishedChildrenAsync(parent, directive, RunContextOf(parent), withPrompts: true, ct, tempRetryOn).ConfigureAwait(false);
        var parts = new List<InternalChildSpawn>();
        foreach (var child in waiting)
        {
            if (child.Decision is not InternalCellDecision.Execute { Step: { } step }) continue;
            if (!BrainRoles.TryParseWire(DesktopCyclePolicy.ChildRoleOf(child.WorkflowId), out var role)) return Faulted(parent);
            parts.Add(new InternalChildSpawn { ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowId = child.WorkflowId, Role = role, Step = step });
        }
        return Envelope(parent, directive.BookmarkId!, new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
        {
            StageId = directive.StageId, AwaitAll = directive.AwaitAll, Children = parts, ChildStates = states,
        }));
    }

    /// <summary>The parent waits for its children: what each is doing now, and its step when it has one.</summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> SubFlowEnvelopeAsync(
        WorkflowState parent, DesktopStepDirective directive, CancellationToken ct, bool tempRetryOn = false)
    {
        // They differ in their target only.
        var child = directive.ChildRequests![0];
        if (!BrainRoles.TryParseWire(child.Role, out var role)) return Faulted(parent);
        var requests = directive.ChildInstanceIds!.Zip(directive.ChildRequests).ToDictionary(c => c.First, c => c.Second, StringComparer.Ordinal);
        var asks = PinnedSubflowsOf(parent).GetValueOrDefault(child.WorkflowId)?.TargetInputs ?? new();
        var (waiting, states) = await UnfinishedChildrenAsync(parent, directive, RunContextOf(parent), withPrompts: true, ct, tempRetryOn).ConfigureAwait(false);
        return Envelope(parent, directive.BookmarkId!, new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
        {
            StageId = directive.StageId,
            AwaitAll = directive.AwaitAll,
            Children = waiting.Where(c => c.Decision is InternalCellDecision.Execute).Select(c => new InternalChildSpawn
            {
                ElsaInstanceId = c.ElsaInstanceId,
                BookmarkToken = c.BookmarkToken,
                WorkflowId = child.WorkflowId,
                Role = role,
                Step = ((InternalCellDecision.Execute)c.Decision!).Step,
                Inputs = InputsOf(requests[c.ElsaInstanceId], asks),
                ReadsStages = child.ReadsStages is { Count: > 0 } reads ? reads.ToList() : null,
                Target = directive.ForEachJson is not null ? TargetIdOf(requests[c.ElsaInstanceId]) : null,
            }).ToList(),
            ChildStates = states,
            ForEach = directive.ForEachJson is { } each ? BrainCellWire.Deserialize<CatalogForEach>(each) : null,
            Output = directive.OutputJson is { } output ? BrainCellWire.Deserialize<CatalogOutput>(output) : null,
            CountTargets = directive.CountTargets,
        }));
    }

    /// <summary>The fixed inputs of the caller's flow, and the target's number and their count when the child's contract asks for them.</summary>
    private static Dictionary<string, string>? InputsOf(DesktopChildRequest child, IReadOnlyCollection<string> asks)
    {
        var inputs = new Dictionary<string, string>(child.Inputs ?? new Dictionary<string, string>());
        if (child is { Target: { } target, Count: { } count })
        {
            if (asks.Contains(CatalogFlowPolicy.InputIndex)) inputs[CatalogFlowPolicy.InputIndex] = target.ToString(CultureInfo.InvariantCulture);
            if (asks.Contains(CatalogFlowPolicy.InputCount)) inputs[CatalogFlowPolicy.InputCount] = count.ToString(CultureInfo.InvariantCulture);
        }
        return inputs.Count > 0 ? inputs : null;
    }

    /// <summary>
    /// How a finished <c>sub_flow</c> child ended, from the cell's own record. Only a run that finished
    /// complete is <c>completed</c>; one that delivered nothing, was undone or gave up is <c>escalated</c>,
    /// and one that was halted, cancelled, expired or broke is <c>halted</c>.
    /// </summary>
    private static DesktopChildResult SubFlowResultOf(WorkflowState child)
    {
        var final = DesktopStepMailbox.Read(Prop(child, DesktopStepMailbox.DirectiveProperty));
        // Also true of a run the person cancelled from outside its flow.
        var stopped = final is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: CatalogFlowPolicy.ReasonCancelled };
        if (child.SubStatus != WorkflowSubStatus.Finished) final = null;
        return new DesktopChildResult(child.Id, final?.Kind switch
        {
            DesktopDirectiveKinds.Complete => CatalogFlowPolicy.OutcomeCompleted,
            DesktopDirectiveKinds.Escalate or DesktopDirectiveKinds.NotDelivered => CatalogFlowPolicy.OutcomeEscalated,
            _ => CatalogFlowPolicy.OutcomeHalted,
        }, FlowOutcome: final?.FlowOutcome, Refusal: PropString(child, PropDeliveryRefused), Stopped: stopped,
            EndedByPerson: PropString(child, PropEndedByPerson) == "true", AnsweredByPerson: PropString(child, PropAnsweredByPerson) == "true");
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
            // Read under the child's lock (order parent → child, as a parent cancel does), so a
            // child cancel in progress is seen before it starts or after it has written `halted`.
            var (childState, error) = await WithInstanceLockAsync(child.ElsaInstanceId, ct, async () =>
            {
                var (_, s, e) = await LoadOwnedAsync(
                        child.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, ct)
                    .ConfigureAwait(false);
                return (s, e);
            }).ConfigureAwait(false);
            if (error is { Status: 503 }) return (new(), error);
            if (error is not null
                || !string.Equals(PropString(childState!, PropParentInstance), parent.Id, StringComparison.Ordinal))
                return (new(), (409, "fan_in_mismatch"));
            if (childState!.Status != WorkflowStatus.Finished)
                return (new(), (409, "child_not_finished"));

            if (directive.SubFlow)
            {
                // The client says only whether the child completed; the cell knows how it ended otherwise.
                var ended = SubFlowResultOf(childState);
                if (ended.Outcome == CatalogFlowPolicy.OutcomeCompleted != (child.Outcome == ChildOutcome.Completed))
                    return (new(), (409, "child_outcome_mismatch"));
                if (directive.ForEachJson is not null)
                {
                    var index = expected.ToList().IndexOf(child.ElsaInstanceId);
                    var item = request.Receipt!.Items!.Single(i => i.Id == TargetIdOf(directive.ChildRequests![index]));
                    // A completed part may still not fit with the others. Nothing else the client says goes against the record.
                    if (ended.Outcome == CatalogFlowPolicy.OutcomeCompleted != (item.Status == CatalogTargets.Succeeded || item.ReasonCode == CatalogTargets.MergeConflict))
                        return (new(), (409, "child_outcome_mismatch"));
                }
                results.Add(ended);
                continue;
            }

            var actual = childState.Output.TryGetValue(DesktopStepMailbox.OutcomeOutput, out var o) ? o?.ToString() : null;
            // A cancel that stopped after Elsa cancelled the child, before the bridge wrote its
            // outcome: the child is still cancelled, so it counts as halted.
            if (actual is null && childState.SubStatus == WorkflowSubStatus.Cancelled) actual = "halted";
            var claimed = JsonSerializer.Serialize(child.Outcome, BrainCellWire.Options).Trim('"');
            if (!string.Equals(actual, claimed, StringComparison.Ordinal))
                return (new(), (409, "child_outcome_mismatch"));
            // An escalated or cancelled child: carry the reason from its own terminal directive, so the parent
            // can ask the person with it, or say who stopped it. The cell's record, never a client-supplied reason.
            var final = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
            // A completed child's deferrals (its own and its children's) go up with it, from the
            // cell's record: the root schedules their follow-ups once it is delivered.
            var deferrals = actual == "completed" ? DesktopFileIssue.AllOf(final) : new List<DeferralResult>();
            var deferralsJson = deferrals.Count == 0 ? null : BrainCellWire.Serialize(deferrals);
            results.Add(actual == "escalated" && final is { Kind: DesktopDirectiveKinds.Escalate }
                    || actual == "halted" && final is { Kind: DesktopDirectiveKinds.Halt, ReasonCode: CancelledCode }
                ? new DesktopChildResult(child.ElsaInstanceId, claimed, final.ReasonCode, final.Message, final.StageId)
                : new DesktopChildResult(child.ElsaInstanceId, claimed, DeferralsJson: deferralsJson,
                    AssumptionsJson: actual == "completed" ? final?.AssumptionsJson : null));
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
    /// Runs <paramref name="action"/> holding the lock of every unfinished run below <paramref name="parentIds"/>,
    /// whose own locks the caller holds. A child starts only under its parent's lock, so with the parents
    /// held a level cannot grow. Parents before their children, each level in id order, as the parked-run expiry does.
    /// </summary>
    private async Task<(int Status, string Code)?> WithTreeLockedAsync(
        IReadOnlyList<string> parentIds, HashSet<string> held, CancellationToken ct, Func<IReadOnlySet<string>, Task<(int Status, string Code)?>> action)
    {
        var level = (await ChildrenOfAsync(parentIds, ct).ConfigureAwait(false))
            .Where(c => c.Status != WorkflowStatus.Finished).Select(c => c.Id).Order(StringComparer.Ordinal).ToList();
        return level.Count == 0 ? await action(held).ConfigureAwait(false) : await LockFromAsync(0).ConfigureAwait(false);

        Task<(int Status, string Code)?> LockFromAsync(int next)
        {
            if (next == level.Count) return WithTreeLockedAsync(level, held, ct, action);
            return WithInstanceLockAsync(level[next], ct, () =>
            {
                held.Add(level[next]);
                return LockFromAsync(next + 1);
            });
        }
    }

    private async Task<bool> HasOpenEndedWaitBelowAsync(string instanceId, CancellationToken ct)
    {
        for (var level = await ChildrenOfAsync(new[] { instanceId }, ct).ConfigureAwait(false); level.Count > 0;
             level = await ChildrenOfAsync(level.Select(c => c.Id), ct).ConfigureAwait(false))
            if (level.Any(c => IsOpenEndedWait(c.WorkflowState))) return true;
        return false;
    }

    /// <summary>
    /// What a run whose client is gone resumes with. When a person refused a delivery in a flow its <c>sub_flow</c>
    /// stage started, that goes with it: the refusal decides how the run ends. Read it after those flows have ended.
    /// </summary>
    private async Task<Dictionary<string, object>> ExpiredInputAsync(WorkflowState state, DesktopStepDirective directive, CancellationToken ct)
    {
        var input = new Dictionary<string, object> { [DesktopStepMailbox.InputStepExpired] = "true" };
        if (!directive.SubFlow && !IsSpawningSubFlow(directive)) return input;
        var ids = OpenChildIds(state, directive);
        var refusals = (await ChildrenOfAsync(new[] { state.Id }, ct).ConfigureAwait(false))
            .Where(c => ids.Contains(c.Id, StringComparer.Ordinal)).Select(c => PropString(c.WorkflowState, PropDeliveryRefused)).ToList();
        if (CatalogFlowPolicy.RefusalReceiptJson(refusals) is { } receipt) input[DesktopStepMailbox.InputReceipt] = receipt;
        return input;
    }

    /// <summary>
    /// Ends a run past the cell's deadline as not delivered when a person refused a delivery in a flow it started;
    /// false, with nothing done, when nobody did. The caller holds its lock, and the flows below it have ended.
    /// </summary>
    private async Task<bool> EndRefusedAsync(IWorkflowClient client, WorkflowState state, DesktopStepDirective? directive, CancellationToken ct)
    {
        if (directive?.BookmarkId is not { } bookmark || state.Status == WorkflowStatus.Finished) return false;
        var input = await ExpiredInputAsync(state, directive, ct).ConfigureAwait(false);
        if (!input.ContainsKey(DesktopStepMailbox.InputReceipt)) return false;
        // The sweep tries again later.
        if (await ResumeAsync(client, state, bookmark, input, ct, allowUnclaimedWithoutSwitch: true).ConfigureAwait(false) is { } error)
            throw new InvalidOperationException($"Brain cell run {state.Id} could not end: {error.Code}");
        await SendEndEventsAsync(await client.ExportStateAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Closes or cancels every spawned fan-out child still parked when its parent's suspension
    /// window expires, so no child workflow or bookmark is left orphaned in Postgres. The caller
    /// holds the locks in <paramref name="held"/>. When <paramref name="checkOnly"/> is true,
    /// verifies every open child recursively without mutating anything so a refusal leaves all
    /// children untouched.
    /// </summary>
    private async Task<(int Status, string Code)?> CloseExpiredChildrenAsync(
        WorkflowState parent, IReadOnlyList<string> childInstanceIds, IReadOnlySet<string> held, CancellationToken ct,
        bool checkOnly = false)
    {
        var tenantId = PropString(parent, PropTenant) ?? string.Empty;
        var seatId = PropString(parent, PropSeat) ?? string.Empty;

        foreach (var childId in childInstanceIds)
        {
            if (string.IsNullOrWhiteSpace(childId)) continue;
            // One that is not held had finished, or never started.
            if (await (held.Contains(childId) ? CloseAsync() : WithInstanceLockAsync(childId, ct, CloseAsync)).ConfigureAwait(false) is { } error) return error;

            async Task<(int Status, string Code)?> CloseAsync()
            {
                var (childClient, childState, childError) = await LoadOwnedAsync(childId, tenantId, seatId, ct)
                    .ConfigureAwait(false);
                if (childError is { Status: 503 }) return childError;
                if (childError is not null || childClient is null || childState is null)
                    return null;
                if (!string.Equals(PropString(childState, PropParentInstance), parent.Id, StringComparison.Ordinal))
                    return null;
                if (childState.Status == WorkflowStatus.Finished)
                {
                    if (checkOnly) return null;
                    // An earlier try may have stopped after Elsa cancelled the child, or before its end was sent.
                    if (IsCatalogRun(childState) && IsCancelledWithoutEnding(childState))
                        await EndAndMarkAsync(childClient, StageOf(childState), alreadyCancelled: true, Ending.ParentExpired, ct).ConfigureAwait(false);
                    else
                        await SendEndEventsAsync(childState).ConfigureAwait(false);
                    return null;
                }

                var childDirective = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
                if (await CloseExpiredChildrenAsync(childState, OpenChildIds(childState, childDirective), held, ct, checkOnly).ConfigureAwait(false) is { } notClosed) return notClosed;
                if (checkOnly)
                {
                    return childDirective?.BookmarkId is not null && IsAtClientStep(childDirective)
                        ? await CanClaimOrReplayBookmarkAsync(childClient, childState, childDirective.BookmarkId,
                            allowUnclaimedWithoutSwitch: IsSpawningSubFlow(childDirective), ct).ConfigureAwait(false)
                        : null;
                }

                var closedViaResume = false;
                if (childDirective?.BookmarkId is not null && IsAtClientStep(childDirective))
                {
                    var expiredInput = await ExpiredInputAsync(childState, childDirective, ct).ConfigureAwait(false);
                    var res = await ResumeAsync(childClient, childState, childDirective.BookmarkId, expiredInput, ct,
                        allowUnclaimedWithoutSwitch: IsSpawningSubFlow(childDirective)).ConfigureAwait(false);
                    if (res is not null)
                        return res;
                    var updated = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                    closedViaResume = updated.Status == WorkflowStatus.Finished;
                }

                if (!closedViaResume && IsCatalogRun(childState))
                {
                    await EndAndMarkAsync(childClient, StageOf(childState), alreadyCancelled: false, Ending.ParentExpired, ct).ConfigureAwait(false);
                }
                else if (!closedViaResume)
                {
                    await childClient.CancelAsync(ct).ConfigureAwait(false);
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, ct)
                        .ConfigureAwait(false);
                }

                _logger.LogDebug(
                    "Closed expired fan-out child instance {ChildInstanceId} for parent {ParentInstanceId}",
                    childId, parent.Id);
                return null;
            }
        }
        return null;
    }

    // ── Elsa plumbing ───────────────────────────────────────────────────

    /// <summary>Test seam invoked right before the atomic bookmark-delete + claim-store transaction.</summary>
    internal Func<Task>? BeforeBookmarkClaimForTesting { get; set; }

    /// <summary>Test seam invoked right after the atomic bookmark-delete + claim-store transaction commits.</summary>
    internal Func<Task>? AfterBookmarkClaimForTesting { get; set; }

    private Task<(WorkflowState State, FinishedStoredClaim? Finished)> FinishStoredClaimAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct)
        => StoredClaimFinisher.FinishIfPendingAsync(client, state, _bookmarks, ct);

    private async Task FinishStoredClaimsBelowAsync(IReadOnlySet<string> held, CancellationToken ct)
    {
        foreach (var childId in held)
        {
            if (!StoredClaimFinisher.HasPending(childId)) continue;
            var childClient = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
            var childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
            await FinishStoredClaimAsync(childClient, childState, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Read-only pre-check used before multi-instance side effects (closing children on expiry,
    /// spawning fan-out children) so a refused resume leaves every child untouched.
    /// </summary>
    private async Task<(int Status, string Code)?> CanClaimOrReplayBookmarkAsync(
        IWorkflowClient client, WorkflowState state, string bookmarkId, bool allowUnclaimedWithoutSwitch, CancellationToken ct)
    {
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmarkId, ct).ConfigureAwait(false))
            return (409, "instance_state_not_ready");

        if (await _bookmarks.FindAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct).ConfigureAwait(false) is not null)
            return null;

        var hasStoredClaim = WorkflowRunClaimContext.CurrentLeaseFor(state.Id) is { } lease
            && string.Equals(lease.PreviousClaimedBookmarkId, bookmarkId, StringComparison.Ordinal)
            && lease.PreviousClaimedInputJson is not null;
        return hasStoredClaim || allowUnclaimedWithoutSwitch || _options.ResumeUnclaimed
            ? null
            : (409, "bookmark_claimed");
    }

    /// <summary>
    /// Resumes <paramref name="bookmarkId"/> exactly once: waits until the stored state can continue
    /// it (<see cref="ResumeGuard"/>), atomically deletes the bookmark row and stores the accepted
    /// input with the claim in one transaction, prunes orphan bookmark rows once claimed, and runs.
    /// Once stored with a claim, the input stays until the saved state consumes the bookmark (cleared
    /// atomically in <see cref="RunClaimFencingSaveChangesInterceptor"/>); it is never released back.
    /// </summary>
    private async Task<(int Status, string Code)?> ResumeAsync(
        IWorkflowClient client, WorkflowState state, string bookmarkId, IDictionary<string, object> input,
        CancellationToken ct, bool allowUnclaimedWithoutSwitch = false)
    {
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmarkId, ct).ConfigureAwait(false))
            return (409, "instance_state_not_ready");

        var live = ResumeGuard.IsResumable(state, bookmarkId)
            ? state
            : await client.ExportStateAsync(ct).ConfigureAwait(false);
        var liveIds = live.Bookmarks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var instanceRows = (await _bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = state.Id }, ct)
            .ConfigureAwait(false)).ToList();

        if (BeforeBookmarkClaimForTesting is { } beforeClaim)
            await beforeClaim().ConfigureAwait(false);

        var allowUnclaimed = allowUnclaimedWithoutSwitch || _options.ResumeUnclaimed;
        var incomingInputJson = ClaimInputCodec.Serialize(input);
        var activeLease = _runClaimFence is not null ? WorkflowRunClaimContext.CurrentLeaseFor(state.Id) : null;
        BookmarkClaimResult claim;
        if (_runClaimFence is not null && activeLease is not null)
        {
            claim = await _runClaimFence.TryClaimBookmarkAsync(
                state.Id,
                activeLease.Generation,
                bookmarkId,
                incomingInputJson,
                allowUnclaimedRecovery: allowUnclaimed,
                deleteBookmarkFallback: async token =>
                    await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkId = bookmarkId }, token)
                        .ConfigureAwait(false) > 0,
                ct).ConfigureAwait(false);
        }
        else
        {
            var deleted = await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct)
                .ConfigureAwait(false) > 0;
            claim = deleted
                ? new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, incomingInputJson)
                : allowUnclaimed
                    ? new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedUnclaimedRecovery, incomingInputJson)
                    : new BookmarkClaimResult(BookmarkClaimOutcome.NotClaimed);
        }

        if (claim.Outcome == BookmarkClaimOutcome.NotClaimed)
            return (409, "bookmark_claimed");

        if (AfterBookmarkClaimForTesting is { } afterClaim)
            await afterClaim().ConfigureAwait(false);

        // Only prune orphan bookmark rows once we know we are resuming this instance.
        var orphanIds = instanceRows
            .Where(b => !liveIds.Contains(b.Id) && !string.Equals(b.Id, bookmarkId, StringComparison.Ordinal))
            .Select(b => b.Id)
            .ToList();
        if (orphanIds.Count > 0)
            await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkIds = orphanIds }, ct).ConfigureAwait(false);

        var effectiveInput = claim.Outcome == BookmarkClaimOutcome.ReplayedStoredClaim && claim.StoredInputJson is not null
            ? ClaimInputCodec.Deserialize(claim.StoredInputJson)
            : input;

        var response = await client.RunInstanceAsync(
            new RunWorkflowInstanceRequest { BookmarkId = bookmarkId, Input = effectiveInput }, ct).ConfigureAwait(false);
        if (response.Status == WorkflowStatus.Finished && response.SubStatus == WorkflowSubStatus.Faulted)
            _logger.LogError("Brain cell instance {InstanceId} faulted on resume", state.Id);

        if (_runClaimFence is InMemoryRunClaimFence && activeLease is not null)
        {
            var after = await client.ExportStateAsync(ct).ConfigureAwait(false);
            if (after.Status == WorkflowStatus.Finished
                || !after.Bookmarks.Any(b => string.Equals(b.Id, bookmarkId, StringComparison.Ordinal)))
                await _runClaimFence.ClearBookmarkClaimAsync(state.Id, activeLease.Generation, CancellationToken.None)
                    .ConfigureAwait(false);
        }

        return null;
    }

    private const string DelayBookmarkName = "Elsa.Delay";
    private const int DelayRepairBatchSize = 100;

    /// <summary>Test seam for exercising multi-batch delay repair.</summary>
    internal int DelayRepairBatchSizeForTesting { get; set; } = DelayRepairBatchSize;

    /// <summary>Test seam invoked between delay-repair batches (e.g. to finish an earlier run).</summary>
    internal Func<Task>? AfterDelayRepairBatchForTesting { get; set; }

    /// <summary>
    /// Repairs any <c>Elsa.Delay</c> timeout bookmark present in <paramref name="state"/> whose row
    /// in Elsa's <c>Bookmarks</c> table was lost to an earlier mid-resume process kill, and re-arms
    /// it on <see cref="IWorkflowScheduler"/> so the timed wait still expires. If scheduling fails
    /// after the row was saved, the just-saved row is removed so the next repair attempt retries
    /// without waiting for a restart. The caller holds the instance lock.
    /// </summary>
    internal async Task<int> EnsureDelayBookmarkAsync(WorkflowState state, CancellationToken ct)
    {
        if (state.Status != WorkflowStatus.Running || state.SubStatus != WorkflowSubStatus.Suspended)
            return 0;
        var delayBookmarks = state.Bookmarks
            .Where(b => string.Equals(b.Name, DelayBookmarkName, StringComparison.Ordinal))
            .ToList();
        if (delayBookmarks.Count == 0) return 0;

        var existingIds = (await _bookmarks.FindManyAsync(
                new BookmarkFilter { WorkflowInstanceId = state.Id, Name = DelayBookmarkName }, ct)
            .ConfigureAwait(false)).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var directive = DirectiveOf(state);
        var repaired = 0;

        foreach (var bm in delayBookmarks)
        {
            if (existingIds.Contains(bm.Id)) continue;
            var resumeAt = bm.Payload is DelayPayload dp
                ? dp.ResumeAt
                : directive?.ExpiresAtMs is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(directive.ExpiresAtMs.Value)
                    : directive?.RetryAtMs is > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(directive.RetryAtMs.Value)
                        : (DateTimeOffset?)null;
            if (resumeAt is null) continue;

            var payload = bm.Payload as DelayPayload ?? new DelayPayload(resumeAt.Value);
            await _bookmarks.SaveAsync(new StoredBookmark
            {
                Id = bm.Id,
                Name = bm.Name,
                ActivityTypeName = bm.Name,
                Hash = bm.Hash,
                WorkflowInstanceId = state.Id,
                ActivityInstanceId = bm.ActivityInstanceId,
                CorrelationId = state.CorrelationId,
                Payload = payload,
                Metadata = bm.Metadata,
                CreatedAt = bm.CreatedAt,
            }, ct).ConfigureAwait(false);

            if (_workflowScheduler is not null)
            {
                try
                {
                    await _workflowScheduler.ScheduleAtAsync(
                        $"tamma-delay-repair:{state.Id}:{bm.Id}",
                        new ScheduleExistingWorkflowInstanceRequest
                        {
                            WorkflowInstanceId = state.Id,
                            BookmarkId = bm.Id,
                        },
                        resumeAt.Value,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not RunClaimLostException)
                {
                    // Roll back the row we just inserted so a retry without restart still sees
                    // the missing delay bookmark and schedules it cleanly.
                    try
                    {
                        await _bookmarks.DeleteAsync(new BookmarkFilter { BookmarkId = bm.Id }, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    throw;
                }
            }
            repaired++;
        }

        if (repaired > 0)
            _logger.LogInformation("Brain cell repaired {Count} missing Elsa.Delay bookmark(s) for instance {InstanceId}", repaired, state.Id);
        return repaired;
    }

    /// <summary>
    /// Startup / periodic repair for this pool: pages suspended runs in batches, filters strictly
    /// to runs carrying an <c>Elsa.Delay</c> time limit, checks their <c>Elsa.Delay</c> rows in
    /// one batched query per page, and restores + schedules missing ones under each instance lock.
    /// </summary>
    public async Task<int> RepairMissingDelayBookmarksAsync(CancellationToken ct)
        => (await RepairMissingDelayBookmarksWithStatusAsync(ct).ConfigureAwait(false)).Repaired;

    internal async Task<(int Repaired, int Failed)> RepairMissingDelayBookmarksWithStatusAsync(CancellationToken ct)
    {
        var filter = new WorkflowInstanceFilter
        {
            WorkflowStatus = WorkflowStatus.Running,
            WorkflowSubStatus = WorkflowSubStatus.Suspended,
        };

        // Snapshot all suspended ids once in sorted order and process by id chunks (keyset-safe:
        // a run finishing between batches never shifts offsets or skips a subsequent run).
        var allIds = (await _instances.FindManyIdsAsync(filter, ct).ConfigureAwait(false))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        var totalRepaired = 0;
        var totalFailed = 0;
        var batchSize = Math.Max(1, DelayRepairBatchSizeForTesting);
        foreach (var chunk in allIds.Chunk(batchSize))
        {
            var batch = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = chunk }, ct)
                .ConfigureAwait(false)).ToList();

            var timed = batch
                .Where(i => i.Status == WorkflowStatus.Running
                            && i.SubStatus == WorkflowSubStatus.Suspended
                            && IsRunOf(i.WorkflowState, _options.Pool)
                            && i.WorkflowState.Bookmarks.Any(b => string.Equals(b.Name, DelayBookmarkName, StringComparison.Ordinal)))
                .ToList();

            if (timed.Count > 0)
            {
                var existingByInstance = (await _bookmarks.FindManyAsync(new BookmarkFilter
                    {
                        Name = DelayBookmarkName,
                        WorkflowInstanceIds = timed.Select(i => i.Id).ToList(),
                    }, ct).ConfigureAwait(false))
                    .GroupBy(b => b.WorkflowInstanceId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(b => b.Id).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

                foreach (var instance in timed)
                {
                    existingByInstance.TryGetValue(instance.Id, out var rowIds);
                    var hasMissing = instance.WorkflowState.Bookmarks
                        .Where(b => string.Equals(b.Name, DelayBookmarkName, StringComparison.Ordinal))
                        .Any(b => rowIds is null || !rowIds.Contains(b.Id));
                    if (!hasMissing) continue;

                    try
                    {
                        totalRepaired += await WithInstanceLockAsync(instance.Id, ct, async () =>
                        {
                            var client = await _runtime.CreateClientAsync(instance.Id, ct).ConfigureAwait(false);
                            var fresh = await client.ExportStateAsync(ct).ConfigureAwait(false);
                            return await EnsureDelayBookmarkAsync(fresh, ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        totalFailed++;
                        _logger.LogWarning("Brain cell delay-bookmark repair skipped instance {InstanceId} ({Error})",
                            instance.Id, ex.GetType().Name);
                    }
                }
            }

            if (AfterDelayRepairBatchForTesting is { } hook)
                await hook().ConfigureAwait(false);
        }

        return (totalRepaired, totalFailed);
    }

    // ── flow versions ───────────────────────────────────────────────────

    /// <summary>A sub-flow version a parent pinned at start.</summary>
    private sealed record PinnedSubflow(
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("definition_version_id")] string DefinitionVersionId,
        [property: JsonPropertyName("requires_engine")] int RequiresEngine,
        [property: JsonPropertyName("sha256")] string? Sha256 = null,
        [property: JsonPropertyName("subflows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, PinnedSubflow>? Subflows = null,
        [property: JsonPropertyName("catalog")] bool Catalog = false,
        // The flow, or one below it, has a for_each stage.
        [property: JsonPropertyName("for_each"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ForEach = false,
        // The same for call, after, fill and questions_from.
        [property: JsonPropertyName("calls_and_fill"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CallsAndFill = false,
        // The same for a review with seats.
        [property: JsonPropertyName("seats"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Seats = false,
        // The same for a stage that runs a flow per target.
        [property: JsonPropertyName("for_each_flows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ForEachFlows = false,
        // Of a flow the parent runs per target: which of index and count its contract declares.
        [property: JsonPropertyName("target_inputs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? TargetInputs = null,
        // The flow, or one below it, can change something outside the run's worktree.
        [property: JsonPropertyName("delivers_changes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeliversChanges = false,
        // The prompts of the flow and the ones below it, each with its hash.
        [property: JsonPropertyName("prompts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Prompts = null,
        // The flow, or one below it, has a call that needs data_calls.
        [property: JsonPropertyName("data_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DataCalls = false,
        // The flow, or one below it, publishes a release.
        [property: JsonPropertyName("release_publish"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReleasePublish = false,
        // The flow, or one below it, has a read_only stage.
        [property: JsonPropertyName("read_only_steps"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReadOnlySteps = false,
        // The flow, or one below it, merges a pull request on the code host or waits for the checks of one.
        [property: JsonPropertyName("pr_delivery"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PrDelivery = false,
        // The flow, or one below it, takes a preview environment down.
        [property: JsonPropertyName("preview_teardown"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreviewTeardown = false,
        // The capabilities of the shared flows of the client, and of the calls with one of their own, that the flow or one below it has.
        [property: JsonPropertyName("local_flows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? CallCapabilities = null,
        // Neither the flow nor one below it changes something each time it runs. Not known for a run started before engine 20.
        [property: JsonPropertyName("repeatable"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Repeatable = false,
        // Only a disputed refusal starts it, so what it needs of the client is not needed to start the run.
        [property: JsonPropertyName("refusal_flow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RefusalFlow = false,
        // Of this flow alone: it has the rules of engine 23 about a missing tool.
        [property: JsonPropertyName("missing_tool_rules"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MissingToolRules = false,
        // The flow, or one below it, is requirements without a limit on question rounds.
        [property: JsonPropertyName("asks_until_answered"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AsksUntilAnswered = false);

    /// <summary>
    /// The versions a run of <paramref name="flow"/> starts its children on, fixed for the whole run: the
    /// exact pins of a caller with <c>sub_flow</c> stages (and of the flows below it), otherwise the newest
    /// in each declared range. The second value is set when one of them cannot run here.
    /// </summary>
    /// <param name="refusalFlowsOnly">Of a coded flow that a coded flow starts: it only starts the flows of its <c>refusalRoutes</c> itself.</param>
    private async Task<(Dictionary<string, PinnedSubflow> Pins, BrainCellResult<InternalCellDirectiveResponse>? Unavailable)> PinSubflowsAsync(
        BrainFlowSet? flows, ResolvedFlow flow, CancellationToken ct, int depth = 1, ILookup<string, WorkflowDefinition>? loaded = null,
        bool refusalFlowsOnly = false, bool settlesRequirements = true)
    {
        var refusalFlows = FactsOf(flow)?.RefusalFlows;
        var spec = FactsOf(flow)?.Spec;
        var pins = new Dictionary<string, PinnedSubflow>(StringComparer.Ordinal);
        foreach (var (subId, declared) in flow.File?.Subflows ?? new Dictionary<string, FlowVersionRange>())
        {
            // Only offered at the end, never started: what it needs is not this run's to have.
            if (flow.File is { } own && BrainFlowSubflows.IsOnlyOffered(own, spec, subId)) continue;
            var ofRefusal = refusalFlows?.Contains(subId) == true;
            // Too deep for another level: the outcome is the person's there.
            if (ofRefusal ? depth >= BrainFlowSubflows.MaxDepth : refusalFlowsOnly) continue;
            var exact = flow.File is { } file ? BrainFlowSubflows.PinOf(file, spec, subId) : null;
            var range = exact is null ? declared : FlowVersionRange.Parse(exact.ToString()!);
            var allowed = exact is null || depth < BrainFlowSubflows.MaxDepth
                && (!BrainCellFlowRegistry.IsCodedRoot(subId) || BrainCellFlowRegistry.CodedRootRunsIn(subId, _options.Pool));
            var sub = allowed ? await ResolveFlowAsync(flows, subId, range, ct, loaded, settlesRequirements).ConfigureAwait(false) : null;
            if (sub is not { Row: { } subRow })
            {
                _logger.LogError("Brain cell cannot start {Flow}: no runnable {Sub} version in {Range}", flow.Row!.DefinitionId, subId, range);
                return (pins, sub is { Row: null }
                    ? BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(sub.RequiresEngine)
                    : BrainCellResult<InternalCellDirectiveResponse>.SubFlowUnavailable(_flowStore.ReasonFor(subId)));
            }
            var (all, unavailable) = await PinSubflowsAsync(flows, sub, ct, depth + 1, loaded, refusalFlowsOnly: exact is null && !ofRefusal, settlesRequirements).ConfigureAwait(false);
            if (unavailable is not null) return (pins, unavailable);
            var below = all.Where(s => !s.Value.RefusalFlow).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
            pins[subId] = new PinnedSubflow(sub.Version, subRow.Id,
                all.Values.Select(s => s.RequiresEngine).Append(sub.RequiresEngine).Max(),
                WorkflowSeeder.ReadCustomString(subRow.CustomProperties, BrainFlowKeys.FileSha256),
                all.Count > 0 ? all : null,
                DeclaresCatalogSpec(subRow),
                RepeatsPerTarget(sub) || below.Values.Any(s => s.ForEach),
                NeedsCallsAndFill(sub) || below.Values.Any(s => s.CallsAndFill),
                HasSeats(sub) || below.Values.Any(s => s.Seats),
                RunsFlowPerTarget(sub) || below.Values.Any(s => s.ForEachFlows),
                RunsFlowPerTarget(flow, subId) ? FactsOf(sub)?.TargetInputs : null,
                Delivers(sub) || all.Values.Any(s => s.DeliversChanges),
                PromptsOf(flows, sub, below.Values),
                NeedsDataCalls(sub) || below.Values.Any(s => s.DataCalls),
                PublishesRelease(sub) || below.Values.Any(s => s.ReleasePublish),
                HasReadOnlySteps(sub) || below.Values.Any(s => s.ReadOnlySteps),
                NeedsPrDelivery(sub) || below.Values.Any(s => s.PrDelivery),
                TearsDownPreview(sub) || below.Values.Any(s => s.PreviewTeardown),
                CallCapabilitiesOf(sub, below.Values),
                FactsOf(sub)?.Spec is { } subSpec && !CatalogFlowPolicy.HasRepeatedChanges(subSpec) && all.Values.All(s => s.Repeatable),
                ofRefusal,
                HasMissingToolRules(sub),
                AsksUntilAnswered(sub) || below.Values.Any(s => s.AsksUntilAnswered));
        }
        return (pins, null);
    }

    /// <summary>By the engine the version itself declares: what a flow below it needs does not change its rules.</summary>
    private bool HasMissingToolRules(ResolvedFlow flow)
        => flow.RequiresEngine >= BrainEngine.CodedRulesIntroduced[BrainEngine.RuleInstallRequested]
           && FactsOf(flow)?.RefusalFlows?.Contains(DesktopRefusals.ToolAvailability) == true;

    private BrainFlowFacts? FactsOf(ResolvedFlow flow) => flow.File is { } file ? _flowStore.FactsOf(file) : null;

    private bool AsksUntilAnswered(ResolvedFlow flow) => FactsOf(flow)?.AsksUntilAnswered == true;

    private static bool SettlesRequirements(IReadOnlyList<string>? capabilities)
        => BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RequirementsSettledBy);

    private bool RepeatsPerTarget(ResolvedFlow flow)
        => FactsOf(flow)?.Spec?.Stages.Any(s => s is { ForEach: not null, SubFlow: null }) == true;

    /// <param name="childId">Only a stage that runs this flow.</param>
    private bool RunsFlowPerTarget(ResolvedFlow flow, string? childId = null)
        => FactsOf(flow)?.Spec?.Stages
            .Any(s => CatalogFlowPolicy.RunsFlowPerTarget(s) && (childId is null || s.SubFlow!.WorkflowId == childId)) == true;

    private bool NeedsCallsAndFill(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.NeedsCallsAndFill(spec);

    private bool NeedsDataCalls(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.NeedsDataCalls(spec);

    private bool PublishesRelease(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.PublishesRelease(spec);

    private bool HasReadOnlySteps(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.NeedsReadOnly(spec);

    private bool NeedsPrDelivery(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.NeedsPrDelivery(spec);

    private bool TearsDownPreview(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.TearsDownPreview(spec);

    private List<string>? CallCapabilitiesOf(ResolvedFlow flow, IEnumerable<PinnedSubflow> below)
    {
        var own = FactsOf(flow)?.Spec is { } spec ? CatalogFlowPolicy.CallCapabilities(spec) : Array.Empty<string>();
        var all = own.Concat(below.SelectMany(s => s.CallCapabilities ?? new())).Distinct(StringComparer.Ordinal).ToList();
        return all.Count > 0 ? all : null;
    }

    private bool HasSeats(ResolvedFlow flow)
        => FactsOf(flow)?.Spec is { } spec && CatalogFlowPolicy.NeedsSeats(spec);

    /// <summary>The set has every prompt its versions name (<see cref="BrainPrompts.ResolveAsync"/>). Null when none is named.</summary>
    private Dictionary<string, string>? PromptsOf(BrainFlowSet? flows, ResolvedFlow flow, IEnumerable<PinnedSubflow> below)
    {
        var prompts = BrainPrompts.NamesIn(FactsOf(flow)?.Spec).ToDictionary(n => n, n => flows!.Prompts[n], StringComparer.Ordinal);
        foreach (var (name, sha256) in below.SelectMany(b => b.Prompts ?? new())) prompts[name] = sha256;
        return prompts.Count > 0 ? prompts : null;
    }

    /// <summary>
    /// Why this cell cannot read what an unfinished run waits for (its directive, its step or its wait), or null when it can.
    /// next-step, respond and orc then answer <see cref="BrainCellResult{T}.RunUnreadable"/> before anything is changed.
    /// </summary>
    private UnreadableReason? UnreadablePending(WorkflowState state, string request)
    {
        if (state.Status == WorkflowStatus.Finished) return null;
        var stored = Prop(state, DesktopStepMailbox.DirectiveProperty);
        // The mailbox reads leniently and answers null for JSON it cannot read.
        if (DesktopStepMailbox.Read(stored) is not { } directive)
            return string.IsNullOrWhiteSpace(DesktopStepMailbox.ExtractString(stored)) ? null : Unreadable(state, request, typeof(JsonException));
        try
        {
            if (directive is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } stepJson }) _ = DecodeStep(state, stepJson);
            else if (directive is { Kind: DesktopDirectiveKinds.AwaitHuman, WaitId: not null }) _ = AwaitHumanOf(state, directive);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unreadable(state, request, ex.GetType());
        }
    }

    /// <summary>Logs a run whose step or wait cannot be read: its ids and the error type only, since a decode error's message can quote what is stored.</summary>
    private UnreadableReason Unreadable(WorkflowState state, string request, Type error)
    {
        _logger.LogWarning(
            "Brain cell cannot read what run {RunId} (instance {InstanceId}) waits for ({Error}) on {Request}",
            PropString(state, PropRunId) ?? state.CorrelationId, state.Id, error.Name, request);
        return typeof(JsonException).IsAssignableFrom(error) ? UnreadableReason.NotDecodable : UnreadableReason.NotReadable;
    }

    /// <summary>For the list of active runs, which would get too large with the texts of every run.</summary>
    private static InternalStep StepWithoutPromptOf(WorkflowState state, string stepJson)
    {
        var step = System.Text.Json.Nodes.JsonNode.Parse(stepJson)!.AsObject();
        step.Remove("prompt");
        if (PropString(state, PropRefusalDispute) != "true") step.Remove("refusal");
        return BrainCellWire.Deserialize<InternalStep>(step.ToJsonString());
    }

    /// <summary>The stored step, read only: the refusal is left out unless the run disputes one. <see cref="WithPromptTextsAsync"/> adds the texts.</summary>
    private static InternalStep DecodeStep(WorkflowState state, string stepJson)
    {
        var step = BrainCellWire.Deserialize<InternalStep>(stepJson);
        if (step.Refusal is not null && PropString(state, PropRefusalDispute) != "true") step.Refusal = null;
        return step;
    }

    /// <summary>The step as the client gets it: the run keeps its prompt by hash, and the texts are added here only.</summary>
    private Task<InternalStep> StepOfAsync(WorkflowState state, string stepJson, CancellationToken ct)
        => WithPromptTextsAsync(state, DecodeStep(state, stepJson), ct);

    private async Task<InternalStep> WithPromptTextsAsync(WorkflowState state, InternalStep step, CancellationToken ct)
    {
        if (step.Prompt is null) return step;
        var pinned = JsonSerializer.Deserialize<Dictionary<string, string>>(PropString(state, PropPrompts)!)!;
        for (var i = 0; i < step.Prompt.Parts.Count; i++)
        {
            var part = step.Prompt.Parts[i];
            step.Prompt.Parts[i] = part with
            {
                Text = part.Source == InternalPromptPart.FromStep ? step.Brief
                    : await _prompts!.TextOfAsync(pinned[$"{part.Role}/{part.Action ?? "_system"}"], ct).ConfigureAwait(false),
            };
        }
        return step;
    }

    private bool Delivers(ResolvedFlow flow) => FactsOf(flow)?.DeliversChanges ?? true;

    private static bool DeclaresCatalogSpec(WorkflowDefinition row)
        => row.CustomProperties.ContainsKey(BrainFlowKeys.CatalogSpec);

    /// <summary>
    /// The definition row a run of <paramref name="definitionId"/> starts on. <c>Row</c> is null
    /// when every version in range needs a newer engine (<c>RequiresEngine</c> names the lowest);
    /// the result is null when the cell has no version in range at all.
    /// </summary>
    private sealed record ResolvedFlow(WorkflowDefinition? Row, string? Version, int RequiresEngine, BrainFlowFile? File = null);

    /// <summary>
    /// The newest version of the verified set in range, on the row seeded from exactly that file.
    /// Rows from anything else (a Studio edit, a newer cell, a version the set no longer lists) never
    /// start a run, and neither does a version for the other pool. Reads memory and the cell's own database only.
    /// </summary>
    /// <param name="loaded">The rows by definition id when the caller has them already.</param>
    /// <param name="settlesRequirements">
    /// False for a client without <see cref="BrainCellCapabilities.RequirementsSettledBy"/>: a version that needs it is passed over
    /// for an older one in range. With no such version it is taken all the same, and the check of what the client lacks refuses it.
    /// No other need passes a version over.
    /// </param>
    private async Task<ResolvedFlow?> ResolveFlowAsync(BrainFlowSet? set, string definitionId, FlowVersionRange? range, CancellationToken ct,
        ILookup<string, WorkflowDefinition>? loaded = null, bool settlesRequirements = true)
    {
        if (set is null) return null;
        bool InRange(FlowSemVer v) => range is not { } want || want.Matches(v);
        var rows = loaded?[definitionId].ToList()
            ?? (await _definitions.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId }, ct).ConfigureAwait(false)).ToList();
        ResolvedFlow? passedOver = null;
        foreach (var file in set.VersionsOf(definitionId).Where(f => InRange(f.Version) && f.RunsIn(_options.Pool)))
            if (WorkflowSeeder.RowSeededFrom(rows, file) is { } row)
            {
                var flow = new ResolvedFlow(row, file.Version.ToString(), file.RequiresEngine, file);
                if (settlesRequirements || !AsksUntilAnswered(flow)) return flow;
                passedOver ??= flow;
            }
        if (passedOver is not null) return passedOver;
        var needNewer = set.NeedNewerEngine.Where(e => e.FlowId == definitionId && InRange(e.Version)).ToList();
        return needNewer.Count == 0 ? null : new ResolvedFlow(null, null, needNewer.Min(e => e.RequiresEngine!.Value));
    }

    /// <summary>The flows a run starts that may run again without harm; null when there are none.</summary>
    internal static List<string>? RepeatableFlowsOf(IDictionary<string, object> properties)
        => PinnedSubflowsIn(properties.TryGetValue(PropSubflows, out var raw) ? DesktopStepMailbox.ExtractString(raw) : null)
            .Where(s => s.Value.Repeatable).Select(s => s.Key).ToList() is { Count: > 0 } repeatable ? repeatable : null;

    private static IReadOnlyDictionary<string, PinnedSubflow> PinnedSubflowsOf(WorkflowState state) => PinnedSubflowsIn(PropString(state, PropSubflows));

    private static IReadOnlyDictionary<string, PinnedSubflow> PinnedSubflowsIn(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, PinnedSubflow>();
        return JsonSerializer.Deserialize<Dictionary<string, PinnedSubflow>>(json, BrainCellWire.Options)
               ?? new Dictionary<string, PinnedSubflow>();
    }

    /// <summary>The engine version a run needs (1 for runs started before flow versions).</summary>
    public static int RequiresEngineOf(WorkflowState state)
        => int.TryParse(PropString(state, PropRequiresEngine), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 1;

    /// <summary>
    /// A run pinned to a flow version that needs a newer cell engine: refuse to touch it (409
    /// <c>needs_newer_cell</c>, with the engine it needs) so it stays suspended for a newer cell.
    /// </summary>
    private static BrainCellResult<InternalCellDirectiveResponse>? NeedsNewerCell(WorkflowState state)
        => RequiresEngineOf(state) is var required && required > BrainEngine.ApiVersion
            ? BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(required)
            : null;

    /// <summary>
    /// The run, when it is there and the caller's. 404 <c>unknown_instance</c> tells the client that the run is gone, so
    /// it is only for that. A run that cannot be loaded right now is a 503, which the gateway passes on as "try again".
    /// </summary>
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
        catch (WorkflowInstanceNotFoundException)
        {
            return (null, null, (404, "unknown_instance"));
        }
        // A database timeout can also show as a cancellation nobody asked for.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Brain cell could not load instance {InstanceId}", instanceId);
            return (null, null, (503, "instance_unavailable"));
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
            EndedByCell = EndedByCell(state) ? true : null,
            AcceptedOpenFindings = HasEnding(state) && PropString(state, BrainRunEndEvent.AcceptedOpenFindingsProperty) is { Length: > 0 } accepted
                ? JsonSerializer.Deserialize<List<string>>(accepted) : null,
            RunContext = RunContextOf(state),
            WorkflowId = PropString(state, PropWorkflowId) is { Length: > 0 } wfId ? wfId : null,
            FlowId = PropString(state, DesktopStepMailbox.FlowIdProperty) is { Length: > 0 } flowId ? flowId : null,
            FlowVersion = PropString(state, DesktopStepMailbox.FlowVersionProperty) is { Length: > 0 } flowVersion ? flowVersion : null,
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
            : VersionText(state.DefinitionId, state.DefinitionVersion);

    private static string VersionText(string definitionId, int version) => $"{definitionId}@{version}";

    private string PackVersionOf(WorkflowState state)
        => PropString(state, PropPackVersion) is { Length: > 0 } pinned ? pinned : _options.PackVersion;

    private static HaltCode ParseHaltCode(string? code) => code switch
    {
        "run_expired" => HaltCode.RunExpired,
        "wait_expired" => HaltCode.WaitExpired,
        "policy_violation" => HaltCode.PolicyViolation,
        "cancelled" => HaltCode.Cancelled,
        // The flow's own rules stopped the run.
        CatalogFlowPolicy.ReasonHalted or CatalogFlowPolicy.ReasonDepthLimit or CatalogFlowPolicy.ReasonFailedAndUndone or CatalogFlowPolicy.ReasonUndoFailed
            => HaltCode.PolicyViolation,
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

    /// <summary>
    /// The protocol version a run is stored with: a v3 request is v3 only when
    /// <paramref name="fullV3Active"/> (gate on and <c>full_v3</c> declared), otherwise v2.
    /// v1 and v2 are kept as they are.
    /// </summary>
    public static string EffectiveProtocolVersion(string requested, bool fullV3Active)
        => requested == BrainCellProtocolVersion.V3 && !fullV3Active ? BrainCellProtocolVersion.V2 : requested;

    /// <summary>The protocol version a start request gets on this cell, and whether full v3 is on for the run.</summary>
    public static (string Version, bool FullV3) ProtocolOf(BrainCellOptions options, string? requestedVersion, IEnumerable<string>? capabilities)
    {
        var requested = BrainCellProtocolVersion.Normalize(requestedVersion);
        var fullV3 = options.EnableFullV3
            && BrainCellProtocolVersion.IsAtLeastV3(requested)
            && BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.FullV3);
        return (EffectiveProtocolVersion(requested, fullV3), fullV3);
    }

    private static (BrainRole, ModelTier, bool) StepRoleTier(string stepJson)
    {
        var step = BrainCellWire.Deserialize<InternalStep>(stepJson);
        return (step.Role, step.RecommendedTier, step.ReviewVote == true);
    }

    /// <summary>The root instance this tenant already started in this pool for <paramref name="runId"/>, if any.</summary>
    /// <summary>
    /// True when the parent run (same tenant) finished complete and its outcome handed out this
    /// follow-up: the same issue number and run id, on its own deferral or a carried child's.
    /// </summary>
    private async Task<bool> IsHandedOutFollowUpAsync(string tenantId, string runId, FollowUpOf of, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(of.RunId) || of.IssueNumber is <= 0 or > int.MaxValue
            || !string.Equals(runId, DesktopFileIssue.FollowUpRunId(of.RunId, of.IssueNumber), StringComparison.Ordinal))
            return false;
        var parent = await FindRunRootAsync(tenantId, of.RunId, ct).ConfigureAwait(false);
        if (parent is null || parent.Status != WorkflowStatus.Finished) return false;
        var directive = DesktopStepMailbox.Read(Prop(parent.WorkflowState, DesktopStepMailbox.DirectiveProperty));
        if (directive is not { Kind: DesktopDirectiveKinds.Complete }) return false;
        try
        {
            return DesktopFileIssue.AllOf(directive)
                .Any(d => d.FollowUp is { } f && f.IssueNumber == of.IssueNumber && string.Equals(f.RunId, runId, StringComparison.Ordinal));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<Elsa.Workflows.Management.Entities.WorkflowInstance?> FindRunRootAsync(
        string tenantId, string runId, CancellationToken ct)
    {
        var candidates = await _instances.FindManyAsync(new WorkflowInstanceFilter { CorrelationId = runId }, ct)
            .ConfigureAwait(false);
        var match = candidates.FirstOrDefault(i =>
            string.IsNullOrEmpty(i.ParentWorkflowInstanceId)
            && string.Equals(PropString(i.WorkflowState, PropTenant), tenantId, StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropPool), _options.Pool.ToWire(), StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropRunId), runId, StringComparison.Ordinal));
        if (match is not null) return match;

        var byId = await _instances.FindAsync(
            new WorkflowInstanceFilter { Id = RootInstanceId(_options.Pool, tenantId, runId) }, ct)
            .ConfigureAwait(false);
        if (byId is not null && string.IsNullOrEmpty(byId.ParentWorkflowInstanceId))
        {
            var t = PropString(byId.WorkflowState, PropTenant);
            var p = PropString(byId.WorkflowState, PropPool);
            var r = PropString(byId.WorkflowState, PropRunId);
            if ((t is null || string.Equals(t, tenantId, StringComparison.Ordinal))
                && (p is null || string.Equals(p, _options.Pool.ToWire(), StringComparison.Ordinal))
                && (r is null || string.Equals(r, runId, StringComparison.Ordinal)))
                return byId;
        }
        return null;
    }

    private static object? Prop(WorkflowState state, string key)
        => state.Properties.TryGetValue(key, out var v) ? v : null;

    internal static string? PropString(WorkflowState state, string key) => Prop(state, key) switch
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
