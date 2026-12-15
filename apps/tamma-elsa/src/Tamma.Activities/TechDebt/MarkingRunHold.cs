using System.Text.Json;
using Elsa.Workflows.Pipelines.WorkflowExecution;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — the issue a marking run (<see cref="FindActiveDebtRunsActivity.MarkingDefinitionIds"/>)
/// holds a <c>tamma:triaging</c> mark on. Elsa does not save a run's inputs, so the run records
/// its tenant, repository and issue number in its properties when it starts
/// (<see cref="MarkingRunHoldWorkflowMiddleware"/>), and the sweep reads them back from the store.
/// </summary>
public static class MarkingRunHold
{
    /// <summary>The workflow property that keeps the hold: <c>tenant</c>, <c>repository</c>, <c>issue</c>.</summary>
    public const string PropertyKey = "tamma:triage:hold";

    /// <summary>Record the hold of a marking run from its inputs; other runs, and a run with no issue, record nothing.</summary>
    public static void Remember(string? definitionId, IDictionary<string, object>? input, IDictionary<string, object> properties)
    {
        if (properties.ContainsKey(PropertyKey)) return;
        if (!FindActiveDebtRunsActivity.TryReadRunIssue(definitionId, input, out var repository, out var tenant, out var number)) return;
        properties[PropertyKey] = new Dictionary<string, object>
        {
            ["tenant"] = tenant.Trim().ToLowerInvariant(),
            ["repository"] = repository.Trim().ToLowerInvariant(),
            ["issue"] = number,
        };
    }

    /// <summary>The issue held for <paramref name="repository"/> and <paramref name="tenantId"/> (any case); the value may come back from the store as JSON.</summary>
    public static bool TryRead(IDictionary<string, object>? properties, string repository, string tenantId, out int issueNumber)
    {
        issueNumber = 0;
        if (properties is null || !properties.TryGetValue(PropertyKey, out var raw) || raw is null) return false;
        JsonElement hold;
        try
        {
            hold = raw is JsonElement e ? e : JsonSerializer.SerializeToElement(raw);
        }
        catch (NotSupportedException)
        {
            return false;
        }
        if (hold.ValueKind != JsonValueKind.Object) return false;
        if (!Same(hold, "tenant", tenantId) || !Same(hold, "repository", repository)) return false;
        if (!hold.TryGetProperty("issue", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var number) || number <= 0)
            return false;
        issueNumber = number;
        return true;
    }

    private static bool Same(JsonElement hold, string name, string expected)
        => hold.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
           && string.Equals(v.GetString()?.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Records <see cref="MarkingRunHold"/> when a marking run executes (start and every resume; the first write wins).</summary>
public static class MarkingRunHoldWorkflowMiddleware
{
    public static Func<WorkflowMiddlewareDelegate, WorkflowMiddlewareDelegate> Create() =>
        next => async context =>
        {
            MarkingRunHold.Remember(context.Workflow.Identity.DefinitionId, context.Input, context.Properties);
            await next(context).ConfigureAwait(false);
        };
}
