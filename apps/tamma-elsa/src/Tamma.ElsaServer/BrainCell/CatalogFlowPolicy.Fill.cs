using System.Text.Json;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Text only the client can fill, and questions only the client has (engine 9). The cell checks what a
/// text names when the flow loads and hands the template on. Nothing here ever fills one.
/// </summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>The client's cap on a filled gate question. A template that is longer by itself could never fit.</summary>
    public const int MaxQuestion = 1000;
    public const int MaxTemplate = 4000;

    /// <summary>The first engine whose versions may not have a brace in plain text.</summary>
    private const int BracesRefusedSince = 9;

    private static bool AsksLocalText(CatalogStageSpec stage) => stage.HumanApprovalQuestion?.Template is not null || stage.QuestionsFrom is not null;

    private static IEnumerable<CatalogFill> TemplatesOf(CatalogStageSpec stage)
    {
        if (stage.Brief?.Template is { } brief) yield return brief;
        if (stage.HumanApprovalQuestion?.Template is { } question) yield return question;
        foreach (var value in CallsOf(stage).SelectMany(c => c.Params?.Values.ToList() ?? new()))
            foreach (var entry in value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : new List<JsonElement> { value })
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("fill", out var fill) && fill.ValueKind == JsonValueKind.String)
                    yield return new CatalogFill { Fill = fill.GetString()! };
    }

    /// <summary>The stages whose output a text or the questions of this stage cannot do without.</summary>
    private static IEnumerable<string> NeededBy(CatalogStageSpec stage)
        => TemplatesOf(stage).SelectMany(t => CatalogPlaceholders.Read(t.Fill) ?? Array.Empty<CatalogPlaceholders.Placeholder>())
            .Select(p => p.Stage).OfType<string>().Concat(stage.QuestionsFrom is { } q ? new[] { q.Stage } : Array.Empty<string>());

    /// <summary>True for a version whose client must know <c>call</c>, <c>after</c>, <c>fill</c> or <c>questions_from</c>.</summary>
    public static bool NeedsCallsAndFill(CatalogFlowSpec spec)
        => spec.Stages.Any(s => s.Call is not null || s.After is not null || s.Brief?.Template is not null || AsksLocalText(s)
            || s.Routes?.Values.Any(HasQuestions) == true);

    private static bool HasQuestions(CatalogRoute? route)
        => route is not null && (route.Ask?.QuestionsFrom is not null || HasQuestions(route.Else) || route.Ask?.Choices?.Values.Any(HasQuestions) == true);

    /// <summary>True when an ask on this route takes its questions from <paramref name="stage"/>.</summary>
    private static bool AsksFrom(CatalogRoute? route, string stage)
        => route is not null && (route.Ask?.QuestionsFrom?.Stage == stage || AsksFrom(route.Else, stage) || route.Ask?.Choices?.Values.Any(c => AsksFrom(c, stage)) == true);

    // ── Waits ───────────────────────────────────────────────────────────

    /// <summary>What the current wait shows that only the client has; null for a wait with fixed text.</summary>
    private static CatalogWaitText? WaitTextOf(CatalogFlowState state, CatalogStageSpec stage)
    {
        if (state.PendingAsk is { } ask)
            return ask.QuestionsFrom is { } from ? new CatalogWaitText { QuestionsFrom = from, ReadsStages = new() { from.Stage } } : null;
        return AsksLocalText(stage)
            ? new CatalogWaitText { Question = stage.HumanApprovalQuestion?.Template, QuestionsFrom = stage.QuestionsFrom, ReadsStages = ReadsStagesFor(state, stage) }
            : null;
    }

    /// <summary>The client could not show the wait. Nobody answered it, so nothing is approved.</summary>
    private static CatalogFlowState NotShown(CatalogFlowState state, CatalogStageSpec stage, string reason)
    {
        var message = $"The question at stage '{stage.StageId}' could not be shown ({reason}).";
        if (state.PendingAsk is { } ask)
        {
            var answered = state with { PendingAsk = null };
            return UndoAfter(state, stage, ask) is var undo and not TheEnd
                ? EnterUndo(answered, stage, undo, reason)
                : End(answered, Tamma.Activities.BrainCell.DesktopDirectiveKinds.Escalate, reason, message);
        }
        // Before a step, the step never started: there is nothing to undo.
        return stage.IsGate || state.FailedStageId is not null || state.PendingEnd is not null
            ? Take(state, stage, CatalogRouteKeys.Failed, reason, message)
            : End(state, Tamma.Activities.BrainCell.DesktopDirectiveKinds.Escalate, reason, message);
    }

    /// <summary>Keeps that a gate with questions was answered, so that a later stage can read the answers on the computer.</summary>
    private static CatalogFlowState WithAnswers(CatalogFlowState state, CatalogStageSpec stage)
        => stage.QuestionsFrom is null || state.StagesWithResult.Contains(stage.StageId, StringComparer.Ordinal) ? state
            : state with { StagesWithResult = state.StagesWithResult.Append(stage.StageId).ToList() };

    /// <summary>Why the client did not start the step, when it could not fill one of its texts.</summary>
    private static string? NotFilled(CatalogStageSpec stage, StepReceipt receipt)
        => receipt is { Status: ReceiptStatus.Failed, ActionOutcome: null } && CatalogFillReasons.IsKnown(receipt.ReasonCode) && TemplatesOf(stage).Any()
           && (receipt.Calls is null || StatusesIn(stage, receipt)?.All(s => s == CatalogCalls.Skipped) == true)
            ? receipt.ReasonCode
            : null;

    // ── The checker ─────────────────────────────────────────────────────

    private static void ValidateTexts(CatalogFlowSpec spec, List<string> errors)
    {
        foreach (var stage in spec.Stages)
        {
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (stage.Brief?.Template is { } brief) ValidateTemplate(spec, stage, brief, MaxTemplate, "brief", Error);
            if (stage.HumanApprovalQuestion?.Template is { } question)
            {
                ValidateTemplate(spec, stage, question, MaxQuestion, "human_approval_question", Error);
                if (!stage.RequiresApproval) Error("a filled human_approval_question needs human_approval_action, or nobody is asked");
            }
            if (stage.QuestionsFrom is { } from)
            {
                if (!stage.IsGate) Error("questions_from is only allowed on a gate or in an ask");
                ValidateQuestions(from, own: false, Error);
            }
            foreach (var ask in (stage.Routes?.Values.SelectMany(AsksIn) ?? Enumerable.Empty<CatalogAsk>()).Where(a => a.QuestionsFrom is not null))
            {
                ValidateQuestions(ask.QuestionsFrom!, own: true, Error);
                ValidateChoiceIds(ask.Choices?.Keys, Error);
            }
            if (!AsksLocalText(stage)) continue;
            ValidateChoiceIds(stage.Choices?.Keys, Error);
            if (stage.IsGate && GoesOn(stage, RouteFor(stage, CatalogRouteKeys.Failed)))
                Error("routes.failed must not go on: a question that could not be shown was not approved");

            void ValidateQuestions(CatalogQuestionsFrom questions, bool own, Action<string> error)
            {
                var isOwn = own && questions.Stage == stage.StageId;
                if (!isOwn && stage.ReadsStages?.Contains(questions.Stage, StringComparer.Ordinal) != true)
                    error("questions_from.stage is not in reads_stages" + (own ? ", and not the stage itself" : ""));
                else if (IndexOf(spec.Stages, questions.Stage) is var at and >= 0
                         && !(spec.Stages[at].Output?.Local is { } local && local.TryGetValue(questions.Field ?? "", out var field)
                              && field.ValueKind == JsonValueKind.Object && field.TryGetProperty("max_items", out _)))
                    error("questions_from.field is a list of that stage's output.local, one with max_items");
            }
        }

        static void ValidateChoiceIds(IEnumerable<string>? ids, Action<string> error)
        {
            foreach (var id in ids?.Where(CatalogFillReasons.IsKnown) ?? Enumerable.Empty<string>()) error($"'{id}' is a reason, not a choice");
        }

        bool GoesOn(CatalogStageSpec gate, CatalogRoute? route) => route is not null && (route.Kind == CatalogRouteKind.Next
            || (route.Kind == CatalogRouteKind.Goto && IndexOf(spec.Stages, route.Target) is var to && to > IndexOf(spec.Stages, gate.StageId) && !spec.Stages[to].OnlyOnFail)
            || GoesOn(gate, route.Else) || route.Ask?.Choices?.Values.Any(c => GoesOn(gate, c)) == true);

        static IEnumerable<CatalogAsk> AsksIn(CatalogRoute? route)
            => route is null ? Enumerable.Empty<CatalogAsk>()
                : (route.Ask is { } ask ? new[] { ask }.Concat(ask.Choices?.Values.SelectMany(AsksIn) ?? Enumerable.Empty<CatalogAsk>()) : Enumerable.Empty<CatalogAsk>())
                .Concat(AsksIn(route.Else));
    }

    /// <summary>What is wrong is said without repeating the text.</summary>
    private static void ValidateTemplate(
        CatalogFlowSpec spec, CatalogStageSpec stage, CatalogFill template, int cap, string at, Action<string> error, bool closedOnly = false)
    {
        if (template.Fill is null || template.Fill.Length > cap)
        {
            error($"{at}: a text to fill has at most {cap} characters");
            return;
        }
        if (CatalogPlaceholders.Read(template.Fill) is not { } placeholders)
        {
            error($"{at}: a brace is only for a whole placeholder, {{stage.field}} or {{input.name}}");
            return;
        }
        if (placeholders.Count == 0) error($"{at} has no placeholder, so it is plain text and needs no fill");
        foreach (var placeholder in placeholders)
        {
            if (placeholder.Stage is not { } from)
            {
                if (spec.Inputs?.ContainsKey(placeholder.Name) != true) error($"{at} names an input the flow does not declare");
                if (IndexOf(spec.Stages, CatalogPlaceholders.Input) >= 0)
                    error($"{at}: a stage cannot be called '{CatalogPlaceholders.Input}' in a flow that fills in inputs");
            }
            else if (stage.ReadsStages?.Contains(from, StringComparer.Ordinal) != true)
            {
                error($"{at} names a stage that is not in reads_stages");
            }
            else if (IndexOf(spec.Stages, from) is var read and >= 0)
            {
                var output = spec.Stages[read].Output;
                var reported = output?.Report?.GetValueOrDefault(placeholder.Name);
                if (reported is null && !IsLocal(output, placeholder.Name)) error($"{at} names a field that the stage does not declare in its output");
                // The client compares the filled value with the list; free text has no place there.
                else if (closedOnly && reported?.Enum is null) error($"{at} takes only an enum or an input, since its values are a fixed list");
            }
        }
    }

    private static bool IsLocal(CatalogOutput? output, string name)
        => output?.Local is { } local && (local.Any(l => l.Key is "sections" or "documents"
            ? l.Value.ValueKind == JsonValueKind.Array && l.Value.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == name)
            : l.Key == name));

    /// <summary>
    /// True when a plain text of the spec, or a name in it, has a brace: it may be a template that somebody forgot
    /// to mark. The one text of a <c>{"fill": "…"}</c> is checked on its own.
    /// </summary>
    public static bool HasPlainBraces(string specJson)
    {
        using var doc = JsonDocument.Parse(specJson);
        return Has(doc.RootElement);

        static bool Has(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => CatalogPlaceholders.HasBrace(e.GetString()),
            JsonValueKind.Array => e.EnumerateArray().Any(Has),
            JsonValueKind.Object => !IsTemplate(e) && e.EnumerateObject().Any(p => CatalogPlaceholders.HasBrace(p.Name) || Has(p.Value)),
            _ => false,
        };

        static bool IsTemplate(JsonElement e)
            => e.EnumerateObject().Count() == 1 && e.TryGetProperty("fill", out var fill) && fill.ValueKind == JsonValueKind.String;
    }

    private const string PlainBraces = "text with { or } must be written as {\"fill\": \"…\"}";

    /// <summary>The refusal for a plain brace in a version that says it needs engine 9, whatever fields it uses.</summary>
    public static string? BraceProblem(string? specJson, int declaredEngine)
        => declaredEngine >= BracesRefusedSince && !string.IsNullOrWhiteSpace(specJson) && RequiredEngine(specJson) < BracesRefusedSince && HasPlainBraces(specJson)
            ? PlainBraces
            : null;

    /// <summary>What only the raw JSON shows.</summary>
    private static void ValidateRawTexts(string specJson, List<string> errors)
    {
        if (RequiredEngine(specJson) >= BracesRefusedSince && HasPlainBraces(specJson)) errors.Add(PlainBraces);
        using var doc = JsonDocument.Parse(specJson);
        foreach (var stage in doc.RootElement.GetProperty("stages").EnumerateArray())
            if (stage.TryGetProperty("question", out var question) && question.ValueKind == JsonValueKind.Object)
                errors.Add($"stage '{stage.GetProperty("stage_id").GetString()}': there is no question field; use human_approval_question");
    }
}
