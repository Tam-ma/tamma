namespace Tamma.Core.Text;

/// <summary>
/// Why a provider call failed, as one closed set of values. The API works it out once, where the
/// provider's response arrives, and sends it to the engine; the engine and the provider-problem
/// reporter use the value as it is and never read a failure's text. A missing or unknown value
/// is an ordinary failure of the provider.
/// </summary>
public static class ProviderFailureReasons
{
    /// <summary>Tamma decided it (entitlement, spend cap, config, loop limit, empty or invalid
    /// output, a model it won't use): the provider was fine.</summary>
    public const string TammaDecided = "tamma_decided";

    /// <summary>Tamma has no usable key for the provider: the provider was never called.</summary>
    public const string NoKey = "no_key";

    /// <summary>The provider's credits, plan or a long window is used up.</summary>
    public const string UsedUp = "used_up";

    /// <summary>A payment is past due or was declined.</summary>
    public const string PaymentPastDue = "payment_past_due";

    /// <summary>The subscription or plan can't be used.</summary>
    public const string SubscriptionUnusable = "subscription_unusable";

    /// <summary>The sign-in is missing, expired or revoked.</summary>
    public const string SignedOut = "signed_out";

    /// <summary>The provider refused the key.</summary>
    public const string KeyRefused = "key_refused";

    /// <summary>Any other failure of the provider.</summary>
    public const string Failed = "failed";

    /// <summary>The failure codes (<c>LlmCallResponse.FailureCode</c>) of failures Tamma decided itself.</summary>
    private static readonly HashSet<string> TammaOwnCodes = new(StringComparer.Ordinal)
    {
        "TENANT_NOT_ENTITLED", "SAAS_PROVIDER_NOT_ALLOWED", "BUDGET_EXCEEDED", "AGENT_UNRESOLVED",
        "LOOP_EXHAUSTED", "EMPTY_REPLY", "CONTENT_VALIDATION_FAILED",
        Tamma.Core.Providers.ModelStanding.WeakerModelOnly, Tamma.Core.Providers.ModelStanding.ContextTooSmall,
    };

    /// <summary>The reason of a failed call: its exact failure code, and what was read from the
    /// provider's response when there was one. A billing or sign-in refusal outranks a used-up limit.</summary>
    public static string From(string? failureCode, ProviderCallError? error)
    {
        if (failureCode is not null && TammaOwnCodes.Contains(failureCode)) return TammaDecided;
        if (failureCode == "PROVIDER_CREDENTIAL_UNAVAILABLE") return NoKey;
        switch (error?.Refusal)
        {
            case AccountRefusalKind.BillingPastDue: return PaymentPastDue;
            case AccountRefusalKind.SubscriptionUnusable: return SubscriptionUnusable;
            case AccountRefusalKind.SignInExpired or AccountRefusalKind.NotSignedIn: return SignedOut;
        }
        if (failureCode == "QUOTA_EXHAUSTED") return UsedUp;
        return error is { KeyRefused: true } ? KeyRefused : Failed;
    }

    /// <summary>
    /// True when the provider refused the account itself, so every call fails the same way and it
    /// is held out of rotation for <see cref="AccountRefusal.Hold"/>. Never for Tamma having no
    /// key: no provider call was made, and a key added in Settings must work at once.
    /// </summary>
    public static bool RefusesAccount(string? reason) =>
        reason is PaymentPastDue or SubscriptionUnusable or SignedOut or KeyRefused;
}
