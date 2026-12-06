using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.Pipelines.ActivityExecution;
using Elsa.Workflows.Pipelines.WorkflowExecution;
using Elsa.Workflows.Runtime.Activities;
using Microsoft.Extensions.Logging;
using Tamma.Activities.AgentDispatch;

namespace Tamma.Activities.Core;

/// <summary>
/// Where in a run the current code is: the stage (<see cref="StageTimingEvents"/>), the activity
/// (step), and the workflow definition running it. A model turn records these so its time can be
/// put under a stage and a step (<c>TammaApiClient.CallLlmAsync</c> stamps them on the request).
/// </summary>
public sealed record RunStep(string? StageId, string? StepId, string? Workflow);

/// <summary>
/// The ambient <see cref="RunStep"/>. Set for each activity's execution by
/// <see cref="StageTimingMiddleware"/>; a sub-workflow learns its stage from the property the
/// dispatcher copies onto it (<see cref="PropertyKey"/>), seeded by
/// <see cref="RunAmbientsWorkflowMiddleware"/>.
/// </summary>
public static class RunStage
{
    /// <summary>The workflow property that carries the stage a sub-workflow was started for.</summary>
    public const string PropertyKey = "tamma:run:stage";

    private static readonly AsyncLocal<RunStep?> Ambient = new();

    /// <summary>The current step, or null outside a workflow run.</summary>
    public static RunStep? Current => Ambient.Value;

    /// <summary>Run <paramref name="body"/> with <paramref name="step"/> as the ambient, restoring the previous value after.</summary>
    public static async ValueTask WithAsync(RunStep? step, Func<ValueTask> body)
    {
        var previous = Ambient.Value;
        Ambient.Value = step;
        try
        {
            await body().ConfigureAwait(false);
        }
        finally
        {
            Ambient.Value = previous;
        }
    }

    /// <summary>The stage a workflow was started for, from its properties (a JSON value after a resume).</summary>
    public static string? FromProperties(IDictionary<string, object> properties)
        => properties.TryGetValue(PropertyKey, out var raw) ? raw switch
        {
            string s when s.Length > 0 => s,
            JsonElement { ValueKind: JsonValueKind.String } e when !string.IsNullOrEmpty(e.GetString()) => e.GetString(),
            _ => null,
        } : null;
}

/// <summary>An activity that is a stage of its run (<see cref="StageTimingEvents"/>): it hands work off and waits.</summary>
public interface IRunStageActivity
{
    /// <summary>The <c>kind</c> recorded on the stage events.</summary>
    string StageKind { get; }
}

/// <summary>
/// Sets the run ambients (<see cref="RunCorrelation.Current"/> and <see cref="RunStage.Current"/>) for a
/// workflow execution. Inserted at the FRONT of the workflow pipeline: Elsa's activity scheduler runs
/// every activity before it calls the next component, so a middleware appended after it would set the
/// ambients only once the activities had already run.
/// </summary>
public static class RunAmbientsWorkflowMiddleware
{
    /// <summary>The middleware component.</summary>
    public static Func<WorkflowMiddlewareDelegate, WorkflowMiddlewareDelegate> Create() =>
        next => async context =>
        {
            var correlation = string.IsNullOrWhiteSpace(context.CorrelationId) ? context.Id : context.CorrelationId;
            var step = new RunStep(RunStage.FromProperties(context.Properties), null, context.Workflow.Identity.DefinitionId);
            await RunCorrelation.WithAsync(correlation, async () =>
                await RunStage.WithAsync(step, async () => await next(context).ConfigureAwait(false)).ConfigureAwait(false))
                .ConfigureAwait(false);
        };
}

/// <summary>
/// Run timing (port of Desktop #552). The outermost activity-execution middleware:
/// <list type="bullet">
///   <item><description>sets <see cref="RunStage.Current"/> for every activity, so a model turn
///     and a sub-workflow dispatched from it know their stage and step;</description></item>
///   <item><description>for a stage activity (a waiting <c>DispatchWorkflow</c>, or
///     <see cref="WaitForAgentRunActivity"/>), writes <see cref="StageTimingEvents.Started"/> on
///     its first execution and <see cref="StageTimingEvents.Ended"/> when it completes or faults,
///     however many times it was suspended and resumed in between.</description></item>
/// </list>
/// The events go through the same tenant-scoped drain as every other engine event. A stage
/// cancelled while it is suspended gets no end row (cancellation does not run the pipeline); one
/// cancelled while its code is running ends as faulted.
/// </summary>
public static class StageTimingMiddleware
{
    /// <summary>Activity property: when this stage started (Unix ms).</summary>
    public const string StartedAtKey = "tamma:stage:startedAtMs";

    /// <summary>Activity property: this stage's attempt number.</summary>
    public const string AttemptKey = "tamma:stage:attempt";

    private const string EndedKey = "tamma:stage:ended";
    private const string AttemptCountPrefix = "tamma:stage:attempts:";
    private const string LastEndedKey = "tamma:stage:lastEnded";

    /// <summary>The middleware component (installed at the front of the pipeline).</summary>
    public static Func<ActivityMiddlewareDelegate, ActivityMiddlewareDelegate> Create() =>
        next => async context =>
        {
            var workflow = context.WorkflowExecutionContext.Workflow.Identity.DefinitionId;
            var inherited = RunStage.Current?.StageId ?? RunStage.FromProperties(context.WorkflowExecutionContext.Properties);
            var kind = StageKind(context.Activity);
            // A dispatch that does not wait hands nothing back: not a stage, and its sub-workflow
            // keeps the outer stage. Decided before it runs, so the child never gets an orphan stage id.
            if (context.Activity is DispatchWorkflow dispatch && LiteralWait(dispatch) is false)
                kind = null;
            var time = context.GetService<TimeProvider>() ?? TimeProvider.System;

            var firstRun = kind is not null && !context.Properties.ContainsKey(StartedAtKey);
            if (firstRun)
                context.Properties[StartedAtKey] = time.GetUtcNow().ToUnixTimeMilliseconds();

            var step = new RunStep(kind is not null ? context.Activity.Id : inherited, context.Activity.Id, workflow);
            try
            {
                await RunStage.WithAsync(step, async () => await next(context).ConfigureAwait(false)).ConfigureAwait(false);
            }
            finally
            {
                if (kind is not null)
                    await RecordAsync(context, kind, firstRun, inherited, workflow, time).ConfigureAwait(false);
            }
        };

    private static async Task RecordAsync(
        ActivityExecutionContext context, string kind, bool firstRun, string? parentStage, string? workflow, TimeProvider time)
    {
        try
        {
            var details = Details(context);
            if (kind == KindSubWorkflow && details.Wait is false)
                return; // A fire-and-forget dispatch hands nothing back: it is not a stage.

            var added = false;
            if (firstRun)
            {
                added = true;
                Add(context, BuildStarted(context, kind, parentStage, workflow, details));
            }

            var ended = context.Status is ActivityStatus.Completed or ActivityStatus.Faulted;
            if (ended && !context.Properties.ContainsKey(EndedKey))
            {
                context.Properties[EndedKey] = true;
                added = true;
                Add(context, BuildEnded(context, kind, workflow, details, time));
            }

            if (added)
                await EventPersistenceMiddleware.DrainAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Timing is a record, never a reason to fail the run.
            context.GetService<ILoggerFactory>()?.CreateLogger(typeof(StageTimingMiddleware))
                .LogWarning(ex, "Stage timing for {Activity} in {Workflow} was not recorded", context.Activity.Id, workflow);
        }
    }

    private const string KindSubWorkflow = "sub_workflow";
    private const string KindAgentRun = "agent_run";

    /// <summary>Which kind of stage an activity is, or null when it is not one.</summary>
    public static string? StageKind(IActivity activity) => activity switch
    {
        DispatchWorkflow => KindSubWorkflow,
        WaitForAgentRunActivity => KindAgentRun,
        IRunStageActivity stage => stage.StageKind,
        _ => null,
    };

    private sealed record StageDetails(bool? Wait, string? ChildWorkflow, string? Role, string? Action, int? TaskIndex);

    private static StageDetails Details(ActivityExecutionContext context) => context.Activity switch
    {
        DispatchWorkflow d => new(ReadWait(context, d), Read(context, d.WorkflowDefinitionId), null, null, null),
        WaitForAgentRunActivity a => new(null, null, Read(context, a.Role), Read(context, a.Action), Read(context, a.TaskIndex)),
        _ => new(null, null, null, null, null),
    };

    /// <summary>A dispatch's <c>WaitForCompletion</c> before it runs: its literal value, false when unset (as Elsa
    /// treats it), null when it is computed (then read after it runs).</summary>
    private static bool? LiteralWait(DispatchWorkflow dispatch)
        => dispatch.WaitForCompletion is null ? false
            : dispatch.WaitForCompletion.Expression?.Value switch
            {
                bool b => b,
                null when dispatch.WaitForCompletion.Expression?.Type == "Literal" => false,
                _ => null,
            };

    /// <summary>Whether a dispatch waits for its sub-workflow; null (treated as a stage) when it cannot be read.</summary>
    private static bool? ReadWait(ActivityExecutionContext context, DispatchWorkflow dispatch)
    {
        if (dispatch.WaitForCompletion is null) return null;
        try
        {
            return context.Get(dispatch.WaitForCompletion);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>An input's value, or default when it is unset or cannot be read here.</summary>
    private static T? Read<T>(ActivityExecutionContext context, Input<T>? input)
    {
        if (input is null) return default;
        try
        {
            return context.Get(input);
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static TammaEvent BuildStarted(
        ActivityExecutionContext context, string kind, string? parentStage, string? workflow, StageDetails details)
    {
        var stageId = context.Activity.Id;
        var props = context.WorkflowExecutionContext.Properties;
        var countKey = AttemptCountPrefix + stageId;
        var attempt = (ReadLong(props, countKey) ?? 0) + 1;
        props[countKey] = attempt;
        context.Properties[AttemptKey] = attempt;

        var data = new Dictionary<string, object?>
        {
            ["stageId"] = stageId,
            ["kind"] = kind,
            ["workflow"] = workflow,
            ["attempt"] = attempt,
        };
        if (parentStage is not null) data["parentStageId"] = parentStage;
        if (ReadString(props, LastEndedKey) is { } last && last.Split('|', 2) is [var lastStage, var lastOutcome])
            data["after"] = new Dictionary<string, object?> { ["stageId"] = lastStage, ["outcome"] = lastOutcome };
        AddDetails(data, details, context.Activity);

        var startedAt = ReadLong(context.Properties, StartedAtKey) ?? 0;
        return Event(context, StageTimingEvents.Started, data, "info", DateTimeOffset.FromUnixTimeMilliseconds(startedAt).UtcDateTime);
    }

    private static TammaEvent BuildEnded(
        ActivityExecutionContext context, string kind, string? workflow, StageDetails details, TimeProvider time)
    {
        var stageId = context.Activity.Id;
        var outcome = context.Status == ActivityStatus.Faulted ? "faulted" : "completed";
        var now = time.GetUtcNow();
        context.WorkflowExecutionContext.Properties[LastEndedKey] = $"{stageId}|{outcome}";

        var data = new Dictionary<string, object?>
        {
            ["stageId"] = stageId,
            ["kind"] = kind,
            ["workflow"] = workflow,
            ["attempt"] = ReadLong(context.Properties, AttemptKey),
            ["outcome"] = outcome,
        };
        if (ReadLong(context.Properties, StartedAtKey) is long startedAt)
            data["durationMs"] = Math.Max(0, now.ToUnixTimeMilliseconds() - startedAt);
        AddDetails(data, details, context.Activity);

        return Event(context, StageTimingEvents.Ended, data, outcome == "faulted" ? "error" : "success", now.UtcDateTime);
    }

    private static void AddDetails(Dictionary<string, object?> data, StageDetails details, IActivity activity)
    {
        if (!string.IsNullOrWhiteSpace(activity.Name)) data["stageName"] = activity.Name;
        if (!string.IsNullOrWhiteSpace(details.ChildWorkflow)) data["childWorkflow"] = details.ChildWorkflow;
        if (!string.IsNullOrWhiteSpace(details.Role)) data["role"] = details.Role;
        if (!string.IsNullOrWhiteSpace(details.Action)) data["action"] = details.Action;
        if (details.TaskIndex is int index) data["taskIndex"] = index;
    }

    private static TammaEvent Event(ActivityExecutionContext context, string type, Dictionary<string, object?> data, string status, DateTime at)
    {
        var wf = context.WorkflowExecutionContext;
        var tags = new Dictionary<string, object?>
        {
            ["correlationId"] = string.IsNullOrWhiteSpace(wf.CorrelationId) ? wf.Id : wf.CorrelationId,
            ["stageId"] = data["stageId"],
        };
        if (EventPersistenceMiddleware.ResolveTenantIdFor(context) is Guid tenant)
            tags["tenantId"] = tenant.ToString("D");

        return new TammaEvent
        {
            EventType = type,
            Status = status,
            Timestamp = at,
            ActivityId = context.Activity.Id,
            ActivityName = nameof(StageTimingMiddleware),
            WorkflowInstanceId = wf.Id,
            Data = data,
            Tags = tags,
        };
    }

    private static void Add(ActivityExecutionContext context, TammaEvent evt)
    {
        var props = context.WorkflowExecutionContext.TransientProperties;
        if (!props.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> list)
        {
            list = new List<TammaEvent>();
            props[EventDrain.EventsKey] = list;
        }
        list.Add(evt);
    }

    private static long? ReadLong(IDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var v) ? v switch
        {
            long l => l,
            int i => i,
            JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt64(out var n) => n,
            string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        } : null;

    private static string? ReadString(IDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var v) ? v switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => null,
        } : null;
}
