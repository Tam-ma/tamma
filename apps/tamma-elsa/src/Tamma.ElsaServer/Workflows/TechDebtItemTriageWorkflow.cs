using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.Documents;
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
/// <para>Dispatched by <see cref="TechDebtTriageWorkflow"/>, which writes the labels. This
/// workflow has no side effects outside the document store and its events.</para>
///
/// <para>Inputs: <c>repository</c>, <c>debtItemJson</c> (<see cref="TechDebtTriage.ItemJson"/>),
/// <c>tenantId</c>. Outputs: <c>accepted</c>, <c>status</c>, <c>outcome</c>, <c>documentId</c>,
/// <c>documentJson</c> (the accepted decision; empty otherwise), <c>failureDetail</c>.</para>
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
                var exit = LifecycleBindingHelper.ReadLifecycleResult(lifecycleResult.Get(ctx));
                var ok = LifecycleBindingHelper.IsAccepted(exit);
                accepted.Set(ctx, ok);
                outcome.Set(ctx, exit.Outcome ?? "");
                documentId.Set(ctx, exit.DocumentId ?? "");
                documentJson.Set(ctx, ok ? exit.DocumentJson : "");
                failureDetail.Set(ctx, ok ? "" : TriageBindingHelper.BuildFailureDetail(exit));
                return (object)exit.Status;
            })
        };
        readExit.SetDisplayText("Read Lifecycle Exit");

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
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        builder.Root = new Flowchart
        {
            Id = "TechDebtItemTriageFlowchart",
            Start = readInputs,
            Activities = { readInputs, inputsPresent, setSkipped, computeReEntry, dispatchLifecycle, readExit, setOutputs },
            Connections =
            {
                new(readInputs, inputsPresent),
                new(new FlowEndpoint(inputsPresent, "False"), new FlowEndpoint(setSkipped)),
                new(setSkipped, setOutputs),
                new(new FlowEndpoint(inputsPresent, "True"), new FlowEndpoint(computeReEntry)),
                // The lifecycle re-enters on its own (it reads the same key); the position read
                // here is the 39-10 record of where this run starts.
                new(computeReEntry, dispatchLifecycle),
                new(dispatchLifecycle, readExit),
                new(readExit, setOutputs),
            }
        };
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
            ["correlationId"] = issueId,
            ["tenantId"] = tenantId,
            ["acceptanceRulesJson"] = TriageBindingHelper.DefaultTriageRulesJson(),
        };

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
