using System.Collections.Concurrent;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Starts <c>pr-review-feedback</c> for a pull request (<c>POST /elsa/api/adl/review-feedback/start</c>).
/// Tamma.Api's review webhook handler calls it; a Desktop or dashboard trigger can call it too.
///
/// <para><b>One run per PR.</b> A run already working on the PR (same correlation id) is left
/// alone: its next round collects the new comments. A start dispatched in the last two minutes
/// counts as running too, so a burst of reviews starts one run.</para>
///
/// <para>The tenant is the receiver-resolved tenant forwarded by the API, never payload data.</para>
/// </summary>
public static class ReviewFeedbackStartEndpoint
{
    public sealed record StartRequest(
        string? TenantId,
        string? Repository,
        int PrNumber,
        string? BranchName,
        string? BaseBranch,
        string? PrUrl,
        int IssueNumber,
        int PriorRounds);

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
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.ReviewFeedbackStart");
        if (string.IsNullOrWhiteSpace(request.TenantId))
            return Results.BadRequest(new { error = "tenantId is required" });
        if (string.IsNullOrWhiteSpace(request.Repository) || request.PrNumber <= 0 || string.IsNullOrWhiteSpace(request.BranchName))
            return Results.BadRequest(new { error = "repository, a positive prNumber and branchName are required" });

        var correlationId = ReviewFeedbackEvents.CorrelationId(request.TenantId, request.Repository, request.PrNumber);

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
                .ResolvePublishedVersionIdAsync(definitions, PrReviewFeedbackWorkflow.DefinitionId, ct).ConfigureAwait(false);
            var instanceId = Guid.NewGuid().ToString("N");
            await dispatcher.DispatchAsync(new DispatchWorkflowDefinitionRequest(versionId)
            {
                InstanceId = instanceId,
                CorrelationId = correlationId,
                Input = new Dictionary<string, object>
                {
                    ["tenantId"] = request.TenantId,
                    ["repository"] = request.Repository,
                    ["prNumber"] = request.PrNumber,
                    ["branchName"] = request.BranchName,
                    ["baseBranch"] = request.BaseBranch ?? "",
                    ["prUrl"] = request.PrUrl ?? "",
                    ["issueNumber"] = request.IssueNumber,
                    ["priorRounds"] = request.PriorRounds,
                },
            }, new DispatchWorkflowOptions(), ct).ConfigureAwait(false);
            RecentStarts[correlationId] = now;

            logger.LogInformation("Started pr-review-feedback {InstanceId} for {Correlation}", instanceId, correlationId);
            return Results.Ok(new { started = true, workflowInstanceId = instanceId, correlationId });
        }
        finally
        {
            Gate.Release();
        }
    }
}
