using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Expressions.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.TechDebt;
using Tamma.Core.Documents.Types;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-11 — the scheduled tech-debt sweep (<c>tech-debt-triage</c>, the id
/// <c>SchedulableDefinitions</c> reserves for it). It reads the repository's open issues
/// labelled <c>tech-debt</c> or <c>known-issue</c> (the labels <c>file_issue</c> files deferred
/// review findings under), and starts a triage run for each one triage has not handled yet:
///
/// <code>
/// fetch → find the issues a triage run holds now → select (skip handled; a tamma:triaging
///   mark with no active run is stale and the issue is triaged again; highest filed priority
///   first; at most maxItems)
///   → per item: mark tamma:triaging → start tech-debt-item-triage (no wait) → ITEM_STARTED
///               (a start that fails removes the mark → ITEM_FAILED)
///   → TECH_DEBT.SWEEP.COMPLETED (started, failed, alreadyHandled, staleMarks, leftForNextRun, truncated)
/// </code>
///
/// <para><b>Never held up by one item:</b> the sweep does not wait for an item run. Each item run
/// (<see cref="TechDebtItemTriageWorkflow"/>) writes its own labels when its decision is made, so
/// an item waiting for a person does not delay the others.</para>
///
/// <para><b>One owner per issue:</b> the <c>tamma:triaging</c> mark is written before the run
/// starts, so no other sweep picks the issue up while it runs; an item that cannot be marked is
/// not started (<c>TECH_DEBT.SWEEP.ITEM_FAILED</c>) and the sweep moves on. <c>issue-triage</c>
/// leaves debt issues to this sweep (<see cref="TechDebtTriage.IsDebtIssue"/>).</para>
///
/// <para><b>Fail loud:</b> a missing repository or tenant, or a failed read, fails the whole sweep
/// (<c>TECH_DEBT.SWEEP.FAILED</c>) and never reads as "no debt". A read that stopped at its page
/// limit is reported as <c>truncated</c>.</para>
///
/// <para>Inputs: <c>repository</c> (owner/name), <c>tenantId</c> (set by the scheduler or the
/// tenant start endpoint), <c>maxItems</c> (optional; by default every open item, up to
/// <see cref="TechDebtTriage.MaxItemsCap"/>).</para>
///
/// <para>No resume declaration: the sweep holds no document of its own. A rerun is safe because
/// the labels record what is done (a marked or triaged issue is skipped), and each item run
/// re-enters its own lifecycle.</para>
/// </summary>
public class TechDebtTriageWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = "tech-debt-triage";

    private static readonly Regex OwnerName = new(@"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$", RegexOptions.CultureInvariant);

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Tech-Debt Triage Sweep";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Start a triage run for each open tech-debt and known-issue issue of a repository";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var maxItems = builder.WithVariable<int>("MaxItems", TechDebtTriage.DefaultMaxItems).Persisted();

        var fetchedJson = builder.WithVariable<string>("FetchedJson", "[]").Persisted();
        var fetchFailure = builder.WithVariable<string>("FetchFailure", "").Persisted();
        var truncated = builder.WithVariable<bool>("Truncated", false).Persisted();
        var itemsJson = builder.WithVariable<string>("ItemsJson", "[]").Persisted();
        var itemCount = builder.WithVariable<int>("ItemCount", 0).Persisted();
        var alreadyHandled = builder.WithVariable<int>("AlreadyHandled", 0).Persisted();
        var leftForNextRun = builder.WithVariable<int>("LeftForNextRun", 0).Persisted();
        var staleMarks = builder.WithVariable<int>("StaleMarks", 0).Persisted();
        var activeJson = builder.WithVariable<string>("ActiveIssuesJson", "[]").Persisted();
        var activeKnown = builder.WithVariable<bool>("ActiveKnown", false).Persisted();
        var itemOutcome = builder.WithVariable<string>("ItemOutcome", "").Persisted();
        var startedInstanceId = builder.WithVariable<string>("StartedInstanceId", "").Persisted();
        var startFailure = builder.WithVariable<string>("StartFailure", "").Persisted();
        var unmarkResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var index = builder.WithVariable<int>("ItemIndex", 0).Persisted();
        var started = builder.WithVariable<int>("Started", 0).Persisted();
        var failed = builder.WithVariable<int>("Failed", 0).Persisted();
        var sweepFailure = builder.WithVariable<string>("SweepFailure", "").Persisted();
        var sweepOutcome = builder.WithVariable<string>("SweepOutcome", "").Persisted();
        var runningSweepId = builder.WithVariable<string>("RunningSweepId", "").Persisted();

        var currentJson = builder.WithVariable<string>("CurrentIssueJson", "{}").Persisted();
        var currentNumber = builder.WithVariable<int>("CurrentNumber", 0).Persisted();
        var itemFailure = builder.WithVariable<string>("ItemFailure", "").Persisted();
        var markResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // ── Read inputs ────────────────────────────────────────────────
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new(ctx =>
            {
                tenantId.Set(ctx, (ctx.GetInput<string>("tenantId") ?? "").Trim());
                maxItems.Set(ctx, TechDebtTriage.ClampMaxItems(ReadInt(ctx.GetInput<object>("maxItems"))));
                return (object)(ctx.GetInput<string>("repository") ?? "").Trim();
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var inputsPresent = new FlowDecision(ctx => IsOwnerName(repository.Get(ctx)) && !string.IsNullOrWhiteSpace(tenantId.Get(ctx)))
        { Id = "InputsPresent", Name = "Repository And Tenant Given?" };
        inputsPresent.SetDisplayText("Repository And Tenant Given?");

        var setBadInputs = SetFailure("SetBadInputs", "Set Missing-Input Failure", sweepFailure,
            ctx => !IsOwnerName(repository.Get(ctx))
                ? "No repository (owner/name) was given to the sweep."
                : "No tenant was given to the sweep.");

        // One sweep per tenant and repository: a second one ends here without reading anything.
        var claim = new ClaimDebtSweepActivity
        {
            Id = "ClaimSweep", Name = "Claim Sweep",
            Repository = new(ctx => repository.Get(ctx) ?? ""),
            TenantId = new(ctx => tenantId.Get(ctx) ?? ""),
            RunningSweepId = new(runningSweepId),
        };
        claim.SetDisplayText("Claim Sweep");

        var setAlreadyRunning = new SetVariable
        {
            Id = "SetAlreadyRunning", Name = "Set Already-Running Reason",
            Variable = sweepFailure,
            Value = new(ctx =>
            {
                sweepOutcome.Set(ctx, "already-running");
                return (object)$"Another sweep of this repository is already running ({NonEmpty(runningSweepId.Get(ctx), "unknown")}).";
            })
        };
        setAlreadyRunning.SetDisplayText("Set Already-Running Reason");

        var emitStarted = Emit("EmitStarted", "Emit TECH_DEBT.SWEEP.STARTED", TechDebtTriage.Events.Started,
            repository, tenantId, null, ctx => new Dictionary<string, object?> { ["maxItems"] = maxItems.Get(ctx) });

        // ── Fetch and select ───────────────────────────────────────────
        var fetch = new FetchDebtIssuesActivity
        {
            Id = "FetchDebtIssues", Name = "Fetch Debt Issues",
            Repository = new(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            IssuesJson = new(fetchedJson),
            FailureReason = new(fetchFailure),
            Truncated = new(truncated),
        };
        fetch.SetDisplayText("Fetch Debt Issues");

        var setFetchFailed = SetFailure("SetFetchFailed", "Set Fetch Failure", sweepFailure,
            ctx => string.IsNullOrWhiteSpace(fetchFailure.Get(ctx)) ? "The debt issues could not be read." : fetchFailure.Get(ctx)!);

        var findActive = new FindActiveDebtRunsActivity
        {
            Id = "FindActiveRuns", Name = "Find Active Triage Runs",
            Repository = new(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CandidatesJson = new(ctx => fetchedJson.Get(ctx)),
            ActiveIssuesJson = new(activeJson),
            Known = new(activeKnown),
        };
        findActive.SetDisplayText("Find Active Triage Runs");

        var select = new SetVariable
        {
            Id = "SelectItems", Name = "Select Items",
            Variable = itemsJson,
            Value = new(ctx =>
            {
                var selection = TechDebtTriage.Select(
                    FetchDebtIssuesActivity.ReadIssues(fetchedJson.Get(ctx)), maxItems.Get(ctx),
                    FindActiveDebtRunsActivity.ReadActive(activeJson.Get(ctx), activeKnown.Get(ctx)));
                itemCount.Set(ctx, selection.Items.Count);
                alreadyHandled.Set(ctx, selection.AlreadyHandled);
                leftForNextRun.Set(ctx, selection.LeftForNextRun);
                staleMarks.Set(ctx, selection.StaleMarks);
                index.Set(ctx, 0);
                return (object)JsonSerializer.Serialize(selection.Items);
            })
        };
        select.SetDisplayText("Select Items");

        var hasMore = new FlowDecision(ctx => index.Get(ctx) < itemCount.Get(ctx))
        { Id = "HasMoreItems", Name = "More Items?" };
        hasMore.SetDisplayText("More Items?");

        // ── One item ───────────────────────────────────────────────────
        var extract = new SetVariable
        {
            Id = "ExtractItem", Name = "Extract Current Item",
            Variable = currentJson,
            Value = new(ctx =>
            {
                var items = FetchDebtIssuesActivity.ReadIssues(itemsJson.Get(ctx));
                var i = index.Get(ctx);
                var issue = i >= 0 && i < items.Count ? items[i] : null;
                currentNumber.Set(ctx, issue?.Number ?? 0);
                return (object)(issue is null ? "{}" : JsonSerializer.Serialize(issue));
            })
        };
        extract.SetDisplayText("Extract Current Item");

        var markTriaging = new DispatchWorkflow
        {
            Id = "MarkTriaging", Name = "Mark tamma:triaging",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => (IDictionary<string, object>?)new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = currentNumber.Get(ctx),
                ["message"] = "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["addLabels"] = new[] { TriageLabels.Triaging },
            }),
            WaitForCompletion = new(true),
            Result = new(markResult),
        };
        markTriaging.SetDisplayText("Mark tamma:triaging");

        var markerAdded = new FlowDecision(ctx => SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(markResult.Get(ctx)))
        { Id = "MarkerAdded", Name = "Marked?" };
        markerAdded.SetDisplayText("Marked?");

        var setMarkFailed = new SetVariable
        {
            Id = "SetMarkFailed", Name = "Set Mark-Failed Reason",
            Variable = itemFailure,
            Value = new(ctx =>
            {
                failed.Set(ctx, failed.Get(ctx) + 1);
                itemOutcome.Set(ctx, "mark-failed");
                var reason = ReadString(markResult.Get(ctx), "exitReason");
                return (object)$"the issue could not be marked {TriageLabels.Triaging}, so its triage was not started ({NonEmpty(reason, "issue-update-failed")})";
            })
        };
        setMarkFailed.SetDisplayText("Set Mark-Failed Reason");

        // Not waited for: the item run writes its own labels when its decision is made.
        var startItem = new StartDebtItemRunActivity
        {
            Id = "StartItemTriage", Name = "Start Item Triage",
            Repository = new(ctx => repository.Get(ctx) ?? ""),
            DebtItemJson = new(ctx => ItemJsonOf(currentJson.Get(ctx))),
            TenantId = new(ctx => tenantId.Get(ctx) ?? ""),
            IssueNumber = new(ctx => currentNumber.Get(ctx)),
            InstanceId = new(startedInstanceId),
            FailureReason = new(startFailure),
        };
        startItem.SetDisplayText("Start Item Triage");

        var setStartFailed = new SetVariable
        {
            Id = "SetStartFailed", Name = "Set Start-Failed Reason",
            Variable = itemFailure,
            Value = new(ctx =>
            {
                failed.Set(ctx, failed.Get(ctx) + 1);
                itemOutcome.Set(ctx, "start-failed");
                return (object)NonEmpty(startFailure.Get(ctx), "the triage run did not start");
            })
        };
        setStartFailed.SetDisplayText("Set Start-Failed Reason");

        // No run holds the issue, so its mark comes off; a later sweep may try it again. If this
        // write fails too, the next sweep sees a mark with no active run and triages it again.
        var unmark = new DispatchWorkflow
        {
            Id = "Unmark", Name = "Remove tamma:triaging",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => (IDictionary<string, object>?)new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = currentNumber.Get(ctx),
                ["message"] = "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["removeLabels"] = new[] { TriageLabels.Triaging },
            }),
            WaitForCompletion = new(true),
            Result = new(unmarkResult),
        };
        unmark.SetDisplayText("Remove tamma:triaging");

        var emitItemStarted = Emit("EmitItemStarted", "Emit TECH_DEBT.SWEEP.ITEM_STARTED", TechDebtTriage.Events.ItemStarted,
            repository, tenantId, currentNumber, ctx => new Dictionary<string, object?> { ["outcome"] = "started", ["instanceId"] = startedInstanceId.Get(ctx) });

        var countStarted = Count("CountStarted", "Count Started", started);

        var emitItemFailed = Emit("EmitItemFailed", "Emit TECH_DEBT.SWEEP.ITEM_FAILED", TechDebtTriage.Events.ItemFailed,
            repository, tenantId, currentNumber, ctx => new Dictionary<string, object?>
            {
                ["outcome"] = itemOutcome.Get(ctx),
                ["reason"] = itemFailure.Get(ctx),
                ["markRemoved"] = itemOutcome.Get(ctx) == "start-failed" && SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(unmarkResult.Get(ctx)),
            });

        var next = new SetVariable
        {
            Id = "NextItem", Name = "Next Item",
            Variable = index,
            Value = new(ctx => (object)(index.Get(ctx) + 1)),
        };
        next.SetDisplayText("Next Item");

        // ── End ────────────────────────────────────────────────────────
        var emitCompleted = Emit("EmitCompleted", "Emit TECH_DEBT.SWEEP.COMPLETED", TechDebtTriage.Events.Completed,
            repository, tenantId, null, ctx => new Dictionary<string, object?>
            {
                ["selected"] = itemCount.Get(ctx),
                ["started"] = started.Get(ctx),
                ["failed"] = failed.Get(ctx),
                ["alreadyHandled"] = alreadyHandled.Get(ctx),
                ["staleMarks"] = staleMarks.Get(ctx),
                ["leftForNextRun"] = leftForNextRun.Get(ctx),
                ["truncated"] = truncated.Get(ctx),
                ["maxItems"] = maxItems.Get(ctx),
            });

        var emitSweepFailed = Emit("EmitSweepFailed", "Emit TECH_DEBT.SWEEP.FAILED", TechDebtTriage.Events.SweepFailed,
            repository, tenantId, null, ctx => new Dictionary<string, object?>
            {
                ["outcome"] = NonEmpty(sweepOutcome.Get(ctx), "failed"),
                ["reason"] = sweepFailure.Get(ctx),
            });

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(string.IsNullOrEmpty(sweepFailure.Get(ctx)) ? "completed" : NonEmpty(sweepOutcome.Get(ctx), "failed"))) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutStarted", OutputName = new("started"), OutputValue = new(ctx => (object)started.Get(ctx)) }, "Output started"),
                WithLabel(new SetOutput { Id = "OutFailed", OutputName = new("failed"), OutputValue = new(ctx => (object)failed.Get(ctx)) }, "Output failed"),
                WithLabel(new SetOutput { Id = "OutLeft", OutputName = new("leftForNextRun"), OutputValue = new(ctx => (object)leftForNextRun.Get(ctx)) }, "Output leftForNextRun"),
                WithLabel(new SetOutput { Id = "OutTruncated", OutputName = new("truncated"), OutputValue = new(ctx => (object)truncated.Get(ctx)) }, "Output truncated"),
                WithLabel(new SetOutput { Id = "OutFailure", OutputName = new("failureReason"), OutputValue = new(ctx => (object)(sweepFailure.Get(ctx) ?? "")) }, "Output failureReason"),
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        var flowchart = new Flowchart
        {
            Id = "TechDebtTriageFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsPresent, setBadInputs, claim, setAlreadyRunning, emitStarted, fetch, setFetchFailed, findActive, select, hasMore,
                extract, markTriaging, markerAdded, setMarkFailed, startItem, countStarted, emitItemStarted,
                setStartFailed, unmark, emitItemFailed, next,
                emitCompleted, emitSweepFailed, setOutputs,
            },
            Connections =
            {
                new(readInputs, inputsPresent),
                new(new FlowEndpoint(inputsPresent, "False"), new FlowEndpoint(setBadInputs)),
                new(setBadInputs, emitSweepFailed),
                new(new FlowEndpoint(inputsPresent, "True"), new FlowEndpoint(claim)),
                new(new FlowEndpoint(claim, "Claimed"), new FlowEndpoint(emitStarted)),
                new(new FlowEndpoint(claim, "Busy"), new FlowEndpoint(setAlreadyRunning)),
                new(setAlreadyRunning, emitSweepFailed),
                new(emitStarted, fetch),
                new(new FlowEndpoint(fetch, "Failure"), new FlowEndpoint(setFetchFailed)),
                new(setFetchFailed, emitSweepFailed),
                new(new FlowEndpoint(fetch, "Success"), new FlowEndpoint(findActive)),
                new(findActive, select),
                new(select, hasMore),

                new(new FlowEndpoint(hasMore, "True"), new FlowEndpoint(extract)),
                new(extract, markTriaging),
                new(markTriaging, markerAdded),
                new(new FlowEndpoint(markerAdded, "True"), new FlowEndpoint(startItem)),
                new(new FlowEndpoint(startItem, "Success"), new FlowEndpoint(countStarted)),
                new(countStarted, emitItemStarted),
                new(new FlowEndpoint(startItem, "Failure"), new FlowEndpoint(setStartFailed)),
                new(setStartFailed, unmark),
                new(unmark, emitItemFailed),
                new(new FlowEndpoint(markerAdded, "False"), new FlowEndpoint(setMarkFailed)),
                new(setMarkFailed, emitItemFailed),
                // Every item moves on to the next item: one failure never ends the sweep.
                new(emitItemStarted, next),
                new(emitItemFailed, next),
                new(next, hasMore),

                new(new FlowEndpoint(hasMore, "False"), new FlowEndpoint(emitCompleted)),
                new(emitCompleted, setOutputs),
                new(emitSweepFailed, setOutputs),
            }
        };
        FlowJoins.WaitAny(flowchart, emitItemFailed, next, emitSweepFailed, setOutputs);
        builder.Root = flowchart;
    }

    /// <summary>True for an <c>owner/name</c> repository.</summary>
    internal static bool IsOwnerName(string? repository)
        => !string.IsNullOrWhiteSpace(repository) && OwnerName.IsMatch(repository.Trim());

    private static string ItemJsonOf(string? issueJson)
    {
        try
        {
            var issue = string.IsNullOrWhiteSpace(issueJson) ? null : JsonSerializer.Deserialize<DebtIssue>(issueJson);
            return issue is null ? "" : TechDebtTriage.ItemJson(issue);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static int ReadInt(object? raw) => raw switch
    {
        int i => i,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var v) => v,
        _ => int.TryParse(raw?.ToString(), out var p) ? p : 0,
    };

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    private static string NonEmpty(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static SetVariable SetFailure(string id, string name, Variable<string> failure, Func<ExpressionExecutionContext, string> reason)
    {
        var node = new SetVariable { Id = id, Name = name, Variable = failure, Value = new(ctx => (object)reason(ctx)) };
        node.SetDisplayText(name);
        return node;
    }

    private static SetVariable Count(string id, string name, Variable<int> counter)
    {
        var node = new SetVariable { Id = id, Name = name, Variable = counter, Value = new(ctx => (object)(counter.Get(ctx) + 1)) };
        node.SetDisplayText(name);
        return node;
    }

    private static EmitTechDebtEventActivity Emit(
        string id, string label, string type, Variable<string> repository, Variable<string> tenantId,
        Variable<int>? issueNumber, Func<ExpressionExecutionContext, Dictionary<string, object?>> data)
    {
        var emit = new EmitTechDebtEventActivity
        {
            Id = id, Name = label,
            EventType = new(type),
            Repository = new(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            IssueNumber = new(ctx => issueNumber?.Get(ctx) ?? 0),
            Data = new(ctx => (IDictionary<string, object?>?)data(ctx)),
        };
        emit.SetDisplayText(label);
        return emit;
    }
}
