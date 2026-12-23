using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// The loop's first gate, before it selects anything: while the operator stop switch
/// (<see cref="IAdlStopSwitch"/>) or the config's <c>limits.emergencyStop</c> is on, the
/// tick starts nothing, neither a triage nor a cycle. The loop itself stays alive and
/// checks again after the cooldown. <see cref="CheckLimitsActivity"/> checks both once
/// more right before a cycle starts.
/// </summary>
[Activity(
    "Tamma.ADL",
    "Check Stop Switch",
    "Stop this tick before anything is selected or started when the loop is switched off",
    Kind = ActivityKind.Task
)]
[FlowNode("Continue", "Stop")]
public class CheckStopSwitchActivity : TammaOutcomeActivity
{
    public override string? EventType => "ADL.STOP.CHECK";

    private readonly IAdlStopSwitch? _stopSwitch;

    [Input(Description = "Emergency stop flag")]
    public Input<bool> EmergencyStop { get; set; } = new(false);

    [Output(Description = "Reason for stopping, empty if continuing")]
    public Output<string?> StopReason { get; set; } = default!;

    [JsonConstructor]
    public CheckStopSwitchActivity() { }

    public CheckStopSwitchActivity(
        ILogger<CheckStopSwitchActivity> logger,
        IAdlStopSwitch? stopSwitch = null)
    {
        Logger = logger;
        _stopSwitch = stopSwitch;
    }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var reason = (_stopSwitch ?? AdlStopSwitchResolver.Resolve(context))?.GetStopReason()
            ?? (EmergencyStop.Get(context) ? "Emergency stop" : null);

        StopReason.Set(context, reason ?? string.Empty);
        if (reason is not null)
            Logger?.LogWarning("The loop is stopped; nothing is selected or started this tick: {Reason}", reason);

        await context.CompleteActivityWithOutcomesAsync(reason is null ? "Continue" : "Stop");
    }

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["stopReason"] = this.GetOutput<string?>(context, nameof(StopReason)),
    };
}
