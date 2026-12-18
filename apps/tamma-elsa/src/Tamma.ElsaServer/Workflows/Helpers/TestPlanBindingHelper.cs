using System.Text;
using System.Text.Json;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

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

    /// <summary>What the binding can do with the consumed acceptance criteria (review F2/F3).</summary>
    public enum CoverageContextState
    {
        /// <summary>An accepted document with at least one criterion id: the coverage check runs.</summary>
        Usable,
        /// <summary>No accepted criteria for the issue: the plan is written from the issue alone and
        /// the skipped check is recorded.</summary>
        Absent,
        /// <summary>The read itself failed: the run ends failed rather than skip the check silently.</summary>
        ReadFailed,
        /// <summary>A document was found but has no readable criteria: the run ends failed.</summary>
        Unusable,
    }

    public sealed record CoverageContext(CoverageContextState State, string Reason);

    /// <summary>
    /// Decides whether the coverage check can run. Only <see cref="CoverageContextState.Usable"/>
    /// and <see cref="CoverageContextState.Absent"/> may dispatch; the other two fail closed, so a
    /// store outage or a damaged criteria document can never pass a plan that was checked for
    /// shape only. The criteria are read the same way <c>TestPlanDocumentType.ValidateWithContext</c>
    /// reads them, so "usable" here means the validator will see the same ids.
    /// </summary>
    public static CoverageContext ClassifyCoverageContext(
        bool found, bool readFailed, string? readError, string? acceptanceCriteriaJson)
    {
        if (readFailed)
        {
            var why = string.IsNullOrWhiteSpace(readError) ? "unknown read error" : readError!.Trim();
            return new(CoverageContextState.ReadFailed,
                $"The accepted acceptance criteria could not be read ({why}), so the plan's coverage cannot be checked.");
        }

        if (!found)
            return new(CoverageContextState.Absent,
                "There are no accepted acceptance criteria for this issue, so the plan is not checked for coverage.");

        if (ReadsCriterionIds(acceptanceCriteriaJson))
            return new(CoverageContextState.Usable, "");

        return new(CoverageContextState.Unusable,
            "The accepted acceptance-criteria document has no readable criteria, so the plan's coverage cannot be checked.");
    }

    private static bool ReadsCriterionIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            var criteria = JsonSerializer.Deserialize<AcceptanceCriteria>(json, DocumentJson.Options);
            return (criteria?.Criteria ?? []).Any(c => !string.IsNullOrWhiteSpace(c?.Id));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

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
