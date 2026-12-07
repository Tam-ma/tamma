using System.Text.Json;
using Tamma.Data.Entities;

namespace Tamma.Api.Services.Legal;

/// <summary>
/// Records that a new account accepted the Terms of Service and Privacy
/// Policy (GDPR audit). The versions come from config (<c>Legal:TermsVersion</c>,
/// <c>Legal:PrivacyVersion</c>), never from the client. The record is a
/// <c>USER.TERMS_ACCEPTED.SUCCESS</c> platform event: user id, both versions,
/// the time and how it was given. No email or IP.
/// </summary>
public static class LegalAcceptance
{
    public const string EventType = "USER.TERMS_ACCEPTED.SUCCESS";

    /// <summary>Placeholder until the published documents carry real version ids.</summary>
    public const string DefaultTermsVersion = "terms-version-placeholder";
    public const string DefaultPrivacyVersion = "privacy-version-placeholder";

    /// <summary>Email sign-up: the user ticked the box on the form.</summary>
    public const string MethodCheckbox = "signup-checkbox";

    /// <summary>GitHub sign-up: the user ticked the box (or saw the notice) before continuing.</summary>
    public const string MethodGitHub = "github-signup";

    public static string TermsVersion(IConfiguration config)
        => NonEmpty(config["Legal:TermsVersion"]) ?? DefaultTermsVersion;

    public static string PrivacyVersion(IConfiguration config)
        => NonEmpty(config["Legal:PrivacyVersion"]) ?? DefaultPrivacyVersion;

    public static PlatformEvent BuildEvent(Guid userId, string method, IConfiguration config, DateTime acceptedAtUtc)
        => new()
        {
            Id = Guid.NewGuid(),
            Type = EventType,
            UserId = userId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["userId"] = userId.ToString("D"),
                ["source"] = "auth",
            }),
            Metadata = """{"workflowVersion":"1.0.0","eventSource":"system"}""",
            Data = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["termsVersion"] = TermsVersion(config),
                ["privacyVersion"] = PrivacyVersion(config),
                ["acceptedAt"] = acceptedAtUtc,
                ["method"] = method,
            }),
            CreatedAt = acceptedAtUtc,
        };

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
