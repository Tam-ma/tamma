using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Db;

namespace Tamma.Activities.Db;

/// <summary>
/// Emits one <c>DB.*</c> event of the <c>db</c> flow through the engine event
/// drain. The repository and issue go in the tags; counts, ids and the detail in <c>Data</c> (never rows, statements or secrets).
/// </summary>
[Activity("Tamma.Db", "Emit Db Event", "Emit a DB.* audit event", Kind = ActivityKind.Task)]
public class EmitDbEventActivity : Activity
{
    [Input(Description = "Event type (DbEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Issue number, 0 for none")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Pull request number, 0 for none")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Event data as a JSON object (counts, mode, outcome, detail)")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitDbEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = Build(
            EventType.GetOrDefault(context) ?? DbEvents.Completed,
            Repository.GetOrDefault(context), TenantId.GetOrDefault(context),
            IssueNumber.GetOrDefault(context), PrNumber.GetOrDefault(context), DataJson.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, context.GetService<ILogger<EmitDbEventActivity>>(), evt);
        await context.CompleteActivityAsync();
    }

    public const int MaxDetailChars = 4000;

    /// <summary>Pure mapping to the engine event (exposed for tests).</summary>
    public static TammaEvent Build(string type, string? repository, string? tenantId, int issueNumber, int prNumber, string? dataJson)
    {
        var tags = new Dictionary<string, object?> { ["flow"] = "db" };
        if (!string.IsNullOrWhiteSpace(repository)) tags["repository"] = repository;
        if (Guid.TryParse(tenantId, out var tid) && tid != Guid.Empty) tags["tenantId"] = tid.ToString("D");
        if (issueNumber > 0)
        {
            tags["issueId"] = issueNumber.ToString(CultureInfo.InvariantCulture);
            tags["issueNumber"] = issueNumber.ToString(CultureInfo.InvariantCulture);
        }
        if (prNumber > 0) tags["prId"] = prNumber.ToString(CultureInfo.InvariantCulture);

        var data = ParseData(dataJson);
        if (data.TryGetValue("detail", out var d) && d is string detail && detail.Length > MaxDetailChars)
            data["detail"] = detail[..MaxDetailChars];

        return new TammaEvent
        {
            EventType = type,
            Status = IsError(type, data) ? "error" : "success",
            Tags = tags,
            Data = data,
        };
    }

    /// <summary>A failure event, or the completion event of a run that did not succeed.</summary>
    public static bool IsError(string type, IReadOnlyDictionary<string, object?> data)
        => DbEvents.IsFailure(type)
           || (type == DbEvents.Completed && DbOutcome.IsFailure(data.TryGetValue("outcome", out var o) ? o as string : null));

    private static Dictionary<string, object?> ParseData(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new();
            var data = new Dictionary<string, object?>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                data[p.Name] = p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Number => p.Value.TryGetInt64(out var n) ? n : p.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => p.Value.GetRawText(),
                };
            }
            return data;
        }
        catch (JsonException)
        {
            return new();
        }
    }
}
