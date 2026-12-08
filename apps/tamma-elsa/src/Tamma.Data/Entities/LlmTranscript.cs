namespace Tamma.Data.Entities;

/// <summary>
/// Issue #440 — one model call's prompt and response, kept for compliance when the tenant
/// switched it on (<see cref="TranscriptPolicy"/>). Secrets and personal data are masked before
/// storage, and <see cref="Body"/> is sealed with the tenant's data key
/// (<c>Tamma.Data.Crypto.FieldCipher</c>), so destroying that key (tenant erasure) makes every
/// row unreadable. Rows past <see cref="ExpiresAt"/> are deleted.
/// </summary>
public class LlmTranscript
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }

    /// <summary>The call's correlation id (joins the LLM.CALL / AGENT.RUN events).</summary>
    public string? CorrelationId { get; set; }

    public string Role { get; set; } = "";
    public string? Action { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>A <c>tde1.</c> envelope of the masked <c>{ system, prompt, response }</c> JSON.</summary>
    public string Body { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// Issue #440 — a tenant's choice about keeping prompts and responses. No row means off.
/// </summary>
public class TranscriptPolicy
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public bool Enabled { get; set; }

    /// <summary>Days a transcript is kept (1–3650).</summary>
    public int RetentionDays { get; set; } = 30;

    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}
