using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.Notifications;

namespace Tamma.FlowRunner;

/// <summary>The sink and control of the run a host is executing (one run per host).</summary>
public sealed class RunScope
{
    public EventSink? Sink { get; set; }
    public RunControl Control { get; set; } = RunControl.None;
}

/// <summary>
/// Turns Elsa's activity notifications into runner events: <c>stage.started</c> (with the
/// evaluated inputs) before a step runs — pausing first when it is a breakpoint — and
/// <c>stage.finished</c> (with the outputs and the outcome) after it ran. A step is one activity
/// of the flowchart; the flowchart and workflow containers are not reported.
/// </summary>
public sealed class StageObserver(RunScope scope) : INotificationHandler<ActivityExecuting>, INotificationHandler<ActivityExecuted>
{
    /// <summary>Key the observer keeps a step's outcome under until it is reported.</summary>
    private const string OutcomeKey = "tamma:runner:outcome";

    private static readonly HashSet<string> Containers = new(StringComparer.Ordinal)
    {
        "Elsa.Workflow", "Elsa.Flowchart",
    };

    public async Task HandleAsync(ActivityExecuting notification, CancellationToken cancellationToken)
    {
        var context = notification.ActivityExecutionContext;
        var type = context.Activity.Type;
        if (scope.Sink is not { } sink || Containers.Contains(type)) return;

        await scope.Control.BeforeStepAsync(context.Activity.Id, type, sink, cancellationToken).ConfigureAwait(false);
        var inputs = new JsonObject();
        try
        {
            await context.EvaluateInputPropertiesAsync().ConfigureAwait(false);
            foreach (var descriptor in context.ActivityDescriptor.Inputs.OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                var value = descriptor.ValueGetter(context.Activity);
                if (value is Input input)
                    value = context.ExpressionExecutionContext.Get(input.MemoryBlockReference());
                inputs[Camel(descriptor.Name)] = EventSink.ToNode(value);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            inputs["_error"] = $"inputs could not be read: {e.GetType().Name}";
        }
        sink.Emit("stage.started", new JsonObject
        {
            ["activity_id"] = context.Activity.Id,
            ["activity_type"] = type,
            ["resumed"] = context.ExecutionCount > 0 || context.WorkflowExecutionContext.ResumedBookmarkContext?.Bookmark.ActivityInstanceId == context.Id,
            ["inputs"] = inputs,
        });
    }

    public Task HandleAsync(ActivityExecuted notification, CancellationToken cancellationToken)
    {
        var context = notification.ActivityExecutionContext;
        var type = context.Activity.Type;
        if (scope.Sink is not { } sink || Containers.Contains(type) || scope.Control.Aborted) return Task.CompletedTask;

        var outputs = new JsonObject();
        foreach (var output in context.ActivityDescriptor.Outputs.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            try
            {
                outputs[Camel(output.Name)] = EventSink.ToNode(context.Activity.GetOutput(context, output.Name));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                outputs[Camel(output.Name)] = $"<unreadable: {e.GetType().Name}>";
            }
        }
        sink.Emit("stage.finished", new JsonObject
        {
            ["activity_id"] = context.Activity.Id,
            ["activity_type"] = type,
            ["status"] = context.Status.ToString(),
            ["outcome"] = OutcomeOf(context),
            ["outputs"] = outputs,
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// The port the step left by: <c>suspended</c> while it waits on a bookmark, the outcome it
    /// completed with, or <c>Done</c> for a step that completes without naming one.
    /// </summary>
    private static string OutcomeOf(ActivityExecutionContext context)
    {
        if (context.Status == ActivityStatus.Faulted) return "faulted";
        if (context.Status != ActivityStatus.Completed) return context.NewBookmarks.Any() || context.Bookmarks.Any() ? "suspended" : context.Status.ToString();
        if (context.JournalData.TryGetValue("Outcomes", out var journal) && journal is IEnumerable<string> names)
            return string.Join(",", names);
        if (context.TransientProperties.TryGetValue(OutcomeKey, out var kept) && kept is string s) return s;
        return "Done";
    }

    private static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
