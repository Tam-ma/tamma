namespace Tamma.Data.Crypto;

/// <summary>Wraps and unwraps data keys under the platform key (KEK).</summary>
public interface IDataKeyWrapper
{
    byte[] Wrap(byte[] dataKey, DataKeyScope scope);
    byte[] Unwrap(byte[] wrapped, DataKeyScope scope);
}

/// <summary>
/// Per-tenant and per-user data keys for crypto-shredding. Keys are created on first use and
/// cached in memory for a short time.
/// </summary>
public interface IDataKeyRing
{
    /// <summary>
    /// The scope's key, created when it does not exist yet. Returns <c>null</c> when the key was
    /// destroyed: the scope's data is erased and must not be written again.
    /// </summary>
    Task<byte[]?> GetOrCreateAsync(DataKeyScope scope, CancellationToken ct = default);

    /// <summary>The scope's key if it exists and is not destroyed; never creates one.</summary>
    Task<byte[]?> FindAsync(DataKeyScope scope, CancellationToken ct = default);

    /// <summary>
    /// Destroys the scope's key so everything encrypted under it is unreadable. Idempotent; a
    /// scope with no key gets a destroyed marker so no key is created for it later.
    /// </summary>
    Task DestroyAsync(DataKeyScope scope, CancellationToken ct = default);
}
