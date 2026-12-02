using System.Collections.Concurrent;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Core;
using Tamma.Core.Release;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Starts <c>release</c> for a repository on command (<c>POST /elsa/api/adl/release/start</c>).
/// The API calls it from <c>POST /api/releases/start</c> (the public proxy does not expose this
/// route); a tenant schedule starts the same
/// workflow through <c>scheduled_triggers</c>.
///
/// <para><b>One run per repository.</b> A release already running for the repo (same
/// correlation id) is left alone. A start in the last two minutes counts as running too.</para>
/// </summary>
public static class ReleaseStartEndpoint
{
    public sealed record StartRequest(string? TenantId, string? Repository, string? BaseBranch, string? ForceBump);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RecentStarts = new();
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(2);

    public static async Task<IResult> Start(
        [FromBody] StartRequest request,
        [FromServices] IWorkflowInstanceStore instances,
        [FromServices] IWorkflowDefinitionService definitions,
        [FromServices] IWorkflowDispatcher dispatcher,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.ReleaseStart");
        if (string.IsNullOrWhiteSpace(request.TenantId))
            return Results.BadRequest(new { error = "tenantId is required" });
        if (string.IsNullOrWhiteSpace(request.Repository))
            return Results.BadRequest(new { error = "repository is required" });
        if (!string.IsNullOrWhiteSpace(request.ForceBump) && ReleasePlan.NormalizeBump(request.ForceBump) is null)
            return Results.BadRequest(new { error = "forceBump must be major, minor or patch" });

        var repository = request.Repository.Trim();
        var correlationId = ReleaseEvents.CorrelationId(request.TenantId, repository);

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (RecentStarts.TryGetValue(correlationId, out var at) && now - at < RecentWindow)
                return Results.Ok(new { started = false, reason = "already_running", correlationId });

            var running = await instances.CountAsync(
                new WorkflowInstanceFilter { CorrelationId = correlationId, WorkflowStatus = WorkflowStatus.Running }, ct).ConfigureAwait(false);
            if (running > 0)
                return Results.Ok(new { started = false, reason = "already_running", correlationId });

            var versionId = await PublishedWorkflowDispatch
                .ResolvePublishedVersionIdAsync(definitions, ReleaseWorkflow.DefinitionId, ct).ConfigureAwait(false);
            var instanceId = Guid.NewGuid().ToString("N");
            await dispatcher.DispatchAsync(new DispatchWorkflowDefinitionRequest(versionId)
            {
                InstanceId = instanceId,
                CorrelationId = correlationId,
                Input = new Dictionary<string, object>
                {
                    ["tenantId"] = request.TenantId,
                    ["repository"] = repository,
                    ["baseBranch"] = request.BaseBranch ?? "",
                    ["forceBump"] = request.ForceBump ?? "",
                    ["trigger"] = "command",
                },
            }, new DispatchWorkflowOptions(), ct).ConfigureAwait(false);
            RecentStarts[correlationId] = now;

            logger.LogInformation("Started release {InstanceId} for {Correlation}", instanceId, correlationId);
            return Results.Ok(new { started = true, workflowInstanceId = instanceId, correlationId });
        }
        finally
        {
            Gate.Release();
        }
    }
}
