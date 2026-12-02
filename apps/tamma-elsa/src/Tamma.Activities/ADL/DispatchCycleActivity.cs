using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Contracts;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

[Activity(
    "Tamma.ADL",
    "Dispatch Issue Cycle",
    "Fire-and-forget dispatch of a tenant-scoped single issue cycle workflow",
    Kind = ActivityKind.Task
)]
public class DispatchCycleActivity : TammaAsyncActivity
{
    public override string? EventType => "ADL.CYCLE.DISPATCH";

    private readonly IWorkflowDispatcher? _dispatcher;
    private readonly IConfiguration? _configuration;

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Work item JSON")]
    public Input<string> WorkItemJson { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = default!;

    [Input(Description = "Bot assignee")]
    public Input<string> BotAssignee { get; set; } = default!;

    [Input(Description = "Base branch")]
    public Input<string> BaseBranch { get; set; } = default!;

    [Input(Description = "Verified owning tenant id")]
    public Input<string> TenantId { get; set; } = default!;

    [Output(Description = "Dispatched workflow instance ID")]
    public Output<string?> InstanceId { get; set; } = default!;

    [Output(Description = "scheduled | failed_to_start")]
    public Output<string?> DispatchStatus { get; set; } = default!;

    [Output(Description = "Stable key of the work item's cycle (same across attempts); the attempt is InstanceId")]
    public Output<string?> DispatchKey { get; set; } = default!;

    private const string FailureKey = "adl:cycle-dispatch:error";

    [JsonConstructor]
    public DispatchCycleActivity() { }

    public DispatchCycleActivity(
        ILogger<DispatchCycleActivity> logger,
        IWorkflowDispatcher dispatcher,
        IConfiguration configuration)
    {
        Logger = logger;
        _dispatcher = dispatcher;
        _configuration = configuration;
    }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var tenantId = TenantRunScope.Require(TenantId.Get(context));
        DispatchKey.Set(context, DetachedDispatch.CycleKey(tenantId, Repository.Get(context), IssueNumber.Get(context)));

        var dispatcher = _dispatcher ?? context.GetService<IWorkflowDispatcher>();
        if (dispatcher == null)
        {
            Logger?.LogError("No IWorkflowDispatcher available; the cycle for issue #{IssueNumber} was not started", IssueNumber.Get(context));
            FailedToStart(context, "no IWorkflowDispatcher available");
            return;
        }

        var configuration = _configuration ?? context.GetService<IConfiguration>();
        var requireProdApproval =
            configuration?.GetValue<bool>("Deployment:RequireProdApproval") ?? false;

        var input = new Dictionary<string, object>
        {
            ["repository"] = Repository.Get(context),
            ["workItemJson"] = WorkItemJson.Get(context),
            ["issueNumber"] = IssueNumber.Get(context),
            ["botAssignee"] = BotAssignee.Get(context),
            ["baseBranch"] = BaseBranch.Get(context),
            ["tenantId"] = tenantId.ToString("D"),
            ["requireProdApproval"] = requireProdApproval,
        };

        var instanceId = Guid.NewGuid().ToString();
        var definitionId = DefinitionFor(WorkItemJson.Get(context));

        try
        {
            var definitionVersionId = await PublishedWorkflowDispatch
                .ResolvePublishedVersionIdAsync(
                    context.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
                    definitionId);
            var request = new DispatchWorkflowDefinitionRequest(definitionVersionId)
            {
                Input = input,
                InstanceId = instanceId,
                // Per-attempt on purpose: governance standing grants are scoped by the run
                // correlation, so it must not be shared across attempts of the same issue.
                CorrelationId = instanceId,
            };

            var response = await dispatcher.DispatchAsync(request, default);
            if (response is { Succeeded: false })
            {
                FailedToStart(context, response.Fault?.Message ?? "the dispatcher rejected the request");
                return;
            }

            InstanceId.Set(context, instanceId);
            DispatchStatus.Set(context, DetachedDispatch.StatusScheduled);

            Logger?.LogInformation(
                "Dispatched {DefinitionId} for issue #{IssueNumber}, instance {InstanceId}, tenant {TenantId}, requireProdApproval={RequireProdApproval}",
                definitionId, IssueNumber.Get(context), instanceId, tenantId, requireProdApproval);
        }
        catch (Exception ex)
        {
            FailedToStart(context, ex.Message);
            Logger?.LogError(
                ex,
                "Failed to dispatch {DefinitionId} for issue #{IssueNumber}; continuing so the ADL loop restarts",
                definitionId, IssueNumber.Get(context));
        }
    }

    /// <summary>The workflows the ADL loop dispatches for a work item (also what CheckLimits counts as running).</summary>
    public static readonly IReadOnlyList<string> CycleDefinitionIds = new[] { "single-issue-cycle", "split-parent-acceptance" };

    /// <summary>
    /// The workflow for a selected work item: a split parent whose children are all closed
    /// goes to <c>split-parent-acceptance</c>; everything else to <c>single-issue-cycle</c>. Pure.
    /// </summary>
    public static string DefinitionFor(string? workItemJson)
    {
        if (!string.IsNullOrWhiteSpace(workItemJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(workItemJson);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && (doc.RootElement.TryGetProperty("Type", out var type) || doc.RootElement.TryGetProperty("type", out type))
                    && type.ValueKind == System.Text.Json.JsonValueKind.String
                    && type.GetString() == Tamma.Core.Acceptance.SplitParentAcceptance.WorkItemType)
                    return CycleDefinitionIds[1];
            }
            catch (System.Text.Json.JsonException)
            {
                // Not a work item we can read: the normal cycle handles (and rejects) it.
            }
        }
        return CycleDefinitionIds[0];
    }

    public override Dictionary<string, object?> BuildStartData(ActivityExecutionContext context) => new()
    {
        ["issueNumber"] = IssueNumber.Get(context),
        ["repository"] = Repository.Get(context),
        ["tenantId"] = TenantId.Get(context),
    };

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["issueNumber"] = IssueNumber.Get(context),
        ["instanceId"] = this.GetOutput<string?>(context, nameof(InstanceId)),
        ["tenantId"] = TenantId.Get(context),
        ["dispatchStatus"] = this.GetOutput<string?>(context, nameof(DispatchStatus)),
        ["dispatchKey"] = this.GetOutput<string?>(context, nameof(DispatchKey)),
    };

    public override Dictionary<string, object?>? BuildTags(ActivityExecutionContext context) => new()
    {
        ["dispatchKey"] = this.GetOutput<string?>(context, nameof(DispatchKey)),
        ["childInstanceId"] = this.GetOutput<string?>(context, nameof(InstanceId)),
        ["issueNumber"] = IssueNumber.Get(context).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>A dispatch that did not start is reported as ADL.CYCLE.DISPATCH.FAILED, not as a success.</summary>
    public override string? GetSoftFailureReason(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.TransientProperties.TryGetValue($"{FailureKey}:{context.Activity.Id}", out var e) ? e?.ToString() : null;

    private void FailedToStart(ActivityExecutionContext context, string reason)
    {
        InstanceId.Set(context, (string?)null);
        DispatchStatus.Set(context, DetachedDispatch.StatusFailedToStart);
        context.WorkflowExecutionContext.TransientProperties[$"{FailureKey}:{context.Activity.Id}"] = $"cycle failed to start: {reason}";
    }
}
