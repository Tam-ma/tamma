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

    /// <summary>
    /// How long an item run's decision gate waits for a person (the lifecycle default decision
    /// window, <c>LifecycleBindingHelper.DefaultDecisionExpiryMinutes</c>; a test keeps them equal).
    /// </summary>
    public static readonly TimeSpan ItemDecisionWindow = TimeSpan.FromHours(24);

    /// <summary>How long past <see cref="ItemDecisionWindow"/> a waiting run still holds its issue at least.</summary>
    public static readonly TimeSpan DecisionWindowMargin = TimeSpan.FromHours(2);

    /// <summary>
    /// How long a waiting run holds its issue: the configured <c>TechDebt:MaxWaitHours</c>
    /// (<see cref="DefaultMaxWait"/> when unset or not positive), but never less than
    /// <see cref="ItemDecisionWindow"/> plus <see cref="DecisionWindowMargin"/>. A run at its gate
    /// was saved when the gate opened, and a person can decide until the window ends; a shorter
    /// limit would let a sweep take the issue while the decision is still open.
    /// </summary>
    public static TimeSpan MaxWait(Microsoft.Extensions.Configuration.IConfiguration? configuration)
    {
        var raw = configuration?["TechDebt:MaxWaitHours"];
        var configured = double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours) && hours > 0
            ? TimeSpan.FromHours(hours)
            : DefaultMaxWait;
        var floor = ItemDecisionWindow + DecisionWindowMargin;
        return configured > floor ? configured : floor;
    }

    /// <summary>The saved name of a sweep, so a sweep finds the other sweeps of its repository.</summary>
    public static string SweepName(string tenantId, string repository)
        => $"tech-debt-sweep:{tenantId.Trim().ToLowerInvariant()}:{NormalizeRepository(repository)}";

    /// <summary>The saved name of an item run, so the sweep can find the runs for its own issues.</summary>
    public static string RunName(string tenantId, string repository, int issueNumber)
        => $"tech-debt-item:{tenantId.Trim().ToLowerInvariant()}:{NormalizeRepository(repository)}#{issueNumber}";

    /// <summary>
    /// One spelling of a repository, so <c>Acme/App</c>, <c>https://github.com/acme/app.git</c> and
    /// <c>git@github.com:acme/app</c> name the same runs, while another host
    /// (<c>http://gitea:3000/acme/app</c>) or another nested group (<c>a/x/app</c> vs <c>b/x/app</c>)
    /// never shares a sweep lock or a hold (<see cref="Tamma.Core.Git.RepositoryName.Key"/>).
    /// </summary>
    public static string NormalizeRepository(string? repository) => Tamma.Core.Git.RepositoryName.Key(repository);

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

    /// <summary>
    /// How deep <see cref="LiveRunsAsync"/> follows a chain of waiting runs: only a guard against a
    /// runaway walk. Real chains are about 6 links (triage-item-cycle → AC authoring →
    /// document-lifecycle → document-review → review-panel → review-single-reviewer → llm-call).
    /// </summary>
    public const int MaxChildDepth = 32;

    /// <summary>What the live check needs of a run.</summary>
    public readonly record struct RunState(string Id, WorkflowStatus Status, WorkflowSubStatus SubStatus, DateTimeOffset UpdatedAt);

    /// <summary>
    /// The runs among <paramref name="runs"/> still working, counting the runs they wait on. A run
    /// within <see cref="IsLive(WorkflowSubStatus, DateTimeOffset, DateTimeOffset, TimeSpan)"/> is
    /// live. A waiting run past it is still live while one of its running child runs (by parent
    /// instance id) is live, checked the same way down the chain: an item run waits on its document
    /// lifecycle, which drafts and reviews with no round limit before its own gate opens, and the
    /// item run is not saved meanwhile. The age limit applies only when no child is live, so a run
    /// whose child was lost in a restart still stops counting.
    /// <para>
    /// The chain is walked level by level: one store read per level for every waiting run at that
    /// level (Elsa's run summaries carry no parent id, so full runs are read). Runs already seen are
    /// skipped, and <see cref="MaxChildDepth"/> stops a runaway walk.
    /// </para>
    /// </summary>
    public static async Task<IReadOnlySet<string>> LiveRunsAsync(IWorkflowInstanceStore store, IEnumerable<RunState> runs,
        DateTimeOffset now, TimeSpan maxWait, CancellationToken ct)
    {
        var live = new HashSet<string>();
        var visited = new HashSet<string>();
        var rootOf = new Dictionary<string, string>();
        // A run that is both one of the runs asked about and another's child is walked once, under
        // its own root; its parent's root then counts as live when that run turns out live.
        var follows = new List<(string Root, string Other)>();
        foreach (var run in runs)
        {
            if (run.Status != WorkflowStatus.Running || !visited.Add(run.Id)) continue;
            if (IsLive(run.SubStatus, run.UpdatedAt, now, maxWait)) live.Add(run.Id);
            else if (run.SubStatus == WorkflowSubStatus.Suspended) rootOf[run.Id] = run.Id;
        }

        var frontier = rootOf.Keys.ToList();
        for (var depth = 0; frontier.Count > 0 && depth < MaxChildDepth; depth++)
        {
            var children = await store.FindManyAsync(new WorkflowInstanceFilter
            {
                ParentWorkflowInstanceIds = frontier,
                WorkflowStatus = WorkflowStatus.Running,
            }, ct).ConfigureAwait(false);
            var next = new List<string>();
            foreach (var child in children)
            {
                if (child.ParentWorkflowInstanceId is not { } parent || !rootOf.TryGetValue(parent, out var root)
                    || live.Contains(root))
                    continue;
                if (!visited.Add(child.Id))
                {
                    // Seen already: as one of the runs asked about, or under another root.
                    if (live.Contains(child.Id)) live.Add(root);
                    else if (rootOf.TryGetValue(child.Id, out var otherRoot) && otherRoot != root) follows.Add((root, otherRoot));
                    continue;
                }
                if (IsLive(child.SubStatus, child.UpdatedAt, now, maxWait)) live.Add(root);
                else if (child.SubStatus == WorkflowSubStatus.Suspended)
                {
                    rootOf[child.Id] = root;
                    next.Add(child.Id);
                }
            }
            frontier = next.Where(id => !live.Contains(rootOf[id])).ToList();
        }
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (root, other) in follows)
                if (live.Contains(other) && live.Add(root)) changed = true;
        }
        return live;
    }

    /// <summary><see cref="LiveRunsAsync"/> for one stored run.</summary>
    public static async Task<bool> IsLiveAsync(IWorkflowInstanceStore store, WorkflowInstance instance, DateTimeOffset now, TimeSpan maxWait, CancellationToken ct)
        => (await LiveRunsAsync(store, new[] { new RunState(instance.Id, instance.Status, instance.SubStatus, instance.UpdatedAt) }, now, maxWait, ct)
            .ConfigureAwait(false)).Contains(instance.Id);

    internal static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether two spellings name the same repository (<see cref="NormalizeRepository"/>).</summary>
    public static bool SameRepository(string a, string b) => Tamma.Core.Git.RepositoryName.Same(a, b);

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
