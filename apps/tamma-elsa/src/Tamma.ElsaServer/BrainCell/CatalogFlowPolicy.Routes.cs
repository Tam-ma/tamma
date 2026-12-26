using System.Text.Json;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Routing for versions that use <c>routes</c> and the fields that go with it (engine 5). Versions
/// without them never get here: <see cref="CatalogFlowSpec.UsesRoutes"/> decides once per call.
/// </summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxLoops = 8;
    public const int MaxLoopCount = 10;
    public const int MaxOutcomes = 16;
    public const int MaxRoutes = 16;
    public const int MaxResults = 16;
    public const int MaxChoices = 6;
    public const int MaxChoiceLabel = 40;
    public const int MaxElses = 3;
    public const int MaxFinallyStages = 2;

    /// <summary>The one value of <c>timeout</c>, on a gate or an ask.</summary>
    public const string NoTimeout = "none";

    /// <summary>The outcome of a run that goes past its last stage. Every flow has it.</summary>
    public const string OutcomeCompleted = "completed";

    public const string ReasonResultNotDeclared = "result_not_declared";
    public const string ReasonLoopCap = "loop_cap_reached";
    public const string ReasonAborted = "aborted_by_person";
    public const string ReasonEscalated = "escalated_by_flow";
    public const string ReasonHalted = "halted_by_flow";
    /// <summary>A person's own choice led to <c>halt</c>. The client then says that the person stopped the run.</summary>
    public const string ReasonCancelled = "cancelled";
    public const string ReasonAsked = "asked_by_flow";

    public const string ChoiceRetry = "retry";
    public const string ChoiceAbort = "abort";
    public const string ChoiceDeny = "deny";

    /// <summary>Stands for the end of the run in the checker's graph.</summary>
    private const int TheEnd = -1;

    /// <summary>The key of a route a person picked, whatever the choice is called.</summary>
    private const string ChoiceKey = "choice";

    // ── Taking a route ──────────────────────────────────────────────────

    /// <summary>What sends the run on: the route key that fired, and why.</summary>
    /// <param name="CanUndo">False when the stage's action never happened.</param>
    /// <param name="ByPerson">True when a person picked this route, and not the Orchestrator.</param>
    /// <param name="Stops">True when a person stopped the run: what they picked is itself <c>halt</c>, not a loop that then ran out, or they stopped the flow this one started.</param>
    /// <param name="NeverStarted">Why the step did not even start, if so: then only the undo of earlier work may run.</param>
    /// <param name="Declined">A person said no to an approval. It stays set through a loop that ran out.</param>
    /// <param name="ChildStopped">Nothing but a person stopped the flow this stage started. It stays set likewise.</param>
    /// <param name="Question">The question that was answered (<see cref="QuestionOf"/>), if one was.</param>
    private sealed record Cause(string Key, string? Reason, string Message, bool CanUndo = true, bool ByPerson = false, bool Stops = false, string? NeverStarted = null,
        bool Declined = false, bool ChildStopped = false, string? Question = null);

    private static CatalogFlowState ResultNotDeclared(CatalogFlowState state, CatalogStageSpec stage, bool mayRetry)
        => FailOrRetry(state, stage, ReasonResultNotDeclared, $"Stage '{stage.StageId}' did not report one of its declared results.", mayRetry);

    /// <summary>The key for a receipt whose step did not run to its end; null when it did.</summary>
    private static string? UnfinishedKey(string outcome, StepReceipt receipt)
    {
        if (outcome == WaitForDesktopStepActivity.OutcomeDenied || receipt.ActionOutcome == ActionOutcome.Denied)
            return CatalogRouteKeys.Denied;
        if (outcome == WaitForDesktopStepActivity.OutcomeNeedsApproval || receipt.ActionOutcome == ActionOutcome.NeedsApproval)
            return CatalogRouteKeys.NeedsApproval;
        return outcome == WaitForDesktopStepActivity.OutcomeBlocked || receipt.Status == ReceiptStatus.Blocked
            ? CatalogRouteKeys.Blocked
            : null;
    }

    private static CatalogFlowState Take(CatalogFlowState state, CatalogStageSpec stage, string key)
    {
        var next = Take(state, stage, CauseOf(stage, key));
        // The step succeeded and the run went on. A result that only leads to a question here again is no progress.
        return (key == CatalogRouteKeys.Pass || !CatalogRouteKeys.IsReserved(key)) && next.StageIndex != state.StageIndex && next.PendingAsk is null
            ? next with { AutomaticRetries = null }
            : next;
    }

    private static Cause CauseOf(CatalogStageSpec stage, string key)
        => key switch
        {
            CatalogRouteKeys.Blocked => new Cause(key, "blocked", $"Stage '{stage.StageId}' reported blocked."),
            CatalogRouteKeys.Denied => new Cause(key, "blocked", $"The action of stage '{stage.StageId}' was refused.", CanUndo: false),
            CatalogRouteKeys.NeedsApproval => new Cause(key, "approval_missing",
                $"Stage '{stage.StageId}' returned while its action still needs approval.", CanUndo: false),
            _ => new Cause(key, null, $"Stage '{stage.StageId}' sent the run here."),
        };

    private static CatalogFlowState Take(CatalogFlowState state, CatalogStageSpec stage, string key, string reason, string message)
        => Take(state, stage, new Cause(key, reason, message));

    private static CatalogFlowState Take(CatalogFlowState state, CatalogStageSpec stage, Cause cause)
        => Take(state, stage, cause, RouteFor(stage, cause.Key));

    /// <summary>
    /// The one way onto a route, a person's choice included: finally stages and undos have their own
    /// rules, and those come before whatever the route says.
    /// </summary>
    private static CatalogFlowState Take(CatalogFlowState state, CatalogStageSpec stage, Cause cause, CatalogRoute? route)
    {
        // Whatever a finally stage reports, the run goes on to the end it already has.
        if (state.PendingEnd is not null)
        {
            var next = NextFinally(state.Spec.Stages, state.StageIndex);
            return next == TheEnd ? Finish(state) : MoveTo(state, next);
        }
        if (state.FailedStageId is not null) return TakeInUndo(state, stage, cause, route?.Kind);
        if (route is not null) return Follow(state, stage, cause, route);

        // Without a route of its own the run waits for the person: no answer yet is no reason to end it.
        var waits = stage.TimeoutSeconds is not > 0;
        switch (cause.Key)
        {
            case CatalogRouteKeys.Pass:
                return Follow(state, stage, cause, CatalogRoute.Of(CatalogRouteKind.Next));
            case CatalogRouteKeys.Blocked:
                return Follow(state, stage, cause, new CatalogRoute { Kind = CatalogRouteKind.Ask, Ask = new CatalogAsk { NoTimeout = waits } });
            case CatalogRouteKeys.NeedsApproval:
                return state with
                {
                    PendingAsk = new CatalogPendingAsk { Key = cause.Key, ReasonCode = cause.Reason!, Approval = true, CanUndo = false, NoTimeout = waits },
                };
            // A gate comes after the work it guards, so a "no" or no answer is a failure when the gate has a route for one.
            case CatalogRouteKeys.HashChanged when cause.CanUndo:
            case CatalogRouteKeys.TimedOut when stage.IsGate:
            case CatalogRouteKeys.Denied when stage.IsGate && RouteFor(stage, CatalogRouteKeys.Failed) is not null:
                return Take(state, stage, cause with { Key = CatalogRouteKeys.Failed });
            // It was noticed before the step started, so there is nothing to undo.
            case CatalogRouteKeys.HashChanged:
                return End(state, DesktopDirectiveKinds.Escalate, cause.Reason, cause.Message);
            case CatalogRouteKeys.DepthLimit:
                return End(state, DesktopDirectiveKinds.Halt, cause.Reason, cause.Message);
            // An approval before a step: the step never started, so there is nothing to undo.
            case CatalogRouteKeys.TimedOut:
                return End(state, DesktopDirectiveKinds.Halt, cause.Reason, cause.Message);
            case CatalogRouteKeys.Denied:
                return End(state, cause.Reason == ReasonDeclined ? DesktopDirectiveKinds.NotDelivered : DesktopDirectiveKinds.Escalate,
                    cause.Reason, cause.Message);
            default:
                return End(state, DesktopDirectiveKinds.Escalate, cause.Reason, cause.Message);
        }
    }

    /// <summary>The route the flow gives for a key. <c>on_fail</c> is another spelling of <c>failed</c>.</summary>
    private static CatalogRoute? RouteFor(CatalogStageSpec stage, string key)
        => stage.Routes?.GetValueOrDefault(key)
           ?? (key == CatalogRouteKeys.Failed && stage.OnFail is { } onFail ? CatalogRoute.To(onFail.Goto) : null);

    private static CatalogFlowState Follow(CatalogFlowState state, CatalogStageSpec stage, Cause cause, CatalogRoute route)
    {
        switch (route.Kind)
        {
            case CatalogRouteKind.Next:
                return Arrive(state, NextNormal(state.Spec.Stages, state.StageIndex));

            case CatalogRouteKind.Goto:
                return FollowGoto(state, stage, cause, route);

            case CatalogRouteKind.End:
                state = WithAccepted(state, stage, route);
                if (route.Target == OutcomeCompleted) return End(state, DesktopDirectiveKinds.Complete, null, null, nextFlow: route.NextFlow);
                return End(state, IsCompleteOutcome(state.Spec, route.Target) ? DesktopDirectiveKinds.Complete : DesktopDirectiveKinds.Escalate,
                    route.Target, $"The run ended as '{route.Target}'.", route.Target, route.NextFlow);

            case CatalogRouteKind.Halt when cause.Stops:
                return End(state, DesktopDirectiveKinds.Halt, ReasonCancelled, $"A person stopped the run at stage '{stage.StageId}'.");

            case CatalogRouteKind.Halt:
                return End(state, DesktopDirectiveKinds.Halt, ReasonHalted,
                    cause.Reason is null ? $"Stage '{stage.StageId}' stopped the run." : $"{cause.Message} ({cause.Reason})");

            // The Orchestrator does not start again what a person stopped.
            case CatalogRouteKind.Ask when cause.ChildStopped && route.Ask?.Orchestrator == true:
                return End(state, DesktopDirectiveKinds.Halt, ReasonCancelled, $"A person stopped the flow of stage '{stage.StageId}'.");

            case CatalogRouteKind.Ask:
                var isRiskyCause = cause.Reason is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied;
                var askReason = isRiskyCause ? cause.Reason! : route.Ask?.Reason ?? cause.Reason ?? cause.NeverStarted ?? ReasonAsked;
                var routed = LastingErrorRouter.Route(askReason, orchestratorAuthorized: route.Ask?.Orchestrator == true && !cause.Declined);
                if (routed.Target == LastingErrorTarget.Stop)
                    return End(state, DesktopDirectiveKinds.Escalate, routed.ReasonCode, cause.Message);
                var isRiskyStop = isRiskyCause || routed.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied;
                return state with
                {
                    PendingAsk = new CatalogPendingAsk
                    {
                        Key = cause.Key,
                        ReasonCode = routed.ReasonCode,
                        // For risky_action_unverified / action_already_applied, NEVER offer blind retry (Point 5):
                        // only check_again, confirm_done (person-only), or abort.
                        Choices = isRiskyStop ? null : route.Ask?.Choices,
                        CanUndo = cause.CanUndo,
                        NeverStarted = cause.NeverStarted is not null,
                        NoTimeout = route.Ask?.NoTimeout == true,
                        Orchestrator = routed.Target == LastingErrorTarget.Orchestrator,
                        RiskyDoubt = isRiskyStop,
                        QuestionsFrom = route.Ask?.QuestionsFrom,
                    },
                };

            case CatalogRouteKind.Retry:
                // Never repeat an external action automatically when it was already applied or cannot be verified.
                if (!cause.ByPerson && cause.Reason is StepErrorClassifier.ActionAlreadyApplied or StepErrorClassifier.RiskyActionUnverified)
                    return Follow(state, stage, cause, new CatalogRoute { Kind = CatalogRouteKind.Ask, Ask = new CatalogAsk { Reason = cause.Reason, NoTimeout = stage.TimeoutSeconds is not > 0 } });
                var attempts = new Dictionary<string, int>(state.Attempts, StringComparer.Ordinal);
                // Only a person starts the attempts over. For the Orchestrator this is one of them.
                if (cause.ByPerson) attempts.Remove(stage.StageId);
                else attempts[stage.StageId] = attempts.GetValueOrDefault(stage.StageId) + 1;
                if (cause.ByPerson && route.Attempts is not null) attempts[stage.StageId] = stage.MaxRetries;
                // Noted here and not where the answer is read: an else may lead here too.
                if (!cause.ByPerson && stage.MaxRetries == 0 && cause.Question is { } question)
                    state = state with { AutomaticRetries = (state.AutomaticRetries ?? new()).Append(question).ToList() };
                return NewAttempt(state, stage.StageId) with { Attempts = attempts };

            default:
                return End(state, DesktopDirectiveKinds.Escalate,
                    cause.ByPerson ? ReasonAborted : cause.Reason ?? ReasonEscalated, cause.Message);
        }
    }

    private static CatalogFlowState FollowGoto(CatalogFlowState state, CatalogStageSpec stage, Cause cause, CatalogRoute route)
    {
        var counts = new Dictionary<string, int>(state.LoopCounts ?? new(), StringComparer.Ordinal);
        if (cause.ByPerson)
            foreach (var reset in route.Reset ?? new()) counts.Remove(reset);
        if (route.Loop is { } loop)
        {
            // Without a cap only a person's own choice goes round again.
            var open = cause.ByPerson && state.Spec.Loops?.GetValueOrDefault(loop) is { Max: null };
            if (!open && !HasRoundLeft(state.Spec, counts, loop))
            {
                if (route.Else is not null) return Follow(state, stage, cause, route.Else);
                var capped = cause with
                {
                    Key = CatalogRouteKeys.Failed,
                    Reason = ReasonLoopCap,
                    Message = $"Stage '{stage.StageId}' used up loop '{loop}'.",
                    ByPerson = false,
                };
                // The failed route itself hit the cap: it cannot be its own way out.
                return cause.Key == CatalogRouteKeys.Failed
                    ? End(state, DesktopDirectiveKinds.Escalate, capped.Reason, capped.Message)
                    : Take(state, stage, capped);
            }
            counts[loop] = counts.GetValueOrDefault(loop) + 1;
        }

        var target = IndexOf(state.Spec.Stages, route.Target);
        // Only here: a goto whose loop ran out was not taken, and its else speaks for itself.
        var moved = WithAccepted(state, stage, route) with { LoopCounts = counts.Count > 0 ? counts : null };
        if (!state.Spec.Stages[target].OnlyOnFail) return Arrive(moved, target);
        var reason = cause.Reason ?? cause.NeverStarted ?? CatalogRouteKeys.Failed;
        if (cause.NeverStarted is not null) target = UndoOfEarlierWork(state, stage, target);
        return target == TheEnd ? End(moved, DesktopDirectiveKinds.Escalate, reason, cause.Message) : EnterUndo(moved, stage, target, reason);
    }

    /// <summary>Notes the stage when the route that is taken from it accepts open findings.</summary>
    private static CatalogFlowState WithAccepted(CatalogFlowState state, CatalogStageSpec stage, CatalogRoute route)
        => !route.AcceptsOpenFindings || state.AcceptedOpenFindings?.Contains(stage.StageId, StringComparer.Ordinal) == true
            ? state
            : state with { AcceptedOpenFindings = (state.AcceptedOpenFindings ?? new()).Append(stage.StageId).ToList() };

    /// <summary>The loop has a max and is not at it yet.</summary>
    private static bool HasRoundLeft(CatalogFlowSpec spec, IReadOnlyDictionary<string, int>? counts, string loop)
        => (counts?.GetValueOrDefault(loop) ?? 0) < (spec.Loops?.GetValueOrDefault(loop)?.Max ?? 0);

    /// <summary>
    /// For a step that never started: the first undo stage from <paramref name="from"/> on that belongs to
    /// something that did run. That is where the failed route of an earlier stage leads, or the <c>for_each</c>
    /// it undoes. A gate's failed route is about the work before the gate.
    /// </summary>
    private static int UndoOfEarlierWork(CatalogFlowState state, CatalogStageSpec stage, int from)
    {
        var stages = state.Spec.Stages;
        var before = stages.Take(IndexOf(stages, stage.StageId)).ToList();
        for (var undo = from; undo != TheEnd; undo = NextInUndo(stages, undo))
        {
            if (stages.Any(s => Ran(s) && (UndoOf(stages, s) == undo || (s.ForEach is not null && stages[undo].ForEach?.FromStage == s.StageId)))
                || before.Where((s, i) => s.IsGate && !WasSkipped(state, s.StageId) && UndoOf(stages, s) == undo && before.Take(i).Any(Ran)).Any())
                return undo;
        }
        return TheEnd;

        bool Ran(CatalogStageSpec s) => state.StagesWithResult.Contains(s.StageId, StringComparer.Ordinal);
    }

    /// <summary>The undo stage for a pause that nobody could answer.</summary>
    private static int UndoAfter(CatalogFlowState state, CatalogStageSpec stage, CatalogPendingAsk ask)
        => (ask.CanUndo || ask.NeverStarted) && UndoOf(state.Spec.Stages, stage) is var undo and not TheEnd
            ? ask.NeverStarted ? UndoOfEarlierWork(state, stage, undo) : undo
            : TheEnd;

    private static CatalogFlowState MoveTo(CatalogFlowState state, int index)
        => state with { StageIndex = index, CurrentStageApproved = false };

    private static CatalogFlowState EnterUndo(CatalogFlowState state, CatalogStageSpec failed, int target, string reason)
        => MoveTo(state, target) with { FailedStageId = failed.StageId, FailedReasonCode = reason };

    /// <summary>
    /// Inside an undo the run only moves on to the next undo stage or stops. It counts as undone only
    /// when every undo stage it went through succeeded.
    /// </summary>
    private static CatalogFlowState TakeInUndo(CatalogFlowState state, CatalogStageSpec stage, Cause cause, CatalogRouteKind? route)
    {
        var passed = cause.Key == CatalogRouteKeys.Pass
            || (!FiresItself(stage, cause.Key) && route == CatalogRouteKind.Next);
        if (!passed)
        {
            state = state with
            {
                UndoFailedStageId = state.UndoFailedStageId ?? stage.StageId,
                UndoFailedReasonCode = state.UndoFailedReasonCode ?? cause.Reason ?? ReasonEscalated,
            };
        }

        var goOn = passed ? route is null or CatalogRouteKind.Next : route == CatalogRouteKind.Next;
        var next = goOn ? NextInUndo(state.Spec.Stages, state.StageIndex) : TheEnd;
        if (next != TheEnd) return MoveTo(state, next);

        var kind = route == CatalogRouteKind.Halt ? DesktopDirectiveKinds.Halt : DesktopDirectiveKinds.Escalate;
        return state.UndoFailedStageId is { } undo
            ? End(state, kind, ReasonUndoFailed,
                $"Stage '{state.FailedStageId}' failed ({state.FailedReasonCode}), and undo stage '{undo}' failed too ({state.UndoFailedReasonCode}).")
            : End(state, kind, ReasonFailedAndUndone,
                $"Stage '{state.FailedStageId}' failed ({state.FailedReasonCode}). Its undo steps succeeded.");
    }

    /// <summary>Ends the run, after its finally stages when it has any.</summary>
    private static CatalogFlowState End(CatalogFlowState state, string kind, string? reason, string? message, string? outcome = null, string? nextFlow = null)
    {
        var first = NextFinally(state.Spec.Stages, -1);
        var end = new CatalogPendingEnd(kind, state.CurrentStageId, reason, message, outcome, nextFlow);
        return first == TheEnd ? Close(state, end) : MoveTo(state, first) with { PendingEnd = end };
    }

    private static CatalogFlowState Finish(CatalogFlowState state) => Close(state, state.PendingEnd!);

    /// <summary>
    /// Every ending but a lost client passes here. A run in an undo has failed, so it can never end as
    /// complete. One that recovered on a normal stage, or that a person let go on, is not in an undo.
    /// </summary>
    private static CatalogFlowState Close(CatalogFlowState state, CatalogPendingEnd end)
    {
        // A person said no to a push, a pull request or a merge. No route and no failed undo makes that anything else.
        if (state.DeliveryRefused)
        {
            const string refused = "A push, a pull request or a merge was refused.";
            end = state.UndoFailedStageId is { } undo
                ? end with { Kind = DesktopDirectiveKinds.NotDelivered, ReasonCode = ReasonUndoFailed, Message = $"{refused} Its undo failed at stage '{undo}' ({state.UndoFailedReasonCode}).", Outcome = null }
                : end with { Kind = DesktopDirectiveKinds.NotDelivered, ReasonCode = ReasonDeclined, Message = refused, Outcome = null };
        }
        if (end.Kind == DesktopDirectiveKinds.Complete && state.FailedStageId is not null)
        {
            end = end with
            {
                Kind = DesktopDirectiveKinds.Escalate,
                ReasonCode = state.FailedReasonCode,
                Message = $"Stage '{state.FailedStageId}' failed ({state.FailedReasonCode}).",
                Outcome = null,
            };
        }
        return state with
        {
            TerminalKind = end.Kind, TerminalStageId = end.StageId, ReasonCode = end.ReasonCode, Message = end.Message, EndOutcome = end.Outcome,
            EndNextFlow = end.Kind == DesktopDirectiveKinds.Complete ? end.NextFlow : null,
        };
    }

    /// <summary>
    /// Stops the run before a step it has no budget for. A pause for a person and a gate cost
    /// nothing, and the budget never cuts an undo or the finally stages short.
    /// </summary>
    /// <param name="last">The stage whose undo runs then; null when its action never happened.</param>
    /// <param name="neverStarted">The step of that stage did not even start, so only the undo of earlier work runs.</param>
    private static CatalogFlowState RouteBudget(CatalogFlowState state, CatalogStageSpec? last, bool neverStarted = false)
    {
        if (state.IsTerminal || state.PendingEnd is not null || state.FailedStageId is not null || state.PendingAsk is not null
            || state.Steps < state.Spec.MaxSteps || state.CurrentStage is not { IsGate: false })
            return state;

        const string reason = "step_budget_exhausted";
        var undo = last is null ? TheEnd : UndoOf(state.Spec.Stages, last);
        if (neverStarted && undo != TheEnd) undo = UndoOfEarlierWork(state, last!, undo);
        return last is not null && undo != TheEnd
            ? EnterUndo(state, last, undo, reason)
            : End(state, DesktopDirectiveKinds.Halt, reason, $"Step budget ({state.Spec.MaxSteps}) exhausted.");
    }

    /// <summary>The first undo stage a stage's failed route can lead to.</summary>
    private static int UndoOf(List<CatalogStageSpec> stages, CatalogStageSpec stage)
    {
        return Find(RouteFor(stage, CatalogRouteKeys.Failed));

        int Find(CatalogRoute? route)
        {
            if (route is null) return TheEnd;
            if (route.Kind == CatalogRouteKind.Goto && IndexOf(stages, route.Target) is var target and >= 0 && stages[target].OnlyOnFail)
                return target;
            if (Find(route.Else) is var other and not TheEnd) return other;
            foreach (var choice in route.Ask?.Choices?.Values ?? Enumerable.Empty<CatalogRoute>())
                if (Find(choice) is var found and not TheEnd) return found;
            return TheEnd;
        }
    }

    // ── Waiting for a person ────────────────────────────────────────────

    private static CatalogFlowState RouteHumanResponse(CatalogFlowState state, CatalogStageSpec stage, bool timedOut, string? choice, bool byPerson, bool byOrchestrator)
    {
        var expired = new Cause(CatalogRouteKeys.TimedOut, "wait_expired", $"The wait at stage '{stage.StageId}' was not answered in time.",
            // Before a step, the step never started.
            CanUndo: stage.IsGate);
        var id = choice?.ToLowerInvariant() ?? string.Empty;

        if (!timedOut && CatalogFillReasons.IsKnown(id) && WaitTextOf(state, stage) is not null) return NotShown(state, stage, id);

        if (state.PendingAsk is { } ask)
        {
            // Whatever a person picks here instead of trying again leaves the push, pull request or merge refused.
            var refusing = state.DeliveryRefused || (ask.Key == CatalogRouteKeys.NeedsApproval && Delivers(stage));
            var answered = state with { PendingAsk = null, DeliveryRefused = false };
            if (timedOut)
            {
                return UndoAfter(state, stage, ask) is var undo and not TheEnd
                    ? EnterUndo(answered, stage, undo, expired.Reason!)
                    : End(answered, DesktopDirectiveKinds.Halt, expired.Reason, expired.Message);
            }
            // Round-4 Point 5: open risky-action doubt (saved independently of the flow's route):
            // only check_again, confirm_done (person-only), or abort — never blind retry.
            if (ask.RiskyDoubt || ask.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied)
            {
                if (id == AutomaticAnswers.ChoiceCheckAgain)
                {
                    if (byPerson)
                        return answered with { AutomaticRetries = null, ForceEffectCheck = true };
                    if (byOrchestrator && MayPickItself(state, stage, ask, id))
                        return answered with
                        {
                            AutomaticRetries = (answered.AutomaticRetries ?? new()).Append(QuestionOf(stage, ask)).Distinct(StringComparer.Ordinal).ToList(),
                            ForceEffectCheck = true,
                        };
                    return state;
                }
                if (id == AutomaticAnswers.ChoiceConfirmDone && byPerson)
                {
                    // Do not silently bypass stages that require structured proof/output/votes/targets that were not reported.
                    var hasUnverifiedStepOutputs = stage.ProofKind is not null && stage.ProofKind != CatalogProofKinds.ActionDone
                        || stage.Output is not null || stage.Result is not null || stage.Seats is not null || stage.ForEach is not null;
                    if (hasUnverifiedStepOutputs)
                        return End(answered, DesktopDirectiveKinds.Escalate, ask.ReasonCode,
                            $"Person confirmed external action at stage '{stage.StageId}', but required stage checks/outputs could not be verified.");
                    return Take(answered with { AutomaticRetries = null }, stage, CatalogRouteKeys.Pass);
                }
                if (id == ChoiceAbort && byPerson)
                    return End(answered, DesktopDirectiveKinds.Escalate, ask.ReasonCode, $"Stage '{stage.StageId}' stopped ({ask.ReasonCode}).");
                return state;
            }
            // Also when the wait was marked by an earlier cell. The person is asked, with the options marked as they are now.
            if (!byPerson && !(byOrchestrator && MayPickItself(state, stage, ask, id))) return state;
            if (byPerson) answered = answered with { AutomaticRetries = null };
            if (ask.Approval && id == ChoiceDeny)
                return Decline(answered, stage);
            // An answer that was not offered changes nothing: the person is asked again.
            return AskRoutes(ask).TryGetValue(id, out var picked)
                ? Take(answered with { DeliveryRefused = refusing && picked.Kind != CatalogRouteKind.Retry }, stage,
                    Picked(ask.CanUndo, picked) with { NeverStarted = ask.NeverStarted ? ask.ReasonCode : null, Question = QuestionOf(stage, ask) }, picked)
                : state;
        }

        if (timedOut) return Take(state, stage, expired);
        // A gate and an approval are the person's: anybody else's answer changes nothing.
        if (!byPerson) return state;
        if (stage.Binds is { } name)
        {
            // The checker sees to it that the hash is there. If not, a "yes" would be a yes to nothing.
            if (KeptHash(state, name) is null && id != ChoiceDecline)
                return Take(state, stage, CatalogRouteKeys.Failed, ReasonHashMissing, $"Stage '{stage.StageId}' has no locked hash to approve.");
            if (stage.Choices?.ContainsKey(id) ?? id is ChoiceApprove or ChoiceDecline) state = WithBoundAnswer(state, stage, id);
        }
        if (stage.Choices is { } choices)
        {
            return choices.ContainsKey(id) && stage.Routes?.GetValueOrDefault(id) is { } route
                ? Take(WithAnswers(state, stage), stage, Picked(canUndo: true, route), route)
                : state;
        }
        if (id != ChoiceApprove) return Decline(state, stage);
        return stage.IsGate ? Take(WithAnswers(state, stage), stage, CatalogRouteKeys.Pass) : state with { CurrentStageApproved = true };

        Cause Picked(bool canUndo, CatalogRoute to)
            => new(ChoiceKey, null, $"{(byPerson ? "A person" : "The Orchestrator")} answered at stage '{stage.StageId}'.", canUndo, ByPerson: byPerson,
                Stops: byPerson && to.Kind == CatalogRouteKind.Halt);
    }

    private static CatalogFlowState Decline(CatalogFlowState state, CatalogStageSpec stage)
        => Take(state with { DeliveryRefused = Delivers(stage) }, stage,
            new Cause(CatalogRouteKeys.Denied, ReasonDeclined, $"Approval declined at stage '{stage.StageId}'.", CanUndo: stage.IsGate, Declined: true));

    private static IReadOnlyDictionary<string, CatalogRoute> AskRoutes(CatalogPendingAsk ask)
        => (ask.RiskyDoubt || ask.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied)
            ? new Dictionary<string, CatalogRoute>
            {
                [AutomaticAnswers.ChoiceCheckAgain] = CatalogRoute.Of(CatalogRouteKind.Ask),
                [AutomaticAnswers.ChoiceConfirmDone] = CatalogRoute.Of(CatalogRouteKind.Next),
                [ChoiceAbort] = CatalogRoute.Of(CatalogRouteKind.Escalate),
            }
            : ask.Choices ?? (ask.Approval
            ? new Dictionary<string, CatalogRoute>
            {
                [ChoiceApprove] = CatalogRoute.Of(CatalogRouteKind.Retry),
                [ChoiceDeny] = CatalogRoute.Of(CatalogRouteKind.Escalate), // Handled as a refused action.
            }
            : new Dictionary<string, CatalogRoute>
            {
                [ChoiceRetry] = CatalogRoute.Of(CatalogRouteKind.Retry),
                [ChoiceAbort] = CatalogRoute.Of(CatalogRouteKind.Escalate),
            });

    private static CatalogApprovalWait AskWaitOf(CatalogFlowState state, CatalogStageSpec stage, CatalogPendingAsk ask, int timeout)
    {
        var approval = ask.Key == CatalogRouteKeys.NeedsApproval;
        var riskyDoubt = ask.RiskyDoubt || ask.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied;
        return new CatalogApprovalWait(
            $"ask-{stage.StageId}-{state.WaitSeq + 1}",
            stage.StageId,
            approval ? stage.HumanApprovalAction ?? stage.ActionKey ?? stage.Call?.Key ?? stage.StageId : string.Empty,
            approval ? $"'{stage.Title}' needs your approval. Allow it?"
                : riskyDoubt ? AutomaticAnswers.FormatLastingErrorQuestion(stage.StageId, ask.ReasonCode)
                : $"'{stage.Title}' needs a decision ({ask.ReasonCode}). What should happen next?",
            OptionsJsonOf(AskRoutes(ask).Keys.ToDictionary(id => id, LabelOf),
                id => MayPickItself(state, stage, ask, id),
                // The one ask that is about an action: the client says it still needs approval, and what runs the step again gives it.
                id => approval && AskRoutes(ask)[id].Kind == CatalogRouteKind.Retry,
                // It runs the step, so the step's own action goes before the one of its gate.
                stage.ActionKey ?? stage.Call?.Key ?? stage.HumanApprovalAction),
            ask.NoTimeout ? WaitForHumanResponseActivity.NoTimeout : timeout,
            PurposeOf(ask),
            approval ? "action_approval" : "escalation",
            ask.ReasonCode,
            ask.Orchestrator && !approval ? CatalogAnswerRules.Orchestrator : CatalogAnswerRules.PersonOnly,
            Text: WaitTextOf(state, stage));
    }

    /// <summary>The Orchestrator may pick this choice itself: it keeps the run going and starts no limit over.</summary>
    private static bool MayPickItself(CatalogFlowState state, CatalogStageSpec stage, CatalogPendingAsk ask, string choice)
        => (ask.RiskyDoubt || ask.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied)
            ? ask.Orchestrator && choice == AutomaticAnswers.ChoiceCheckAgain && HasTryLeft(state, stage, ask)
            : ask.Orchestrator && ask.Key != CatalogRouteKeys.NeedsApproval && !AutomaticAnswers.IsAbort(choice)
              && AskRoutes(ask).TryGetValue(choice, out var route) && KeepsGoing(state, stage, route, ask);

    private static string QuestionOf(CatalogStageSpec stage, CatalogPendingAsk ask) => $"{stage.StageId}:{ask.Key}";

    /// <summary>Another try within the limit. A stage without retries has one per question, so that a harmless one needs no person.</summary>
    private static bool HasTryLeft(CatalogFlowState state, CatalogStageSpec stage, CatalogPendingAsk ask)
        => stage.MaxRetries == 0
            ? state.AutomaticRetries?.Contains(QuestionOf(stage, ask), StringComparer.Ordinal) != true
            : state.Attempts.GetValueOrDefault(stage.StageId) < stage.MaxRetries;

    /// <summary>
    /// False when picking this route now could end the run, would start a step whose locked hash has no approval, could do something
    /// again that changes something, accepts open findings, or would go past a limit or start one over. All are for a person. What counts is the way
    /// <see cref="FollowGoto"/> takes: round the loop while it has a round left, and its <c>else</c> once it has none.
    /// </summary>
    private static bool KeepsGoing(CatalogFlowState state, CatalogStageSpec stage, CatalogRoute? route, CatalogPendingAsk ask)
        => route?.Kind switch
        {
            _ when route?.AcceptsOpenFindings == true => false,
            CatalogRouteKind.Ask => true,
            CatalogRouteKind.Retry => route.Attempts is null && HasTryLeft(state, stage, ask) && MatchProblem(state, stage) is null && !ChangesAgain(state, stage),
            CatalogRouteKind.Next => !MayRunNothing(state.Spec.Stages, NextNormal(state.Spec.Stages, state.StageIndex)),
            // Only a person starts a loop over, or goes round one without a cap.
            CatalogRouteKind.Goto when route.Reset is { Count: > 0 } || (route.Loop is not null && state.Spec.Loops?.GetValueOrDefault(route.Loop)?.Max is null) => false,
            CatalogRouteKind.Goto when route.Loop is { } loop && !HasRoundLeft(state.Spec, state.LoopCounts, loop) => KeepsGoing(state, stage, route.Else, ask),
            // An only_on_fail stage undoes the work and then ends the run.
            CatalogRouteKind.Goto => IndexOf(state.Spec.Stages, route.Target) is var to and >= 0
                && !state.Spec.Stages[to].OnlyOnFail && !MayRunNothing(state.Spec.Stages, to)
                && !new StageGraph(state.Spec).RepeatsAChange(state.StageIndex, to, s => ChangesAgain(state, s)),
            _ => false,
        };

    /// <summary>The stage, or a flow it starts, changes something each time it runs. So does a flow the run knows nothing about.</summary>
    private static bool ChangesAgain(CatalogFlowState state, CatalogStageSpec stage)
        => RepeatsChanges(stage) || (stage.SubFlow is { } sub && state.RepeatableFlows?.Contains(sub.WorkflowId, StringComparer.Ordinal) != true);

    private static string LabelOf(string choice) => choice switch
    {
        ChoiceRetry => "Try again",
        ChoiceAbort => "Stop the run",
        AutomaticAnswers.ChoiceCheckAgain => "Check again whether the action happened",
        AutomaticAnswers.ChoiceConfirmDone => "Continue: I confirmed the action already happened",
        _ => char.ToUpperInvariant(choice[0]) + choice[1..].Replace('_', ' ').Replace('-', ' '),
    };

    private static string OptionsJsonOf(IReadOnlyDictionary<string, string> labels, Func<string, bool>? orchestrator = null, Func<string, bool>? approves = null, string? action = null)
        => JsonSerializer.Serialize(labels.Select(l =>
        {
            var gives = approves?.Invoke(l.Key) == true;
            return new DesktopWaitOption(l.Key, l.Value, orchestrator?.Invoke(l.Key) == true, gives, gives && !string.IsNullOrWhiteSpace(action) ? action : null);
        }), DesktopStepMailbox.Json);

    /// <summary>A result the flow named itself, or questions, ask for an answer. What the engine reports is a stop.</summary>
    private static string PurposeOf(CatalogPendingAsk ask)
        => ask.Key == CatalogRouteKeys.NeedsApproval ? WaitPurposes.Approval
            : ask.QuestionsFrom is not null || ask.Key == CatalogRouteKeys.Pass
              || !(CatalogRouteKeys.IsReserved(ask.Key) || ask.Key == CatalogRouteKeys.NothingToDo) ? WaitPurposes.Question
            : WaitPurposes.TechnicalStop;

    /// <summary>
    /// Picking this choice of a gate approves the gate's action. Not the same as <see cref="Approves"/>, which says whether a later stage
    /// may use what was locked: after a "no" the run may go on there too. A gate without an action asks a question, and no answer approves one,
    /// also not the <c>approve</c> of a gate without choices (<see cref="ApprovalOptionsJson"/>).
    /// </summary>
    private static bool ApprovesTheAction(CatalogStageSpec gate, string choice)
        => !string.IsNullOrWhiteSpace(gate.HumanApprovalAction) && gate.Routes?.GetValueOrDefault(choice)?.Kind == CatalogRouteKind.Next;

    // ── Stage order ─────────────────────────────────────────────────────

    private static int Next(List<CatalogStageSpec> stages, int from, Func<CatalogStageSpec, bool> wanted)
        => from + 1 >= stages.Count ? TheEnd : stages.FindIndex(from + 1, s => wanted(s));

    private static int NextNormal(List<CatalogStageSpec> stages, int from) => Next(stages, from, s => !s.OnlyOnFail && !s.Finally);

    private static int NextFinally(List<CatalogStageSpec> stages, int from) => Next(stages, from, s => s.Finally);

    /// <summary>The undo stage that directly follows; finally stages do not count as being in between.</summary>
    private static int NextInUndo(List<CatalogStageSpec> stages, int from)
        => Next(stages, from, s => !s.Finally) is var next and not TheEnd && stages[next].OnlyOnFail ? next : TheEnd;

    private static bool IsCompleteOutcome(CatalogFlowSpec spec, string? outcome)
        => outcome == OutcomeCompleted || (outcome is not null && spec.Outcomes?.GetValueOrDefault(outcome) == "complete");

    /// <summary>Why the cell ends a run on its own timer. A flow may not use these names: the gateway reads them as such an ending.</summary>
    private static bool IsTimerEnding(string? name) => name is "wait_expired" or "run_expired";

    // ── The checker ─────────────────────────────────────────────────────

    /// <summary>Fields a version with routes may not use, on a stage and on the flow.</summary>
    private static readonly string[] s_replacedStageFields =
        { "on_revise_stage", "on_pass", "on_revise", "on_exhausted", "on_denied", "on_depth_limit" };

    private static void ValidateRoutes(CatalogFlowSpec spec, string specJson, List<string> errors)
    {
        ValidateReplacedFields(specJson, errors);

        if (spec.Loops is { } loops)
        {
            if (loops.Count > MaxLoops) errors.Add($"loops: at most {MaxLoops}");
            foreach (var (name, loop) in loops)
            {
                if (!CatalogIds.IsValid(name)) errors.Add("loops: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter");
                if (loop is not { Max: null or (>= 1 and <= MaxLoopCount) }) errors.Add($"loops: max is 1 to {MaxLoopCount}");
            }
        }
        if (spec.Outcomes is { } outcomes)
        {
            if (outcomes.Count > MaxOutcomes) errors.Add($"outcomes: at most {MaxOutcomes}");
            foreach (var (name, end) in outcomes)
            {
                if (!CatalogIds.IsValid(name)) errors.Add("outcomes: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter");
                if (end is not ("complete" or "escalate")) errors.Add("outcomes: each is complete or escalate");
                if (name == OutcomeCompleted && end != "complete") errors.Add($"outcomes: {OutcomeCompleted} is always complete");
                if (IsTimerEnding(name)) errors.Add($"outcomes: {name} is the cell's own ending");
            }
        }

        var stages = spec.Stages;
        if (stages.Count(s => s.Finally) > MaxFinallyStages) errors.Add($"at most {MaxFinallyStages} stages may be finally");
        if (NextNormal(stages, -1) == TheEnd) errors.Add("catalog spec needs at least one stage without only_on_fail or finally");
        if (stages.Any(s => s.OnFail is not null) && stages.Any(s => s.Routes?.ContainsKey(CatalogRouteKeys.Failed) == true))
            errors.Add("a version uses either on_fail or routes.failed, not both");

        ValidateInputs(spec, errors);
        ValidateWhen(spec, errors);
        ValidateOutputs(stages, errors);
        ValidateHashes(spec, errors);
        ValidateCalls(spec, errors);
        ValidateTexts(spec, errors);
        for (var i = 0; i < stages.Count; i++) ValidateStageRoutes(spec, i, errors);

        // The graph checks need every target to exist.
        if (errors.Count > 0) return;
        ValidateGraph(spec, errors);
    }

    private const string OnlyAPersonAccepts = "only a person's choice may accept open findings; put an ask before it";

    private static void ValidateReplacedFields(string specJson, List<string> errors)
    {
        using var doc = JsonDocument.Parse(specJson);
        if (doc.RootElement.TryGetProperty("max_revise_rounds", out _))
            errors.Add("max_revise_rounds cannot be used with routes; name a loop instead");
        foreach (var stage in doc.RootElement.GetProperty("stages").EnumerateArray())
            foreach (var field in s_replacedStageFields.Where(f => stage.TryGetProperty(f, out _)))
                errors.Add($"stage '{stage.GetProperty("stage_id").GetString()}': {field} cannot be used with routes");
    }

    /// <summary>The reserved keys that can fire on a stage.</summary>
    private static List<string> ReservedKeysOf(CatalogStageSpec stage)
    {
        var keys = new List<string> { CatalogRouteKeys.Failed };
        if (stage.SubFlow is not null)
        {
            keys.Add(CatalogRouteKeys.DepthLimit);
            return keys;
        }
        if (stage.IsGate)
        {
            if (stage.Timeout != NoTimeout) keys.Add(CatalogRouteKeys.TimedOut);
            if (stage.Choices is null) keys.AddRange(new[] { CatalogRouteKeys.Pass, CatalogRouteKeys.Denied });
            return keys;
        }
        if (stage.Result is null) keys.Add(CatalogRouteKeys.Pass);
        keys.AddRange(new[] { CatalogRouteKeys.Revise, CatalogRouteKeys.Blocked, CatalogRouteKeys.Denied, CatalogRouteKeys.NeedsApproval });
        if (stage.RequiresApproval) keys.Add(CatalogRouteKeys.TimedOut);
        if (stage.Hash?.Match is not null) keys.Add(CatalogRouteKeys.HashChanged);
        if (TakesNothingToDo(stage)) keys.Add(CatalogRouteKeys.NothingToDo);
        return keys;
    }

    private static IEnumerable<string> DeclaredKeysOf(CatalogStageSpec stage)
        => RunsFlowPerTarget(stage) ? s_childEndings
            : stage.SubFlow is not null
            // The child's own outcomes are not known here: BrainFlowSubflows checks them against the child.
            ? s_childEndings.Union(stage.Routes?.Keys.Where(k => !CatalogRouteKeys.IsReserved(k)) ?? Enumerable.Empty<string>())
            : (stage.Result ?? Enumerable.Empty<string>()).Concat(stage.Choices?.Keys ?? Enumerable.Empty<string>());

    private static void ValidateStageRoutes(CatalogFlowSpec spec, int index, List<string> errors)
    {
        var stages = spec.Stages;
        var stage = stages[index];
        void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

        if (stage.Result is { } results)
        {
            if (stage.IsGate) Error("a gate has choices, not a result");
            if (results.Count is 0 or > MaxResults) Error($"result lists 1 to {MaxResults} values");
            if (results.Distinct(StringComparer.Ordinal).Count() != results.Count) Error("result repeats a value");
            ValidateIds("result", results);
        }
        if (stage.Choices is { } choices)
        {
            if (!stage.IsGate) Error("choices are only allowed on a gate");
            if (stage.OnlyOnFail) Error("an only_on_fail gate has no choices of its own; it is approved or declined");
            if (choices.Count is 0 or > MaxChoices) Error($"choices lists 1 to {MaxChoices} choices");
            if (choices.Values.Any(l => string.IsNullOrWhiteSpace(l) || l.Length > MaxChoiceLabel || l.Any(char.IsControl)))
                Error($"a choice label is one line of 1 to {MaxChoiceLabel} characters");
            ValidateIds("choices", choices.Keys);
        }
        if (stage.Timeout is not null)
        {
            if (stage.Timeout != NoTimeout) Error($"timeout is {NoTimeout}, or left out; use timeout_seconds for a deadline");
            if (!stage.IsGate) Error("timeout is only allowed on a gate; an ask has its own");
            if (stage.TimeoutSeconds is not null) Error("a stage has either timeout or timeout_seconds");
        }
        if (stage.Finally)
        {
            if (stage.IsGate) Error("a finally stage cannot be a gate");
            if (stage.OnlyOnFail) Error("a stage is either finally or only_on_fail");
            if (stage.OnFail is not null) Error("a finally stage cannot have on_fail");
        }
        if (stage.OnFail is { } onFail)
        {
            // on_fail means "at once". routes.failed is the spelling for "after the retries".
            if (stage.MaxRetries > 0) Error("on_fail goes to the undo at once, so max_retries must be 0; use routes.failed to retry first");
            var target = IndexOf(stages, onFail.Goto);
            if (stage.OnlyOnFail) Error("an only_on_fail stage cannot have on_fail; a failed undo stops the run");
            else if (target < 0) Error("on_fail.goto does not match any stage_id");
            else if (!stages[target].OnlyOnFail) Error("on_fail.goto must name a stage with only_on_fail");
            else if (target <= index) Error("on_fail.goto must name a later stage");
        }

        var routes = stage.Routes ?? new();
        if (routes.Count > MaxRoutes) Error($"routes holds at most {MaxRoutes}");
        var declared = DeclaredKeysOf(stage).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in declared.Where(k => !routes.ContainsKey(k)))
            Error($"routes has no route for '{missing}'");

        var reserved = ReservedKeysOf(stage);
        foreach (var (key, route) in routes)
        {
            if (!declared.Contains(key) && !reserved.Contains(key))
                Error(CatalogRouteKeys.IsReserved(key)
                    ? $"routes.{key} cannot fire on this stage"
                    : "routes has a key that is not a reserved key, a declared result or a choice");
            else
                ValidateRoute(route, key, byPerson: stage.Choices?.ContainsKey(key) == true, elses: 0);
        }

        void ValidateIds(string field, IEnumerable<string> ids)
        {
            foreach (var id in ids)
            {
                if (!CatalogIds.IsValid(id)) Error($"{field}: an id is lower-case letters, digits, _ and -, at most 32, starting with a letter");
                else if (CatalogRouteKeys.IsReserved(id)) Error($"{field}: '{id}' is a reserved key");
            }
        }

        // The child did not finish, whatever its flow calls that.
        bool IsUnfinishedChild(string key) => stage.SubFlow is not null && key is OutcomeEscalated or OutcomeHalted;

        void ValidateRoute(CatalogRoute? route, string key, bool byPerson, int elses)
        {
            var at = $"routes.{key}";
            if (route is null or { Kind: CatalogRouteKind.Invalid })
            {
                Error($"{at}: {route?.Problem ?? "a route is a word or an object"}");
                return;
            }
            if (stage.Finally && route.Kind != CatalogRouteKind.Next)
            {
                Error($"{at}: a finally stage only goes to next");
                return;
            }
            if (stage.OnlyOnFail && route.Kind is not (CatalogRouteKind.Next or CatalogRouteKind.Escalate or CatalogRouteKind.Halt))
            {
                Error($"{at}: an only_on_fail stage only goes to next, escalate or halt");
                return;
            }
            if (route.AcceptsOpenFindings && !byPerson) Error($"{at}: {OnlyAPersonAccepts}");

            // A step that did not succeed must not become a finished run without a person's say.
            // Every stage that is left may be conditional, and then the run could end there without another step.
            var completes = route.Kind switch
            {
                CatalogRouteKind.End => IsCompleteOutcome(spec, route.Target),
                CatalogRouteKind.Next => MayRunNothing(stages, NextNormal(stages, index)),
                CatalogRouteKind.Goto => IndexOf(stages, route.Target) is var to and >= 0 && stages[to] is { OnlyOnFail: false, Finally: false } && MayRunNothing(stages, to),
                _ => false,
            };
            if (completes && !byPerson && !stage.Finally && !stage.OnlyOnFail
                && ((FiresItself(stage, key) && key != CatalogRouteKeys.Pass) || IsUnfinishedChild(key)))
                Error($"{at}: only a pass, a result or a person's choice may complete the run");
            if (key == CatalogRouteKeys.NeedsApproval && route.Kind == CatalogRouteKind.Next && !byPerson && !stage.Finally)
                Error($"{at}: an action that still needs approval is not done, so the run cannot go on to next");

            switch (route.Kind)
            {
                case CatalogRouteKind.Goto:
                    ValidateGoto(route, key, at, byPerson, elses);
                    break;
                case CatalogRouteKind.End:
                    if (route.Target != OutcomeCompleted && spec.Outcomes?.ContainsKey(route.Target!) != true)
                        Error($"{at}: end does not name a declared outcome");
                    if (route.NextFlow is null) break;
                    if (!IsFlowId(route.NextFlow)) Error($"{at}: next_flow is not a flow id");
                    if (!IsCompleteOutcome(spec, route.Target)) Error($"{at}: only an outcome that is complete offers a next_flow");
                    break;
                case CatalogRouteKind.Retry when !byPerson:
                    Error($"{at}: retry is only for a person's choice; use max_retries");
                    break;
                case CatalogRouteKind.Ask when route.Ask is { } ask:
                    if (ask.Reason is not null && !CatalogIds.IsValid(ask.Reason)) Error($"{at}: the ask reason is not an id");
                    if (IsTimerEnding(ask.Reason)) Error($"{at}: the ask reason {ask.Reason} is the cell's own ending");
                    if (ask.Orchestrator && ask.QuestionsFrom is not null) Error($"{at}: questions_from asks the person, so answers must not be orchestrator");
                    if (ask.Orchestrator && key == CatalogRouteKeys.NeedsApproval) Error($"{at}: only a person approves, so answers must not be orchestrator");
                    if (ask.Choices is null) break;
                    if (ask.Choices.Count is 0 or > MaxChoices) Error($"{at}: an ask has 1 to {MaxChoices} choices");
                    foreach (var (id, choice) in ask.Choices)
                    {
                        if (!CatalogIds.IsValid(id)) Error($"{at}: a choice is not an id");
                        ValidateRoute(choice, key, byPerson: true, elses: 0);
                    }
                    break;
            }
        }

        void ValidateGoto(CatalogRoute route, string key, string at, bool byPerson, int elses)
        {
            var target = IndexOf(stages, route.Target);
            if (target < 0) Error($"{at}: goto does not match any stage_id");
            else if (stages[target].Finally) Error($"{at}: a finally stage runs by itself, so goto must not name it");
            else if (stages[target].OnlyOnFail)
            {
                if (key is not (CatalogRouteKeys.Failed or CatalogRouteKeys.Denied or CatalogRouteKeys.TimedOut or CatalogRouteKeys.DepthLimit)
                    && !IsUnfinishedChild(key))
                    Error($"{at}: only failed, denied and timed_out may go to an only_on_fail stage");
                else if (target <= index) Error($"{at}: an only_on_fail stage must come later than the stage it undoes");
            }
            else if (target <= index && route.Loop is null) Error($"{at}: going back needs a loop");

            if (route.Loop is not null && spec.Loops?.ContainsKey(route.Loop) != true) Error($"{at}: loop is not declared");
            if (route.Loop is not null && spec.Loops?.GetValueOrDefault(route.Loop) is { Max: null })
            {
                if (!byPerson) Error($"{at}: a loop without max is only for a person's choice; give it a max");
                if (route.Else is not null) Error($"{at}: a loop without max never runs out, so it has no else");
            }
            if (route.Reset is { } reset)
            {
                if (!byPerson) Error($"{at}: only a person's choice may reset a loop");
                if (reset.Any(r => spec.Loops?.ContainsKey(r) != true)) Error($"{at}: reset names a loop that is not declared");
            }
            if (route.Else is null) return;
            if (route.Loop is null) Error($"{at}: else needs a loop");
            else if (route.Else.Loop == route.Loop) Error($"{at}: else must not use the same loop");
            if (elses >= MaxElses) Error($"{at}: at most {MaxElses} elses");
            else ValidateRoute(route.Else, key, byPerson, elses + 1);
        }
    }

    private static void ValidateGraph(CatalogFlowSpec spec, List<string> errors)
    {
        var stages = spec.Stages;
        var graph = new StageGraph(spec);
        var reached = graph.Reach(graph.Entry);

        for (var i = 0; i < stages.Count; i++)
        {
            if (stages[i].Finally || reached.Contains(i)) continue;
            errors.Add(stages[i].OnlyOnFail
                ? $"stage '{stages[i].StageId}': only_on_fail, but no failed, denied or timed_out route leads to it"
                : $"stage '{stages[i].StageId}': no route leads to it");
        }

        // A flow that a stage starts is not known here: BrainFlowSubflows checks those with the same rule.
        foreach (var stage in RepeatedChanges(spec))
            errors.Add(stage.ForEach is not null
                ? $"stage '{stage.StageId}': only a person's choice may run a for_each stage that changes something again"
                : $"stage '{stage.StageId}': only a person's choice may run a stage again whose call or after changes something");

        var ends = new HashSet<int> { TheEnd };
        while (true)
        {
            var more = Enumerable.Range(0, stages.Count).Where(i => !ends.Contains(i) && graph.Edges[i].Overlaps(ends)).ToList();
            if (more.Count == 0) break;
            ends.UnionWith(more);
        }
        foreach (var stuck in reached.Where(i => i != TheEnd && !ends.Contains(i)))
            errors.Add($"stage '{stages[stuck].StageId}': none of its routes ever ends the run");

        ValidateReadsStages(spec, errors, canRunBefore: (from, to) => stages[to].Finally || graph.Edges[from].Any(e => e != TheEnd && graph.Reach(e).Contains(to)));
        for (var i = 0; i < stages.Count; i++)
        {
            var changes = ChangesSomething(stages[i]);
            var needed = NeededBy(stages[i]).ToHashSet(StringComparer.Ordinal);
            foreach (var read in changes ? stages[i].Reads ?? new() : needed.ToList())
            {
                var from = IndexOf(stages, read);
                // A step a model works on may read why it was sent back. The first time round that later stage has
                // not run, and ReadsStagesFor leaves it out.
                if (from > i && !needed.Contains(read) && stages[i] is { IsAiStage: true, SubFlow: null, ForEach: null, OnlyOnFail: false, Finally: false }
                    && !CallsChange(stages[i]) && stages[i].Routes?.Values.Any(r => AsksFrom(r, read)) != true) continue;
                if (from >= 0 && from != i && graph.CanSkip(from, i))
                    errors.Add($"stage '{stages[i].StageId}': reads_stages '{read}' can be skipped on the way here, and {(changes ? "this stage changes something" : "a text of this stage needs it")}");
            }
        }
        ValidateHashesAreLocked(spec, graph, errors);
        // What the flows it starts do is checked where they are at hand.
        errors.AddRange(UncommittedDeliveries(spec, _ => false));
    }

    private static bool HasOpenEndedAsk(CatalogRoute? route)
        => route is not null
           && (route.Ask?.NoTimeout == true || HasOpenEndedAsk(route.Else) || route.Ask?.Choices?.Values.Any(HasOpenEndedAsk) == true);

    private static bool HasOrchestratorAsk(CatalogRoute? route)
        => route is not null
           && (route.Ask?.Orchestrator == true || HasOrchestratorAsk(route.Else) || route.Ask?.Choices?.Values.Any(HasOrchestratorAsk) == true);

    private static bool HasAcceptsOpenFindings(CatalogRoute? route)
        => route is not null
           && (route.AcceptsOpenFindings || HasAcceptsOpenFindings(route.Else) || route.Ask?.Choices?.Values.Any(HasAcceptsOpenFindings) == true);

    /// <summary>The flows a version may offer at its end.</summary>
    public static IReadOnlyList<string> NextFlowsOf(CatalogFlowSpec? spec)
        => spec?.Stages.SelectMany(s => s.Routes?.Values.SelectMany(NextFlowsIn) ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal).ToList() ?? new List<string>();

    private static IEnumerable<string> NextFlowsIn(CatalogRoute? route)
        => route is null ? Enumerable.Empty<string>()
            : (route.NextFlow is { } next ? new[] { next } : Array.Empty<string>())
                .Concat(NextFlowsIn(route.Else))
                .Concat(route.Ask?.Choices?.Values.SelectMany(NextFlowsIn) ?? Enumerable.Empty<string>());

    /// <summary>What running a stage again does again; for a stage that starts a flow, what that flow and the ones below it do.</summary>
    internal enum StageChange
    {
        /// <summary>Nothing that must not happen twice.</summary>
        None,

        /// <summary>It commits, in the run's own checkout.</summary>
        Commit,

        /// <summary>It pushes, opens a pull request or merges, and first looks up what is already there.</summary>
        Delivery,

        /// <summary>Anything else.</summary>
        Other,
    }

    /// <param name="childChange">What the flow of a <c>sub_flow</c> stage does; null when that is checked elsewhere.</param>
    private static StageChange ChangeOf(CatalogStageSpec stage, Func<CatalogStageSpec, StageChange>? childChange)
        => !RepeatsChanges(stage) ? stage.SubFlow is null ? StageChange.None : childChange?.Invoke(stage) ?? StageChange.None
            : stage is { ForEach: null, Call: { Type: CatalogCalls.GitAction } call } ? call.Key switch
            {
                "commit" => StageChange.Commit,
                "push" or "open_pull_request" or "merge" or CatalogCalls.PrMerge => StageChange.Delivery,
                _ => StageChange.Other,
            }
            : StageChange.Other;

    /// <summary>The most a flow does again when it runs again.</summary>
    internal static StageChange ChangeOf(CatalogFlowSpec spec, Func<CatalogStageSpec, StageChange> childChange)
        => spec.Stages.Select(s => ChangeOf(s, childChange)).Append(StageChange.None).Max();

    /// <summary>
    /// The one rule for both checkers: the stages that change something and that the run can come back to without a
    /// person who chose to.
    /// </summary>
    /// <param name="orchestrator">Count what the Orchestrator may answer as the run's own doing.</param>
    /// <param name="childEdits">Whether the flow of a <c>sub_flow</c> stage edits files; null when that is checked elsewhere.</param>
    internal static IReadOnlyList<CatalogStageSpec> RepeatedChanges(CatalogFlowSpec spec, Func<CatalogStageSpec, StageChange>? childChange = null, bool orchestrator = false,
        Func<CatalogStageSpec, bool>? childEdits = null)
    {
        var graph = new StageGraph(spec, childChange, orchestrator, childEdits);
        return spec.Stages.Where((s, i) => ChangeOf(s, childChange) != StageChange.None && graph.RunsAgainByItself(i)).ToList();
    }

    /// <summary>The commit stages whose route for nothing to commit can come to a push, a pull request or a merge before another commit.</summary>
    /// <param name="childDelivers">Whether the flow of a <c>sub_flow</c> stage can do that before a commit of its own (<see cref="DeliversUncommitted"/>).</param>
    internal static IReadOnlyList<string> UncommittedDeliveries(CatalogFlowSpec spec, Func<CatalogStageSpec, bool> childDelivers)
    {
        var graph = new StageGraph(spec);
        return spec.Stages.Where((_, i) => graph.DeliversWithoutTheCommit(i, childDelivers))
            .Select(s => $"stage '{s.StageId}': routes.{CatalogRouteKeys.NothingToDo}: nothing was committed, so it must not lead to a push, a pull request or a merge before another commit")
            .ToList();
    }

    /// <summary>The flow can push, open a pull request or merge before a commit of its own: it delivers what its caller committed.</summary>
    internal static bool DeliversUncommitted(CatalogFlowSpec spec, Func<CatalogStageSpec, bool> childDelivers)
    {
        var graph = new StageGraph(spec);
        return graph.DeliversUncommitted(graph.Entry, childDelivers);
    }

    /// <summary>The first engine whose versions may not let the Orchestrator send the run back to a stage that changes something.</summary>
    internal const int OrchestratorRepeatsRefusedSince = 20;

    /// <summary>The refusals for such a version. An older one still loads, and there the run leaves those options for a person (<see cref="KeepsGoing"/>).</summary>
    public static IReadOnlyList<string> OrchestratorRepeatProblems(string? specJson, int declaredEngine)
        => declaredEngine < OrchestratorRepeatsRefusedSince || ValidateSpec(specJson).Count > 0
           || JsonSerializer.Deserialize<CatalogFlowSpec>(specJson!) is not { UsesRoutes: true } spec
            ? Array.Empty<string>()
            : RepeatedChanges(spec, orchestrator: true)
                .Select(s => $"stage '{s.StageId}': it changes something, and an ask the Orchestrator may answer leads back to it; only a person's choice may").ToList();

    /// <summary>
    /// The stage edits the work: a model with a tool to edit files, or a flow with such a stage. A shell is not one here:
    /// a review may have it, and an approval before that review still stands for the change.
    /// </summary>
    internal static bool Edits(CatalogStageSpec stage, Func<CatalogStageSpec, bool>? childEdits)
        => stage.SubFlow is not null ? childEdits?.Invoke(stage) ?? true : stage.IsAiStage && stage.AllowedTools?.Any(t => t is "edit" or "write") == true;

    /// <summary>Every way a run can take through the stages.</summary>
    private sealed class StageGraph
    {
        private readonly List<CatalogStageSpec> _stages;
        private readonly List<StageEdges> _split;

        /// <summary><see cref="StageEdges.Unasked"/> without the <c>revise</c> routes of <see cref="MayReviseDelivery"/>.</summary>
        private readonly List<HashSet<int>> _again;

        /// <summary>Where a run goes on when a stage's <c>when</c> does not hold.</summary>
        private readonly List<int[]> _skips;

        private readonly List<StageChange> _changes;
        private readonly List<bool> _edits;

        public StageGraph(CatalogFlowSpec spec, Func<CatalogStageSpec, StageChange>? childChange = null, bool orchestrator = false, Func<CatalogStageSpec, bool>? childEdits = null)
        {
            _stages = spec.Stages;
            _changes = _stages.Select(s => ChangeOf(s, childChange)).ToList();
            _edits = _stages.Select(s => Edits(s, childEdits)).ToList();
            _split = _stages.Select((_, i) => EdgesOf(spec, i, orchestrator)).ToList();
            Edges = _split.Select(e => e.Ran.Union(e.NotRan).ToHashSet()).ToList();
            _skips = _stages.Select((s, i) => s.When is null ? Array.Empty<int>() : new[] { NextNormal(_stages, i) }).ToList();
            Entry = NextNormal(_stages, -1);
            _again = _split.Select((e, i) => MayReviseDelivery(i) ? e.Unasked.Except(e.OnlyRevise).ToHashSet() : e.Unasked).ToList();
        }

        /// <summary>From a stage that had its turn. A skipped stage is not in here.</summary>
        public List<HashSet<int>> Edges { get; }
        public int Entry { get; }

        public HashSet<int> Reach(int start) => Walk(start, at => Edges[at]);

        /// <summary>True when some way to the stage has no passed lock of the hash.</summary>
        public bool CanMissLock(string hash, int stage)
            => Walk(Entry, at => _stages[at].Hash?.Lock == hash ? _split[at].NotPassed : Edges[at]).Contains(stage);

        /// <summary>
        /// True when some way to the stage has a gate that binds the hash after it, or one whose answer was not
        /// an approval. A gate that is skipped does not count here: the run checks that approval itself.
        /// </summary>
        public bool CanMissApproval(string hash, int stage)
            => Walk(Entry, at => _stages[at].Binds == hash ? _split[at].NotApproved : Edges[at], skips: at => _stages[at].Binds != hash).Contains(stage);

        /// <summary>
        /// True when the stage can come up a second time without a person who chose to go back. A commit, push, pull
        /// request or merge may, on the way of <see cref="MayReviseDelivery"/>.
        /// </summary>
        public bool RunsAgainByItself(int index) => ComesTo(index, index, IsRedoable(index) ? _again : _split.Select(e => e.Unasked).ToList());

        /// <summary>True when a run that goes on at <paramref name="to"/> does a stage again that changes something and that it may have done before it was at <paramref name="from"/>.</summary>
        public bool RepeatsAChange(int from, int to, Func<CatalogStageSpec, bool> changes)
            => Walk(to, at => _again[at]).Any(i => i != TheEnd && changes(_stages[i]) && (i == from || ComesTo(i, from, _again)));

        /// <summary>True when only the <c>revise</c> route of a delivery brings some stage up again.</summary>
        public bool RevisesADelivery => Enumerable.Range(0, _stages.Count).Any(i => IsRedoable(i) && !RunsAgainByItself(i) && ComesTo(i, i, _split.Select(e => e.Unasked).ToList()));

        /// <summary>True when a run that had nothing to commit here can come to a push, a pull request or a merge without another commit.</summary>
        /// <param name="childDelivers">Whether the flow of a <c>sub_flow</c> stage can do that before a commit of its own.</param>
        public bool DeliversWithoutTheCommit(int index, Func<CatalogStageSpec, bool> childDelivers) => _split[index].NotCommitted.Any(to => DeliversUncommitted(to, childDelivers));

        /// <summary>True when a run that goes on at <paramref name="start"/> can come to a push, a pull request or a merge before a commit.</summary>
        public bool DeliversUncommitted(int start, Func<CatalogStageSpec, bool> childDelivers)
            => Walk(start, at => Commits(_stages[at]) ? _split[at].NotPassed : Edges[at])
                .Any(at => at != TheEnd && (_stages[at].SubFlow is null ? Delivers(_stages[at]) : childDelivers(_stages[at])));

        private bool ComesTo(int from, int to, List<HashSet<int>> edges) => edges[from].Any(next => Walk(next, at => edges[at]).Contains(to));

        /// <summary>
        /// <c>revise</c> on a push, a pull request or a merge means: the change is no longer the verified one, so
        /// nothing was done outside. The run may go back on its own (the loop has a max) when it cannot come to a
        /// push, a pull request or a merge again before a verification and a review have passed, and every approval
        /// of the change that the first one needed is asked for again.
        /// </summary>
        private bool MayReviseDelivery(int index)
            => _split[index].OnlyRevise is { Count: > 0 } back && _changes[index] == StageChange.Delivery
               && back.All(to => PassesFirst(to, Verifies) && PassesFirst(to, Reviews) && AsksAgain(to));

        private bool PassesFirst(int start, Func<CatalogStageSpec, bool> check)
            => !Walk(start, at => check(_stages[at]) ? _split[at].Unasked.Intersect(_split[at].NotPassed) : _split[at].Unasked).Any(at => at != TheEnd && _changes[at] == StageChange.Delivery);

        /// <summary>
        /// A push, pull request or merge that no run comes to without an approval of the change cannot be reached
        /// without it from <paramref name="start"/> either. A <c>when</c> that leaves the approval out does so both times.
        /// </summary>
        private bool AsksAgain(int start)
            => Enumerable.Range(0, _stages.Count).Where(ApprovesTheChange).All(approval =>
            {
                var unapproved = _stages[approval].IsGate ? _split[approval].NotApproved : _split[approval].NotRan;
                var first = Walk(Entry, at => at == approval ? unapproved : Edges[at], skips: at => at != approval);
                var again = Walk(start, at => at == approval ? _split[at].Unasked.Intersect(unapproved) : _split[at].Unasked, skips: at => at != approval);
                return !again.Any(at => at != TheEnd && at != approval && _changes[at] == StageChange.Delivery && !first.Contains(at));
            });

        /// <summary>From the approval a run can come to a delivery without another edit. An approval before the edits, as of a plan, is not one of the change.</summary>
        private bool ApprovesTheChange(int index)
            => _stages[index] is { RequiresApproval: true, QuestionsFrom: null }
               && Walk(index, at => _edits[at] ? Enumerable.Empty<int>() : Edges[at]).Any(at => at != TheEnd && !_edits[at] && _changes[at] == StageChange.Delivery);

        /// <summary>Doing it again on that way does no harm.</summary>
        private bool IsRedoable(int index) => _changes[index] is StageChange.Commit or StageChange.Delivery;

        /// <summary>True when some way to the reader has no output of the stage it reads.</summary>
        public bool CanSkip(int read, int reader)
        {
            // Finally stages all run, one after the other, so only an approval of its own can stop one.
            if (_stages[read].Finally) return _stages[read].RequiresApproval;
            var seen = Walk(Entry, at => at == read ? _split[at].NotRan
                // The budget can send a run from a gate to the undo of its failed route.
                : _stages[at].IsGate ? Edges[at].Append(UndoOf(_stages, _stages[at])) : Edges[at]);
            // The budget can end a run after any step, and then the finally stages come next.
            return _stages[reader].Finally
                ? seen.Any(at => at == TheEnd || (at != read && !_stages[at].IsGate))
                : seen.Contains(reader);
        }

        private HashSet<int> Walk(int start, Func<int, IEnumerable<int>> next, Func<int, bool>? skips = null)
        {
            var seen = new HashSet<int> { start };
            var queue = new Queue<int>(seen);
            while (queue.TryDequeue(out var at))
            {
                if (at == TheEnd) continue;
                foreach (var to in skips?.Invoke(at) == false ? next(at) : next(at).Concat(_skips[at]))
                    if (seen.Add(to)) queue.Enqueue(to);
            }
            return seen;
        }
    }

    /// <summary>The stage passes only with checks that passed.</summary>
    private static bool Verifies(CatalogStageSpec stage)
        => CallsOf(stage).Any(c => c.Type == CatalogCalls.VerifyGate) || RequiredChecksFor(stage.ProofKind) is not null;

    private static bool Reviews(CatalogStageSpec stage) => stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved;

    /// <summary>The version counts on the engine that lets a delivery go back by <c>revise</c>. False for a spec that is not valid.</summary>
    private static bool RevisesADelivery(string? specJson)
        => ValidateSpec(specJson).Count == 0 && JsonSerializer.Deserialize<CatalogFlowSpec>(specJson!) is { UsesRoutes: true } spec && new StageGraph(spec).RevisesADelivery;

    /// <summary>True unless the stage has only tools that read, or is <c>read_only</c>. An unknown tool counts as one that changes something.</summary>
    private static bool ChangesSomething(CatalogStageSpec stage)
        => stage.SubFlow is not null
           || (stage.ReadOnly != true && stage.AllowedTools?.Any(t => !s_defaultAiTools.Contains(t, StringComparer.Ordinal)) == true)
           || !string.IsNullOrWhiteSpace(stage.ActionKey) || !string.IsNullOrWhiteSpace(stage.HumanApprovalAction) || CallsChange(stage);

    /// <summary>Where a run can go from a stage: after a step that ran, and after an approval that kept it from starting.</summary>
    /// <param name="NotPassed">The ones it can take without a pass or a result.</param>
    /// <param name="NotApproved">Of a gate: the ones it can take with an answer that is not an approval, or without one.</param>
    /// <param name="Unasked">All of them but the ways back that a person picks.</param>
    /// <param name="Revise">The ways back in <paramref name="Unasked"/> of the stage's own <c>revise</c> route.</param>
    /// <param name="NotRevise">The ways in <paramref name="Unasked"/> of anything else.</param>
    /// <param name="NotCommitted">Of a commit stage: the ones it can take on its route for nothing to commit.</param>
    private sealed record StageEdges(HashSet<int> Ran, HashSet<int> NotRan, HashSet<int> NotPassed, HashSet<int> NotApproved, HashSet<int> Unasked,
        HashSet<int> Revise, HashSet<int> NotRevise, HashSet<int> NotCommitted)
    {
        public HashSet<int> OnlyRevise => Revise.Except(NotRevise).ToHashSet();
    }

    /// <summary>
    /// Every stage the run can go to from this one, the defaults included, and <see cref="TheEnd"/>. It
    /// follows the same fallbacks as <see cref="Take(CatalogFlowState, CatalogStageSpec, Cause, CatalogRoute?)"/>.
    /// </summary>
    /// <param name="orchestrator">An ask the Orchestrator may answer does not count as a person's choice.</param>
    private static StageEdges EdgesOf(CatalogFlowSpec spec, int index, bool orchestrator)
    {
        var stages = spec.Stages;
        var stage = stages[index];
        var edges = new StageEdges(new(), new(), new(), new(), new(), new(), new(), new());
        if (stage.Finally)
        {
            edges.Ran.Add(TheEnd);
            return edges;
        }

        var passed = false;
        var approved = false;
        var nothing = false;
        var fired = new HashSet<(string Key, bool Ran, bool Passed, bool Approved, bool Nothing)>();
        foreach (var key in ReservedKeysOf(stage).Concat(DeclaredKeysOf(stage)))
        {
            // A gate has no step that can fail: it fails where another key falls back on failed, or when the client cannot show its question.
            if (stage.IsGate && key == CatalogRouteKeys.Failed && !AsksLocalText(stage)) continue;
            // It stays true for the fallbacks of the key, such as a loop that is used up.
            passed = key == CatalogRouteKeys.Pass || !FiresItself(stage, key);
            nothing = key == CatalogRouteKeys.NothingToDo && FiresItself(stage, key);
            if (nothing)
            {
                // Without a route of its own it is a failure like any other. With one, no commit was made.
                if (RouteFor(stage, key) is not null) Fire(key, ran: false);
                continue;
            }
            approved = stage.IsGate && Approves(stages, index, key == CatalogRouteKeys.Pass ? ChoiceApprove : key);
            // A stage that runs a flow per target fails only when it could not start: how the flows end has its own keys.
            Fire(key, ran: key != CatalogRouteKeys.DepthLimit && !(key == CatalogRouteKeys.Failed && RunsFlowPerTarget(stage)));
            // It can also be noticed before the step starts, and then only a route of its own goes anywhere.
            if (key == CatalogRouteKeys.HashChanged)
            {
                if (RouteFor(stage, key) is null) To(TheEnd, ran: false);
                else Fire(key, ran: false);
            }
            if (!stage.IsGate && stage.RequiresApproval && key is CatalogRouteKeys.Denied or CatalogRouteKeys.TimedOut) Fire(key, ran: false);
        }
        // The cell skips an undo that repeats over targets when none was changed.
        // A skipped step locked and approved nothing.
        passed = approved = nothing = false;
        // The question before the step could not be shown.
        if (!stage.IsGate && AsksLocalText(stage)) To(TheEnd, ran: false);
        if (stage.OnlyOnFail && stage.ForEach is not null) Fire(CatalogRouteKeys.Pass, ran: false);
        // Only versions without routes have it.
        if (!stage.IsGate && IndexOf(stages, stage.OnReviseStage) is var revise and >= 0) To(revise, ran: true);
        return edges;

        void To(int target, bool ran, bool byPerson = false, bool revise = false)
        {
            // Without a start, an undo is entered only for earlier work, and one that repeats over these targets is skipped.
            if (RunsFlowPerTarget(stage) && target != TheEnd && stages[target].OnlyOnFail) ran = true;
            (ran ? edges.Ran : edges.NotRan).Add(target);
            if (!passed) edges.NotPassed.Add(target);
            if (!approved) edges.NotApproved.Add(target);
            if (nothing) edges.NotCommitted.Add(target);
            if (byPerson && target <= index) return;
            edges.Unasked.Add(target);
            (revise && target != TheEnd && target <= index ? edges.Revise : edges.NotRevise).Add(target);
        }

        void Fire(string key, bool ran)
        {
            if (!fired.Add((key, ran, passed, approved, nothing))) return;
            if (RouteFor(stage, key) is { } route) Add(route, key, ran, byPerson: stage.Choices?.ContainsKey(key) == true);
            else if (key == CatalogRouteKeys.Pass) Add(CatalogRoute.Of(CatalogRouteKind.Next), key, ran, byPerson: false);
            else if (key == CatalogRouteKeys.NeedsApproval && !stage.OnlyOnFail) Fire(CatalogRouteKeys.Denied, ran);
            else if (FallsBackOnFailed(key)) Fire(CatalogRouteKeys.Failed, ran);
            else To(TheEnd, ran);
        }

        bool FallsBackOnFailed(string key)
            => key is CatalogRouteKeys.Revise or CatalogRouteKeys.HashChanged
               || (stage.IsGate && (key == CatalogRouteKeys.TimedOut
                   || (key == CatalogRouteKeys.Denied && RouteFor(stage, CatalogRouteKeys.Failed) is not null)));

        void Add(CatalogRoute route, string key, bool ran, bool byPerson)
        {
            switch (route.Kind)
            {
                case CatalogRouteKind.Next:
                    To(stage.OnlyOnFail ? NextInUndo(stages, index) : NextNormal(stages, index), ran);
                    break;
                case CatalogRouteKind.Goto:
                    To(IndexOf(stages, route.Target), ran, byPerson, revise: key == CatalogRouteKeys.Revise);
                    if (route.Else is not null) Add(route.Else, key, ran, byPerson);
                    else if (route.Loop is null) break;
                    else if (key == CatalogRouteKeys.Failed) To(TheEnd, ran);
                    else Fire(CatalogRouteKeys.Failed, ran);
                    break;
                case CatalogRouteKind.Ask:
                    var person = !(orchestrator && route.Ask?.Orchestrator == true);
                    if (route.Ask?.Choices is { } choices)
                        foreach (var choice in choices.Values) Add(choice, ChoiceKey, ran, byPerson: person);
                    else To(TheEnd, ran);
                    // Without choices, trying again is one.
                    if (!person && route.Ask?.Choices is null) To(index, ran);
                    // Unanswered, it leads to the undo of the failed route.
                    if (ran && (route.Ask?.NoTimeout != true || route.Ask.QuestionsFrom is not null) && UndoOf(stages, stage) is var undo and not TheEnd) To(undo, ran);
                    else if (route.Ask?.QuestionsFrom is not null) To(TheEnd, ran);
                    break;
                case CatalogRouteKind.Retry:
                    // Only a choice of an ask can be this.
                    if (!byPerson) To(index, ran);
                    break;
                default:
                    To(TheEnd, ran);
                    break;
            }
        }
    }
}
