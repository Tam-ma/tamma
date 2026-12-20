namespace Tamma.Core.Text;

/// <summary>
/// Whose failure an error message is, read the same by the API's provider-problem reporter and
/// the engine (port of tamma-desktop #630 and #897). A failure is the provider's own unless its
/// message starts with one of Tamma's own codes: Tamma decided it (entitlement, spend cap,
/// config, loop limit, empty or invalid output, a model it won't use), and the provider was fine.
/// </summary>
public static class ProviderWire
{
    /// <summary>The codes of failures Tamma decided itself.</summary>
    public static readonly IReadOnlyList<string> TammaOwnCodes = new[]
    {
        "TENANT_NOT_ENTITLED", "SAAS_PROVIDER_NOT_ALLOWED", "BUDGET_EXCEEDED", "AGENT_UNRESOLVED",
        "LOOP_EXHAUSTED", "EMPTY_REPLY", "CONTENT_VALIDATION_FAILED",
        Tamma.Core.Providers.ModelStanding.WeakerModelOnly, Tamma.Core.Providers.ModelStanding.ContextTooSmall,
    };

    /// <summary>Tamma has no usable key for the provider: the provider was never called.</summary>
    public const string CredentialUnavailable = "PROVIDER_CREDENTIAL_UNAVAILABLE";

    /// <summary>The provider's credits, plan or a long window is used up (not a refusal).</summary>
    public const string QuotaExhausted = "QUOTA_EXHAUSTED";

    /// <summary>True unless the message starts with one of <see cref="TammaOwnCodes"/>.</summary>
    public static bool IsProvidersOwn(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return true;
        var text = error.TrimStart();
        return !TammaOwnCodes.Any(c => text.StartsWith(c, StringComparison.Ordinal)
            && (text.Length == c.Length || !IsCodeChar(text[c.Length])));
    }

    /// <summary>
    /// True when the provider refused the account itself, so every call fails the same way and
    /// it is held out of rotation for <see cref="AccountRefusal.Hold"/>: a billing or sign-in
    /// refusal (<see cref="AccountRefusal"/>), or the provider refusing the key (HTTP 401, or a
    /// 403 that says the key, authentication or billing; not one about a model, region or policy).
    /// Never for Tamma's own refusals, nor for Tamma having no key
    /// (<see cref="CredentialUnavailable"/>: no provider call was made, and a key added in
    /// Settings must work at once).
    /// </summary>
    public static bool RefusesAccount(string? error, int? httpStatus)
    {
        if (!IsProvidersOwn(error)) return false;
        if (AccountRefusal.Classify(error) != AccountRefusalKind.None) return true;
        var text = error?.TrimStart() ?? "";
        // A used-up limit is out of usage, whatever its status; no key in Tamma is no refusal.
        if (text.StartsWith(CredentialUnavailable, StringComparison.Ordinal)
            || text.StartsWith(QuotaExhausted, StringComparison.Ordinal))
            return false;
        return RefusesKey(text, httpStatus);
    }

    /// <summary>
    /// The provider refused the key: any 401 (authentication), but a 403 only when it says so
    /// (the key, authentication or billing). A 403 about one model's access, a region or a
    /// content policy is an ordinary failure of that call: the key works for the rest.
    /// </summary>
    private static bool RefusesKey(string text, int? httpStatus) => httpStatus switch
    {
        401 => true,
        403 => KeyWording.IsMatch(text) && !ScopedWording.IsMatch(text),
        _ => false,
    };

    private static readonly System.Text.RegularExpressions.Regex KeyWording = new(
        @"api[ _-]?key|x-api-key|authenticat|unauthori[sz]ed|invalid[ _-]?(?:key|token)|credential|billing|payment",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly System.Text.RegularExpressions.Regex ScopedWording = new(
        @"\bmodels?\b|\bregion\b|\bcountry\b|territor|\bpolicy\b|\bpolicies\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static bool IsCodeChar(char c) => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';
}
