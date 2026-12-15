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
using Tamma.Activities.Documents;
using Tamma.Activities.TechDebt;
using Tamma.Core.Documents.Resume;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-11 — the scheduled tech-debt sweep (<c>tech-debt-triage</c>, the id
/// <c>SchedulableDefinitions</c> reserves for it). It reads the repository's open issues
/// labelled <c>tech-debt</c> or <c>known-issue</c> (the labels <c>file_issue</c> files deferred
/// review findings under), and for each one triage has not handled yet:
///
/// <code>
/// fetch → select (skip handled, highest filed priority first, at most maxItems)
///   → per item: tech-debt-item-triage (reviewed TriageDecision) → write labels
///       accepted          → tamma: kind + priority + automation (replacing the filed priority)
///       not accepted      → tamma:needs-human
///   → TECH_DEBT.SWEEP.COMPLETED
/// </code>
///
/// <para><b>Fail closed per item:</b> an item whose decision is not accepted, or whose labels
/// cannot be written, records <c>TECH_DEBT.SWEEP.ITEM_FAILED</c> and the sweep moves on. A read
/// failure fails the whole sweep loudly (<c>TECH_DEBT.SWEEP.FAILED</c>) and never reads as "no
/// debt".</para>
///
/// <para><b>Idempotent:</b> labels record what is done, the same rule <c>issue-triage</c> uses,
/// so the two sweeps never triage one issue twice. Each item's lifecycle is keyed by repository
/// and issue number, so a sweep that crashed after a decision was accepted reuses it.</para>
///
/// <para>Inputs: <c>repository</c> (owner/name), <c>tenantId</c> (set by the scheduler),
/// <c>maxItems</c> (optional, default <see cref="TechDebtTriage.DefaultMaxItems"/>).</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class TechDebtTriageWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = "tech-debt-triage";
    private const string TriageDecisionDocumentType = "triage-decision";

    private static readonly Regex OwnerName = new(@"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$", RegexOptions.CultureInvariant);

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Tech-Debt Triage Sweep";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Triage the open tech-debt and known-issue issues of a repository and label them";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var maxItems = builder.WithVariable<int>("MaxItems", TechDebtTriage.DefaultMaxItems).Persisted();

        var fetchedJson = builder.WithVariable<string>("FetchedJson", "[]").Persisted();
        var fetchFailure = builder.WithVariable<string>("FetchFailure", "").Persisted();
        var itemsJson = builder.WithVariable<string>("ItemsJson", "[]").Persisted();
        var itemCount = builder.WithVariable<int>("ItemCount", 0).Persisted();
        var alreadyHandled = builder.WithVariable<int>("AlreadyHandled", 0).Persisted();
        var leftForNextRun = builder.WithVariable<int>("LeftForNextRun", 0).Persisted();
        var index = builder.WithVariable<int>("ItemIndex", 0).Persisted();
        var triaged = builder.WithVariable<int>("Triaged", 0).Persisted();
        var failed = builder.WithVariable<int>("Failed", 0).Persisted();
        var sweepFailure = builder.WithVariable<string>("SweepFailure", "").Persisted();

        var currentJson = builder.WithVariable<string>("CurrentIssueJson", "{}").Persisted();
        var currentNumber = builder.WithVariable<int>("CurrentNumber", 0).Persisted();
        var currentIssueId = builder.WithVariable<string>("CurrentIssueId", "").Persisted();
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson = builder.WithVariable<string>().Persisted();
        var reused = builder.WithVariable<bool>("Reused", false).Persisted();
        var itemResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var itemAccepted = builder.WithVariable<bool>("ItemAccepted", false).Persisted();
        var itemDocumentId = builder.WithVariable<string>("ItemDocumentId", "").Persisted();
        var itemFailure = builder.WithVariable<string>("ItemFailure", "").Persisted();
        var addLabels = builder.WithVariable<string[]>("AddLabels", Array.Empty<string>()).Persisted();
        var removeLabels = builder.WithVariable<string[]>("RemoveLabels", Array.Empty<string>()).Persisted();
        var message = builder.WithVariable<string>("Message", "").Persisted();
        var labelResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // ── Read inputs ────────────────────────────────────────────────
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                maxItems.Set(ctx, TechDebtTriage.ClampMaxItems(ReadInt(ctx.GetInput<object>("maxItems"))));
                return (object)(ctx.GetInput<string>("repository") ?? "").Trim();
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var repoPresent = new FlowDecision(ctx => IsOwnerName(repository.Get(ctx)))
        { Id = "RepoPresent", Name = "Repository Given?" };
        repoPresent.SetDisplayText("Repository Given?");

        var setNoRepo = SetFailure("SetNoRepository", "Set No-Repository Failure", sweepFailure,
            _ => "No repository (owner/name) was given to the sweep.");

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
        };
        fetch.SetDisplayText("Fetch Debt Issues");

        var setFetchFailed = SetFailure("SetFetchFailed", "Set Fetch Failure", sweepFailure,
            ctx => string.IsNullOrWhiteSpace(fetchFailure.Get(ctx)) ? "The debt issues could not be read." : fetchFailure.Get(ctx)!);

        var select = new SetVariable
        {
            Id = "SelectItems", Name = "Select Items",
            Variable = itemsJson,
            Value = new(ctx =>
            {
                var selection = TechDebtTriage.Select(FetchDebtIssuesActivity.ReadIssues(fetchedJson.Get(ctx)), maxItems.Get(ctx));
                itemCount.Set(ctx, selection.Items.Count);
                alreadyHandled.Set(ctx, selection.AlreadyHandled);
                leftForNextRun.Set(ctx, selection.LeftForNextRun);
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
                currentIssueId.Set(ctx, issue is null ? "" : TechDebtTriage.ItemIssueId(repository.Get(ctx) ?? "", issue.Number));
                return (object)(issue is null ? "{}" : JsonSerializer.Serialize(issue));
            })
        };
        extract.SetDisplayText("Extract Current Item");

        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => currentIssueId.Get(ctx)),
            DocumentType = new(TriageDecisionDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => currentIssueId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var readPosition = new SetVariable
        {
            Id = "ReadPosition", Name = "Read Re-Entry Position",
            Variable = reused,
            Value = new(ctx => (object)(DocumentLifecycleHelper.DeserializeReEntryPosition(reEntryPositionJson.Get(ctx))?.ResumeAt
                                        == LifecycleResumeStage.Complete))
        };
        readPosition.SetDisplayText("Read Re-Entry Position");

        var dispatchItem = new DispatchWorkflow
        {
            Id = "DispatchItemTriage", Name = "Triage One Item",
            WorkflowDefinitionId = new(TechDebtItemTriageWorkflow.WorkflowDefinitionId),
            Input = new(ctx => (IDictionary<string, object>?)new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["debtItemJson"] = ItemJsonOf(currentJson.Get(ctx)),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(itemResult),
        };
        dispatchItem.SetDisplayText("Triage One Item");

        var readItem = new SetVariable
        {
            Id = "ReadItemResult", Name = "Read Item Result",
            Variable = itemAccepted,
            Value = new(ctx =>
            {
                var result = itemResult.Get(ctx);
                var accepted = ReadBool(result, "accepted");
                itemDocumentId.Set(ctx, ReadString(result, "documentId"));
                itemFailure.Set(ctx, accepted ? "" : NonEmpty(ReadString(result, "failureDetail"), "the triage decision was not accepted"));
                var labels = IssueLabels(currentJson.Get(ctx));
                var change = TechDebtTriage.LabelChange(accepted, ReadString(result, "documentJson"), labels);
                addLabels.Set(ctx, change.Add.ToArray());
                removeLabels.Set(ctx, change.Remove.ToArray());
                message.Set(ctx, TechDebtTriage.Message(accepted, change.Add));
                return (object)accepted;
            })
        };
        readItem.SetDisplayText("Read Item Result");

        var applyLabels = new DispatchWorkflow
        {
            Id = "ApplyLabels", Name = "Write Triage Labels",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => (IDictionary<string, object>?)new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = currentNumber.Get(ctx),
                ["message"] = message.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["addLabels"] = addLabels.Get(ctx) ?? Array.Empty<string>(),
                ["removeLabels"] = removeLabels.Get(ctx) ?? Array.Empty<string>(),
            }),
            WaitForCompletion = new(true),
            Result = new(labelResult),
        };
        applyLabels.SetDisplayText("Write Triage Labels");

        var labelsWritten = new FlowDecision(ctx => SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(labelResult.Get(ctx)))
        { Id = "LabelsWritten", Name = "Labels Written?" };
        labelsWritten.SetDisplayText("Labels Written?");

        var acceptedGate = new FlowDecision(ctx => itemAccepted.Get(ctx))
        { Id = "ItemAccepted", Name = "Decision Accepted?" };
        acceptedGate.SetDisplayText("Decision Accepted?");

        var countTriaged = Count("CountTriaged", "Count Triaged", triaged);
        var countNotAccepted = Count("CountNotAccepted", "Count Not Accepted", failed);
        var setLabelsFailed = new SetVariable
        {
            Id = "SetLabelsFailed", Name = "Set Labels-Failed Reason",
            Variable = itemFailure,
            Value = new(ctx =>
            {
                failed.Set(ctx, failed.Get(ctx) + 1);
                var reason = ReadString(labelResult.Get(ctx), "exitReason");
                return (object)$"the labels could not be written ({NonEmpty(reason, "issue-update-failed")})";
            })
        };
        setLabelsFailed.SetDisplayText("Set Labels-Failed Reason");

        var emitItem = Emit("EmitItem", "Emit TECH_DEBT.SWEEP.ITEM", TechDebtTriage.Events.Item,
            repository, tenantId, currentNumber, ctx => new Dictionary<string, object?>
            {
                ["documentId"] = itemDocumentId.Get(ctx),
                ["labels"] = addLabels.Get(ctx),
                ["reused"] = reused.Get(ctx),
            });

        var emitItemFailed = Emit("EmitItemFailed", "Emit TECH_DEBT.SWEEP.ITEM_FAILED", TechDebtTriage.Events.ItemFailed,
            repository, tenantId, currentNumber, ctx => new Dictionary<string, object?>
            {
                ["reason"] = itemFailure.Get(ctx),
                ["documentId"] = itemDocumentId.Get(ctx),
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
                ["triaged"] = triaged.Get(ctx),
                ["failed"] = failed.Get(ctx),
                ["alreadyHandled"] = alreadyHandled.Get(ctx),
                ["leftForNextRun"] = leftForNextRun.Get(ctx),
                ["maxItems"] = maxItems.Get(ctx),
            });

        var emitSweepFailed = Emit("EmitSweepFailed", "Emit TECH_DEBT.SWEEP.FAILED", TechDebtTriage.Events.SweepFailed,
            repository, tenantId, null, ctx => new Dictionary<string, object?> { ["reason"] = sweepFailure.Get(ctx) });

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(string.IsNullOrEmpty(sweepFailure.Get(ctx)) ? "completed" : "failed")) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutTriaged", OutputName = new("triaged"), OutputValue = new(ctx => (object)triaged.Get(ctx)) }, "Output triaged"),
                WithLabel(new SetOutput { Id = "OutFailed", OutputName = new("failed"), OutputValue = new(ctx => (object)failed.Get(ctx)) }, "Output failed"),
                WithLabel(new SetOutput { Id = "OutLeft", OutputName = new("leftForNextRun"), OutputValue = new(ctx => (object)leftForNextRun.Get(ctx)) }, "Output leftForNextRun"),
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
                readInputs, repoPresent, setNoRepo, emitStarted, fetch, setFetchFailed, select, hasMore,
                extract, computeReEntry, readPosition, dispatchItem, readItem, applyLabels, labelsWritten,
                acceptedGate, countTriaged, countNotAccepted, setLabelsFailed, emitItem, emitItemFailed, next,
                emitCompleted, emitSweepFailed, setOutputs,
            },
            Connections =
            {
                new(readInputs, repoPresent),
                new(new FlowEndpoint(repoPresent, "False"), new FlowEndpoint(setNoRepo)),
                new(setNoRepo, emitSweepFailed),
                new(new FlowEndpoint(repoPresent, "True"), new FlowEndpoint(emitStarted)),
                new(emitStarted, fetch),
                new(new FlowEndpoint(fetch, "Failure"), new FlowEndpoint(setFetchFailed)),
                new(setFetchFailed, emitSweepFailed),
                new(new FlowEndpoint(fetch, "Success"), new FlowEndpoint(select)),
                new(select, hasMore),

                new(new FlowEndpoint(hasMore, "True"), new FlowEndpoint(extract)),
                new(extract, computeReEntry),
                new(computeReEntry, readPosition),
                new(readPosition, dispatchItem),
                new(dispatchItem, readItem),
                new(readItem, applyLabels),
                new(applyLabels, labelsWritten),
                new(new FlowEndpoint(labelsWritten, "True"), new FlowEndpoint(acceptedGate)),
                new(new FlowEndpoint(acceptedGate, "True"), new FlowEndpoint(countTriaged)),
                new(countTriaged, emitItem),
                new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(countNotAccepted)),
                new(countNotAccepted, emitItemFailed),
                new(new FlowEndpoint(labelsWritten, "False"), new FlowEndpoint(setLabelsFailed)),
                new(setLabelsFailed, emitItemFailed),
                // Every item outcome moves on to the next item: one failure never ends the sweep.
                new(emitItem, next),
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

    private static IReadOnlyList<string> IssueLabels(string? issueJson)
    {
        try
        {
            return (string.IsNullOrWhiteSpace(issueJson) ? null : JsonSerializer.Deserialize<DebtIssue>(issueJson))?.Labels
                   ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static int ReadInt(object? raw) => raw switch
    {
        int i => i,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var v) => v,
        _ => int.TryParse(raw?.ToString(), out var p) ? p : 0,
    };

    private static bool ReadBool(IDictionary<string, object>? result, string key)
    {
        if (result is null || !result.TryGetValue(key, out var v)) return false;
        return v switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(v?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
    }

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
