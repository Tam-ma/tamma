namespace Tamma.Data.Entities;

/// <summary>
/// A person's remembered answer to a tool approval (port of tamma-desktop #581): when the
/// same request shape is asked again for the same governance principal, it is answered
/// without asking. Only an above-the-dial ask is ever looked up; always-ask actions, unknown
/// tools and an unreadable policy always ask. Rows are never deleted: replacing or removing
/// an entry sets <see cref="RemovedAtUtc"/> and keeps the row for the audit trail.
/// </summary>
public class ApprovalMemoryEntry
{
    public Guid Id { get; set; }

    /// <summary>Tenant principal (SaaS). Exactly one of tenant/user is set, as on the ledger.</summary>
    public Guid? TenantId { get; set; }

    /// <summary>User principal (a user with no tenant).</summary>
    public Guid? UserId { get; set; }

    /// <summary>Versioned hash of the request shape (<c>ApprovalShape</c>); holds no values.</summary>
    public string ShapeKey { get; set; } = null!;

    /// <summary>The shape as a person reads it.</summary>
    public string ShapeDisplay { get; set; } = null!;

    /// <summary>The gated action, e.g. <c>tool:shell_execute</c>.</summary>
    public string ActionKey { get; set; } = null!;

    /// <summary><c>allow</c> or <c>refuse</c>.</summary>
    public string Decision { get; set; } = null!;

    /// <summary>The person who answered.</summary>
    public Guid DecidedByUserId { get; set; }

    /// <summary>The authorization whose answer was remembered.</summary>
    public Guid? FromAuthorizationId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the entry stopped answering (removed or replaced); null while active.</summary>
    public DateTime? RemovedAtUtc { get; set; }

    /// <summary><c>person</c> (removed) or <c>replaced</c> (a new answer for the same shape).</summary>
    public string? RemovedBy { get; set; }

    /// <summary>The person who removed it, when a person did.</summary>
    public Guid? RemovedByUserId { get; set; }
}
