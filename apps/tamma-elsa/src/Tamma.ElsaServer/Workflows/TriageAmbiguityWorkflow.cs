using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>triage-ambiguity</c> — a thin flow over the two existing ambiguity flows. It scores
/// how clear the issue is (<c>ambiguity-scoring</c>, product_owner / score-ambiguity). A
/// clear issue goes straight back to triage. An unclear one runs
/// <c>clarifying-questions</c> (the questions are posted on the issue and the flow waits),
/// and the answers are folded into a clarified requirement.
///
/// <para>If nobody answers, triage carries on with the issue as written and notes the
/// assumption on the issue. Outcomes: <c>clear</c> | <c>clarified</c> | <c>assumed</c> |
/// <c>failed</c> (<see cref="TriageFlowHelper"/>). <c>requirementJson</c> is the item JSON
/// the decision reads: the original, with <c>clarifiedRequirement</c> or <c>assumption</c>
/// added.</para>
/// </summary>
public class TriageAmbiguityWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = "triage-ambiguity";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Triage Ambiguity";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Score how clear an issue is; ask clarifying questions only when it is unclear; carry on as written when nobody answers";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var itemJson = builder.WithVariable<string>("ItemJson", "").Persisted();
        var issueId = builder.WithVariable<string>("IssueId", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        // MUST be literally "TenantId" (EventPersistenceMiddleware reads it).
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var contextJson = builder.WithVariable<string>("ContextJson", "").Persisted();

        var scoringDecision = builder.WithVariable<string>("ScoringDecision", "").Persisted();
        var assessment = builder.WithVariable<string>("Assessment", "").Persisted();
        var clarifyRoute = builder.WithVariable<string>("ClarifyRoute", "").Persisted();
        var clarifiedJson = builder.WithVariable<string>("ClarifiedJson", "").Persisted();
        var outcome = builder.WithVariable<string>("Outcome", TriageFlowHelper.AmbiguityFailed).Persisted();
        var requirementJson = builder.WithVariable<string>("RequirementJson", "").Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var item = ctx.GetInput<string>("itemJson") ?? "";
                itemJson.Set(ctx, item);
                issueId.Set(ctx, ctx.GetInput<string>("issueId") ?? "");
                issueNumber.Set(ctx, TriageBindingHelper.ParseItemNumber(item));
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                contextJson.Set(ctx, ctx.GetInput<string>("contextJson") ?? "");
                requirementJson.Set(ctx, item);
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        // 1. Score (product_owner / score-ambiguity). The threshold lives in the
        //    acceptance rules; the scoring flow turns it into proceed | clarify.
        var score = new DispatchWorkflow
        {
            Id = "ScoreAmbiguity", Name = "Score Ambiguity",
            WorkflowDefinitionId = new("ambiguity-scoring"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["issueId"] = issueId.Get(ctx) ?? "",
                ["repository"] = repository.Get(ctx) ?? "",
                ["requirement"] = itemJson.Get(ctx) ?? "",
                ["context"] = contextJson.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        score.SetDisplayText("Score Ambiguity");

        var readScore = new SetVariable
        {
            Id = "ReadScore", Name = "Read Score",
            Variable = scoringDecision,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                assessment.Set(ctx, Read(result, "assessment"));
                var decision = Read(result, "decision");
                outcome.Set(ctx, TriageFlowHelper.RouteAmbiguity(decision, null));
                return (object)decision;
            }),
        };
        readScore.SetDisplayText("Read Score");

        // Ask only when unclear AND there is an issue to ask on (alerts have no thread:
        // they carry on as written).
        var askNeeded = new FlowSwitch
        {
            Id = "AskNeeded", Name = "Ask Questions?",
            Cases =
            {
                new FlowSwitchCase("Ask", ctx =>
                    scoringDecision.Get(ctx) == SingleIssueCycleWorkflow.AmbiguityDecisionClarify && issueNumber.Get(ctx) > 0),
                new FlowSwitchCase("NoThread", ctx =>
                    scoringDecision.Get(ctx) == SingleIssueCycleWorkflow.AmbiguityDecisionClarify),
                new FlowSwitchCase("Done", _ => true),
            },
        };
        askNeeded.SetDisplayText("Ask Questions?");

        // 2. Ask, wait, fold in (product_owner / clarify-requirements → human → incorporate-answers).
        var ask = new DispatchWorkflow
        {
            Id = "AskClarifyingQuestions", Name = "Ask Clarifying Questions",
            WorkflowDefinitionId = new("clarifying-questions"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = Guid.NewGuid(),
                ["issueId"] = issueId.Get(ctx) ?? "",
                ["requirement"] = itemJson.Get(ctx) ?? "",
                ["ambiguityContext"] = assessment.Get(ctx) ?? "",
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        ask.SetDisplayText("Ask Clarifying Questions");

        var readAnswers = new SetVariable
        {
            Id = "ReadAnswers", Name = "Read Answers",
            Variable = clarifyRoute,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var route = SingleIssueCycleWorkflow.RouteClarification(result);
                clarifiedJson.Set(ctx, Read(result, "clarifiedRequirement"));
                var o = TriageFlowHelper.RouteAmbiguity(scoringDecision.Get(ctx), route);
                outcome.Set(ctx, o);
                requirementJson.Set(ctx, o switch
                {
                    TriageFlowHelper.AmbiguityClarified =>
                        SingleIssueCycleWorkflow.EnrichWorkItem(itemJson.Get(ctx), clarifiedJson.Get(ctx)),
                    TriageFlowHelper.AmbiguityAssumed => TriageFlowHelper.WithAssumption(itemJson.Get(ctx)),
                    _ => itemJson.Get(ctx) ?? "",
                });
                return (object)route;
            }),
        };
        readAnswers.SetDisplayText("Read Answers");

        var assumedWithoutThread = new SetVariable
        {
            Id = "AssumeWithoutThread", Name = "Carry On As Written",
            Variable = outcome,
            Value = new Input<object?>(ctx =>
            {
                requirementJson.Set(ctx, TriageFlowHelper.WithAssumption(itemJson.Get(ctx)));
                return (object)TriageFlowHelper.AmbiguityAssumed;
            }),
        };
        assumedWithoutThread.SetDisplayText("Carry On As Written");

        var noteNeeded = new FlowDecision(ctx => outcome.Get(ctx) == TriageFlowHelper.AmbiguityAssumed)
        { Id = "NoteNeeded", Name = "Note Assumption?" };
        noteNeeded.SetDisplayText("Note Assumption?");

        // The note is a courtesy; the record is requirementJson's "assumption" field.
        var noteAssumption = new DispatchWorkflow
        {
            Id = "NoteAssumption", Name = "Note Assumption On Issue",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["message"] = TriageFlowHelper.AssumptionNote,
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(false),
        };
        noteAssumption.SetDisplayText("Note Assumption On Issue");

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(outcome.Get(ctx) ?? TriageFlowHelper.AmbiguityFailed)) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutRequirement", OutputName = new("requirementJson"), OutputValue = new(ctx => (object)(requirementJson.Get(ctx) ?? "")) }, "Output requirementJson"),
            },
        };
        setOutputs.SetDisplayText("Set Outputs");

        var flowchart = new Flowchart
        {
            Id = "TriageAmbiguityFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, score, readScore, askNeeded, ask, readAnswers,
                assumedWithoutThread, noteNeeded, noteAssumption, setOutputs,
            },
            Connections =
            {
                new FlowConnection(readInputs, score),
                new FlowConnection(score, readScore),
                new FlowConnection(readScore, askNeeded),
                new FlowConnection(new FlowEndpoint(askNeeded, "Ask"), new FlowEndpoint(ask)),
                new FlowConnection(ask, readAnswers),
                new FlowConnection(readAnswers, noteNeeded),
                new FlowConnection(new FlowEndpoint(askNeeded, "NoThread"), new FlowEndpoint(assumedWithoutThread)),
                new FlowConnection(assumedWithoutThread, noteNeeded),
                new FlowConnection(new FlowEndpoint(noteNeeded, "True"), new FlowEndpoint(noteAssumption)),
                new FlowConnection(noteAssumption, setOutputs),
                new FlowConnection(new FlowEndpoint(noteNeeded, "False"), new FlowEndpoint(setOutputs)),
                new FlowConnection(new FlowEndpoint(askNeeded, "Done"), new FlowEndpoint(setOutputs)),
            },
        };
        FlowJoins.WaitAny(flowchart, noteNeeded, setOutputs);
        builder.Root = flowchart;
    }

    private static string Read(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";
}
