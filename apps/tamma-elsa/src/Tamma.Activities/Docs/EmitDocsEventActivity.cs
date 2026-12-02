using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Docs;

namespace Tamma.Activities.Docs;

/// <summary>
/// Emits a <c>DOCS.*</c> DCB event for the <c>docs-task</c> workflow. The event goes to the
/// workflow's <c>tamma:events</c> list and the engine event drain persists it to the
/// tenant's <c>domain_events</c>. Tags: issueId, issueNumber, prNumber, repository, tenantId.
/// </summary>
[Activity("Tamma.Docs", "Emit Docs Event", "Emit a DOCS.* DCB event for the audit trail", Kind = ActivityKind.Task)]
public class EmitDocsEventActivity : Activity
{
    private readonly ILogger<EmitDocsEventActivity>? _logger;

    [Input(Description = "Event type (DOCS.*)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = default!;

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as JSON")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitDocsEventActivity() { }

    public EmitDocsEventActivity(ILogger<EmitDocsEventActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var type = EventType.GetOrDefault(context) ?? DocsEvents.ReviewFailed;
        var evt = BuildTammaEvent(
            type,
            IssueNumber.GetOrDefault(context),
            PrNumber.GetOrDefault(context),
            Repository.GetOrDefault(context) ?? "",
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            ParseData(DataJson.GetOrDefault(context)));
        TammaEventEmitter.Emit(context, this, _logger, evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Map the inputs onto a <see cref="TammaEvent"/>. Pure.</summary>
    public static TammaEvent BuildTammaEvent(
        string type, int issueNumber, int prNumber, string repository, Guid? tenantId,
        IReadOnlyDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?>
        {
            ["issueId"] = issueNumber.ToString(),
            ["issueNumber"] = issueNumber.ToString(),
            ["repository"] = repository,
        };
        if (prNumber > 0) tags["prNumber"] = prNumber.ToString();
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = DocsEvents.IsFailure(type) ? "error" : "success",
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
