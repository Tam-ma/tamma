using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.ProjectSetup;

namespace Tamma.Activities.ProjectSetup;

/// <summary>
/// Emits one <c>PROJECT.*</c> event of the <c>project-setup</c> flow through the engine event
/// drain. The repository and pull request go in the tags; the template key, environment
/// names, counts and the detail in <c>Data</c> (never the conventions text).
/// </summary>
[Activity("Tamma.ProjectSetup", "Emit Project Setup Event", "Emit a PROJECT.* audit event", Kind = ActivityKind.Task)]
public class EmitProjectSetupEventActivity : Activity
{
    [Input(Description = "Event type (ProjectSetupEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Pull request number, 0 for none")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Event data as a JSON object")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitProjectSetupEventActivity() { }

    public const int MaxDetailChars = 4000;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = Build(EventType.GetOrDefault(context) ?? ProjectSetupEvents.Failed,
            Repository.GetOrDefault(context), TenantId.GetOrDefault(context), PrNumber.GetOrDefault(context), DataJson.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, context.GetService<ILogger<EmitProjectSetupEventActivity>>(), evt);
        await context.CompleteActivityAsync();
    }

    /// <summary>Pure mapping to the engine event (exposed for tests).</summary>
    public static TammaEvent Build(string type, string? repository, string? tenantId, int prNumber, string? dataJson)
    {
        var tags = new Dictionary<string, object?> { ["flow"] = "project-setup" };
        if (!string.IsNullOrWhiteSpace(repository)) tags["repository"] = repository;
        if (Guid.TryParse(tenantId, out var tid) && tid != Guid.Empty) tags["tenantId"] = tid.ToString("D");
        if (prNumber > 0) tags["prId"] = prNumber.ToString(CultureInfo.InvariantCulture);

        var data = ParseData(dataJson);
        // The conventions text never goes into an event.
        data.Remove("conventions");
        if (data.TryGetValue("detail", out var d) && d is string detail && detail.Length > MaxDetailChars)
            data["detail"] = detail[..MaxDetailChars];

        return new TammaEvent
        {
            EventType = type,
            Status = type == ProjectSetupEvents.Failed ? "error" : "success",
            Tags = tags,
            Data = data,
        };
    }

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
