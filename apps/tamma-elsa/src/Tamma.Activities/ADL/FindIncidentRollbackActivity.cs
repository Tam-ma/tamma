using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Core.Deploy;
using Tamma.Core.Incidents;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 41-22 — looks in the deploy history for a rollback this incident already asked for, in
/// any state (<c>DEPLOY.ROLLBACK.*</c> carrying the incident's correlation id), so a re-entered
/// <c>incident-response</c> run never asks for a second one: it would go one release further
/// back. <see cref="State"/> says where the earlier one is (<see cref="IncidentResponse.EarlierRollback"/>).
///
/// <para>A history that cannot be read, or one cut short before any such event, is
/// <see cref="OutcomeQueryFailed"/>: the caller must not ask for a rollback then.</para>
/// </summary>
[Activity("Tamma.ADL", "Find Incident Rollback",
    "Check the deploy history for a rollback this incident already asked for", Kind = ActivityKind.Task)]
[FlowNode(OutcomeDone)]
public class FindIncidentRollbackActivity : Activity
{
    public const string OutcomeDone = "Done";

    public const string OutcomeFound = "found";
    public const string OutcomeNotFound = "not_found";
    public const string OutcomeQueryFailed = "query_failed";

    private readonly ILogger<FindIncidentRollbackActivity>? _logger;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Verified tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "The correlation id this incident's rollback carries")]
    public Input<string> CorrelationId { get; set; } = default!;

    [Output(Description = "True when a rollback for this incident is in the history, in any state")]
    public Output<bool> Found { get; set; } = default!;

    [Output(Description = "found | not_found | query_failed")]
    public Output<string> Outcome { get; set; } = default!;

    [Output(Description = "none | rolled_back | pending | refused | failed")]
    public Output<string> State { get; set; } = default!;

    [JsonConstructor]
    public FindIncidentRollbackActivity() { }

    public FindIncidentRollbackActivity(ILogger<FindIncidentRollbackActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var (outcome, state) = await FindAsync(
            context.GetService<IDeployHistoryReader>(),
            DeployEvents.ParseTenantId(TenantId.GetOrDefault(context)),
            Repository.GetOrDefault(context) ?? "",
            CorrelationId.GetOrDefault(context) ?? "",
            context.CancellationToken).ConfigureAwait(false);

        context.Set(Found, outcome == OutcomeFound);
        context.Set(Outcome, outcome);
        context.Set(State, state);
        if (outcome == OutcomeQueryFailed)
            _logger?.LogWarning("Could not read the deploy history to check for an earlier incident rollback");
        await context.CompleteActivityWithOutcomesAsync(OutcomeDone);
    }

    public static async Task<(string Outcome, string State)> FindAsync(
        IDeployHistoryReader? reader, Guid? tenantId, string repository, string correlationId, CancellationToken ct)
    {
        var failed = (OutcomeQueryFailed, IncidentResponse.EarlierRollbackState.None);
        if (reader is null || string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(correlationId))
            return failed;
        try
        {
            var history = await reader.ReadRollbackEventsAsync(tenantId, repository.Trim(), ct).ConfigureAwait(false);
            var state = IncidentResponse.EarlierRollback(history.Window, correlationId);
            if (state != IncidentResponse.EarlierRollbackState.None)
                return (OutcomeFound, state);
            // Nothing in the window, but the read stopped early: an older request may exist.
            return history.IsComplete ? (OutcomeNotFound, state) : failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return failed;
        }
    }
}
