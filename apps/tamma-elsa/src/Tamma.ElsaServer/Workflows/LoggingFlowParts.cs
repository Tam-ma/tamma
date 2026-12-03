using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Observability;
using Tamma.Core.Observability;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Small builders shared by <see cref="AddLoggingWorkflow"/> and
/// <see cref="ProdLoggingSetupWorkflow"/>: connections, child-result reads, the event node
/// and the read of a review run's verdict.
/// </summary>
internal static class LoggingFlowParts
{
    public static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    public static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));

    public static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v)
           && (v is true || string.Equals(v?.ToString(), "True", StringComparison.OrdinalIgnoreCase));

    public static string ReadString(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    public static int ReadInt(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : 0;

    /// <summary>A short, per-run suffix for agent session ids, so a second run never resumes the first one's wait.</summary>
    public static string SessionSuffix(string? workflowInstanceId)
    {
        var id = (workflowInstanceId ?? "").Replace("-", "", StringComparison.Ordinal);
        return id.Length > 12 ? id[..12] : id;
    }

    /// <summary>Why an agent run gave no result, in words a person can act on.</summary>
    public static string DescribeRunFailure(string step, string? error)
        => string.IsNullOrWhiteSpace(error)
            ? $"the {step} run timed out or could not be dispatched"
            : $"the {step} run failed: {error.Trim()}";

    /// <summary>An event node. <paramref name="type"/> may depend on the run.</summary>
    public static EmitObservabilityEventActivity Event(
        string id, string name, string flow, Func<ExpressionExecutionContext, string> type,
        Variable<string> repository, Variable<string> tenantId, Variable<int> issueNumber, Variable<int> prNumber,
        Func<ExpressionExecutionContext, object> data)
    {
        var e = new EmitObservabilityEventActivity
        {
            Id = id,
            Name = name,
            EventType = new Input<string>(ctx => type(ctx)),
            Flow = new Input<string>(flow),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            DataJson = new Input<string?>(ctx => JsonSerializer.Serialize(data(ctx))),
        };
        e.SetDisplayText(name);
        return e;
    }

    /// <summary>Sets the run's outcome, its reason, and the event the run ends with.</summary>
    public static SetVariable End(string id, string name, Variable<string> outcome, Variable<string> detail,
        Variable<string> endEvent, string value, string eventType, Func<ExpressionExecutionContext, string>? why)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = name,
            Variable = outcome,
            Value = new Input<object?>(ctx =>
            {
                if (why is not null) detail.Set(ctx, why(ctx));
                endEvent.Set(ctx, eventType);
                return (object)value;
            }),
        };
        s.SetDisplayText(name);
        return s;
    }

    /// <summary>
    /// Reads a finished review run: counts it, stores the reviewer's notes, and sets the next
    /// step from the verdict (<see cref="LoggingFlow.AfterReview"/>).
    /// </summary>
    public static SetVariable ReadReview(string id, string name, Variable<string> verdict, Variable<int> writes, Variable<int> reviews,
        Variable<bool> runOk, Variable<string> decision, Variable<string> summary, Variable<string> comments,
        Variable<string> reviewError, Variable<string> notes, Variable<string> detail, Variable<string> nextStep,
        string approveStep, string what)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = name,
            Variable = verdict,
            Value = new Input<object?>(ctx =>
            {
                reviews.Set(ctx, reviews.Get(ctx) + 1);
                var v = LoggingFlow.ReadVerdict(runOk.Get(ctx), decision.Get(ctx));
                notes.Set(ctx, LoggingFlow.ReviewNotes(summary.Get(ctx), comments.Get(ctx)));
                detail.Set(ctx, v == LoggingFlow.Verdict.None
                    ? $"the {what} gave no verdict{(string.IsNullOrWhiteSpace(reviewError.Get(ctx)) ? "" : $": {reviewError.Get(ctx)!.Trim()}")}"
                    : summary.Get(ctx) ?? "");
                nextStep.Set(ctx, LoggingFlow.AfterReview(v, writes.Get(ctx), approveStep));
                return (object)v;
            }),
        };
        s.SetDisplayText(name);
        return s;
    }

    /// <summary>A review whose prompt did not resolve or whose run gave nothing: no verdict, so the flow fails.</summary>
    public static SetVariable NoVerdict(string id, string name, Variable<string> verdict, Variable<int> reviews, Variable<string> promptError,
        Variable<string> reviewError, Variable<string> detail, Variable<string> nextStep, string what)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = name,
            Variable = verdict,
            Value = new Input<object?>(ctx =>
            {
                reviews.Set(ctx, reviews.Get(ctx) + 1);
                var why = !string.IsNullOrWhiteSpace(promptError.Get(ctx)) ? promptError.Get(ctx)
                    : !string.IsNullOrWhiteSpace(reviewError.Get(ctx)) ? reviewError.Get(ctx)
                    : "the run timed out or could not be dispatched";
                detail.Set(ctx, $"the {what} gave no verdict: {why!.Trim()}");
                nextStep.Set(ctx, LoggingFlow.Step.Failed);
                return (object)LoggingFlow.Verdict.None;
            }),
        };
        s.SetDisplayText(name);
        return s;
    }

    /// <summary>The ports every <see cref="WaitForAgentRunActivity"/> can finish on.</summary>
    public static readonly string[] AgentRunPorts =
    {
        WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed,
    };
}
