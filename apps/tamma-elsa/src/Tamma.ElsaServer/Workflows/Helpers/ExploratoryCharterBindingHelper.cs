using System.Text;
using System.Text.Json;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-14 — the pure, Elsa-free core of the <c>exploratory-charter</c> binding. Every function
/// is total and fails closed (an unreadable or missing body gives the empty value, never a throw out
/// of a routing lambda). <see cref="LifecycleBindingHelper"/> and <see cref="CreationBindingHelper"/>
/// are reused as they are.
/// </summary>
public static class ExploratoryCharterBindingHelper
{
    /// <summary>The producer scope on the lifecycle's issue id.</summary>
    public const string Scope = "exploratory-charter";

    /// <summary>
    /// The lifecycle's issue id: <c>{issueId}#exploratory-charter</c>. <c>findings</c> already has
    /// other producers (<c>research</c>, <c>triage-context-gathering</c>) and the accepted-document read
    /// keys on <c>(issueId, documentType)</c> with no producer filter, so a charter keyed on the bare
    /// issue id would re-enter on their documents (the 39-15 D2 rule).
    /// </summary>
    public static string LifecycleIssueId(string? baseIssueId) => CreationBindingHelper.ScopeIssueId(baseIssueId, Scope);

    /// <summary>
    /// The DECLARED <c>contextFindings</c> carrier: the accepted test plan and acceptance criteria,
    /// each under a labelled heading. Neither present ⇒ <c>""</c> (a charter can be written from the
    /// work item and the test target alone).
    /// </summary>
    public static string BuildContextFindings(string? testPlanJson, string? acceptanceCriteriaJson)
    {
        var plan = Normalize(testPlanJson);
        var criteria = Normalize(acceptanceCriteriaJson);

        var sb = new StringBuilder();
        if (plan.Length > 0)
        {
            sb.Append("## Accepted Test Plan\n");
            sb.Append(plan);
        }
        if (criteria.Length > 0)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("## Accepted Acceptance Criteria\n");
            sb.Append(criteria);
        }
        return sb.ToString();
    }

    /// <summary>Single-parent lineage: the accepted test plan, else the acceptance criteria, else <c>""</c>.</summary>
    public static string ChooseParentDocumentId(string? testPlanDocumentId, string? acceptanceCriteriaDocumentId)
    {
        var plan = testPlanDocumentId?.Trim() ?? "";
        return plan.Length > 0 ? plan : acceptanceCriteriaDocumentId?.Trim() ?? "";
    }

    /// <summary>The consumed-document ids for the <c>DRAFTED</c> payload; absent ids are omitted.</summary>
    public static string BuildConsumedIdsJson(string? testPlanDocumentId, string? acceptanceCriteriaDocumentId)
    {
        var consumed = new Dictionary<string, string>(StringComparer.Ordinal);
        var plan = testPlanDocumentId?.Trim() ?? "";
        var criteria = acceptanceCriteriaDocumentId?.Trim() ?? "";
        if (plan.Length > 0) consumed["test-plan"] = plan;
        if (criteria.Length > 0) consumed["acceptance-criteria"] = criteria;
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["consumedDocumentIds"] = consumed });
    }

    /// <summary>The accepted charter as a JSON object's raw text; <c>"{}"</c> when unreadable.</summary>
    public static string ProjectCharter(string? documentJson)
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

    /// <summary>How many areas the charter names (its <c>findings</c> entries); <c>0</c> when unreadable.</summary>
    public static int CountCharterAreas(string? documentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(ProjectCharter(documentJson));
            return doc.RootElement.TryGetProperty("findings", out var areas) && areas.ValueKind == JsonValueKind.Array
                ? areas.GetArrayLength()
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
        return trimmed is "" or "{}" or "[]" or "null" ? "" : trimmed;
    }
    /// <summary>
    /// Why the consumed documents could not be read, or <c>""</c> when both reads worked (an
    /// absent document is not a failure). The charter cites the test plan and takes it as its
    /// lineage parent, so the binding ends failed on a failed read rather than write a charter that
    /// rests on nothing and names the wrong parent.
    /// </summary>
    public static string DescribeReadFailure(
        bool testPlanReadFailed, string? testPlanReadError, bool criteriaReadFailed, string? criteriaReadError)
    {
        var reasons = new List<string>();
        if (testPlanReadFailed)
            reasons.Add($"The accepted test plan could not be read ({Why(testPlanReadError)}).");
        if (criteriaReadFailed)
            reasons.Add($"The accepted acceptance criteria could not be read ({Why(criteriaReadError)}).");
        return reasons.Count == 0 ? "" : string.Join(" ", reasons) + " No charter was written.";
    }

    private static string Why(string? error)
        => string.IsNullOrWhiteSpace(error) ? "unknown read error" : error.Trim();
}
