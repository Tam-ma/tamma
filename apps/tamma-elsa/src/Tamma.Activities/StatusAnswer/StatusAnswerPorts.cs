using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Core.StatusAnswer;

namespace Tamma.Activities.StatusAnswer;

/// <summary>
/// Port implemented by the host to read live sources during Step 2 (<c>gather</c>,
/// <c>researcher</c>, read-only level 0) of <c>StatusAnswerWorkflow</c>.
/// </summary>
public interface IStatusAnswerGatherPort
{
    Task<(IReadOnlyList<StatusSourceRecord> Sources, IReadOnlyList<StatusSourceKind> CheckedKinds)> GatherAsync(
        Guid runId,
        string tenantId,
        string actingUserId,
        StatusClassification classification,
        IReadOnlyCollection<StatusSourceKind>? additionalSources,
        int attempt,
        CancellationToken ct = default);
}

/// <summary>
/// Optional composition port for Step 4 (<c>answer</c>, <c>orchestrator</c>).
/// When absent, <see cref="ComposeStatusAnswerActivity"/> uses deterministic
/// <see cref="StatusAnswerFormatter.BuildDraft"/>.
/// </summary>
public interface IStatusAnswerComposePort
{
    Task<StatusAnswerDraft> ComposeAsync(
        Guid runId,
        StatusClassification classification,
        ReconcileResult reconciliation,
        int attempt,
        CancellationToken ct = default);
}

/// <summary>
/// Bookkeeping port for Step 5 (<c>fix-stale</c>, <c>orchestrator</c>).
/// Updates or flags each stale PR body or doc label found in <c>reconcile</c>.
/// </summary>
public interface IStatusAnswerStaleFixPort
{
    Task<IReadOnlyList<StaleFixRecord>> FixStaleAsync(
        Guid runId,
        string tenantId,
        string actingUserId,
        string conversationId,
        StatusClassification classification,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        CancellationToken ct = default);
}

public static class StatusAnswerJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
