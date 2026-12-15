using System.Text.Json;

namespace Tamma.Core.Documents.Policy;

/// <summary>
/// Whether only a person may accept a document, judged from its body. <see cref="Required"/>
/// is true when the document type's rule holds, or when the body could not be read for it
/// (the rule fails closed). <see cref="Ids"/> names the parts of the body that triggered it;
/// <see cref="RoleWire"/> is the role to hand the decision to.
/// </summary>
public sealed record HumanAcceptanceVerdict(bool Required, IReadOnlyList<string> Ids, string? RoleWire, string Reason)
{
    /// <summary>
    /// Why a person is required: <see cref="HumanAcceptance.DocumentRuleCode"/> (the type's rule
    /// over the body) or <see cref="HumanAcceptance.AcceptorRequirementHumanCode"/> (the resolved
    /// acceptance rules say a person accepts).
    /// </summary>
    public string Code { get; init; } = HumanAcceptance.DocumentRuleCode;

    /// <summary>
    /// The body could not be read for the rule, so the verdict is "a person decides" without
    /// naming any part of the body. Reports use it to tell an unreadable body from one with
    /// nothing open.
    /// </summary>
    public bool IsUnreadable { get; init; }

    /// <summary>No rule applies, or the rule does not hold.</summary>
    public static readonly HumanAcceptanceVerdict NotRequired = new(false, Array.Empty<string>(), null, "");

    /// <summary>The body could not be read for the rule, so a person decides.</summary>
    public static HumanAcceptanceVerdict Unreadable(string roleWire, string why) =>
        new(true, Array.Empty<string>(), roleWire,
            $"The document body could not be read for the person-required rule ({why}), so a person must decide.")
        {
            IsUnreadable = true,
        };
}

/// <summary>
/// A document type that declares when only a person may accept a document of that type.
/// The rule is a predicate over the body; the guardrails then refuse any automated accept.
/// </summary>
public interface IRequiresHumanAcceptance
{
    /// <summary>The role a person-required decision goes to (a role wire string).</summary>
    string HumanAcceptorRoleWire { get; }

    /// <summary>
    /// Evaluate the rule over <paramref name="payload"/>. Return
    /// <see cref="HumanAcceptanceVerdict.Unreadable"/> when the body cannot be read for it.
    /// </summary>
    HumanAcceptanceVerdict EvaluateHumanRequirement(JsonElement payload);
}

/// <summary>
/// The shared entry point to the person-required rule, used by both acceptance paths (the
/// Orchestrator Agent and the lifecycle's guardrails). Types that declare no rule are never
/// affected, whatever their body; a type that declares one fails closed.
/// </summary>
public static class HumanAcceptance
{
    /// <summary>The verdict code when the document type's rule over the body holds.</summary>
    public const string DocumentRuleCode = "document_rule";

    /// <summary>The verdict code when the resolved rules carry <see cref="AcceptorRequirement.Human"/>.</summary>
    public const string AcceptorRequirementHumanCode = "acceptor_requirement_human";

    /// <summary>
    /// Whether only a person may accept this document: the type's rule over the body first, then
    /// the resolved rules' <see cref="AcceptanceRules.AcceptorRequirement"/>. The returned role is
    /// where the decision is ROUTED, not a check on who may accept: any person's accept stands.
    /// </summary>
    public static HumanAcceptanceVerdict ForAcceptance(DocumentTypeKey type, JsonElement? payload, AcceptanceRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var body = Evaluate(type, payload);
        if (body.Required)
        {
            return body;
        }
        if (rules.AcceptorRequirement != AcceptorRequirement.Human)
        {
            return HumanAcceptanceVerdict.NotRequired;
        }
        return new HumanAcceptanceVerdict(true, Array.Empty<string>(), RoutingRole(type, rules),
            $"The acceptance rules say a person accepts this {type.ToWire()} document " +
            $"({AcceptorRequirementHumanCode}; autonomy level {rules.AutonomyLevel}).")
        {
            Code = AcceptorRequirementHumanCode,
        };
    }

    /// <summary>
    /// Where a person-required decision is routed: the type's rule role, else the rules' reviewer,
    /// else the first panel role, else <c>architect</c>.
    /// </summary>
    private static string RoutingRole(DocumentTypeKey type, AcceptanceRules rules)
    {
        if (Rule(type) is { } rule && !string.IsNullOrWhiteSpace(rule.HumanAcceptorRoleWire))
            return rule.HumanAcceptorRoleWire;
        if (!string.IsNullOrWhiteSpace(rules.ReviewerSelection.ReviewerRole))
            return rules.ReviewerSelection.ReviewerRole!;
        if (rules.ReviewerSelection.PanelRoles is { Count: > 0 } panel && !string.IsNullOrWhiteSpace(panel[0]))
            return panel[0];
        return "architect";
    }

    /// <summary>Evaluate the rule for <paramref name="type"/> over a payload.</summary>
    public static HumanAcceptanceVerdict Evaluate(DocumentTypeKey type, JsonElement? payload)
    {
        if (Rule(type) is not { } rule)
        {
            return HumanAcceptanceVerdict.NotRequired;
        }
        if (payload is not { } body || body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return HumanAcceptanceVerdict.Unreadable(rule.HumanAcceptorRoleWire, "no body");
        }
        try
        {
            return rule.EvaluateHumanRequirement(body);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return HumanAcceptanceVerdict.Unreadable(rule.HumanAcceptorRoleWire, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Evaluate the rule over a serialized document envelope (its <c>payload</c> property).
    /// An envelope that cannot be parsed, or carries no payload, fails closed.
    /// </summary>
    public static HumanAcceptanceVerdict EvaluateEnvelopeJson(DocumentTypeKey type, string? envelopeJson)
    {
        if (Rule(type) is not { } rule)
        {
            return HumanAcceptanceVerdict.NotRequired;
        }
        if (string.IsNullOrWhiteSpace(envelopeJson))
        {
            return HumanAcceptanceVerdict.Unreadable(rule.HumanAcceptorRoleWire, "no document");
        }
        try
        {
            using var doc = JsonDocument.Parse(envelopeJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("payload", out var payload))
            {
                return HumanAcceptanceVerdict.Unreadable(rule.HumanAcceptorRoleWire, "no payload");
            }
            return Evaluate(type, payload.Clone());
        }
        catch (JsonException)
        {
            return HumanAcceptanceVerdict.Unreadable(rule.HumanAcceptorRoleWire, "not JSON");
        }
    }

    /// <summary>True when <paramref name="type"/> declares a person-required rule.</summary>
    public static bool HasRule(DocumentTypeKey type) => Rule(type) is not null;

    private static IRequiresHumanAcceptance? Rule(DocumentTypeKey type)
    {
        try
        {
            return DocumentTypeRegistry.Resolve(type) as IRequiresHumanAcceptance;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }
}
