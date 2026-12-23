using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Api.Authorization;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Text;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Story 39-17 (AC3 / D11) — closed discriminated union representing the parsed
/// outcome of an Orchestrator Agent turn. Never throws on malformed LLM output:
/// <see cref="OrchestratorOutcomeParser"/> fails closed to a typed escalation or
/// refusal-safe outcome.
/// </summary>
public abstract record OrchestratorTurnOutcome
{
    /// <summary>Where the outcome came from, as one of <see cref="OrchestratorDecisionReasons"/>: what the decision's event says.</summary>
    public string Reason { get; init; } = OrchestratorDecisionReasons.ModelDecision;

    public sealed record DecideSelf(
        AcceptanceDecision Decision,
        string ReasoningSummary) : OrchestratorTurnOutcome;

    public sealed record AssignToRole(
        string RoleWire,
        AssignmentBasis Basis,
        string ReasoningSummary) : OrchestratorTurnOutcome
    {
        /// <summary>Set when the agent's reply was refused, so the server chose this role: why, in fixed words.</summary>
        public string? RefusedReply { get; init; }
    }

    public sealed record DispositionEscalation(
        EscalationDisposition Disposition,
        string? Note,
        string ReasoningSummary) : OrchestratorTurnOutcome;

    public sealed record Reply(
        string Text,
        string ReasoningSummary) : OrchestratorTurnOutcome;
}

/// <summary>
/// Fail-closed parser for Orchestrator Agent final turn responses (D11).
/// Strips optional Markdown JSON fences and parses the structured routing payload.
/// An acceptance reply is used only when it has the complete published shape; any other one fails closed to
/// <see cref="OrchestratorTurnOutcome.DecideSelf"/> carrying
/// <see cref="AcceptanceDecision.Escalate"/> (<see cref="AcceptanceEscalationReason.AcceptorJudgment"/>).
/// </summary>
public static class OrchestratorOutcomeParser
{
    /// <summary>
    /// Who takes a decision when no role people have is named: the tenant's admins and owners, as for an agent's question
    /// (<see cref="AgentQuestionAudience"/>).
    /// </summary>
    internal const string DefaultPersonRole = TenantRoleHierarchy.Admin;

    /// <summary>The role itself when people have it, else <see cref="DefaultPersonRole"/>. The server refuses an agent role such as <c>architect</c>.</summary>
    internal static string PersonRole(string? roleWire) => TenantRoleHierarchy.IsValid(roleWire) ? roleWire! : DefaultPersonRole;

    public static OrchestratorTurnOutcome ParseAcceptanceOutcome(string? rawResponse)
    {
        var cleaned = StripFences(rawResponse);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return FailClosedEscalate("Empty orchestrator response; escalating for human review.");
        }

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return FailClosedEscalate("Orchestrator response was not a JSON object; escalating.");

            var root = doc.RootElement;
            var routing = GetString(root, "routing");
            var reasoning = GetString(root, "reasoningSummary");
            if (string.IsNullOrWhiteSpace(reasoning))
                return FailClosedEscalate("The orchestrator's reply has no reasoningSummary; escalating.");

            if (routing == "assign-to-role")
            {
                var roleWire = GetString(root, "roleWire");
                return TenantRoleHierarchy.IsValid(roleWire) && ReadBasis(GetString(root, "basis")) is { } known
                    ? new OrchestratorTurnOutcome.AssignToRole(roleWire!, known, reasoning)
                    : FailClosedEscalate("The orchestrator's assignment names no known role or basis; escalating.");
            }

            if (routing == "decide-self")
            {
                return root.TryGetProperty("decision", out var decEl) && decEl.ValueKind == JsonValueKind.Object
                       && ReadDecision(decEl) is { } decision
                    ? new OrchestratorTurnOutcome.DecideSelf(decision, reasoning)
                    : FailClosedEscalate("The orchestrator's decision is incomplete or unknown; escalating.");
            }

            return FailClosedEscalate("The orchestrator's reply has no known routing; escalating.");
        }
        catch (JsonException)
        {
            return FailClosedEscalate("Unparseable JSON from orchestrator; failing closed to escalation.");
        }
    }

    /// <summary>
    /// Reads the reply of <c>orchestrator/decide-escalation</c>: one flat object that is a disposition or a handover, in the
    /// exact published shape: each field once, only the fields of that shape, all of them text. Any other reply closes
    /// nothing: it goes to the admins with <see cref="OrchestratorTurnOutcome.AssignToRole.RefusedReply"/> set.
    /// </summary>
    public static OrchestratorTurnOutcome ParseEscalationOutcome(string? rawResponse)
    {
        var cleaned = StripFences(rawResponse);
        if (string.IsNullOrWhiteSpace(cleaned)) return RefuseEscalation("the reply is empty");

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return RefuseEscalation("the reply is not a JSON object");
            if (ReplyJson.RepeatsAField(root)) return RefuseEscalation("the reply names a field twice");
            if (root.EnumerateObject().Any(f => f.Value.ValueKind != JsonValueKind.String)) return RefuseEscalation("a field of the reply is not text");

            var reasoning = GetString(root, "reasoningSummary");
            if (string.IsNullOrWhiteSpace(reasoning)) return RefuseEscalation("the reply has no reasoningSummary");

            switch (GetString(root, "routing"))
            {
                case "disposition":
                    if (HasOther(root, "routing", "disposition", "note", "reasoningSummary")) return RefuseEscalation("the disposition has a field that is not part of one");
                    EscalationDisposition? disposition = GetString(root, "disposition") switch
                    {
                        "resolved" => EscalationDisposition.Resolved,
                        "overridden" => EscalationDisposition.Overridden,
                        "abandoned" => EscalationDisposition.Abandoned,
                        _ => null,
                    };
                    if (disposition is not { } known) return RefuseEscalation("the disposition is missing or unknown");
                    var note = GetString(root, "note");
                    return new OrchestratorTurnOutcome.DispositionEscalation(known, string.IsNullOrWhiteSpace(note) ? reasoning : note, reasoning);

                case "assign-to-role":
                    if (HasOther(root, "routing", "roleWire", "basis", "reasoningSummary")) return RefuseEscalation("the handover has a field that is not part of one");
                    var roleWire = GetString(root, "roleWire");
                    return TenantRoleHierarchy.IsValid(roleWire) && ReadBasis(GetString(root, "basis")) is { } basis
                        ? new OrchestratorTurnOutcome.AssignToRole(roleWire!, basis, reasoning)
                        : RefuseEscalation("the handover names no known role or basis");

                default:
                    return RefuseEscalation("the routing is missing or unknown");
            }
        }
        catch (JsonException)
        {
            return RefuseEscalation("the reply is not JSON");
        }

        static bool HasOther(JsonElement root, params string[] allowed) => root.EnumerateObject().Any(f => !allowed.Contains(f.Name));
    }

    /// <summary>The escalation of a turn that decided nothing: it stays open and goes to the admins. <paramref name="why"/> is fixed words.</summary>
    internal static OrchestratorTurnOutcome.AssignToRole RefuseEscalation(string why, string reason = OrchestratorDecisionReasons.ReplyRefused) =>
        new(DefaultPersonRole, AssignmentBasis.RepoAccess, $"The orchestrator's escalation reply was refused: {why}. It goes to the admins.")
        { RefusedReply = why, Reason = reason };

    private static AssignmentBasis? ReadBasis(string? basis) => basis switch
    {
        "initiator" => AssignmentBasis.Initiator,
        "repo-access" => AssignmentBasis.RepoAccess,
        _ => null,
    };

    /// <summary>True when the field is there with a value; null and blank count as left out.</summary>
    private static bool IsSet(JsonElement root, string name) => root.TryGetProperty(name, out var el)
        && el.ValueKind != JsonValueKind.Null
        && !(el.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(el.GetString()));

    /// <summary>Null unless the decision has its kind's own fields and none of another kind's.</summary>
    private static AcceptanceDecision? ReadDecision(JsonElement decEl)
    {
        var notes = GetString(decEl, "notes");
        var reason = GetString(decEl, "reason");
        var detail = GetString(decEl, "detail");
        return GetString(decEl, "kind") switch
        {
            "accept" when !Has("notes") && !Has("reason") && !Has("detail") => new AcceptanceDecision.Accept(),
            "request-revision" when !string.IsNullOrWhiteSpace(notes) && !Has("reason") && !Has("detail")
                => new AcceptanceDecision.RequestRevision(notes),
            // The agent may not claim the decision window expired (Story 41-22, review F2).
            "escalate" when !string.IsNullOrWhiteSpace(detail) && !Has("notes")
                            && AcceptanceEscalationReasonExtensions.FromDeciderWire(reason) is var known && known.ToWire() == reason
                => new AcceptanceDecision.Escalate(known, detail),
            _ => null,
        };

        bool Has(string name) => IsSet(decEl, name);
    }

    private static OrchestratorTurnOutcome.DecideSelf FailClosedEscalate(string detail) =>
        new(new AcceptanceDecision.Escalate(AcceptanceEscalationReason.AcceptorJudgment, detail), detail)
        { Reason = OrchestratorDecisionReasons.ReplyRefused };

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    internal static string StripFences(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl >= 0) s = s[(firstNl + 1)..];
            var lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0) s = s[..lastFence];
            s = s.Trim();
        }
        return s;
    }
}
