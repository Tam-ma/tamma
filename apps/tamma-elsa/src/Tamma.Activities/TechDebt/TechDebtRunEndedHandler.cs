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
/// <para>The run's identity comes from the inputs it was started with; its variables are gone
/// once it has finished. Like <see cref="ADL.CycleEndedNotificationHandler"/>, the events go out
/// through the event drain, because the workflow pipeline's drain has already run. Registered by
/// <see cref="EventPersistencePipelineExtensions.UseTammaEventPersistence"/>.</para>
/// </summary>
public sealed class TechDebtRunEndedHandler(ILogger<TechDebtRunEndedHandler> logger, IServiceScopeFactory scopes)
    : INotificationHandler<WorkflowFinished>
{
    public const string ItemDefinitionId = "tech-debt-item-triage";
    public const string SweepDefinitionId = TechDebtTriage.SweepDefinitionId;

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

    public async Task HandleAsync(WorkflowFinished notification, CancellationToken cancellationToken)
    {
        var state = notification.WorkflowState;
        var definitionId = notification.Workflow.Identity.DefinitionId;
        var outcome = BadEnd(definitionId, state.Status, state.SubStatus);
        if (outcome is null) return;

        var context = notification.WorkflowExecutionContext;
        var input = context.Input ?? new Dictionary<string, object>();
        var repository = Text(input, "repository")?.Trim() ?? "";
        var tenantText = Text(input, "tenantId")?.Trim() ?? "";
        Guid? tenant = Guid.TryParse(tenantText, out var t) ? t : null;
        var reason = $"the {definitionId} run {outcome}"
                     + (state.Incidents.FirstOrDefault()?.Message is { Length: > 0 } m ? $": {m}" : "");

        TammaEvent evt;
        if (definitionId == ItemDefinitionId)
        {
            var number = ReadNumber(Text(input, "debtItemJson"));
            var labelsCleared = number > 0 && repository.Length > 0
                && await ClearMarkAsync(repository, number, tenantText, cancellationToken).ConfigureAwait(false);
            evt = EmitTechDebtEventActivity.BuildTammaEvent(TechDebtTriage.Events.ItemFailed, repository, tenant, number,
                new Dictionary<string, object?>
                {
                    ["outcome"] = outcome,
                    ["reason"] = reason,
                    ["labels"] = new[] { TriageLabels.Error },
                    ["labelsRequested"] = labelsCleared,
                });
        }
        else
        {
            evt = EmitTechDebtEventActivity.BuildTammaEvent(TechDebtTriage.Events.SweepFailed, repository, tenant, 0,
                new Dictionary<string, object?> { ["outcome"] = outcome, ["reason"] = reason });
        }

        evt.Timestamp = DateTime.UtcNow;
        evt.ActivityName = nameof(TechDebtRunEndedHandler);
        evt.WorkflowInstanceId = context.Id;
        var props = context.TransientProperties;
        if (!props.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> list)
        {
            list = new List<TammaEvent>();
            props[EventDrain.EventsKey] = list;
        }
        list.Add(evt);
        await EventPersistenceMiddleware.DrainAsync(context, tenant).ConfigureAwait(false);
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
