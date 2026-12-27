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
public sealed record BrainCellResult<T>(T? Value, int StatusCode, string? Error, int? RequiredEngine = null, string? Reason = null)
{
    public bool Ok => Value is not null;
    public static BrainCellResult<T> Success(T value) => new(value, 200, null);
    public static BrainCellResult<T> Fail(int status, string error) => new(default, status, error);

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

/// <summary>The operations a tamma-brain cell serves (<c>/internal/brain/v1/*</c>).</summary>
public interface IBrainCellBridgeService
{
    Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest request, CancellationToken ct);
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

    /// <summary>Set when the client declared <see cref="BrainCellCapabilities.SettleChoices"/>.</summary>
    public const string PropSettleChoices = "Tamma:BrainCell:SettleChoices";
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

    /// <summary>Marks <c>{bookmarkId}|{callIndex1,callIndex2,...}</c> when accepted action receipts are persisted directly during cancel.</summary>
    private const string PropClaimActionRecorded = "Tamma:BrainCell:ClaimActionRecorded";

    /// <summary>Durable mark written ONLY by the person's cancel path on the root of a cancel before any action record, child end, or terminal finish write; removed only in the same save as its terminal record.</summary>
    internal const string PropCancelRequested = "Tamma:BrainCell:CancelRequested";

    /// <summary>Separate marker written immediately before Elsa CancelAsync on non-person endings (time expiry or client_unsupported); never shared with person cancel and never authorizes closing a running instance.</summary>
    internal const string PropEndingReason = "Tamma:BrainCell:EndingReason";

    /// <summary>
    /// Validates that a run's stored state, outer directive JSON, and Execute step JSON (including
    /// malformed JSON before any identifying action name such as <c>"{"</c>) can be read.
    /// </summary>
    internal static (bool Readable, string? FailureKind) CheckDirectiveAndStepReadability(WorkflowState? state)
    {
        if (state is null) return (false, "NullWorkflowState");
        if (state.Properties is null) return (false, "NullWorkflowProperties");
        if (!state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw) || raw is null)
            return (true, null);

        var rawJson = DesktopStepMailbox.ExtractString(raw);
        if (string.IsNullOrWhiteSpace(rawJson))
            return (true, null);

        DesktopStepDirective? directive;
        try
        {
            directive = JsonSerializer.Deserialize<DesktopStepDirective>(rawJson, DesktopStepMailbox.Json);
        }
        catch (JsonException)
        {
            return (false, nameof(JsonException));
        }
        catch (InvalidOperationException)
        {
            return (false, nameof(InvalidOperationException));
        }
        if (directive is null)
            return (false, "CorruptDirectiveJson");

        if (directive is { Kind: DesktopDirectiveKinds.Execute, StepJson: { Length: > 0 } stepJson })
        {
            try
            {
                using var stepDoc = JsonDocument.Parse(stepJson);
                _ = ChecksWaitOf(directive);
            }
            catch (JsonException)
            {
                return (false, nameof(JsonException));
            }
            catch (InvalidOperationException)
            {
                return (false, nameof(InvalidOperationException));
            }
        }
        return (true, null);
    }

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
    private readonly IWorkflowStateSerializer? _stateSerializer;
    private readonly Elsa.Common.ICompressionCodecResolver? _compressionResolver;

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
        IWorkflowStateSerializer? stateSerializer = null,
        Elsa.Common.ICompressionCodecResolver? compressionResolver = null)
    {
        _events = events;
        _prompts = prompts;
        _capabilities = capabilities;
        _runClaimFence = runClaimFence;
        _workflowScheduler = workflowScheduler;
        _stateSerializer = stateSerializer;
        _compressionResolver = compressionResolver;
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

    private Task<T> WithInstanceLockAsync<T>(string instanceId, CancellationToken ct, Func<Task<T>> action)
        => WithLockAsync(WorkflowInstanceLock.KeyForInstance(instanceId), ct, action);

    private Task WithInstanceLockAsync(string instanceId, CancellationToken ct, Func<Task> action)
        => WorkflowInstanceLock.RunAsync(_distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId), _lockTimeout, ct, action, _runClaimFence);

    private sealed class CancelSubtreeFailedException(BrainCellResult<InternalCellDirectiveResponse> result)
        : Exception($"Child cancel failed ({result.StatusCode} {result.Error}).")
    {
        public BrainCellResult<InternalCellDirectiveResponse> Result { get; } = result;
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> WithInstanceLockAndCancelEscalationAsync(
        string instanceId, bool answerAsFinishedConflict, CancellationToken ct,
        Func<CancellationToken, Task<BrainCellResult<InternalCellDirectiveResponse>>> action)
    {
        try
        {
            return await WithInstanceLockResultAsync(instanceId, ct, action).ConfigureAwait(false);
        }
        catch (StoredClaimBlockedByCancelException ex)
        {
            if (ex.HighestMarkedId is null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
            var (finished, _) = await FinishCancelFromAncestorWithStatusAsync(ex.HighestMarkedId, ct).ConfigureAwait(false);
            if (!finished.Ok)
                return MapCancelError(finished);
            return await WithInstanceLockResultAsync(instanceId, ct, async lockCt =>
            {
                var client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
                var fresh = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
                if (IsCancelledRun(fresh))
                {
                    await ResendEndEventsAsync(fresh, lockCt).ConfigureAwait(false);
                    return answerAsFinishedConflict
                        ? BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished")
                        : CancelledEnvelope(fresh);
                }
                if (fresh.Status == WorkflowStatus.Finished)
                {
                    await ResendEndEventsAsync(fresh, lockCt).ConfigureAwait(false);
                    return answerAsFinishedConflict
                        ? BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished")
                        : await RespondAsync(client, fresh, lockCt).ConfigureAwait(false);
                }
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
            }).ConfigureAwait(false);
        }
        catch (CancelSubtreeFailedException ex)
        {
            return ex.Result;
        }
    }

    private sealed class MissingParentCancelProbeException(string missingParentId)
        : Exception("Parent missing during cancel; retrying under parent lock first.")
    {
        public string MissingParentId { get; } = missingParentId;
    }

    private async Task<(BrainCellResult<WorkflowState> Result, bool Closed)> FinishCancelFromAncestorWithStatusAsync(
        string targetId, CancellationToken ct)
    {
        var currentId = targetId;
        for (var hop = 0; hop < BrainFlowSubflows.MaxDepth + 4; hop++)
        {
            try
            {
                var closed = false;
                var result = await WithInstanceLockResultAsync(currentId, ct, async lockCt =>
                {
                    var inst = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = currentId }, lockCt).ConfigureAwait(false)).FirstOrDefault();
                    if (inst?.WorkflowState is null || !IsRunOf(inst.WorkflowState, _options.Pool))
                        return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                    if (NeedsNewerCell(inst.WorkflowState) is { } tooOld)
                        return BrainCellResult<WorkflowState>.NeedsNewerCell(tooOld.RequiredEngine!.Value);

                    var client = await _runtime.CreateClientAsync(currentId, lockCt).ConfigureAwait(false);
                    var state = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
                    if (IsCancelledRun(state) || IsParkedExpiredRun(state))
                        return BrainCellResult<WorkflowState>.Success(state);

                    var ancestry = await InspectAncestryAsync(_instances, state, lockCt).ConfigureAwait(false);
                    if (ancestry.Outcome == AncestryOutcome.Unresolved)
                    {
                        _logger.LogWarning("Brain cell could not verify ancestry during cancel recovery ({ErrorType})", ancestry.ErrorType ?? "unresolved");
                        return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                    }
                    if (ancestry.Outcome == AncestryOutcome.MissingParent)
                    {
                        if (ancestry.HighestMarkedId is not null
                            && !string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
                            throw new StoredClaimBlockedByCancelException(ancestry.HighestMarkedId);
                        if (ancestry.MissingParentId is { } missingParentId && IsDirectPersonCancelMark(state))
                            throw new MissingParentCancelProbeException(missingParentId);
                        return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                    }
                    if (ancestry.Outcome is AncestryOutcome.CancelRequested or AncestryOutcome.AncestorEnded
                        && ancestry.HighestMarkedId is not null
                        && !string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
                        throw new StoredClaimBlockedByCancelException(ancestry.HighestMarkedId);

                    if (ancestry.Outcome is not (AncestryOutcome.CancelRequested or AncestryOutcome.AncestorEnded)
                        || !string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
                        return state.Status == WorkflowStatus.Finished
                            ? BrainCellResult<WorkflowState>.Success(state)
                            : BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");

                    var cancelled = await CancelPersonTreeAsync(
                        client, state, PersonCancelEndingFor(state, ancestry),
                        new HashSet<string>(StringComparer.Ordinal) { state.Id },
                        forceCancelOnSubtaskClaimFailure: false, lockCt).ConfigureAwait(false);
                    if (cancelled.Ok) closed = true;
                    return cancelled;
                }).ConfigureAwait(false);
                return (result, closed);
            }
            catch (MissingParentCancelProbeException ex)
            {
                return await FinishCancelWithMissingParentAsync(ex.MissingParentId, currentId, ct).ConfigureAwait(false);
            }
            catch (StoredClaimBlockedByCancelException ex) when (ex.HighestMarkedId is not null && !string.Equals(ex.HighestMarkedId, currentId, StringComparison.Ordinal))
            {
                currentId = ex.HighestMarkedId;
            }
            catch (StoredClaimBlockedByCancelException)
            {
                return (BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable"), false);
            }
        }
        return (BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable"), false);
    }

    /// <summary>
    /// Proves <paramref name="missingParentId"/> absent under the parent's own lock FIRST (0 rows,
    /// not an error), then locks <paramref name="targetId"/> while still holding the parent's lock
    /// and finishes the pending cancellation.
    /// </summary>
    private async Task<(BrainCellResult<WorkflowState> Result, bool Closed)> FinishCancelWithMissingParentAsync(
        string missingParentId, string targetId, CancellationToken ct)
    {
        var closed = false;
        var result = await WithInstanceLockResultAsync(missingParentId, ct, async parentLockCt =>
        {
            WorkflowInstance? parentRow;
            try
            {
                // Tamma.ElsaServer does not enable Elsa multi-tenancy (UseTenants is never called and
                // DefaultTenantAccessor.Tenant is always null; Tamma stores its tenant in WorkflowState.Properties),
                // so Elsa's store query filter cannot hide an existing Brain parent row.
                parentRow = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = missingParentId }, parentLockCt).ConfigureAwait(false))
                    .FirstOrDefault();
            }
            catch (Exception ex) when (!parentLockCt.IsCancellationRequested && ex is not RunClaimLostException)
            {
                _logger.LogWarning("Brain cell could not verify missing parent for cancel recovery ({ErrorType})", ex.GetType().Name);
                return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
            }
            if (parentRow is not null)
                return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");

            return await WithInstanceLockResultAsync(targetId, parentLockCt, async childLockCt =>
            {
                var inst = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = targetId }, childLockCt).ConfigureAwait(false)).FirstOrDefault();
                if (inst?.WorkflowState is null || !IsRunOf(inst.WorkflowState, _options.Pool))
                    return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                if (NeedsNewerCell(inst.WorkflowState) is { } tooOld)
                    return BrainCellResult<WorkflowState>.NeedsNewerCell(tooOld.RequiredEngine!.Value);

                var client = await _runtime.CreateClientAsync(targetId, childLockCt).ConfigureAwait(false);
                var state = await client.ExportStateAsync(childLockCt).ConfigureAwait(false);
                if (IsCancelledRun(state))
                    return BrainCellResult<WorkflowState>.Success(state);

                var ancestry = await InspectAncestryAsync(_instances, state, childLockCt).ConfigureAwait(false);
                if (ancestry.Outcome != AncestryOutcome.MissingParent
                    || !string.Equals(ancestry.MissingParentId, missingParentId, StringComparison.Ordinal)
                    || !IsDirectPersonCancelMark(state))
                {
                    if (ancestry.Outcome == AncestryOutcome.Unresolved)
                        _logger.LogWarning("Brain cell could not verify ancestry during orphan cancel recovery ({ErrorType})", ancestry.ErrorType ?? "unresolved");
                    return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                }

                var cancelled = await CancelPersonTreeAsync(
                    client, state, Ending.Cancelled,
                    new HashSet<string>(StringComparer.Ordinal) { missingParentId, state.Id },
                    forceCancelOnSubtaskClaimFailure: false, childLockCt).ConfigureAwait(false);
                if (cancelled.Ok) closed = true;
                return cancelled;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return (result, closed);
    }

    /// <summary>
    /// Runs an endpoint action under <c>workflow-instance:{id}</c> with durable claim fencing and
    /// lock-loss cancellation. A lost lock, fenced-out write, or lock-wait timeout answers with the
    /// existing retryable <c>503 instance_unavailable</c>.
    /// </summary>
    private async Task<BrainCellResult<T>> WithInstanceLockResultAsync<T>(
        string instanceId, CancellationToken ct, Func<CancellationToken, Task<BrainCellResult<T>>> action)
    {
        try
        {
            return await WorkflowInstanceLock.RunAsync(
                _distributedLocks, _locks, WorkflowInstanceLock.KeyForInstance(instanceId),
                _lockTimeout, ct, action, _runClaimFence).ConfigureAwait(false);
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
        catch (ListSnapshotUnavailableException ex)
        {
            _logger.LogWarning("Brain cell snapshot unavailable for instance {InstanceId} ({Reason}); returning 503", instanceId, ex.Reason);
            return BrainCellResult<T>.Fail(503, "instance_unavailable");
        }
    }

    // ── start ───────────────────────────────────────────────────────────

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(
        InternalCellStartRequest request, CancellationToken ct)
    {
        var definitionId = RootWorkflows.GetValueOrDefault(request.WorkflowId, request.WorkflowId);
        // The pools of a catalog flow are in its file, so they are checked below: a start sent again must still
        // find its run after a newer version left this pool.
        if (!BrainCellFlowRegistry.IsCatalogFlow(request.WorkflowId) && !BrainCellFlowRegistry.CodedRootRunsIn(request.WorkflowId, _options.Pool))
            return NotStartableHere();
        if (!IsValidIssue(request.Issue))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_issue");
        if (!BrainCellValidation.IsValidAutonomyDial(request.ClientFacts?.AutonomyDial))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_autonomy_dial");
        if (request.RunContext is not null && !RunContextRules.IsValid(request.RunContext))
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, RunContextRules.InvalidCode);
        // A follow-up run starts with the run id its parent handed out, so starting it twice replays it.
        if (request.FollowUpOf is { } followUpOf
            && !await IsHandedOutFollowUpAsync(request.Caller.TenantId, request.RunId, followUpOf, ct).ConfigureAwait(false))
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

        // Start is idempotent per (pool, tenant, run_id): a replayed or retried start answers
        // the run's current step instead of creating a second instance.
        return await WithLockAsync($"tamma:brain-cell:start:{request.Caller.TenantId}:{request.RunId}", ct, async () =>
        {
            var existing = await FindRunRootAsync(request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                // Another seat's run id is a conflict, never a replay: replay would hand over its step.
                if (!string.Equals(existing.DefinitionId, definitionId, StringComparison.Ordinal)
                    || !string.Equals(PropString(existing.WorkflowState, PropSeat), request.Caller.SeatId, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "run_id_conflict");
                var existingClient = await _runtime.CreateClientAsync(existing.Id, ct).ConfigureAwait(false);
                var existingState = await existingClient.ExportStateAsync(ct).ConfigureAwait(false);
                if (NeedsNewerCell(existingState) is { } tooOld) return tooOld;
                if (IsCancelRequested(existingState) || IsPendingHalfEndedRecord(existingState))
                    return await RespondToStartAsync(existingClient, existingState, ct, isReplay: true, tempRetryOn: IsTempRetryEnabled(existingState, request.Capabilities)).ConfigureAwait(false);
                if (PropString(existingState, PropForEach) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ForEach))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropCallsAndFill) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.CallsAndFill))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropSeats) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.Seats))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropForEachFlows) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ForEachFlows))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropPrompts) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.StagePrompts))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropDataCalls) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.DataCalls))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropReleasePublish) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ReleasePublish))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropReadOnlySteps) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ReadOnlySteps))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropPrDelivery) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.PrDelivery))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropPreviewTeardown) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.PreviewTeardown))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropRequirementsSettledBy) is not null && !BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RequirementsSettledBy))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (PropString(existingState, PropCallCapabilities)?.Split(' ').Any(c => !BrainCellCapabilities.Has(request.Capabilities, c)) == true)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (LostTempRetryCapability(existingState, request.Capabilities))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                await ResendEndEventsAsync(existingState, ct).ConfigureAwait(false);
                if (LacksApprovalChanges(existingState, BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.ApprovalChanges)))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                if (LostBy(existingState, request.Capabilities ?? new()) is var lost and not LostSupport.Nothing)
                    existingState = await WithInstanceLockAsync(existingState.Id, ct, async () => (await EndDisputesAsync(existingState.Id, lost, ct).ConfigureAwait(false)).State).ConfigureAwait(false);
                _logger.LogDebug("Brain cell start replay for run {RunId} -> instance {InstanceId}",
                    request.RunId, existingState.Id);
                return await RespondToStartAsync(existingClient, existingState, ct, isReplay: true, tempRetryOn: IsTempRetryEnabled(existingState, request.Capabilities)).ConfigureAwait(false);
            }

            // The version this run keeps (D14-1 AC5): v3 only when the cell's EnableFullV3 gate is
            // on and the client declared full_v3; otherwise a v3 request runs exactly as v2, so the
            // gate off means no v3 behaviour anywhere (roles, review votes, split panel, waits).
            var (protocolVersion, fullV3Active) = ProtocolOf(_options, request.ProtocolVersion, request.Capabilities);
            // The flow version this run keeps: the newest this cell's engine can run (see ResolveFlowAsync for the one it passes over). Its sub-flows
            // are pinned now, to the newest version in each declared range.
            // One set for the whole start: a refresh meanwhile must not mix two indexes.
            var flows = _flowStore.Active;
            if (!BrainCellFlowRegistry.MayStart(flows, request.WorkflowId, _options.Pool)) return NotStartableHere();
            if (IsSwitchedOff(flows, definitionId))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "WORKFLOW.NOT_AVAILABLE");
            var flow = await ResolveFlowAsync(flows, definitionId, range: null, ct, settlesRequirements: SettlesRequirements(request.Capabilities)).ConfigureAwait(false);
            if (flow is { Row: null })
                return BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(flow.RequiresEngine);
            if (flow is not { Row: { } flowRow })
            {
                var reason = _flowStore.ReasonFor(definitionId);
                _logger.LogWarning("Brain cell cannot start {Flow}: {Reason}", definitionId, reason);
                return BrainCellResult<InternalCellDirectiveResponse>.FlowUnavailable(reason);
            }
            if (await SwitchedOffBelowAsync(flows, flow, ct, settlesRequirements: SettlesRequirements(request.Capabilities)).ConfigureAwait(false) is { } off)
            {
                _logger.LogWarning("Brain cell cannot start {Flow}: {Sub}, which it runs, is switched off", definitionId, off);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "WORKFLOW.NOT_AVAILABLE");
            }
            if (DesktopThreadProblem(request, flow.File) is { } problem) return problem;
            var isCatalog = BrainCellFlowRegistry.IsCatalogFlow(request.WorkflowId) || DeclaresCatalogSpec(flowRow);
            var inputsError = CatalogFlowPolicy.InputsProblem(isCatalog && flow.File is { } flowFile ? CatalogFlowPolicy.EffectiveSpecOf(flowFile) : null, request.Inputs);
            if (inputsError is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, inputsError);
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
            if (CatalogFlowPolicy.ClosedInputsJson(request.Inputs) is { } flowInputs)
                input[CatalogFlowPolicy.FlowInputs] = flowInputs;
            if (request.RunContext is { } runContext)
            {
                var contextJson = RunContextRules.Serialize(runContext);
                input[DesktopStepMailbox.InputRunContext] = contextJson;
                properties[PropRunContext] = contextJson;
            }
            if (fullV3Active)
                properties[PropFullV3] = "true";
            if (isCatalog)
                properties[PropCatalogFlow] = "true";
            if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.Acceptance))
                input[DesktopStepMailbox.InputAcceptanceSupported] = true;
            if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RedTestsEdited))
                input[DesktopStepMailbox.InputRedTestsEditedSupported] = true;
            if (BrainCellProtocolVersion.IsAtLeastV2(protocolVersion) && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.RefusalDispute))
            {
                input[DesktopStepMailbox.InputRefusalDisputeSupported] = true;
                properties[PropRefusalDispute] = "true";
            }
            if (request.MeasuredFailure is not null)
                input[DesktopStepMailbox.InputMeasuredFailure] = BrainCellWire.Serialize(request.MeasuredFailure);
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
            if (BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.SettleChoices))
                properties[PropSettleChoices] = "true";
            var tempRetryEligible = BrainCellProtocolVersion.IsAtLeastV2(protocolVersion)
                && BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
            if (tempRetryEligible)
                properties[PropTemporaryErrorRetryEligible] = "true";
            properties[PropKeepCountsOnAutoRetry] = "true";
            if (request.FollowUpOf is { } of)
                input[DesktopFileIssue.InputFollowUpOf] = BrainCellWire.Serialize(of);
            if (request.WorkflowId == RepoGitPolicy.GitCommitPushId)
                input[RepoGitPolicy.TriggerInput] = request.Trigger ?? RepoGitPolicy.AgentCommitTrigger;
            properties[DesktopStepMailbox.FlowIdProperty] = definitionId;
            var handle = WorkflowDefinitionHandle.ByDefinitionVersionId(flowRow.Id);
            if (flow.Version is { } flowVersion) properties[DesktopStepMailbox.FlowVersionProperty] = flowVersion;
            properties[PropRequiresEngine] = flow.RequiresEngine.ToString(CultureInfo.InvariantCulture);
            if (WorkflowSeeder.ReadCustomString(flowRow.CustomProperties, BrainFlowKeys.FileSha256) is { } flowSha256)
                properties[PropFlowSha256] = flowSha256;
            var (needs, refused) = await CheckNeedsAsync(flows, flow, request.Capabilities, ct).ConfigureAwait(false);
            if (needs is null) return refused!;
            if (needs.Subflows.Count > 0)
            {
                properties[PropSubflows] = JsonSerializer.Serialize(needs.Subflows, BrainCellWire.Options);
                // The run needs every engine its pinned sub-flows need: an older cell must not
                // drive the parent into spawning a child it cannot run.
                properties[PropRequiresEngine] = Math.Max(flow.RequiresEngine, needs.Subflows.Values.Max(s => s.RequiresEngine))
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
                // An older cell would take "change something first" for a "no", so after a rollback it leaves the run alone.
                properties[PropRequiresEngine] = Math.Max(ApprovalChanges.SinceEngine, int.Parse((string)properties[PropRequiresEngine], CultureInfo.InvariantCulture))
                    .ToString(CultureInfo.InvariantCulture);
            }
            if (needs.RefusalFlows && properties.ContainsKey(PropRefusalDispute))
            {
                input[DesktopStepMailbox.InputRefusalFlowsSupported] = true;
                if (HasMissingToolRules(flow)) input[DesktopStepMailbox.InputMissingToolRulesSupported] = true;
                properties[PropRefusalFlows] = "true";
            }
            if (needs.CallCapabilities is { } callCapabilities) properties[PropCallCapabilities] = string.Join(' ', callCapabilities);
            if (needs.Prompts is { } prompts) properties[PropPrompts] = JsonSerializer.Serialize(prompts);
            properties[PropDeliversChanges] = needs.DeliversChanges ? "true" : "false";
            // Only here: a child's offer is not for the client.
            if (flow.File is { } offering && BrainFlowSubflows.NextFlowsOf(offering) is { Count: > 0 } next)
                properties[PropNextFlows] = JsonSerializer.Serialize(next.ToDictionary(n => n.Key, n => n.Value.ToString()));
            var client = await _runtime.CreateClientAsync(ct).ConfigureAwait(false);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = handle,
                CorrelationId = request.RunId,
                Input = input,
                Properties = properties,
            }, ct).ConfigureAwait(false);

            var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
            _logger.LogDebug(
                "Brain cell started {WorkflowId} instance {InstanceId} for run {RunId}",
                request.WorkflowId, state.Id, request.RunId);

            var response = await RespondToStartAsync(client, state, ct, isReplay: false, tempRetryOn: IsTempRetryEnabled(state, request.Capabilities)).ConfigureAwait(false);
            var startDecisionAllowed = !response.Ok
                || response.Value!.Decision is InternalCellDecision.Execute
                || (request.WorkflowId == DesktopTriagePolicy.WorkflowId
                    && response.Value.Decision is InternalCellDecision.Complete)
                || (isCatalog
                    && response.Value.Decision is InternalCellDecision.AwaitHuman or InternalCellDecision.Complete
                        or InternalCellDecision.SpawnSubWorkflows)
                || (fullV3Active && response.Value.Decision is InternalCellDecision.AwaitHuman
                    or InternalCellDecision.Halt or InternalCellDecision.Complete);
            if (!startDecisionAllowed)
            {
                // The contract: a v1/v2 start answers with the first step.
                _logger.LogError("Brain cell start of {WorkflowId} did not suspend on a first step", request.WorkflowId);
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(500, "start_without_step");
            }
            return response;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A start holds the run's start lock only. On a start replay (or when starting children), taking
    /// the instance lock finishes any accepted stored claim and serializes child spawning.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> RespondToStartAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct, bool isReplay = false, bool tempRetryOn = false)
    {
        var needsLock = isReplay
            || IsCancelRequested(state)
            || IsPendingHalfEndedRecord(state)
            || DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty)) is { SubFlow: true } or { Kind: DesktopDirectiveKinds.SpawnRequest };
        var response = needsLock
            ? await WithInstanceLockAndCancelEscalationAsync(state.Id, answerAsFinishedConflict: false, ct, async lockCt =>
            {
                var fresh = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
                if (await HandleCancelRequestedLockedAsync(client, fresh, answerAsFinishedConflict: false, lockCt).ConfigureAwait(false) is { } cancelResult)
                    return cancelResult;
                (fresh, _) = await FinishStoredClaimAsync(client, fresh, lockCt).ConfigureAwait(false);
                return await RespondAsync(client, fresh, lockCt, tempRetryOn).ConfigureAwait(false);
            }).ConfigureAwait(false)
            : await RespondAsync(client, state, ct, tempRetryOn).ConfigureAwait(false);
        // Left out for a run from before the cell kept it.
        if (response.Value is { } answer)
        {
            if (PropString(state, PropDeliversChanges) is { } delivers) answer.DeliversChanges = delivers == "true";
            if (PropString(state, PropApprovalChanges) == "true") answer.ApprovalChanges = true;
        }
        return response;
    }

    // ── what a client may start: shared by a start and the catalog ──────

    private BrainCellResult<InternalCellDirectiveResponse> NotStartableHere()
        => _options.Pool == CellPool.Desktop
            ? BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "CELL.UNSUPPORTED_IN_POOL")
            : BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_workflow");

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
        if (error is null && below!.Status == WorkflowStatus.Finished)
            return null;
        if (error is null && LostTempRetryCapability(below!, capabilities))
            return (422, "client_update_required");
        while (error is null && PropString(below!, PropParentInstance) is { Length: > 0 } parentId)
        {
            var childId = below!.Id;
            (_, below, error) = await LoadOwnedAsync(parentId, caller.TenantId, caller.SeatId, ct).ConfigureAwait(false);
            if (error is null && LostTempRetryCapability(below!, capabilities))
                return (422, "client_update_required");
            if (error is not null || !IsAtFlow(below!, childId)) continue;
            try
            {
                return await WithInstanceLockAsync(parentId, ct, async () =>
                {
                    var (parentClient, parent, gone) = await LoadOwnedAsync(parentId, caller.TenantId, caller.SeatId, ct).ConfigureAwait(false);
                    if (gone is null && LostTempRetryCapability(parent!, capabilities))
                        return (422, "client_update_required");
                    // It may have moved on before the lock. A run for a newer cell stays as it is.
                    if (gone is null && NeedsNewerCell(parent!) is null)
                    {
                        var ancestry = await InspectAncestryAsync(_instances, parent!, ct).ConfigureAwait(false);
                        if (ancestry.Outcome != AncestryOutcome.Clear)
                            throw new StoredClaimBlockedByCancelException(
                                ancestry.Outcome == AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);
                        (parent, _) = await FinishStoredClaimAsync(parentClient!, parent!, ct).ConfigureAwait(false);
                        if (IsAtFlow(parent, childId) && LostBy(parent, capabilities) is var lost and not LostSupport.Nothing)
                            await EndDisputesAsync(parentId, lost, ct).ConfigureAwait(false);
                    }
                    return Unavailable(gone);
                }).ConfigureAwait(false);
            }
            catch (StoredClaimBlockedByCancelException ex)
            {
                if (ex.HighestMarkedId is null)
                    return (503, "instance_unavailable");
                var (finished, _) = await FinishCancelFromAncestorWithStatusAsync(ex.HighestMarkedId, ct).ConfigureAwait(false);
                if (!finished.Ok)
                    return finished.RequiredEngine is not null
                        ? (409, "needs_newer_cell")
                        : (finished.StatusCode, finished.Error!);
                return null;
            }
            catch (CancelSubtreeFailedException ex)
            {
                return (ex.Result.StatusCode, ex.Result.Error!);
            }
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
        if (state.Status == WorkflowStatus.Finished)
            return (state, false);
        var ancestry = await InspectAncestryAsync(_instances, state, ct).ConfigureAwait(false);
        if (ancestry.Outcome != AncestryOutcome.Clear)
            throw new StoredClaimBlockedByCancelException(
                ancestry.Outcome == AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);
        // Finish any already-accepted stored input BEFORE turning dispute support off or recursing
        // into children, so an accepted choice (e.g. abort) executes under the capabilities it was accepted with.
        var (afterStored, finishedStored) = await FinishStoredClaimAsync(client, state, ct).ConfigureAwait(false);
        state = afterStored;
        if (state.Status == WorkflowStatus.Finished) return (state, finishedStored is not null);
        // The ones below first, so a request that is cut off here comes back for them.
        foreach (var child in await ChildrenOfAsync(new[] { instanceId }, ct).ConfigureAwait(false))
        {
            if (!IsOwnedChildOf(child, state)) continue;
            await WithInstanceLockAsync(child.Id, ct, () => EndDisputesAsync(child.Id, lost, ct)).ConfigureAwait(false);
        }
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
                await EndClientUnsupportedChildByIdAsync(state, childId, ct).ConfigureAwait(false);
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

    public async Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(
        InternalCellNextStepRequest request, CancellationToken ct)
    {
        if (request.Receipt is { } receipt)
        {
            if (receipt.ChildSummaries is { Count: > 0 })
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "raw_child_summaries_forwarded");
            if (!BrainCellValidation.IsValidAutonomyDial(receipt.AutonomyDial))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_autonomy_dial");
            if (!DesktopChecksAbsent.IsValid(receipt.ChecksAbsent))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, DesktopChecksAbsent.InvalidErrorCode);
            if (BrainCellValidation.ValidateHygieneCounts(receipt.Hygiene) is { } hygieneErr)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, hygieneErr);
            if (receipt.Result is { } result && !CatalogIds.IsValid(result))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_result");
            if (receipt.Report is { } report && !CatalogReport.IsWellFormed(report))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_report");
            if (receipt.Hashes is { } hashes && !CatalogFlowPolicy.AreWellFormedHashes(hashes))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(400, "invalid_hashes");
        }

        if (await EndRefusalFlowAboveAsync(request.ElsaInstanceId, request.Caller, request.Capabilities, ct).ConfigureAwait(false) is { } unavailable)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(unavailable.Status, unavailable.Code);
        return await WithInstanceLockAndCancelEscalationAsync(request.ElsaInstanceId, answerAsFinishedConflict: true, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (await HandleCancelRequestedLockedAsync(client!, state!, answerAsFinishedConflict: true, lockCt).ConfigureAwait(false) is { } cancelResult)
                return cancelResult;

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

            // A call without temporary_error_retry on an eligible run answers 422 client_update_required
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
                if ((await InspectAncestryAsync(_instances, preState!, ct).ConfigureAwait(false)).Outcome != AncestryOutcome.Clear)
                    return null;
                if (UnreadablePending(preState!, "respond") is { } preUnreadable)
                    return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(preUnreadable);
                if (LostTempRetryCapability(preState!, request.Capabilities))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
                var preDirective = DesktopStepMailbox.Read(Prop(preState!, DesktopStepMailbox.DirectiveProperty));
                return ValidateAutomaticDirectionAnswer(preState!, preDirective, request);
            }).ConfigureAwait(false);
            if (preCheck is not null) return preCheck;
        }

        if (await EndRefusalFlowAboveAsync(request.ElsaInstanceId, request.Caller, request.Capabilities, ct).ConfigureAwait(false) is { } unavailable)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(unavailable.Status, unavailable.Code);
        return await WithInstanceLockAndCancelEscalationAsync(request.ElsaInstanceId, answerAsFinishedConflict: false, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (await HandleCancelRequestedLockedAsync(client!, state!, answerAsFinishedConflict: false, lockCt).ConfigureAwait(false) is { } cancelResult)
                return cancelResult;

            if (LacksApprovalChanges(state!, request.ApprovalChanges))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
            // Before anything changes, an expiry too: the run stays as it is for a cell that can read it.
            if (UnreadablePending(state!, "respond") is { } unreadable)
                return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(unreadable);

            // A call without temporary_error_retry on an eligible run answers 422 client_update_required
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
                if (request.Expired)
                {
                    // Guard 2 (read-only): unreadable directive/step JSON or unknown marker on root refuses expiry.
                    var (rootReadable, rootFailureKind) = CheckDirectiveAndStepReadability(state);
                    if (!rootReadable)
                    {
                        _logger.LogWarning("Brain cell refused client expiry for unreadable instance {InstanceId} ({ErrorType}).",
                            state.Id, rootFailureKind ?? "UnreadableDirective");
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "run_unreadable");
                    }
                    if (HasUnknownMarker(state, out var rootUnknownKind))
                    {
                        _logger.LogWarning("Brain cell refused client expiry for instance {InstanceId} with unknown marker ({ErrorType}).",
                            state.Id, rootUnknownKind);
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
                    }
                }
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
                    var refused = await WithTreeLockedAsync<(int Status, string Code)?>(
                        new[] { state }, new HashSet<string>(StringComparer.Ordinal) { state.Id },
                        includeHalfCancelled: true, lockCt, async held =>
                    {
                        // Guard 2 (read-only): check full linked tree before finishing claims or closing any child.
                        if (await CanProceedWithClientExpiryAsync(state, held, checkOpenWaits: false, lockCt).ConfigureAwait(false) is { } linkedRefused)
                            return linkedRefused;

                        if (await FinishStoredClaimsBelowAsync(state, held, lockCt).ConfigureAwait(false) is { } childClaimRefused)
                            return childClaimRefused;

                        // Guard 2 (read-only): re-check full linked tree including open waits after stored claims ran.
                        if (await CanProceedWithClientExpiryAsync(state, held, checkOpenWaits: true, lockCt).ConfigureAwait(false) is { } afterClaimRefused)
                            return afterClaimRefused;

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
        if (!DesktopChecksAbsent.IsValid(request.Receipt?.ChecksAbsent))
            return BrainCellResult<EvaluateResponse>.Fail(400, DesktopChecksAbsent.InvalidErrorCode);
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
    /// thread and project filters narrow the list; they never widen it. Strictly read-only:
    /// acquires no instance locks and runs nothing.
    /// </summary>
    public async Task<BrainCellResult<ActiveRunsResponse>> ActiveAsync(
        InternalCellActiveRequest request, CancellationToken ct)
    {
        if ((request.DeviceId is not null && !RunContextRules.IsValidId(request.DeviceId))
            || (request.ThreadId is not null && !RunContextRules.IsValidId(request.ThreadId))
            || (request.ProjectId is not null && !RunContextRules.IsValidProjectId(request.ProjectId)))
            return BrainCellResult<ActiveRunsResponse>.Fail(400, RunContextRules.InvalidCode);

        // Read running (and half-cancelled) instances plus referenced children and their pending
        // claims in ONE consistent lock-free snapshot without schema work.
        RunningInstanceSnapshot snapshot;
        try
        {
            snapshot = await ReadRunningSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (ListSnapshotUnavailableException ex)
        {
            _logger.LogWarning("Brain cell list active snapshot unavailable ({Reason}); returning 503", ex.Reason);
            return BrainCellResult<ActiveRunsResponse>.Fail(503, "instance_unavailable");
        }

        var instances = snapshot.InstancesById.Values
            .Where(i => i.Status == WorkflowStatus.Running || IsHalfCancelled(i.WorkflowState));

        var tempRetryOn = BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
        var runs = new List<ActiveRunDto>();
        var more = ReportUnreadableRows(snapshot.UnreadableRows, request.Caller.TenantId, "active");
        if (await DetectMissingOwnerBrainRootsAsync(instances, _options.Pool, "active", ct).ConfigureAwait(false))
            more = true;
        foreach (var instance in instances.OrderByDescending(i => i.UpdatedAt))
        {
            var state = instance.WorkflowState;
            if (!string.IsNullOrEmpty(instance.ParentWorkflowInstanceId)
                || !string.Equals(PropString(state, PropTenant), request.Caller.TenantId, StringComparison.Ordinal)
                || !string.Equals(PropString(state, PropSeat), request.Caller.SeatId, StringComparison.Ordinal)
                || !IsRunOf(state, _options.Pool))
                continue;

            var (context, contextUnreadable) = RunContextRules.TryReadProperty(state.Properties, PropRunContext);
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

            ActiveRunDto? run;
            try
            {
                run = await ActiveRunOfAsync(
                    instance, state, context, withPrompts: false, ct,
                    tempRetryOn: tempRetryOn && IsTempRetryEligible(state),
                    approvalChanges: request.ApprovalChanges,
                    pendingClaims: snapshot.PendingClaimIds,
                    reconcileChildren: false,
                    snapshot: snapshot).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsStorageException(ex))
            {
                _logger.LogWarning("Brain cell could not describe active instance {InstanceId} ({Error}); marking more=true",
                    instance.Id, ex.GetType().Name);
                run = null;
            }

            if (run is not null)
                runs.Add(run);
            else
                more = true;
        }

        return BrainCellResult<ActiveRunsResponse>.Success(new ActiveRunsResponse { Runs = runs, More = more });
    }

    /// <summary>
    /// Every unfinished root run of the seat in this pool, the longest waiting first, for a person who wants to see
    /// and end what still waits. Unlike <see cref="ActiveAsync"/> it leaves out no run, whatever state it is in: a run at
    /// a question is kept until it is answered or cancelled, so one that is not listed could never be ended.
    /// Strictly read-only: acquires no instance locks and runs nothing.
    /// </summary>
    public async Task<BrainCellResult<OpenRunsResponse>> OpenRunsAsync(InternalCellOpenRunsRequest request, CancellationToken ct)
    {
        // A run with no recorded seat is nobody's, as for a cancel.
        if (string.IsNullOrEmpty(request.Caller.TenantId) || string.IsNullOrEmpty(request.Caller.SeatId))
            return BrainCellResult<OpenRunsResponse>.Success(new OpenRunsResponse());

        RunningInstanceSnapshot snapshot;
        try
        {
            snapshot = await ReadRunningSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (ListSnapshotUnavailableException ex)
        {
            _logger.LogWarning("Brain cell list open snapshot unavailable ({Reason}); returning 503", ex.Reason);
            return BrainCellResult<OpenRunsResponse>.Fail(503, "instance_unavailable");
        }

        var hasUnreadableRows = ReportUnreadableRows(snapshot.UnreadableRows, request.Caller.TenantId, "open");
        var pendingClaims = snapshot.PendingClaimIds;
        var allOpen = snapshot.InstancesById.Values
            .Where(i => i.Status == WorkflowStatus.Running || IsHalfCancelled(i.WorkflowState))
            .ToList();
        if (await DetectMissingOwnerBrainRootsAsync(allOpen, _options.Pool, "open", ct).ConfigureAwait(false))
            hasUnreadableRows = true;
        var running = allOpen
            .Where(i => IsOwnedBy(i.WorkflowState, request.Caller))
            .ToList();
        var byId = running.ToDictionary(i => i.Id, StringComparer.Ordinal);

        // The oldest question of each run. One below a parent that has ended (or is not linked by both
        // parent column and stored parent property) belongs to no open run.
        // Keep a pending/newer-engine/cancelling/unreadable question's own sort time so a run never slips
        // behind a paging cursor while its question details are hidden.
        var asked = new Dictionary<string, (DateTimeOffset At, DesktopStepDirective? Wait, bool IsCatalog, bool Opaque)>(StringComparer.Ordinal);
        foreach (var asking in running)
        {
            var wait = DirectiveOf(asking.WorkflowState);
            var since = wait?.Kind == DesktopDirectiveKinds.AwaitHuman ? asking.UpdatedAt
                : StepWaitsSince(asking.WorkflowState, wait) is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
            if (since is not { } at) continue;
            var opaque = pendingClaims.Contains(asking.Id)
                || NeedsNewerCell(asking.WorkflowState) is not null
                || IsCancelRequested(asking.WorkflowState)
                || IsHalfCancelled(asking.WorkflowState)
                || IsStepOrWaitUnreadable(asking.WorkflowState);
            var cur = asking;
            var validChain = true;
            while (!string.IsNullOrEmpty(cur.ParentWorkflowInstanceId))
            {
                if (!byId.TryGetValue(cur.ParentWorkflowInstanceId, out var above)
                    || !IsOwnedChildOf(cur, above.WorkflowState))
                {
                    validChain = false;
                    break;
                }
                if (pendingClaims.Contains(above.Id)
                    || NeedsNewerCell(above.WorkflowState) is not null
                    || IsCancelRequested(above.WorkflowState)
                    || IsHalfCancelled(above.WorkflowState)
                    || IsStepOrWaitUnreadable(above.WorkflowState))
                    opaque = true;
                cur = above;
            }
            if (!validChain) continue;
            var rootId = cur.Id;
            if (!asked.TryGetValue(rootId, out var before) || at < before.At)
                asked[rootId] = (at, opaque ? null : wait, IsCatalogRun(asking.WorkflowState), opaque);
        }

        // Ordered by what the caller sees, so that the last entry of a page says where the next one starts.
        var tempRetryOn = BrainCellCapabilities.Has(request.Capabilities, BrainCellCapabilities.TemporaryErrorRetry);
        var after = request.After;
        var open = running.Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId))
            .Select(i =>
            {
                var rootOpaque = pendingClaims.Contains(i.Id)
                    || NeedsNewerCell(i.WorkflowState) is not null
                    || IsCancelRequested(i.WorkflowState)
                    || IsHalfCancelled(i.WorkflowState)
                    || IsStepOrWaitUnreadable(i.WorkflowState);
                return asked.TryGetValue(i.Id, out var q)
                    ? OpenRunOf(i, q.At, rootOpaque || q.Opaque ? null : q.Wait,
                        tempRetryOn: tempRetryOn && IsTempRetryEligible(i.WorkflowState),
                        questionIsCatalog: q.IsCatalog,
                        approvalChanges: request.ApprovalChanges,
                        opaque: rootOpaque || q.Opaque)
                    : OpenRunOf(i, i.UpdatedAt, null,
                        tempRetryOn: tempRetryOn && IsTempRetryEligible(i.WorkflowState),
                        approvalChanges: request.ApprovalChanges,
                        opaque: rootOpaque);
            })
            .Where(r => after is null || r.WaitingSinceMs > after.WaitingSinceMs
                        || (r.WaitingSinceMs == after.WaitingSinceMs && string.CompareOrdinal(r.RunId, after.RunId) > 0))
            .OrderBy(r => r.WaitingSinceMs).ThenBy(r => r.RunId, StringComparer.Ordinal).ToList();
        return BrainCellResult<OpenRunsResponse>.Success(new OpenRunsResponse
        {
            Runs = open.Take(MaxOpenRuns).ToList(),
            More = open.Count > MaxOpenRuns || hasUnreadableRows,
        });
    }

    private bool ReportUnreadableRows(IReadOnlyList<UnreadableRowInfo> unreadableRows, string callerTenantId, string operation)
    {
        var affected = false;
        HashSet<string>? reportedIds = null;
        foreach (var row in unreadableRows)
        {
            if (!string.IsNullOrEmpty(row.ObservedTenantId)
                && !string.Equals(row.ObservedTenantId, callerTenantId, StringComparison.Ordinal))
                continue;
            reportedIds ??= new HashSet<string>(StringComparer.Ordinal);
            if (!reportedIds.Add(row.RowId)) continue;
            affected = true;
            BrainCellListDiagnostics.RecordUnreadableRow();
            _logger.LogError(
                BrainCellListDiagnostics.UnreadableRowEvent,
                "Brain cell list {Operation} encountered an unreadable instance row; marking more=true",
                operation);
        }
        return affected;
    }

    private async Task<bool> DetectMissingOwnerBrainRootsAsync(
        IEnumerable<WorkflowInstance> openInstances, CellPool pool, string operation, CancellationToken ct)
    {
        var affected = false;
        List<WorkflowInstance>? unknownDefRoots = null;
        foreach (var instance in openInstances)
        {
            if (!string.IsNullOrEmpty(instance.ParentWorkflowInstanceId))
                continue;

            var state = instance.WorkflowState;
            if (state?.Properties is null)
            {
                affected = true;
                RecordMissingOwnerRow(operation);
                continue;
            }

            var hasBrainProp = false;
            foreach (var key in state.Properties.Keys)
            {
                if (key.StartsWith("Tamma:BrainCell:", StringComparison.Ordinal))
                {
                    hasBrainProp = true;
                    break;
                }
            }

            if (hasBrainProp)
            {
                if (HasMissingOrInvalidOwner(state, pool))
                {
                    affected = true;
                    RecordMissingOwnerRow(operation);
                }
                continue;
            }

            if (IsKnownBrainRootDefinition(instance.DefinitionId))
            {
                affected = true;
                RecordMissingOwnerRow(operation);
            }
            else if (string.IsNullOrWhiteSpace(instance.DefinitionVersionId))
            {
                affected = true;
                RecordMissingOwnerRow(operation);
            }
            else
            {
                unknownDefRoots ??= new List<WorkflowInstance>();
                unknownDefRoots.Add(instance);
            }
        }

        if (unknownDefRoots is { Count: > 0 })
        {
            var versionIds = unknownDefRoots
                .Select(i => i.DefinitionVersionId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (versionIds.Count > 0)
            {
                var defs = await _definitions
                    .FindManyAsync(new WorkflowDefinitionFilter { Ids = versionIds }, ct)
                    .ConfigureAwait(false);
                var defsById = new Dictionary<string, WorkflowDefinition>(StringComparer.Ordinal);
                foreach (var d in defs)
                    defsById[d.Id] = d;
                foreach (var inst in unknownDefRoots)
                {
                    if (!defsById.TryGetValue(inst.DefinitionVersionId, out var def)
                        || !string.Equals(def.DefinitionId, inst.DefinitionId, StringComparison.Ordinal)
                        || IsSeededBrainDefinition(def))
                    {
                        affected = true;
                        RecordMissingOwnerRow(operation);
                    }
                }
            }
        }

        return affected;
    }

    private static bool IsSeededBrainDefinition(WorkflowDefinition row)
        => DeclaresCatalogSpec(row)
           || row.CustomProperties.ContainsKey(BrainFlowKeys.SeededRowId)
           || row.CustomProperties.ContainsKey(BrainFlowKeys.FlowVersion)
           || row.CustomProperties.ContainsKey(BrainFlowKeys.FileSha256);

    private static bool HasMissingOrInvalidOwner(WorkflowState state, CellPool pool)
    {
        if (!TryStrictPropString(state, PropPool, out var storedPool)
            || !TryStrictPropString(state, PropTenant, out var storedTenant)
            || !TryStrictPropString(state, PropSeat, out var storedSeat))
            return true;

        var isKnownPool = string.Equals(storedPool, CellPool.Desktop.ToWire(), StringComparison.Ordinal)
            || string.Equals(storedPool, CellPool.Saas.ToWire(), StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(storedPool) || !isKnownPool)
            return true;
        if (!string.Equals(storedPool, pool.ToWire(), StringComparison.Ordinal))
            return false;

        return string.IsNullOrWhiteSpace(storedTenant)
            || string.IsNullOrWhiteSpace(storedSeat);
    }

    private bool IsKnownBrainRootDefinition(string? definitionId)
    {
        if (string.IsNullOrWhiteSpace(definitionId))
            return true;
        if (RootWorkflows.ContainsKey(definitionId))
            return true;
        return _flowStore.Active?.VersionsOf(definitionId).Any() == true;
    }

    private static bool TryStrictPropString(WorkflowState state, string key, out string? value)
    {
        if (!state.Properties.TryGetValue(key, out var raw) || raw is null)
        {
            value = null;
            return true;
        }
        switch (raw)
        {
            case string s:
                value = s;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } e:
                value = e.GetString();
                return true;
            case JsonElement { ValueKind: JsonValueKind.Null }:
                value = null;
                return true;
            default:
                value = null;
                return false;
        }
    }

    private void RecordMissingOwnerRow(string operation)
    {
        BrainCellListDiagnostics.RecordUnreadableRow();
        _logger.LogError(
            BrainCellListDiagnostics.UnreadableRowEvent,
            "Brain cell list {Operation} encountered a Brain root row with missing owner metadata; marking more=true",
            operation);
    }

    private bool IsStepOrWaitUnreadable(WorkflowState state)
    {
        if (state.Status == WorkflowStatus.Finished) return false;
        var stored = Prop(state, DesktopStepMailbox.DirectiveProperty);
        DesktopStepDirective? directive;
        try
        {
            directive = DesktopStepMailbox.Read(stored);
            if (directive is null)
                return !string.IsNullOrWhiteSpace(DesktopStepMailbox.ExtractString(stored));
            if (directive is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } stepJson })
                _ = DecodeStep(state, stepJson);
            else if (directive is { Kind: DesktopDirectiveKinds.AwaitHuman, WaitId: not null })
                _ = OptionsOf(state, directive);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    private async Task<RunningInstanceSnapshot> ReadRunningSnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_runClaimFence is { IsReady: false })
            throw new ListSnapshotUnavailableException(_runClaimFence.FailureReason ?? "claim_fence_not_ready");
        if (_runClaimFence is not null)
            return await _runClaimFence.ReadRunningSnapshotAsync(_instances, _stateSerializer, _compressionResolver, ct).ConfigureAwait(false);

        try
        {
            var all = (await _instances.FindManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false)).ToList();
            var byId = new Dictionary<string, WorkflowInstance>(all.Count, StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inst in all)
            {
                if (inst.Status == WorkflowStatus.Running
                    || (inst.Status == WorkflowStatus.Finished && inst.SubStatus == WorkflowSubStatus.Cancelled
                        && (inst.WorkflowState is null
                            || (!string.IsNullOrEmpty(inst.WorkflowState.Id) && !string.Equals(inst.WorkflowState.Id, inst.Id, StringComparison.Ordinal))
                            || IsHalfCancelled(inst.WorkflowState))))
                    IRunClaimFence.AddValidatedInstance(inst, byId, unreadable, unreadableIds);
            }
            var missingChildren = IRunClaimFence.CollectMissingDirectiveChildIds(byId);
            if (missingChildren.Count > 0)
            {
                var missingSet = missingChildren.ToHashSet(StringComparer.Ordinal);
                foreach (var extra in all)
                {
                    if (missingSet.Contains(extra.Id))
                        IRunClaimFence.AddValidatedInstance(extra, byId, unreadable, unreadableIds);
                }
            }
            return new RunningInstanceSnapshot(byId, System.Collections.Immutable.ImmutableHashSet<string>.Empty, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    private async Task<RunningInstanceSnapshot> ReadInstancesSnapshotByIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_runClaimFence is { IsReady: false })
            throw new ListSnapshotUnavailableException(_runClaimFence.FailureReason ?? "claim_fence_not_ready");
        if (_runClaimFence is not null)
            return await _runClaimFence.ReadInstancesSnapshotByIdsAsync(instanceIds, _instances, _stateSerializer, _compressionResolver, ct).ConfigureAwait(false);

        try
        {
            var byId = new Dictionary<string, WorkflowInstance>(instanceIds.Count, StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
            var frontier = instanceIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
            while (frontier.Count > 0)
            {
                var found = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = frontier }, ct).ConfigureAwait(false)).ToList();
                var next = new List<string>();
                foreach (var inst in found)
                {
                    IRunClaimFence.AddValidatedInstance(inst, byId, unreadable, unreadableIds);
                    foreach (var cid in IRunClaimFence.CollectChildDirectiveIds(inst))
                    {
                        if (!byId.ContainsKey(cid) && !frontier.Contains(cid, StringComparer.Ordinal) && !next.Contains(cid, StringComparer.Ordinal))
                            next.Add(cid);
                    }
                }
                frontier = next;
            }
            return new RunningInstanceSnapshot(byId, System.Collections.Immutable.ImmutableHashSet<string>.Empty, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    private static IReadOnlySet<string> UnionSets(IReadOnlySet<string> first, IReadOnlySet<string> second)
    {
        if (second.Count == 0) return first;
        if (first.Count == 0) return second;
        var merged = new HashSet<string>(first, StringComparer.Ordinal);
        merged.UnionWith(second);
        return merged;
    }

    private static bool IsStorageException(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is System.Data.Common.DbException
                or Microsoft.EntityFrameworkCore.DbUpdateException
                or IOException
                or TimeoutException)
                return true;
        }
        return false;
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
    private OpenRunDto OpenRunOf(WorkflowInstance instance, DateTimeOffset since, DesktopStepDirective? question, bool tempRetryOn = false, bool? questionIsCatalog = null, bool? approvalChanges = true, bool opaque = false)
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
        var rawReason = opaque ? null : (question?.WaitReasonCode ?? (waitingFor == "retry_wait" ? directive?.WaitReasonCode : null));
        var hideWait = opaque || LacksApprovalChanges(state, approvalChanges);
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
            WaitsForPerson = !opaque && question is not null,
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
        Elsa.Workflows.Management.Entities.WorkflowInstance instance, WorkflowState state, RunContext? context, bool withPrompts, CancellationToken ct,
        bool tempRetryOn = false, bool? approvalChanges = true, IReadOnlySet<string>? pendingClaims = null, bool reconcileChildren = false,
        RunningInstanceSnapshot? snapshot = null, bool ancestorCancelling = false)
    {
        var cancelRequested = ancestorCancelling || IsCancelRequested(state) || IsHalfCancelled(state);
        if (state.SubStatus != WorkflowSubStatus.Suspended && !cancelRequested) return null;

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

        var hasPendingClaim = pendingClaims?.Contains(state.Id) == true;
        var needsNewer = NeedsNewerCell(state) is not null;
        var waitingFor = waitingForRaw ?? "step";
        var stageId = directive?.StageId ?? string.Empty;
        var runId = PropString(state, PropRunId) ?? instance.CorrelationId ?? string.Empty;
        var hideDecision = LacksApprovalChanges(state, approvalChanges);

        // Each run is read on its own: a pending claim, requested cancel, newer engine requirement,
        // or unreadable/corrupt stored step leaves out only that run's decision (marked decision_unreadable),
        // never the run itself.
        InternalCellDecision? decision = null;
        UnreadableReason? unreadable = null;
        if (corruptDirective)
        {
            unreadable = UnreadableReason.NotDecodable;
        }
        else if (hasPendingClaim || cancelRequested || needsNewer || waitingForRaw is null)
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

        // A client that lost the spawn response still gets each child's pending step and token,
        // unless this parent itself has a pending claim, cancel requested, needs a newer engine, or is damaged.
        List<ActiveRunDto>? children = null;
        List<ChildStateDto>? childStates = null;
        List<string>? ownedChildIds = null;
        if (waitingForRaw == "children" && unreadable is null && directive is not null)
            (children, childStates, ownedChildIds) = await UnfinishedChildrenAsync(
                state, directive, context, withPrompts, ct, tempRetryOn, approvalChanges, pendingClaims, reconcileChildren, snapshot, cancelRequested).ConfigureAwait(false);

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
            ChildInstanceIds = waitingForRaw == "children" ? ownedChildIds : null,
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
    /// When <paramref name="reconcileChildren"/> is true (parent <c>/continue</c> and <c>/respond(resume_state)</c>),
    /// pending child claims are finished under each child's lock only after verifying fresh state guards; when false
    /// (<c>/active</c>), reads stay strictly lock-free and omit decisions for pending children.
    /// </summary>
    private bool IsOwnedChildOf(WorkflowInstance child, WorkflowState parent)
        => string.Equals(child.ParentWorkflowInstanceId, parent.Id, StringComparison.Ordinal)
           && IsOwnedChildStateOf(child.WorkflowState, parent);

    private bool IsOwnedChildStateOf(WorkflowState childState, WorkflowState parent)
        => string.Equals(PropString(childState, PropParentInstance), parent.Id, StringComparison.Ordinal)
           && IsRunOf(childState, _options.Pool)
           && string.Equals(PropString(childState, PropPool), PropString(parent, PropPool), StringComparison.Ordinal)
           && string.Equals(PropString(childState, PropTenant), PropString(parent, PropTenant), StringComparison.Ordinal)
           && string.Equals(PropString(childState, PropSeat) ?? string.Empty, PropString(parent, PropSeat) ?? string.Empty, StringComparison.Ordinal);

    private enum ChildLoadOutcome
    {
        Ready,
        NotOwnedOrMissing,
        NeedsNewerCell,
        Unreadable,
        Unavailable,
    }

    private sealed record LoadedOwnedChild(
        ChildLoadOutcome Outcome,
        IWorkflowClient? Client = null,
        WorkflowState? State = null,
        WorkflowInstance? Instance = null,
        int? RequiresEngine = null);

    /// <summary>
    /// Single locked-child validation gate used by every child-mutating path (parent recovery,
    /// parent cancel, fan-in verification, expired <c>respond(resume_state)</c>, and parked-run
    /// sweeps): loads the fresh child instance and state under the child's lock and verifies pool,
    /// tenant, seat, BOTH parent links (<c>ParentWorkflowInstanceId</c> column and
    /// <c>PropParentInstance</c>), engine version, and (when requested) readability.
    /// </summary>
    private async Task<LoadedOwnedChild> LoadOwnedChildLockedAsync(
        WorkflowState parent, string childId, string operation, bool checkReadability, CancellationToken ct,
        bool skipEngineCheckIfFinished = false)
    {
        WorkflowInstance? instance;
        IWorkflowClient client;
        WorkflowState state;
        try
        {
            instance = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false))
                .FirstOrDefault();
            if (instance is null)
                return new LoadedOwnedChild(ChildLoadOutcome.NotOwnedOrMissing);

            client = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
            state = await client.ExportStateAsync(ct).ConfigureAwait(false);
        }
        catch (WorkflowInstanceNotFoundException)
        {
            return new LoadedOwnedChild(ChildLoadOutcome.NotOwnedOrMissing);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not RunClaimLostException)
        {
            _logger.LogError("Brain cell could not load child instance for {Operation} ({ErrorType})", operation, ex.GetType().Name);
            return new LoadedOwnedChild(ChildLoadOutcome.Unavailable);
        }

        if (!string.Equals(instance.ParentWorkflowInstanceId, parent.Id, StringComparison.Ordinal)
            || !IsOwnedChildStateOf(state, parent))
            return new LoadedOwnedChild(ChildLoadOutcome.NotOwnedOrMissing);

        if (!(skipEngineCheckIfFinished && state.Status == WorkflowStatus.Finished && !IsHalfCancelled(state))
            && NeedsNewerCell(state) is not null)
            return new LoadedOwnedChild(ChildLoadOutcome.NeedsNewerCell, Client: client, State: state, Instance: instance, RequiresEngine: RequiresEngineOf(state));

        if (checkReadability && state.Status != WorkflowStatus.Finished && UnreadablePending(state, operation, omitIds: true) is not null)
            return new LoadedOwnedChild(ChildLoadOutcome.Unreadable, Client: client, State: state, Instance: instance);

        return new LoadedOwnedChild(ChildLoadOutcome.Ready, Client: client, State: state, Instance: instance);
    }

    private async Task<(List<ActiveRunDto> Waiting, List<ChildStateDto> States, List<string> OwnedChildIds)> UnfinishedChildrenAsync(
        WorkflowState parent, DesktopStepDirective directive, RunContext? context, bool withPrompts, CancellationToken ct,
        bool tempRetryOn = false, bool? approvalChanges = true, IReadOnlySet<string>? pendingClaims = null, bool reconcileChildren = false,
        RunningInstanceSnapshot? snapshot = null, bool ancestorCancelling = false)
    {
        var waiting = new List<ActiveRunDto>();
        var states = new List<ChildStateDto>();
        var ownedChildIds = new List<string>();
        var childIds = directive.ChildInstanceIds ?? Array.Empty<string>();
        var effectiveSnapshot = snapshot;
        IReadOnlySet<string>? effectivePending = pendingClaims;

        if (reconcileChildren && childIds.Count > 0)
        {
            HashSet<string>? unresolved = null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var levelParents = new Dictionary<string, WorkflowState>(StringComparer.Ordinal);
            foreach (var cid in childIds)
                if (visited.Add(cid)) levelParents[cid] = parent;

            while (levelParents.Count > 0)
            {
                var idsToCheck = levelParents.Keys.OrderBy(id => id, StringComparer.Ordinal).ToList();
                var pendingBefore = _runClaimFence is not null
                    ? await _runClaimFence.FindPendingClaimIdsAsync(idsToCheck, ct).ConfigureAwait(false)
                    : (IReadOnlySet<string>)System.Collections.Immutable.ImmutableHashSet<string>.Empty;
                var toReconcile = new SortedSet<string>(pendingBefore, StringComparer.Ordinal);
                var preLoaded = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Ids = idsToCheck }, ct).ConfigureAwait(false)).ToList();
                var cancellingOrSkipped = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in preLoaded)
                {
                    if (!levelParents.TryGetValue(c.Id, out var ownerParent) || !IsOwnedChildOf(c, ownerParent))
                        continue;
                    if (IsCancelRequested(c.WorkflowState))
                    {
                        toReconcile.Add(c.Id);
                        cancellingOrSkipped.Add(c.Id);
                    }
                }

                foreach (var childIdToFix in toReconcile)
                {
                    if (!levelParents.TryGetValue(childIdToFix, out var ownerParent))
                        continue;
                    if (!await TryReconcileChildClaimAsync(ownerParent, childIdToFix, ct).ConfigureAwait(false))
                    {
                        unresolved ??= new HashSet<string>(StringComparer.Ordinal);
                        unresolved.Add(childIdToFix);
                        cancellingOrSkipped.Add(childIdToFix);
                    }
                }

                // Only descend into grandchildren of owned running children that are neither cancelling nor unresolved.
                var nextLevel = new Dictionary<string, WorkflowState>(StringComparer.Ordinal);
                foreach (var c in preLoaded)
                {
                    if (cancellingOrSkipped.Contains(c.Id)
                        || !levelParents.TryGetValue(c.Id, out var ownerParent)
                        || !IsOwnedChildOf(c, ownerParent))
                        continue;
                    if (c.Status == WorkflowStatus.Running && DirectiveOf(c.WorkflowState)?.ChildInstanceIds is { Count: > 0 } grandIds)
                    {
                        foreach (var gid in grandIds)
                            if (!string.IsNullOrEmpty(gid) && visited.Add(gid))
                                nextLevel[gid] = c.WorkflowState;
                    }
                }

                levelParents = nextLevel;
            }

            // Take ONE fresh consistent snapshot of all child states and pending claims AFTER the last
            // reconcile so no child step accepted right after reconcile is ever returned as executable.
            effectiveSnapshot = await ReadInstancesSnapshotByIdsAsync(childIds, ct).ConfigureAwait(false);
            effectivePending = UnionSets(
                unresolved ?? (IReadOnlySet<string>)System.Collections.Immutable.ImmutableHashSet<string>.Empty,
                effectiveSnapshot.PendingClaimIds);
        }

        var childCancelling = ancestorCancelling || IsCancelRequested(parent);
        foreach (var (childId, i) in childIds.Select((id, i) => (id, i)))
        {
            WorkflowInstance? child;
            if (effectiveSnapshot is not null)
            {
                effectiveSnapshot.InstancesById.TryGetValue(childId, out child);
            }
            else
            {
                child = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false))
                    .FirstOrDefault();
            }
            if (child is null || !IsOwnedChildOf(child, parent))
                continue;
            ownedChildIds.Add(childId);
            var ended = child.Status == WorkflowStatus.Finished && !IsHalfCancelled(child.WorkflowState);
            if (ended && directive.ForEachJson is null)
                continue;
            var childTempRetry = tempRetryOn && IsTempRetryEligible(child.WorkflowState);
            var run = ended ? null : await ActiveRunOfAsync(
                child, child.WorkflowState, context, withPrompts, ct, childTempRetry, approvalChanges,
                effectivePending, reconcileChildren: false, effectiveSnapshot, childCancelling).ConfigureAwait(false);
            if (run is not null) waiting.Add(run);
            var isChildRetry = childTempRetry && run?.WaitingFor == "retry_wait" && run.DecisionUnreadable != true;
            states.Add(new ChildStateDto
            {
                ChildRunId = childId,
                State = ended ? ChildRunState.Ended
                    : run?.DecisionUnreadable == true ? ChildRunState.Running
                    : run?.WaitingFor == "human" || run?.ChildStates?.Any(s => s.State == ChildRunState.WaitingForPerson) == true
                        ? ChildRunState.WaitingForPerson
                        : ChildRunState.Running,
                Target = directive.ForEachJson is not null ? TargetIdOf(directive.ChildRequests![i]) : null,
                WaitingFor = isChildRetry ? run!.WaitingFor : null,
                BookmarkToken = isChildRetry ? run!.BookmarkToken : null,
                Decision = isChildRetry ? run!.Decision : null,
            });
        }
        return (waiting, states, ownedChildIds);
    }

    /// <summary>
    /// Finishes a pending stored claim (or interrupted cancel) on one child under the child's lock
    /// (strict parent -&gt; child lock order) via <see cref="LoadOwnedChildLockedAsync"/>. Returns
    /// false (leaving the claim untouched) if any ownership/engine/readability check fails, the lock
    /// is busy, or the stored claim cannot be parsed.
    /// </summary>
    private async Task<bool> TryReconcileChildClaimAsync(WorkflowState parent, string childId, CancellationToken ct)
    {
        try
        {
            return await WithInstanceLockAsync(childId, ct, async () =>
            {
                var loaded = await LoadOwnedChildLockedAsync(parent, childId, "continue", checkReadability: true, ct, skipEngineCheckIfFinished: true)
                    .ConfigureAwait(false);
                if (loaded.Outcome != ChildLoadOutcome.Ready)
                    return false;

                var childClient = loaded.Client!;
                var childState = loaded.State!;
                var ancestry = await InspectAncestryAsync(_instances, childState, ct).ConfigureAwait(false);
                if (ancestry.Outcome is AncestryOutcome.Unresolved or AncestryOutcome.MissingParent)
                    return false;
                if (ancestry.Outcome == AncestryOutcome.CancelRequested)
                {
                    if (!string.Equals(ancestry.HighestMarkedId, childId, StringComparison.Ordinal))
                        return false;
                    var cancelled = await CancelPersonTreeAsync(
                        childClient, childState, PersonCancelEndingFor(childState, ancestry),
                        new HashSet<string>(StringComparer.Ordinal) { parent.Id, childId },
                        forceCancelOnSubtaskClaimFailure: false, ct).ConfigureAwait(false);
                    return cancelled.Ok;
                }
                if (IsPendingHalfEndedRecord(childState))
                {
                    await WriteMissingEndingRecordLockedAsync(childClient, childState, ct).ConfigureAwait(false);
                    return true;
                }
                if (childState.Status == WorkflowStatus.Finished) return true;
                if (!StoredClaimFinisher.HasPending(childId)) return true;

                try
                {
                    await FinishStoredClaimAsync(childClient, childState, ct).ConfigureAwait(false);
                    return true;
                }
                catch (StoredClaimBlockedByCancelException)
                {
                    return false;
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(
                        "Brain cell skipped unreadable stored claim for child {InstanceId} under parent {ParentId} ({Error})",
                        childId, parent.Id, ex.GetType().Name);
                    return false;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or RunClaimLostException)
        {
            _logger.LogWarning(
                "Brain cell could not lock child {InstanceId} under parent {ParentId} ({Error}); leaving claim untouched",
                childId, parent.Id, ex.GetType().Name);
            return false;
        }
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
        // Without the run's token the seat names one of its root runs. The owner is checked below, as for any cancel.
        var instanceId = request.ElsaInstanceId
                         ?? (await FindRunRootAsync(request.Caller.TenantId, request.RunId, ct).ConfigureAwait(false))?.Id;
        if (instanceId is null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
        var answer = await CancelInstanceAsync(instanceId, request, ct).ConfigureAwait(false);
        // Read after the end: nothing is added to the run from here on.
        if (request.ElsaInstanceId is null && answer.Value is { } ended)
        {
            var (doneActions, doneIncomplete) = await DoneActionsAsync(instanceId, ct).ConfigureAwait(false);
            ended.DoneActions = doneActions;
            ended.DoneActionsIncomplete = doneIncomplete ? true : null;
        }
        return answer;
    }

    /// <summary>The actions that the receipts of the run and of the owned runs below it reported as done; null for none.</summary>
    private async Task<(List<string>? Actions, bool Incomplete)> DoneActionsAsync(string rootId, CancellationToken ct)
    {
        var done = new SortedSet<string>(StringComparer.Ordinal);
        var incomplete = false;
        var level = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = rootId }, ct).ConfigureAwait(false)).ToList();
        while (level.Count > 0)
        {
            foreach (var inst in level)
            {
                var (hasSummary, summary) = DesktopEventLedger.TryReadDoneActionsSummary(inst.WorkflowState);
                var validSummary = hasSummary && summary is not null;
                if (hasSummary)
                {
                    if (summary is not null)
                        done.UnionWith(summary);
                    else
                        incomplete = true;
                }

                // Always union the visible event ledger with the summary so no recorded action is missed.
                var events = DesktopEventLedger.TryReadEvents(inst.WorkflowState);
                if (events is null)
                {
                    incomplete = true;
                }
                else
                {
                    foreach (var e in events)
                        if (e is { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: not null })
                            done.Add(e.ActionKey);
                    if (!validSummary
                        && (DesktopEventLedger.IsHistoryIncomplete(inst.WorkflowState) || (events.Count > 0 && events[0].Seq > 1)))
                        incomplete = true;
                }
            }

            var byParent = level.ToDictionary(i => i.Id, i => i.WorkflowState, StringComparer.Ordinal);
            level = (await ChildrenOfAsync(byParent.Keys, ct).ConfigureAwait(false))
                .Where(c => !string.IsNullOrEmpty(c.ParentWorkflowInstanceId)
                            && byParent.TryGetValue(c.ParentWorkflowInstanceId, out var p)
                            && IsOwnedChildOf(c, p))
                .ToList();
        }
        return (done.Count > 0 ? done.ToList() : null, incomplete);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> CancelInstanceAsync(string instanceId, InternalCellCancelRequest request, CancellationToken ct)
    {
        try
        {
            return await WithInstanceLockAndCancelEscalationAsync(instanceId, answerAsFinishedConflict: false, ct, async lockCt =>
            {
                var (client, state, error) = await LoadOwnedAsync(instanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt).ConfigureAwait(false);
                if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
                if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
                var ownerSeat = PropString(state!, PropSeat);
                if (string.IsNullOrEmpty(ownerSeat) || !string.Equals(ownerSeat, request.Caller.SeatId, StringComparison.Ordinal))
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
                if (IsCancelledRun(state!))
                {
                    await CancelLiveDescendantsBelowFinishedRootAsync(state!, new HashSet<string>(StringComparer.Ordinal) { state!.Id }, forceCancelOnSubtaskClaimFailure: true, lockCt).ConfigureAwait(false);
                    await ResendEndEventsAsync(state!, lockCt).ConfigureAwait(false);
                    return CancelledEnvelope(state!);
                }
                if (state!.Status == WorkflowStatus.Finished && !IsHalfCancelled(state))
                {
                    // A person's cancel on an already-finished root still reaches live subtasks below it without modifying the root.
                    var subCancelled = await CancelLiveDescendantsBelowFinishedRootAsync(state, new HashSet<string>(StringComparer.Ordinal) { state.Id }, forceCancelOnSubtaskClaimFailure: false, lockCt).ConfigureAwait(false);
                    if (!subCancelled.Ok) return MapCancelError(subCancelled);
                    await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                    return await RespondAsync(client!, state, lockCt).ConfigureAwait(false);
                }
                var ancestry = await InspectAncestryAsync(_instances, state, lockCt).ConfigureAwait(false);
                if (ancestry.Outcome == AncestryOutcome.Unresolved)
                {
                    _logger.LogWarning("Brain cell could not verify ancestry for cancel ({ErrorType})", ancestry.ErrorType ?? "unresolved");
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
                }
                if (ancestry.Outcome == AncestryOutcome.MissingParent)
                    throw new MissingParentCancelProbeException(ancestry.MissingParentId!);
                if (ancestry.Outcome == AncestryOutcome.CancelRequested
                    && !string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
                    throw new StoredClaimBlockedByCancelException(ancestry.HighestMarkedId);

                if (IsPendingHalfEndedRecord(state))
                {
                    var written = await WriteMissingEndingRecordLockedAsync(client!, state, lockCt).ConfigureAwait(false);
                    return await RespondAsync(client!, written, lockCt).ConfigureAwait(false);
                }

                var alreadyMarked = IsDirectPersonCancelMark(state);
                var cancelled = await CancelPersonTreeAsync(
                    client!, state, Ending.Cancelled,
                    new HashSet<string>(StringComparer.Ordinal) { state.Id },
                    forceCancelOnSubtaskClaimFailure: alreadyMarked, lockCt).ConfigureAwait(false);
                return cancelled.Ok
                    ? await RespondAsync(client!, cancelled.Value!, lockCt).ConfigureAwait(false)
                    : MapCancelError(cancelled);
            }).ConfigureAwait(false);
        }
        catch (MissingParentCancelProbeException ex)
        {
            // Prove the parent missing under the parent's own lock FIRST, then acquire the child lock.
            return await WithInstanceLockResultAsync(ex.MissingParentId, ct, async parentLockCt =>
            {
                WorkflowInstance? parentRow;
                try
                {
                    // Tamma.ElsaServer does not enable Elsa multi-tenancy (UseTenants is never called and
                    // DefaultTenantAccessor.Tenant is always null; Tamma stores its tenant in WorkflowState.Properties),
                    // so Elsa's store query filter cannot hide an existing Brain parent row.
                    parentRow = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = ex.MissingParentId }, parentLockCt).ConfigureAwait(false))
                        .FirstOrDefault();
                }
                catch (Exception readEx) when (!parentLockCt.IsCancellationRequested && readEx is not RunClaimLostException)
                {
                    _logger.LogWarning("Brain cell could not verify missing parent for cancel ({ErrorType})", readEx.GetType().Name);
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
                }
                if (parentRow is not null)
                    return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");

                return await WithInstanceLockResultAsync(instanceId, parentLockCt, async childLockCt =>
                {
                    var (client, state, error) = await LoadOwnedAsync(instanceId, request.Caller.TenantId, request.Caller.SeatId, childLockCt).ConfigureAwait(false);
                    if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
                    if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
                    var ownerSeat = PropString(state!, PropSeat);
                    if (string.IsNullOrEmpty(ownerSeat) || !string.Equals(ownerSeat, request.Caller.SeatId, StringComparison.Ordinal))
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
                    if (IsCancelledRun(state!))
                    {
                        await CancelLiveDescendantsBelowFinishedRootAsync(state!, new HashSet<string>(StringComparer.Ordinal) { ex.MissingParentId, state!.Id }, forceCancelOnSubtaskClaimFailure: true, childLockCt).ConfigureAwait(false);
                        await ResendEndEventsAsync(state!, childLockCt).ConfigureAwait(false);
                        return CancelledEnvelope(state!);
                    }
                    if (state!.Status == WorkflowStatus.Finished && !IsHalfCancelled(state))
                    {
                        var subCancelled = await CancelLiveDescendantsBelowFinishedRootAsync(state, new HashSet<string>(StringComparer.Ordinal) { ex.MissingParentId, state.Id }, forceCancelOnSubtaskClaimFailure: false, childLockCt).ConfigureAwait(false);
                        if (!subCancelled.Ok) return MapCancelError(subCancelled);
                        await ResendEndEventsAsync(state, childLockCt).ConfigureAwait(false);
                        return await RespondAsync(client!, state, childLockCt).ConfigureAwait(false);
                    }
                    var ancestry = await InspectAncestryAsync(_instances, state, childLockCt).ConfigureAwait(false);
                    if (ancestry.Outcome != AncestryOutcome.MissingParent
                        || !string.Equals(ancestry.MissingParentId, ex.MissingParentId, StringComparison.Ordinal))
                    {
                        if (ancestry.Outcome == AncestryOutcome.Unresolved)
                            _logger.LogWarning("Brain cell could not verify ancestry for orphan cancel ({ErrorType})", ancestry.ErrorType ?? "unresolved");
                        return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
                    }

                    if (IsPendingHalfEndedRecord(state))
                    {
                        var written = await WriteMissingEndingRecordLockedAsync(client!, state, childLockCt).ConfigureAwait(false);
                        return await RespondAsync(client!, written, childLockCt).ConfigureAwait(false);
                    }

                    var alreadyMarked = IsDirectPersonCancelMark(state);
                    var cancelled = await CancelPersonTreeAsync(
                        client!, state, Ending.Cancelled,
                        new HashSet<string>(StringComparer.Ordinal) { ex.MissingParentId, state.Id },
                        forceCancelOnSubtaskClaimFailure: alreadyMarked, childLockCt).ConfigureAwait(false);
                    return cancelled.Ok
                        ? await RespondAsync(client!, cancelled.Value!, childLockCt).ConfigureAwait(false)
                        : MapCancelError(cancelled);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Finishes an interrupted person cancel from its highest verified marked ancestor. Callable by background sweeps.</summary>
    public async Task<bool> FinishInterruptedCancelAsync(string instanceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var instance = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = instanceId }, ct).ConfigureAwait(false)).FirstOrDefault();
        if (instance?.WorkflowState is null || !IsRunOf(instance.WorkflowState, _options.Pool))
            return false;
        if (HasUnknownMarker(instance.WorkflowState, out var unknownKind))
        {
            _logger.LogWarning("Brain cell skipped recovery for instance {InstanceId} with unknown marker ({ErrorType}).", instanceId, unknownKind);
            return false;
        }
        var ancestry = await InspectAncestryAsync(_instances, instance.WorkflowState, ct).ConfigureAwait(false);
        if (ancestry.Outcome == AncestryOutcome.Unresolved)
        {
            _logger.LogWarning("Brain cell could not verify ancestry for interrupted cancel on {InstanceId} ({ErrorType})", instanceId, ancestry.ErrorType ?? "unresolved");
            return false;
        }
        if (ancestry.Outcome == AncestryOutcome.MissingParent)
        {
            if (ancestry.MissingParentId is { } missingParentId && ancestry.HighestMarkedId is { } markedTarget)
            {
                var (orphanResult, orphanClosed) = await FinishCancelWithMissingParentAsync(missingParentId, markedTarget, ct).ConfigureAwait(false);
                return orphanResult.Ok && orphanClosed;
            }
            return false;
        }
        if (ancestry.Outcome is not (AncestryOutcome.CancelRequested or AncestryOutcome.AncestorEnded)
            || ancestry.HighestMarkedId is not { } targetId)
            return false;
        var (result, closed) = await FinishCancelFromAncestorWithStatusAsync(targetId, ct).ConfigureAwait(false);
        return result.Ok && closed;
    }

    /// <summary>
    /// Writes ONLY the missing terminal end record for a single instance that is ALREADY
    /// <c>Finished/Cancelled</c> in Elsa and carries a known <see cref="PropEndingReason"/>.
    /// Never cancels a running instance and never touches any descendant.
    /// </summary>
    public async Task<bool> FinishHalfEndedRecordOnlyAsync(string instanceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var wrote = false;
        var res = await WithInstanceLockResultAsync(instanceId, ct, async lockCt =>
        {
            var inst = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = instanceId }, lockCt).ConfigureAwait(false)).FirstOrDefault();
            if (inst?.WorkflowState is null || !IsRunOf(inst.WorkflowState, _options.Pool))
                return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
            if (NeedsNewerCell(inst.WorkflowState) is { } tooOld)
                return BrainCellResult<WorkflowState>.NeedsNewerCell(tooOld.RequiredEngine!.Value);

            var client = await _runtime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
            var state = await client.ExportStateAsync(lockCt).ConfigureAwait(false);
            if (!IsPendingHalfEndedRecord(state))
                return BrainCellResult<WorkflowState>.Success(state);

            var written = await WriteMissingEndingRecordLockedAsync(client, state, lockCt).ConfigureAwait(false);
            wrote = true;
            return BrainCellResult<WorkflowState>.Success(written);
        }).ConfigureAwait(false);
        return res.Ok && wrote;
    }

    private async Task<WorkflowState> WriteMissingEndingRecordLockedAsync(IWorkflowClient client, WorkflowState state, CancellationToken ct)
    {
        var ending = EndingForEndingReason(PropString(state, PropEndingReason))
            ?? throw new InvalidOperationException($"Unknown ending reason on {state.Id}");
        await EndAndMarkAsync(client, DirectiveOf(state)?.StageId ?? "done", alreadyCancelled: true, ending, ct, currentState: state).ConfigureAwait(false);
        return await client.ExportStateAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the run stands, for its owning seat, which goes on with a new token: the same step, question or parts again,
    /// or how the run ended. Nothing moves, and the time a quiet run has left stays what it was. Only
    /// <c>run.continued</c> is added to its events. Anyone else gets the same 404 as for a run that does not exist.
    /// </summary>
    public async Task<BrainCellResult<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest request, CancellationToken ct)
        => await WithInstanceLockAndCancelEscalationAsync(request.ElsaInstanceId, answerAsFinishedConflict: false, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt).ConfigureAwait(false);
            if (error is not null) return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);
            // As for a cancel, a run without a recorded seat is nobody's.
            if (string.IsNullOrEmpty(PropString(state!, PropSeat))) return BrainCellResult<InternalCellDirectiveResponse>.Fail(404, "unknown_instance");
            if (NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (await HandleCancelRequestedLockedAsync(client!, state!, answerAsFinishedConflict: false, lockCt).ConfigureAwait(false) is { } cancelResult)
                return cancelResult;
            if (LacksApprovalChanges(state!, request.ApprovalChanges))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");
            if (UnreadablePending(state!, "continue") is { } unreadable) return BrainCellResult<InternalCellDirectiveResponse>.RunUnreadable(unreadable);
            if (LostTempRetryCapability(state!, request.Capabilities))
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(422, "client_update_required");

            // Finish any previously accepted stored input first so /continue answers with the step
            // AFTER it and never re-hands out a step or wait whose answer was already accepted.
            (state, _) = await FinishStoredClaimAsync(client!, state!, lockCt).ConfigureAwait(false);

            var tempRetryOn = IsTempRetryEnabled(state!, request.Capabilities);
            if (state!.Status == WorkflowStatus.Finished)
            {
                await ResendEndEventsAsync(state, lockCt).ConfigureAwait(false);
                return IsReplayableEnding(DirectiveOf(state)) || HasEnding(state)
                    ? await RespondAsync(client!, state, lockCt, tempRetryOn).ConfigureAwait(false)
                    : BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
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
            return answer;
        }).ConfigureAwait(false);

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

        return await WithInstanceLockAndCancelEscalationAsync(request.ElsaInstanceId, answerAsFinishedConflict: true, ct, async lockCt =>
        {
            var (client, state, error) = await LoadOwnedAsync(
                    request.ElsaInstanceId, request.Caller.TenantId, request.Caller.SeatId, lockCt)
                .ConfigureAwait(false);
            // A run pinned to a flow version this cell cannot run is left as it is, for a newer cell.
            if (error is null && NeedsNewerCell(state!) is { } tooOld) return tooOld;
            if (error is not null)
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(error.Value.Status, error.Value.Code);

            if (await HandleCancelRequestedLockedAsync(client!, state!, answerAsFinishedConflict: true, lockCt).ConfigureAwait(false) is { } cancelResult)
                return cancelResult;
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

    /// <summary>Every run these runs started, finished ones too.</summary>
    private async Task<List<WorkflowInstance>> ChildrenOfAsync(IEnumerable<string> parentIds, CancellationToken ct)
        => (await _instances.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = parentIds.ToList() }, ct).ConfigureAwait(false)).ToList();

    /// <summary>Ends one already-loaded owned child during a parked-run expiry. The caller holds the child's lock.</summary>
    private async Task EndExpiredChildLockedAsync(WorkflowState parent, IWorkflowClient childClient, WorkflowState childState, CancellationToken ct)
    {
        if (IsCancelledRun(childState) || IsParkedExpiredRun(childState))
        {
            await SendEndEventsAsync(childState).ConfigureAwait(false);
            return;
        }
        var halfCancelled = IsHalfCancelled(childState);
        if (childState.Status == WorkflowStatus.Finished && !halfCancelled) return;
        var childDirective = DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty));
        if (await EndRefusedAsync(childClient, childState, childDirective, ct).ConfigureAwait(false)) return;
        await EndAndMarkAsync(childClient, childDirective?.StageId ?? "done", halfCancelled, Ending.ParentExpired, ct, currentState: childState)
            .ConfigureAwait(false);
        _logger.LogInformation("Brain cell child run {InstanceId} ended ({Reason}) with its parent {ParentId}",
            childState.Id, Ending.ParentExpired.EventReason, parent.Id);
    }

    /// <summary>How the cell ends a run from outside it: the halt code, its message and the events it records.</summary>
    private sealed record Ending(string HaltCode, string Message, string EventKind, string EventReason, string FinishedOutcome, string PendingCode)
    {
        /// <summary>The seat cancelled the run.</summary>
        public static readonly Ending Cancelled = new(
            CancelledCode, "Cancelled by the user.", DesktopRunEventKinds.Cancelled, CancelledCode, CancelledCode, CancelledCode);

        /// <summary>The run's parent was cancelled.</summary>
        public static readonly Ending ParentCancelled = new(
            CancelledCode, "Cancelled by the user.", DesktopRunEventKinds.Cancelled, ParentCancelledCode, CancelledCode, ParentCancelledCode);

        /// <summary>The client said that it can no longer run this flow, which a disputed refusal started.</summary>
        public static readonly Ending ClientUnsupported = new(
            CancelledCode, "The client can no longer run this flow.", DesktopRunEventKinds.Cancelled, "client_unsupported", CancelledCode, "client_unsupported");

        /// <summary>No client came back to the run's step before the cell's deadline.</summary>
        public static readonly Ending Expired = new(
            RunExpiredCode, "There was no news from the computer for too long, so the run was closed.",
            DesktopRunEventKinds.ParkedExpired, CellDeadlineCode, "halted", RunExpiredCode);

        /// <summary>The run's parent passed the cell's deadline.</summary>
        public static readonly Ending ParentExpired = new(
            RunExpiredCode, "The parent run passed the cell's deadline.",
            DesktopRunEventKinds.ParkedExpired, ParentExpiredCode, "halted", ParentExpiredCode);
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
        IWorkflowClient client, string stageId, bool alreadyCancelled, Ending ending, CancellationToken ct,
        WorkflowState? currentState = null, bool ignoreOwnStepOpenActions = false)
    {
        var isPersonCancel = ending == Ending.Cancelled || ending == Ending.ParentCancelled;
        var markerProp = isPersonCancel ? PropCancelRequested : PropEndingReason;
        if (!alreadyCancelled)
        {
            var beforeCancel = currentState ?? await client.ExportStateAsync(ct).ConfigureAwait(false);
            if (!string.Equals(PropString(beforeCancel, markerProp), ending.PendingCode, StringComparison.Ordinal))
            {
                beforeCancel.Properties[markerProp] = ending.PendingCode;
                await client.ImportStateAsync(beforeCancel, ct).ConfigureAwait(false);
            }
            await client.CancelAsync(ct).ConfigureAwait(false);
        }
        var state = await client.ExportStateAsync(ct).ConfigureAwait(false);
        await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = state.Id }, ct).ConfigureAwait(false);

        var atMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var openActions = await OpenActionsAsync(state, ct, ignoreOwnStepOpenActions).ConfigureAwait(false);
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
        if (isPersonCancel) state.Properties.Remove(PropCancelRequested);
        state.Properties.Remove(PropEndingReason);
        state.Properties[PropAnsweredAt] = atMs.ToString(CultureInfo.InvariantCulture);
        if (IsCatalogRun(state)) state.Properties[BrainRunEndEvent.EndProperty] = string.Empty;
        // Saved first: the event says what the run keeps, and can go out again from there.
        await client.ImportStateAsync(state, ct).ConfigureAwait(false);
        if (_runClaimFence is InMemoryRunClaimFence && WorkflowRunClaimContext.CurrentLeaseFor(state.Id) is { } lease)
            await _runClaimFence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
        await SendEndEventsAsync(state).ConfigureAwait(false);
    }

    /// <summary>The actions handed out and not reported back, of a run that is being ended and of the owned runs below it (including below finished intermediates), which ended just before it.</summary>
    private async Task<List<string>> OpenActionsAsync(WorkflowState state, CancellationToken ct, bool ignoreOwnStepOpenActions = false)
    {
        IEnumerable<string> open = Array.Empty<string>();
        // A step this engine cannot read does not stop the run from being ended.
        if (!ignoreOwnStepOpenActions)
        {
            try
            {
                if (DirectiveOf(state) is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } step } dir)
                {
                    var declared = WaitForDesktopStepActivity.DeclaredActionCallsOf(step);
                    if (dir.BookmarkId is { } bm
                        && PropString(state, PropClaimActionRecorded) is { } rec
                        && rec.Split('|', 2) is [var recBm, var recIndicesRaw]
                        && string.Equals(recBm, bm, StringComparison.Ordinal))
                    {
                        var recordedIndices = new HashSet<int>();
                        foreach (var part in recIndicesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
                                recordedIndices.Add(idx);
                        open = declared.Where(c => !recordedIndices.Contains(c.CallIndex)).Select(c => c.ActionKey);
                    }
                    else
                    {
                        open = declared.Select(c => c.ActionKey);
                    }
                }
            }
            catch (JsonException) { }
        }
        // Not of one that was ended before, on its own: the run went on after that, and may have done the action since.
        // Walk through cleanly finished owned children so open actions from a grandchild
        // cancelled below a finished intermediate still surface on the parent.
        var below = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { state.Id };
        var parents = new Dictionary<string, WorkflowState>(StringComparer.Ordinal) { [state.Id] = state };
        var frontier = new List<string> { state.Id };
        while (frontier.Count > 0)
        {
            List<WorkflowInstance> children;
            try { children = await ChildrenOfAsync(frontier, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not RunClaimLostException) { break; }

            var next = new List<string>();
            foreach (var c in children)
            {
                if (string.IsNullOrEmpty(c.ParentWorkflowInstanceId)
                    || !parents.TryGetValue(c.ParentWorkflowInstanceId, out var ownerParent)
                    || c.WorkflowState is null
                    || !IsOwnedChildOf(c, ownerParent)
                    || !visited.Add(c.Id))
                    continue;

                if (DesktopEventLedger.ReadEvents(c.WorkflowState).Any(e => e.ReasonCode is ParentCancelledCode or ParentExpiredCode))
                {
                    if (DirectiveOf(c.WorkflowState)?.OpenActions is { } actions)
                        below.AddRange(actions);
                    // This child already rolled up its own subtree's open actions.
                    continue;
                }

                if (c.Status == WorkflowStatus.Finished && !IsHalfCancelled(c.WorkflowState))
                {
                    parents[c.Id] = c.WorkflowState;
                    next.Add(c.Id);
                }
            }
            frontier = next;
        }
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
        if (!SendsEvents || state.Status != WorkflowStatus.Finished || !state.Properties.ContainsKey(BrainRunEndEvent.EndProperty)) return;
        var states = new List<WorkflowState> { state };
        try
        {
            var parents = new Dictionary<string, WorkflowState>(StringComparer.Ordinal) { [state.Id] = state };
            for (var level = (await ChildrenOfAsync(new[] { state.Id }, ct).ConfigureAwait(false))
                     .Where(c => IsOwnedChildOf(c, state)).ToList();
                 level.Count > 0;
                 level = (await ChildrenOfAsync(level.Select(c => c.Id), ct).ConfigureAwait(false))
                     .Where(c => !string.IsNullOrEmpty(c.ParentWorkflowInstanceId)
                                 && parents.TryGetValue(c.ParentWorkflowInstanceId, out var p)
                                 && IsOwnedChildOf(c, p)).ToList())
            {
                foreach (var c in level)
                {
                    parents[c.Id] = c.WorkflowState;
                    states.Add(c.WorkflowState);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Brain cell could not read the runs below {InstanceId} ({Error})", state.Id, ex.GetType().Name);
        }
        await SendEndEventsAsync(states.ToArray()).ConfigureAwait(false);
    }

    private static string StageOf(WorkflowState state) => DesktopStepMailbox.Read(Prop(state, DesktopStepMailbox.DirectiveProperty))?.StageId ?? "done";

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
    /// <summary>
    /// Guard 1 (read-only): sits in front of <c>7b9904a13</c>'s <see cref="ExpireParkedRunAsync"/>.
    /// Can only answer <c>false</c> (leave this run alone) or <c>true</c> (go on); never ends,
    /// deletes, marks, reorders, or chooses anything.
    /// </summary>
    private bool CanProceedWithIdleExpiry(WorkflowInstance root, IReadOnlyList<WorkflowInstance> descendants, bool treeInvalid)
    {
        if (treeInvalid) return false;
        var (rootReadable, rootFailure) = CheckDirectiveAndStepReadability(root.WorkflowState);
        if (!rootReadable)
        {
            _logger.LogWarning("Brain cell could not expire run: unreadable root {InstanceId} ({ErrorType}).", root.Id, rootFailure ?? "UnreadableDirective");
            return false;
        }
        if (HasUnknownMarker(root.WorkflowState, out var rootUnknown))
        {
            _logger.LogWarning("Brain cell could not expire run: root {InstanceId} has unknown marker ({ErrorType}).", root.Id, rootUnknown);
            return false;
        }
        if (IsPersonCancelCandidate(root.WorkflowState))
            return false;

        var parents = new Dictionary<string, WorkflowState>(descendants.Count + 1, StringComparer.Ordinal) { [root.Id] = root.WorkflowState };
        var finishedAncestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in descendants)
        {
            if (c.WorkflowState is null || c.WorkflowState.Properties is null
                || (!string.IsNullOrEmpty(c.WorkflowState.Id) && !string.Equals(c.WorkflowState.Id, c.Id, StringComparison.Ordinal)))
            {
                _logger.LogWarning("Brain cell could not expire run: unreadable descendant {InstanceId}.", c.Id);
                return false;
            }
            var (readable, failureKind) = CheckDirectiveAndStepReadability(c.WorkflowState);
            if (!readable)
            {
                _logger.LogWarning("Brain cell could not expire run: unreadable descendant {InstanceId} ({ErrorType}).", c.Id, failureKind ?? "UnreadableDirective");
                return false;
            }
            if (HasUnknownMarker(c.WorkflowState, out var childUnknown))
            {
                _logger.LogWarning("Brain cell could not expire run: descendant {InstanceId} has unknown marker ({ErrorType}).", c.Id, childUnknown);
                return false;
            }
            if (IsPersonCancelCandidate(c.WorkflowState))
                return false;
            if (string.IsNullOrEmpty(c.ParentWorkflowInstanceId)
                || !parents.TryGetValue(c.ParentWorkflowInstanceId, out var ownerParent)
                || !IsOwnedChildOf(c, ownerParent))
                return false;
            if (finishedAncestors.Contains(c.ParentWorkflowInstanceId) && c.Status != WorkflowStatus.Finished)
                return false;
            if (finishedAncestors.Contains(c.ParentWorkflowInstanceId)
                || (c.Status == WorkflowStatus.Finished && !IsHalfCancelled(c.WorkflowState)))
                finishedAncestors.Add(c.Id);
            parents[c.Id] = c.WorkflowState;
        }
        return true;
    }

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

            // Read-only guard on root before finishing claims or reading directive.
            if (!CanProceedWithIdleExpiry(root, Array.Empty<WorkflowInstance>(), treeInvalid: false))
                return false;

            var client = await _runtime.CreateClientAsync(rootId, lockCt).ConfigureAwait(false);
            try
            {
                var (_, finishedRoot) = await FinishStoredClaimAsync(client, root.WorkflowState, lockCt).ConfigureAwait(false);
                if (finishedRoot is not null)
                    return false;
            }
            catch (StoredClaimBlockedByCancelException)
            {
                return false;
            }

            if (root.UpdatedAt >= idleBefore)
                return false;
            var directive = DesktopStepMailbox.Read(Prop(root.WorkflowState, DesktopStepMailbox.DirectiveProperty));
            if (!IsAtClientStep(directive) || IsOpenEndedWait(root.WorkflowState, idleBefore)) return false;

            // Every level below the root, parents before their children (7b9904a13 traversal).
            var (children, treeInvalid) = await ListAllLinkedDescendantsAsync(rootId, lockCt).ConfigureAwait(false);
            if (children is null || !CanProceedWithIdleExpiry(root, children, treeInvalid)) return false;
            if (children.Any(c => !IsIdleChild(c, idleBefore))) return false;
            // A run with any part pinned to a flow version this cell cannot run waits for a newer cell.
            if (children.Any(c => RequiresEngineOf(c.WorkflowState) > BrainEngine.ApiVersion)) return false;
            var before = children.ToDictionary(c => c.Id, c => c.UpdatedAt, StringComparer.Ordinal);
            if (BeforeChildLocksForTesting is { } hook) await hook().ConfigureAwait(false);

            // A child's next-step and respond lock only the child, so the root's lock does not
            // stop a child from moving. Take every child's lock (fixed order, each after its parent's,
            // as a cancel does), finish any pending stored claim on a child, re-read each one, and end none if any moved.
            var childIds = children.Select(c => c.Id).ToList();
            var knownIds = childIds.ToHashSet(StringComparer.Ordinal);
            var parents = children.Append(root).ToDictionary(c => c.Id, c => c.WorkflowState, StringComparer.Ordinal);
            var childrenEnded = await WithEveryInstanceLockAsync(childIds, lockCt, async () =>
            {
                var (linkedNow, nowInvalid) = await ListAllLinkedDescendantsAsync(rootId, lockCt).ConfigureAwait(false);
                if (linkedNow is null || linkedNow.Count != childIds.Count || linkedNow.Any(c => !knownIds.Contains(c.Id)))
                    return false;
                if (!CanProceedWithIdleExpiry(root, linkedNow, nowInvalid))
                    return false;
                if (childIds.Count == 0) return true;

                var now = linkedNow;
                var anyChildMoved = false;
                foreach (var child in now)
                {
                    if (!StoredClaimFinisher.HasPending(child.Id) || child.Status == WorkflowStatus.Finished) continue;
                    var childClient = await _runtime.CreateClientAsync(child.Id, lockCt).ConfigureAwait(false);
                    try
                    {
                        var (_, finishedChild) = await FinishStoredClaimAsync(childClient, child.WorkflowState, lockCt).ConfigureAwait(false);
                        if (finishedChild is not null) anyChildMoved = true;
                    }
                    catch (StoredClaimBlockedByCancelException)
                    {
                        return false;
                    }
                }
                if (anyChildMoved) return false;
                if (now.Count != childIds.Count
                    || now.Any(c => !IsIdleChild(c, idleBefore) || c.UpdatedAt != before[c.Id]
                                    || RequiresEngineOf(c.WorkflowState) > BrainEngine.ApiVersion))
                    return false;

                var nowById = now.ToDictionary(c => c.Id, StringComparer.Ordinal);
                foreach (var child in Enumerable.Reverse(children))
                {
                    var currentChild = nowById[child.Id];
                    if (currentChild.Status == WorkflowStatus.Finished && !IsHalfCancelled(currentChild.WorkflowState))
                        continue;
                    var childClient = await _runtime.CreateClientAsync(child.Id, lockCt).ConfigureAwait(false);
                    try
                    {
                        await EndExpiredChildLockedAsync(parents[child.ParentWorkflowInstanceId!], childClient, currentChild.WorkflowState, lockCt).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!lockCt.IsCancellationRequested && ex is not RunClaimLostException)
                    {
                        _logger.LogWarning("Brain cell could not end expired child instance {InstanceId} ({ErrorType}); aborting expiry", child.Id, ex.GetType().Name);
                        return false;
                    }
                }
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

    /// <summary>Every descendant linked by the Elsa parent column (whatever its stored owner, finished ones included), parents before children.</summary>
    private async Task<(List<WorkflowInstance>? Descendants, bool Invalid)> ListAllLinkedDescendantsAsync(string rootId, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var children = new List<WorkflowInstance>();
        for (var level = await ChildrenOfAsync(new[] { rootId }, ct).ConfigureAwait(false);
             level.Count > 0;
             level = await ChildrenOfAsync(level.Select(c => c.Id), ct).ConfigureAwait(false))
        {
            var ordered = level.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            foreach (var c in ordered)
            {
                if (!seen.Add(c.Id))
                    return (null, true);
                children.Add(c);
            }
        }
        return (children, false);
    }

    /// <summary>A child that has not moved since <paramref name="idleBefore"/> and is not waiting on a person or for checks.</summary>
    private static bool IsIdleChild(WorkflowInstance child, DateTimeOffset idleBefore)
        => child.WorkflowState is not null
           && child.UpdatedAt < idleBefore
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

    private static RunContext? RunContextOf(WorkflowState state)
        => RunContextRules.TryReadProperty(state.Properties, PropRunContext).Context;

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
        => state.Status != WorkflowStatus.Finished
           && IsTempRetryEligible(state)
           && !BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.TemporaryErrorRetry);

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

    private sealed class SpawnChildUnavailableException(string reason)
        : Exception($"Existing child cannot be read or adopted ({reason}).");

    /// <summary>
    /// The complete set of properties written when a child workflow instance is created by
    /// <see cref="ChildRequestOf"/> / <see cref="SpawnSubFlowAsync"/>. Any property outside this
    /// allow-list indicates execution state and prevents deleting an existing child row.
    /// </summary>
    internal static readonly HashSet<string> InitialChildProperties = new(StringComparer.Ordinal)
    {
        DesktopStepMailbox.FlowIdProperty,
        DesktopStepMailbox.FlowVersionProperty,
        PropMarkedAnswers,
        PropSettleChoices,
        PropKeepCountsOnAutoRetry,
        PropTemporaryErrorRetryEligible,
        PropApprovalChanges,
        PropRefusalDispute,
        PropRefusalFlows,
        PropFlowSha256,
        PropCatalogFlow,
        PropPrompts,
        PropRequiresEngine,
        PropSubflows,
        PropFileIssue,
        PropFullV3,
        PropTenant,
        PropSeat,
        PropPool,
        PropRunId,
        PropWorkflowId,
        PropWorkflowVersion,
        PropPackVersion,
        PropParentInstance,
        PropLevel,
        PropIssueJson,
        PropProtocolVersion,
        PropRunContext,
        PropDepth,
    };

    /// <summary>
    /// True ONLY when an existing child row (re-read under the child's own lock) is owned by
    /// <paramref name="parent"/> and is positively in its initial post-creation state: pending
    /// execution with zero execution log sequence, no activity contexts, no bookmarks, no claims,
    /// and every stored property belonging to <see cref="InitialChildProperties"/>.
    /// </summary>
    private async Task<bool> CanDeleteUnstartedChildLockedAsync(WorkflowInstance existing, WorkflowState parent, CancellationToken ct)
    {
        if (!IsOwnedChildOf(existing, parent)
            || existing.Status != WorkflowStatus.Running
            || existing.SubStatus != WorkflowSubStatus.Pending
            || existing.WorkflowState is not { } st
            || st.SubStatus != WorkflowSubStatus.Pending
            || st.ExecutionLogSequence > 0
            || st.Incidents.Count > 0
            || st.Properties is null
            || st.ActivityExecutionContexts.Count > 0
            || st.Bookmarks.Count > 0
            || StoredClaimFinisher.HasPending(existing.Id)
            || !st.Properties.Keys.All(InitialChildProperties.Contains))
            return false;

        if (WorkflowRunClaimContext.CurrentLeaseFor(existing.Id) is { PreviousClaimedBookmarkId.Length: > 0 })
            return false;

        if (_runClaimFence is not null)
        {
            var pending = await _runClaimFence.FindPendingClaimIdsAsync(new[] { existing.Id }, ct).ConfigureAwait(false);
            if (pending.Contains(existing.Id))
                return false;
        }

        var bookmarkRows = await _bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = existing.Id }, ct)
            .ConfigureAwait(false);
        return !bookmarkRows.Any();
    }

    private async Task<WorkflowInstance?> PrepareExistingChildForSpawnAsync(
        WorkflowState parentState, string childId, CancellationToken ct)
    {
        var probe = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false)).FirstOrDefault();
        if (probe is null) return null;

        try
        {
            return await WithInstanceLockAsync(childId, ct, async () =>
            {
                var existing = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false)).FirstOrDefault();
                if (existing is null) return null;
                if (await CanDeleteUnstartedChildLockedAsync(existing, parentState, ct).ConfigureAwait(false))
                {
                    await _bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = childId }, ct).ConfigureAwait(false);
                    await _instances.DeleteAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false);
                    return null;
                }
                if (!IsOwnedChildOf(existing, parentState) || DirectiveOf(existing.WorkflowState) is null)
                    throw new SpawnChildUnavailableException("existing_child_unreadable");
                return existing;
            }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new SpawnChildUnavailableException("existing_child_busy");
        }
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> SpawnAsync(
        IWorkflowClient parent, WorkflowState parentState, DesktopStepDirective directive, CancellationToken ct)
    {
        var ancestry = await InspectAncestryAsync(_instances, parentState, ct).ConfigureAwait(false);
        if (ancestry.Outcome != AncestryOutcome.Clear)
            throw new StoredClaimBlockedByCancelException(
                ancestry.Outcome == AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);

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
                var existing = await PrepareExistingChildForSpawnAsync(parentState, childId, ct).ConfigureAwait(false);

                WorkflowState childState;
                if (existing is null)
                {
                    var childClient = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
                    await childClient.CreateAndRunInstanceAsync(ChildRequestOf(parentState, child, definitionId), ct).ConfigureAwait(false);
                    childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    childState = existing.WorkflowState;
                }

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
        catch (SpawnChildUnavailableException)
        {
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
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
        if (PropString(parentState, PropSettleChoices) is { } settleChoices) childFlow[PropSettleChoices] = settleChoices;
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
        var ancestry = await InspectAncestryAsync(_instances, parentState, ct).ConfigureAwait(false);
        if (ancestry.Outcome != AncestryOutcome.Clear)
            throw new StoredClaimBlockedByCancelException(
                ancestry.Outcome == AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);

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
        catch (SpawnChildUnavailableException)
        {
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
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
            var existing = await PrepareExistingChildForSpawnAsync(parentState, childId, ct).ConfigureAwait(false);
            if (existing is null)
            {
                var request = ChildRequestOf(parentState, child, child.WorkflowId);
                request.Properties![PropDepth] = (DepthOf(parentState.Properties) + 1).ToString(CultureInfo.InvariantCulture);
                var childClient = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
                await childClient.CreateAndRunInstanceAsync(request, ct).ConfigureAwait(false);
                var childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                if (DesktopStepMailbox.Read(Prop(childState, DesktopStepMailbox.DirectiveProperty)) is null)
                    throw new InvalidOperationException("child did not reach a first step");
            }
        }
    }

    /// <summary>
    /// The unfinished parts of an issue cycle that waits for them, each where it is now. A part at a question has no step, only its
    /// state; the client asks for it by its own id. An ended part is left out, so the list can be empty.
    /// </summary>
    private async Task<BrainCellResult<InternalCellDirectiveResponse>> FanOutEnvelopeAsync(
        WorkflowState parent, DesktopStepDirective directive, CancellationToken ct, bool tempRetryOn = false)
    {
        var (waiting, states, _) = await UnfinishedChildrenAsync(
            parent, directive, RunContextOf(parent), withPrompts: true, ct, tempRetryOn, reconcileChildren: true).ConfigureAwait(false);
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
        var (waiting, states, _) = await UnfinishedChildrenAsync(
            parent, directive, RunContextOf(parent), withPrompts: true, ct, tempRetryOn, reconcileChildren: true).ConfigureAwait(false);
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
            var loaded = await WithInstanceLockAsync(child.ElsaInstanceId, ct, () =>
                LoadOwnedChildLockedAsync(parent, child.ElsaInstanceId, "fan-in", checkReadability: false, ct, skipEngineCheckIfFinished: true))
                .ConfigureAwait(false);
            if (loaded.Outcome == ChildLoadOutcome.Unavailable) return (new(), (503, "instance_unavailable"));
            if (loaded.Outcome == ChildLoadOutcome.NotOwnedOrMissing)
                return (new(), (409, "fan_in_mismatch"));
            var childState = loaded.State!;
            if (childState.Status != WorkflowStatus.Finished)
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
    /// Runs <paramref name="action"/> holding the lock of every unfinished owned run below
    /// <paramref name="parents"/>, whose own locks the caller holds. Walks through finished
    /// descendants so live grandchildren below them are reached and locked, without locking
    /// cleanly finished descendants themselves. Parents before their children, each level in id order.
    /// </summary>
    private Task<TResult> WithTreeLockedAsync<TResult>(
        IReadOnlyList<WorkflowState> parents, HashSet<string> held, bool includeHalfCancelled,
        CancellationToken ct, Func<IReadOnlySet<string>, Task<TResult>> action)
        => WithTreeLockedAsync(parents, held, new HashSet<string>(parents.Select(p => p.Id), StringComparer.Ordinal), includeHalfCancelled, ct, action);

    private async Task<TResult> WithTreeLockedAsync<TResult>(
        IReadOnlyList<WorkflowState> parents, HashSet<string> held, HashSet<string> visited, bool includeHalfCancelled,
        CancellationToken ct, Func<IReadOnlySet<string>, Task<TResult>> action)
    {
        var byParent = parents.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var ownedChildren = (await ChildrenOfAsync(byParent.Keys, ct).ConfigureAwait(false))
            .Where(c => !string.IsNullOrEmpty(c.ParentWorkflowInstanceId)
                        && byParent.TryGetValue(c.ParentWorkflowInstanceId, out var ownerParent)
                        && c.WorkflowState is not null
                        && IsOwnedChildOf(c, ownerParent)
                        && visited.Add(c.Id))
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .ToList();
        if (ownedChildren.Count == 0)
            return await action(held).ConfigureAwait(false);

        var nextParents = ownedChildren.Select(c => c.WorkflowState).ToList();
        var toLock = ownedChildren
            .Where(c => (c.Status != WorkflowStatus.Finished || (includeHalfCancelled && IsHalfCancelled(c.WorkflowState)))
                        && !held.Contains(c.Id))
            .Select(c => c.Id)
            .ToList();
        return await LockFromAsync(0).ConfigureAwait(false);

        Task<TResult> LockFromAsync(int next)
        {
            if (next == toLock.Count) return WithTreeLockedAsync(nextParents, held, visited, includeHalfCancelled, ct, action);
            return WithInstanceLockAsync(toLock[next], ct, () =>
            {
                held.Add(toLock[next]);
                return LockFromAsync(next + 1);
            });
        }
    }

    /// <summary>
    /// Guard 2 (read-only): verifies the full linked tree below <paramref name="root"/> (by Elsa parent
    /// column, walking through finished descendants too) before a client-reported expiry. Can only answer
    /// a refusal or <c>null</c> (proceed); never ends, deletes, marks, or mutates anything.
    /// </summary>
    private async Task<(int Status, string Code)?> CanProceedWithClientExpiryAsync(
        WorkflowState root, IReadOnlySet<string> held, bool checkOpenWaits, CancellationToken ct)
    {
        var (descendants, invalid) = await ListAllLinkedDescendantsAsync(root.Id, ct).ConfigureAwait(false);
        if (invalid || descendants is null)
            return (503, "instance_unavailable");

        var parents = new Dictionary<string, WorkflowState>(descendants.Count + 1, StringComparer.Ordinal)
        {
            [root.Id] = root,
        };
        foreach (var child in descendants)
        {
            if (child.WorkflowState is null || child.WorkflowState.Properties is null
                || (!string.IsNullOrEmpty(child.WorkflowState.Id) && !string.Equals(child.WorkflowState.Id, child.Id, StringComparison.Ordinal)))
            {
                _logger.LogWarning("Brain cell refused client expiry for unreadable descendant {InstanceId}.", child.Id);
                return (422, "run_unreadable");
            }

            var (readable, failureKind) = CheckDirectiveAndStepReadability(child.WorkflowState);
            if (!readable)
            {
                _logger.LogWarning("Brain cell refused client expiry for unreadable descendant {InstanceId} ({ErrorType}).",
                    child.Id, failureKind ?? "UnreadableDirective");
                return (422, "run_unreadable");
            }

            if (HasUnknownMarker(child.WorkflowState, out var childUnknown))
            {
                _logger.LogWarning("Brain cell refused client expiry for descendant {InstanceId} with unknown marker ({ErrorType}).",
                    child.Id, childUnknown);
                return (503, "instance_unavailable");
            }

            if (IsPersonCancelCandidate(child.WorkflowState))
                return (503, "instance_unavailable");

            if (checkOpenWaits)
            {
                try
                {
                    if (IsOpenEndedWait(child.WorkflowState))
                        return (409, "awaiting_human");
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    _logger.LogWarning("Brain cell refused client expiry for unreadable wait on {InstanceId} ({ErrorType}).",
                        child.Id, ex.GetType().Name);
                    return (422, "run_unreadable");
                }
            }

            if (string.IsNullOrEmpty(child.ParentWorkflowInstanceId)
                || !parents.TryGetValue(child.ParentWorkflowInstanceId, out var ownerParent)
                || !IsOwnedChildOf(child, ownerParent))
                return (503, "instance_unavailable");

            if (child.Status != WorkflowStatus.Finished && !held.Contains(child.Id))
                return (503, "instance_unavailable");

            parents[child.Id] = child.WorkflowState;
        }
        return null;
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
            .Where(c => IsOwnedChildOf(c, state) && ids.Contains(c.Id, StringComparer.Ordinal))
            .Select(c => PropString(c.WorkflowState, PropDeliveryRefused)).ToList();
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
        foreach (var childId in childInstanceIds)
        {
            if (string.IsNullOrWhiteSpace(childId)) continue;
            // One that is not held had finished, or never started.
            if (await (held.Contains(childId) ? CloseAsync() : WithInstanceLockAsync(childId, ct, CloseAsync)).ConfigureAwait(false) is { } error) return error;

            async Task<(int Status, string Code)?> CloseAsync()
            {
                var loaded = await LoadOwnedChildLockedAsync(parent, childId, "expire", checkReadability: false, ct, skipEngineCheckIfFinished: true)
                    .ConfigureAwait(false);
                if (loaded.Outcome == ChildLoadOutcome.Unavailable) return (503, "instance_unavailable");
                if (loaded.Outcome == ChildLoadOutcome.NeedsNewerCell) return (409, "needs_newer_cell");
                if (loaded.Outcome != ChildLoadOutcome.Ready) return null;
                var childClient = loaded.Client!;
                var childState = loaded.State!;
                if (childState.Status == WorkflowStatus.Finished && !IsHalfCancelled(childState))
                {
                    if (checkOnly) return null;
                    await SendEndEventsAsync(childState).ConfigureAwait(false);
                    return null;
                }
                if (IsHalfCancelled(childState))
                {
                    if (checkOnly) return null;
                    if (IsPendingHalfEndedRecord(childState) || IsCatalogRun(childState))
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

                if (!closedViaResume)
                {
                    // Store the expiry reason before cancelling the instance, for children outside the catalog too.
                    await EndAndMarkAsync(childClient, StageOf(childState), alreadyCancelled: false, Ending.ParentExpired, ct, currentState: childState).ConfigureAwait(false);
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
        => StoredClaimFinisher.FinishIfPendingAsync(client, state, _bookmarks, _instances, ct);

    internal static bool IsHalfCancelled(WorkflowState state)
        => state is { Status: WorkflowStatus.Finished, SubStatus: WorkflowSubStatus.Cancelled }
           && !IsCancelledRun(state) && !IsParkedExpiredRun(state);

    /// <summary>True when <paramref name="state"/> directly carries a person-cancel root mark (<c>"cancelled"</c>).</summary>
    internal static bool IsDirectPersonCancelMark(WorkflowState state)
        => !IsCancelledRun(state) && !IsParkedExpiredRun(state)
           && string.Equals(PropString(state, PropCancelRequested), CancelledCode, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="state"/> carries one of the two person-cancel property values
    /// (<c>"cancelled"</c> or <c>"parent_cancelled"</c>). Note that <c>"parent_cancelled"</c> is only
    /// actionable when <see cref="InspectAncestryAsync"/> also verifies an ancestor carrying or ended
    /// with a person's cancel; alone it is treated as unknown.
    /// </summary>
    internal static bool IsPersonCancelCandidate(WorkflowState state)
        => !IsCancelledRun(state) && !IsParkedExpiredRun(state)
           && PropString(state, PropCancelRequested) is CancelledCode or ParentCancelledCode;

    internal static bool IsCancelRequested(WorkflowState state)
        => IsPersonCancelCandidate(state);

    internal static bool IsKnownEndingReason(string? reason)
        => reason is RunExpiredCode or ParentExpiredCode or "client_unsupported";

    /// <summary>True ONLY when an instance is ALREADY Finished/Cancelled in Elsa (without terminal record) and carries a known <see cref="PropEndingReason"/>.</summary>
    internal static bool IsPendingHalfEndedRecord(WorkflowState state)
        => IsHalfCancelled(state) && IsKnownEndingReason(PropString(state, PropEndingReason));

    /// <summary>True when <see cref="PropCancelRequested"/> or <see cref="PropEndingReason"/> holds an unrecognized non-empty value.</summary>
    internal static bool HasUnknownMarker(WorkflowState state, out string? failureKind)
    {
        var cancelVal = PropString(state, PropCancelRequested);
        if (!string.IsNullOrEmpty(cancelVal) && cancelVal is not (CancelledCode or ParentCancelledCode))
        {
            failureKind = "UnknownCancelMarker";
            return true;
        }
        var endingVal = PropString(state, PropEndingReason);
        if (!string.IsNullOrEmpty(endingVal) && !IsKnownEndingReason(endingVal))
        {
            failureKind = "UnknownEndingReason";
            return true;
        }
        failureKind = null;
        return false;
    }

    internal static bool IsSparedByRetentionCancelGuard(WorkflowState state)
        => IsPersonCancelCandidate(state) || IsPendingHalfEndedRecord(state) || IsHalfCancelled(state) || HasUnknownMarker(state, out _);

    private static Ending? EndingForEndingReason(string? reason) => reason switch
    {
        RunExpiredCode => Ending.Expired,
        ParentExpiredCode => Ending.ParentExpired,
        "client_unsupported" => Ending.ClientUnsupported,
        _ => null,
    };

    private static bool EndedWithPersonCancel(WorkflowState state)
        => IsCancelledRun(state)
           || DesktopEventLedger.ReadEvents(state).Any(e =>
               e.Kind == DesktopRunEventKinds.Cancelled && e.ReasonCode is CancelledCode or ParentCancelledCode);

    internal enum AncestryOutcome { Clear, CancelRequested, AncestorEnded, MissingParent, Unresolved }
    internal sealed record AncestryCheck(
        AncestryOutcome Outcome,
        string? HighestMarkedId = null,
        string? MissingParentId = null,
        string? ErrorType = null,
        bool AncestorPersonCancelled = false);

    /// <summary>
    /// Walks from <paramref name="state"/> all the way to the root, validating that every node's
    /// <c>ParentWorkflowInstanceId</c> column matches its stored <see cref="PropParentInstance"/>,
    /// its payload id matches its row id, and pool/tenant/seat match across every parent link.
    /// Recognizes <see cref="AncestryOutcome.CancelRequested"/> ONLY for a verified person cancel
    /// (<c>"cancelled"</c>, or <c>"parent_cancelled"</c> with a verified ancestor carrying or ended
    /// with a person cancel). Unknown markers or standalone <c>"parent_cancelled"</c> never trigger recovery.
    /// </summary>
    internal static async Task<AncestryCheck> InspectAncestryAsync(
        IWorkflowInstanceStore? instances, WorkflowState state, CancellationToken ct)
    {
        if (HasUnknownMarker(state, out var selfUnknown))
            return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: selfUnknown);

        var selfDirectCancel = IsDirectPersonCancelMark(state);
        var selfParentCancel = !selfDirectCancel && IsPersonCancelCandidate(state); // "parent_cancelled"
        var highestMarked = selfDirectCancel ? state.Id : null;
        var propParent = PropString(state, PropParentInstance);
        if (string.IsNullOrEmpty(propParent)) propParent = null;

        if (selfParentCancel && propParent is null)
            return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "StandaloneParentCancelled");

        if (instances is null)
        {
            if (propParent is not null)
                return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "no_instance_store");
            return highestMarked is not null
                ? new AncestryCheck(AncestryOutcome.CancelRequested, highestMarked)
                : new AncestryCheck(AncestryOutcome.Clear);
        }

        try
        {
            var curInst = (await instances.FindManyAsync(new WorkflowInstanceFilter { Id = state.Id }, ct).ConfigureAwait(false)).FirstOrDefault();
            if (curInst is null
                || curInst.WorkflowState is null
                || (!string.IsNullOrEmpty(curInst.WorkflowState.Id) && !string.Equals(curInst.WorkflowState.Id, curInst.Id, StringComparison.Ordinal)))
                return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "unreadable_instance");

            var colParent = string.IsNullOrEmpty(curInst.ParentWorkflowInstanceId) ? null : curInst.ParentWorkflowInstanceId;
            if (!string.Equals(colParent, propParent, StringComparison.Ordinal))
                return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "parent_link_mismatch");

            var seen = new HashSet<string>(StringComparer.Ordinal) { state.Id };
            var curState = state;
            var nextParentId = propParent;
            string? pendingParentCancelId = selfParentCancel ? state.Id : null;
            var ancestorPersonCancelled = false;

            while (nextParentId is not null)
            {
                if (!seen.Add(nextParentId))
                    return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "parent_cycle");

                var parentInst = (await instances.FindManyAsync(new WorkflowInstanceFilter { Id = nextParentId }, ct).ConfigureAwait(false)).FirstOrDefault();
                if (parentInst is null)
                {
                    if (pendingParentCancelId is not null && highestMarked is null)
                        return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "StandaloneParentCancelled");
                    return new AncestryCheck(AncestryOutcome.MissingParent, HighestMarkedId: highestMarked, MissingParentId: nextParentId);
                }
                if (parentInst.WorkflowState is null
                    || (!string.IsNullOrEmpty(parentInst.WorkflowState.Id) && !string.Equals(parentInst.WorkflowState.Id, parentInst.Id, StringComparison.Ordinal)))
                    return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "unreadable_parent_state");

                var parentState = parentInst.WorkflowState;
                if (HasUnknownMarker(parentState, out var parentUnknown))
                    return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: parentUnknown);

                if (!string.Equals(PropString(parentState, PropPool), PropString(curState, PropPool), StringComparison.Ordinal)
                    || !string.Equals(PropString(parentState, PropTenant), PropString(curState, PropTenant), StringComparison.Ordinal)
                    || !string.Equals(PropString(parentState, PropSeat) ?? string.Empty, PropString(curState, PropSeat) ?? string.Empty, StringComparison.Ordinal))
                    return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "parent_owner_mismatch");

                var parentCol = string.IsNullOrEmpty(parentInst.ParentWorkflowInstanceId) ? null : parentInst.ParentWorkflowInstanceId;
                var parentProp = PropString(parentState, PropParentInstance);
                if (string.IsNullOrEmpty(parentProp)) parentProp = null;
                if (!string.Equals(parentCol, parentProp, StringComparison.Ordinal))
                    return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "parent_link_mismatch");

                if (EndedWithPersonCancel(parentState))
                {
                    ancestorPersonCancelled = true;
                    if (highestMarked is null && pendingParentCancelId is not null)
                        highestMarked = pendingParentCancelId;
                    return new AncestryCheck(AncestryOutcome.AncestorEnded, HighestMarkedId: highestMarked, AncestorPersonCancelled: true);
                }

                if (HasEnding(parentState)
                    || (parentState.Status == WorkflowStatus.Finished && !IsHalfCancelled(parentState) && !IsPersonCancelCandidate(parentState)))
                {
                    if (pendingParentCancelId is not null && highestMarked is null)
                        return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "StandaloneParentCancelled");
                    return new AncestryCheck(AncestryOutcome.AncestorEnded, HighestMarkedId: highestMarked);
                }

                if (IsDirectPersonCancelMark(parentState))
                {
                    highestMarked = parentInst.Id;
                    ancestorPersonCancelled = true;
                }
                else if (IsPersonCancelCandidate(parentState))
                {
                    pendingParentCancelId = parentInst.Id;
                }

                curState = parentState;
                nextParentId = parentProp;
            }

            if (pendingParentCancelId is not null && highestMarked is null && !ancestorPersonCancelled)
                return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: "StandaloneParentCancelled");

            return highestMarked is not null
                ? new AncestryCheck(AncestryOutcome.CancelRequested, highestMarked, AncestorPersonCancelled: ancestorPersonCancelled)
                : new AncestryCheck(AncestryOutcome.Clear);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (RunClaimLostException) { throw; }
        catch (Exception ex)
        {
            return new AncestryCheck(AncestryOutcome.Unresolved, ErrorType: ex.GetType().Name);
        }
    }

    private static Ending PersonCancelEndingFor(WorkflowState state, AncestryCheck ancestry)
        => string.Equals(PropString(state, PropCancelRequested), ParentCancelledCode, StringComparison.Ordinal)
           && ancestry.AncestorPersonCancelled
            ? Ending.ParentCancelled
            : Ending.Cancelled;

    private static BrainCellResult<InternalCellDirectiveResponse> MapCancelError(BrainCellResult<WorkflowState> failed)
        => failed.RequiredEngine is { } reqEng
            ? BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(reqEng)
            : BrainCellResult<InternalCellDirectiveResponse>.Fail(failed.StatusCode, failed.Error!);

    private async Task<BrainCellResult<InternalCellDirectiveResponse>?> HandleCancelRequestedLockedAsync(
        IWorkflowClient client, WorkflowState state, bool answerAsFinishedConflict, CancellationToken ct)
    {
        if (HasUnknownMarker(state, out var unknownKind))
        {
            _logger.LogWarning("Brain cell refused recovery for instance {InstanceId} with unknown marker ({ErrorType}).", state.Id, unknownKind);
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
        }

        // Already Finished/Cancelled in Elsa with a known PropEndingReason: write ONLY the missing end record for this instance.
        if (IsPendingHalfEndedRecord(state))
        {
            var written = await WriteMissingEndingRecordLockedAsync(client, state, ct).ConfigureAwait(false);
            await ResendEndEventsAsync(written, ct).ConfigureAwait(false);
            return answerAsFinishedConflict
                ? BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished")
                : await RespondAsync(client, written, ct).ConfigureAwait(false);
        }

        var ancestry = await InspectAncestryAsync(_instances, state, ct).ConfigureAwait(false);
        if (ancestry.Outcome == AncestryOutcome.Clear)
            return null;
        if (ancestry.Outcome == AncestryOutcome.Unresolved)
        {
            _logger.LogWarning("Brain cell could not verify ancestry for instance {InstanceId} ({ErrorType})", state.Id, ancestry.ErrorType ?? "unresolved");
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
        }
        if (ancestry.Outcome == AncestryOutcome.MissingParent)
            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable");
        if (ancestry.Outcome == AncestryOutcome.AncestorEnded)
        {
            if (ancestry.HighestMarkedId is null)
            {
                if (state.Status == WorkflowStatus.Finished && !IsPersonCancelCandidate(state))
                    return null;
                return BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished");
            }
            if (!string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
                throw new StoredClaimBlockedByCancelException(ancestry.HighestMarkedId);
        }
        else if (!string.Equals(ancestry.HighestMarkedId, state.Id, StringComparison.Ordinal))
        {
            throw new StoredClaimBlockedByCancelException(ancestry.HighestMarkedId);
        }

        var cancelled = await CancelPersonTreeAsync(
            client, state, PersonCancelEndingFor(state, ancestry),
            new HashSet<string>(StringComparer.Ordinal) { state.Id },
            forceCancelOnSubtaskClaimFailure: false, ct).ConfigureAwait(false);
        if (!cancelled.Ok) return MapCancelError(cancelled);
        await ResendEndEventsAsync(cancelled.Value!, ct).ConfigureAwait(false);
        return answerAsFinishedConflict
            ? BrainCellResult<InternalCellDirectiveResponse>.Fail(409, "instance_finished")
            : await RespondAsync(client, cancelled.Value!, ct).ConfigureAwait(false);
    }

    /// <summary>Dedicated helper for <see cref="EndDisputesAsync"/> ending a child subtree as <see cref="Ending.ClientUnsupported"/> (uses <see cref="PropEndingReason"/>, never person cancel).</summary>
    private async Task EndClientUnsupportedChildByIdAsync(WorkflowState parent, string childId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(childId)) return;
        await WithInstanceLockAsync(childId, ct, async () =>
        {
            var loaded = await LoadOwnedChildLockedAsync(parent, childId, "cancel", checkReadability: false, ct, skipEngineCheckIfFinished: true).ConfigureAwait(false);
            if (loaded.Outcome == ChildLoadOutcome.NeedsNewerCell)
                throw new CancelSubtreeFailedException(BrainCellResult<InternalCellDirectiveResponse>.NeedsNewerCell(loaded.RequiresEngine!.Value));
            if (loaded.Outcome == ChildLoadOutcome.Unavailable)
                throw new CancelSubtreeFailedException(BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "instance_unavailable"));
            if (loaded.Outcome != ChildLoadOutcome.Ready || (loaded.State!.Status == WorkflowStatus.Finished && !IsHalfCancelled(loaded.State)))
                return;

            var held = new HashSet<string>(StringComparer.Ordinal) { parent.Id, childId };
            var res = await WithTreeLockedAsync(new[] { loaded.State }, held, includeHalfCancelled: true, ct, async _ =>
            {
                var nodes = new List<(IWorkflowClient Client, WorkflowState State)> { (loaded.Client!, loaded.State) };
                var visited = new HashSet<string>(StringComparer.Ordinal) { loaded.State.Id };
                var frontier = new Queue<WorkflowState>();
                frontier.Enqueue(loaded.State);
                while (frontier.Count > 0)
                {
                    var cur = frontier.Dequeue();
                    foreach (var ch in (await ChildrenOfAsync(new[] { cur.Id }, ct).ConfigureAwait(false)).OrderBy(c => c.Id, StringComparer.Ordinal))
                    {
                        if (ch.WorkflowState is null || !IsOwnedChildOf(ch, cur) || !visited.Add(ch.Id)) continue;
                        if (ch.Status == WorkflowStatus.Finished && !IsHalfCancelled(ch.WorkflowState))
                        {
                            frontier.Enqueue(ch.WorkflowState);
                            continue;
                        }
                        var sub = await LoadOwnedChildLockedAsync(cur, ch.Id, "cancel", checkReadability: false, ct, skipEngineCheckIfFinished: true).ConfigureAwait(false);
                        if (sub.Outcome == ChildLoadOutcome.NeedsNewerCell) return BrainCellResult<WorkflowState>.NeedsNewerCell(sub.RequiresEngine!.Value);
                        if (sub.Outcome == ChildLoadOutcome.Unavailable) return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                        if (sub.Outcome == ChildLoadOutcome.Ready)
                        {
                            frontier.Enqueue(sub.State!);
                            if (sub.State!.Status != WorkflowStatus.Finished || IsHalfCancelled(sub.State))
                                nodes.Add((sub.Client!, sub.State));
                        }
                    }
                }
                for (var i = nodes.Count - 1; i >= 0; i--)
                {
                    var (nc, ns) = nodes[i];
                    var half = IsHalfCancelled(ns);
                    if (ns.Status == WorkflowStatus.Finished && !half) continue;
                    await EndAndMarkAsync(nc, DirectiveOf(ns)?.StageId ?? "done", alreadyCancelled: half, Ending.ClientUnsupported, ct, currentState: ns).ConfigureAwait(false);
                }
                return BrainCellResult<WorkflowState>.Success(await loaded.Client!.ExportStateAsync(ct).ConfigureAwait(false));
            }).ConfigureAwait(false);
            if (!res.Ok)
                throw new CancelSubtreeFailedException(MapCancelError(res));
        }).ConfigureAwait(false);
    }

    private bool IsOwnedBySameOwner(WorkflowInstance child, WorkflowState ownerState, string expectedParentId)
        => child.WorkflowState is not null
           && string.Equals(child.ParentWorkflowInstanceId, expectedParentId, StringComparison.Ordinal)
           && string.Equals(PropString(child.WorkflowState, PropParentInstance), expectedParentId, StringComparison.Ordinal)
           && string.Equals(PropString(child.WorkflowState, PropPool), PropString(ownerState, PropPool), StringComparison.Ordinal)
           && string.Equals(PropString(child.WorkflowState, PropTenant), PropString(ownerState, PropTenant), StringComparison.Ordinal)
           && string.Equals(PropString(child.WorkflowState, PropSeat) ?? string.Empty, PropString(ownerState, PropSeat) ?? string.Empty, StringComparison.Ordinal);

    private async Task<List<(string Id, WorkflowInstance? Instance, string? ReadError)>> LoadDirectChildrenResilientAsync(
        IReadOnlyCollection<string> parentIds, CancellationToken ct)
    {
        var idsList = parentIds.ToList();
        try
        {
            var found = await _instances.FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = idsList }, ct).ConfigureAwait(false);
            return found.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => (c.Id, (WorkflowInstance?)c, (string?)null)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not RunClaimLostException)
        {
            var summaries = await _instances.SummarizeManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = idsList }, ct).ConfigureAwait(false);
            var results = new List<(string, WorkflowInstance?, string?)>();
            foreach (var s in summaries.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                try
                {
                    var one = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = s.Id }, ct).ConfigureAwait(false)).FirstOrDefault();
                    results.Add((s.Id, one, null));
                }
                catch (Exception oneEx) when (oneEx is not OperationCanceledException && oneEx is not RunClaimLostException)
                {
                    results.Add((s.Id, null, oneEx.GetType().Name));
                }
            }
            return results;
        }
    }

    /// <summary>
    /// Acquires locks on every unfinished owned descendant below <paramref name="parentIds"/> (walking
    /// through cleanly finished, unreadable, or unverifiable intermediates via stored parent links
    /// without locking or modifying unreadable/unverifiable/finished intermediates).
    /// </summary>
    private async Task<TResult> WithPersonCancelTreeLockedAsync<TResult>(
        WorkflowState ownerState, IReadOnlyList<string> parentIds, HashSet<string> held, HashSet<string> visited,
        CancellationToken ct, Func<IReadOnlySet<string>, Task<TResult>> action)
    {
        var entries = await LoadDirectChildrenResilientAsync(parentIds, ct).ConfigureAwait(false);
        var nextParentIds = new List<string>();
        var toLock = new List<string>();
        foreach (var (id, inst, readError) in entries)
        {
            if (!visited.Add(id)) continue;
            nextParentIds.Add(id);
            if (readError is not null || inst?.WorkflowState is null)
                continue;
            var expectedParent = inst.ParentWorkflowInstanceId ?? string.Empty;
            if (!IsOwnedBySameOwner(inst, ownerState, expectedParent))
                continue;
            if ((inst.Status != WorkflowStatus.Finished || IsHalfCancelled(inst.WorkflowState)) && !held.Contains(id))
                toLock.Add(id);
        }
        if (nextParentIds.Count == 0)
            return await action(held).ConfigureAwait(false);

        return await LockFromAsync(0).ConfigureAwait(false);

        Task<TResult> LockFromAsync(int next)
        {
            if (next == toLock.Count) return WithPersonCancelTreeLockedAsync(ownerState, nextParentIds, held, visited, ct, action);
            return WithInstanceLockAsync(toLock[next], ct, () =>
            {
                held.Add(toLock[next]);
                return LockFromAsync(next + 1);
            });
        }
    }

    /// <summary>Cancels any live owned descendants below an already-finished root without modifying the root.</summary>
    private async Task<BrainCellResult<WorkflowState>> CancelLiveDescendantsBelowFinishedRootAsync(
        WorkflowState rootState, IReadOnlySet<string> alreadyHeld, bool forceCancelOnSubtaskClaimFailure, CancellationToken ct)
    {
        var held = new HashSet<string>(alreadyHeld, StringComparer.Ordinal) { rootState.Id };
        return await WithPersonCancelTreeLockedAsync(
            rootState, new[] { rootState.Id }, held, new HashSet<string>(StringComparer.Ordinal) { rootState.Id }, ct,
            async lockedHeld => await CancelPersonSubtreeUnderLocksAsync(
                rootClient: null, rootState, rootEnding: Ending.Cancelled, includeRoot: false,
                lockedHeld, forceCancelOnSubtaskClaimFailure, ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Separate person-cancel path: produces only <see cref="Ending.Cancelled"/> /
    /// <see cref="Ending.ParentCancelled"/>, uses only <see cref="PropCancelRequested"/>, walks
    /// through finished/unreadable/unverifiable intermediates without modifying them, and drains
    /// accepted subtask inputs under lock before cancelling subtasks.
    /// </summary>
    private async Task<BrainCellResult<WorkflowState>> CancelPersonTreeAsync(
        IWorkflowClient rootClient, WorkflowState rootState, Ending rootEnding, IReadOnlySet<string> alreadyHeld,
        bool forceCancelOnSubtaskClaimFailure, CancellationToken ct)
    {
        var held = new HashSet<string>(alreadyHeld, StringComparer.Ordinal) { rootState.Id };
        return await WithPersonCancelTreeLockedAsync(
            rootState, new[] { rootState.Id }, held, new HashSet<string>(StringComparer.Ordinal) { rootState.Id }, ct,
            async lockedHeld => await CancelPersonSubtreeUnderLocksAsync(
                rootClient, rootState, rootEnding, includeRoot: true,
                lockedHeld, forceCancelOnSubtaskClaimFailure, ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private async Task<BrainCellResult<WorkflowState>> CancelPersonSubtreeUnderLocksAsync(
        IWorkflowClient? rootClient, WorkflowState rootState, Ending rootEnding, bool includeRoot,
        IReadOnlySet<string> held, bool forceCancelOnSubtaskClaimFailure, CancellationToken ct)
    {
        var nodes = new List<(IWorkflowClient? Client, WorkflowState State, Ending Ending, bool IsRoot)>();
        if (includeRoot)
            nodes.Add((rootClient, rootState, rootEnding, true));

        var visited = new HashSet<string>(StringComparer.Ordinal) { rootState.Id };
        var frontier = new Queue<string>();
        frontier.Enqueue(rootState.Id);

        while (frontier.Count > 0)
        {
            var parentId = frontier.Dequeue();
            var entries = await LoadDirectChildrenResilientAsync(new[] { parentId }, ct).ConfigureAwait(false);
            foreach (var (childId, child, readError) in entries)
            {
                if (!visited.Add(childId)) continue;
                if (readError is not null || child?.WorkflowState is null)
                {
                    _logger.LogWarning(
                        "Brain cell person cancel skipped unreadable intermediate instance {InstanceId} ({ErrorType}); continuing below it.",
                        childId, readError ?? "NullWorkflowState");
                    frontier.Enqueue(childId);
                    continue;
                }
                if (!IsOwnedBySameOwner(child, rootState, parentId))
                {
                    _logger.LogWarning(
                        "Brain cell person cancel skipped unverifiable intermediate instance {InstanceId} (OwnerOrLinkMismatch); continuing below it.",
                        childId);
                    frontier.Enqueue(childId);
                    continue;
                }
                if (child.Status == WorkflowStatus.Finished && !IsHalfCancelled(child.WorkflowState))
                {
                    frontier.Enqueue(childId);
                    continue;
                }

                // Re-read under held lock and verify engine compatibility + same verified owner.
                WorkflowInstance? reRead;
                try
                {
                    reRead = (await _instances.FindManyAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false)).FirstOrDefault();
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not RunClaimLostException)
                {
                    _logger.LogWarning(
                        "Brain cell person cancel skipped unreadable locked descendant {InstanceId} ({ErrorType}); continuing below it.",
                        childId, ex.GetType().Name);
                    frontier.Enqueue(childId);
                    continue;
                }
                if (reRead?.WorkflowState is null || !IsOwnedBySameOwner(reRead, rootState, parentId))
                {
                    _logger.LogWarning("Brain cell person cancel skipped unverifiable locked descendant {InstanceId}.", childId);
                    frontier.Enqueue(childId);
                    continue;
                }
                if (NeedsNewerCell(reRead.WorkflowState) is { } tooOld)
                    return BrainCellResult<WorkflowState>.NeedsNewerCell(tooOld.RequiredEngine!.Value);

                var childClient = await _runtime.CreateClientAsync(childId, ct).ConfigureAwait(false);
                var childState = await childClient.ExportStateAsync(ct).ConfigureAwait(false);
                frontier.Enqueue(childId);
                if (childState.Status != WorkflowStatus.Finished || IsHalfCancelled(childState))
                    nodes.Add((childClient, childState, Ending.ParentCancelled, false));
            }
        }

        // First durable write on root: ONLY PropCancelRequested (person cancel).
        if (includeRoot && !IsHalfCancelled(nodes[0].State) && string.IsNullOrEmpty(PropString(nodes[0].State, PropCancelRequested)))
        {
            var (markedRoot, marked) = await TrySaveCancelRequestedMarkAsync(rootClient!, nodes[0].State, rootEnding.PendingCode, ct).ConfigureAwait(false);
            if (!marked) return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
            nodes[0] = (rootClient, markedRoot, rootEnding, true);
        }

        // Root preserves accepted action outcomes without advancing Elsa.
        if (includeRoot && nodes[0].State.Status != WorkflowStatus.Finished)
        {
            var (updatedRoot, saved) = await RecordPendingActionBeforeCancelAsync(rootClient!, nodes[0].State, ct).ConfigureAwait(false);
            if (!saved) return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
            nodes[0] = (rootClient, updatedRoot, rootEnding, true);
        }

        // For every subtask with an accepted, stored, unprocessed input, process it first under lock.
        var skipCancelIds = new HashSet<string>(StringComparer.Ordinal);
        var unissuedNextStepIds = new HashSet<string>(StringComparer.Ordinal);
        var newlySpawnedToCancel = new List<WorkflowState>();
        var anySubtaskClaimFailed = false;

        for (var i = 0; i < nodes.Count; i++)
        {
            var (nodeClient, nodeState, _, isRoot) = nodes[i];
            if (isRoot || nodeClient is null || nodeState.Status == WorkflowStatus.Finished) continue;

            if (!StoredClaimFinisher.HasPending(nodeState.Id))
                continue;

            // Check syntactic parseability first: unparseable JSON cannot hold a recoverable result.
            var lease = WorkflowRunClaimContext.CurrentLeaseFor(nodeState.Id);
            var unparseable = false;
            try
            {
                if (lease?.PreviousClaimedInputJson is { Length: > 0 } rawJson)
                    _ = ClaimInputCodec.Deserialize(rawJson);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(
                    "Brain cell person cancel skipped unparseable stored input for subtask {InstanceId} ({ErrorType}); cancelling subtask.",
                    nodeState.Id, ex.GetType().Name);
                unparseable = true;
            }
            if (unparseable) continue;

            try
            {
                var (afterClaim, finishedClaim) = await StoredClaimFinisher.FinishIfPendingAsync(
                    nodeClient, nodeState, _bookmarks, _instances, ct, bypassAncestryCheck: true).ConfigureAwait(false);
                if (finishedClaim is not null)
                {
                    nodes[i] = (nodeClient, afterClaim, nodes[i].Ending, false);
                    if (afterClaim.Status == WorkflowStatus.Finished)
                    {
                        // Subtask finished cleanly from its accepted input: preserve its own outcome and result!
                        skipCancelIds.Add(afterClaim.Id);
                        newlySpawnedToCancel.Add(afterClaim);
                    }
                    else
                    {
                        // Subtask moved on to a new step (never handed to a client): exclude from OpenActions and cancel any newly spawned children!
                        unissuedNextStepIds.Add(afterClaim.Id);
                        newlySpawnedToCancel.Add(afterClaim);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not RunClaimLostException)
            {
                if (forceCancelOnSubtaskClaimFailure)
                {
                    _logger.LogWarning(
                        "Brain cell person cancel forced cancel of subtask {InstanceId} after repeated stored-input failure ({ErrorType}); recording known actions.",
                        nodeState.Id, ex.GetType().Name);
                    var (updated, saved) = await RecordPendingActionBeforeCancelAsync(nodeClient, nodeState, ct).ConfigureAwait(false);
                    if (!saved) return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");
                    nodes[i] = (nodeClient, updated, nodes[i].Ending, false);
                }
                else
                {
                    _logger.LogWarning(
                        "Brain cell person cancel left subtask {InstanceId} open after stored-input processing failed ({ErrorType}); will retry.",
                        nodeState.Id, ex.GetType().Name);
                    skipCancelIds.Add(nodeState.Id);
                    anySubtaskClaimFailed = true;
                }
            }
        }

        // Cancel any brand-new subtasks spawned while draining accepted subtask inputs (no newly started subtask may stay alive!).
        foreach (var spawnedParent in newlySpawnedToCancel)
        {
            var spawnedHeld = new HashSet<string>(held, StringComparer.Ordinal);
            var spawnedVisited = new HashSet<string>(visited, StringComparer.Ordinal);
            var subRes = await WithPersonCancelTreeLockedAsync(
                rootState, new[] { spawnedParent.Id }, spawnedHeld, spawnedVisited, ct,
                async subHeld => await CancelPersonSubtreeUnderLocksAsync(
                    rootClient: null, rootState: spawnedParent, rootEnding: Ending.ParentCancelled, includeRoot: false,
                    subHeld, forceCancelOnSubtaskClaimFailure, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (!subRes.Ok) return subRes;
        }

        // Cancel remaining live nodes bottom-up. If a subtask's accepted input failed processing,
        // cancel the rest of the tree but keep that subtask and the root open with the cancel marker.
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            var (nodeClient, nodeState, nodeEnding, isRoot) = nodes[i];
            if (nodeClient is null) continue;
            if (isRoot && anySubtaskClaimFailed) continue;
            if (skipCancelIds.Contains(nodeState.Id)) continue;
            var half = IsHalfCancelled(nodeState);
            if (nodeState.Status == WorkflowStatus.Finished && !half) continue;
            await EndAndMarkAsync(
                nodeClient, DirectiveOf(nodeState)?.StageId ?? "done",
                alreadyCancelled: half, nodeEnding, ct, currentState: nodeState,
                ignoreOwnStepOpenActions: unissuedNextStepIds.Contains(nodeState.Id)).ConfigureAwait(false);
        }

        if (anySubtaskClaimFailed)
            return BrainCellResult<WorkflowState>.Fail(503, "instance_unavailable");

        return BrainCellResult<WorkflowState>.Success(
            includeRoot && rootClient is not null
                ? await rootClient.ExportStateAsync(ct).ConfigureAwait(false)
                : rootState);
    }

    private static readonly TimeSpan[] CancelSaveRetryDelays = { TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150) };

    private async Task<(WorkflowState State, bool Saved)> TrySaveCancelRequestedMarkAsync(
        IWorkflowClient client, WorkflowState state, string reason, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= CancelSaveRetryDelays.Length; attempt++)
        {
            if (attempt > 0) await Task.Delay(CancelSaveRetryDelays[attempt - 1], ct).ConfigureAwait(false);
            var current = attempt == 0 ? state : await client.ExportStateAsync(ct).ConfigureAwait(false);
            if (current.Status == WorkflowStatus.Finished || !string.IsNullOrEmpty(PropString(current, PropCancelRequested)))
                return (current, true);
            current.Properties[PropCancelRequested] = reason;
            try
            {
                await client.ImportStateAsync(current, ct).ConfigureAwait(false);
                return (current, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not RunClaimLostException)
            {
                current.Properties.Remove(PropCancelRequested);
                if (attempt == CancelSaveRetryDelays.Length)
                    _logger.LogWarning("Brain cell could not persist cancel mark for {InstanceId} ({Error}); returning 503", state.Id, ex.GetType().Name);
            }
        }
        return (state, false);
    }

    private async Task<(WorkflowState State, bool Saved)> RecordPendingActionBeforeCancelAsync(
        IWorkflowClient client, WorkflowState state, CancellationToken ct)
    {
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(state.Id);
        if (lease is not { PreviousClaimedBookmarkId: { Length: > 0 } claimedBm, PreviousClaimedInputJson: { Length: > 0 } storedJson }
            || state.Status == WorkflowStatus.Finished
            || !state.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal))
            || DirectiveOf(state) is not { Kind: DesktopDirectiveKinds.Execute, BookmarkId: var dirBm, StepJson: { } stepJson } directive
            || !string.Equals(dirBm, claimedBm, StringComparison.Ordinal))
            return (state, true);

        IReadOnlyList<WaitForDesktopStepActivity.AttributedActionOutcome> attributed;
        try
        {
            var storedInput = ClaimInputCodec.Deserialize(storedJson);
            if ((storedInput.TryGetValue(DesktopStepMailbox.InputStepExpired, out var exp) && string.Equals(exp?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                || !storedInput.TryGetValue(DesktopStepMailbox.InputReceipt, out var rawReceipt)
                || rawReceipt?.ToString() is not { Length: > 0 } receiptJson)
                return (state, true);
            using (var doc = JsonDocument.Parse(receiptJson))
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return (state, true);
            var routedOutcome = WaitForDesktopStepActivity.OutcomeForReceipt(receiptJson, WaitForDesktopStepActivity.RequiredFlagsFor(stepJson, state.DefinitionId));
            var requestsActionOutcome = PropString(state, DesktopStepMailbox.StepRequestsActionOutcomeProperty) is { } requestedBy
                && string.Equals(requestedBy, directive.StageId, StringComparison.Ordinal);
            attributed = WaitForDesktopStepActivity.AttributeActionOutcomes(
                receiptJson, routedOutcome, stepJson, state.DefinitionId, directive.StageId, requestsActionOutcome);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("Brain cell skipped malformed stored claim for instance {InstanceId} before cancel ({Error})", state.Id, ex.GetType().Name);
            return (state, true);
        }
        if (attributed.Count == 0) return (state, true);

        for (var attempt = 0; attempt <= CancelSaveRetryDelays.Length; attempt++)
        {
            if (attempt > 0) await Task.Delay(CancelSaveRetryDelays[attempt - 1], ct).ConfigureAwait(false);
            try
            {
                var current = attempt == 0 ? state : await client.ExportStateAsync(ct).ConfigureAwait(false);
                if (current.Status == WorkflowStatus.Finished || !current.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal)))
                    return (current, true);

                var removed = current.Bookmarks.Where(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal)).ToList();
                var priorProps = new Dictionary<string, object>(current.Properties, StringComparer.Ordinal);
                try
                {
                    foreach (var bm in removed) current.Bookmarks.Remove(bm);
                    var atMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                    var indices = new List<int>();
                    foreach (var item in attributed)
                    {
                        DesktopEventLedger.AppendTo(current.Properties, new DesktopRunEvent
                        {
                            AtMs = atMs, Kind = DesktopRunEventKinds.ActionOutcome, StageId = directive.StageId,
                            ActionKey = item.ActionKey, ActionOutcome = item.ActionOutcome, ReasonCode = item.ReasonCode,
                        }, _logger, current.Id);
                        if (item.CallIndex >= 0 && !indices.Contains(item.CallIndex)) indices.Add(item.CallIndex);
                    }
                    if (indices.Count > 0)
                        current.Properties[PropClaimActionRecorded] = $"{claimedBm}|{string.Join(",", indices.Select(i => i.ToString(CultureInfo.InvariantCulture)))}";
                    await client.ImportStateAsync(current, ct).ConfigureAwait(false);
                    if (_runClaimFence is InMemoryRunClaimFence)
                        await _runClaimFence.ClearBookmarkClaimAsync(current.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
                    return (current, true);
                }
                catch
                {
                    foreach (var bm in removed) current.Bookmarks.Add(bm);
                    current.Properties = priorProps;
                    throw;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not RunClaimLostException and not JsonException)
            {
                if (attempt == CancelSaveRetryDelays.Length)
                    _logger.LogWarning("Brain cell could not persist accepted action record for {InstanceId} before cancel ({Error}); returning 503", state.Id, ex.GetType().Name);
            }
        }
        return (state, false);
    }

    private async Task<(int Status, string Code)?> FinishStoredClaimsBelowAsync(
        WorkflowState root, IReadOnlySet<string> held, CancellationToken ct)
    {
        if (held.Count == 0) return null;
        var parents = new Dictionary<string, WorkflowState>(StringComparer.Ordinal) { [root.Id] = root };
        var frontier = new List<string> { root.Id };
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        while (frontier.Count > 0)
        {
            var children = await ChildrenOfAsync(frontier, ct).ConfigureAwait(false);
            var next = new List<string>();
            foreach (var child in children.OrderBy(c => c.Id, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(child.ParentWorkflowInstanceId)
                    || !parents.TryGetValue(child.ParentWorkflowInstanceId, out var ownerParent)
                    || child.WorkflowState is null
                    || !visited.Add(child.Id))
                    continue;

                if (!held.Contains(child.Id))
                {
                    // Walk through cleanly finished owned children so locked grandchildren below them are reached.
                    if (IsOwnedChildOf(child, ownerParent) && child.Status == WorkflowStatus.Finished && !IsHalfCancelled(child.WorkflowState))
                    {
                        parents[child.Id] = child.WorkflowState;
                        next.Add(child.Id);
                    }
                    continue;
                }

                var loaded = await LoadOwnedChildLockedAsync(ownerParent, child.Id, "respond", checkReadability: true, ct, skipEngineCheckIfFinished: true)
                    .ConfigureAwait(false);
                if (loaded.Outcome == ChildLoadOutcome.Unavailable)
                    return (503, "instance_unavailable");
                if (loaded.Outcome == ChildLoadOutcome.NeedsNewerCell)
                    return (409, "needs_newer_cell");
                if (loaded.Outcome == ChildLoadOutcome.Unreadable)
                    return (422, "run_unreadable");
                if (loaded.Outcome != ChildLoadOutcome.Ready)
                    continue;

                var childClient = loaded.Client!;
                var childState = loaded.State!;
                var childAncestry = await InspectAncestryAsync(_instances, childState, ct).ConfigureAwait(false);
                if (childAncestry.Outcome is AncestryOutcome.Unresolved or AncestryOutcome.MissingParent)
                    return (503, "instance_unavailable");
                if (childAncestry.Outcome == AncestryOutcome.CancelRequested)
                {
                    if (!string.Equals(childAncestry.HighestMarkedId, child.Id, StringComparison.Ordinal))
                        return (503, "instance_unavailable");
                    var cancelled = await CancelPersonTreeAsync(childClient, childState, PersonCancelEndingFor(childState, childAncestry), held, forceCancelOnSubtaskClaimFailure: false, ct).ConfigureAwait(false);
                    if (!cancelled.Ok)
                        return cancelled.RequiredEngine is not null
                            ? (409, "needs_newer_cell")
                            : (cancelled.StatusCode, cancelled.Error!);
                    childState = cancelled.Value!;
                    parents[child.Id] = childState;
                    continue;
                }
                if (IsPendingHalfEndedRecord(childState))
                {
                    childState = await WriteMissingEndingRecordLockedAsync(childClient, childState, ct).ConfigureAwait(false);
                    parents[child.Id] = childState;
                    continue;
                }
                else if (StoredClaimFinisher.HasPending(child.Id) && childState.Status != WorkflowStatus.Finished)
                {
                    try
                    {
                        (childState, _) = await FinishStoredClaimAsync(childClient, childState, ct).ConfigureAwait(false);
                    }
                    catch (StoredClaimBlockedByCancelException)
                    {
                        return (503, "instance_unavailable");
                    }
                }

                parents[child.Id] = childState;
                next.Add(child.Id);
            }
            frontier = next;
        }
        return null;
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

        var after = await client.ExportStateAsync(ct).ConfigureAwait(false);
        // Any stale PropEndingReason left over before normal workflow progress is cleared once progress commits.
        if (after.Status != WorkflowStatus.Finished && after.Properties.Remove(PropEndingReason))
            await client.ImportStateAsync(after, ct).ConfigureAwait(false);

        if (_runClaimFence is InMemoryRunClaimFence && activeLease is not null)
        {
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
        // Whether this flow or a flow it starts lands code in the repository.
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
    private UnreadableReason? UnreadablePending(WorkflowState state, string request, bool omitIds = false)
    {
        if (state.Status == WorkflowStatus.Finished) return null;
        var stored = Prop(state, DesktopStepMailbox.DirectiveProperty);
        // The mailbox reads leniently and answers null for JSON it cannot read.
        if (DesktopStepMailbox.Read(stored) is not { } directive)
            return string.IsNullOrWhiteSpace(DesktopStepMailbox.ExtractString(stored)) ? null : Unreadable(state, request, typeof(JsonException), omitIds);
        try
        {
            if (directive is { Kind: DesktopDirectiveKinds.Execute, StepJson: { } stepJson }) _ = DecodeStep(state, stepJson);
            else if (directive is { Kind: DesktopDirectiveKinds.AwaitHuman, WaitId: not null }) _ = AwaitHumanOf(state, directive);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unreadable(state, request, ex.GetType(), omitIds);
        }
    }

    /// <summary>Logs a run whose step or wait cannot be read; child loads log operation and error type only.</summary>
    private UnreadableReason Unreadable(WorkflowState state, string request, Type error, bool omitIds = false)
    {
        if (omitIds)
        {
            _logger.LogWarning(
                "Brain cell cannot read pending step or wait on {Operation} ({ErrorType})",
                request, error.Name);
        }
        else
        {
            _logger.LogWarning(
                "Brain cell cannot read what run {RunId} (instance {InstanceId}) waits for ({Error}) on {Request}",
                PropString(state, PropRunId) ?? state.CorrelationId, state.Id, error.Name, request);
        }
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
        return candidates.FirstOrDefault(i =>
            string.IsNullOrEmpty(i.ParentWorkflowInstanceId)
            && string.Equals(PropString(i.WorkflowState, PropTenant), tenantId, StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropPool), _options.Pool.ToWire(), StringComparison.Ordinal)
            && string.Equals(PropString(i.WorkflowState, PropRunId), runId, StringComparison.Ordinal));
    }

    private static object? Prop(WorkflowState state, string key)
        => state.Properties.TryGetValue(key, out var v) ? v : null;

    internal static string? PropString(WorkflowState state, string key) => Prop(state, key) switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement => null,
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
