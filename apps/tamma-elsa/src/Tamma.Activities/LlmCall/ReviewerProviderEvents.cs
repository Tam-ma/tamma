namespace Tamma.Activities.LlmCall;

/// <summary>Event names for which provider reviewed a document (port of Desktop #503).</summary>
public static class ReviewerProviderEvents
{
    /// <summary>
    /// A reviewer's llm-call finished. Data: <c>authorProvider</c>, <c>reviewerProvider</c> (empty when every
    /// provider failed), <c>providerChain</c> (the order tried), <c>independent</c> (another provider reviewed),
    /// <c>sameProviderFallback</c> (the author's provider reviewed: no other provider was enabled or every
    /// other one failed), <c>otherProviderEnabled</c>.
    /// </summary>
    public const string Recorded = "REVIEW.REVIEWER_PROVIDER.RECORDED";
}
