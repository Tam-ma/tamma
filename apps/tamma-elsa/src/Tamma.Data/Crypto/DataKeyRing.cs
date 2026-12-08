using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tamma.Data.Entities;

namespace Tamma.Data.Crypto;

/// <summary>
/// <see cref="IDataKeyRing"/> over the control-plane <c>data_keys</c> table. Unwrapped keys are
/// cached in this process for <see cref="CacheTtl"/>; a destroy clears this process's cache at
/// once, and other processes stop using the key within the TTL.
/// </summary>
public sealed class DataKeyRing(IDbContextFactory<ControlPlaneDbContext> cpFactory, IDataKeyWrapper wrapper, TimeProvider time) : IDataKeyRing
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<DataKeyScope, (byte[]? Key, DateTimeOffset At)> _cache = new();

    // Scopes destroyed by this process. A destroy is final, so these never expire, and a read
    // racing a destroy can never put the old key back in the cache.
    private readonly ConcurrentDictionary<DataKeyScope, byte> _destroyed = new();

    public Task<byte[]?> GetOrCreateAsync(DataKeyScope scope, CancellationToken ct = default) => GetAsync(scope, create: true, ct);

    public Task<byte[]?> FindAsync(DataKeyScope scope, CancellationToken ct = default) => GetAsync(scope, create: false, ct);

    private async Task<byte[]?> GetAsync(DataKeyScope scope, bool create, CancellationToken ct)
    {
        if (_destroyed.ContainsKey(scope)) return null;
        if (_cache.TryGetValue(scope, out var hit) && time.GetUtcNow() - hit.At < CacheTtl
            && (hit.Key is not null || !create))
            return hit.Key;

        await using var cp = await cpFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await cp.DataKeys.AsNoTracking()
            .FirstOrDefaultAsync(k => k.ScopeType == scope.Type && k.ScopeId == scope.Id, ct).ConfigureAwait(false);

        if (row is null && create)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            cp.DataKeys.Add(new DataKey
            {
                Id = Guid.NewGuid(),
                ScopeType = scope.Type,
                ScopeId = scope.Id,
                WrappedKey = wrapper.Wrap(key, scope),
                CreatedAt = time.GetUtcNow().UtcDateTime,
            });
            try
            {
                await cp.SaveChangesAsync(ct).ConfigureAwait(false);
                return Remember(scope, key);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another process created it first: use theirs.
                await using var again = await cpFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                row = await again.DataKeys.AsNoTracking()
                    .FirstAsync(k => k.ScopeType == scope.Type && k.ScopeId == scope.Id, ct).ConfigureAwait(false);
            }
        }

        if (row?.WrappedKey is null)
        {
            // Destroyed (or absent on a read-only lookup): nothing is readable.
            if (row is not null) _destroyed[scope] = 0;
            return null;
        }
        return Remember(scope, wrapper.Unwrap(row.WrappedKey, scope));
    }

    public async Task DestroyAsync(DataKeyScope scope, CancellationToken ct = default)
    {
        await using var cp = await cpFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await cp.DataKeys
            .FirstOrDefaultAsync(k => k.ScopeType == scope.Type && k.ScopeId == scope.Id, ct).ConfigureAwait(false);
        var now = time.GetUtcNow().UtcDateTime;
        if (row is null)
        {
            cp.DataKeys.Add(new DataKey
            {
                Id = Guid.NewGuid(), ScopeType = scope.Type, ScopeId = scope.Id, CreatedAt = now, DestroyedAt = now,
            });
        }
        else if (row.WrappedKey is not null)
        {
            row.WrappedKey = null;
            row.DestroyedAt = now;
        }
        try
        {
            await cp.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A key was created concurrently: destroy that one.
            await DestroyAsync(scope, ct).ConfigureAwait(false);
            return;
        }
        _destroyed[scope] = 0;
        _cache.TryRemove(scope, out _);
    }

    private byte[]? Remember(DataKeyScope scope, byte[] key)
    {
        _cache[scope] = (key, time.GetUtcNow());
        if (!_destroyed.ContainsKey(scope)) return key;
        _cache.TryRemove(scope, out _);
        return null;
    }
}
