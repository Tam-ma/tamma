using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.TechDebt;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — emits a <c>TECH_DEBT.SWEEP.*</c> DCB event through the engine event drain.
/// Tags carry the repository, the tenant and, for item events, the issue number.
/// </summary>
[Activity("Tamma.TechDebt", "Emit Tech-Debt Event",
    "Emit a TECH_DEBT.SWEEP.* DCB event for the tech-debt sweep audit trail",
    Kind = ActivityKind.Task)]
public class EmitTechDebtEventActivity : Activity
{
    [Input(Description = "Event type, e.g. TECH_DEBT.SWEEP.STARTED")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Issue number for item events; 0 for sweep events")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Event data as a dictionary")]
    public Input<IDictionary<string, object?>?> Data { get; set; } = new((IDictionary<string, object?>?)null);

    [JsonConstructor]
    public EmitTechDebtEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<EmitTechDebtEventActivity>>();
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? TechDebtTriage.Events.SweepFailed,
            Repository.GetOrDefault(context) ?? "",
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            IssueNumber.GetOrDefault(context),
            Data.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, logger, evt);
        await context.CompleteActivityAsync();
    }

    public static TammaEvent BuildTammaEvent(
        string type, string repository, Guid? tenantId, int issueNumber, IDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?> { ["repository"] = repository };
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");
        if (issueNumber > 0) tags["issueNumber"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new TammaEvent
        {
            EventType = type,
            Status = TechDebtTriage.Events.IsFailureEvent(type) ? "error" : "success",
            Tags = tags,
            Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data),
        };
    }
}
