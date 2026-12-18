using System.Text;
using System.Text.Json;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-19 — the pure, Elsa-free core of the <c>threat-model</c> binding. Every function is
/// total and fails closed (an unreadable or missing body gives the empty value, never a throw out
/// of a routing lambda). <see cref="LifecycleBindingHelper"/> and <see cref="CreationBindingHelper"/>
/// are reused as they are.
///
/// <para>Which threats are still open is decided in one place, <see cref="HumanAcceptance"/>: the
/// same rule that stops an automated accept. This helper only counts what that rule reports.</para>
/// </summary>
public static class ThreatModelBindingHelper
{
    /// <summary>
    /// The DECLARED <c>contextFindings</c> carrier: the accepted design, under a labelled heading.
    /// No design ⇒ <c>""</c> (a threat model can be written from the work item and the plan). The
    /// lifecycle appends its repair and revise notes to this same variable.
    /// </summary>
    public static string BuildContextFindings(string? designJson)
    {
        var design = Normalize(designJson);
        if (design.Length == 0)
            return "";
        var sb = new StringBuilder();
        sb.Append("## Accepted Design\n");
        sb.Append(design);
        return sb.ToString();
    }

    /// <summary>The accepted plan's JSON for the template's <c>planJson</c>; <c>""</c> when absent.</summary>
    public static string PlanForTemplate(string? planJson) => Normalize(planJson);

    /// <summary>Single-parent lineage: the accepted plan (what is modelled), else the design, else <c>""</c>.</summary>
    public static string ChooseParentDocumentId(string? planDocumentId, string? designDocumentId)
    {
        var plan = planDocumentId?.Trim() ?? "";
        return plan.Length > 0 ? plan : designDocumentId?.Trim() ?? "";
    }

    /// <summary>
    /// The <c>DRAFTED</c> payload: the consumed-document ids (absent ids omitted), the threat count
    /// and the open high-risk count.
    /// </summary>
    public static string BuildDraftedDataJson(string? planDocumentId, string? designDocumentId, string? threatModelJson)
    {
        var consumed = new Dictionary<string, string>(StringComparer.Ordinal);
        var plan = planDocumentId?.Trim() ?? "";
        var design = designDocumentId?.Trim() ?? "";
        if (plan.Length > 0) consumed["plan"] = plan;
        if (design.Length > 0) consumed["design"] = design;
        var verdict = EvaluateBody(threatModelJson);
        var data = new Dictionary<string, object>
        {
            ["consumedDocumentIds"] = consumed,
            ["threatCount"] = CountThreats(threatModelJson),
            ["openHighRiskCount"] = OpenIds(verdict).Count,
        };
        AddReadability(data, verdict);
        return JsonSerializer.Serialize(data);
    }

    /// <summary>The <c>ACCEPTED</c> payload: the threat count and the open high-risk ids.</summary>
    public static string BuildAcceptedDataJson(string? threatModelJson)
    {
        var verdict = EvaluateBody(threatModelJson);
        var open = OpenIds(verdict);
        var data = new Dictionary<string, object>
        {
            ["threatCount"] = CountThreats(threatModelJson),
            ["openHighRiskCount"] = open.Count,
            ["openHighRiskThreatIds"] = open,
        };
        AddReadability(data, verdict);
        return JsonSerializer.Serialize(data);
    }

    /// <summary>The threat model as a JSON object's raw text; <c>"{}"</c> when unreadable.</summary>
    public static string ProjectThreatModel(string? documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(documentJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.GetRawText() : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    /// <summary>How many threats the model lists; <c>0</c> when unreadable.</summary>
    public static int CountThreats(string? documentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(ProjectThreatModel(documentJson));
            return doc.RootElement.TryGetProperty("threats", out var threats) && threats.ValueKind == JsonValueKind.Array
                ? threats.GetArrayLength()
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The ids of the threats only a person may accept (high or critical risk left, or no
    /// mitigation), as <see cref="HumanAcceptance"/> decides them. An empty or unreadable model gives
    /// an empty list: this is a report, and the guard itself fails closed on its own.
    /// </summary>
    public static IReadOnlyList<string> OpenHighRiskThreatIds(string? documentJson)
        => OpenIds(EvaluateBody(documentJson));

    /// <summary>
    /// The person-required verdict over the stored body. A missing body, or one that is not a JSON
    /// object, is an unreadable verdict too, so the events can tell it from a model with nothing open.
    /// </summary>
    private static HumanAcceptanceVerdict EvaluateBody(string? documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson))
            return HumanAcceptanceVerdict.Unreadable(ThreatModelRole, "no body");
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(documentJson);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return HumanAcceptanceVerdict.Unreadable(ThreatModelRole, "not a JSON object");
        }
        return root.ValueKind == JsonValueKind.Object
            ? HumanAcceptance.Evaluate(DocumentTypeKey.ThreatModel, root)
            : HumanAcceptanceVerdict.Unreadable(ThreatModelRole, "not a JSON object");
    }

    private static IReadOnlyList<string> OpenIds(HumanAcceptanceVerdict verdict)
        => verdict.Required && !verdict.IsUnreadable ? verdict.Ids : Array.Empty<string>();

    /// <summary>
    /// <c>unreadable</c> is always present; when true, <c>unreadableReason</c> says why. An unreadable
    /// body lists no open threats, and without the flag that would read as "nothing open".
    /// </summary>
    private static void AddReadability(Dictionary<string, object> data, HumanAcceptanceVerdict verdict)
    {
        data["unreadable"] = verdict.IsUnreadable;
        if (verdict.IsUnreadable)
            data["unreadableReason"] = verdict.Reason;
    }

    // The rule's own role, so the unreadable verdicts here route where the type says.
    private static readonly string ThreatModelRole = new ThreatModelDocumentType().HumanAcceptorRoleWire;

    /// <summary>
    /// Why the consumed documents could not be read, or <c>""</c> when both reads worked (an absent
    /// document is not a failure). The model credits only the mitigations the plan contains, so a
    /// model written without a plan that exists but could not be read would call threats open that
    /// the plan does mitigate. The binding ends failed rather than model the wrong inputs.
    /// </summary>
    public static string DescribeReadFailure(
        bool planReadFailed, string? planReadError, bool designReadFailed, string? designReadError)
    {
        var reasons = new List<string>();
        if (planReadFailed)
            reasons.Add($"The accepted plan could not be read ({Why(planReadError)}).");
        if (designReadFailed)
            reasons.Add($"The accepted design could not be read ({Why(designReadError)}).");
        return reasons.Count == 0 ? "" : string.Join(" ", reasons) + " No threat model was written.";
    }

    private static string Why(string? error)
        => string.IsNullOrWhiteSpace(error) ? "unknown read error" : error.Trim();

    private static string Normalize(string? json)
    {
        var trimmed = json?.Trim() ?? "";
        return trimmed is "" or "{}" or "[]" or "null" ? "" : trimmed;
    }
}
