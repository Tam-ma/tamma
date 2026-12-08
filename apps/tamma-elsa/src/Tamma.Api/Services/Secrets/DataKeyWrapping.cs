using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Data;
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

    /// <summary>
    /// Registers <see cref="IDataKeyRing"/>. It resolves to null when no primary KEK is set, so
    /// every consumer (all take it as optional) falls back to plaintext instead of failing to start.
    /// </summary>
    public static void AddDataKeyRing(IServiceCollection services)
    {
        services.AddSingleton<IDataKeyRing>(sp =>
        {
            var kek = sp.GetRequiredService<KekProvider>();
            if (kek.GetPrimary() is null) return null!;
            return new DataKeyRing(
                sp.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>(),
                FromKekProvider(kek),
                sp.GetService<TimeProvider>() ?? TimeProvider.System);
        });
    }
}
