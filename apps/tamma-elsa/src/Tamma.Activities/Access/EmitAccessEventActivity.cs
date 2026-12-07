using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Access;
using Tamma.Core.Debugging;

namespace Tamma.Activities.Access;

/// <summary>
/// Emits a DCB event of the <c>server-access</c> and <c>user-data-access</c> workflows
/// (<see cref="ServerAccessEvents"/>, <see cref="UserDataAccessEvents"/>,
/// <see cref="AccessEvents"/>). The event goes to the workflow's <c>tamma:events</c> list and
/// the engine event drain persists it to the tenant's <c>domain_events</c>. Tags: issueId,
/// issueNumber, repository, environment, requestId, tenantId. The data holds the mode,
/// duration, outcomes and counts only: never hosts' output, scopes, queries, rows or secrets.
/// </summary>
[Activity("Tamma.Access", "Emit Access Event", "Emit a server-access / user-data-access DCB event", Kind = ActivityKind.Task)]
public class EmitAccessEventActivity : Activity
{
    private readonly ILogger<EmitAccessEventActivity>? _logger;

    [Input(Description = "Event type")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Issue number (0 when the request has no issue)")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Environment (local, dev, qa, staging, prod)")]
    public Input<string> Environment { get; set; } = new(DebugEnvironment.Prod);

    [Input(Description = "Access request id")]
    public Input<string> RequestId { get; set; } = new("");

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as JSON")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitAccessEventActivity() { }

    public EmitAccessEventActivity(ILogger<EmitAccessEventActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? ServerAccessEvents.Failed,
            IssueNumber.GetOrDefault(context),
            Repository.GetOrDefault(context) ?? "",
            Environment.GetOrDefault(context),
            RequestId.GetOrDefault(context) ?? "",
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            ParseData(DataJson.GetOrDefault(context)));
        TammaEventEmitter.Emit(context, this, _logger, evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Map the inputs onto a <see cref="TammaEvent"/>. Pure.</summary>
    public static TammaEvent BuildTammaEvent(
        string type, int issueNumber, string repository, string? environment, string requestId, Guid? tenantId,
        IReadOnlyDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?>
        {
            ["issueId"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["issueNumber"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["repository"] = repository,
            ["environment"] = DebugEnvironment.Normalize(environment),
            ["requestId"] = requestId,
        };
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = AccessEvents.IsFailure(type) ? "error" : "success",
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
