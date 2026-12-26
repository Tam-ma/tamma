using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Exported static graph of a declarative catalog flow, derived by driving <see cref="CatalogFlowPolicy"/> itself.</summary>
public sealed record CatalogFlowGraph
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; init; } = 1;
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    [JsonPropertyName("uses_routes")] public bool UsesRoutes { get; init; }

    /// <summary>Short scope note so consumers know runtime pauses from the step itself are outside this static list.</summary>
    [JsonPropertyName("note")] public required string Note { get; init; }

    [JsonPropertyName("start_stages")] public required IReadOnlyList<string> StartStages { get; init; }
    [JsonPropertyName("stages")] public required IReadOnlyList<CatalogGraphStage> Stages { get; init; }
    [JsonPropertyName("ends")] public required IReadOnlyList<CatalogGraphEnd> Ends { get; init; }
    [JsonPropertyName("routes")] public required IReadOnlyList<CatalogGraphRoute> Routes { get; init; }
}

public sealed record CatalogGraphStage
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("role")] public required string Role { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    [JsonPropertyName("only_on_fail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnlyOnFail { get; init; }

    [JsonPropertyName("finally")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Finally { get; init; }

    [JsonPropertyName("read_only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadOnly { get; init; }

    [JsonPropertyName("human_approval_action")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HumanApprovalAction { get; init; }

    [JsonPropertyName("timeout")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Timeout { get; init; }

    [JsonPropertyName("proof_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProofKind { get; init; }

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    [JsonPropertyName("binds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Binds { get; init; }

    [JsonPropertyName("sub_flow")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogGraphSubFlow? SubFlow { get; init; }

    [JsonPropertyName("local_flow")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalFlow { get; init; }

    [JsonPropertyName("call")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogGraphCall? Call { get; init; }

    [JsonPropertyName("after")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CatalogGraphCall>? After { get; init; }

    [JsonPropertyName("for_each")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogGraphForEach? ForEach { get; init; }

    [JsonPropertyName("when")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CatalogGraphCondition>? When { get; init; }

    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ReadsStages { get; init; }

    [JsonPropertyName("hash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogGraphHash? Hash { get; init; }

    [JsonPropertyName("seats")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Seats { get; init; }

    [JsonPropertyName("pass")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pass { get; init; }

    [JsonPropertyName("max_retries")] public int MaxRetries { get; init; }

    [JsonPropertyName("output_report")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? OutputReport { get; init; }
}

public sealed record CatalogGraphSubFlow(
    [property: JsonPropertyName("workflow_id")] string WorkflowId,
    [property: JsonPropertyName("version")] string Version);

public sealed record CatalogGraphCall(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonPropertyName("checks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Checks = null);

public sealed record CatalogGraphForEach(
    [property: JsonPropertyName("from_stage")] string FromStage,
    [property: JsonPropertyName("max")] int Max,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("on_error")] string OnError);

public sealed record CatalogGraphCondition(
    [property: JsonPropertyName("input"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Input,
    [property: JsonPropertyName("stage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stage,
    [property: JsonPropertyName("in")] IReadOnlyList<string> In);

public sealed record CatalogGraphHash(
    [property: JsonPropertyName("lock"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lock,
    [property: JsonPropertyName("match"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Match);

public sealed record CatalogGraphEnd(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null,
    [property: JsonPropertyName("outcome"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null,
    [property: JsonPropertyName("next_flow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextFlow = null);

public sealed record CatalogGraphLoop(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("max"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Max,
    [property: JsonPropertyName("exhausted")] bool Exhausted);

public sealed record CatalogGraphRoute
{
    [JsonPropertyName("from")] public required string From { get; init; }
    [JsonPropertyName("to")] public required string To { get; init; }
    [JsonPropertyName("result")] public required string Result { get; init; }

    [JsonPropertyName("choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Choice { get; init; }

    [JsonPropertyName("actor")] public required string Actor { get; init; }

    [JsonPropertyName("loop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogGraphLoop? Loop { get; init; }

    [JsonPropertyName("reset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Reset { get; init; }

    [JsonPropertyName("skipped")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Skipped { get; init; }

    [JsonPropertyName("is_default")] public bool IsDefault { get; init; }

    [JsonPropertyName("in_undo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InUndo { get; init; }

    [JsonPropertyName("in_finally")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InFinally { get; init; }
}

/// <summary>
/// Read-only static graph export for declarative catalog flows.
/// Drives <see cref="CatalogFlowPolicy"/> itself on real <see cref="CatalogFlowState"/> values
/// instead of duplicating routing rules.
/// </summary>
public static partial class CatalogFlowPolicy
{
    public const int DefaultMaxGraphStates = 25_000;

    private const string GraphScopeNote =
        "Static routes from the flow's policy; runtime pauses or account questions originating from a step itself are outside this list.";

    private const string ActorEngine = "engine";
    private const string ActorPerson = "person";
    private const string ActorOrchestrator = "orchestrator";
    private const string ActorTimeout = "timeout";

    private static readonly string s_graphHashA = new('a', 64);
    private static readonly string s_graphHashB = new('b', 64);

    /// <summary>
    /// Walks a parsed, validated <see cref="CatalogFlowSpec"/> by calling the policy's own
    /// state-transition methods (<see cref="Initial"/>, <see cref="Advance"/>,
    /// <see cref="ApplyHumanResponse"/>, <see cref="AtDepthLimit"/>) on real
    /// <see cref="CatalogFlowState"/> instances and returns the resulting static route graph.
    ///
    /// <para>Runtime pauses and account questions that originate from the step itself rather than
    /// from the flow's routes (for example, automatic-retry step pauses) are outside this list.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when exploration exceeds <paramref name="maxStates"/>.</exception>
    public static CatalogFlowGraph ExportGraph(CatalogFlowSpec spec, int maxStates = DefaultMaxGraphStates)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (maxStates < 1) throw new ArgumentOutOfRangeException(nameof(maxStates), "maxStates must be at least 1.");

        var workflowId = string.IsNullOrWhiteSpace(spec.WorkflowId) ? "catalog-flow" : spec.WorkflowId!;
        var specJson = JsonSerializer.Serialize(spec);
        var normalized = ParseSpec(specJson);
        return WalkCatalogGraph(workflowId, normalized, specJson, maxStates);
    }

    internal static string GraphEndIdOf(CatalogFlowState state)
    {
        var d = TerminalDirective(state);
        if (d.Kind == DesktopDirectiveKinds.Complete && d.ReasonCode is null && d.FlowOutcome is null or OutcomeCompleted)
            return $"end:{d.Kind}";
        var suffix = d.FlowOutcome ?? d.ReasonCode;
        return string.IsNullOrWhiteSpace(suffix) ? $"end:{d.Kind}" : $"end:{d.Kind}:{suffix}";
    }

    private sealed record GraphAskOrigin(
        string ResultKey,
        bool IsDefault,
        CatalogGraphLoop? Loop,
        string? ChoicePrefix);

    private sealed record GraphAction(
        Func<CatalogFlowState, CatalogFlowState> Apply,
        string Result,
        string? Choice,
        string Actor,
        CatalogGraphLoop? Loop,
        IReadOnlyList<string>? Reset,
        bool IsDefault,
        GraphAskOrigin? NextAskOrigin,
        bool IsPreApprovalGrant = false);

    private sealed record GraphNodeEntry(
        string Key,
        CatalogFlowState State,
        GraphAskOrigin? AskOrigin,
        string? ParentKey,
        GraphAction? IncomingAction);

    private static CatalogFlowGraph WalkCatalogGraph(string workflowId, CatalogFlowSpec spec, string specJson, int maxStates)
    {
        var walker = new GraphWalker(workflowId, spec, specJson, maxStates);
        return walker.Run();
    }

    private sealed class GraphWalker
    {
        private readonly string _workflowId;
        private readonly CatalogFlowSpec _spec;
        private readonly string _specJson;
        private readonly int _maxStates;

        private readonly List<(string Name, int Max)> _boundedLoops;
        private readonly List<(string StageId, CatalogCondition Clause)> _whenClauses;
        private readonly List<string> _hashes;
        private readonly List<string> _undoRelevantStages;
        private readonly List<string> _forEachStages;
        private readonly List<string> _partsStages;
        private readonly bool _hasSubFlows;
        private readonly List<string>? _subFlowIds;
        private readonly bool _hasForEachUndo;
        private readonly bool _hasNeverStartedTriggers;

        private readonly Dictionary<string, GraphNodeEntry> _visited = new(StringComparer.Ordinal);
        private readonly Queue<GraphNodeEntry> _queue = new();
        private readonly HashSet<string> _startStages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CatalogGraphEnd> _ends = new(StringComparer.Ordinal);
        private readonly HashSet<CatalogGraphRoute> _routes = new(RouteComparer.Instance);

        public GraphWalker(string workflowId, CatalogFlowSpec spec, string specJson, int maxStates)
        {
            _workflowId = workflowId;
            _spec = spec;
            _specJson = specJson;
            _maxStates = maxStates;

            _boundedLoops = (spec.Loops ?? new())
                .Where(kv => kv.Value.Max is > 0)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => (kv.Key, kv.Value.Max!.Value))
                .ToList();

            _whenClauses = spec.Stages
                .SelectMany(s => (s.When ?? new()).Select(c => (s.StageId, c)))
                .ToList();

            _hashes = (spec.Hashes ?? new()).OrderBy(h => h, StringComparer.Ordinal).ToList();

            _hasForEachUndo = spec.Stages.Any(s => s.OnlyOnFail && s.ForEach is not null);
            _forEachStages = _hasForEachUndo
                ? spec.Stages.Where(s => !s.OnlyOnFail && s.ForEach is not null).Select(s => s.StageId).ToList()
                : new();
            _partsStages = spec.Stages.Where(RunsFlowPerTarget).Select(s => s.StageId).ToList();
            _subFlowIds = spec.Stages.Select(s => s.SubFlow?.WorkflowId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            _hasSubFlows = _subFlowIds.Count > 0;
            if (!_hasSubFlows) _subFlowIds = null;

            _hasNeverStartedTriggers = spec.Stages.Any(s => TemplatesOf(s).Any() || s.Prompt is not null || s.SubFlow is not null);
            _undoRelevantStages = _hasNeverStartedTriggers && spec.Stages.Any(s => s.OnlyOnFail)
                ? spec.Stages.Where(s => !s.OnlyOnFail && !s.Finally && (UndoOf(spec.Stages, s) != TheEnd || s.ForEach is not null))
                    .Select(s => s.StageId)
                    .ToList()
                : new();
        }

        public CatalogFlowGraph Run()
        {
            foreach (var inputCombo in RepresentativeInputCombos())
            {
                var init = Initial(_workflowId, _specJson, maxStepsOverride: MaxStepBudget, depth: 1, inputs: inputCombo);
                if (init.IsTerminal)
                {
                    RecordEnd(init);
                    continue;
                }
                _startStages.Add(init.CurrentStageId);
                EnqueueIfNew(init, askOrigin: null, parentKey: null, incoming: null);

                // When the flow starts sub-flows, also walk at MaxDepth so transitions into a sub-flow
                // stage capture the real engine's Settled -> AtDepthLimit behavior.
                if (_hasSubFlows)
                {
                    var deepInit = Initial(_workflowId, _specJson, maxStepsOverride: MaxStepBudget, depth: BrainFlowSubflows.MaxDepth, inputs: inputCombo);
                    if (deepInit.IsTerminal)
                    {
                        RecordEnd(deepInit);
                    }
                    else
                    {
                        _startStages.Add(deepInit.CurrentStageId);
                        EnqueueIfNew(deepInit, askOrigin: null, parentKey: null, incoming: null);
                    }
                }
            }

            while (_queue.Count > 0)
            {
                var entry = _queue.Dequeue();
                var state = entry.State;
                if (state.IsTerminal || state.CurrentStage is not { } stage) continue;

                // Keep Steps well below MaxSteps so step_budget_exhausted never prematurely cuts off static route exploration.
                var baseState = state with { Steps = 0 };
                foreach (var action in ActionsFor(baseState, stage, entry.AskOrigin))
                {
                    var next = action.Apply(baseState);
                    ProcessTransition(entry, stage, action, next);
                }
            }

            var orderedStarts = _spec.Stages
                .Select(s => s.StageId)
                .Where(_startStages.Contains)
                .ToList();

            var orderedEnds = _ends.Values
                .OrderBy(EndRank)
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var orderedRoutes = _routes
                .OrderBy(r => r.From, StringComparer.Ordinal)
                .ThenBy(r => r.To, StringComparer.Ordinal)
                .ThenBy(r => r.Result, StringComparer.Ordinal)
                .ThenBy(r => r.Choice ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(r => r.Actor, StringComparer.Ordinal)
                .ThenBy(r => r.IsDefault ? 1 : 0)
                .ToList();

            return new CatalogFlowGraph
            {
                WorkflowId = _workflowId,
                UsesRoutes = _spec.UsesRoutes,
                Note = GraphScopeNote,
                StartStages = orderedStarts,
                Stages = _spec.Stages.Select(DescribeStage).ToList(),
                Ends = orderedEnds,
                Routes = orderedRoutes,
            };
        }

        private void ProcessTransition(GraphNodeEntry entry, CatalogStageSpec stage, GraphAction action, CatalogFlowState next)
        {
            // Ignore no-op answers (e.g. orchestrator refused by engine policy).
            if (ReferenceEquals(next, entry.State) || (next.IsTerminal == false && next.StageIndex == entry.State.StageIndex
                && next.CurrentStageApproved == entry.State.CurrentStageApproved
                && next.PendingAsk == entry.State.PendingAsk
                && next.FailedStageId == entry.State.FailedStageId
                && next.PendingEnd == entry.State.PendingEnd
                && next.DeliveryRefused == entry.State.DeliveryRefused
                && next.Attempts.GetValueOrDefault(stage.StageId) == entry.State.Attempts.GetValueOrDefault(stage.StageId)
                && action.Actor != ActorEngine && action.Choice != ChoiceRetry && action.Result != CatalogRouteKeys.NeedsApproval))
            {
                return;
            }

            // Pre-step approval granted: stay on the stage and explore running its step without emitting a fake self-loop.
            if (action.IsPreApprovalGrant && !next.IsTerminal && next.StageIndex == entry.State.StageIndex && next.PendingAsk is null && next.CurrentStageApproved)
            {
                EnqueueOrWiden(entry, action, next, askOrigin: null);
                return;
            }

            // Entering or chaining a PendingAsk: enqueue the ask state; the route edge is emitted when the ask resolves.
            if (!next.IsTerminal && next.PendingAsk is not null)
            {
                var nextOrigin = action.NextAskOrigin ?? new GraphAskOrigin(
                    next.PendingAsk.Key,
                    action.IsDefault,
                    action.Loop,
                    action.Choice is not null
                        ? (entry.AskOrigin?.ChoicePrefix is { } p ? $"{p} / {action.Choice}" : action.Choice)
                        : entry.AskOrigin?.ChoicePrefix);
                EnqueueOrWiden(entry, action, next, askOrigin: nextOrigin);
                return;
            }

            var toId = next.IsTerminal ? RecordEnd(next) : next.CurrentStageId;

            // Detect automatic retry self-edge (FailOrRetry incremented Attempts without leaving the stage).
            var loop = action.Loop;
            var isDefault = action.IsDefault;
            if (!next.IsTerminal && action.Actor == ActorEngine
                && next.StageIndex == entry.State.StageIndex
                && next.PendingAsk is null
                && stage.MaxRetries > 0
                && next.Attempts.GetValueOrDefault(stage.StageId) > entry.State.Attempts.GetValueOrDefault(stage.StageId))
            {
                loop = new CatalogGraphLoop("retry", stage.MaxRetries, Exhausted: false);
                isDefault = true;
            }
            else if (action.Actor == ActorEngine
                && stage.MaxRetries > 0
                && entry.State.Attempts.GetValueOrDefault(stage.StageId) >= stage.MaxRetries
                && loop is null
                && (action.Result == CatalogRouteKeys.Failed || (action.Result == CatalogRouteKeys.Revise && stage.Routes?.ContainsKey(CatalogRouteKeys.Revise) != true && string.IsNullOrWhiteSpace(stage.OnReviseStage))))
            {
                loop = new CatalogGraphLoop("retry", stage.MaxRetries, Exhausted: true);
            }

            // If we came from an ask that itself originated from an exhausted loop, preserve that loop info when the choice doesn't have its own.
            loop ??= entry.AskOrigin?.Loop;

            var choice = action.Choice;
            if (choice is not null && entry.AskOrigin?.ChoicePrefix is { } prefix)
                choice = $"{prefix} / {choice}";

            var skipped = next.JustSkipped.Count > 0 ? next.JustSkipped.ToList() : null;

            _routes.Add(new CatalogGraphRoute
            {
                From = stage.StageId,
                To = toId,
                Result = action.Result,
                Choice = choice,
                Actor = action.Actor,
                Loop = loop,
                Reset = action.Reset is { Count: > 0 } ? action.Reset : null,
                Skipped = skipped,
                IsDefault = isDefault,
                InUndo = entry.State.FailedStageId is not null && entry.State.PendingEnd is null,
                InFinally = entry.State.PendingEnd is not null,
            });

            if (!next.IsTerminal)
            {
                EnqueueOrWiden(entry, action, next, askOrigin: null);
            }
        }

        private void EnqueueOrWiden(GraphNodeEntry parent, GraphAction action, CatalogFlowState next, GraphAskOrigin? askOrigin)
        {
            var key = StateKeyOf(next, askOrigin);
            if (!_visited.TryGetValue(key, out var existing))
            {
                EnqueueIfNew(next, askOrigin, parent.Key, action);
                return;
            }

            // Widening: if this transition completed a cycle back to an ancestor with the same equivalence key
            // and strictly increased a bounded counter (loop, retry attempts, or unrouted revise rounds),
            // replay that exact cycle through the real engine starting at max - 1 to verify whether "used up" is reachable.
            TryWidenCounters(existing, parent, action, next);
        }

        private void TryWidenCounters(GraphNodeEntry ancestor, GraphNodeEntry fromEntry, GraphAction lastAction, CatalogFlowState cycleEnd)
        {
            var path = ReconstructCyclePath(ancestor.Key, fromEntry, lastAction);
            if (path is null) return;

            // 1. Bounded declared loops
            foreach (var (loopName, max) in _boundedLoops)
            {
                var before = ancestor.State.LoopCounts?.GetValueOrDefault(loopName) ?? 0;
                var after = cycleEnd.LoopCounts?.GetValueOrDefault(loopName) ?? 0;
                if (after > before && after < max)
                {
                    var seededCounts = new Dictionary<string, int>(ancestor.State.LoopCounts ?? new(), StringComparer.Ordinal)
                    {
                        [loopName] = max - 1,
                    };
                    var seeded = ancestor.State with { LoopCounts = seededCounts, Steps = 0 };
                    ReplayWidened(seeded, ancestor.AskOrigin, path, s => (s.LoopCounts?.GetValueOrDefault(loopName) ?? 0) >= max);
                }
            }

            // 2. Stage automatic retry attempts (MaxRetries > 1)
            if (ancestor.State.CurrentStage is { MaxRetries: > 1 } curStage)
            {
                var before = ancestor.State.Attempts.GetValueOrDefault(curStage.StageId);
                var after = cycleEnd.Attempts.GetValueOrDefault(curStage.StageId);
                if (after > before && after < curStage.MaxRetries)
                {
                    var seededAttempts = new Dictionary<string, int>(ancestor.State.Attempts, StringComparer.Ordinal)
                    {
                        [curStage.StageId] = curStage.MaxRetries - 1,
                    };
                    var seeded = ancestor.State with { Attempts = seededAttempts, Steps = 0 };
                    ReplayWidened(seeded, ancestor.AskOrigin, path, s => s.Attempts.GetValueOrDefault(curStage.StageId) >= curStage.MaxRetries);
                }
            }

            // 3. Unrouted MaxReviseRounds
            if (!_spec.UsesRoutes)
            {
                var maxRevise = _spec.MaxReviseRounds ?? DefaultMaxReviseRounds;
                if (maxRevise > 1 && cycleEnd.ReviseRounds > ancestor.State.ReviseRounds && cycleEnd.ReviseRounds < maxRevise)
                {
                    var seeded = ancestor.State with { ReviseRounds = maxRevise - 1, Steps = 0 };
                    ReplayWidened(seeded, ancestor.AskOrigin, path, s => s.ReviseRounds >= maxRevise);
                }
            }
        }

        private List<GraphAction>? ReconstructCyclePath(string ancestorKey, GraphNodeEntry fromEntry, GraphAction lastAction)
        {
            var reversed = new List<GraphAction> { lastAction };
            var cur = fromEntry;
            var guard = 0;
            while (cur.Key != ancestorKey)
            {
                if (cur.ParentKey is null || cur.IncomingAction is null || ++guard > 128)
                    return null;
                reversed.Add(cur.IncomingAction);
                cur = _visited[cur.ParentKey];
            }
            reversed.Reverse();
            return reversed;
        }

        private void ReplayWidened(
            CatalogFlowState seeded, GraphAskOrigin? startOrigin, List<GraphAction> path, Func<CatalogFlowState, bool> reachedCap)
        {
            var cur = seeded;
            var curOrigin = startOrigin;
            foreach (var act in path)
            {
                if (cur.IsTerminal) return;
                cur = act.Apply(cur with { Steps = 0 });
                curOrigin = !cur.IsTerminal && cur.PendingAsk is not null
                    ? (act.NextAskOrigin ?? curOrigin)
                    : null;
            }
            if (!cur.IsTerminal && reachedCap(cur))
            {
                EnqueueIfNew(cur, curOrigin, parentKey: null, incoming: null);
            }
        }

        private void EnqueueIfNew(CatalogFlowState state, GraphAskOrigin? askOrigin, string? parentKey, GraphAction? incoming)
        {
            var key = StateKeyOf(state, askOrigin);
            if (_visited.ContainsKey(key)) return;
            if (_visited.Count >= _maxStates)
            {
                throw new InvalidOperationException(
                    $"Graph export for '{_workflowId}' exceeded state limit ({_maxStates}).");
            }
            var entry = new GraphNodeEntry(key, state, askOrigin, parentKey, incoming);
            _visited[key] = entry;
            _queue.Enqueue(entry);
        }

        private string RecordEnd(CatalogFlowState terminalState)
        {
            var id = GraphEndIdOf(terminalState);
            if (!_ends.ContainsKey(id))
            {
                var d = TerminalDirective(terminalState);
                var outcome = d.FlowOutcome ?? (d.Kind == DesktopDirectiveKinds.Complete ? OutcomeCompleted : null);
                _ends[id] = new CatalogGraphEnd(id, d.Kind, d.ReasonCode, outcome, d.NextFlowId);
            }
            return id;
        }

        private string StateKeyOf(CatalogFlowState s, GraphAskOrigin? askOrigin)
        {
            var sb = new StringBuilder(128);
            sb.Append(s.StageIndex).Append('|');
            if (_hasSubFlows) sb.Append(s.Depth >= BrainFlowSubflows.MaxDepth ? 'D' : 'd').Append('|');
            sb.Append(s.CurrentStageApproved ? '1' : '0').Append('|');
            sb.Append(s.FailedStageId is not null ? '1' : '0').Append('|');
            sb.Append(s.DeliveryRefused ? '1' : '0').Append('|');
            sb.Append(s.UndoFailedStageId is not null ? '1' : '0').Append('|');

            if (s.PendingEnd is { } pe)
                sb.Append("PE:").Append(pe.Kind).Append(':').Append(pe.ReasonCode).Append(':').Append(pe.Outcome).Append(':').Append(pe.NextFlow);
            sb.Append('|');

            if (s.PendingAsk is { } ask)
            {
                sb.Append("ASK:").Append(ask.Key).Append(':').Append(ask.ReasonCode)
                    .Append(':').Append(ask.Approval ? '1' : '0')
                    .Append(ask.CanUndo ? '1' : '0')
                    .Append(ask.NeverStarted ? '1' : '0')
                    .Append(ask.NoTimeout ? '1' : '0')
                    .Append(ask.Orchestrator ? '1' : '0');
                if (ask.Choices is not null)
                    sb.Append(':').Append(string.Join(",", ask.Choices.Keys.OrderBy(k => k, StringComparer.Ordinal)));
                if (askOrigin is not null)
                    sb.Append(':').Append(askOrigin.ResultKey).Append(':').Append(askOrigin.IsDefault ? '1' : '0')
                        .Append(':').Append(askOrigin.Loop?.Name).Append(':').Append(askOrigin.Loop?.Exhausted == true ? '1' : '0')
                        .Append(':').Append(askOrigin.ChoicePrefix);
            }
            sb.Append('|');

            // Loop exhaustion bits (only "has a round left" vs "used up").
            foreach (var (loopName, _) in _boundedLoops)
                sb.Append(HasRoundLeft(_spec, s.LoopCounts, loopName) ? '0' : '1');
            sb.Append('|');

            // Unrouted revise rounds bit.
            if (!_spec.UsesRoutes)
            {
                var maxRev = _spec.MaxReviseRounds ?? DefaultMaxReviseRounds;
                sb.Append(s.ReviseRounds >= maxRev ? '1' : '0');
            }
            sb.Append('|');

            // Current stage retry bit + automatic retry bit for orchestrator asks on MaxRetries==0.
            if (s.CurrentStage is { } cur)
            {
                if (cur.MaxRetries > 0)
                    sb.Append(s.Attempts.GetValueOrDefault(cur.StageId) >= cur.MaxRetries ? '1' : '0');
                if (s.PendingAsk is { Orchestrator: true } oAsk && cur.MaxRetries == 0)
                    sb.Append(HasTryLeft(s, cur, oAsk) ? '0' : '1');
                if (cur.After is { Count: > 0 } && CallsChange(cur))
                    sb.Append(s.CalledStages?.Contains(cur.StageId, StringComparer.Ordinal) == true ? '1' : '0');
            }
            sb.Append('|');

            // When-clause truth bits (so stage-result and input conditions keep distinct skip paths).
            foreach (var (_, clause) in _whenClauses)
            {
                var val = clause.Input is { } inp ? s.Inputs?.GetValueOrDefault(inp) : s.Results?.GetValueOrDefault(clause.Stage!);
                sb.Append(val is not null && clause.In.Contains(val, StringComparer.Ordinal) ? '1' : '0');
            }
            sb.Append('|');

            // Hash lock & approval bits.
            foreach (var h in _hashes)
            {
                var locked = KeptHash(s, h);
                sb.Append(locked is not null ? '1' : '0');
                var approved = locked is not null && s.BoundAnswers?.LastOrDefault(b => b.Name == h) is { } bnd
                    && bnd.Sha256 == locked
                    && IndexOf(_spec.Stages, bnd.StageId) is var gIdx and >= 0
                    && Approves(_spec.Stages, gIdx, bnd.Choice);
                sb.Append(approved ? '1' : '0');
            }

            if (_undoRelevantStages.Count > 0)
            {
                sb.Append('|');
                foreach (var sid in _undoRelevantStages)
                    sb.Append(s.StagesWithResult.Contains(sid, StringComparer.Ordinal) ? '1' : '0');
            }

            if (_forEachStages.Count > 0)
            {
                sb.Append('|');
                foreach (var sid in _forEachStages)
                    sb.Append(s.Targets?.Changed.ContainsKey(sid) == true ? '1' : '0');
            }

            if (_partsStages.Count > 0)
            {
                sb.Append('|');
                foreach (var sid in _partsStages)
                {
                    var pStage = _spec.Stages[IndexOf(_spec.Stages, sid)];
                    var cnt = CountFor(s, pStage);
                    sb.Append(cnt is > 0 ? '1' : cnt == 0 ? '0' : 'n');
                }
            }

            return sb.ToString();
        }

        // ── Input equivalence classes for Initial() ─────────────────────

        private IEnumerable<IReadOnlyDictionary<string, string>?> RepresentativeInputCombos()
        {
            if (_spec.Inputs is not { Count: > 0 } declared)
            {
                yield return null;
                yield break;
            }

            var perInput = new List<(string Name, List<string> Values)>();
            foreach (var (name, def) in declared.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var clauses = _whenClauses.Where(w => w.Clause.Input == name).Select(w => w.Clause).ToList();
                if (clauses.Count == 0)
                {
                    perInput.Add((name, new List<string> { def.Values[0] }));
                    continue;
                }
                var reps = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var v in def.Values)
                {
                    var sig = string.Concat(clauses.Select(c => c.In.Contains(v, StringComparer.Ordinal) ? '1' : '0'));
                    reps.TryAdd(sig, v);
                }
                perInput.Add((name, reps.Values.ToList()));
            }

            var combos = new List<Dictionary<string, string>> { new(StringComparer.Ordinal) };
            foreach (var (name, vals) in perInput)
            {
                var next = new List<Dictionary<string, string>>();
                foreach (var c in combos)
                {
                    foreach (var v in vals)
                    {
                        var copy = new Dictionary<string, string>(c, StringComparer.Ordinal) { [name] = v };
                        next.Add(copy);
                        if (next.Count > _maxStates)
                            throw new InvalidOperationException($"Graph export for '{_workflowId}' exceeded state limit ({_maxStates}) enumerating inputs.");
                    }
                }
                combos = next;
            }
            foreach (var combo in combos) yield return combo;
        }

        // ── Action enumeration per state (calling only real engine methods) ──

        private IEnumerable<GraphAction> ActionsFor(CatalogFlowState state, CatalogStageSpec stage, GraphAskOrigin? askOrigin)
        {
            if (IsAwaitingApproval(state))
            {
                foreach (var a in ApprovalActionsFor(state, stage, askOrigin)) yield return a;
                yield break;
            }

            // Inside finally stages, every outcome advances to the next finally stage or closes PendingEnd.
            if (state.PendingEnd is not null)
            {
                var passReceipt = BuildPassingReceipt(state, stage, wantedResult: stage.Result?[0]);
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, passReceipt),
                    Result: CatalogRouteKeys.Pass,
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: null,
                    Reset: null,
                    IsDefault: true,
                    NextAskOrigin: null);
                yield break;
            }

            if (stage.SubFlow is not null)
            {
                foreach (var a in SubFlowActionsFor(state, stage)) yield return a;
                yield break;
            }

            foreach (var a in StepActionsFor(state, stage)) yield return a;
        }

        private IEnumerable<GraphAction> ApprovalActionsFor(CatalogFlowState state, CatalogStageSpec stage, GraphAskOrigin? askOrigin)
        {
            var wait = PendingApprovalOf(state)!;
            var canTimeout = wait.TimeoutSeconds != WaitForHumanResponseActivity.NoTimeout;
            var canNotShown = wait.Text is not null;

            if (state.PendingAsk is { } ask)
            {
                var resultKey = askOrigin?.ResultKey ?? ask.Key;
                var originDefault = askOrigin?.IsDefault ?? (RouteFor(stage, ask.Key) is null);
                var choices = AskRoutes(ask);

                foreach (var (choiceId, choiceRoute) in choices)
                {
                    var personLoop = LoopInfoOf(state, choiceRoute, byPerson: true);
                    var personReset = choiceRoute.Reset;
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: false, choiceId, DesktopLoopSettle.ByPerson),
                        Result: resultKey,
                        Choice: choiceId,
                        Actor: ActorPerson,
                        Loop: personLoop,
                        Reset: personReset,
                        IsDefault: originDefault,
                        NextAskOrigin: null);

                    var orchState = _subFlowIds is not null ? state with { RepeatableFlows = _subFlowIds } : state;
                    if (MayPickItself(orchState, stage, ask, choiceId))
                    {
                        var orchLoop = LoopInfoOf(orchState, choiceRoute, byPerson: false);
                        yield return new GraphAction(
                            s => ApplyHumanResponse(
                                _subFlowIds is not null ? s with { RepeatableFlows = _subFlowIds } : s,
                                timedOut: false, choiceId, DesktopLoopSettle.ByOrchestrator),
                            Result: resultKey,
                            Choice: choiceId,
                            Actor: ActorOrchestrator,
                            Loop: orchLoop,
                            Reset: null,
                            IsDefault: originDefault,
                            NextAskOrigin: null);
                    }
                }

                if (canTimeout)
                {
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: true, choice: null, DesktopLoopSettle.ByUnknown),
                        Result: resultKey,
                        Choice: CatalogRouteKeys.TimedOut,
                        Actor: ActorTimeout,
                        Loop: null,
                        Reset: null,
                        IsDefault: true,
                        NextAskOrigin: null);
                }

                if (canNotShown)
                {
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: false, CatalogFillReasons.MissingOutput, DesktopLoopSettle.ByPerson),
                        Result: resultKey,
                        Choice: "not_shown",
                        Actor: ActorEngine,
                        Loop: null,
                        Reset: null,
                        IsDefault: true,
                        NextAskOrigin: null);
                }

                yield break;
            }

            if (stage.IsGate)
            {
                if (stage.Choices is { } gateChoices)
                {
                    foreach (var choiceId in gateChoices.Keys)
                    {
                        var route = RouteFor(stage, choiceId);
                        yield return new GraphAction(
                            s => ApplyHumanResponse(s, timedOut: false, choiceId, DesktopLoopSettle.ByPerson),
                            Result: choiceId,
                            Choice: choiceId,
                            Actor: ActorPerson,
                            Loop: LoopInfoOf(state, route, byPerson: true),
                            Reset: route?.Reset,
                            IsDefault: route is null,
                            NextAskOrigin: null);
                    }
                }
                else
                {
                    var passRoute = RouteFor(stage, CatalogRouteKeys.Pass);
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: false, ChoiceApprove, DesktopLoopSettle.ByPerson),
                        Result: CatalogRouteKeys.Pass,
                        Choice: ChoiceApprove,
                        Actor: ActorPerson,
                        Loop: LoopInfoOf(state, passRoute, byPerson: true),
                        Reset: passRoute?.Reset,
                        IsDefault: passRoute is null,
                        NextAskOrigin: null);

                    var denyRoute = RouteFor(stage, CatalogRouteKeys.Denied);
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: false, ChoiceDecline, DesktopLoopSettle.ByPerson),
                        Result: CatalogRouteKeys.Denied,
                        Choice: ChoiceDecline,
                        Actor: ActorPerson,
                        Loop: LoopInfoOf(state, denyRoute, byPerson: true),
                        Reset: denyRoute?.Reset,
                        IsDefault: denyRoute is null,
                        NextAskOrigin: null);
                }

                if (canTimeout)
                {
                    var toRoute = RouteFor(stage, CatalogRouteKeys.TimedOut);
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: true, choice: null, DesktopLoopSettle.ByUnknown),
                        Result: CatalogRouteKeys.TimedOut,
                        Choice: CatalogRouteKeys.TimedOut,
                        Actor: ActorTimeout,
                        Loop: LoopInfoOf(state, toRoute, byPerson: false),
                        Reset: null,
                        IsDefault: toRoute is null,
                        NextAskOrigin: null);
                }

                if (canNotShown)
                {
                    var failRoute = RouteFor(stage, CatalogRouteKeys.Failed);
                    yield return new GraphAction(
                        s => ApplyHumanResponse(s, timedOut: false, CatalogFillReasons.MissingOutput, DesktopLoopSettle.ByPerson),
                        Result: "not_shown",
                        Choice: null,
                        Actor: ActorEngine,
                        Loop: LoopInfoOf(state, failRoute, byPerson: false),
                        Reset: null,
                        IsDefault: failRoute is null,
                        NextAskOrigin: null);
                }

                yield break;
            }

            // Pre-step human_approval_action on a non-gate stage
            yield return new GraphAction(
                s => ApplyHumanResponse(s, timedOut: false, ChoiceApprove, DesktopLoopSettle.ByPerson),
                Result: CatalogRouteKeys.Pass,
                Choice: ChoiceApprove,
                Actor: ActorPerson,
                Loop: null,
                Reset: null,
                IsDefault: true,
                NextAskOrigin: null,
                IsPreApprovalGrant: true);

            var preDenyRoute = RouteFor(stage, CatalogRouteKeys.Denied);
            yield return new GraphAction(
                s => ApplyHumanResponse(s, timedOut: false, ChoiceDecline, DesktopLoopSettle.ByPerson),
                Result: CatalogRouteKeys.Denied,
                Choice: ChoiceDecline,
                Actor: ActorPerson,
                Loop: LoopInfoOf(state, preDenyRoute, byPerson: true),
                Reset: preDenyRoute?.Reset,
                IsDefault: preDenyRoute is null,
                NextAskOrigin: null);

            if (canTimeout)
            {
                var preTimeoutRoute = RouteFor(stage, CatalogRouteKeys.TimedOut);
                yield return new GraphAction(
                    s => ApplyHumanResponse(s, timedOut: true, choice: null, DesktopLoopSettle.ByUnknown),
                    Result: CatalogRouteKeys.TimedOut,
                    Choice: CatalogRouteKeys.TimedOut,
                    Actor: ActorTimeout,
                    Loop: LoopInfoOf(state, preTimeoutRoute, byPerson: false),
                    Reset: null,
                    IsDefault: preTimeoutRoute is null,
                    NextAskOrigin: null);
            }

            if (canNotShown)
            {
                yield return new GraphAction(
                    s => ApplyHumanResponse(s, timedOut: false, CatalogFillReasons.MissingOutput, DesktopLoopSettle.ByPerson),
                    Result: "not_shown",
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: null,
                    Reset: null,
                    IsDefault: true,
                    NextAskOrigin: null);
            }
        }

        private IEnumerable<GraphAction> SubFlowActionsFor(CatalogFlowState state, CatalogStageSpec stage)
        {
            var isPerTarget = RunsFlowPerTarget(stage);
            var countsTargets = CountsTargets(state, stage) == true;

            if (isPerTarget)
            {
                // Completed part
                var okReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Succeeded } },
                });
                var okRoute = RouteFor(stage, OutcomeCompleted);
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, okReceipt),
                    OutcomeCompleted, okRoute, state);

                // Escalated part
                var escReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Failed, ReasonCode = "failed" } },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, escReceipt),
                    OutcomeEscalated, RouteFor(stage, OutcomeEscalated), state);

                // Halted part (not stopped by person)
                var haltReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Unknown, ReasonCode = "interrupted" } },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, haltReceipt),
                    OutcomeHalted, RouteFor(stage, OutcomeHalted), state);

                // Halted part (stopped by person)
                var stopReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Unknown, ReasonCode = ReasonCancelled } },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, stopReceipt),
                    "child_stopped", RouteFor(stage, OutcomeHalted), state);

                // Refused delivery in part
                var refReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ReasonCode = ReasonDeclined,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Failed, ReasonCode = "failed" } },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, refReceipt),
                    "child_refused", route: null, state);

                var refUndoReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ReasonCode = ReasonUndoFailed,
                    Items = new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Failed, ReasonCode = "failed" } },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, refUndoReceipt),
                    "child_refused_undo_failed", route: null, state);
            }
            else
            {
                // Declared outcomes (completed + any custom child outcomes)
                foreach (var outcomeKey in DeclaredKeysOf(stage))
                {
                    if (outcomeKey is OutcomeEscalated or OutcomeHalted) continue;
                    var route = RouteFor(stage, outcomeKey);
                    var receipt1 = BrainCellWire.Serialize(new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Result = outcomeKey,
                        Targets = countsTargets ? 1 : null,
                    });
                    yield return MakeEngineAction(
                        s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, receipt1),
                        outcomeKey, route, state);

                    if (countsTargets)
                    {
                        var receipt0 = BrainCellWire.Serialize(new StepReceipt
                        {
                            Status = ReceiptStatus.Succeeded,
                            Result = outcomeKey,
                            Targets = 0,
                        });
                        yield return MakeEngineAction(
                            s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, receipt0),
                            outcomeKey, route, state);
                    }
                }

                // Child escalated
                var escReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, Result = OutcomeEscalated });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, escReceipt),
                    OutcomeEscalated, RouteFor(stage, OutcomeEscalated), state);

                // Child halted (not stopped by person)
                var haltReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, Result = OutcomeHalted });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, haltReceipt),
                    OutcomeHalted, RouteFor(stage, OutcomeHalted), state);

                // Child stopped by person
                var stopReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, Result = OutcomeHalted, ReasonCode = ReasonCancelled });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, stopReceipt),
                    "child_stopped", RouteFor(stage, OutcomeHalted), state);

                // Child refused delivery (both clean decline and undo_failed)
                var refReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, Result = OutcomeEscalated, ReasonCode = ReasonDeclined });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, refReceipt),
                    "child_refused", route: null, state);

                var refUndoReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, Result = OutcomeEscalated, ReasonCode = ReasonUndoFailed });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, refUndoReceipt),
                    "child_refused_undo_failed", route: null, state);
            }

            // Depth limit (via engine's own AtDepthLimit)
            var depthRoute = RouteFor(stage, CatalogRouteKeys.DepthLimit);
            yield return MakeEngineAction(
                s => AtDepthLimit(s with { Depth = BrainFlowSubflows.MaxDepth }) with { Depth = s.Depth },
                CatalogRouteKeys.DepthLimit, depthRoute, state);
        }

        private IEnumerable<GraphAction> StepActionsFor(CatalogFlowState state, CatalogStageSpec stage)
        {
            BrainRole? role = stage.IsAiStage && BrainCellFlowRegistry.TryParseCanonicalRole(stage.Role, out var r) ? r : null;
            var countsTargets = CountsTargets(state, stage) == true;

            // 1. Declared results or pass
            if (stage.Result is { Count: > 0 })
            {
                foreach (var res in stage.Result)
                {
                    var route = RouteFor(stage, res);
                    var receipt = BuildPassingReceipt(state, stage, wantedResult: res, targetsCount: countsTargets ? 1 : null);
                    yield return MakeEngineAction(
                        s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, receipt),
                        res, route, state);

                    if (countsTargets)
                    {
                        var zeroReceipt = BuildPassingReceipt(state, stage, wantedResult: res, targetsCount: 0);
                        yield return MakeEngineAction(
                            s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, zeroReceipt),
                            res, route, state);
                    }
                }
            }
            else
            {
                var passRoute = RouteFor(stage, CatalogRouteKeys.Pass);
                var receipt = BuildPassingReceipt(state, stage, wantedResult: null, targetsCount: countsTargets ? 1 : null);
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, receipt),
                    CatalogRouteKeys.Pass, passRoute, state);

                if (countsTargets)
                {
                    var zeroReceipt = BuildPassingReceipt(state, stage, wantedResult: null, targetsCount: 0);
                    yield return MakeEngineAction(
                        s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, zeroReceipt),
                        CatalogRouteKeys.Pass, passRoute, state);
                }
            }

            // 2. Revise (when stage can ask for revision)
            var canRevise = stage.Kind == CatalogStageKinds.ReviewVote
                || stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint or CatalogProofKinds.ReviewApproved
                || CallsOf(stage).Any(c => c.Type == CatalogCalls.VerifyGate)
                || stage.Routes?.ContainsKey(CatalogRouteKeys.Revise) == true
                || !string.IsNullOrWhiteSpace(stage.OnReviseStage);
            if (canRevise)
            {
                var reviseReceipt = BuildReviseReceipt(stage, role);
                var reviseRoute = RouteFor(stage, CatalogRouteKeys.Revise);
                var unroutedReviseLoop = !_spec.UsesRoutes && !string.IsNullOrWhiteSpace(stage.OnReviseStage)
                    ? new CatalogGraphLoop("revise", _spec.MaxReviseRounds ?? DefaultMaxReviseRounds,
                        Exhausted: state.ReviseRounds >= (_spec.MaxReviseRounds ?? DefaultMaxReviseRounds))
                    : null;
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, reviseReceipt),
                    Result: CatalogRouteKeys.Revise,
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: LoopInfoOf(state, reviseRoute, byPerson: false) ?? unroutedReviseLoop,
                    Reset: null,
                    IsDefault: _spec.UsesRoutes ? reviseRoute is null : string.IsNullOrWhiteSpace(stage.OnReviseStage),
                    NextAskOrigin: null);
            }

            // 3. nothing_to_do (commit stage)
            if (TakesNothingToDo(stage))
            {
                var ntdRoute = RouteFor(stage, CatalogRouteKeys.NothingToDo);
                var ntdReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ExecutedRole = role,
                    ActionOutcome = ActionOutcome.NothingToDo,
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, ntdReceipt),
                    CatalogRouteKeys.NothingToDo, ntdRoute, state);
            }

            // 4. hash_changed (when stage matches a locked hash)
            if (stage.Hash?.Match is { } matchName)
            {
                var kept = KeptHash(state, matchName);
                var wrong = kept == s_graphHashA ? s_graphHashB : s_graphHashA;
                var hcReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ExecutedRole = role,
                    Hashes = new Dictionary<string, string>(StringComparer.Ordinal) { [matchName] = wrong },
                });
                yield return MakeEngineAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, hcReceipt),
                    CatalogRouteKeys.HashChanged, RouteFor(stage, CatalogRouteKeys.HashChanged), state);
            }

            // 5. failed (plus partial for_each change failure, partial after call failure, not_filled / prompt_invalid never-started)
            var failRoute = RouteFor(stage, CatalogRouteKeys.Failed);
            var failIsDefault = _spec.UsesRoutes ? failRoute is null : stage.OnFail is null;

            var failReceipt = BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Failed,
                ExecutedRole = role,
                Items = stage.ForEach is not null
                    ? new List<StepReceiptItem> { new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Failed, ReasonCode = "failed" } }
                    : null,
            });
            yield return new GraphAction(
                s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, failReceipt),
                Result: CatalogRouteKeys.Failed,
                Choice: null,
                Actor: ActorEngine,
                Loop: LoopInfoOf(state, failRoute, byPerson: false),
                Reset: null,
                IsDefault: failIsDefault,
                NextAskOrigin: null);

            if (stage.ForEach is not null && !stage.OnlyOnFail)
            {
                // Partial failure after target-0 changed (triggers changed-target tracking and non-empty undo).
                var partialReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ExecutedRole = role,
                    Items = new List<StepReceiptItem>
                    {
                        new() { Id = CatalogTargets.IdOf(0), Status = CatalogTargets.Succeeded },
                        new() { Id = CatalogTargets.IdOf(1), Status = CatalogTargets.Failed, ReasonCode = "failed" },
                    },
                });
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, partialReceipt),
                    Result: CatalogRouteKeys.Failed,
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: LoopInfoOf(state, failRoute, byPerson: false),
                    Reset: null,
                    IsDefault: failIsDefault,
                    NextAskOrigin: null);
            }

            if (stage.After is { Count: > 0 } after && CallsChange(stage))
            {
                // Failure after a changing call may have executed (disables automatic retry).
                var afterFailCalls = Enumerable.Range(0, after.Count)
                    .Select(i => new StepReceiptCall { Id = CatalogCalls.IdOf(i), Status = i == 0 ? CatalogCalls.Unknown : CatalogCalls.Skipped })
                    .ToList();
                var afterFailReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ExecutedRole = role,
                    Calls = afterFailCalls,
                });
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, afterFailReceipt),
                    Result: CatalogRouteKeys.Failed,
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: LoopInfoOf(state, failRoute, byPerson: false),
                    Reset: null,
                    IsDefault: failIsDefault,
                    NextAskOrigin: null);
            }

            if (TemplatesOf(stage).Any())
            {
                var notFilledReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ReasonCode = CatalogFillReasons.MissingOutput,
                });
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, notFilledReceipt),
                    Result: "not_filled",
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: LoopInfoOf(state, failRoute, byPerson: false),
                    Reset: null,
                    IsDefault: failIsDefault,
                    NextAskOrigin: new GraphAskOrigin("not_filled", failIsDefault, LoopInfoOf(state, failRoute, byPerson: false), null));
            }

            if (stage.Prompt is not null)
            {
                var promptFailReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Failed,
                    ReasonCode = ReasonPromptInvalid,
                });
                yield return new GraphAction(
                    s => Advance(s, WaitForDesktopStepActivity.OutcomeFailed, promptFailReceipt),
                    Result: "prompt_invalid",
                    Choice: null,
                    Actor: ActorEngine,
                    Loop: LoopInfoOf(state, failRoute, byPerson: false),
                    Reset: null,
                    IsDefault: failIsDefault,
                    NextAskOrigin: new GraphAskOrigin("prompt_invalid", failIsDefault, LoopInfoOf(state, failRoute, byPerson: false), null));
            }

            // 6. blocked, needs_approval, denied
            var blockedReceipt = BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Blocked, ExecutedRole = role });
            yield return MakeEngineAction(
                s => Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, blockedReceipt),
                CatalogRouteKeys.Blocked, RouteFor(stage, CatalogRouteKeys.Blocked), state);

            var needsApprovalReceipt = BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Blocked,
                ExecutedRole = role,
                ActionOutcome = ActionOutcome.NeedsApproval,
                Calls = stage.After is { Count: > 0 } afterNa
                    ? Enumerable.Range(0, afterNa.Count).Select(i => new StepReceiptCall { Id = CatalogCalls.IdOf(i), Status = i == 0 ? CatalogCalls.NeedsApproval : CatalogCalls.Skipped }).ToList()
                    : null,
            });
            yield return MakeEngineAction(
                s => Advance(s, WaitForDesktopStepActivity.OutcomeNeedsApproval, needsApprovalReceipt),
                CatalogRouteKeys.NeedsApproval, RouteFor(stage, CatalogRouteKeys.NeedsApproval), state);

            var deniedCalls = stage.After is { Count: > 0 } afterDen
                ? BuildDeniedCalls(afterDen)
                : null;
            var deniedReceipt = BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Blocked,
                ExecutedRole = role,
                ActionOutcome = ActionOutcome.Denied,
                Calls = deniedCalls,
            });
            yield return MakeEngineAction(
                s => Advance(s, WaitForDesktopStepActivity.OutcomeDenied, deniedReceipt),
                CatalogRouteKeys.Denied, RouteFor(stage, CatalogRouteKeys.Denied), state);
        }

        private GraphAction MakeEngineAction(
            Func<CatalogFlowState, CatalogFlowState> apply, string resultKey, CatalogRoute? route, CatalogFlowState state)
        {
            var loop = LoopInfoOf(state, route, byPerson: false);
            var isDefault = route is null;
            return new GraphAction(
                apply,
                Result: resultKey,
                Choice: null,
                Actor: ActorEngine,
                Loop: loop,
                Reset: null,
                IsDefault: isDefault,
                NextAskOrigin: new GraphAskOrigin(resultKey, isDefault, loop, null));
        }

        private CatalogGraphLoop? LoopInfoOf(CatalogFlowState state, CatalogRoute? route, bool byPerson)
        {
            if (route?.Loop is not { } loopName) return null;
            var max = _spec.Loops?.GetValueOrDefault(loopName)?.Max;
            if (max is null) return new CatalogGraphLoop(loopName, null, Exhausted: false);

            var counts = new Dictionary<string, int>(state.LoopCounts ?? new(), StringComparer.Ordinal);
            if (byPerson)
                foreach (var r in route.Reset ?? new()) counts.Remove(r);
            var exhausted = !HasRoundLeft(_spec, counts, loopName);
            return new CatalogGraphLoop(loopName, max, exhausted);
        }

        private string BuildPassingReceipt(CatalogFlowState state, CatalogStageSpec stage, string? wantedResult, int? targetsCount = null)
        {
            BrainRole? role = stage.IsAiStage && BrainCellFlowRegistry.TryParseCanonicalRole(stage.Role, out var r) ? r : null;
            Dictionary<string, JsonElement>? report = null;
            if (stage.Output?.Report is not null)
            {
                var node = PassingReport(stage, wantedResult);
                report = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(node.ToJsonString());
            }

            Dictionary<string, string>? hashes = null;
            if (stage.Hash is { } hash)
            {
                var val = hash.Match is not null ? KeptHash(state, hash.Match) ?? s_graphHashA : s_graphHashA;
                hashes = new Dictionary<string, string>(StringComparer.Ordinal) { [hash.Name] = val };
            }

            var docs = stage.ProofKind == CatalogProofKinds.Document
                ? new List<DocumentSummary> { new() { Kind = DocumentKind.Summary, Sha256 = s_graphHashA, ByteLen = 10, Summary = string.Empty } }
                : null;

            List<StepReceiptCall>? calls = stage.After is { Count: > 0 } after
                ? Enumerable.Range(0, after.Count).Select(i => new StepReceiptCall { Id = CatalogCalls.IdOf(i), Status = CatalogCalls.Done }).ToList()
                : null;

            List<StepReceiptItem>? items = null;
            if (stage.ForEach is not null)
            {
                // Cover up to 2 targets when undoing a partial-failure run so AllDone succeeds.
                var itemCount = stage.OnlyOnFail ? 2 : 1;
                items = Enumerable.Range(0, itemCount)
                    .Select(i => new StepReceiptItem { Id = CatalogTargets.IdOf(i), Status = CatalogTargets.Succeeded })
                    .ToList();
            }

            var checks = CallsOf(stage).SelectMany(c => c.Checks ?? new()).ToHashSet(StringComparer.Ordinal);
            bool? tests = stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Tests) ? true : null;
            bool? lint = stage.ProofKind is CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Lint) ? true : null;
            bool? review = stage.Seats is null && (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved) ? true : null;
            StepVotes? votes = stage.Seats is not null ? new StepVotes { Approved = stage.Seats.Count, Rejected = 0, Undecided = 0 } : null;
            ActionOutcome? action = stage.Call is not null || stage.ProofKind == CatalogProofKinds.ActionDone || (stage.OnlyOnFail && !string.IsNullOrWhiteSpace(stage.ActionKey))
                ? ActionOutcome.Done
                : null;

            return BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ExecutedRole = role,
                Result = stage.Seats is not null ? VoteApproved : (stage.Output?.ResultFrom is null ? wantedResult : null),
                Report = report,
                Documents = docs,
                Hashes = hashes,
                Calls = calls,
                Items = items,
                TestsPassed = tests,
                LintPassed = lint,
                ReviewApproved = review,
                Votes = votes,
                ActionOutcome = action,
                Targets = targetsCount,
            });
        }

        private static string BuildReviseReceipt(CatalogStageSpec stage, BrainRole? role)
        {
            if (stage.Seats is not null)
            {
                return BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision,
                    ExecutedRole = role,
                    Result = VoteRejected,
                    Votes = new StepVotes { Approved = 0, Rejected = stage.Seats.Count, Undecided = 0 },
                });
            }

            if (stage.After is { Count: > 0 } after && after.Any(c => c.Type == CatalogCalls.VerifyGate))
            {
                var verifyIdx = after.FindIndex(c => c.Type == CatalogCalls.VerifyGate);
                var calls = Enumerable.Range(0, after.Count)
                    .Select(i => new StepReceiptCall
                    {
                        Id = CatalogCalls.IdOf(i),
                        Status = i < verifyIdx ? CatalogCalls.Done : i == verifyIdx ? CatalogCalls.Failed : CatalogCalls.Skipped,
                    })
                    .ToList();
                return BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision,
                    ExecutedRole = role,
                    Calls = calls,
                });
            }

            var checks = CallsOf(stage).SelectMany(c => c.Checks ?? new()).ToHashSet(StringComparer.Ordinal);
            return BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision,
                ExecutedRole = role,
                ReviewApproved = stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved ? false : null,
                TestsPassed = stage.ProofKind is CatalogProofKinds.TestsPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Tests) ? false : null,
                LintPassed = stage.ProofKind is CatalogProofKinds.LintPassed or CatalogProofKinds.TestsAndLint || checks.Contains(CatalogCalls.Lint) ? false : null,
                Documents = stage.ProofKind == CatalogProofKinds.Document
                    ? new List<DocumentSummary> { new() { Kind = DocumentKind.Summary, Sha256 = s_graphHashA, ByteLen = 10, Summary = string.Empty } }
                    : null,
                ActionOutcome = stage.ProofKind == CatalogProofKinds.ActionDone ? ActionOutcome.Done : null,
            });
        }

        private static List<StepReceiptCall> BuildDeniedCalls(List<CatalogCall> after)
        {
            var deliverIdx = after.FindIndex(c => c.Delivers);
            var targetIdx = deliverIdx >= 0 ? deliverIdx : 0;
            return Enumerable.Range(0, after.Count)
                .Select(i => new StepReceiptCall
                {
                    Id = CatalogCalls.IdOf(i),
                    Status = i < targetIdx ? CatalogCalls.Done : i == targetIdx ? CatalogCalls.Denied : CatalogCalls.Skipped,
                })
                .ToList();
        }

        private static int EndRank(CatalogGraphEnd end) => end.Kind switch
        {
            DesktopDirectiveKinds.Complete => 0,
            DesktopDirectiveKinds.NotDelivered => 1,
            DesktopDirectiveKinds.Escalate => 2,
            DesktopDirectiveKinds.Halt => 3,
            _ => 4,
        };

        private static CatalogGraphStage DescribeStage(CatalogStageSpec stage)
        {
            string? localFlow = null;
            if (stage.Call is { Type: CatalogCalls.TrackerAction, Key: CatalogCalls.LocalFlowRun } call
                && call.Params?.TryGetValue(CatalogCalls.LocalFlow, out var flowEl) == true
                && flowEl.ValueKind == JsonValueKind.String)
            {
                localFlow = flowEl.GetString();
            }

            Dictionary<string, string>? outputReport = null;
            if (stage.Output?.Report is { Count: > 0 } report)
            {
                outputReport = report
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(
                        kv => kv.Key,
                        kv => kv.Value.Enum is { } vals ? $"enum({string.Join("|", vals)})"
                            : kv.Value.Count ? "count"
                            : kv.Value.Bool ? "bool"
                            : "sha256",
                        StringComparer.Ordinal);
            }

            return new CatalogGraphStage
            {
                StageId = stage.StageId,
                Title = stage.Title,
                Role = stage.Role,
                Kind = stage.Kind,
                OnlyOnFail = stage.OnlyOnFail,
                Finally = stage.Finally,
                ReadOnly = stage.ReadOnly == true,
                HumanApprovalAction = stage.HumanApprovalAction,
                Timeout = stage.Timeout,
                ProofKind = stage.ProofKind,
                ActionKey = stage.ActionKey,
                Binds = stage.Binds,
                SubFlow = stage.SubFlow is { } sf ? new CatalogGraphSubFlow(sf.WorkflowId, sf.Version) : null,
                LocalFlow = localFlow,
                Call = stage.Call is { } c ? new CatalogGraphCall(c.Type, c.Key, c.Checks) : null,
                After = stage.After is { Count: > 0 } a ? a.Select(x => new CatalogGraphCall(x.Type, x.Key, x.Checks)).ToList() : null,
                ForEach = stage.ForEach is { } fe ? new CatalogGraphForEach(fe.FromStage, fe.Max, fe.Mode, fe.OnError) : null,
                When = stage.When is { Count: > 0 } w ? w.Select(x => new CatalogGraphCondition(x.Input, x.Stage, x.In)).ToList() : null,
                ReadsStages = stage.Reads is { Count: > 0 } r ? r : null,
                Hash = stage.Hash is { } h ? new CatalogGraphHash(h.Lock, h.Match) : null,
                Seats = stage.Seats is { Count: > 0 } seats ? seats : null,
                Pass = stage.Pass,
                MaxRetries = stage.MaxRetries,
                OutputReport = outputReport,
            };
        }

        private sealed class RouteComparer : IEqualityComparer<CatalogGraphRoute>
        {
            public static readonly RouteComparer Instance = new();

            public bool Equals(CatalogGraphRoute? x, CatalogGraphRoute? y)
            {
                if (ReferenceEquals(x, y)) return true;
                if (x is null || y is null) return false;
                return x.From == y.From
                    && x.To == y.To
                    && x.Result == y.Result
                    && x.Choice == y.Choice
                    && x.Actor == y.Actor
                    && x.Loop == y.Loop
                    && x.IsDefault == y.IsDefault
                    && x.InUndo == y.InUndo
                    && x.InFinally == y.InFinally
                    && SeqEqual(x.Reset, y.Reset)
                    && SeqEqual(x.Skipped, y.Skipped);
            }

            public int GetHashCode(CatalogGraphRoute obj)
                => HashCode.Combine(obj.From, obj.To, obj.Result, obj.Choice, obj.Actor, obj.Loop, obj.IsDefault, obj.InUndo);

            private static bool SeqEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
                => a is null && b is null || (a is not null && b is not null && a.SequenceEqual(b, StringComparer.Ordinal));
        }
    }
}
