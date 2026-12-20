using Tamma.Activities.StatusAnswer;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core.StatusAnswer;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story D15-26 — <c>GET /api/engine/status-answer/gather</c>. The engine's
/// <see cref="HttpStatusAnswerPorts"/> calls it so <c>StatusAnswerWorkflow</c> reads the same live
/// sources as the chat path's <see cref="StatusAnswerService"/>. Read-only; engine-only
/// (<c>EngineServiceOnly</c>), because the acting user is named by the caller; tenant-scoped through
/// the engine group's tenant context. The classification is rebuilt here from the question, never
/// taken from the caller.
/// </summary>
public static class StatusAnswerEngineEndpoints
{
    public static async Task<IResult> Gather(
        Guid runId,
        Guid? actingUserId,
        string? question,
        string? repository,
        string? issueId,
        string? workflowInstanceId,
        int? pullRequestNumber,
        int? attempt,
        string? additionalSources,
        IStatusAnswerSourceGatherer gatherer,
        ITenantContext tenant,
        CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Results.NotFound();
        if (runId == Guid.Empty || string.IsNullOrWhiteSpace(question))
            return Results.BadRequest(new { error = "runId and question are required" });

        var classification = StatusAnswerFlowSelector.Classify(question, repository, issueId, workflowInstanceId, pullRequestNumber);
        var request = new StatusAnswerRequest(
            TenantId: tenantId,
            ActingUserId: actingUserId ?? Guid.Empty,
            ConversationId: Guid.Empty,
            Question: question,
            Repository: classification.Repository,
            IssueId: classification.IssueId,
            WorkflowInstanceId: classification.WorkflowInstanceId);

        var extra = (additionalSources ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Enum.TryParse<StatusSourceKind>(s, ignoreCase: true, out var k) ? k : (StatusSourceKind?)null)
            .OfType<StatusSourceKind>()
            .ToList();

        var (sources, checkedKinds) = await gatherer.GatherAsync(
            runId, request, classification, extra, Math.Max(1, attempt ?? 1), ct).ConfigureAwait(false);

        return Results.Json(new StatusAnswerGatherResponseBody(sources, checkedKinds), StatusAnswerJson.Options);
    }
}
