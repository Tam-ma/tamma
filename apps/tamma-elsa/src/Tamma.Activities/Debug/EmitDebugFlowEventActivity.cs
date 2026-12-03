using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Debugging;

namespace Tamma.Activities.Debug;

/// <summary>
/// Emits a DCB event of the <c>debug-by-environment</c> and <c>debug-without-data</c>
/// workflows (<see cref="DebugFlowEvents"/>). The event goes to the workflow's
/// <c>tamma:events</c> list and the engine event drain persists it to the tenant's
/// <c>domain_events</c>. Tags: issueId, issueNumber, repository, environment, tenantId.
/// The data holds outcomes, counts and issue numbers only, never evidence.
/// </summary>
[Activity("Tamma.Debug", "Emit Debug Flow Event", "Emit a debug-by-environment / debug-without-data DCB event", Kind = ActivityKind.Task)]
public class EmitDebugFlowEventActivity : Activity
{
    private readonly ILogger<EmitDebugFlowEventActivity>? _logger;

    [Input(Description = "Event type (DebugFlowEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Environment (local, dev, qa, staging, prod)")]
    public Input<string> Environment { get; set; } = new(DebugEnvironment.Prod);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as JSON")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitDebugFlowEventActivity() { }

    public EmitDebugFlowEventActivity(ILogger<EmitDebugFlowEventActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? DebugFlowEvents.ReproFailed,
            IssueNumber.GetOrDefault(context),
            Repository.GetOrDefault(context) ?? "",
            Environment.GetOrDefault(context),
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            ParseData(DataJson.GetOrDefault(context)));
        TammaEventEmitter.Emit(context, this, _logger, evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Map the inputs onto a <see cref="TammaEvent"/>. Pure.</summary>
    public static TammaEvent BuildTammaEvent(
        string type, int issueNumber, string repository, string? environment, Guid? tenantId,
        IReadOnlyDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?>
        {
            ["issueId"] = issueNumber.ToString(),
            ["issueNumber"] = issueNumber.ToString(),
            ["repository"] = repository,
            ["environment"] = DebugEnvironment.Normalize(environment),
        };
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = DebugFlowEvents.IsFailure(type) ? "error" : "success",
            Tags = tags,
            Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data),
        };
    }

    /// <summary>The JSON data payload as a dictionary; null when empty or malformed.</summary>
    public static IReadOnlyDictionary<string, object?>? ParseData(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
