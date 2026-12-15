using System.Text;
using System.Text.Json;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-13 — the pure, Elsa-free core of the <c>test-plan-authoring</c> binding. Same posture
/// as <see cref="AcceptanceCriteriaBindingHelper"/>: every function is total and fails closed (an
/// unreadable or missing body gives the empty value, never a made-up document and never a throw
/// out of a routing lambda). <see cref="LifecycleBindingHelper"/> and
/// <see cref="CreationBindingHelper"/> are reused as they are.
/// </summary>
public static class TestPlanBindingHelper
{
    /// <summary>
    /// The DECLARED <c>contextFindings</c> carrier. <c>plan-test-strategy.md</c> declares
    /// <c>workItemJson, contextFindings, conventions</c>; an undeclared producer variable is dropped
    /// at render, so both consumed bodies ride this one carrier under labelled headings. Neither
    /// present ⇒ <c>""</c>: a test plan can be written from the issue alone.
    /// </summary>
    public static string BuildContextFindings(string? acceptanceCriteriaJson, string? findingsJson)
    {
        var criteria = Normalize(acceptanceCriteriaJson);
        var findings = Normalize(findingsJson);

        var sb = new StringBuilder();
        if (criteria.Length > 0)
        {
            sb.Append("## Accepted Acceptance Criteria\n");
            sb.Append(criteria);
        }
        if (findings.Length > 0)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("## Accepted Findings\n");
            sb.Append(findings);
        }
        return sb.ToString();
    }

    /// <summary>
    /// AC2 — the <c>validationContextJson</c> handed to the lifecycle: the accepted
    /// <c>acceptance-criteria</c> body, which <c>TestPlanDocumentType.ValidateWithContext</c> reads
    /// the criterion ids from. No accepted criteria ⇒ <c>""</c> (the trace rule cannot fire).
    /// </summary>
    public static string BuildValidationContext(bool acceptanceCriteriaFound, string? acceptanceCriteriaJson)
        => acceptanceCriteriaFound ? Normalize(acceptanceCriteriaJson) : "";

    /// <summary>
    /// Single-parent lineage: the accepted <c>acceptance-criteria</c> when one exists (the plan
    /// traces to it), else the accepted <c>findings</c>, else <c>""</c>. Every consumed id also
    /// rides the <c>DRAFTED</c> event (<see cref="BuildConsumedIdsJson"/>).
    /// </summary>
    public static string ChooseParentDocumentId(string? acceptanceCriteriaDocumentId, string? findingsDocumentId)
    {
        var criteria = acceptanceCriteriaDocumentId?.Trim() ?? "";
        return criteria.Length > 0 ? criteria : findingsDocumentId?.Trim() ?? "";
    }

    /// <summary>The consumed-document ids for the <c>DRAFTED</c> payload; absent ids are omitted.</summary>
    public static string BuildConsumedIdsJson(string? acceptanceCriteriaDocumentId, string? findingsDocumentId)
    {
        var consumed = new Dictionary<string, string>(StringComparer.Ordinal);
        var criteria = acceptanceCriteriaDocumentId?.Trim() ?? "";
        var findings = findingsDocumentId?.Trim() ?? "";
        if (criteria.Length > 0) consumed["acceptance-criteria"] = criteria;
        if (findings.Length > 0) consumed["findings"] = findings;
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["consumedDocumentIds"] = consumed });
    }

    /// <summary>The accepted test plan as a JSON object's raw text; <c>"{}"</c> when the body is
    /// empty, unreadable or not an object.</summary>
    public static string ProjectTestPlan(string? documentJson)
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

    /// <summary>How many strategy lines the plan has; <c>0</c> when it cannot be read.</summary>
    public static int CountStrategyLines(string? documentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(ProjectTestPlan(documentJson));
            return doc.RootElement.TryGetProperty("strategyLines", out var lines) && lines.ValueKind == JsonValueKind.Array
                ? lines.GetArrayLength()
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static string Normalize(string? json)
    {
        var trimmed = json?.Trim() ?? "";
        // The read seam reports "not found" as "{}"; treat it (and other empties) as absent.
        return trimmed is "" or "{}" or "[]" or "null" ? "" : trimmed;
    }
}
