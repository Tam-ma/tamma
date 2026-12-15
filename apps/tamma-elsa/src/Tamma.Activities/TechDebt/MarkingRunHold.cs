using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Pipelines.WorkflowExecution;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — what a tech-debt run keeps in its saved properties. Elsa keeps only declared
/// inputs once a run suspends, and these workflows declare none, so everything the sweep and the
/// end-of-run cleanup need to know about a run is kept here instead:
/// <list type="bullet">
/// <item>the issue a marking run (<see cref="FindActiveDebtRunsActivity.MarkingDefinitionIds"/>)
/// holds a <c>tamma:triaging</c> mark on (<see cref="PropertyKey"/>). The sweep saves it on the
/// item run before the run starts; <see cref="MarkingRunHoldWorkflowMiddleware"/> records it for
/// any other marking run when it first executes;</item>
/// <item>the tenant and repository a sweep works on (<see cref="SweepPropertyKey"/>);</item>
/// <item>that an item run's labels were confirmed written (<see cref="LabelsWrittenKey"/>).</item>
/// </list>
/// </summary>
public static class MarkingRunHold
{
    /// <summary>The issue a marking run holds: <c>tenant</c>, <c>repository</c>, <c>issue</c>.</summary>
    public const string PropertyKey = "tamma:triage:hold";

    /// <summary>The tenant and repository a sweep works on: <c>tenant</c>, <c>repository</c>.</summary>
    public const string SweepPropertyKey = "tamma:techdebt:sweep";

    /// <summary>Set once an item run's labels were confirmed written.</summary>
    public const string LabelsWrittenKey = "tamma:techdebt:labels-written";

    /// <summary>How long a run that is neither waiting nor saved counts as working on its issue.</summary>
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(30);

    /// <summary>How long a waiting or not-yet-dispatched run holds its issue by default (<c>TechDebt:MaxWaitHours</c>).</summary>
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromHours(24);

    /// <summary>The configured <c>TechDebt:MaxWaitHours</c>; <see cref="DefaultMaxWait"/> when unset or not positive.</summary>
    public static TimeSpan MaxWait(Microsoft.Extensions.Configuration.IConfiguration? configuration)
    {
        var raw = configuration?["TechDebt:MaxWaitHours"];
        return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours) && hours > 0
            ? TimeSpan.FromHours(hours)
            : DefaultMaxWait;
    }

    /// <summary>The saved name of a sweep, so a sweep finds the other sweeps of its repository.</summary>
    public static string SweepName(string tenantId, string repository)
        => $"tech-debt-sweep:{tenantId.Trim().ToLowerInvariant()}:{NormalizeRepository(repository)}";

    /// <summary>The saved name of an item run, so the sweep can find the runs for its own issues.</summary>
    public static string RunName(string tenantId, string repository, int issueNumber)
        => $"tech-debt-item:{tenantId.Trim().ToLowerInvariant()}:{NormalizeRepository(repository)}#{issueNumber}";

    /// <summary>
    /// One spelling of a repository, so <c>Acme/App</c>, <c>https://github.com/acme/app</c> and
    /// <c>github.com/acme/app.git</c> name the same runs: the scheme, the host, a trailing
    /// <c>.git</c> and outer slashes are dropped, and the rest is lowercased.
    /// </summary>
    public static string NormalizeRepository(string? repository)
    {
        var s = (repository ?? "").Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        else if (s.StartsWith("git@", StringComparison.OrdinalIgnoreCase) && s.IndexOf(':') is var colon and > 0)
            s = s[(colon + 1)..];
        s = s.Trim('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // A first part with a dot (github.com, gitlab.example.org) is a host, not an owner.
        if (parts.Length > 2 && parts[0].Contains('.')) parts = parts[1..];
        return string.Join('/', parts).ToLowerInvariant();
    }

    /// <summary>The hold value for one issue.</summary>
    public static Dictionary<string, object> Hold(string tenantId, string repository, int issueNumber) => new()
    {
        ["tenant"] = tenantId.Trim(),
        ["repository"] = repository.Trim(),
        ["issue"] = issueNumber,
    };

    /// <summary>Record the hold of a marking run from its inputs; other runs, and a run with no issue, record nothing.</summary>
    public static void Remember(string? definitionId, IDictionary<string, object>? input, IDictionary<string, object> properties)
    {
        if (properties.ContainsKey(PropertyKey)) return;
        if (!FindActiveDebtRunsActivity.TryReadRunIssue(definitionId, input, out var repository, out var tenant, out var number)) return;
        properties[PropertyKey] = Hold(tenant, repository, number);
    }

    /// <summary>Record the tenant and repository of a sweep from its inputs (when both are given).</summary>
    public static void RememberSweep(string? definitionId, IDictionary<string, object>? input, IDictionary<string, object> properties)
    {
        if (definitionId != Tamma.Core.TechDebt.TechDebtTriage.SweepDefinitionId || properties.ContainsKey(SweepPropertyKey) || input is null) return;
        var lookup = new Dictionary<string, object>(input, StringComparer.OrdinalIgnoreCase);
        var tenant = Text(lookup, "tenantId")?.Trim();
        var repository = Text(lookup, "repository")?.Trim();
        if (string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(repository)) return;
        properties[SweepPropertyKey] = new Dictionary<string, object> { ["tenant"] = tenant, ["repository"] = repository };
    }

    /// <summary>The issue held for <paramref name="repository"/> and <paramref name="tenantId"/> (any case).</summary>
    public static bool TryRead(IDictionary<string, object>? properties, string repository, string tenantId, out int issueNumber)
    {
        issueNumber = 0;
        if (!TryRead(properties, out var heldRepository, out var heldTenant, out var number)) return false;
        if (!Same(heldTenant, tenantId) || !SameRepository(heldRepository, repository)) return false;
        issueNumber = number;
        return true;
    }

    /// <summary>The hold a run recorded, whatever its tenant and repository; the value may come back from the store as JSON.</summary>
    public static bool TryRead(IDictionary<string, object>? properties, out string repository, out string tenantId, out int issueNumber)
    {
        repository = tenantId = "";
        issueNumber = 0;
        if (Element(properties, PropertyKey) is not { } hold) return false;
        if (!hold.TryGetProperty("issue", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var number) || number <= 0)
            return false;
        if (String(hold, "tenant") is not { Length: > 0 } tenant || String(hold, "repository") is not { Length: > 0 } repo) return false;
        (repository, tenantId, issueNumber) = (repo, tenant, number);
        return true;
    }

    /// <summary>The tenant and repository a sweep recorded.</summary>
    public static bool TryReadSweep(IDictionary<string, object>? properties, out string repository, out string tenantId)
    {
        repository = tenantId = "";
        if (Element(properties, SweepPropertyKey) is not { } sweep) return false;
        if (String(sweep, "tenant") is not { Length: > 0 } tenant || String(sweep, "repository") is not { Length: > 0 } repo) return false;
        (repository, tenantId) = (repo, tenant);
        return true;
    }

    /// <summary>Whether an item run's labels were confirmed written.</summary>
    public static bool LabelsWritten(IDictionary<string, object>? properties)
        => properties is not null && properties.TryGetValue(LabelsWrittenKey, out var v)
           && v switch { bool b => b, JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    /// <summary>
    /// Whether a Running run is still working: waiting (suspended) or not yet run (pending) and saved
    /// within <paramref name="maxWait"/>, or mid-step and saved within <see cref="ActiveWindow"/>.
    /// A run left mid-step by a crash, a run whose child was lost in a restart, and a run that was
    /// created but never dispatched all stop counting.
    /// </summary>
    public static bool IsLive(WorkflowSubStatus subStatus, DateTimeOffset updatedAt, DateTimeOffset now, TimeSpan maxWait)
        => now - updatedAt < (subStatus is WorkflowSubStatus.Suspended or WorkflowSubStatus.Pending ? maxWait : ActiveWindow);

    /// <summary><see cref="IsLive(WorkflowSubStatus, DateTimeOffset, DateTimeOffset, TimeSpan)"/> for a stored run.</summary>
    public static bool IsLive(WorkflowInstance instance, DateTimeOffset now, TimeSpan maxWait)
        => instance.Status == WorkflowStatus.Running && IsLive(instance.SubStatus, instance.UpdatedAt, now, maxWait);

    /// <summary>The deepest chain of waiting runs <see cref="IsLiveAsync(IWorkflowInstanceStore, WorkflowInstance, DateTimeOffset, TimeSpan, CancellationToken)"/> follows.</summary>
    public const int MaxChildDepth = 5;

    /// <summary>
    /// Whether a Running run is still working, counting the runs it waits on. A run within
    /// <see cref="IsLive(WorkflowSubStatus, DateTimeOffset, DateTimeOffset, TimeSpan)"/> is live. A
    /// waiting run past it is still live while one of its running child runs (by parent instance
    /// id) is live, checked the same way: an item run waits on its document lifecycle, which drafts
    /// and reviews with no round limit before its own gate opens, and the item run is not saved in
    /// the meantime. The age limit applies only when no child is live, so a run whose child was lost
    /// in a restart still stops counting.
    /// </summary>
    public static async Task<bool> IsLiveAsync(IWorkflowInstanceStore store, string id, WorkflowStatus status, WorkflowSubStatus subStatus,
        DateTimeOffset updatedAt, DateTimeOffset now, TimeSpan maxWait, CancellationToken ct, int depth = 0)
    {
        if (status != WorkflowStatus.Running) return false;
        if (IsLive(subStatus, updatedAt, now, maxWait)) return true;
        if (subStatus != WorkflowSubStatus.Suspended || depth >= MaxChildDepth) return false;
        var children = await store.SummarizeManyAsync(new WorkflowInstanceFilter
        {
            ParentWorkflowInstanceIds = new[] { id },
            WorkflowStatus = WorkflowStatus.Running,
        }, ct).ConfigureAwait(false);
        foreach (var child in children)
            if (child.Id != id
                && await IsLiveAsync(store, child.Id, child.Status, child.SubStatus, child.UpdatedAt ?? child.CreatedAt, now, maxWait, ct, depth + 1).ConfigureAwait(false))
                return true;
        return false;
    }

    /// <summary><see cref="IsLiveAsync(IWorkflowInstanceStore, string, WorkflowStatus, WorkflowSubStatus, DateTimeOffset, DateTimeOffset, TimeSpan, CancellationToken, int)"/> for a stored run.</summary>
    public static Task<bool> IsLiveAsync(IWorkflowInstanceStore store, WorkflowInstance instance, DateTimeOffset now, TimeSpan maxWait, CancellationToken ct)
        => IsLiveAsync(store, instance.Id, instance.Status, instance.SubStatus, instance.UpdatedAt, now, maxWait, ct);

    internal static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether two spellings name the same repository (<see cref="NormalizeRepository"/>).</summary>
    public static bool SameRepository(string a, string b) => NormalizeRepository(a) == NormalizeRepository(b);

    private static JsonElement? Element(IDictionary<string, object>? properties, string key)
    {
        if (properties is null || !properties.TryGetValue(key, out var raw) || raw is null) return null;
        try
        {
            var e = raw is JsonElement j ? j : JsonSerializer.SerializeToElement(raw);
            return e.ValueKind == JsonValueKind.Object ? e : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static string? String(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    private static string? Text(IDictionary<string, object> input, string key)
        => input.TryGetValue(key, out var v) ? v switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => v.ToString(),
        } : null;
}

/// <summary>Records <see cref="MarkingRunHold"/> when a tech-debt or marking run executes (start and every resume; the first write wins).</summary>
public static class MarkingRunHoldWorkflowMiddleware
{
    public static Func<WorkflowMiddlewareDelegate, WorkflowMiddlewareDelegate> Create() =>
        next => async context =>
        {
            var definitionId = context.Workflow.Identity.DefinitionId;
            MarkingRunHold.Remember(definitionId, context.Input, context.Properties);
            MarkingRunHold.RememberSweep(definitionId, context.Input, context.Properties);
            await next(context).ConfigureAwait(false);
        };
}

/// <summary>Story 41-11 — records on the item run that its labels were confirmed written (<see cref="MarkingRunHold.LabelsWrittenKey"/>).</summary>
[Activity("Tamma.TechDebt", "Remember Labels Written", "Record that this run's triage labels were written", Kind = ActivityKind.Action)]
public class RememberLabelsWrittenActivity : CodeActivity
{
    [JsonConstructor]
    public RememberLabelsWrittenActivity() { }

    protected override void Execute(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties[MarkingRunHold.LabelsWrittenKey] = true;
}
