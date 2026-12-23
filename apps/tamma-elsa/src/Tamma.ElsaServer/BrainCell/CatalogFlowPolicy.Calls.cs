using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Calls the client runs without a model: <c>call</c> and <c>after</c> (engine 9).</summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>The receipt does not say how the calls of <c>after</c> ended, so any of them may have happened.</summary>
    public const string ReasonCallsMissing = "calls_missing";
    /// <summary>Not every call of <c>after</c> is done.</summary>
    public const string ReasonCallsIncomplete = "calls_incomplete";

    public const string ReasonDeclined = "approval_declined";

    private static IEnumerable<CatalogCall> CallsOf(CatalogStageSpec stage)
        => stage.Call is { } call ? new[] { call } : stage.After?.OfType<CatalogCall>() ?? Enumerable.Empty<CatalogCall>();

    /// <summary>The first engine whose versions may not have an <c>action_key</c>.</summary>
    private const int ActionKeyRefusedSince = 14;

    /// <summary>True for a version whose client must know the calls of <see cref="BrainFlows.BrainEngine.SpecDataCalls"/>, or a later one on such a list.</summary>
    public static bool NeedsDataCalls(CatalogFlowSpec spec)
        => spec.Stages.SelectMany(CallsOf).Any(c => c.Known?.SinceEngine >= BrainFlows.BrainEngine.SpecFieldsIntroduced[BrainFlows.BrainEngine.SpecDataCalls]
            && !IsPrDelivery(c) && c.Key is not (CatalogCalls.PreviewTeardown or CatalogCalls.LocalFlowRun));

    /// <summary>True for a version that publishes a release.</summary>
    public static bool PublishesRelease(CatalogFlowSpec spec)
        => spec.Stages.SelectMany(CallsOf).Any(c => c.Key == CatalogCalls.ReleasePublish);

    /// <summary>True for a version that merges a pull request on the code host or waits for the checks of one.</summary>
    public static bool NeedsPrDelivery(CatalogFlowSpec spec) => spec.Stages.SelectMany(CallsOf).Any(IsPrDelivery);

    /// <summary>True for a version that takes a preview environment down.</summary>
    public static bool TearsDownPreview(CatalogFlowSpec spec) => spec.Stages.SelectMany(CallsOf).Any(c => c.Key == CatalogCalls.PreviewTeardown);

    /// <summary>The capability of each shared flow of the client that a version runs, and of each call that has one of its own.</summary>
    public static IReadOnlyList<string> CallCapabilities(CatalogFlowSpec spec)
        => spec.Stages.SelectMany(CallsOf).Select(c => c.RunsLocalFlow?.Capability ?? c.Known?.Capability).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>What is wrong when this flow runs without a target: a call leaves out a param that then has no value.</summary>
    internal static IEnumerable<string> ProblemsWithoutTarget(CatalogFlowSpec spec)
        => from stage in spec.Stages
           from call in CallsOf(stage)
           from param in call.RunsLocalFlow?.Params ?? new Dictionary<string, CallParam>()
           where param.Value.FromTarget && call.Params?.ContainsKey(param.Key) != true
           select $"stage '{stage.StageId}' leaves out '{param.Key}', which only a flow that is run once per target may do";

    private static bool IsPrDelivery(CatalogCall call) => call.Key is CatalogCalls.PrMerge or CatalogCalls.PrChecksWait;

    /// <summary>The step of this stage waits for a pull request's checks: it may take days, and nothing is wrong with the client.</summary>
    internal static bool WaitsForChecks(CatalogStageSpec? stage) => stage?.Call?.Key == CatalogCalls.PrChecksWait;

    /// <summary>The stage has a call that must not happen twice by itself.</summary>
    private static bool CallsChange(CatalogStageSpec stage) => CallsOf(stage).Any(c => c.Changes);

    /// <summary>The stage pushes, opens a pull request or merges.</summary>
    private static bool Delivers(CatalogStageSpec stage) => CallsOf(stage).Any(c => c.Delivers);

    /// <summary>
    /// The stage can change something outside the run's own worktree, or nobody can say that it does not. What a
    /// child flow does is not looked at here. A gate only asks.
    /// </summary>
    internal static bool ReachesOutside(CatalogStageSpec stage)
        => CallsChange(stage) || (!stage.IsGate
            && (!string.IsNullOrWhiteSpace(stage.ActionKey) || !string.IsNullOrWhiteSpace(stage.HumanApprovalAction)
                || stage.ProofKind == CatalogProofKinds.ActionDone || (stage.ReadOnly != true && ReachOutside(stage.AllowedTools))));

    /// <summary>Editing files stays in the worktree. A shell, or a tool nobody knows, can do anything.</summary>
    internal static bool ReachOutside(IEnumerable<string>? tools)
        => tools?.Any(t => t is not ("edit" or "write") && !s_defaultAiTools.Contains(t, StringComparer.Ordinal)) == true;

    /// <summary>
    /// For the flow that started this one: null while nothing was refused, else <see cref="ReasonDeclined"/>, or
    /// <see cref="ReasonUndoFailed"/> while the undo after it is not done. In a flow that delivers, every
    /// <c>not_delivered</c> ending counts: a gate's "no" may well have been about the push after it.
    /// </summary>
    public static string? RefusalOf(CatalogFlowState state)
    {
        if (state.IsTerminal)
        {
            return state.TerminalKind == Tamma.Activities.BrainCell.DesktopDirectiveKinds.NotDelivered && (state.DeliveryRefused || state.Spec.Stages.Any(Delivers))
                ? state.ReasonCode == ReasonUndoFailed ? ReasonUndoFailed : ReasonDeclined
                : null;
        }
        if (!state.DeliveryRefused || state.PendingAsk is not null) return null;
        return state.UndoFailedStageId is not null || (state.FailedStageId is not null && state.PendingEnd is null) ? ReasonUndoFailed : ReasonDeclined;
    }

    /// <summary>
    /// True when the run can go on to a normal stage from here, a person's choices included. A loop that ran out
    /// without an <c>else</c> takes the stage's <c>failed</c> route.
    /// </summary>
    private static bool LeadsToAnotherStep(CatalogFlowSpec spec, CatalogStageSpec stage, CatalogRoute? route, bool inFailed = false) => route is not null && (route.Kind switch
    {
        CatalogRouteKind.Next => true,
        CatalogRouteKind.Goto => IndexOf(spec.Stages, route.Target) is var to and >= 0 && !spec.Stages[to].OnlyOnFail,
        _ => false,
    } || LeadsToAnotherStep(spec, stage, route.Else, inFailed)
      || (route is { Loop: not null, Else: null } && !inFailed && LeadsToAnotherStep(spec, stage, RouteFor(stage, CatalogRouteKeys.Failed), inFailed: true))
      || route.Ask?.Choices?.Values.Any(c => LeadsToAnotherStep(spec, stage, c, inFailed)) == true);

    // ── What a receipt says about the calls ─────────────────────────────

    /// <summary>The status of each call of <c>after</c>, in its order; null when the receipt does not have them all.</summary>
    private static List<string>? StatusesIn(CatalogStageSpec stage, StepReceipt receipt)
        => stage.After is { } after && receipt.Calls is { } calls && CatalogCalls.AreValid(calls, after.Count)
            ? Enumerable.Range(0, after.Count).Select(i => calls.Single(c => c.Id == CatalogCalls.IdOf(i)).Status).ToList()
            : null;

    /// <summary>A call of <c>after</c> that changes something is done, or nobody can say that it is not.</summary>
    private static bool MayHaveCalled(CatalogStageSpec stage, StepReceipt receipt)
        => stage.After is { } after && after.Where((call, i) => call.Changes
            && (StatusesIn(stage, receipt)?[i] ?? CatalogCalls.Unknown) is CatalogCalls.Done or CatalogCalls.Unknown).Any();

    private static CatalogFlowState WithCalled(CatalogFlowState state, CatalogStageSpec stage)
        => state.CalledStages?.Contains(stage.StageId, StringComparer.Ordinal) == true ? state
            : state with { CalledStages = (state.CalledStages ?? new()).Append(stage.StageId).ToList() };

    /// <summary>Another attempt could repeat a call. That holds for a call of any earlier attempt too: only a person may start one.</summary>
    private static bool RepeatsACall(CatalogFlowState state, CatalogStageSpec stage)
        => stage.Call?.Changes == true || state.CalledStages?.Contains(stage.StageId, StringComparer.Ordinal) == true;

    /// <summary>
    /// What a refused or unapproved call leads to; null when the receipt has none. A "no" to a push, a pull
    /// request or a merge ends the run as not delivered, whatever was done before it. Any other call that is
    /// refused after one that happened is a failure, with something to undo.
    /// </summary>
    private static CatalogFlowState? TakeRefusal(CatalogFlowState state, CatalogStageSpec stage, StepReceipt receipt, string? unfinished)
    {
        var statuses = StatusesIn(stage, receipt);
        var key = statuses?.Contains(CatalogCalls.Denied) == true ? CatalogRouteKeys.Denied
            : statuses?.Contains(CatalogCalls.NeedsApproval) == true && unfinished != CatalogRouteKeys.Denied ? CatalogRouteKeys.NeedsApproval
            : unfinished;
        if (key is not (CatalogRouteKeys.Denied or CatalogRouteKeys.NeedsApproval)) return null;

        if (key == CatalogRouteKeys.Denied && RefusesDelivery())
            return Take(state with { DeliveryRefused = true }, stage, new Cause(key, ReasonDeclined, $"The delivery at stage '{stage.StageId}' was refused."));
        return statuses is not null && MayHaveCalled(stage, receipt) ? FailCalls(WithCalled(state, stage), stage) : Take(state, stage, key);

        // Without a word on which call it was, it counts as the one that delivers.
        bool RefusesDelivery() => stage.After is { } after && statuses?.Contains(CatalogCalls.Denied) == true
            ? after.Where((call, i) => call.Delivers && statuses[i] == CatalogCalls.Denied).Any()
            : Delivers(stage);
    }

    private static CatalogFlowState FailCalls(CatalogFlowState state, CatalogStageSpec stage, bool mayRetry = false)
        => FailOrRetry(state, stage, ReasonCallsIncomplete, $"Stage '{stage.StageId}' did not finish all its calls.", mayRetry);

    /// <summary>Where the run goes when a call of <c>after</c> is not done; null when all are, or when the model's turn failed before them.</summary>
    private static CatalogFlowState? TakeUnfinishedCalls(CatalogFlowState state, CatalogStageSpec stage, StepReceipt receipt, bool mayRetry)
    {
        if (stage.After is not { } after) return null;
        if (StatusesIn(stage, receipt) is not { } statuses)
            return FailOrRetry(state, stage, ReasonCallsMissing, $"Stage '{stage.StageId}' did not report its calls.", mayRetry);
        var first = statuses.FindIndex(s => s != CatalogCalls.Done);
        if (first < 0) return null;
        if (!MayHaveCalled(stage, receipt))
        {
            if (after[first].Type == CatalogCalls.VerifyGate && statuses[first] == CatalogCalls.Failed) return ReviseOrEscalate(state, stage, mayRetry);
            if (first == 0 && statuses.All(s => s == CatalogCalls.Skipped) && receipt.Status != ReceiptStatus.Succeeded) return null;
        }
        return FailCalls(state, stage, mayRetry);
    }

    /// <summary>The checks whose flags the receipt must carry. Those of <c>after</c> count once every call is done.</summary>
    private static IEnumerable<string> ChecksToProve(CatalogStageSpec stage, StepReceipt receipt)
        => stage.Call is not null || StatusesIn(stage, receipt)?.All(s => s == CatalogCalls.Done) == true
            ? CallsOf(stage).SelectMany(c => c.Checks ?? new())
            : Enumerable.Empty<string>();

    // ── The checker ─────────────────────────────────────────────────────

    /// <summary>
    /// The refusals for <c>action_key</c> in a version that says it needs engine 14 (only <c>call</c> says what is done and
    /// proves it), and for a call under its old type in one that says it needs the engine with the new one.
    /// </summary>
    public static IEnumerable<string> OldCallProblems(string? specJson, int declaredEngine)
    {
        if (declaredEngine < ActionKeyRefusedSince || string.IsNullOrWhiteSpace(specJson)) return Array.Empty<string>();
        try
        {
            var stages = (JsonSerializer.Deserialize<CatalogFlowSpec>(specJson)?.Stages ?? new()).Where(s => s is not null).ToList();
            var problems = stages.Where(s => s.ActionKey is not null)
                .Select(s => $"stage '{s.StageId}': action_key is not allowed from engine {ActionKeyRefusedSince} on; use call").ToList();
            if (declaredEngine >= CatalogCalls.MovedInEngine)
            {
                problems.AddRange(from stage in stages
                                  from call in CallsOf(stage)
                                  where call.Known?.MovedTo is not null
                                  select $"stage '{stage.StageId}': {call.Key} is a {call.Known!.MovedTo} from engine {CatalogCalls.MovedInEngine} on, not a {call.Type}");
            }
            return problems;
        }
        catch (JsonException)
        {
            return Array.Empty<string>(); // ValidateSpec says what is wrong with it.
        }
    }

    private static void ValidateCalls(CatalogFlowSpec spec, List<string> errors)
    {
        foreach (var stage in spec.Stages)
        {
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (stage.Call is not null)
            {
                if (!stage.IsBookkeeping) Error("call is only allowed on a bookkeeping stage");
                if (stage.ActionKey is not null) Error("a stage has either call or action_key");
            }
            if (stage.After is { } after)
            {
                if (stage.Kind != CatalogStageKinds.Work) Error("after is only allowed on a work stage");
                if (stage.ForEach is not null) Error("after cannot be used with for_each");
                if (after.Count is 0 or > CatalogCalls.MaxAfter) Error($"after has 1 to {CatalogCalls.MaxAfter} calls");
                if (after.Any(c => c is null)) Error("after holds an entry that is not a call");
            }
            foreach (var call in CallsOf(stage)) ValidateCall(spec, stage, call, Error);

            if (!Delivers(stage)) continue;
            if (stage.OnlyOnFail || stage.Finally) Error("a push, a pull request or a merge cannot be on an only_on_fail or finally stage");
            // Otherwise a "no" to a push could turn into, say, a merge on the computer.
            if (stage.Routes?.GetValueOrDefault(CatalogRouteKeys.Denied) is { } denied
                && !(denied is { Kind: CatalogRouteKind.Goto, Loop: null, Else: null } && IndexOf(spec.Stages, denied.Target) is var undo and >= 0 && spec.Stages[undo].OnlyOnFail))
                Error("routes.denied may only go to an only_on_fail stage, without a loop: a refused push, pull request or merge ends the run as not delivered");
            foreach (var key in new[] { CatalogRouteKeys.NeedsApproval, CatalogRouteKeys.TimedOut })
                if (LeadsToAnotherStep(spec, stage, stage.Routes?.GetValueOrDefault(key)))
                    Error($"routes.{key} must not lead to another step: nobody approved the push, pull request or merge");
        }
    }

    private static void ValidateCall(CatalogFlowSpec spec, CatalogStageSpec stage, CatalogCall call, Action<string> error)
    {
        if (!CatalogCalls.IsType(call.Type))
        {
            error("a call's type is not a call type of the activity catalog");
            return;
        }
        if (call.Type == CatalogCalls.VerifyGate)
        {
            if (call.Key is not null) error("a verify_gate has checks, not a key");
            if (call.Params is not null) error("a verify_gate has checks, not params");
            if (call.Checks is not { Count: > 0 } checks || checks.Distinct(StringComparer.Ordinal).Count() != checks.Count
                || checks.Any(c => !CatalogCalls.Checks.Contains(c, StringComparer.Ordinal)))
                error($"checks lists one or more different ones of {string.Join(", ", CatalogCalls.Checks)}");
            return;
        }
        if (call.Checks is not null) error("checks is only for verify_gate");
        if (call.Known is not { } known)
        {
            error($"the key of a {call.Type} is not in the activity catalog");
            return;
        }

        var schema = known.Params ?? new Dictionary<string, CallParam>();
        var given = call.Params ?? new();
        var name = known.Key;
        if (known.Flows is { } flows)
        {
            if (call.RunsLocalFlow is not { } local)
            {
                error($"param '{CatalogCalls.LocalFlow}' of {known.Key} is one of {string.Join(", ", flows.Select(f => f.Id))}");
                return;
            }
            (schema, given, name) = (local.Params, given.Where(p => p.Key != CatalogCalls.LocalFlow).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal), local.Id);
            // What it hands back is the output of its stage, and after reports only whether a call is done.
            if (stage.Call is null) error($"{known.Key} hands back a result, so it cannot be in after");
            if (stage.Output is { } output)
            {
                if (output is not { Local: not null, Report: null, Rules: null, ResultFrom: null }) error($"with {known.Key}, output has only local");
                foreach (var field in output.Local?.Keys.Where(f => !local.Result.ContainsKey(f)) ?? Enumerable.Empty<string>())
                    error($"output.local: {local.Id} does not hand back '{field}', only {string.Join(", ", local.Result.Keys)}");
                // Every field is one text, so there is nothing to count.
                foreach (var (field, caps) in output.Local ?? new())
                    if (local.Result.ContainsKey(field) && caps.ValueKind == JsonValueKind.Object && caps.EnumerateObject().Any(c => c.Name != "max_chars"))
                        error($"output.local: with {known.Key}, '{field}' has only max_chars");
            }
        }
        if (given.Keys.Any(p => !schema.ContainsKey(p))) error($"{name} has no param of a name that is given");
        foreach (var (key, param) in schema)
        {
            if (given.TryGetValue(key, out var value)) ValidateParam(spec, stage, value, param, $"param '{key}' of {name}", error);
            else if (param.Required) error($"{name} needs param '{key}'");
        }

        if (known.Results is not { } results) return;
        // The receipt has one result, and after reports only whether a call is done.
        if (stage.Call is null) error($"{known.Key} reports a result, so it cannot be in after");
        if (stage.ForEach is not null) error($"{known.Key} cannot be used with for_each");
        var possible = results.Where(r => r.NeedsParam is null || given.ContainsKey(r.NeedsParam)).Select(r => r.Result).ToList();
        if (stage.Call is not null && (stage.Result is null || !possible.ToHashSet(StringComparer.Ordinal).SetEquals(stage.Result)))
            error($"a stage with {known.Key} declares the result {string.Join(", ", possible)}"
                + string.Concat(results.Where(r => !possible.Contains(r.Result)).Select(r => $"; {r.Result} needs {r.NeedsParam}")));
    }

    private static void ValidateParam(CatalogFlowSpec spec, CatalogStageSpec stage, JsonElement value, CallParam param, string at, Action<string> error)
    {
        if (param.Type == CatalogCalls.Data)
        {
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1 || !value.TryGetProperty("from", out var from)
                || from.ValueKind != JsonValueKind.String || CatalogPlaceholders.Split(from.GetString()!) is not { } path)
                error($"{at} is {{\"from\": \"stage.field\"}}, and nothing else");
            else if (stage.ReadsStages?.Contains(path.Stage, StringComparer.Ordinal) != true)
                error($"{at} names a stage that is not in reads_stages");
            else if (IndexOf(spec.Stages, path.Stage) is var read and >= 0 && spec.Stages[read].IsGate)
                error($"{at} names a gate, which has no list");
            return;
        }
        if (param.FillOnly && !IsOneStageField(value))
        {
            error($"{at} is {{\"fill\": \"{{stage.field}}\"}}, and nothing else: the value comes from an earlier stage");
            return;
        }
        // A report has only fixed values, numbers and hashes: none of them is an id that the stage handed back.
        if (param.FillOnly && CatalogPlaceholders.Read(value.GetProperty("fill").GetString()!) is [{ Stage: { } source } field]
            && IndexOf(spec.Stages, source) is var made and >= 0 && spec.Stages[made].Output?.Report?.ContainsKey(field.Name) == true)
        {
            error($"{at} takes a field of output.local, not one of output.report");
            return;
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (!param.Fill)
            {
                error($"{at} takes no fill");
                return;
            }
            if (value.EnumerateObject().Count() != 1 || !value.TryGetProperty("fill", out var text) || text.ValueKind != JsonValueKind.String)
                error($"{at}: an object holds only fill, a text");
            else
                ValidateTemplate(spec, stage, new CatalogFill { Fill = text.GetString()! }, param.MaxChars ?? MaxTemplate, at, error, closedOnly: param.Values is not null);
            return;
        }

        switch (param.Type)
        {
            case "bool" when value.ValueKind is not (JsonValueKind.True or JsonValueKind.False):
                error($"{at} is true or false");
                break;
            case "text" when param.MaxChars is { } max:
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Length > max)
                    error($"{at} is a text of 1 to {max} characters");
                break;
            case "text" when value.ValueKind != JsonValueKind.String || !CatalogCalls.IsRef(value.GetString()):
                error($"{at} is a branch name");
                break;
            case "id" when !(value.ValueKind == JsonValueKind.Number ? value.TryGetInt64(out var id) && id >= 1
                : value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) && value.GetString()!.Length <= param.MaxChars):
                error($"{at} is a whole number of at least 1, or a text of 1 to {param.MaxChars} characters");
                break;
            case "whole_number" when value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) || n < param.Min:
                error($"{at} is a whole number of at least {param.Min}");
                break;
            case "text_list" when value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > CatalogCalls.MaxListValues:
                error($"{at} is a list of 1 to {CatalogCalls.MaxListValues} values");
                break;
            case "text_list":
                foreach (var entry in value.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object) ValidateParam(spec, stage, entry, param, at, error);
                    else if (entry.ValueKind != JsonValueKind.String || param.Values?.Contains(entry.GetString(), StringComparer.Ordinal) == false)
                        error($"{at} holds a value that is not in the activity catalog");
                }
                break;
        }
    }

    /// <summary>One placeholder of a stage and no other text. An input is a value of the spec, so it does not count.</summary>
    private static bool IsOneStageField(JsonElement value)
        => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 1 && value.TryGetProperty("fill", out var fill)
           && fill.ValueKind == JsonValueKind.String && fill.GetString() is { } text
           && CatalogPlaceholders.Read(text) is [{ Stage: { } stage } only] && text == $"{{{stage}.{only.Name}}}";

    // ── Dry runs ────────────────────────────────────────────────────────

    private static IEnumerable<StageOutput> PassingCalls(CatalogStageSpec stage)
    {
        if (stage.Call is not null) yield return StageOutputs.ActionDone;
        if (stage.After is { } after)
        {
            yield return StageOutputs.Of("calls", new JsonArray(after
                .Select((_, i) => (JsonNode)new JsonObject { ["id"] = CatalogCalls.IdOf(i), ["status"] = CatalogCalls.Done }).ToArray()));
        }
        var checks = CallsOf(stage).SelectMany(c => c.Checks ?? new()).ToHashSet(StringComparer.Ordinal);
        if (checks.Contains(CatalogCalls.Tests)) yield return StageOutputs.TestsPassed;
        if (checks.Contains(CatalogCalls.Lint)) yield return StageOutputs.LintPassed;
    }
}
