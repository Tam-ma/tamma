using System.Text.Json;
using Tamma.Activities.StatusAnswer;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core.StatusAnswer;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story D15-26 — the engine's <see cref="HttpStatusAnswerPorts"/> calls these so
/// <c>StatusAnswerWorkflow</c> reads the same live sources, and fixes the same stale artifacts,
/// as the chat path's <see cref="StatusAnswerService"/>. Both are tenant-scoped through the
/// engine group's tenant context.
/// <list type="bullet">
///   <item><c>POST /api/engine/status-answer/gather</c> — read-only (inherits <c>WorkflowsView</c>).</item>
///   <item><c>POST /api/engine/status-answer/fix-stale</c> — bookkeeping writes (<c>WorkflowsManage</c>).</item>
/// </list>
/// </summary>
public static class StatusAnswerEngineEndpoints
{
    public static async Task<IResult> Gather(
        HttpRequest http,
        IStatusAnswerSourceGatherer gatherer,
        ITenantContext tenant,
        CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Results.NotFound();

        var body = await ReadAsync<StatusAnswerGatherRequestBody>(http, ct).ConfigureAwait(false);
        if (body?.Classification is null || body.RunId == Guid.Empty)
            return Results.BadRequest(new { error = "runId and classification are required" });

        var request = new StatusAnswerRequest(
            TenantId: tenantId,
            ActingUserId: body.ActingUserId,
            ConversationId: Guid.Empty,
            Question: body.Classification.Question,
            Repository: body.Classification.Repository,
            IssueId: body.Classification.IssueId,
            WorkflowInstanceId: body.Classification.WorkflowInstanceId);

        var (sources, checkedKinds) = await gatherer.GatherAsync(
            body.RunId, request, body.Classification, body.AdditionalSources, Math.Max(1, body.Attempt), ct)
            .ConfigureAwait(false);

        return Results.Json(new StatusAnswerGatherResponseBody(sources, checkedKinds), StatusAnswerJson.Options);
    }

    public static async Task<IResult> FixStale(
        HttpRequest http,
        IStatusAnswerStaleFixer fixer,
        ITenantContext tenant,
        CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Results.NotFound();

        var body = await ReadAsync<StatusAnswerFixStaleRequestBody>(http, ct).ConfigureAwait(false);
        if (body is null || body.RunId == Guid.Empty)
            return Results.BadRequest(new { error = "runId is required" });

        var request = new StatusAnswerRequest(
            TenantId: tenantId,
            ActingUserId: body.ActingUserId,
            ConversationId: body.ConversationId,
            Question: string.Empty);

        var fixes = await fixer.FixStaleAsync(
            body.RunId, request, body.StaleArtifacts ?? Array.Empty<StaleArtifact>(), ct).ConfigureAwait(false);

        return Results.Json(fixes, StatusAnswerJson.Options);
    }

    private static async Task<T?> ReadAsync<T>(HttpRequest http, CancellationToken ct)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Body, StatusAnswerJson.Options, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
