using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — the issues of one repository that a triage run is working on now: a running
/// <c>tech-debt-item-triage</c> or <c>triage-item-cycle</c> (issue-triage's run). Both add
/// <c>tamma:triaging</c>, so an issue marked but not in this set was left marked by a run that
/// died, and the sweep triages it again. <see cref="Known"/> is false when the runs could not be
/// read; the sweep then respects every mark, so an issue is never triaged twice. A run's issue is
/// read from the hold it recorded when it started (<see cref="MarkingRunHold"/>): Elsa does not save
/// a run's inputs.
/// </summary>
[Activity("Tamma.TechDebt", "Find Active Triage Runs",
    "The issues a triage run is working on now, for one repository",
    Kind = ActivityKind.Task)]
public class FindActiveDebtRunsActivity : TammaAsyncActivity
{
    /// <summary>The runs that mark an issue tamma:triaging.</summary>
    public static readonly IReadOnlyList<string> MarkingDefinitionIds = new[] { ItemDefinitionId, CycleDefinitionId };

    public const string ItemDefinitionId = "tech-debt-item-triage";
    public const string CycleDefinitionId = "triage-item-cycle";

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id")]
    public Input<string> TenantId { get; set; } = default!;

    [Input(Description = "The fetched issues (JSON array of DebtIssue); only marked ones are looked up")]
    public Input<string> CandidatesJson { get; set; } = default!;

    [Output(Description = "JSON array of the issue numbers a run is working on now")]
    public Output<string> ActiveIssuesJson { get; set; } = default!;

    [Output(Description = "False when the runs could not be read")]
    public Output<bool> Known { get; set; } = default!;

    [JsonConstructor]
    public FindActiveDebtRunsActivity() { }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        Logger ??= context.GetService<ILogger<FindActiveDebtRunsActivity>>();
        var repository = Repository.GetOrDefault(context) ?? "";
        var tenant = TenantId.GetOrDefault(context) ?? "";
        var marked = FetchDebtIssuesActivity.ReadIssues(CandidatesJson.GetOrDefault(context))
            .Where(i => i.Labels.Any(l => string.Equals(l, Tamma.Core.Documents.Types.TriageLabels.Triaging, StringComparison.OrdinalIgnoreCase)))
            .Select(i => i.Number)
            .ToHashSet();
        if (marked.Count == 0)
        {
            // Nothing is marked, so there is nothing a run could be holding.
            Set(context, Array.Empty<int>());
            return;
        }
        var store = context.GetService<IWorkflowInstanceStore>();
        if (store is null)
        {
            Set(context, null);
            return;
        }
        try
        {
            var now = DateTimeOffset.UtcNow;
            var maxWait = MarkingRunHold.MaxWait(context.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
            var active = new SortedSet<int>();

            // The sweep's own item runs are named for their tenant, repository and issue, so only
            // this repository's marked issues are read.
            // Known gap, accepted (no real users yet, so no migration): a run started before the
            // strict repository key (RepositoryName.Key) carries an older name and is not found here.
            var itemRuns = await store.FindManyAsync(new WorkflowInstanceFilter
            {
                DefinitionId = ItemDefinitionId,
                WorkflowStatus = WorkflowStatus.Running,
                Names = marked.Select(n => MarkingRunHold.RunName(tenant, repository, n)).ToList(),
            }, context.CancellationToken);
            var held = new Dictionary<string, int>();
            foreach (var run in itemRuns)
                if (MarkingRunHold.TryRead(run.WorkflowState?.Properties, repository, tenant, out var n) && marked.Contains(n))
                    held[run.Id] = n;
            var liveItems = await MarkingRunHold.LiveRunsAsync(store,
                itemRuns.Where(r => held.ContainsKey(r.Id)).Select(r => new MarkingRunHold.RunState(r.Id, r.Status, r.SubStatus, r.UpdatedAt)),
                now, maxWait, context.CancellationToken);
            foreach (var id in liveItems)
                active.Add(held[id]);

            // issue-triage's runs are not named; their summaries (no state) are read first, and the
            // full run only for the live ones (a waiting run counts while a child run it waits on is live).
            var cycleSummaries = await store.SummarizeManyAsync(new WorkflowInstanceFilter
            {
                DefinitionId = CycleDefinitionId,
                WorkflowStatus = WorkflowStatus.Running,
            }, context.CancellationToken);
            var liveCycleIds = (await MarkingRunHold.LiveRunsAsync(store,
                cycleSummaries.Select(s => new MarkingRunHold.RunState(s.Id, s.Status, s.SubStatus, s.UpdatedAt ?? s.CreatedAt)),
                now, maxWait, context.CancellationToken)).ToList();
            if (liveCycleIds.Count > 0)
            {
                var cycles = await store.FindManyAsync(new WorkflowInstanceFilter { Ids = liveCycleIds }, context.CancellationToken);
                foreach (var run in cycles)
                    if (run.Status == WorkflowStatus.Running && MarkingRunHold.TryRead(run.WorkflowState?.Properties, repository, tenant, out var n) && marked.Contains(n))
                        active.Add(n);
            }
            Set(context, active);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.LogWarning(ex, "The active triage runs for {Repo} could not be read; every tamma:triaging mark is respected", repository);
            Set(context, null);
        }
    }

    private void Set(ActivityExecutionContext context, IReadOnlyCollection<int>? active)
    {
        ActiveIssuesJson.Set(context, JsonSerializer.Serialize(active ?? Array.Empty<int>()));
        Known.Set(context, active is not null);
    }

    /// <summary>Read the active set back; <c>null</c> when it is not known.</summary>
    public static IReadOnlySet<int>? ReadActive(string? json, bool known)
    {
        if (!known) return null;
        try
        {
            return new HashSet<int>(JsonSerializer.Deserialize<int[]>(string.IsNullOrWhiteSpace(json) ? "[]" : json) ?? Array.Empty<int>());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The issue a running marking run holds, from the inputs it was started with: it must be one
    /// of <see cref="MarkingDefinitionIds"/>, for <paramref name="repository"/> (any case) and
    /// <paramref name="tenantId"/>, with an issue number in its item JSON.
    /// </summary>
    public static bool TryReadRunIssue(string? definitionId, IDictionary<string, object>? input, string repository, string tenantId, out int issueNumber)
    {
        issueNumber = 0;
        if (!TryReadRunIssue(definitionId, input, out var runRepository, out var runTenant, out var number)) return false;
        if (!MarkingRunHold.SameRepository(runRepository, repository)) return false;
        if (!string.Equals(runTenant.Trim(), tenantId.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        issueNumber = number;
        return true;
    }

    /// <summary>The repository, tenant and issue number a marking run was started with.</summary>
    public static bool TryReadRunIssue(string? definitionId, IDictionary<string, object>? input,
        out string repository, out string tenantId, out int issueNumber)
    {
        repository = tenantId = "";
        issueNumber = 0;
        if (input is null || definitionId is null || !MarkingDefinitionIds.Contains(definitionId)) return false;
        var lookup = new Dictionary<string, object>(input, StringComparer.OrdinalIgnoreCase);
        var runRepository = Text(lookup, "repository");
        var runTenant = Text(lookup, "tenantId");
        if (string.IsNullOrWhiteSpace(runRepository) || string.IsNullOrWhiteSpace(runTenant)) return false;
        var itemJson = Text(lookup, definitionId == "tech-debt-item-triage" ? "debtItemJson" : "itemJson");
        if (string.IsNullOrWhiteSpace(itemJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(itemJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "number", StringComparison.OrdinalIgnoreCase)
                    && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n) && n > 0)
                {
                    repository = runRepository;
                    tenantId = runTenant;
                    issueNumber = n;
                    return true;
                }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(IDictionary<string, object> input, string key)
        => input.TryGetValue(key, out var v) ? v switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => v.ToString(),
        } : null;
}
