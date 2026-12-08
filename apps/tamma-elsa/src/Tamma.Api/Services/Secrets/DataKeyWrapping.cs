using System.Security.Cryptography;
using Tamma.Data.Crypto;

namespace Tamma.Api.Services.Secrets;

/// <summary>
/// Builds the <see cref="IDataKeyWrapper"/> for crypto-shredding data keys. The wrapping key is
/// derived (HKDF-SHA256) from the primary KEK, so no new secret is needed and the KEK itself is
/// never used directly for data keys.
/// </summary>
public static class DataKeyWrapping
{
    private static readonly byte[] Info = "tamma-data-keys-v1"u8.ToArray();

    public static IDataKeyWrapper FromKekProvider(KekProvider kek)
    {
        var primary = kek.GetPrimary()
            ?? throw new InvalidOperationException("Crypto-shredding needs a primary KEK (Cranl:EncryptionKey).");
        return new AesGcmDataKeyWrapper(HKDF.DeriveKey(HashAlgorithmName.SHA256, primary, 32, info: Info));
    }
}
