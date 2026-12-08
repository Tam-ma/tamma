using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tamma.Core.Redaction;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Crypto;
using Tamma.Data.Entities;

namespace Tamma.Api.Services.Compliance;

/// <summary>A tenant's transcript setting. Off unless the tenant switched it on.</summary>
public sealed record TranscriptPolicyView(bool Enabled, int RetentionDays);

/// <summary>One model call to keep, before masking.</summary>
public sealed record TranscriptCapture(
    Guid TenantId,
    string? CorrelationId,
    string Role,
    string? Action,
    string Provider,
    string Model,
    string? SystemPrompt,
    string? Prompt,
    string? Response);

/// <summary>A stored transcript, decrypted (masked text only). Used by the data export.</summary>
public sealed record TranscriptRecord(
    Guid Id,
    string? CorrelationId,
    string Role,
    string? Action,
    string Provider,
    string Model,
    string? SystemPrompt,
    string? Prompt,
    string? Response,
    DateTime CreatedAt,
    DateTime ExpiresAt);

public interface ITranscriptStore
{
    Task<TranscriptPolicyView> GetPolicyAsync(Guid tenantId, CancellationToken ct = default);
    Task<TranscriptPolicyView> SetPolicyAsync(Guid tenantId, bool enabled, int retentionDays, Guid? updatedBy, CancellationToken ct = default);

    /// <summary>Store one call when the tenant's policy is on. Best-effort: never throws.</summary>
    Task CaptureAsync(TranscriptCapture capture, CancellationToken ct = default);

    /// <summary>Up to <paramref name="maxRows"/> unexpired transcripts, oldest first, decrypted.
    /// Empty when the tenant's key is gone.</summary>
    Task<IReadOnlyList<TranscriptRecord>> ExportAsync(Guid tenantId, int maxRows, CancellationToken ct = default);

    /// <summary>Delete transcripts past their retention. Returns the number deleted.</summary>
    Task<int> PurgeExpiredAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Issue #440 — optional per-tenant storage of model prompts and responses for compliance.
/// <list type="bullet">
///   <item><b>Off by default</b>: no <see cref="TranscriptPolicy"/> row, or <c>Enabled=false</c>, stores nothing.</item>
///   <item><b>Masked</b>: each text runs through <see cref="TranscriptMasker"/> (the platform's fixed
///     secret and personal-data rules, whole PEM keys, the credential redactor) before it is stored.
///     A text that cannot be checked is withheld, never stored raw.</item>
///   <item><b>Encrypted with the tenant's key</b>: the body is a <see cref="FieldCipher"/> envelope under
///     the tenant's data key. With no key (erased tenant) nothing is stored, and erasure, which
///     destroys the key, makes every stored row unreadable (crypto-shredding).</item>
///   <item><b>Retention</b>: each row expires after the tenant's retention days. Expired rows are deleted
///     on every model call (whether storage is on or off), on export and when the setting changes, and
///     are never exported. Lowering the retention shortens the rows already stored.</item>
/// </list>
/// </summary>
public sealed class TranscriptStore : ITranscriptStore
{
    public const int DefaultRetentionDays = 30;
    public const int MaxRetentionDays = 3650;

    /// <summary>Longest text kept per field; longer text is cut with a marker.</summary>
    public const int MaxFieldChars = 200_000;

    private readonly ITenantDbContextFactory _dbs;
    private readonly ILogger<TranscriptStore> _logger;
    private readonly TimeProvider _clock;

    public TranscriptStore(
        ITenantDbContextFactory dbs, ILogger<TranscriptStore> logger, TimeProvider? clock = null)
    {
        _dbs = dbs;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<TranscriptPolicyView> GetPolicyAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var row = await db.TranscriptPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId, ct).ConfigureAwait(false);
        return row is null
            ? new TranscriptPolicyView(false, DefaultRetentionDays)
            : new TranscriptPolicyView(row.Enabled, row.RetentionDays);
    }

    public async Task<TranscriptPolicyView> SetPolicyAsync(
        Guid tenantId, bool enabled, int retentionDays, Guid? updatedBy, CancellationToken ct = default)
    {
        if (retentionDays is < 1 or > MaxRetentionDays)
            throw new ArgumentOutOfRangeException(nameof(retentionDays), $"Retention must be 1–{MaxRetentionDays} days.");

        await using var db = await _dbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var row = await db.TranscriptPolicies.FirstOrDefaultAsync(p => p.TenantId == tenantId, ct).ConfigureAwait(false);
        if (row is null)
        {
            row = new TranscriptPolicy { Id = Guid.NewGuid(), TenantId = tenantId };
            db.TranscriptPolicies.Add(row);
        }
        row.Enabled = enabled;
        row.RetentionDays = retentionDays;
        row.UpdatedBy = updatedBy;
        var now = _clock.GetUtcNow().UtcDateTime;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // A shorter retention applies to what is already stored.
        await db.LlmTranscripts
            .Where(t => t.TenantId == tenantId && t.ExpiresAt > t.CreatedAt.AddDays(retentionDays))
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, t => t.CreatedAt.AddDays(retentionDays)), ct)
            .ConfigureAwait(false);
        await DeleteExpiredAsync(db, tenantId, now, ct).ConfigureAwait(false);
        return new TranscriptPolicyView(row.Enabled, row.RetentionDays);
    }

    public async Task CaptureAsync(TranscriptCapture capture, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbs.CreateAsync(capture.TenantId, ct).ConfigureAwait(false);
            var now = _clock.GetUtcNow().UtcDateTime;
            await DeleteExpiredAsync(db, capture.TenantId, now, ct).ConfigureAwait(false);
            var policy = await db.TranscriptPolicies.AsNoTracking()
                .FirstOrDefaultAsync(p => p.TenantId == capture.TenantId, ct).ConfigureAwait(false);
            if (policy is not { Enabled: true }) return;
            if (db.DataKey is null)
            {
                // No tenant key (erased, or encryption not wired): never store plaintext.
                _logger.LogWarning("Transcript not stored: the tenant has no data key");
                return;
            }

            var body = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["system"] = MaskAndCut(capture.SystemPrompt),
                ["prompt"] = MaskAndCut(capture.Prompt),
                ["response"] = MaskAndCut(capture.Response),
            });

            db.LlmTranscripts.Add(new LlmTranscript
            {
                Id = Guid.NewGuid(),
                TenantId = capture.TenantId,
                CorrelationId = Cut(capture.CorrelationId, 200),
                Role = Cut(capture.Role, 64) ?? "",
                Action = Cut(capture.Action, 128),
                Provider = Cut(capture.Provider, 64) ?? "",
                Model = Cut(capture.Model, 128) ?? "",
                Body = FieldCipher.Encrypt(body, db.DataKey, DataKeyScope.Tenant(capture.TenantId)),
                CreatedAt = now,
                ExpiresAt = now.AddDays(policy.RetentionDays),
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Storage is a side record: it never fails the model call.
            _logger.LogError(ex, "Transcript capture failed; the call itself is unaffected");
        }
    }

    public async Task<IReadOnlyList<TranscriptRecord>> ExportAsync(Guid tenantId, int maxRows, CancellationToken ct = default)
    {
        await using var db = await _dbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow().UtcDateTime;
        await DeleteExpiredAsync(db, tenantId, now, ct).ConfigureAwait(false);
        if (db.DataKey is null) return [];
        var rows = await db.LlmTranscripts.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.ExpiresAt > now)
            .OrderBy(t => t.CreatedAt)
            .Take(Math.Max(0, maxRows))
            .ToListAsync(ct).ConfigureAwait(false);

        var result = new List<TranscriptRecord>(rows.Count);
        foreach (var r in rows)
        {
            Dictionary<string, string?>? body;
            try
            {
                body = JsonSerializer.Deserialize<Dictionary<string, string?>>(FieldCipher.Decrypt(r.Body, db.DataKey));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                continue; // sealed under a destroyed key: shredded
            }
            result.Add(new TranscriptRecord(
                r.Id, r.CorrelationId, r.Role, r.Action, r.Provider, r.Model,
                body?.GetValueOrDefault("system"), body?.GetValueOrDefault("prompt"), body?.GetValueOrDefault("response"),
                r.CreatedAt, r.ExpiresAt));
        }
        return result;
    }

    public async Task<int> PurgeExpiredAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await DeleteExpiredAsync(db, tenantId, _clock.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false);
    }

    private static Task<int> DeleteExpiredAsync(TenantDbContext db, Guid tenantId, DateTime now, CancellationToken ct)
        => db.LlmTranscripts.Where(t => t.TenantId == tenantId && t.ExpiresAt <= now).ExecuteDeleteAsync(ct);

    /// <summary>Mask the whole text first, then cut, so a cut never splits a value before it is masked.</summary>
    internal static string? MaskAndCut(string? text)
    {
        var masked = TranscriptMasker.Mask(text);
        return masked is { Length: > MaxFieldChars }
            ? masked[..MaxFieldChars] + "\n[cut: longer than the stored limit]"
            : masked;
    }

    private static string? Cut(string? value, int max)
        => value is null ? null : value.Length <= max ? value : value[..max];
}
