using Tamma.Core.Status;

namespace Tamma.Api.Services.Status;

/// <summary>
/// What a reader gets for one gather pass. Everything a reader reads is scoped to
/// <see cref="TenantId"/> (and, where the source is personal, <see cref="UserId"/>).
/// </summary>
public sealed record StatusSourceContext(
    Guid TenantId,
    Guid UserId,
    string RunId,
    Guid ConversationId,
    IReadOnlyList<string> SubjectTokens,
    StatusLinkBuilder Links);

/// <summary>One reader's records, plus a note when the read hit its row limit.</summary>
public sealed record StatusSourceRead(
    IReadOnlyList<GatheredSource> Sources,
    string? TruncationNote = null,
    IReadOnlyList<string>? Notes = null);

/// <summary>
/// One read-only, tenant-scoped data source of the gather step (D15-26 step 2, level 0). A
/// reader may only read; it never writes, never asks anyone, and never reads another tenant. An
/// empty tenant id reads nothing. A reader that throws is reported as "could not read X" and the
/// answer still comes from the others.
/// </summary>
public interface IStatusSourceReader
{
    /// <summary>A stable name for diagnostics (never shown to the person).</summary>
    string Name { get; }

    /// <summary>The source families this reader covers; it runs when any of them is wanted.</summary>
    IReadOnlyList<LiveSourceKind> Kinds { get; }

    Task<StatusSourceRead> ReadAsync(StatusSourceContext ctx, CancellationToken ct);
}
