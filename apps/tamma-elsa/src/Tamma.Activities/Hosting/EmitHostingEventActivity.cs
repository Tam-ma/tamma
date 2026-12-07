using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Hosting;

namespace Tamma.Activities.Hosting;

/// <summary>
/// Emits a DCB event of the <c>hosting</c> workflow (<see cref="HostingEvents"/>). The event
/// goes to the workflow's <c>tamma:events</c> list and the engine event drain persists it to
/// the tenant's <c>domain_events</c>. Tags: issueId, issueNumber, repository, mode, tenantId.
/// The data holds environment names, outcomes, counts and issue and PR numbers only, never a
/// secret name or value.
/// </summary>
[Activity("Tamma.Hosting", "Emit Hosting Event", "Emit a hosting workflow DCB event", Kind = ActivityKind.Task)]
public class EmitHostingEventActivity : Activity
{
    private readonly ILogger<EmitHostingEventActivity>? _logger;

    [Input(Description = "Event type (HostingEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Issue number (0 when the run has no issue)")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Mode (setup or apply)")]
    public Input<string> Mode { get; set; } = new(HostingFlows.Mode.Setup);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as JSON")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitHostingEventActivity() { }

    public EmitHostingEventActivity(ILogger<EmitHostingEventActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? HostingEvents.Stopped,
            IssueNumber.GetOrDefault(context),
            Repository.GetOrDefault(context) ?? "",
            Mode.GetOrDefault(context),
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            ParseData(DataJson.GetOrDefault(context)));
        TammaEventEmitter.Emit(context, this, _logger, evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Map the inputs onto a <see cref="TammaEvent"/>. Pure.</summary>
    public static TammaEvent BuildTammaEvent(
        string type, int issueNumber, string repository, string? mode, Guid? tenantId,
        IReadOnlyDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?>
        {
            ["issueId"] = issueNumber.ToString(),
            ["issueNumber"] = issueNumber.ToString(),
            ["repository"] = repository,
            ["mode"] = HostingFlows.Mode.Normalize(mode) ?? HostingFlows.Mode.Setup,
        };
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = HostingEvents.IsFailure(type) ? "error" : "success",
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
