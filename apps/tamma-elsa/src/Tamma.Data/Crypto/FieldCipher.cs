using System.Security.Cryptography;
using System.Text;

namespace Tamma.Data.Crypto;

/// <summary>
/// AES-256-GCM for single values. Envelope: <c>tde1.&lt;t|u&gt;.&lt;scope id&gt;.&lt;base64url(nonce ‖ ciphertext ‖ tag)&gt;</c>.
/// The scope tag is the associated data, so a value cannot be moved to another scope.
/// </summary>
public static class FieldCipher
{
    public const string Prefix = "tde1.";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static bool IsEnvelope(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Encrypt(string plaintext, byte[] key, DataKeyScope scope)
    {
        var sealedBytes = Seal(key, Encoding.UTF8.GetBytes(plaintext), Encoding.UTF8.GetBytes(scope.Tag));
        return Prefix + scope.Tag + "." + Base64UrlEncode(sealedBytes);
    }

    /// <summary>The scope a value was encrypted under, or false when it is not an envelope.</summary>
    public static bool TryGetScope(string? value, out DataKeyScope scope)
    {
        scope = default;
        if (!IsEnvelope(value)) return false;
        var body = value![Prefix.Length..];
        var last = body.LastIndexOf('.');
        return last > 0 && DataKeyScope.TryParseTag(body[..last], out scope);
    }

    public static string Decrypt(string envelope, byte[] key)
    {
        if (!TryGetScope(envelope, out var scope))
            throw new CryptographicException("Not an encrypted value.");
        var body = envelope[Prefix.Length..];
        var payload = Base64UrlDecode(body[(body.LastIndexOf('.') + 1)..]);
        return Encoding.UTF8.GetString(Open(key, payload, Encoding.UTF8.GetBytes(scope.Tag)));
    }

    internal static byte[] Seal(byte[] key, byte[] plaintext, byte[] aad)
    {
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length),
            output.AsSpan(NonceSize + plaintext.Length, TagSize), aad);
        return output;
    }

    internal static byte[] Open(byte[] key, byte[] sealedBytes, byte[] aad)
    {
        if (sealedBytes.Length < NonceSize + TagSize) throw new CryptographicException("Ciphertext too short.");
        var length = sealedBytes.Length - NonceSize - TagSize;
        var plaintext = new byte[length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(sealedBytes.AsSpan(0, NonceSize), sealedBytes.AsSpan(NonceSize, length),
            sealedBytes.AsSpan(NonceSize + length, TagSize), plaintext, aad);
        return plaintext;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
