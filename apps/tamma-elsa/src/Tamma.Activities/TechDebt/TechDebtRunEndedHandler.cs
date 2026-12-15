using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Notifications;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Documents.Types;
using Tamma.Core.TechDebt;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — cleans up after a tech-debt run that ended badly (faulted or cancelled), which
/// never reaches its own label write or terminal event:
///
/// <list type="bullet">
/// <item><c>tech-debt-item-triage</c>: removes <c>tamma:triaging</c> and adds <c>tamma:error</c>
/// (through <c>update-issue-status</c>), and writes <c>TECH_DEBT.SWEEP.ITEM_FAILED</c>. Without
/// this the mark would hide the issue from both sweeps for good.</item>
/// <item><c>tech-debt-triage</c>: writes <c>TECH_DEBT.SWEEP.FAILED</c>. Marks it left behind are
/// picked up by the next sweep (a mark with no active run is triaged again).</item>
/// </list>
///
/// <para>The run's identity comes from its saved properties (<see cref="MarkingRunHold"/>): Elsa
/// keeps no undeclared inputs once a run has suspended, so the inputs are read only as a fallback.
/// A run whose labels were already written (<see cref="MarkingRunHold.LabelsWrittenKey"/>) keeps
/// them. A fault arrives as <see cref="WorkflowFinished"/>. A cancel from outside the run does not:
/// Elsa 3.5 sends only <c>WorkflowCancelled</c>, which carries the run's id and nothing else, so
/// <see cref="TechDebtRunCancelledMiddleware"/> records it from the cancel itself, which runs
/// through the workflow pipeline with the whole run loaded. Each run is recorded once: the event id is fixed by
/// the run, and a run already handled in this process is skipped. Like
/// <see cref="ADL.CycleEndedNotificationHandler"/>, the events go out through the event drain,
/// because the workflow pipeline's drain has already run. Registered by
/// <see cref="EventPersistencePipelineExtensions.UseTammaEventPersistence"/>.</para>
/// </summary>
public sealed class TechDebtRunEndedHandler(ILogger<TechDebtRunEndedHandler> logger, IServiceScopeFactory scopes)
    : INotificationHandler<WorkflowFinished>
{
    public const string ItemDefinitionId = "tech-debt-item-triage";
    public const string SweepDefinitionId = TechDebtTriage.SweepDefinitionId;

    private static readonly TimeSpan HandledMemory = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Handled = new();

    /// <summary><c>faulted</c> or <c>cancelled</c> for a tech-debt run that ended badly; null otherwise.</summary>
    public static string? BadEnd(string? definitionId, WorkflowStatus status, WorkflowSubStatus subStatus)
    {
        if (definitionId is not (ItemDefinitionId or SweepDefinitionId) || status != WorkflowStatus.Finished) return null;
        return subStatus switch
        {
            WorkflowSubStatus.Faulted => "faulted",
            WorkflowSubStatus.Cancelled => "cancelled",
            _ => null,
        };
    }

    public Task HandleAsync(WorkflowFinished notification, CancellationToken cancellationToken)
    {
        var state = notification.WorkflowState;
        var outcome = BadEnd(notification.Workflow.Identity.DefinitionId, state.Status, state.SubStatus);
        return outcome is null ? Task.CompletedTask : RecordAsync(notification.WorkflowExecutionContext, outcome, cancellationToken);
    }

    internal async Task RecordAsync(WorkflowExecutionContext context, string outcome, CancellationToken cancellationToken)
    {
        if (!FirstTime(context.Id)) return;
        var definitionId = context.Workflow.Identity.DefinitionId;
        var input = context.Input ?? new Dictionary<string, object>();
        var props = context.Properties;
        var reason = $"the {definitionId} run {outcome}"
                     + (context.Incidents.FirstOrDefault()?.Message is { Length: > 0 } m ? $": {m}" : "");

        TammaEvent evt;
        Guid? tenant;
        if (definitionId == ItemDefinitionId)
        {
            var (repository, tenantText, number) = MarkingRunHold.TryRead(props, out var r, out var tn, out var n)
                ? (r, tn, n)
                : (Text(input, "repository")?.Trim() ?? "", Text(input, "tenantId")?.Trim() ?? "", ReadNumber(Text(input, "debtItemJson")));
            tenant = Guid.TryParse(tenantText, out var t) ? t : null;
            var labelsWritten = MarkingRunHold.LabelsWritten(props);
            var labelsCleared = !labelsWritten && number > 0 && repository.Length > 0
                && await ClearMarkAsync(repository, number, tenantText, cancellationToken).ConfigureAwait(false);
            evt = EmitTechDebtEventActivity.BuildTammaEvent(TechDebtTriage.Events.ItemFailed, repository, tenant, number,
                new Dictionary<string, object?>
                {
                    ["outcome"] = outcome,
                    ["reason"] = reason,
                    ["labels"] = labelsWritten ? Array.Empty<string>() : new[] { TriageLabels.Error },
                    ["labelsRequested"] = labelsCleared,
                    ["labelsAlreadyWritten"] = labelsWritten,
                });
        }
        else
        {
            var (repository, tenantText) = MarkingRunHold.TryReadSweep(props, out var r, out var tn)
                ? (r, tn)
                : (Text(input, "repository")?.Trim() ?? "", Text(input, "tenantId")?.Trim() ?? "");
            tenant = Guid.TryParse(tenantText, out var t) ? t : null;
            evt = EmitTechDebtEventActivity.BuildTammaEvent(TechDebtTriage.Events.SweepFailed, repository, tenant, 0,
                new Dictionary<string, object?> { ["outcome"] = outcome, ["reason"] = reason });
        }

        evt.Id = EventId(evt.EventType, tenant, context.Id);
        evt.Timestamp = DateTime.UtcNow;
        evt.ActivityName = nameof(TechDebtRunEndedHandler);
        evt.WorkflowInstanceId = context.Id;
        var transient = context.TransientProperties;
        if (!transient.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> list)
        {
            list = new List<TammaEvent>();
            transient[EventDrain.EventsKey] = list;
        }
        list.Add(evt);
        await EventPersistenceMiddleware.DrainAsync(context, tenant).ConfigureAwait(false);
    }

    /// <summary>One event id per (type, tenant, run), so two writers of the same end write one row.</summary>
    internal static Guid EventId(string type, Guid? tenantId, string workflowInstanceId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{type}|{tenantId?.ToString("D") ?? "platform"}|{workflowInstanceId}"));
        var g = new byte[16];
        Array.Copy(bytes, g, 16);
        g[7] = (byte)((g[7] & 0x0F) | 0x50);
        g[8] = (byte)((g[8] & 0x3F) | 0x80);
        return new Guid(g);
    }

    private static bool FirstTime(string instanceId)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var old in Handled.Where(kv => now - kv.Value > HandledMemory).Select(kv => kv.Key).ToList())
            Handled.TryRemove(old, out _);
        return Handled.TryAdd(instanceId, now);
    }

    /// <summary>Start <c>update-issue-status</c>: remove the mark, add <c>tamma:error</c>. True when it was started.</summary>
    private async Task<bool> ClearMarkAsync(string repository, int number, string tenantId, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var definitions = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionService>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkflowDispatcher>();
            var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(definitions, "update-issue-status", ct).ConfigureAwait(false);
            var response = await dispatcher.DispatchAsync(new DispatchWorkflowDefinitionRequest(versionId)
            {
                Input = new Dictionary<string, object>
                {
                    ["repository"] = repository,
                    ["issueNumber"] = number,
                    ["message"] = TechDebtTriage.Message(DebtItemOutcome.RunFailed, new[] { TriageLabels.Error }),
                    ["tenantId"] = tenantId,
                    ["addLabels"] = new[] { TriageLabels.Error },
                    ["removeLabels"] = new[] { TriageLabels.Triaging },
                },
            }, default).ConfigureAwait(false);
            return response is not { Succeeded: false };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The next sweep still finds the mark with no active run and triages the issue again.
            logger.LogError(ex, "Could not clear tamma:triaging on {Repo}#{Issue} after its triage run ended badly", repository, number);
            return false;
        }
    }

    private static int ReadNumber(string? itemJson)
    {
        if (string.IsNullOrWhiteSpace(itemJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(itemJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("number", out var n)
                   && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) && v > 0 ? v : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static string? Text(IDictionary<string, object> input, string key)
        => input.TryGetValue(key, out var v) ? v switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => v.ToString(),
        } : null;
}

/// <summary>
/// Story 41-11 — records a tech-debt run cancelled from outside (the cancel runs through the
/// workflow pipeline; Elsa sends no <see cref="WorkflowFinished"/> for it).
/// </summary>
public static class TechDebtRunCancelledMiddleware
{
    public static Func<Elsa.Workflows.Pipelines.WorkflowExecution.WorkflowMiddlewareDelegate, Elsa.Workflows.Pipelines.WorkflowExecution.WorkflowMiddlewareDelegate> Create() =>
        next => async context =>
        {
            await next(context).ConfigureAwait(false);
            if (context.SubStatus != WorkflowSubStatus.Cancelled
                || context.Workflow.Identity.DefinitionId is not (TechDebtRunEndedHandler.ItemDefinitionId or TechDebtRunEndedHandler.SweepDefinitionId))
                return;
            // Never let the record break the cancel: Elsa saves the cancelled state only after this returns.
            try
            {
                var handler = ActivatorUtilities.CreateInstance<TechDebtRunEndedHandler>(context.ServiceProvider);
                await handler.RecordAsync(context, "cancelled", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                context.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(TechDebtRunCancelledMiddleware))
                    .LogError(ex, "Could not record the cancel of tech-debt run {Id}; the next sweep finds its mark with no active run", context.Id);
            }
        };
}
