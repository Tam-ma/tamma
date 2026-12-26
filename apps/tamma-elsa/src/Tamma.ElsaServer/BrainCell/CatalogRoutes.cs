using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>The keys of a stage's <c>routes</c> that the engine itself fires.</summary>
public static class CatalogRouteKeys
{
    public const string Pass = "pass";
    public const string Revise = "revise";
    public const string Failed = "failed";
    public const string Blocked = "blocked";
    public const string Denied = "denied";
    public const string NeedsApproval = "needs_approval";
    public const string TimedOut = "timed_out";

    /// <summary>A stage would start a child below the deepest level a run may have.</summary>
    public const string DepthLimit = "depth_limit";

    /// <summary>The step reported another hash than the locked one it must match.</summary>
    public const string HashChanged = "hash_changed";

    /// <summary>
    /// A commit stage had nothing to commit. Only there does the engine fire it, so it is not in <see cref="IsReserved"/>: elsewhere
    /// it is a name a flow may give a result or an outcome (<see cref="CatalogFlowPolicy.FiresItself"/>).
    /// </summary>
    public const string NothingToDo = Tamma.Activities.BrainCell.DesktopActionOutcomes.NothingToDo;

    public static bool IsReserved(string key)
        => key is Pass or Revise or Failed or Blocked or Denied or NeedsApproval or TimedOut or HashChanged or DepthLimit;
}

/// <summary>The closed ids a flow declares: results, choices, loops, outcomes and ask reasons.</summary>
public static partial class CatalogIds
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);
}

public enum CatalogRouteKind { Next, Goto, End, Escalate, Halt, Ask, Retry, Invalid }

/// <summary>A named counter for the routes that name it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogLoop
{
    /// <summary>Null only when every route into the loop is a person's own choice.</summary>
    [JsonPropertyName("max")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Max { get; init; }
}

/// <summary>A pause for a person. Without choices it offers <c>retry</c> and <c>abort</c>.</summary>
public sealed record CatalogAsk
{
    public Dictionary<string, CatalogRoute>? Choices { get; init; }
    public string? Reason { get; init; }

    /// <summary>The run waits until a person answers or cancels it.</summary>
    public bool NoTimeout { get; init; }

    /// <summary>The client shows these questions from its own output, of this stage or one it reads.</summary>
    public CatalogQuestionsFrom? QuestionsFrom { get; init; }

    /// <summary><c>"answers": "orchestrator"</c>: the client's Orchestrator may pick a choice that keeps the run going. Left out, only a person answers.</summary>
    public bool Orchestrator { get; init; }
}

/// <summary>Where a run goes next. See the README's routing section for the JSON forms.</summary>
[JsonConverter(typeof(CatalogRouteConverter))]
public sealed record CatalogRoute
{
    public required CatalogRouteKind Kind { get; init; }

    /// <summary>The stage of a <c>goto</c>, or the outcome of an <c>end</c>.</summary>
    public string? Target { get; init; }

    /// <summary>On an <c>end</c>: the flow the client offers the person after the run. The cell never starts it.</summary>
    public string? NextFlow { get; init; }

    /// <summary>
    /// On a <c>goto</c> or an <c>end</c>: taking it goes on, or finishes, while something found is still open (a review problem, a
    /// known issue, tech debt, an unchecked criterion). Only a person takes it, and the run notes where.
    /// </summary>
    public bool AcceptsOpenFindings { get; init; }
    public string? Loop { get; init; }
    public CatalogRoute? Else { get; init; }
    public List<string>? Reset { get; init; }
    public CatalogAsk? Ask { get; init; }

    /// <summary>On <c>retry</c>: 1 means one more failure uses up the stage's retries. Null gives all of them back.</summary>
    public int? Attempts { get; init; }

    /// <summary>What is wrong with a route that cannot be read; the checker reports it with its place.</summary>
    public string? Problem { get; init; }
    public JsonElement? Raw { get; init; }

    public static CatalogRoute Of(CatalogRouteKind kind) => new() { Kind = kind };
    public static CatalogRoute To(string stageId) => new() { Kind = CatalogRouteKind.Goto, Target = stageId };
}

/// <summary>
/// Reads the string and object forms of a route. A route it cannot read becomes
/// <see cref="CatalogRouteKind.Invalid"/>, so the checker can say which stage and key it is on.
/// </summary>
public sealed class CatalogRouteConverter : JsonConverter<CatalogRoute>
{
    private const string End = "end";
    private const string NextFlow = "next_flow";
    private const string AcceptsOpenFindings = "accepts_open_findings";

    public override bool HandleNull => true;

    public override CatalogRoute Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => Parse(JsonElement.ParseValue(ref reader));

    private static CatalogRoute Parse(JsonElement e)
    {
        try
        {
            return e.ValueKind switch
            {
                JsonValueKind.String => ParseWord(e.GetString()!),
                JsonValueKind.Object => ParseObject(e),
                _ => throw new FormatException("a route is a word or an object"),
            };
        }
        catch (FormatException ex)
        {
            return new CatalogRoute { Kind = CatalogRouteKind.Invalid, Problem = ex.Message, Raw = e.Clone() };
        }
    }

    private static CatalogRoute ParseWord(string word) => word switch
    {
        "next" => CatalogRoute.Of(CatalogRouteKind.Next),
        "complete" => new CatalogRoute { Kind = CatalogRouteKind.End, Target = CatalogFlowPolicy.OutcomeCompleted },
        "escalate" => CatalogRoute.Of(CatalogRouteKind.Escalate),
        "halt" => CatalogRoute.Of(CatalogRouteKind.Halt),
        "ask" => new CatalogRoute { Kind = CatalogRouteKind.Ask, Ask = new CatalogAsk() },
        "retry" => CatalogRoute.Of(CatalogRouteKind.Retry),
        _ => throw new FormatException("not a route word (next, complete, escalate, halt, ask or retry)"),
    };

    private static CatalogRoute ParseObject(JsonElement e)
    {
        var fields = Fields(e);
        if (fields.ContainsKey("goto"))
        {
            Only(fields, "goto", "loop", "else", "reset", AcceptsOpenFindings);
            return new CatalogRoute
            {
                Kind = CatalogRouteKind.Goto,
                Target = Text(fields, "goto"),
                Loop = fields.ContainsKey("loop") ? Text(fields, "loop") : null,
                Else = fields.TryGetValue("else", out var other) ? Parse(other) : null,
                Reset = fields.TryGetValue("reset", out var reset) ? Texts(reset) : null,
                AcceptsOpenFindings = Accepts(fields),
            };
        }
        if (fields.ContainsKey(End))
        {
            Only(fields, End, NextFlow, AcceptsOpenFindings);
            return new CatalogRoute
            {
                Kind = CatalogRouteKind.End, Target = Text(fields, End),
                NextFlow = fields.ContainsKey(NextFlow) ? Text(fields, NextFlow) : null,
                AcceptsOpenFindings = Accepts(fields),
            };
        }
        if (fields.TryGetValue("ask", out var ask))
        {
            Only(fields, "ask");
            if (ask.ValueKind != JsonValueKind.Object) throw new FormatException("ask is an object with choices, reason, timeout, answers and questions_from");
            var inner = Fields(ask);
            Only(inner, "choices", "reason", "timeout", "answers", "questions_from");
            if (inner.ContainsKey("timeout") && Text(inner, "timeout") != CatalogFlowPolicy.NoTimeout)
                throw new FormatException("timeout is none, or left out");
            if (inner.ContainsKey("answers") && Text(inner, "answers") != CatalogAnswerRules.Orchestrator)
                throw new FormatException("answers is orchestrator, or left out");
            return new CatalogRoute
            {
                Kind = CatalogRouteKind.Ask,
                Ask = new CatalogAsk
                {
                    Choices = inner.TryGetValue("choices", out var choices)
                        ? Fields(choices).ToDictionary(c => c.Key, c => Parse(c.Value), StringComparer.Ordinal)
                        : null,
                    Reason = inner.ContainsKey("reason") ? Text(inner, "reason") : null,
                    NoTimeout = inner.ContainsKey("timeout"),
                    Orchestrator = inner.ContainsKey("answers"),
                    QuestionsFrom = inner.TryGetValue("questions_from", out var from) ? Questions(from) : null,
                },
            };
        }
        if (fields.TryGetValue("retry", out var retry))
        {
            Only(fields, "retry");
            var inner = Fields(retry);
            Only(inner, "attempts");
            if (!inner.TryGetValue("attempts", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var attempts) || attempts != 1)
                throw new FormatException("retry takes only {\"attempts\": 1}");
            return new CatalogRoute { Kind = CatalogRouteKind.Retry, Attempts = 1 };
        }
        throw new FormatException("a route object holds goto, end, ask or retry");
    }

    private static CatalogQuestionsFrom Questions(JsonElement e)
    {
        try { return e.Deserialize<CatalogQuestionsFrom>() ?? throw new FormatException("questions_from is an object with stage, field and dedupe"); }
        catch (JsonException) { throw new FormatException("questions_from is an object with stage, field and dedupe"); }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new FormatException("an object is expected here");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
            if (!fields.TryAdd(p.Name, p.Value)) throw new FormatException("a field is written twice");
        return fields;
    }

    private static void Only(Dictionary<string, JsonElement> fields, params string[] known)
    {
        if (fields.Keys.FirstOrDefault(k => !known.Contains(k, StringComparer.Ordinal)) is { } other)
            throw new FormatException($"only {string.Join(", ", known)} may be used together here, not '{JsonEncodedText.Encode(other)}'");
    }

    private static string Text(Dictionary<string, JsonElement> fields, string name)
        => fields[name] is { ValueKind: JsonValueKind.String } e ? e.GetString()! : throw new FormatException($"{name} is a string");

    private static bool Accepts(Dictionary<string, JsonElement> fields)
        => fields.TryGetValue(AcceptsOpenFindings, out var e)
           && (e.ValueKind == JsonValueKind.True ? true : throw new FormatException($"{AcceptsOpenFindings} is true, or left out"));

    private static List<string> Texts(JsonElement e)
        => e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0 && e.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)
            ? e.EnumerateArray().Select(x => x.GetString()!).ToList()
            : throw new FormatException("reset is a list of loop names");

    public override void Write(Utf8JsonWriter writer, CatalogRoute value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case CatalogRouteKind.Next: writer.WriteStringValue("next"); return;
            case CatalogRouteKind.Escalate: writer.WriteStringValue("escalate"); return;
            case CatalogRouteKind.Halt: writer.WriteStringValue("halt"); return;
            case CatalogRouteKind.Retry when value.Attempts is null: writer.WriteStringValue("retry"); return;
            case CatalogRouteKind.Ask when value.Ask is null or { Choices: null, Reason: null, NoTimeout: false, Orchestrator: false, QuestionsFrom: null }: writer.WriteStringValue("ask"); return;
            case CatalogRouteKind.Invalid:
                if (value.Raw is { } raw) raw.WriteTo(writer);
                else writer.WriteNullValue();
                return;
        }

        writer.WriteStartObject();
        switch (value.Kind)
        {
            case CatalogRouteKind.Goto:
                writer.WriteString("goto", value.Target);
                if (value.Loop is not null) writer.WriteString("loop", value.Loop);
                if (value.Else is not null)
                {
                    writer.WritePropertyName("else");
                    Write(writer, value.Else, options);
                }
                if (value.Reset is not null)
                {
                    writer.WriteStartArray("reset");
                    foreach (var loop in value.Reset) writer.WriteStringValue(loop);
                    writer.WriteEndArray();
                }
                if (value.AcceptsOpenFindings) writer.WriteBoolean(AcceptsOpenFindings, true);
                break;
            case CatalogRouteKind.End:
                writer.WriteString(End, value.Target);
                if (value.NextFlow is not null) writer.WriteString(NextFlow, value.NextFlow);
                if (value.AcceptsOpenFindings) writer.WriteBoolean(AcceptsOpenFindings, true);
                break;
            case CatalogRouteKind.Retry:
                writer.WriteStartObject("retry");
                writer.WriteNumber("attempts", value.Attempts!.Value);
                writer.WriteEndObject();
                break;
            case CatalogRouteKind.Ask:
                writer.WriteStartObject("ask");
                if (value.Ask!.Choices is { } choices)
                {
                    writer.WriteStartObject("choices");
                    foreach (var (id, route) in choices)
                    {
                        writer.WritePropertyName(id);
                        Write(writer, route, options);
                    }
                    writer.WriteEndObject();
                }
                if (value.Ask.Reason is not null) writer.WriteString("reason", value.Ask.Reason);
                if (value.Ask.NoTimeout) writer.WriteString("timeout", CatalogFlowPolicy.NoTimeout);
                if (value.Ask.Orchestrator) writer.WriteString("answers", CatalogAnswerRules.Orchestrator);
                if (value.Ask.QuestionsFrom is { } from)
                {
                    writer.WritePropertyName("questions_from");
                    JsonSerializer.Serialize(writer, from);
                }
                writer.WriteEndObject();
                break;
        }
        writer.WriteEndObject();
    }
}

/// <summary>A pause that waits for a person. It is part of the saved state, so it survives a restart.</summary>
public sealed record CatalogPendingAsk
{
    /// <summary>The route key that led here.</summary>
    public required string Key { get; init; }
    public required string ReasonCode { get; init; }

    /// <summary>The flow's own choices; null means the built-in ones for <see cref="Key"/>.</summary>
    public Dictionary<string, CatalogRoute>? Choices { get; init; }

    /// <summary>True for the built-in approve/deny pause of an action that still needs approval.</summary>
    public bool Approval { get; init; }

    /// <summary>False when the stage's action never happened, so an unanswered pause has nothing to undo.</summary>
    public bool CanUndo { get; init; }

    /// <summary>The step did not even start, so only the undo of earlier work may run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeverStarted { get; init; }

    /// <summary>It waits until a person answers or cancels the run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoTimeout { get; init; }

    /// <summary>The Orchestrator may pick a choice that keeps the run going.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Orchestrator { get; init; }

    /// <summary>
    /// True when an external risky action is unverified or already applied: saved independently of the flow's route
    /// so custom route reasons/choices can never restore blind <c>retry</c> (only <c>check_again</c>, <c>confirm_done</c>, <c>abort</c>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RiskyDoubt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogQuestionsFrom? QuestionsFrom { get; init; }
}

/// <summary>How a run ends once its <c>finally</c> stages have run. They never change it.</summary>
/// <param name="Outcome">The declared outcome, when a route named one.</param>
/// <param name="NextFlow">The flow to offer then, when the route named one.</param>
public sealed record CatalogPendingEnd(string Kind, string StageId, string? ReasonCode, string? Message, string? Outcome = null, string? NextFlow = null);
