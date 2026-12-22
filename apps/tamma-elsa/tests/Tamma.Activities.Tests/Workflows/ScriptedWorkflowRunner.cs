using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
using Elsa.Workflows.Pipelines.ActivityExecution;
using Elsa.Workflows.Runtime.Activities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>What a faked step answers: its outcome and its outputs, by output name.</summary>
internal sealed record Answer(string? Outcome = null, params (string Name, object? Value)[] Outputs)
{
    /// <summary>The result dictionary of a dispatched child workflow.</summary>
    public static Answer Child(params (string Key, object Value)[] result) =>
        new(null, ("Result", result.ToDictionary(r => r.Key, r => r.Value)));
}

/// <summary>What one run did.</summary>
internal sealed record ScriptedRun(
    IReadOnlyList<string> Path, IReadOnlyList<string> Events, IDictionary<string, object> Output,
    WorkflowStatus Status, IReadOnlyList<string> Incidents, IReadOnlyList<(string Id, IDictionary<string, object> Inputs)> Inputs)
{
    /// <summary>The input of each dispatch of this child workflow, in order.</summary>
    public IReadOnlyList<IDictionary<string, object>> Dispatched(string activityId) => Inputs
        .Where(i => i.Id == activityId).Select(i => (IDictionary<string, object>)i.Inputs["Input"]).ToList();
    public int Count(string activityId) => Path.Count(p => p == activityId);
    public override string ToString() =>
        $"{Status} incidents=[{string.Join("; ", Incidents)}]\n  path: {string.Join(" ", Path)}\n  events: {string.Join(" ", Events)}\n" +
        $"  output: {string.Join(", ", Output.Select(o => $"{o.Key}={o.Value}"))}";
}

/// <summary>
/// Runs a real workflow on the real Elsa engine with only the outside work faked: every Tamma
/// activity, child workflow and wait answers from a script. The workflow's own decisions, joins,
/// counters, variables and outputs run as they are.
/// </summary>
internal static class ScriptedWorkflowRunner
{
    /// <summary>A run past this many steps loops without end; it is cancelled, so its test fails.</summary>
    private const int MaxSteps = 1000;

    /// <param name="script">Activity id and how often it ran so far (from 1) → its answer; null means "Done", no outputs.</param>
    public static async Task<ScriptedRun> RunAsync(
        WorkflowBase workflow, IDictionary<string, object> input, Func<string, int, Answer?> script)
    {
        var path = new List<string>();
        var events = new List<string>();
        var inputs = new List<(string, IDictionary<string, object>)>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new Tamma.Activities.Security.ProviderAllowlist());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddElsa(elsa => elsa
            .AddActivitiesFrom<Tamma.ElsaServer.Workflows.AnyBranchJoin>()
            .AddActivitiesFrom<Tamma.Activities.AgentDispatch.WaitForAgentRunActivity>()
            .AddActivitiesFrom<DispatchWorkflow>()
            .UseWorkflows(w => w.WithDefaultActivityExecutionPipeline(p => p.Insert(0, next => async context =>
            {
                var id = context.Activity.Id!;
                path.Add(id);
                if (path.Count > MaxSteps) context.WorkflowExecutionContext.Cancel();
                if (IsFaked(context.Activity))
                    context.WorkflowExecutionContext.ExecuteDelegate = c =>
                    {
                        inputs.Add((id, ReadInputs(c)));
                        return AnswerAsync(c, script(id, path.Count(p => p == id)), events);
                    };
                await next(context);
            }))));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>()
            .RunAsync(workflow, new RunWorkflowOptions { Input = input });
        var state = result.WorkflowState;
        return new ScriptedRun(path, events, state.Output, state.Status,
            state.Incidents.Select(i => $"{i.ActivityId}: {i.Message}").ToList(), inputs);
    }

    // What each input of the step was when it ran.
    private static Dictionary<string, object> ReadInputs(ActivityExecutionContext context)
    {
        var read = new Dictionary<string, object>();
        foreach (var property in context.Activity.GetType().GetProperties())
            if (typeof(Input).IsAssignableFrom(property.PropertyType) && property.GetValue(context.Activity) is Input input
                && context.ExpressionExecutionContext.Get(input.MemoryBlockReference()) is { } value)
                read[property.Name] = value;
        return read;
    }

    private static bool IsFaked(IActivity activity) =>
        activity is DispatchWorkflow
        // Real: the join under test, and the step that only builds the code review output.
        || (activity is not (Tamma.ElsaServer.Workflows.AnyBranchJoin or Tamma.Activities.Review.BuildCodeReviewResultActivity)
            && activity.GetType().Namespace?.StartsWith("Elsa.", StringComparison.Ordinal) != true);

    private static async ValueTask AnswerAsync(ActivityExecutionContext context, Answer? answer, List<string> events)
    {
        var type = context.Activity.GetType();
        if (type.GetProperty("EventType")?.GetValue(context.Activity) is Input<string> eventType && context.Get(eventType) is { } name)
            events.Add(name);

        foreach (var (output, value) in answer?.Outputs ?? [])
        {
            var property = type.GetProperty(output)
                ?? throw new InvalidOperationException($"{context.Activity.Id} ({type.Name}) has no output {output}");
            context.Set(property.GetValue(context.Activity) as Output, value, output);
        }

        // A mistyped or forgotten outcome would end the run quietly, like the bug these tests look for.
        if (context.ParentActivityExecutionContext?.Activity is Flowchart flowchart)
        {
            var ports = flowchart.Connections.Where(c => c.Source.Activity == context.Activity).Select(c => c.Source.Port ?? "Done").ToList();
            if (ports.Count > 0 && !ports.Contains(answer?.Outcome ?? "Done"))
                throw new InvalidOperationException($"{context.Activity.Id} has no '{answer?.Outcome ?? "Done"}' connection, only {string.Join(", ", ports)}");
        }

        if (answer?.Outcome is { } outcome) await context.CompleteActivityWithOutcomesAsync(outcome);
        else await context.CompleteActivityAsync();
    }
}
