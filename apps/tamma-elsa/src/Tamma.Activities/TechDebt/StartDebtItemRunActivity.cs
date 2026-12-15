using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.TechDebt;

/// <summary>Starts one <c>tech-debt-item-triage</c> run without waiting for it; returns its instance id.</summary>
public interface IDebtItemRunStarter
{
    Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct);
}

/// <summary>
/// <see cref="IDebtItemRunStarter"/> over Elsa (the published definition). The run is saved first,
/// named for its tenant, repository and issue and holding its issue
/// (<see cref="MarkingRunHold"/>), and only then dispatched. So from the moment the start returns,
/// the sweep's stale-mark check sees the issue as held, even before the run has executed. If the
/// dispatch fails, the saved run is deleted again, so a run that was never handed out holds nothing.
/// <para>
/// The delete is safe because Tamma registers Elsa's in-process dispatcher (behind
/// <c>CorrelationPropagatingWorkflowDispatcher</c>): a dispatch that throws or is rejected has not
/// queued the run, so nothing will run the deleted instance. A dispatcher that hands work to an
/// external queue could fail after the message was sent; with one, this delete would have to become
/// a check that the run never started.
/// </para>
/// </summary>
public sealed class DispatchDebtItemRunStarter(
    IWorkflowDispatcher dispatcher, IWorkflowDefinitionService definitions, IWorkflowRuntime runtime, IWorkflowInstanceManager instances,
    ILogger? logger = null)
    : IDebtItemRunStarter
{
    public const string ItemDefinitionId = "tech-debt-item-triage";

    public async Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct)
    {
        var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(definitions, ItemDefinitionId, ct).ConfigureAwait(false);
        var instanceId = Guid.NewGuid().ToString();
        var client = await runtime.CreateClientAsync(instanceId, ct).ConfigureAwait(false);
        await client.CreateInstanceAsync(new CreateWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionVersionId(versionId),
            Name = MarkingRunHold.RunName(tenantId, repository, issueNumber),
            Input = new Dictionary<string, object>
            {
                ["repository"] = repository,
                ["debtItemJson"] = debtItemJson,
                ["tenantId"] = tenantId,
            },
            Properties = new Dictionary<string, object>
            {
                [MarkingRunHold.PropertyKey] = MarkingRunHold.Hold(tenantId, repository, issueNumber),
            },
        }, ct).ConfigureAwait(false);
        try
        {
            var response = await dispatcher.DispatchAsync(new DispatchWorkflowInstanceRequest(instanceId), default).ConfigureAwait(false);
            if (response is { Succeeded: false })
                throw new InvalidOperationException(response.Fault?.Message ?? "the dispatcher rejected the request");
        }
        catch (Exception dispatchError)
        {
            // Logged first, so a delete that also fails cannot hide why the start failed.
            logger?.LogError(dispatchError, "Triage run {InstanceId} for issue #{Issue} could not be dispatched; deleting it", instanceId, issueNumber);
            try
            {
                // Not cancellable: the run must not outlive a failed start.
                await instances.DeleteAsync(new WorkflowInstanceFilter { Id = instanceId }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception deleteError)
            {
                logger?.LogError(deleteError, "Triage run {InstanceId} for issue #{Issue} could not be deleted after its dispatch failed; it holds its issue until it goes stale", instanceId, issueNumber);
            }
            throw;
        }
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
                    context.GetRequiredService<IWorkflowDefinitionService>(),
                    context.GetRequiredService<IWorkflowRuntime>(),
                    context.GetRequiredService<IWorkflowInstanceManager>(),
                    context.GetService<ILogger<DispatchDebtItemRunStarter>>());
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
