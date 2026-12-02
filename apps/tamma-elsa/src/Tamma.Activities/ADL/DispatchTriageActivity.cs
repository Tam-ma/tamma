using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Contracts;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// Dispatches the Issue Triage workflow with event emission.
/// Waits for completion so the ADL can re-select after triage.
/// </summary>
[Activity(
    "Tamma.ADL",
    "Dispatch Triage",
    "Dispatch issue triage workflow for untriaged issues",
    Kind = ActivityKind.Task
)]
public class DispatchTriageActivity : TammaAsyncActivity
{
    public override string? EventType => "ADL.TRIAGE.DISPATCH";

    private readonly IWorkflowDispatcher? _dispatcher;

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Number of untriaged issues")]
    public Input<int> UntriagedCount { get; set; } = new(0);

    [Output(Description = "scheduled | failed_to_start")]
    public Output<string?> DispatchStatus { get; set; } = default!;

    [Output(Description = "Stable key of the triage run (repository + the ADL tick that started it)")]
    public Output<string?> DispatchKey { get; set; } = default!;

    [Output(Description = "Dispatched triage workflow instance id")]
    public Output<string?> InstanceId { get; set; } = default!;

    private const string FailureKey = "adl:triage-dispatch:error";

    [JsonConstructor]
    public DispatchTriageActivity() { }

    public DispatchTriageActivity(
        ILogger<DispatchTriageActivity> logger,
        IWorkflowDispatcher dispatcher)
    {
        Logger = logger;
        _dispatcher = dispatcher;
    }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        // Context fallback: Elsa rehydrates a persisted definition through the
        // [JsonConstructor], on which path the DI-injected field is null.
        DispatchKey.Set(context, DetachedDispatch.TriageKey(Repository.Get(context), context.WorkflowExecutionContext.Id));

        var dispatcher = _dispatcher ?? context.GetService<IWorkflowDispatcher>();
        if (dispatcher == null)
        {
            Logger?.LogError("No IWorkflowDispatcher available; triage for {Repository} was not started", Repository.Get(context));
            FailedToStart(context, "no IWorkflowDispatcher available");
            return;
        }

        var input = new Dictionary<string, object>
        {
            ["repository"] = Repository.Get(context),
        };

        // FIRE & FORGET, and non-fatal by design. This activity sits upstream of the
        // orchestrator's cooldown → restart edge, so an exception here faults the
        // instance BEFORE it can dispatch its successor and the autonomous loop stops
        // permanently. Failing to triage one batch must cost one tick, never the loop.
        // The version-id resolve lives INSIDE the try for the same reason.
        try
        {
            // 2026-08-13 — the request ctor takes the VERSION id, not the definition
            // id (see PublishedWorkflowDispatch: every background dispatch failed
            // WorkflowGraphNotFound before this resolve step existed).
            var definitionVersionId = await Tamma.Activities.Core.PublishedWorkflowDispatch
                .ResolvePublishedVersionIdAsync(
                    context.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
                    "issue-triage");
            var instanceId = Guid.NewGuid().ToString();
            var request = new DispatchWorkflowDefinitionRequest(definitionVersionId)
            {
                Input = input,
                InstanceId = instanceId,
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
                "Dispatched issue-triage for {Count} untriaged issues",
                UntriagedCount.Get(context));
        }
        catch (Exception ex)
        {
            FailedToStart(context, ex.Message);
            Logger?.LogError(
                ex,
                "Failed to dispatch issue-triage for {Repository}; continuing so the ADL loop restarts",
                Repository.Get(context));
        }
    }

    public override Dictionary<string, object?> BuildStartData(ActivityExecutionContext context) => new()
    {
        ["repository"] = Repository.Get(context),
        ["untriagedCount"] = UntriagedCount.Get(context),
    };

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["repository"] = Repository.Get(context),
        ["dispatchStatus"] = this.GetOutput<string?>(context, nameof(DispatchStatus)),
        ["dispatchKey"] = this.GetOutput<string?>(context, nameof(DispatchKey)),
        ["instanceId"] = this.GetOutput<string?>(context, nameof(InstanceId)),
    };

    public override Dictionary<string, object?>? BuildTags(ActivityExecutionContext context) => new()
    {
        ["dispatchKey"] = this.GetOutput<string?>(context, nameof(DispatchKey)),
        ["childInstanceId"] = this.GetOutput<string?>(context, nameof(InstanceId)),
    };

    /// <summary>A triage run that did not start is reported as ADL.TRIAGE.DISPATCH.FAILED.</summary>
    public override string? GetSoftFailureReason(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.TransientProperties.TryGetValue($"{FailureKey}:{context.Activity.Id}", out var e) ? e?.ToString() : null;

    private void FailedToStart(ActivityExecutionContext context, string reason)
    {
        InstanceId.Set(context, (string?)null);
        DispatchStatus.Set(context, DetachedDispatch.StatusFailedToStart);
        context.WorkflowExecutionContext.TransientProperties[$"{FailureKey}:{context.Activity.Id}"] = $"triage failed to start: {reason}";
    }
}
