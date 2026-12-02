using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Core.Git;

namespace Tamma.Activities.BranchCleanup;

/// <summary>
/// branch-cleanup — deletes the Tamma branches (<c>tamma/</c>, <c>adl/</c>) of one repository
/// that are no longer needed, using the fixed rules in <see cref="BranchCleanupPolicy"/>. No
/// model calls. Reads go through the API's branch-cleanup scan; each delete goes through the
/// governed branch-delete route. Anything unknown keeps the branch. A delete that fails is
/// counted and retried on the next run. Events carry counts only.
/// </summary>
[Activity(
    "Tamma.Git",
    "Branch Cleanup",
    "Delete Tamma branches that are no longer needed (fixed rules, no model)",
    Kind = ActivityKind.Task
)]
public class BranchCleanupActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Number of Tamma branches deleted")]
    public Output<int> Deleted { get; set; } = default!;

    [Output(Description = "Number of Tamma branches kept")]
    public Output<int> Kept { get; set; } = default!;

    [JsonConstructor]
    public BranchCleanupActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<BranchCleanupActivity>>();
        var repository = (Repository.GetOrDefault(context) ?? string.Empty).Trim();
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var correlationId = string.IsNullOrWhiteSpace(context.WorkflowExecutionContext.CorrelationId)
            ? context.WorkflowExecutionContext.Id
            : context.WorkflowExecutionContext.CorrelationId!;
        var ct = context.CancellationToken;

        Emit(context, logger, BranchCleanupEvents.Started, "started", new());

        if (string.IsNullOrEmpty(tenantId) || repository.Split('/').Length != 2)
        {
            Fail(context, logger, "invalid_input");
            await context.CompleteActivityAsync();
            return;
        }

        var api = context.GetService<TammaApiClient>();
        if (api is null)
        {
            Fail(context, logger, "api_unavailable");
            await context.CompleteActivityAsync();
            return;
        }

        var scan = await api.ScanBranchesForCleanupAsync(repository, correlationId, tenantId, ct).ConfigureAwait(false);
        if (scan is not { Success: true, CleanupBranches: { } branches })
        {
            Fail(context, logger, scan?.FailureCode ?? "scan_failed");
            await context.CompleteActivityAsync();
            return;
        }

        var running = await LoadRunningFlowsAsync(context, logger, ct).ConfigureAwait(false);
        var plan = BranchCleanupPlanner.Plan(repository, branches, running, DateTimeOffset.UtcNow);

        int deleted = 0, deleteFailed = 0;
        foreach (var item in plan.Where(p => p.Decision.Action == BranchCleanupAction.Delete))
        {
            var res = await api.DeleteBranchAsync(repository, item.Name, correlationId, tenantId, ct).ConfigureAwait(false);
            if (res is { Success: true }) deleted++;
            else deleteFailed++;
        }

        var kept = plan.Count - deleted;
        var data = new Dictionary<string, object?>
        {
            ["scanned"] = plan.Count,
            ["deleted"] = deleted,
            ["kept"] = kept,
            ["deleteFailed"] = deleteFailed,
            ["runningFlowCheck"] = running is not null,
        };
        // Counts per rule reason. Never branch names.
        data["keptBy"] = CountByReason(plan, BranchCleanupAction.Keep);
        data["deleteBy"] = CountByReason(plan, BranchCleanupAction.Delete);

        Deleted.Set(context, deleted);
        Kept.Set(context, kept);
        Emit(context, logger, BranchCleanupEvents.Completed, "success", data);
        await context.CompleteActivityAsync();
    }

    private static Dictionary<string, int> CountByReason(IEnumerable<PlannedBranch> plan, BranchCleanupAction action)
        => plan.Where(p => p.Decision.Action == action)
            .GroupBy(p => p.Decision.Reason, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>Inputs of every running flow. Null when the check fails, so every branch is
    /// kept.</summary>
    private static async Task<RunningFlowBranches?> LoadRunningFlowsAsync(
        ActivityExecutionContext context, ILogger? logger, CancellationToken ct)
    {
        var store = context.GetService<IWorkflowInstanceStore>();
        if (store is null) return null;
        try
        {
            var instances = await store.FindManyAsync(
                new WorkflowInstanceFilter { WorkflowStatus = WorkflowStatus.Running }, ct).ConfigureAwait(false);
            var selfId = context.WorkflowExecutionContext.Id;
            var inputs = new List<IDictionary<string, object>?>();
            foreach (var i in instances.Where(i => i.Id != selfId))
            {
                // Elsa persists only some inputs, so also read the identity an issue cycle keeps
                // in its properties (repository + issue number).
                var merged = new Dictionary<string, object>(
                    i.WorkflowState?.Input ?? new Dictionary<string, object>(), StringComparer.OrdinalIgnoreCase);
                var props = i.WorkflowState?.Properties;
                if (props is not null
                    && CycleEndedNotificationHandler.TryReadCycle(props, out var issue, out var repo, out _))
                {
                    merged["repository"] = repo ?? string.Empty;
                    merged["issueNumber"] = issue;
                }
                else if (string.Equals(i.DefinitionId, CycleEndedNotificationHandler.CycleDefinitionId, StringComparison.Ordinal)
                         && !merged.ContainsKey("issueNumber"))
                {
                    // A cycle whose issue we cannot read yet: unsure, so keep every branch this run.
                    logger?.LogInformation("branch-cleanup found a running cycle without a readable issue; keeping every branch");
                    return null;
                }
                inputs.Add(merged);
            }
            return RunningFlowBranches.FromRawInputs(inputs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "branch-cleanup could not read running flows; keeping every branch");
            return null;
        }
    }

    private void Fail(ActivityExecutionContext context, ILogger? logger, string reason)
    {
        Deleted.Set(context, 0);
        Kept.Set(context, 0);
        Emit(context, logger, BranchCleanupEvents.Failed, "error", new() { ["reason"] = reason }, reason);
    }

    private void Emit(ActivityExecutionContext context, ILogger? logger, string type, string status,
        Dictionary<string, object?> data, string? error = null)
        => TammaEventEmitter.Emit(context, this, logger, new TammaEvent
        {
            EventType = type,
            Status = status,
            Error = error,
            Data = data,
        });
}
