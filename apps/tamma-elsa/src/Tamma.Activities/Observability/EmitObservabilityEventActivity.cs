using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Observability;

namespace Tamma.Activities.Observability;

/// <summary>
/// Emits a <c>LOG.*</c> or <c>OBS.*</c> DCB event for the <c>add-logging</c> and
/// <c>prod-logging-setup</c> workflows. The event goes to the workflow's <c>tamma:events</c>
/// list and the engine event drain persists it to the tenant's <c>domain_events</c>.
/// Tags: flow, issueId, issueNumber, prNumber, repository, tenantId.
/// </summary>
[Activity("Tamma.Observability", "Emit Observability Event", "Emit a LOG.* or OBS.* DCB event for the audit trail", Kind = ActivityKind.Task)]
public class EmitObservabilityEventActivity : Activity
{
    private readonly ILogger<EmitObservabilityEventActivity>? _logger;

    [Input(Description = "Event type (LOG.* or OBS.*)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Workflow definition id (add-logging | prod-logging-setup)")]
    public Input<string> Flow { get; set; } = default!;

    [Input(Description = "Tracking issue number")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as JSON")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitObservabilityEventActivity() { }

    public EmitObservabilityEventActivity(ILogger<EmitObservabilityEventActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? ObservabilityEvents.SignalFailed,
            Flow.GetOrDefault(context) ?? "",
            IssueNumber.GetOrDefault(context),
            PrNumber.GetOrDefault(context),
            Repository.GetOrDefault(context) ?? "",
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            Tamma.Activities.Docs.EmitDocsEventActivity.ParseData(DataJson.GetOrDefault(context)));
        TammaEventEmitter.Emit(context, this, _logger, evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Map the inputs onto a <see cref="TammaEvent"/>. Pure.</summary>
    public static TammaEvent BuildTammaEvent(
        string type, string flow, int issueNumber, int prNumber, string repository, Guid? tenantId,
        IReadOnlyDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?>
        {
            ["flow"] = flow,
            ["repository"] = repository,
        };
        if (issueNumber > 0)
        {
            tags["issueId"] = issueNumber.ToString();
            tags["issueNumber"] = issueNumber.ToString();
        }
        if (prNumber > 0) tags["prNumber"] = prNumber.ToString();
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = ObservabilityEvents.IsFailure(type) ? "error" : "success",
            Tags = tags,
            Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data),
        };
    }
}
