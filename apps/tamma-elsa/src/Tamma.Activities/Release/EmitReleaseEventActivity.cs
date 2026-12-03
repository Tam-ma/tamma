using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Release;

namespace Tamma.Activities.Release;

/// <summary>
/// Emits a <c>RELEASE.*</c> DCB event through the engine event drain. Tags carry the
/// repository and, once known, the version.
/// </summary>
[Activity("Tamma.Release", "Emit Release Event",
    "Emit a RELEASE.* DCB event for the release audit trail",
    Kind = ActivityKind.Task)]
public class EmitReleaseEventActivity : Activity
{
    [Input(Description = "Event type, e.g. RELEASE.STARTED")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Release version, e.g. 1.4.0 (empty before it is planned)")]
    public Input<string?> Version { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as a dictionary")]
    public Input<IDictionary<string, object?>?> Data { get; set; } = new((IDictionary<string, object?>?)null);

    [JsonConstructor]
    public EmitReleaseEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<EmitReleaseEventActivity>>();
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? ReleaseEvents.Failed,
            Repository.GetOrDefault(context) ?? "",
            Version.GetOrDefault(context),
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            Data.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, logger, evt);
        await context.CompleteActivityAsync();
    }

    public static TammaEvent BuildTammaEvent(
        string type, string repository, string? version, Guid? tenantId, IDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?> { ["repository"] = repository };
        if (!string.IsNullOrWhiteSpace(version)) tags["version"] = version;
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");
        return new TammaEvent
        {
            EventType = type,
            Status = ReleaseEvents.IsFailureEvent(type) ? "error" : "success",
            Tags = tags,
            Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data),
        };
    }
}
