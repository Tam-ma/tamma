using System.Text.RegularExpressions;
using Tamma.Api.Services.Sanitization;
using Tamma.Core.Redaction;

namespace Tamma.Api.Services.Compliance;

/// <summary>
/// Issue #440 — masking for stored transcripts. Fixed and fail-closed:
/// <list type="bullet">
///   <item>Always the platform's default secret and personal-data rules
///     (<see cref="SystemSanitizationRules.DefaultRules"/>: keys, tokens, JWTs, social-security and
///     card numbers, emails). A tenant's own sanitization overrides cannot turn them off here.</item>
///   <item>Whole PEM private-key blocks, not only their header line.</item>
///   <item>Then <see cref="CredentialRedactor"/>.</item>
///   <item>Text is never otherwise changed (no HTML stripping), so code like <c>a &lt; b</c> is kept.</item>
///   <item>If any rule times out, the whole text is withheld; it is never stored unmasked.</item>
/// </list>
/// </summary>
public static class TranscriptMasker
{
    private static readonly TimeSpan RuleTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex PemBlock = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, RuleTimeout);

    private static readonly (Regex Pattern, string Replacement)[] Rules = SystemSanitizationRules.DefaultRules
        .Where(r => r.Enabled)
        .OrderBy(r => r.Priority)
        .Select(r => (new Regex(r.Pattern,
            RegexOptions.CultureInvariant | (r.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase), RuleTimeout),
            r.Replacement))
        .ToArray();

    public static string? Mask(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            var masked = PemBlock.Replace(text, "[REDACTED]");
            foreach (var (pattern, replacement) in Rules)
                masked = pattern.Replace(masked, replacement);
            return CredentialRedactor.RedactKeepLines(masked);
        }
        catch (RegexMatchTimeoutException)
        {
            return CredentialRedactor.Withheld;
        }
    }
}
