using System.Text.Json;
using Tamma.Core.Documents;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 39-13 (D4) — the PURE, Elsa-free shared core every <c>document-lifecycle</c>
/// binding reads its dispatch result through. Promoted out of 39-12's
/// <see cref="DecompositionBindingHelper"/> so the decomposition binding and the four
/// assessment-family bindings share ONE fail-closed reader. Every function is TOTAL and
/// FAIL-CLOSED — an unreadable / missing dispatch result yields a typed escalated exit
/// (never a silent success), and no function throws out of a routing lambda.
/// </summary>
public static class LifecycleBindingHelper
{
    /// <summary>
    /// How long a binding's document waits for an accept decision before the lifecycle
    /// escalates it as <c>decision-expired</c>: 24 hours. Story 41-22 introduced it for incidents;
    /// Story 41-13 uses it so a test plan never parks forever either.
    /// </summary>
    public const int DefaultDecisionExpiryMinutes = 24 * 60;

    /// <summary>
    /// The caller's <c>decisionExpiryMinutes</c> as whole minutes, or 0 when there is none.
    /// Reads every form a window arrives in: a CLR number, a numeric string, or a
    /// <see cref="JsonElement"/> number or string (the HTTP API, chat and a serialized dispatch
    /// hand numbers over as JSON, so <c>30.0</c> and <c>1e2</c> are real inputs). A fraction is
    /// cut to whole minutes; a value too large for an int is capped. 0, negative, non-numeric
    /// and missing all read as 0. The lifecycle treats 0 as "no limit"; a binding never does
    /// (see <see cref="ResolveDecisionExpiryMinutes"/>).
    /// </summary>
    public static int ReadDecisionExpiryMinutes(object? raw)
    {
        double? value = raw switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            JsonElement { ValueKind: JsonValueKind.String } e => ParseNumber(e.GetString()),
            JsonElement => null,
            string s => ParseNumber(s),
            int i => i,
            long l => l,
            double d => d,
            float f => f,
            decimal m => (double)m,
            short sh => sh,
            byte b => b,
            _ => ParseNumber(raw.ToString()),
        };
        if (value is not { } v || double.IsNaN(v) || v < 1) return 0;
        return v >= int.MaxValue ? int.MaxValue : (int)Math.Floor(v);
    }

    private static double? ParseNumber(string? text)
        => double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>The caller's <c>decisionExpiryMinutes</c> if it reads as a positive number of
    /// minutes (<see cref="ReadDecisionExpiryMinutes"/>), else
    /// <see cref="DefaultDecisionExpiryMinutes"/>. Never "no limit".</summary>
    public static int ResolveDecisionExpiryMinutes(object? raw)
    {
        var minutes = ReadDecisionExpiryMinutes(raw);
        return minutes > 0 ? minutes : DefaultDecisionExpiryMinutes;
    }

    /// <summary>
    /// The typed read of the <c>document-lifecycle</c> dispatch result. <see cref="Status"/>
    /// is the lifecycle status wire (<c>accepted</c> / <c>rejected</c> / <c>escalated</c>);
    /// <see cref="Outcome"/> is the typed escalation wire (non-null only on <c>escalated</c>);
    /// <see cref="DocumentJson"/> is the terminal revision's payload body (the 39-12 D4 /
    /// 39-13 D6a hook), <c>"{}"</c> when absent; <see cref="DecisionNotes"/> is the decider's
    /// notes (the 39-13 D6d hook), <c>""</c> when absent.
    /// </summary>
    public sealed record LifecycleExit(
        string Status, string? Outcome, string? DocumentId, string DocumentJson, string DecisionNotes,
        string Error = "", string ReEntryStage = "", string ParentDocumentId = "");

    /// <summary>
    /// Fail-closed tolerant read of the <c>DispatchWorkflow</c> result dictionary (boxed /
    /// string / <see cref="JsonElement"/>). A null / missing / unreadable status yields an
    /// <c>escalated</c> exit carrying <c>validation-exhausted</c> — NEVER a silent success.
    /// </summary>
    public static LifecycleExit ReadLifecycleResult(IDictionary<string, object>? result)
    {
        if (result is null)
            return FailClosed();

        var status = ReadString(result, "status");
        if (string.IsNullOrWhiteSpace(status))
            return FailClosed();

        var outcome = ReadString(result, "outcome");
        var documentId = ReadString(result, "documentId");
        var documentJson = ReadString(result, "documentJson");
        var decisionNotes = ReadString(result, "decisionNotes");

        return new LifecycleExit(
            status!,
            string.IsNullOrWhiteSpace(outcome) ? null : outcome,
            string.IsNullOrWhiteSpace(documentId) ? null : documentId,
            string.IsNullOrWhiteSpace(documentJson) ? "{}" : documentJson!,
            decisionNotes ?? "",
            ReadString(result, "error") ?? "",
            ReadString(result, "reEntryStage") ?? "",
            ReadString(result, "parentDocumentId") ?? "");
    }

    /// <summary>Whether the lifecycle accepted the document (<c>status == accepted</c>).</summary>
    public static bool IsAccepted(LifecycleExit exit)
        => string.Equals(exit.Status, DocumentLifecycleResult.StatusAccepted, StringComparison.Ordinal);

    /// <summary>Whether the lifecycle exited on the typed <c>ambiguity-above-threshold</c> wire.</summary>
    public static bool IsAmbiguityOutcome(LifecycleExit exit)
        => string.Equals(exit.Outcome, DocumentLifecycleOutcome.AmbiguityAboveThreshold.ToWire(), StringComparison.Ordinal);

    /// <summary>
    /// Story 39-25 (D2) — TOTAL, fail-closed read of a fetched <c>ambiguity-assessment</c>
    /// body into an optional threaded score. Returns the root <c>score</c> number when
    /// <paramref name="found"/> is <c>true</c> and <paramref name="documentJson"/> parses to
    /// an object carrying a numeric <c>score</c>; <c>null</c> otherwise (not-found, blank,
    /// malformed, non-object root, missing or non-numeric score). Never throws — it runs
    /// inside dispatch Input lambdas.
    ///
    /// <para><b>Null stays null.</b> A <c>null</c> here means the <c>ambiguityScore</c>
    /// dispatch key is OMITTED entirely — no assessment is NOT a score of zero (a measured
    /// <c>0.0</c> payload DOES thread; it means "assessed unambiguous"). Semantics mirror
    /// <c>DocumentLifecycleHelper.TryReadAmbiguityScore</c>, the lifecycle's own leg-2 reader.</para>
    /// </summary>
    public static double? TryReadAssessmentScore(bool found, string? documentJson)
    {
        if (!found || string.IsNullOrWhiteSpace(documentJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(documentJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("score", out var s) &&
                s.ValueKind == JsonValueKind.Number)
                return s.GetDouble();
        }
        catch (JsonException)
        {
            // Unreadable payload → no threaded score (fail-closed, mirrors TryReadAmbiguityScore).
        }
        return null;
    }

    private static LifecycleExit FailClosed()
        => new(
            DocumentLifecycleResult.StatusEscalated,
            DocumentLifecycleOutcome.ValidationExhausted.ToWire(),
            null,
            "{}",
            "");

    /// <summary>Tolerant string read of a dispatched-result value (boxed / string / JsonElement).</summary>
    public static string? ReadString(IDictionary<string, object> result, string key)
    {
        if (!result.TryGetValue(key, out var value) || value is null)
            return null;
        return value switch
        {
            string s => s,
            JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText(),
            _ => value.ToString(),
        };
    }
}
