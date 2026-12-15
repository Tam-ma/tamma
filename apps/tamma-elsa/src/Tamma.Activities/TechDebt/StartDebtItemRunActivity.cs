using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.TechDebt;

/// <summary>Starts one <c>tech-debt-item-triage</c> run without waiting for it; returns its instance id.</summary>
public interface IDebtItemRunStarter
{
    Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct);
}

/// <summary><see cref="IDebtItemRunStarter"/> over Elsa's dispatcher (the published definition).</summary>
public sealed class DispatchDebtItemRunStarter(IWorkflowDispatcher dispatcher, IWorkflowDefinitionService definitions) : IDebtItemRunStarter
{
    public const string ItemDefinitionId = "tech-debt-item-triage";

    public async Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct)
    {
        var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(definitions, ItemDefinitionId, ct).ConfigureAwait(false);
        var instanceId = Guid.NewGuid().ToString();
        var response = await dispatcher.DispatchAsync(new DispatchWorkflowDefinitionRequest(versionId)
        {
            InstanceId = instanceId,
            Input = new Dictionary<string, object>
            {
                ["repository"] = repository,
                ["debtItemJson"] = debtItemJson,
                ["tenantId"] = tenantId,
            },
        }, default).ConfigureAwait(false);
        if (response is { Succeeded: false })
            throw new InvalidOperationException(response.Fault?.Message ?? "the dispatcher rejected the request");
        return instanceId;
    }
}

/// <summary>
/// Story 41-11 — start one item's triage run for the sweep, without waiting for it. A start that
/// fails (the dispatcher throws or rejects it) completes <c>Failure</c> with
/// <see cref="FailureReason"/>, so the sweep removes the issue's <c>tamma:triaging</c> mark and
/// records the item, instead of faulting and leaving the mark behind.
/// </summary>
[Activity("Tamma.TechDebt", "Start Item Triage",
    "Start one tech-debt item triage run without waiting for it",
    Kind = ActivityKind.Task)]
[FlowNode("Success", "Failure")]
public class StartDebtItemRunActivity : TammaOutcomeActivity
{
    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "The item JSON for the run (TechDebtTriage.ItemJson)")]
    public Input<string> DebtItemJson { get; set; } = default!;

    [Input(Description = "Tenant id")]
    public Input<string> TenantId { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = default!;

    [Output(Description = "The started run's instance id; empty when it did not start")]
    public Output<string> InstanceId { get; set; } = default!;

    [Output(Description = "Why the run did not start; empty when it started")]
    public Output<string> FailureReason { get; set; } = default!;

    [JsonConstructor]
    public StartDebtItemRunActivity() { }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        Logger ??= context.GetService<ILogger<StartDebtItemRunActivity>>();
        var number = IssueNumber.GetOrDefault(context);
        try
        {
            var starter = context.GetService<IDebtItemRunStarter>()
                ?? new DispatchDebtItemRunStarter(
                    context.GetRequiredService<IWorkflowDispatcher>(),
                    context.GetRequiredService<IWorkflowDefinitionService>());
            var instanceId = await starter.StartAsync(
                Repository.GetOrDefault(context) ?? "", DebtItemJson.GetOrDefault(context) ?? "",
                TenantId.GetOrDefault(context) ?? "", number, context.CancellationToken);
            InstanceId.Set(context, instanceId);
            FailureReason.Set(context, "");
            await context.CompleteActivityWithOutcomesAsync("Success");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogError(ex, "The triage run for issue #{Issue} did not start", number);
            InstanceId.Set(context, "");
            FailureReason.Set(context, $"the triage run did not start: {ex.Message}");
            await context.CompleteActivityWithOutcomesAsync("Failure");
        }
    }
}
