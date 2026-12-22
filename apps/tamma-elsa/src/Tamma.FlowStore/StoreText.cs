using System.Security.Cryptography;
using System.Text;

namespace Tamma.FlowStore;

/// <summary>Hashes and text decoding the store's readers share.</summary>
public static class StoreText
{
    /// <summary>Lowercase hex SHA-256.</summary>
    public static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Bytes as text that encodes back to the same bytes; throws <see cref="ArgumentException"/> when they are not UTF-8.</summary>
    public static string DecodeUtf8(byte[] bytes) => new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);

    /// <summary>Decodes base64url (padding optional). Also accepts standard base64.</summary>
    public static byte[]? DecodeBase64Url(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Replace('-', '+').Replace('_', '/').TrimEnd('=');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: return null;
        }
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }
}
