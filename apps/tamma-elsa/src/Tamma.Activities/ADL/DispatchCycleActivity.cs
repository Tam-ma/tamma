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
        var dispatcher = _dispatcher ?? context.GetService<IWorkflowDispatcher>();
        if (dispatcher == null)
        {
            Logger?.LogWarning("No IWorkflowDispatcher available, skipping dispatch");
            InstanceId.Set(context, (string?)null);
            return;
        }

        var tenantId = TenantRunScope.Require(TenantId.Get(context));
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

        try
        {
            var definitionVersionId = await PublishedWorkflowDispatch
                .ResolvePublishedVersionIdAsync(
                    context.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
                    "single-issue-cycle");
            var request = new DispatchWorkflowDefinitionRequest(definitionVersionId)
            {
                Input = input,
                InstanceId = instanceId,
                CorrelationId = instanceId,
            };

            await dispatcher.DispatchAsync(request, default);

            InstanceId.Set(context, instanceId);

            Logger?.LogInformation(
                "Dispatched single-issue-cycle for issue #{IssueNumber}, instance {InstanceId}, tenant {TenantId}, requireProdApproval={RequireProdApproval}",
                IssueNumber.Get(context), instanceId, tenantId, requireProdApproval);
        }
        catch (Exception ex)
        {
            InstanceId.Set(context, (string?)null);
            Logger?.LogError(
                ex,
                "Failed to dispatch single-issue-cycle for issue #{IssueNumber}; continuing so the ADL loop restarts",
                IssueNumber.Get(context));
        }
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
    };
}
