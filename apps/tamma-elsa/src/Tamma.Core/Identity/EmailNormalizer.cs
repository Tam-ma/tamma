namespace Tamma.Core.Identity;

/// <summary>
/// The one way an email address is turned into the form stored in and looked
/// up from <c>users.Email</c>: surrounding whitespace removed, lowercased.
/// Every entry point and every lookup goes through this so " Alice@Example.com "
/// and "alice@example.com" are always the same account.
/// </summary>
public static class EmailNormalizer
{
    /// <summary>RFC 5321 upper bound on an address.</summary>
    public const int MaxLength = 254;

    /// <summary>Trim + lowercase. Null becomes the empty string.</summary>
    public static string Normalize(string? email)
        => string.IsNullOrEmpty(email) ? string.Empty : email.Trim().ToLowerInvariant();

    /// <summary>
    /// Normalises <paramref name="email"/> and reports whether the result is
    /// usable as an account address: non-empty, within the length bound, one
    /// <c>@</c> with text on both sides, and no whitespace or control
    /// characters inside. Not a full RFC parser; it only rejects values that
    /// could never be a deliverable address or that would make two spellings
    /// of the same address look different.
    /// </summary>
    public static bool TryNormalize(string? email, out string normalized)
    {
        normalized = Normalize(email);
        if (normalized.Length == 0 || normalized.Length > MaxLength) return false;

        var at = normalized.IndexOf('@');
        if (at <= 0 || at != normalized.LastIndexOf('@') || at == normalized.Length - 1) return false;

        foreach (var c in normalized)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        }
        return true;
    }
}
