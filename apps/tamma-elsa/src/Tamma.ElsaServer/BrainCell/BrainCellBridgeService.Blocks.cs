using System.Text.Json;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The four messages of a run in the form <c>blocks.v1</c>. Such a run stands in tables of its own (<see cref="IBlockTables"/>) and is no
/// workflow instance; what is stored and a message give the answer (<see cref="BlockServer"/>). A run keeps the way it was started: a
/// message of the other way is refused with <c>other_way</c>. Who asks and whether they pay is read from the request and handed on, never
/// kept here.
/// </summary>
public sealed partial class ElsaBrainCellBridgeService
{
    private readonly IBlockTables? _blockTables;

    /// <summary>The one who asks, as a run names its person.</summary>
    internal static string PersonOf(InternalCaller caller) => BlockJson.Said(new List<object?> { caller.TenantId, caller.SeatId });

    // ── The four messages ───────────────────────────────────────────────

    // One lock for one run id, whoever sends it: a run id belongs to one person.
    // The other start's lock too, so the same id can never begin both ways at once. Always in this order and on one connection, so
    // however many begin at once, none waits for a connection that another one holds.
    // After a while a start here gives up and saves nothing, so none is under way longer than the pause of a flow that opens.
    public async Task<BrainCellResult<BlockRunResponse>> StartRunAsync(BlockStartRequest request, CancellationToken ct)
    {
        using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        soon.CancelAfter(_options.BlockStartWithin);
        return await ClearlyAsync("start", request, ct, () => StartRunSoonAsync(request, soon.Token)).ConfigureAwait(false);
    }

    private Task<BlockReply> StartRunSoonAsync(BlockStartRequest request, CancellationToken ct)
        => WorkflowInstanceLock.RunAllAsync(_distributedLocks, _locks, [RunLockOf(request), $"tamma:brain-cell:start:{request.Caller.TenantId}:{request.RunId}"], _lockTimeout, ct, async () =>
        {
            var other = await OtherWayAsync(request, ct).ConfigureAwait(false);
            var said = PublishedIn(_flowStore.Active, request.Flow, _options.BlocksPiece);
            var person = PersonOf(request.Caller);
            return await _blockTables!.WorkAsync(BlockReads.Start(request, person), Of(t => BlockServer.Start(t, new(person, request.Paid), request, said, _options.BlocksPiece, other)), ct).ConfigureAwait(false);
        });

    public Task<BrainCellResult<BlockRunResponse>> ReportAsync(BlockReportRequest request, CancellationToken ct)
        => ClearlyAsync("report", request, ct, () => WithRunLockAsync(request, ct, () => _blockTables!.WorkAsync(BlockReads.Report(request.RunId, request.Report),
            Of(t => BlockServer.Report(t, new(PersonOf(request.Caller), request.Paid), request.RunId, request.Report, _options.BlocksPiece)), ct)));

    public Task<BrainCellResult<BlockRunResponse>> WhereAsync(BlockRunRequest request, CancellationToken ct)
        => ClearlyAsync("where", request, ct, () => _blockTables!.WorkAsync(BlockReads.Run(request.RunId),
            Of(t => BlockServer.Where(t, new(PersonOf(request.Caller), false), request.RunId, _options.BlocksPiece)), ct));

    /// <summary>
    /// A person ends the run. That needs only the person, so also a damaged run can be ended. An ended run keeps its end; one that can't
    /// be shown becomes <c>cancelled</c>.
    /// </summary>
    public Task<BrainCellResult<BlockRunResponse>> EndAsync(BlockRunRequest request, CancellationToken ct)
        => ClearlyAsync("end", request, ct, () => WithRunLockAsync(request, ct, () => _blockTables!.WorkAsync(BlockReads.Run(request.RunId),
            Of(t => BlockServer.End(t, new(PersonOf(request.Caller), false), request.RunId)), ct)));

    private Task<BlockReply> WithRunLockAsync(BlockMessage request, CancellationToken ct, Func<Task<BlockReply>> answer)
        => WithLockAsync(RunLockOf(request), ct, answer);

    private static string RunLockOf(BlockMessage request) => $"tamma:brain-cell:run:{request.RunId}";

    private static Func<BlockStore, (BlockReply, BlockChange?)> Of(Func<BlockStore, BlockReply> answer) => t => answer(t) is var reply ? (reply, reply.Change) : default;

    /// <summary>
    /// An answer is given only when it is surely so. Whatever goes wrong on the way is none, and the app sends the same message again. Each
    /// message leaves one line: the run, where it is, and codes; nothing the app sent stands in it before it was checked, and never the state.
    /// </summary>
    private async Task<BrainCellResult<BlockRunResponse>> ClearlyAsync(string message, BlockMessage request, CancellationToken ct, Func<Task<BlockReply>> answer)
    {
        BlockReply reply;
        try
        {
            reply = request.Refused is { } code ? Refused(code)
                : _options.Pool != CellPool.Desktop || string.IsNullOrEmpty(request.Caller.TenantId) || string.IsNullOrEmpty(request.Caller.SeatId) ? Refused(BlockRefusals.UnknownRun)
                : !await HasTablesAsync(ct).ConfigureAwait(false) ? new BlockReply(Refused(BlockRefusals.Unavailable), Why: "no_tables")
                : await answer().ConfigureAwait(false);
            // Nobody has such a run here. It may be one of the caller's in the other form.
            if (reply.Answer.Error == BlockRefusals.UnknownRun && request is not BlockStartRequest && BlockWords.IsId(request.RunId) && await OtherWayAsync(request, ct).ConfigureAwait(false) is { } other) reply = Refused(other);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            reply = new BlockReply(Refused(BlockRefusals.Unavailable), Why: ex.GetType().Name);
        }
        if (reply.Answer.Value is { } at)
            _logger.LogInformation("Brain cell run {RunId}: {Message}, number {Number} result {Result}; {Flow}@{Version} is at block {Block} number {At}, ended {Ended} {Why}", at.RunId, message,
                (request as BlockReportRequest)?.Report.Number, reply.Result, at.Flow, at.Version, at.Block, at.Number, at.Ended, reply.Why);
        else
            _logger.Log(reply.Why is null or BlockServer.Opening ? LogLevel.Information : LogLevel.Error, "Brain cell run {RunId}: {Message} refused with {Status} {Code} {Why}", request.RunId, message, reply.Answer.StatusCode, reply.Answer.Error, reply.Why);
        return reply.Answer;
    }

    /// <summary>Also asked again here: another cell may have made the tables since, and then there may be runs.</summary>
    private async Task<bool> HasTablesAsync(CancellationToken ct)
    {
        if (_blockTables is null) return false;
        if (_blockTables.State != BlockTablesState.Ready) await _blockTables.EnsureAsync(ct).ConfigureAwait(false);
        return _blockTables.State == BlockTablesState.Ready;
    }

    private static BrainCellResult<BlockRunResponse> Refused(string code) => BrainCellResult<BlockRunResponse>.Fail(BlockRefusals.StatusOf(code), code);

    // ── The other form ──────────────────────────────────────────────────

    /// <summary>What the id says if a run in the other form has it: <c>other_way</c> for the caller's own, <c>unknown_run</c> for somebody else's. Null: none has it.</summary>
    private async Task<string?> OtherWayAsync(BlockMessage request, CancellationToken ct)
    {
        var there = (await _instances.FindManyAsync(new WorkflowInstanceFilter { CorrelationId = request.RunId }, ct).ConfigureAwait(false))
            .Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId) && IsRunOf(i.WorkflowState, _options.Pool)).ToList();
        return there.Count == 0 ? null : there.Any(i => IsOwnedBy(i.WorkflowState, request.Caller)) ? BlockRefusals.OtherWay : BlockRefusals.UnknownRun;
    }

    /// <summary>So long the other form's start waits for a look at tables of which nothing was ever seen here.</summary>
    private static readonly TimeSpan s_firstLook = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Why a run in the other form can't begin with this id: one in blocks has it. Asked under the start's lock. Without tables nothing is
    /// taken, and that is looked at anew each time, because another cell may have made them. While nobody can tell, the start is told to come
    /// again. Only where the form is switched off and the tables were never seen, a look that fails holds nobody up.
    /// </summary>
    private async Task<(int Status, string Code)?> TakenInBlocksAsync(InternalCaller caller, string runId, CancellationToken ct)
    {
        if (_blockTables is null || !BlockWords.IsId(runId)) return null;
        try
        {
            if (_blockTables.State != BlockTablesState.Ready)
            {
                var asBefore = _options.BlocksPiece == 0 && !_blockTables.Seen;
                using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (asBefore) soon.CancelAfter(s_firstLook);
                try { await _blockTables.EnsureAsync(soon.Token).ConfigureAwait(false); }
                catch (Exception) when (asBefore && !_blockTables.Seen && !ct.IsCancellationRequested) { return null; }
                if (_blockTables.State == BlockTablesState.Absent || _blockTables.State == BlockTablesState.Unclear && asBefore && !_blockTables.Seen) return null;
            }
            var seen = await _blockTables.LookAsync(BlockReads.Run(runId), t => BlockServer.AboutRun(t, runId, PersonOf(caller)), ct).ConfigureAwait(false);
            return seen.Free ? null : (409, seen.Person == PersonOf(caller) ? BlockRefusals.OtherWay : "run_id_conflict");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Brain cell begins no run {RunId}: whether a run in blocks has this id can't be told now ({Kind})", runId, ex.GetType().Name);
            return (503, BlockRefusals.Unavailable);
        }
    }

    // ── Flows ───────────────────────────────────────────────────────────

    /// <summary>
    /// What the signed store says a new run of this flow takes: the newest version that isn't withdrawn, or why there is none. A later thing
    /// is refused plainly; an older version is never taken instead of it.
    /// </summary>
    internal static BlockPublished PublishedIn(BrainFlowSet? flows, string flowId, int have)
    {
        static BlockPublished No(string? code) => new(null, null, code);
        if (flows is null) return No(BlockRefusals.Unavailable);
        var there = flows.Blocks.Where(f => f.FlowId == flowId).ToList();
        if (IsSwitchedOff(flows, flowId) && there.Count > 0) return No(BlockRefusals.NoBlockVersion);
        var lost = flows.Lost.Where(f => f.FlowId == flowId && (there.Count > 0 || f.IsBlocks)).ToList();
        // Only a clear answer lets the app begin the other way, so a file that is still missing is none.
        if (there.Count + lost.Count == 0) return No(flows.Complete || !flows.Index.FlowIds.Contains(flowId) ? BlockRefusals.NoBlockVersion : BlockRefusals.Unavailable);
        // Nobody can look into a version for a newer engine; it is of this form as the others are.
        var newest = there.Select(f => (f.Version, File: (BrainFlowFile?)f, No: (string?)null))
            .Concat(lost.Select(f => (f.Version, File: (BrainFlowFile?)null, No: f.IsMissing ? BlockRefusals.Unavailable : null)))
            .Concat(flows.NeedNewerEngine.Where(e => e.FlowId == flowId).Select(e => (e.Version, File: (BrainFlowFile?)null, No: (string?)BlockRefusals.NotBuiltYet)))
            .Where(f => !flows.Index.IsWithdrawn(flowId, f.Version)).OrderByDescending(f => f.Version).Take(1).ToList();
        if (newest.Count == 0) return No(BlockRefusals.Withdrawn);
        if (newest[0].File is not { } file) return No(newest[0].No);
        var stored = BlockDefinition.Read(file.BlocksJson!);
        return stored.Flow is not { } flow ? No(null) : flow.Unfit(have) is { } unfit ? No(unfit) : new(file.Version.ToString(), stored.Hash, null);
    }

    /// <summary>
    /// For the list of flows. If nobody can look into the tables, or they aren't there, both are null and not empty: that nobody can tell is
    /// not that there is none. With the form switched off there is none of it here. The other flows are listed as they are.
    /// </summary>
    private async Task<(List<BlockFlowEntry>? Flows, List<WithdrawnFlowVersion>? Withdrawn)> BlockFlowsInAsync(BrainFlowSet flows, CancellationToken ct)
    {
        var off = flows.Index.Withdrawn.Select(w => new BlockKey(w.FlowId, w.Version.ToString())).ToList();
        try
        {
            if (await HasTablesAsync(ct).ConfigureAwait(false))
                return await _blockTables!.LookAsync(BlockReads.Flows, t => BlockServer.Catalog(t, id => PublishedIn(flows, id, _options.BlocksPiece), off, _options.BlocksPiece), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Brain cell lists no flows in blocks: {Kind}", ex.GetType().Name);
        }
        return _options.BlocksPiece > 0 ? (null, null) : ([], off.Select(k => new WithdrawnFlowVersion(k.Flow, k.Version)).ToList());
    }

    // ── The list of open runs ───────────────────────────────────────────

    /// <summary>The caller's open runs in this form, on whatever computer they were started; or why there is no list.</summary>
    private async Task<(List<OpenBlockRun> Runs, bool More, BrainCellResult<ActiveRunsResponse>? No)> OpenBlockRunsAsync(InternalCaller caller, string computer, CancellationToken ct)
    {
        var none = new List<OpenBlockRun>();
        // Without a seat it is nobody's list.
        if (string.IsNullOrEmpty(caller.TenantId) || string.IsNullOrEmpty(caller.SeatId) || _blockTables is null) return (none, false, null);
        try
        {
            if (!await HasTablesAsync(ct).ConfigureAwait(false))
                return (none, false, _blockTables.State == BlockTablesState.Absent ? null : BrainCellResult<ActiveRunsResponse>.Fail(503, BlockRefusals.Unavailable));
            var person = PersonOf(caller);
            var list = await _blockTables.LookAsync(BlockReads.List(person), t => BlockServer.Active(t, person, computer), ct).ConfigureAwait(false);
            if (list is not var (runs, more))
            {
                _logger.LogError("Brain cell cannot list the open runs of a person who is named at a run together with somebody else");
                return (none, false, BrainCellResult<ActiveRunsResponse>.Unreadable());
            }
            foreach (var run in runs.Where(r => r.Flow is null)) _logger.LogError("Brain cell cannot read run {RunId}; its person can still end it", run.RunId);
            return (runs, more, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Brain cell cannot list the open runs in blocks: {Kind}", ex.GetType().Name);
            return (none, false, BrainCellResult<ActiveRunsResponse>.Fail(503, BlockRefusals.Unavailable));
        }
    }
}
