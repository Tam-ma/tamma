namespace Tamma.Activities.ADL;

/// <summary>
/// Audit events of final acceptance (workflow <c>final-acceptance</c>). Emitted through
/// <see cref="EmitReviewGateEventActivity"/>.
/// </summary>
public static class AcceptanceEvents
{
    /// <summary>Triage wrote no accepted acceptance criteria; a person must add them.</summary>
    public const string CriteriaMissing = "ACCEPTANCE.CRITERIA.MISSING";

    /// <summary>The tester judged every criterion (counts: met, unmet, untested).</summary>
    public const string VerifiedSuccess = "ACCEPTANCE.VERIFIED.SUCCESS";

    /// <summary>The tester's run gave no usable result.</summary>
    public const string VerifiedFailed = "ACCEPTANCE.VERIFIED.FAILED";

    public const string DecidedAccepted = "ACCEPTANCE.DECIDED.ACCEPTED";
    public const string DecidedGaps = "ACCEPTANCE.DECIDED.GAPS";
    public const string DecidedNeedsHuman = "ACCEPTANCE.DECIDED.NEEDS_HUMAN";

    /// <summary>The result was written on the tracker (comment + label).</summary>
    public const string RecordedSuccess = "ACCEPTANCE.RECORDED.SUCCESS";
    public const string RecordedFailed = "ACCEPTANCE.RECORDED.FAILED";

    /// <summary>The decided-event type for a final decision.</summary>
    public static string ForDecision(string decision) => decision switch
    {
        Tamma.Core.Acceptance.FinalAcceptance.Accept => DecidedAccepted,
        Tamma.Core.Acceptance.FinalAcceptance.Gaps => DecidedGaps,
        _ => DecidedNeedsHuman,
    };
}
