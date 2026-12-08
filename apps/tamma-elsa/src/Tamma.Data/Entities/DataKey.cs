namespace Tamma.Data.Entities;

/// <summary>
/// One data-encryption key (DEK) for crypto-shredding: a tenant's key or a user's key, stored
/// wrapped (AES-GCM) under the platform key. Destroying it (<see cref="WrappedKey"/> set to
/// null) makes every value encrypted under it unreadable, including copies in backups.
/// Control-plane resident, FK-free, and excluded from the startup DROP list.
/// </summary>
public class DataKey
{
    public Guid Id { get; set; }

    /// <summary><c>tenant</c> or <c>user</c>.</summary>
    public string ScopeType { get; set; } = null!;

    public Guid ScopeId { get; set; }

    /// <summary>nonce ‖ ciphertext ‖ tag of the 32-byte DEK; null once destroyed.</summary>
    public byte[]? WrappedKey { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? DestroyedAt { get; set; }
}
