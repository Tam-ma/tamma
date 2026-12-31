using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>The parts of one stage that runs a flow per target, by target number. A started part is also in <see cref="CatalogTargetState.Changed"/>.</summary>
public sealed record CatalogParts
{
    /// <summary>Completed, by any attempt. Never started again while the list stays the same.</summary>
    public List<int> Done { get; init; } = new();

    /// <summary>Not completed in this attempt of the stage, which is still going on.</summary>
    public List<int> Escalated { get; init; } = new();
    public List<int> Halted { get; init; } = new();

    /// <summary>Those of <see cref="Halted"/> that a person stopped.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? Stopped { get; init; }

    /// <summary>Completed ones that a person's own choice ended. Kept with <see cref="Done"/>. Null for none, and in a run that was saved without it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? EndedByPerson { get; init; }

    /// <summary>Those of this attempt that completed with a person's answer in them and could not be used.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? PersonAnswered { get; init; }
}

/// <summary>Stages that run one child flow per target (<c>for_each</c> with <c>sub_flow</c>, engine 11).</summary>
public static partial class CatalogFlowPolicy
{
    public const string ReasonTooManyItems = "too_many_items";

    /// <summary>What the cell gives such a child itself, when its contract declares it.</summary>
    public const string InputIndex = "index";
    public const string InputCount = "count";

    /// <summary>In the receipt of a join: a completed part does not fit with the others, and a person had answered in it.</summary>
    private const string ReasonAnsweredDoesNotFit = "answered_merge_conflict";
    public static readonly IReadOnlyList<string> TargetInputs = new[] { InputIndex, InputCount };

    public static bool RunsFlowPerTarget(CatalogStageSpec stage) => stage is { SubFlow: not null, ForEach: not null };

    /// <summary>A later stage starts a flow for each target this one lists, so the cell needs their number.</summary>
    private static bool? CountsTargets(CatalogFlowState state, CatalogStageSpec stage)
        => state.Spec.Stages.Any(s => RunsFlowPerTarget(s) && ListOf(state.Spec.Stages, s) == stage.StageId) ? true : null;

    private static CatalogFlowState WithCount(CatalogFlowState state, CatalogStageSpec stage, int? count)
    {
        if (count is not { } n || CountsTargets(state, stage) is null) return state;
        var targets = state.Targets ?? new();
        return state with
        {
            Targets = targets with
            {
                Counts = new Dictionary<string, int>(targets.Counts, StringComparer.Ordinal) { [stage.StageId] = n },
                Listed = new Dictionary<string, int>(targets.Listed ?? new(), StringComparer.Ordinal) { [stage.StageId] = n },
            },
        };
    }

    private static int? CountFor(CatalogFlowState state, CatalogStageSpec stage)
        => state.Targets?.Listed?.TryGetValue(ListOf(state.Spec.Stages, stage), out var n) == true ? n : null;

    private static CatalogParts PartsOf(CatalogFlowState state, CatalogStageSpec stage) => state.Targets?.Parts?.GetValueOrDefault(stage.StageId) ?? new();

    /// <summary>The targets whose flows run now: the next one, or in parallel all that are left.</summary>
    private static List<int> RoundOf(CatalogFlowState state, CatalogStageSpec stage)
    {
        var parts = PartsOf(state, stage);
        var left = Enumerable.Range(0, CountFor(state, stage) ?? 0).Except(parts.Done).Except(parts.Escalated).Except(parts.Halted);
        return (stage.ForEach!.Mode == CatalogForEach.Parallel ? left : left.Take(1)).ToList();
    }

    private static string PartsJsonFor(CatalogFlowState state, CatalogStageSpec stage)
        => WaitForDesktopStepActivity.SubFlowsJson(
            RoundOf(state, stage).Select(n => new DesktopChildRequest(stage.SubFlow!.WorkflowId, stage.Role, SafeIssueJson(), stage.SubFlow.Inputs,
                ReadsStagesFor(state, stage), n, CountFor(state, stage))).ToList(),
            JsonSerializer.Serialize(stage.ForEach, BrainCellWire.Options),
            stage.Output is null ? null : JsonSerializer.Serialize(stage.Output, BrainCellWire.Options));

    /// <summary>
    /// Goes past a stage that has no flow to start: the number of targets is missing or does not fit, or every
    /// part is done already. That costs a step, as the stage would.
    /// </summary>
    private static CatalogFlowState PastPartsWithoutAStart(CatalogFlowState state)
    {
        while (state is { IsTerminal: false, PendingAsk: null } && state.CurrentStage is { } stage && RunsFlowPerTarget(stage))
        {
            var count = CountFor(state, stage);
            var reason = count is null ? ReasonItemsMissing : count == 0 ? ReasonNoTargets : count > stage.ForEach!.Max ? ReasonTooManyItems : null;
            var counted = state with { Steps = state.Steps + 1 };
            if (reason is not null)
            {
                state = Fail(counted, stage, reason, $"Stage '{stage.StageId}' started no flow: the number of targets is missing, zero or above its max.", canUndo: false);
                if (state.Spec.UsesRoutes) state = RouteBudget(state, stage, neverStarted: true);
            }
            else if (RoundOf(state, stage).Count == 0)
            {
                state = Budgeted(EndParts(counted with { StagesWithResult = WithResult(counted, stage) }, stage), stage);
            }
            else return state;
        }
        return state;
    }

    /// <summary>
    /// The receipt a fan-in resumes the parent with, made from the cell's own record of each child. The one
    /// thing taken from the client: a completed part could not be brought together with the others.
    /// </summary>
    /// <param name="counts">Whether the client's receipt counts. Without it nothing was brought together: the stage failed as a whole, and each part keeps how it ended.</param>
    public static string ChildrenReceiptJson(StepReceipt receipt, IReadOnlyList<DesktopChildRequest> children, IReadOnlyList<string> childIds, IReadOnlyList<DesktopChildResult> results, bool counts)
    {
        var items = children.Select((child, i) =>
        {
            var id = CatalogTargets.IdOf(child.Target!.Value);
            var ended = results.Single(r => r.InstanceId == childIds[i]);
            var person = PersonIn(ChildEnding.Of(ended, counts));
            var (status, reason) = ended.Outcome switch
            {
                OutcomeCompleted when receipt.Items!.Any(item => item.Id == id && item.ReasonCode == CatalogTargets.MergeConflict) => (CatalogTargets.Failed, person is null ? CatalogTargets.MergeConflict : ReasonAnsweredDoesNotFit),
                OutcomeCompleted => (CatalogTargets.Succeeded, person),
                OutcomeEscalated => (CatalogTargets.Failed, "failed"),
                _ => (CatalogTargets.Unknown, ended.Stopped ? ReasonCancelled : "interrupted"),
            };
            return new StepReceiptItem { Id = id, Status = status, ReasonCode = reason };
        }).ToList();
        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = counts && items.All(i => i.Status == CatalogTargets.Succeeded) ? ReceiptStatus.Succeeded : ReceiptStatus.Failed,
            Items = items,
            ReasonCode = results.Any(r => r.Refusal == ReasonUndoFailed) ? ReasonUndoFailed : results.Select(r => r.Refusal).FirstOrDefault(r => r is not null)
                ?? (counts ? null : StepErrorClassifier.WrongResult),
        });
    }

    /// <summary>The flows of one round ended. Starts the next one, or gives the stage its one result.</summary>
    /// <param name="before">The state the round started from: a round that is not the last costs no step of its own.</param>
    /// <param name="ended">The same with the step counted, for when the stage is over.</param>
    private static CatalogFlowState ApplyPartResults(CatalogFlowState before, CatalogFlowState ended, CatalogStageSpec stage, StepReceipt? receipt)
    {
        var round = RoundOf(before, stage);
        var how = round.ToLookup(n => receipt?.Items?.FirstOrDefault(i => i.Id == CatalogTargets.IdOf(n))?.Status switch
        {
            CatalogTargets.Succeeded => OutcomeCompleted,
            CatalogTargets.Failed => OutcomeEscalated,
            _ => OutcomeHalted,
        });
        var stopped = how[OutcomeHalted].Where(n => receipt?.Items?.Any(i => i.Id == CatalogTargets.IdOf(n) && i.ReasonCode == ReasonCancelled) == true).ToList();
        var joined = receipt?.ReasonCode != StepErrorClassifier.WrongResult;
        List<int> With(params string[] reasons) => round.Where(n => receipt?.Items?.Any(i => i.Id == CatalogTargets.IdOf(n) && reasons.Contains(i.ReasonCode)) == true).ToList();
        var answered = joined ? With(ReasonAnsweredDoesNotFit) : With(ReasonAnsweredDoesNotFit, ReasonEndedByPerson, ReasonAnsweredByPerson);
        var parts = PartsOf(before, stage);
        parts = new CatalogParts
        {
            // What was not brought together is not done, so a person can start it again.
            Done = joined ? parts.Done.Concat(how[OutcomeCompleted]).Order().ToList() : parts.Done,
            Escalated = parts.Escalated.Concat(how[OutcomeEscalated]).ToList(),
            Halted = parts.Halted.Concat(how[OutcomeHalted]).ToList(),
            Stopped = stopped.Count > 0 ? (parts.Stopped ?? new()).Concat(stopped).ToList() : parts.Stopped,
            EndedByPerson = Added(parts.EndedByPerson, With(ReasonEndedByPerson)),
            PersonAnswered = Added(parts.PersonAnswered, answered),
        };
        var targets = before.Targets!;
        var changed = targets.Changed.GetValueOrDefault(stage.StageId) ?? new();
        targets = targets with
        {
            Parts = new Dictionary<string, CatalogParts>(targets.Parts ?? new(), StringComparer.Ordinal) { [stage.StageId] = parts },
            // Each of these flows ran, so it may have changed something, however it ended.
            Changed = new Dictionary<string, CatalogChangedTargets>(targets.Changed, StringComparer.Ordinal)
            {
                [stage.StageId] = changed with { Targets = changed.Targets.Union(round).Order().ToList() },
            },
        };
        ended = ended with { Targets = targets };
        if (Refused(ended, stage, receipt) is { } refused) return refused;
        if (!joined) return EndParts(ended, stage, joined: false, completed: how[OutcomeCompleted].Union(parts.Done).Count() == CountFor(before, stage));

        var next = before with { Targets = targets };
        var stops = stage.ForEach!.OnError == CatalogForEach.Stop && parts.Escalated.Count + parts.Halted.Count > 0;
        return !stops && RoundOf(next, stage).Count > 0 ? next : EndParts(ended, stage);

        static List<int>? Added(List<int>? before, List<int> now) => now.Count > 0 ? (before ?? new()).Union(now).Order().ToList() : before;
    }

    /// <param name="completed">Only when not <paramref name="joined"/>: every part completed all the same.</param>
    private static CatalogFlowState EndParts(CatalogFlowState state, CatalogStageSpec stage, bool joined = true, bool completed = false)
    {
        var parts = PartsOf(state, stage);
        var result = parts.Escalated.Count > 0 ? OutcomeEscalated : parts.Halted.Count > 0 ? OutcomeHalted : joined ? OutcomeCompleted : OutcomeEscalated;
        var endedByPerson = parts.EndedByPerson?.Count == CountFor(state, stage);
        // A person may start the others again: only what is done stays on record.
        state = state with
        {
            Targets = state.Targets! with
            {
                Parts = new Dictionary<string, CatalogParts>(state.Targets.Parts ?? new(), StringComparer.Ordinal) { [stage.StageId] = new CatalogParts { Done = parts.Done, EndedByPerson = parts.EndedByPerson?.Intersect(parts.Done).ToList() is { Count: > 0 } kept ? kept : null } },
            },
        };
        return (completed ? HeldWithoutJoin(state, stage, OutcomeCompleted, endedByPerson) : null)
            ?? AfterChildren(state, stage, result, completed: result == OutcomeCompleted, stopped: parts.Stopped?.Count == parts.Halted.Count, personAnswered: parts.PersonAnswered is not null);
    }
}
