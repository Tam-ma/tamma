using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tamma.Api.Services.Sanitization;
using Tamma.Core.Redaction;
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

    /// <summary>Every unexpired transcript, decrypted. Empty when the tenant's key is gone.</summary>
    Task<IReadOnlyList<TranscriptRecord>> ExportAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Delete transcripts past their retention. Returns the number deleted.</summary>
    Task<int> PurgeExpiredAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Issue #440 — optional per-tenant storage of model prompts and responses for compliance.
/// <list type="bullet">
///   <item><b>Off by default</b>: no <see cref="TranscriptPolicy"/> row, or <c>Enabled=false</c>, stores nothing.</item>
///   <item><b>Masked</b>: each text runs through the tenant's sanitization rules (secrets and personal
///     data: keys, tokens, emails, card and social-security numbers) and the credential redactor
///     before it is stored. A text that cannot be checked is withheld, never stored raw.</item>
///   <item><b>Encrypted with the tenant's key</b>: the body is a <see cref="FieldCipher"/> envelope under
///     the tenant's data key. With no key (erased tenant) nothing is stored, and erasure, which
///     destroys the key, makes every stored row unreadable (crypto-shredding).</item>
///   <item><b>Retention</b>: each row expires after the tenant's retention days; expired rows are deleted
///     on the next capture and are never exported.</item>
/// </list>
/// </summary>
public sealed class TranscriptStore : ITranscriptStore
{
    public const int DefaultRetentionDays = 30;
    public const int MaxRetentionDays = 3650;

    /// <summary>Longest text kept per field; longer text is cut with a marker.</summary>
    public const int MaxFieldChars = 200_000;

    private readonly ITenantDbContextFactory _dbs;
    private readonly ISanitizationService _sanitizer;
    private readonly ILogger<TranscriptStore> _logger;
    private readonly TimeProvider _clock;

    public TranscriptStore(
        ITenantDbContextFactory dbs, ISanitizationService sanitizer, ILogger<TranscriptStore> logger, TimeProvider? clock = null)
    {
        _dbs = dbs;
        _sanitizer = sanitizer;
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
        row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new TranscriptPolicyView(row.Enabled, row.RetentionDays);
    }

    public async Task CaptureAsync(TranscriptCapture capture, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbs.CreateAsync(capture.TenantId, ct).ConfigureAwait(false);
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
                ["system"] = await MaskAsync(capture.SystemPrompt, capture.TenantId, SanitizeDirection.Input, ct).ConfigureAwait(false),
                ["prompt"] = await MaskAsync(capture.Prompt, capture.TenantId, SanitizeDirection.Input, ct).ConfigureAwait(false),
                ["response"] = await MaskAsync(capture.Response, capture.TenantId, SanitizeDirection.Output, ct).ConfigureAwait(false),
            });

            var now = _clock.GetUtcNow().UtcDateTime;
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

            await db.LlmTranscripts
                .Where(t => t.TenantId == capture.TenantId && t.ExpiresAt <= now)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<TranscriptRecord>> ExportAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (db.DataKey is null) return [];
        var now = _clock.GetUtcNow().UtcDateTime;
        var rows = await db.LlmTranscripts.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.ExpiresAt > now)
            .OrderBy(t => t.CreatedAt)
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
        var now = _clock.GetUtcNow().UtcDateTime;
        return await db.LlmTranscripts
            .Where(t => t.TenantId == tenantId && t.ExpiresAt <= now)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> MaskAsync(string? text, Guid tenantId, SanitizeDirection direction, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Length > MaxFieldChars) text = text[..MaxFieldChars] + "\n[cut: longer than the stored limit]";
        string masked;
        try
        {
            masked = (await _sanitizer.SanitizeAsync(text, tenantId, direction, ct).ConfigureAwait(false)).SanitizedText;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Transcript text could not be masked; it is withheld");
            return CredentialRedactor.Withheld;
        }
        return CredentialRedactor.RedactKeepLines(masked);
    }

    private static string? Cut(string? value, int max)
        => value is null ? null : value.Length <= max ? value : value[..max];
}
