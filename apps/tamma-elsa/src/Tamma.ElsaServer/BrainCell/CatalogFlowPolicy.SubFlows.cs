using System.Text.RegularExpressions;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Stages that run another flow as a child (<c>sub_flow</c>, engine 6).</summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxSubFlowInputs = 16;
    public const int MaxSubFlowInputLength = 500;

    /// <summary>How a child without a declared outcome ended, next to <see cref="OutcomeCompleted"/>.</summary>
    public const string OutcomeEscalated = "escalated";
    public const string OutcomeHalted = "halted";

    public const string ReasonChildEscalated = "child_escalated";
    public const string ReasonChildHalted = "child_halted";
    public const string ReasonDepthLimit = "depth_limit";

    /// <summary>In the receipt of a join that does not count: a person's choice ended the child, or a person answered somewhere in it.</summary>
    private const string ReasonEndedByPerson = "ended_by_person";
    private const string ReasonAnsweredByPerson = "answered_by_person";

    private static readonly string[] s_childEndings = { OutcomeCompleted, OutcomeEscalated, OutcomeHalted };

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FlowIdPattern();

    internal static bool IsFlowId(string? id) => id is { Length: <= 64 } && FlowIdPattern().IsMatch(id);

    /// <summary>The names in <c>tamma:subflow</c>: inputs, outputs and codes.</summary>
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex SubFlowNamePattern();

    private static void ValidateSubFlows(List<CatalogStageSpec> stages, List<string> errors)
    {
        foreach (var stage in stages)
        {
            if (stage.SubFlow is not { } sub) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (!IsFlowId(sub.WorkflowId)) Error("sub_flow.workflow_id is not a flow id");
            if (!FlowVersionRange.TryParse(sub.Version, out var range) || range.ToString() != sub.Version)
                Error("sub_flow.version is x.y.z, ^x.y.z or ~x.y.z");
            if (sub.Inputs is { } inputs)
            {
                if (inputs.Count > MaxSubFlowInputs) Error($"sub_flow.inputs holds at most {MaxSubFlowInputs}");
                foreach (var (name, value) in inputs)
                {
                    if (!SubFlowNamePattern().IsMatch(name)) Error("sub_flow.inputs: an input name is lower-case letters, digits and _, at most 64, starting with a letter");
                    if (value is not { Length: <= MaxSubFlowInputLength } || value.Any(char.IsControl))
                        Error($"sub_flow.inputs: a value is fixed text of one line, at most {MaxSubFlowInputLength} characters");
                    else if (value.AsSpan().IndexOfAny('{', '}') >= 0)
                        Error("sub_flow.inputs: a value may not hold { or }; the cell passes no run-time data to a child");
                }
                if (stage.ForEach is not null)
                    foreach (var name in TargetInputs.Where(inputs.ContainsKey)) Error($"sub_flow.inputs: the cell gives '{name}' itself with for_each");
            }

            if (stage.OnlyOnFail) Error("an only_on_fail stage cannot run another flow yet");
            if (stage.Finally) Error("a finally stage cannot run another flow yet");
            if (stage.Kind is not (CatalogStageKinds.Work or CatalogStageKinds.Bookkeeping)) Error("with sub_flow, kind must be work or bookkeeping");
            foreach (var (field, set) in new (string, bool)[]
                     {
                         ("skill", stage.Skill is not null), ("allowed_tools", stage.AllowedTools is not null),
                         ("recommended_tier", stage.RecommendedTier is not null), ("brief", stage.Brief is not null),
                         ("acceptance_checks", stage.AcceptanceChecks is not null), ("output_schema", stage.OutputSchema is not null),
                         ("proof_kind", stage.ProofKind is not null), ("action_key", stage.ActionKey is not null),
                         ("human_approval_action", stage.HumanApprovalAction is not null),
                         ("human_approval_question", stage.HumanApprovalQuestion is not null),
                         ("on_revise_stage", stage.OnReviseStage is not null), ("result", stage.Result is not null), ("choices", stage.Choices is not null),
                         ("output", stage.Output is not null && stage.ForEach is null), ("hash", stage.Hash is not null),
                         ("call", stage.Call is not null), ("after", stage.After is not null), ("questions_from", stage.QuestionsFrom is not null),
                         ("seats", stage.Seats is not null), ("pass", stage.Pass is not null), ("prompt", stage.Prompt is not null),
                         ("read_only", stage.ReadOnly is not null),
                     })
                if (set) Error($"{field} cannot be used with sub_flow: the stage runs no step of its own");
            if (stage.ForEach is not null && stage.Output is { } output && output is not { Local: not null, Report: null, Rules: null, ResultFrom: null, RepairTurns: null })
                Error("with sub_flow, output has only local");
            if (stage.ReadsStages is not null) Error("reads_stages cannot be used with sub_flow; use sub_flow.reads_stages");
        }
    }

    /// <summary>
    /// The receipt a fan-in resumes the parent with. <paramref name="child"/> comes from the cell's own
    /// record, and replaces whatever the client put in <c>result</c>. A child that finished counts only
    /// when the client could take its result. If not, <c>result</c> is <c>escalated</c>, and <c>outcome</c> still says how
    /// the child ended: a stop or a question holds without the client.
    /// </summary>
    public static string ChildReceiptJson(StepReceipt receipt, DesktopChildResult child)
    {
        var taken = WaitForDesktopStepActivity.OutcomeForReceipt(ReceiptJsonFor(receipt)) == WaitForDesktopStepActivity.OutcomeSucceeded;
        var ended = ChildEnding.Of(child, taken);
        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = taken ? ReceiptStatus.Succeeded : ReceiptStatus.Failed,
            Result = ended.NotTaken ? OutcomeEscalated : ended.Result,
            Outcome = ended.NotTaken ? ended.Result : null,
            ReasonCode = child.Refusal ?? (child.Stopped ? ReasonCancelled : PersonIn(ended)),
            Targets = ended.Usable ? receipt.Targets : null,
        });
    }

    /// <summary>What a person did in children whose results nobody took; null for nothing. They ended it when their choice ended every one.</summary>
    private static string? PersonIn(params ChildEnding[] children)
    {
        var lost = children.Where(c => c.NotTaken).ToList();
        return !lost.Any(c => c.PersonAnswered) ? null : lost.All(c => c.EndedByPerson) ? ReasonEndedByPerson : ReasonAnsweredByPerson;
    }

    /// <summary>The child ended. It may have changed something already, so the stage never runs again by itself.</summary>
    private static CatalogFlowState ApplyChildResult(CatalogFlowState state, CatalogStageSpec stage, string outcome, StepReceipt? receipt)
        => Refused(state, stage, receipt)
           ?? (receipt?.Outcome is { } own ? HeldWithoutJoin(state, stage, own, receipt.ReasonCode == ReasonEndedByPerson) : null)
           ?? AfterChildren(state, stage, receipt?.Result, completed: outcome == WaitForDesktopStepActivity.OutcomeSucceeded,
               stopped: receipt?.ReasonCode == ReasonCancelled, personAnswered: receipt?.ReasonCode is ReasonEndedByPerson or ReasonAnsweredByPerson);

    /// <summary>
    /// Where the outcome of a completed child leads although the join does not count, when that still holds: this stage asks somebody, or a
    /// person's choice ended the child and stops this run too. Else null: the run would go on with a result nobody took. The way is
    /// really taken to see that, so a loop without a round left counts as what comes of it now.
    /// </summary>
    private static CatalogFlowState? HeldWithoutJoin(CatalogFlowState state, CatalogStageSpec stage, string ended, bool endedByPerson)
    {
        if (CatalogRouteKeys.IsReserved(ended) || stage.Routes?.ContainsKey(ended) != true) return null;
        var next = Take(WithResultOf(state, stage, ended), stage, ended);
        // A question or an end of a later stage is not what this result leads to.
        var asks = next.PendingAsk is not null && next.StageIndex == state.StageIndex;
        var stops = next.FailedStageId == stage.StageId
            || (next.PendingEnd is { } end ? end.StageId == stage.StageId && end.Kind != DesktopDirectiveKinds.Complete
                : next.IsTerminal && next.TerminalStageId == stage.StageId && next.TerminalKind != DesktopDirectiveKinds.Complete);
        return asks || (endedByPerson && (ended == DesktopRefusals.StoppedByPerson || stops)) ? next : null;
    }

    /// <summary>
    /// The end of the run when a person refused a push, a pull request or a merge somewhere below; else null. No route
    /// may turn that into another way to deliver, so it is not a result to route on: this run ends as not delivered too.
    /// </summary>
    private static CatalogFlowState? Refused(CatalogFlowState state, CatalogStageSpec stage, StepReceipt? receipt)
        => WithRefusal(state, stage, receipt) is { } refused ? End(refused, DesktopDirectiveKinds.NotDelivered, ReasonDeclined, null) : null;

    private static CatalogFlowState? WithRefusal(CatalogFlowState state, CatalogStageSpec stage, StepReceipt? receipt)
    {
        if (receipt?.ReasonCode is not (ReasonDeclined or ReasonUndoFailed)) return null;
        var undoFailed = receipt.ReasonCode == ReasonUndoFailed;
        return state with
        {
            DeliveryRefused = true,
            UndoFailedStageId = undoFailed ? stage.StageId : null,
            UndoFailedReasonCode = undoFailed ? ReasonUndoFailed : null,
        };
    }

    /// <summary>The refusal the flows a run started have on record, for a parent that ends before it could take their results; null when there is none.</summary>
    public static string? RefusalReceiptJson(IReadOnlyCollection<string?> refusals)
        => (refusals.Contains(ReasonUndoFailed) ? ReasonUndoFailed : refusals.FirstOrDefault(r => r is not null)) is { } reason
            ? BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = reason })
            : null;

    /// <param name="stopped">Nothing but a person stopped what was started. A <c>halted</c> route that is <c>halt</c>, or leads to an ask the Orchestrator may answer, then passes that on.</param>
    /// <param name="personAnswered">A person answered in a child whose result cannot be used, so what comes of that is theirs to say.</param>
    private static CatalogFlowState AfterChildren(CatalogFlowState state, CatalogStageSpec stage, string? result, bool completed, bool stopped, bool personAnswered = false)
    {
        var halted = result == OutcomeHalted;
        var notFinished = new Cause(halted ? OutcomeHalted : OutcomeEscalated, halted ? ReasonChildHalted : ReasonChildEscalated,
            $"The flow started by stage '{stage.StageId}' did not finish.",
            Stops: halted && stopped && RouteFor(stage, OutcomeHalted)?.Kind == CatalogRouteKind.Halt, ChildStopped: halted && stopped, PersonOnly: personAnswered);
        if (state.Spec.UsesRoutes)
        {
            var known = result is not (null or OutcomeEscalated or OutcomeHalted) && !CatalogRouteKeys.IsReserved(result)
                && stage.Routes?.ContainsKey(result) == true;
            return known
                ? Take(WithResultOf(state, stage, result!), stage, result!)
                : Take(WithResultOf(state, stage, notFinished.Key), stage, notFinished);
        }
        return completed
            ? AdvanceToNextStage(state)
            : Fail(state, stage, notFinished.Reason!, notFinished.Message);
    }

    /// <summary>
    /// A run at the deepest level starts no child: the stage takes its <c>depth_limit</c> route instead,
    /// and costs a step. The checker refuses such flows, so this only stops one that got past it.
    /// </summary>
    private static CatalogFlowState AtDepthLimit(CatalogFlowState state)
    {
        while (state is { IsTerminal: false, PendingAsk: null } && state.Depth >= BrainFlowSubflows.MaxDepth
               && state.CurrentStage is { SubFlow: not null } stage)
        {
            var message = $"Stage '{stage.StageId}' would start a flow below level {BrainFlowSubflows.MaxDepth}.";
            var counted = state with { Steps = state.Steps + 1 };
            state = Budgeted(state.Spec.UsesRoutes
                // The child never ran, so there is nothing of this stage to undo.
                ? Take(counted, stage, new Cause(CatalogRouteKeys.DepthLimit, ReasonDepthLimit, message, CanUndo: false))
                : Terminal(counted, DesktopDirectiveKinds.Halt, ReasonDepthLimit, message), last: null);
        }
        return state;
    }
}
