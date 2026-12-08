using System.Security.Cryptography;
using System.Text;

namespace Tamma.Data.Crypto;

/// <summary>AES-256-GCM key wrapping; the scope tag is bound in as associated data.</summary>
public sealed class AesGcmDataKeyWrapper : IDataKeyWrapper
{
    private readonly byte[] _kek;

    public AesGcmDataKeyWrapper(byte[] kek)
    {
        if (kek is not { Length: 32 })
            throw new ArgumentException("The key-encryption key must be 32 bytes.", nameof(kek));
        _kek = kek;
    }

    public byte[] Wrap(byte[] dataKey, DataKeyScope scope) => FieldCipher.Seal(_kek, dataKey, Aad(scope));

    public byte[] Unwrap(byte[] wrapped, DataKeyScope scope) => FieldCipher.Open(_kek, wrapped, Aad(scope));

    private static byte[] Aad(DataKeyScope scope) => Encoding.UTF8.GetBytes("tamma-dek." + scope.Tag);
}
