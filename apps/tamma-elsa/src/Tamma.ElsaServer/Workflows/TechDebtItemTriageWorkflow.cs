using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.Documents;
using Tamma.Activities.TechDebt;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-11 — triage one tech-debt or known-issue issue. A thin binding over
/// <see cref="DocumentLifecycleWorkflow"/>: the architect drafts a typed
/// <see cref="Tamma.Core.Documents.Types.TriageDecision"/> on the
/// <c>(architect, triage-tech-debt)</c> cell, the triage panel reviews it, and the accept gate
/// decides. The lifecycle key is <see cref="TechDebtTriage.ItemIssueId"/> (repository and issue
/// number), so a repeat run reuses an accepted decision instead of drafting a new one.
///
/// <para>Started by <see cref="TechDebtTriageWorkflow"/>, which marks the issue
/// <c>tamma:triaging</c> first and does not wait. When the lifecycle ends, this run writes the
/// issue's labels itself (<see cref="TechDebtTriage.LabelChange"/>), always removing the mark:
/// accepted → the decision's labels; not accepted → <c>tamma:needs-human</c>; a failed run →
/// <c>tamma:error</c>. It records <c>TECH_DEBT.SWEEP.ITEM</c> for a triaged issue,
/// <c>TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN</c> for a decision that went to a person, and
/// <c>TECH_DEBT.SWEEP.ITEM_FAILED</c> otherwise (a failed run, labels that could not be written, an
/// item with no issue); every item event carries an <c>outcome</c>. A run that faults or is
/// cancelled is cleaned up by <c>TechDebtRunEndedHandler</c>.
/// The accept gate waits at most <see cref="LifecycleBindingHelper.DefaultDecisionExpiryMinutes"/>
/// minutes; an unanswered decision ends as not accepted.</para>
///
/// <para>Inputs: <c>repository</c>, <c>debtItemJson</c> (<see cref="TechDebtTriage.ItemJson"/>),
/// <c>tenantId</c>. Outputs: <c>accepted</c>, <c>status</c>, <c>outcome</c>, <c>documentId</c>,
/// <c>documentJson</c> (the accepted decision; empty otherwise), <c>failureDetail</c>,
/// <c>labelsWritten</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class TechDebtItemTriageWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = "tech-debt-item-triage";
    private const string TriageDecisionDocumentType = "triage-decision";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Tech-Debt Item Triage";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Triage one tech-debt or known-issue issue into a reviewed TriageDecision via the document lifecycle";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var debtItemJson = builder.WithVariable<string>("DebtItemJson", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var issueId = builder.WithVariable<string>("IssueId", "").Persisted();

        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson = builder.WithVariable<string>().Persisted();

        var lifecycleResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var accepted = builder.WithVariable<bool>("Accepted", false).Persisted();
        var status = builder.WithVariable<string>("Status", "").Persisted();
        var outcome = builder.WithVariable<string>("Outcome", "").Persisted();
        var documentId = builder.WithVariable<string>("DocumentId", "").Persisted();
        var documentJson = builder.WithVariable<string>("DocumentJson", "").Persisted();
        var failureDetail = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var itemNumber = builder.WithVariable<int>("ItemNumber", 0).Persisted();
        var issueLabels = builder.WithVariable<string[]>("IssueLabels", Array.Empty<string>()).Persisted();
        var reused = builder.WithVariable<bool>("Reused", false).Persisted();
        var addLabels = builder.WithVariable<string[]>("AddLabels", Array.Empty<string>()).Persisted();
        var removeLabels = builder.WithVariable<string[]>("RemoveLabels", Array.Empty<string>()).Persisted();
        var message = builder.WithVariable<string>("Message", "").Persisted();
        var itemOutcome = builder.WithVariable<string>("ItemOutcome", "").Persisted();
        var labelResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new(ctx =>
            {
                var repo = (ctx.GetInput<string>("repository") ?? "").Trim();
                var item = ctx.GetInput<string>("debtItemJson") ?? "";
                debtItemJson.Set(ctx, item);
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                var number = ReadNumber(item);
                itemNumber.Set(ctx, number);
                issueLabels.Set(ctx, ReadLabels(item));
                issueId.Set(ctx, number > 0 && repo.Length > 0 ? TechDebtTriage.ItemIssueId(repo, number) : "");
                return (object)repo;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var inputsPresent = new FlowDecision(ctx => !string.IsNullOrEmpty(issueId.Get(ctx)))
        { Id = "InputsPresent", Name = "Inputs Present?" };
        inputsPresent.SetDisplayText("Inputs Present?");

        var setSkipped = new SetVariable
        {
            Id = "SetSkipped", Name = "Set Skipped",
            Variable = status,
            Value = new(ctx =>
            {
                failureDetail.Set(ctx, "missing repository or issue number");
                itemOutcome.Set(ctx, "skipped");
                return (object)"skipped";
            })
        };
        setSkipped.SetDisplayText("Set Skipped");

        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentType = new(TriageDecisionDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => issueId.Get(ctx)),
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

        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx => (IDictionary<string, object>?)BuildLifecycleInput(
                repository.Get(ctx) ?? "", debtItemJson.Get(ctx) ?? "", issueId.Get(ctx) ?? "", tenantId.Get(ctx) ?? "")),
            WaitForCompletion = new(true),
            Result = new(lifecycleResult),
        };
        dispatchLifecycle.SetDisplayText("Dispatch Document Lifecycle");

        var readExit = new SetVariable
        {
            Id = "ReadLifecycleExit", Name = "Read Lifecycle Exit",
            Variable = status,
            Value = new(ctx =>
            {
                var raw = lifecycleResult.Get(ctx);
                var exit = LifecycleBindingHelper.ReadLifecycleResult(raw);
                // The raw status, not the fail-closed read: a run that returned no status failed,
                // and must not read as a decision a person has to make.
                var runOutcome = TechDebtTriage.Classify(ReadString(raw, "status"), exit.Outcome);
                var ok = runOutcome == DebtItemOutcome.Accepted;
                itemOutcome.Set(ctx, TechDebtTriage.OutcomeWire(runOutcome));
                accepted.Set(ctx, ok);
                outcome.Set(ctx, exit.Outcome ?? "");
                documentId.Set(ctx, exit.DocumentId ?? "");
                documentJson.Set(ctx, ok ? exit.DocumentJson : "");
                failureDetail.Set(ctx, runOutcome switch
                {
                    DebtItemOutcome.Accepted => "",
                    DebtItemOutcome.NotAccepted => "the triage decision was not accepted: " + TriageBindingHelper.BuildFailureDetail(exit),
                    _ => "the triage run failed: " + TriageBindingHelper.BuildFailureDetail(exit),
                });
                var change = TechDebtTriage.LabelChange(runOutcome, ok ? exit.DocumentJson : null, issueLabels.Get(ctx) ?? Array.Empty<string>());
                addLabels.Set(ctx, change.Add.ToArray());
                removeLabels.Set(ctx, change.Remove.ToArray());
                message.Set(ctx, TechDebtTriage.Message(runOutcome, change.Add));
                return (object)exit.Status;
            })
        };
        readExit.SetDisplayText("Read Lifecycle Exit");

        var applyLabels = new DispatchWorkflow
        {
            Id = "ApplyLabels", Name = "Write Triage Labels",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => (IDictionary<string, object>?)new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = itemNumber.Get(ctx),
                ["message"] = message.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["addLabels"] = addLabels.Get(ctx) ?? Array.Empty<string>(),
                ["removeLabels"] = removeLabels.Get(ctx) ?? Array.Empty<string>(),
            }),
            WaitForCompletion = new(true),
            Result = new(labelResult),
        };
        applyLabels.SetDisplayText("Write Triage Labels");

        var labelsWrittenGate = new FlowDecision(ctx => SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(labelResult.Get(ctx)))
        { Id = "LabelsWritten", Name = "Labels Written?" };
        labelsWrittenGate.SetDisplayText("Labels Written?");

        // Once the labels are written, a later fault must not mark the issue as an error.
        var rememberLabels = new RememberLabelsWrittenActivity { Id = "RememberLabelsWritten", Name = "Remember Labels Written" };
        rememberLabels.SetDisplayText("Remember Labels Written");

        var acceptedGate = new FlowDecision(ctx => accepted.Get(ctx))
        { Id = "ItemAccepted", Name = "Decision Accepted?" };
        acceptedGate.SetDisplayText("Decision Accepted?");

        var setLabelsFailed = new SetVariable
        {
            Id = "SetLabelsFailed", Name = "Set Labels-Failed Reason",
            Variable = failureDetail,
            Value = new(ctx =>
            {
                itemOutcome.Set(ctx, "labels-failed");
                var reason = ReadString(labelResult.Get(ctx), "exitReason");
                var why = $"the labels could not be written ({(string.IsNullOrWhiteSpace(reason) ? "issue-update-failed" : reason)})";
                var before = failureDetail.Get(ctx);
                return (object)(string.IsNullOrWhiteSpace(before) ? why : $"{before}; {why}");
            })
        };
        setLabelsFailed.SetDisplayText("Set Labels-Failed Reason");

        var personDecides = new FlowDecision(ctx => itemOutcome.Get(ctx) == TechDebtTriage.OutcomeWire(DebtItemOutcome.NotAccepted))
        { Id = "PersonDecides", Name = "Handed To A Person?" };
        personDecides.SetDisplayText("Handed To A Person?");

        var emitNeedsHuman = Emit("EmitItemNeedsHuman", "Emit TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN", TechDebtTriage.Events.ItemNeedsHuman,
            repository, tenantId, itemNumber, ctx => new Dictionary<string, object?>
            {
                ["outcome"] = itemOutcome.Get(ctx),
                ["reason"] = failureDetail.Get(ctx),
                ["documentId"] = documentId.Get(ctx),
                ["labels"] = addLabels.Get(ctx),
            });

        var emitItem = Emit("EmitItem", "Emit TECH_DEBT.SWEEP.ITEM", TechDebtTriage.Events.Item,
            repository, tenantId, itemNumber, ctx => new Dictionary<string, object?>
            {
                ["outcome"] = itemOutcome.Get(ctx),
                ["documentId"] = documentId.Get(ctx),
                ["labels"] = addLabels.Get(ctx),
                ["reused"] = reused.Get(ctx),
            });

        var emitItemFailed = Emit("EmitItemFailed", "Emit TECH_DEBT.SWEEP.ITEM_FAILED", TechDebtTriage.Events.ItemFailed,
            repository, tenantId, itemNumber, ctx => new Dictionary<string, object?>
            {
                ["outcome"] = itemOutcome.Get(ctx),
                ["reason"] = failureDetail.Get(ctx),
                ["documentId"] = documentId.Get(ctx),
                ["labels"] = addLabels.Get(ctx),
                ["labelsWritten"] = SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(labelResult.Get(ctx)),
            });

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutAccepted", OutputName = new("accepted"), OutputValue = new(ctx => (object)accepted.Get(ctx)) }, "Output accepted"),
                WithLabel(new SetOutput { Id = "OutStatus", OutputName = new("status"), OutputValue = new(ctx => (object)(status.Get(ctx) ?? "")) }, "Output status"),
                WithLabel(new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(outcome.Get(ctx) ?? "")) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutDocumentId", OutputName = new("documentId"), OutputValue = new(ctx => (object)(documentId.Get(ctx) ?? "")) }, "Output documentId"),
                WithLabel(new SetOutput { Id = "OutDocumentJson", OutputName = new("documentJson"), OutputValue = new(ctx => (object)(documentJson.Get(ctx) ?? "")) }, "Output documentJson"),
                WithLabel(new SetOutput { Id = "OutFailureDetail", OutputName = new("failureDetail"), OutputValue = new(ctx => (object)(failureDetail.Get(ctx) ?? "")) }, "Output failureDetail"),
                WithLabel(new SetOutput { Id = "OutLabelsWritten", OutputName = new("labelsWritten"), OutputValue = new(ctx => (object)SingleIssueCycleWorkflow.IsIssueUpdateConfirmed(labelResult.Get(ctx))) }, "Output labelsWritten"),
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        var flowchart = new Flowchart
        {
            Id = "TechDebtItemTriageFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsPresent, setSkipped, computeReEntry, readPosition, dispatchLifecycle, readExit,
                applyLabels, labelsWrittenGate, rememberLabels, acceptedGate, setLabelsFailed, personDecides, emitNeedsHuman,
                emitItem, emitItemFailed, setOutputs,
            },
            Connections =
            {
                new(readInputs, inputsPresent),
                new(new FlowEndpoint(inputsPresent, "False"), new FlowEndpoint(setSkipped)),
                new(setSkipped, emitItemFailed),
                new(new FlowEndpoint(inputsPresent, "True"), new FlowEndpoint(computeReEntry)),
                // The lifecycle re-enters on its own (it reads the same key); the position read
                // here is the 39-10 record of where this run starts.
                new(computeReEntry, readPosition),
                new(readPosition, dispatchLifecycle),
                new(dispatchLifecycle, readExit),
                new(readExit, applyLabels),
                new(applyLabels, labelsWrittenGate),
                new(new FlowEndpoint(labelsWrittenGate, "True"), new FlowEndpoint(rememberLabels)),
                new(rememberLabels, acceptedGate),
                new(new FlowEndpoint(labelsWrittenGate, "False"), new FlowEndpoint(setLabelsFailed)),
                new(setLabelsFailed, emitItemFailed),
                new(new FlowEndpoint(acceptedGate, "True"), new FlowEndpoint(emitItem)),
                new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(personDecides)),
                new(new FlowEndpoint(personDecides, "True"), new FlowEndpoint(emitNeedsHuman)),
                new(new FlowEndpoint(personDecides, "False"), new FlowEndpoint(emitItemFailed)),
                new(emitNeedsHuman, setOutputs),
                new(emitItem, setOutputs),
                new(emitItemFailed, setOutputs),
            }
        };
        FlowJoins.WaitAny(flowchart, emitItemFailed, setOutputs);
        builder.Root = flowchart;
    }

    /// <summary>
    /// The <c>document-lifecycle</c> input. No acceptance rules are read from this workflow's
    /// input: the triage default (panel review, majority) is always used.
    /// </summary>
    internal static Dictionary<string, object> BuildLifecycleInput(
        string repository, string debtItemJson, string issueId, string tenantId)
        => new()
        {
            ["documentType"] = TriageDecisionDocumentType,
            ["producerRole"] = AgentRole.Architect.ToWire(),
            ["producerAction"] = AgentAction.TriageTechDebt.ToWire(),
            ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["debtItemJson"] = debtItemJson,
                // The declared feedback carrier: repair and revise notes land here.
                ["contextFindings"] = "{}",
                ["repository"] = repository,
            }),
            ["feedbackVariableName"] = "contextFindings",
            ["issueId"] = issueId,
            ["documentRepository"] = repository,
            ["correlationId"] = issueId,
            ["tenantId"] = tenantId,
            ["acceptanceRulesJson"] = TriageBindingHelper.DefaultTriageRulesJson(),
            // A decision nobody answers ends the item (to a person) instead of waiting forever.
            ["decisionExpiryMinutes"] = LifecycleBindingHelper.DefaultDecisionExpiryMinutes,
        };

    private static string[] ReadLabels(string? itemJson)
    {
        if (string.IsNullOrWhiteSpace(itemJson)) return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(itemJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("labels", out var labels)
                   && labels.ValueKind == JsonValueKind.Array
                ? labels.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).ToArray()
                : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    private static EmitTechDebtEventActivity Emit(
        string id, string label, string type, Variable<string> repository, Variable<string> tenantId,
        Variable<int> issueNumber, Func<ExpressionExecutionContext, Dictionary<string, object?>> data)
    {
        var emit = new EmitTechDebtEventActivity
        {
            Id = id, Name = label,
            EventType = new(type),
            Repository = new(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            IssueNumber = new(ctx => issueNumber.Get(ctx)),
            Data = new(ctx => (IDictionary<string, object?>?)data(ctx)),
        };
        emit.SetDisplayText(label);
        return emit;
    }

    private static int ReadNumber(string? itemJson)
    {
        if (string.IsNullOrWhiteSpace(itemJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(itemJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("number", out var n)
                && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) && v > 0 ? v : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
