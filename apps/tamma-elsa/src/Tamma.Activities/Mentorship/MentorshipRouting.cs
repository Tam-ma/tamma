using System.Collections;
using System.Text.Json;
using Tamma.Activities.Review.Models;
using Tamma.Core.Entities;
using Tamma.Core.Enums;

namespace Tamma.Activities.Mentorship;

/// <summary>
/// Routing decisions for the mentorship flowchart nodes. Each decision is made from the
/// result of the step it follows (the plan text, the TDD child, the testing child, the
/// code-review child) — never from a random number. A positive outcome needs evidence:
/// a missing or unreadable result routes to the failing / escalating outcome.
/// </summary>
public static class MentorshipRouting
{
    /// <summary>Assessment: the assessment child's status, or Error when it reported none.</summary>
    public static string Assessment(IDictionary<string, object>? assessmentResult)
    {
        if (assessmentResult is null || !assessmentResult.TryGetValue("status", out var raw) || raw is null) return "Error";
        var status = raw is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : raw.ToString();
        foreach (var known in new[] { "Correct", "Partial", "Incorrect", "Timeout" })
            if (string.Equals(status, known, StringComparison.OrdinalIgnoreCase)) return known;
        return "Error";
    }

    /// <summary>
    /// Plan review never decides by itself. It routes on the answer to the plan's acceptance
    /// request (the plan-generation document lifecycle: review panel, then the orchestrator
    /// or the person it assigns): accepted → Approved; rejected → adjust until the iteration
    /// cap, then MaxRetries (a senior); escalated → MaxRetries; anything else → Error.
    /// </summary>
    public static string PlanReview(string? lifecycleStatus, int iteration, int maxIterations)
        => lifecycleStatus?.Trim().ToLowerInvariant() switch
        {
            "accepted" => "Approved",
            "rejected" => iteration >= maxIterations ? "MaxRetries" : "NeedsAdjustment",
            "escalated" => "MaxRetries",
            _ => "Error",
        };

    /// <summary>Progress: the implementation is complete only when the TDD child reported success.</summary>
    public static string Progress(IDictionary<string, object>? tddResult)
        => ReadBool(tddResult, "success") ? "Complete" : "Stalled";

    /// <summary>Quality gate: passes only when the testing child reported <c>passed=true</c>.</summary>
    public static string QualityGate(IDictionary<string, object>? testingResult)
        => ReadBool(testingResult, "passed") ? "Passed" : "Failed";

    /// <summary>
    /// Code review: <c>Approved</c> only when the code-review child reports a successful,
    /// approved review that produced a merge commit; <c>TimedOut</c> when the review timed
    /// out; otherwise <c>Error</c> (escalate). The child runs the change-request loop
    /// itself, so this node never needs to wait or loop.
    /// </summary>
    public static (string Outcome, string? MergeSha) CodeReview(IDictionary<string, object>? childOutput)
    {
        var result = ReadCodeReviewResult(childOutput);
        if (result is null) return ("Error", null);
        if (result.FinalStatus == PRReviewStatus.TimedOut) return ("TimedOut", null);
        if (result.Success && result.FinalStatus == PRReviewStatus.Approved && !string.IsNullOrWhiteSpace(result.MergeSha))
            return ("Approved", result.MergeSha);
        return ("Error", null);
    }

    /// <summary>Merge: only a merge commit sha proves the PR was merged.</summary>
    public static string Merge(string? mergeSha) => string.IsNullOrWhiteSpace(mergeSha) ? "Error" : "Merged";

    /// <summary>
    /// Blocker help follows a fixed ladder by how many times this session has already been
    /// helped: hint, then guidance, then hands-on assistance, then a senior. The count is not
    /// reset by a hint or guidance, so a blocker that keeps coming back always reaches a
    /// senior instead of looping.
    /// </summary>
    public static string BlockerLadder(int priorInterventions) => priorInterventions switch
    {
        <= 0 => "Hint",
        1 => "Guidance",
        2 => "Assistance",
        _ => "Escalate",
    };

    /// <summary>Session check: a cancelled or timed-out session stops the flow at its terminal.</summary>
    public static string Session(MentorshipSession? session)
    {
        if (session is null) return "Active";
        if (session.Status == SessionStatus.Cancelled || session.CurrentState == MentorshipState.CANCELLED)
            return "Cancelled";
        if (session.CurrentState == MentorshipState.TIMEOUT) return "TimedOut";
        return "Active";
    }

    /// <summary>The <c>status</c> output of a document-lifecycle binding (e.g. plan-generation), or null.</summary>
    public static string? ReadStatus(IDictionary<string, object>? result)
        => result is not null && result.TryGetValue("status", out var v) && v is not null ? v.ToString() : null;

    /// <summary>Text of an <c>llm-call</c> result (the plan), or null.</summary>
    public static string? ReadText(IDictionary<string, object>? result)
    {
        if (result is null) return null;
        foreach (var key in new[] { "llmResponse", "response", "content", "text" })
            if (result.TryGetValue(key, out var v) && v is not null && !string.IsNullOrWhiteSpace(v.ToString()))
                return v.ToString();
        return null;
    }

    internal static bool ReadBool(IDictionary<string, object>? result, string key)
    {
        if (result is null || !result.TryGetValue(key, out var v)) return false;
        return v switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.String } e => bool.TryParse(e.GetString(), out var p) && p,
            string s => bool.TryParse(s, out var p) && p,
            _ => false,
        };
    }

    /// <summary>
    /// Reads the code-review child's <c>result</c> output, which arrives as the typed object,
    /// a JSON element, or a dictionary depending on how Elsa round-tripped it.
    /// </summary>
    internal static CodeReviewWorkflowResult? ReadCodeReviewResult(IDictionary<string, object>? childOutput)
    {
        if (childOutput is null || !childOutput.TryGetValue("result", out var raw) || raw is null) return null;
        switch (raw)
        {
            case CodeReviewWorkflowResult typed:
                return typed;
            case JsonElement element when element.ValueKind == JsonValueKind.Object:
                return FromJson(element);
            case string json when !string.IsNullOrWhiteSpace(json):
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    return doc.RootElement.ValueKind == JsonValueKind.Object ? FromJson(doc.RootElement) : null;
                }
                catch (JsonException)
                {
                    return null;
                }
            case IDictionary dict:
                var element2 = JsonSerializer.SerializeToElement(dict);
                return FromJson(element2);
            default:
                return null;
        }
    }

    private static CodeReviewWorkflowResult? FromJson(JsonElement element)
    {
        bool? success = null;
        PRReviewStatus? status = null;
        string? mergeSha = null;
        foreach (var p in element.EnumerateObject())
        {
            if (p.NameEquals("success") || p.NameEquals("Success"))
                success = p.Value.ValueKind == JsonValueKind.True;
            else if (p.NameEquals("finalStatus") || p.NameEquals("FinalStatus"))
                status = p.Value.ValueKind switch
                {
                    JsonValueKind.Number when p.Value.TryGetInt32(out var n) && Enum.IsDefined(typeof(PRReviewStatus), n) => (PRReviewStatus)n,
                    JsonValueKind.String when Enum.TryParse<PRReviewStatus>(p.Value.GetString(), true, out var s) => s,
                    _ => null,
                };
            else if (p.NameEquals("mergeSha") || p.NameEquals("MergeSha"))
                mergeSha = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
        }
        if (success is null || status is null) return null;
        return new CodeReviewWorkflowResult { Success = success.Value, FinalStatus = status.Value, MergeSha = mergeSha };
    }
}
