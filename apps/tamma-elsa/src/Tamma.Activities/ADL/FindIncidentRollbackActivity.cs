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
/// Story 41-22 — looks in the deploy history for a successful rollback carrying this incident's
/// correlation id, so a re-entered <c>incident-response</c> run does not ask for a second
/// rollback (which would go one release further back). A history that cannot be read is
/// <see cref="OutcomeQueryFailed"/>: the run then asks again, and a person still approves.
/// </summary>
[Activity("Tamma.ADL", "Find Incident Rollback",
    "Check the deploy history for a rollback this incident already did", Kind = ActivityKind.Task)]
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

    [Output(Description = "True when a successful rollback for this incident is in the history")]
    public Output<bool> Found { get; set; } = default!;

    [Output(Description = "found | not_found | query_failed")]
    public Output<string> Outcome { get; set; } = default!;

    [JsonConstructor]
    public FindIncidentRollbackActivity() { }

    public FindIncidentRollbackActivity(ILogger<FindIncidentRollbackActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var outcome = await FindAsync(
            context.GetService<IDeployHistoryReader>(),
            DeployEvents.ParseTenantId(TenantId.GetOrDefault(context)),
            Repository.GetOrDefault(context) ?? "",
            CorrelationId.GetOrDefault(context) ?? "",
            context.CancellationToken).ConfigureAwait(false);

        context.Set(Found, outcome == OutcomeFound);
        context.Set(Outcome, outcome);
        if (outcome == OutcomeQueryFailed)
            _logger?.LogWarning("Could not read the deploy history to check for an earlier incident rollback");
        await context.CompleteActivityWithOutcomesAsync(OutcomeDone);
    }

    public static async Task<string> FindAsync(
        IDeployHistoryReader? reader, Guid? tenantId, string repository, string correlationId, CancellationToken ct)
    {
        if (reader is null || string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(correlationId))
            return OutcomeQueryFailed;
        try
        {
            var history = await reader.ReadAsync(tenantId, repository.Trim(), ct).ConfigureAwait(false);
            return IncidentResponse.HasRolledBack(history, correlationId) ? OutcomeFound : OutcomeNotFound;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return OutcomeQueryFailed;
        }
    }
}
