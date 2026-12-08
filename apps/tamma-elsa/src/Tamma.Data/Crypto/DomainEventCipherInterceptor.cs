using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tamma.Data.Entities;

namespace Tamma.Data.Crypto;

/// <summary>
/// Encrypts <c>domain_events."Data"</c> with the tenant's data key on save and decrypts it on
/// load, for <see cref="TenantDbContext"/> instances built by <see cref="TenantDbContextFactory"/>.
/// The stored value is <c>{"tde1":"&lt;envelope&gt;"}</c> (still valid jsonb). Tags stay
/// plaintext: they are ids used for lookups. Callers always see plaintext.
///
/// <para>When the tenant's key has been destroyed, loaded events read <see cref="ErasedData"/>
/// and writes fail. Rows written before this change (plain JSON) are read unchanged.</para>
/// </summary>
public sealed class DomainEventCipherInterceptor : SaveChangesInterceptor, IMaterializationInterceptor
{
    public static readonly DomainEventCipherInterceptor Instance = new();

    public const string EnvelopeProperty = "tde1";
    public const string ErasedData = "{\"erased\":true}";

    private DomainEventCipherInterceptor() { }

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (entity is DomainEvent e && materializationData.Context is TenantDbContext t && TryUnwrap(e.Data, out var envelope))
            e.Data = DecryptOrErased(envelope, t.DataKey);
        return entity;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Encrypt(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Encrypt(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Restore(eventData.Context, saved: true);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: true);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Restore(eventData.Context, saved: false);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The plaintext of a <c>Data</c> value read through a server-side projection
    /// (<c>Select(e =&gt; e.Data)</c>), which bypasses entity materialization. Plain values pass through.
    /// </summary>
    public static string Open(DbContext db, string data)
        => db is TenantDbContext t && TryUnwrap(data, out var envelope) ? DecryptOrErased(envelope, t.DataKey) : data;

    /// <summary>Wraps an envelope as the stored jsonb value.</summary>
    public static string Wrap(string envelope) => JsonSerializer.Serialize(new Dictionary<string, string> { [EnvelopeProperty] = envelope });

    /// <summary>The envelope inside a stored value, when the value is encrypted.</summary>
    public static bool TryUnwrap(string? data, out string envelope)
    {
        envelope = string.Empty;
        if (data is null || !data.Contains("\"" + EnvelopeProperty + "\"", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(data);
            // Only a value that is exactly {"tde1":"<envelope>"} is ours; anything else is user data.
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Count() == 1
                && doc.RootElement.TryGetProperty(EnvelopeProperty, out var v)
                && v.ValueKind == JsonValueKind.String
                && FieldCipher.IsEnvelope(v.GetString()))
            {
                envelope = v.GetString()!;
                return true;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }

    private static string DecryptOrErased(string envelope, byte[]? key)
    {
        if (key is null) return ErasedData;
        try { return FieldCipher.Decrypt(envelope, key); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ErasedData; }
    }

    private static void Encrypt(DbContext? context)
    {
        if (context is not TenantDbContext t || !t.EncryptsData) return;
        foreach (var entry in t.ChangeTracker.Entries<DomainEvent>())
        {
            // Only a new row or a changed Data needs sealing; a Tags-only update leaves Data alone
            // (and works after the key is destroyed).
            var property = entry.Property(e => e.Data);
            if (!(entry.State == EntityState.Added || (entry.State == EntityState.Modified && property.IsModified))) continue;
            var plain = entry.Entity.Data;
            if (plain is null || TryUnwrap(plain, out _)) continue;
            if (t.DataKey is null)
                throw new InvalidOperationException("This tenant's data has been erased; its events cannot be written.");

            property.CurrentValue = Wrap(FieldCipher.Encrypt(plain, t.DataKey, DataKeyScope.Tenant(t.TenantId)));
            t.PendingPlainData.Add((entry, plain));
        }
    }

    /// <summary>
    /// Puts the plaintext back on the tracked entities. After a successful save the stored value
    /// is the plaintext's ciphertext, so the property is marked unchanged. After a failed save the
    /// change is still pending: only the value is restored, so a retry saves it again.
    /// </summary>
    private static void Restore(DbContext? context, bool saved)
    {
        if (context is not TenantDbContext t || t.PendingPlainData.Count == 0) return;
        foreach (var (entry, plain) in t.PendingPlainData)
        {
            if (entry.State == EntityState.Detached) { entry.Entity.Data = plain; continue; }
            var property = entry.Property(e => e.Data);
            property.CurrentValue = plain;
            if (!saved) continue;
            property.OriginalValue = plain;
            if (entry.State != EntityState.Added) property.IsModified = false;
        }
        t.PendingPlainData.Clear();
    }
}
