using Tamma.Api.Services.Agents;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.Context;
using Tamma.Activities.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Documents.Types;
using Tamma.Core.Tasks;
using Tamma.Core.Requirements;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using Tamma.ElsaServer.Workflows.Helpers;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Single Issue Cycle — processes one work item from validation to merge.
/// Receives a pre-selected work item from the ADL Orchestrator.
///
/// Flow:
///   Validate Work Item → Pre-Route → Score Ambiguity (+ advisory automation verdict)
///     ├─ unclear → Clarifying Questions (posted on the issue; a reply there resumes the
///     │    wait) → answers incorporated → Gather Context; no answer → needs-human hand-off
///     └─ clear → Gather Context
///   Gather Context → Generate Plan → Review Plan
///     ├─ approved → Create Tasks → Review Tasks → Create Branch
///     │    → TDD Cycle (per task) → Create PR → CI Check
///     │    → Security Scan → Code Review Panel → Merge → Report Complete
///     ├─ defer → Create Deferred Issues → Report (deferred)
///     ├─ split → Create Sub-Issues → Report (split)
///     └─ needsHuman → Report (needsHuman)
///
/// Every step inherits TammaActivity for automatic event emission.
/// On any failure → Report to orchestrator → Finish.
///
/// <para><b>Resume behaviour (Story 40-5: <c>Both</c>).</b> The per-task coding step suspends on
/// the canonical <see cref="WaitForAgentRunActivity"/> bookmark (40-2), AND a restarted cycle
/// re-enters its task loop at the first unlanded task via
/// <see cref="ComputeTaskResumeIndexActivity"/> (40-4). The build gate checks the wiring, not
/// that re-entry is switched on: until Story 40-7 flips <c>Coding:TaskReEntryDisabled</c>, the
/// re-entry read is the Null seam and the loop starts at task 0.</para>
/// </summary>
[ResumeBehavior(ResumeMode.Both, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class SingleIssueCycleWorkflow : WorkflowBase
{
    /// <summary>
    /// The run ended on a person's answer: a missing program (the person was asked once) or
    /// the agent's question the person answered "stop". Not retried.
    /// </summary>
    internal static bool EndedByAPersonsAnswer(string? failureKind) =>
        failureKind is AgentFailureKinds.MissingTool or AgentFailureKinds.WaitingOnPerson;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Single Issue Cycle";
        builder.DefinitionId = "single-issue-cycle";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Processes one work item from validation through merge";

        // CORRECTNESS (completeness audit 2026-06-22, SingleIssueCycle.md §Missing #1) —
        // continue-with-incidents so a FAULTED awaited sub-workflow / activity does NOT
        // halt the whole cycle with an incident (which would leave the issue stuck on
        // `tamma-processing` with no terminal reported to the orchestrator — the
        // silent-failure hole). Instead, each awaited DispatchWorkflow's result is
        // inspected (extract* + a `*Ok?` FlowDecision); an absent / invalid critical
        // output routes to the shared LOUD fail-the-cycle sink (notifyError +
        // EmitCycleEvent CYCLE.STEP_FAILED + reportError). Mirrors the
        // MergeApprovalWorkflow / CleanUpFailedTenantWorkflow precedent.
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        // ================================================================
        // Variables
        // ================================================================
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var botAssignee = builder.WithVariable<string>("BotAssignee", "tamma-bot").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        // Operator force-flag for the prod approval gate (Deployment:RequireProdApproval).
        var requireProdApproval = builder.WithVariable<bool>("RequireProdApproval", false).Persisted();

        // Conventions (loaded from repo config)
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        // The repo's `release` config ("" when it does not use the release flow). A repo that
        // uses the release flow gets its releases from there, so its per-issue deploy cuts none.
        var releaseConfigJson = builder.WithVariable<string>("ReleaseConfigJson", "").Persisted();

        // Step outputs
        var contextIds = builder.WithVariable<string>("ContextIds", "").Persisted();
        var poSummary = builder.WithVariable<string>("POSummary", "").Persisted();
        var planJson = builder.WithVariable<string>("PlanJson", "").Persisted();
        var reviewDecision = builder.WithVariable<string>("ReviewDecision", "").Persisted();
        var tasksJson = builder.WithVariable<string>("TasksJson", "").Persisted();
        var taskReviewDecision = builder.WithVariable<string>("TaskReviewDecision", "").Persisted();
        // The stored task-list document task-creation produced; the task reviews name it as their subject.
        var tasksDocumentId = builder.WithVariable<string>("TasksDocumentId", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        // Branch-creation gating (IMPORTANT-5): the cycle must NOT proceed to
        // createPR on a failed branch (empty head → doomed PR + false "branch
        // created" notify). The branch sub-workflow reports success / errorCode /
        // exitReason; we capture them to route a loud terminal on failure.
        var branchSuccess = builder.WithVariable<bool>("BranchSuccess", false).Persisted();
        var branchErrorCode = builder.WithVariable<string>("BranchErrorCode", "").Persisted();
        var branchErrorReason = builder.WithVariable<string>("BranchErrorReason", "").Persisted();
        var prNumber = builder.WithVariable<int>("PRNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PRUrl", "").Persisted();
        var exitReason = builder.WithVariable<string>("ExitReason", "").Persisted();

        // Fail-the-cycle sink context (Phase A): which step failed + the underlying
        // detail surfaced on the loud CYCLE.STEP_FAILED audit row. Defaults are never
        // empty (no silent failure) — every error route stamps a real stepId/detail.
        var failedStepId = builder.WithVariable<string>("FailedStepId", "unknown-step").Persisted();
        var failedDetail = builder.WithVariable<string>("FailedDetail", "step produced no usable result").Persisted();

        // Review / revision tracking (must be declared before activities that reference them)
        var reviewNotes = builder.WithVariable<string>("ReviewNotes", "").Persisted();
        var planRevisionCount = builder.WithVariable<int>("PlanRevisionCount", 0).Persisted();
        // One code revision budget after the PR exists, shared by review and acceptance.
        var codeRevisionCount = builder.WithVariable<int>("CodeRevisionCount", 0).Persisted();

        // Sub-workflow results
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // Story 40-2 — the per-task agent run's result (TddForTask outputs), read by TddResultOk.
        var tddAgentSuccess = builder.WithVariable<bool>("TddAgentSuccess", false).Persisted();
        // The full text goes only to the debug retry; events and comments use the fixed words.
        var tddAgentError = builder.WithVariable<string>("TddAgentError", "").Persisted();
        var tddAgentFailure = builder.WithVariable<string>("TddAgentFailure", "").Persisted();
        var tddAgentFailureKind = builder.WithVariable<string>("TddAgentFailureKind", "").Persisted();
        // The model of the last coding run on the branch (task or rework): the review panel
        // runs each reviewer on a different model (Desktop #503). Empty = not known.
        var authorModel = builder.WithVariable<string>("AuthorModel", "").Persisted();

        // ================================================================
        // 0. Read workflow inputs into variables (no side effects in activity lambdas)
        // ================================================================
        var initInputs = new SetVariable
        {
            Id = "InitInputs",
            Name = "Initialize Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                // Remember the cycle's identity first (before tenant validation can throw), so
                // every end — an invalid work item, a pre-route handoff, an early fault —
                // records its one CYCLE.OUTCOME.RECORDED.
                CycleEndedNotificationHandler.RememberCycle(
                    ctx.GetWorkflowExecutionContext().Properties,
                    ctx.GetInput<int>("issueNumber"), repo, ctx.GetInput<string>("tenantId"));
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                botAssignee.Set(ctx, ctx.GetInput<string>("botAssignee") ?? "tamma-bot");
                baseBranch.Set(ctx, ctx.GetInput<string>("baseBranch") ?? "main");
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                tenantId.Set(ctx, TenantRunScope.Require(ctx.GetInput<string>("tenantId")).ToString("D"));
                requireProdApproval.Set(ctx, Tamma.Activities.ADL.ProdApprovalPolicy.Required(
                    ctx.GetInput<bool>("requireProdApproval"),
                    Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<Microsoft.Extensions.Configuration.IConfiguration>(ctx.ServiceProvider)));
                return (object)repo;
            }),
        };
        initInputs.SetDisplayText("Initialize Inputs");

        // ================================================================
        // 0b. Read repo conventions
        // ================================================================
        var readConventions = new ReadRepoConventionsActivity
        {
            Id = "ReadRepoConventions",
            Name = "Read Repo Conventions",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
            ReleaseConfigJson = new Output<string>(releaseConfigJson),
        };
        readConventions.SetDisplayText("Read Repo Conventions");

        // ================================================================
        // 0c. Load Work Item — the ADL orchestrator passes the issue's text; a run
        // started with only repository + issueNumber (onboarding first run, manual
        // start) reads the issue through the tenant's Git platform here. A failed read
        // ends the cycle WITHOUT the "Cannot process this issue" / tamma-error comment
        // (the issue may not exist): CYCLE.STEP_FAILED carries the reason.
        // ================================================================
        var loadError = builder.WithVariable<string>("LoadWorkItemError", "").Persisted();
        var loadItem = new LoadWorkItemActivity
        {
            Id = "LoadWorkItem",
            Name = "Load Work Item",
            WorkItemJson = new Input<string>(ctx => workItemJson.Get(ctx)),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            LoadedWorkItemJson = new Output<string>(workItemJson),
            ErrorMessage = new Output<string?>(loadError),
        };
        loadItem.SetDisplayText("Load Work Item");

        var emitLoadFailed = new EmitCycleEventActivity
        {
            Id = "EmitLoadFailed", Name = "Emit CYCLE.STEP_FAILED (load work item)",
            EventType = new Input<string>(_ => CycleEvents.StepFailed),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            StepId = new Input<string?>(_ => "load-work-item"),
            ErrorDetail = new Input<string?>(ctx => loadError.Get(ctx)),
        };
        emitLoadFailed.SetDisplayText("Emit CYCLE.STEP_FAILED (load work item)");

        // ================================================================
        // 1. Validate Work Item
        // ================================================================
        var validateItem = new ValidateWorkItemActivity
        {
            Id = "ValidateWorkItem",
            Name = "Validate Work Item",
            WorkItemJson = new Input<string>(ctx => workItemJson.Get(ctx)),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
        };
        validateItem.SetDisplayText("Validate Work Item");

        // ================================================================
        // 1b. Issue-Level Pre-Route (Story 41-29 Part 2 / AC4)
        // Reads accepted TriageDecision from 39-11 store (falls back to work-item
        // labels). Branches ONLY on `question` (answer sub-graph: research →
        // comment → close; never enters plan/branch) and defensive `needs-human`.
        // `docs` is NOT pre-routed — it flows into the plan pipeline so all routing
        // stays driven by the task-level switch.
        // ================================================================
        var triageFound = builder.WithVariable<bool>("TriageFound", false).Persisted();
        var triageDocJson = builder.WithVariable<string>("TriageDocJson", "{}").Persisted();
        var preRouteFlow = builder.WithVariable<string>("PreRouteFlow", PlanRouting.FlowPlan).Persisted();
        var preRouteIssueType = builder.WithVariable<string>("PreRouteIssueType", "feature").Persisted();
        var questionAnswer = builder.WithVariable<string>("QuestionAnswer", "").Persisted();

        var readTriage = new FetchLatestAcceptedDocumentActivity
        {
            Id = "ReadTriage",
            Name = "Read Accepted Triage Decision",
            IssueId = new Input<string?>(ctx =>
                !string.IsNullOrWhiteSpace(repository.Get(ctx)) && issueNumber.Get(ctx) > 0
                    ? $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}"
                    : issueNumber.Get(ctx).ToString()),
            DocumentTypeKey = new Input<string?>(_ => "triage-decision"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Found = new Output<bool>(triageFound),
            DocumentJson = new Output<string>(triageDocJson),
        };
        readTriage.SetDisplayText("Read Accepted Triage Decision");

        var resolveIssuePreRoute = Assign(preRouteFlow, ctx =>
        {
            var triageJson = triageFound.Get(ctx) ? triageDocJson.Get(ctx) : null;
            var res = PlanRouting.ResolveIssuePreRoute(triageJson, workItemJson.Get(ctx));
            preRouteIssueType.Set(ctx, res.IssueType);
            return (object)res.ChosenFlow;
        }, "ResolveIssuePreRoute", "Resolve Issue Pre-Route");

        var emitIssuePrerouted = new EmitRouteEventActivity
        {
            Id = "EmitIssuePrerouted",
            Name = "Emit ROUTE.ISSUE.PREROUTED",
            EventType = new Input<string>(_ => RouteEvents.IssuePrerouted),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssueType = new Input<string?>(ctx => preRouteIssueType.Get(ctx)),
            ChosenFlow = new Input<string?>(ctx => preRouteFlow.Get(ctx)),
        };
        emitIssuePrerouted.SetDisplayText("Emit ROUTE.ISSUE.PREROUTED");

        var issuePreRoute = new FlowSwitch
        {
            Id = "IssuePreRoute",
            Name = "Issue Pre-Route",
            Cases =
            {
                new FlowSwitchCase("Question", ctx => preRouteFlow.Get(ctx) == PlanRouting.FlowQuestion),
                new FlowSwitchCase("NeedsHuman", ctx => preRouteFlow.Get(ctx) == PlanRouting.FlowNeedsHuman),
                new FlowSwitchCase("Plan", ctx => true),
            },
        };
        issuePreRoute.SetDisplayText("Issue Pre-Route");

        // Question answer sub-graph: research → extract answer → post comment & close → finish
        // (never reaches GatherContext, GeneratePlan, or CreateBranch).
        var answerQuestion = new DispatchWorkflow
        {
            Id = "AnswerQuestion",
            Name = "Answer Question (research)",
            WorkflowDefinitionId = new("research"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueId"] = $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}",
                ["topic"] = ExtractWorkItemTitle(workItemJson.Get(ctx)),
                ["workItemJson"] = workItemJson.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        answerQuestion.SetDisplayText("Answer Question (research)");

        var extractQuestionAnswer = Assign(questionAnswer, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null)
            {
                if (result.TryGetValue("report", out var r) && !string.IsNullOrWhiteSpace(r?.ToString()))
                    return (object)r!.ToString()!;
                if (result.TryGetValue("summary", out var s) && !string.IsNullOrWhiteSpace(s?.ToString()))
                    return (object)s!.ToString()!;
            }
            return (object)"";
        }, "ExtractQuestionAnswer", "Extract Question Answer");

        var answerQuestionOk = StepGate("AnswerQuestionOk", "Question Answered?",
            ctx => !string.IsNullOrWhiteSpace(questionAnswer.Get(ctx)),
            failedStepId, failedDetail, "answer-question",
            _ => "research workflow returned no answer for question issue");

        var notifyQuestionAnswered = new DispatchWorkflow
        {
            Id = "NotifyQuestionAnswered",
            Name = "Post Question Answer & Close",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["message"] = $"💡 **Answer:**\n\n{questionAnswer.Get(ctx)}",
                ["addLabels"] = new[] { "tamma-answered", "tamma-completed" },
                ["removeLabels"] = new[] { "tamma-processing" },
                ["closeIssue"] = true,
                ["tenantId"] = tenantId.Get(ctx),
            }),
            // Awaited: the answer is the deliverable. Success is reported only after the
            // comment is posted and the issue is confirmed closed.
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        notifyQuestionAnswered.SetDisplayText("Post Question Answer & Close");

        var questionAnswerPostedOk = StepGate("QuestionAnswerPostedOk", "Answer Posted & Issue Closed?",
            ctx => IsIssueUpdateConfirmed(subResult.Get(ctx)),
            failedStepId, failedDetail, "post-question-answer",
            ctx => "update-issue-status did not confirm the answer was posted and the issue closed: "
                   + DescribeIssueUpdateFailure(subResult.Get(ctx)));

        var reportQuestionAnswered = new ReportCycleResultActivity
        {
            Id = "ReportQuestionAnswered",
            Name = "Report Question Answered",
            Reason = new("success"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportQuestionAnswered.SetDisplayText("Report Question Answered");

        var reportPreRouteNeedsHuman = new ReportCycleResultActivity
        {
            Id = "ReportPreRouteNeedsHuman",
            Name = "Report Pre-Route Needs Human",
            Reason = new("needsHuman"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportPreRouteNeedsHuman.SetDisplayText("Report Pre-Route Needs Human");

        // ================================================================
        // 1c. Ask for requirements before planning.
        // Score how clear the request is (product_owner / score-ambiguity, via the
        // ambiguity-scoring lifecycle binding; the threshold is acceptance-rules config,
        // never a constant here). A clear request goes on to context gathering. An unclear
        // one runs clarifying-questions: the questions are posted on the issue, the wait
        // has a durable timeout, a reply on the issue (issue-comment webhook) resumes it,
        // and product_owner / incorporate-answers produces the clarified requirement that
        // planning then uses. No answer → an honest needs-human hand-off (label + comment
        // + needsHuman report), never a silent continue. Every awaited result is checked.
        // An advisory automation verdict is recorded at intake and after clarification;
        // nothing here branches on it (the orchestrator reads it).
        // ================================================================
        var ambiguityDecision = builder.WithVariable<string>("AmbiguityDecision", "").Persisted();
        var ambiguityStatus = builder.WithVariable<string>("AmbiguityStatus", "").Persisted();
        var ambiguityScore = builder.WithVariable<double>("AmbiguityScore", 0d).Persisted();
        var ambiguityThreshold = builder.WithVariable<double>("AmbiguityThreshold", 0d).Persisted();
        var ambiguityAssessment = builder.WithVariable<string>("AmbiguityAssessment", "").Persisted();
        var clarifyRoute = builder.WithVariable<string>("ClarifyRoute", ClarifyRouteFailed).Persisted();
        var clarifyStatus = builder.WithVariable<string>("ClarifyStatus", "").Persisted();
        var clarifyHandOffMessage = builder.WithVariable<string>("ClarifyHandOffMessage", "").Persisted();
        // The work item enriched with the clarified requirement; empty until clarification
        // succeeds (planning then reads the original work item).
        var requirementsJson = builder.WithVariable<string>("RequirementsJson", "").Persisted();
        // The accepted resolution document from clarifying-questions (incorporate-answers).
        var clarifiedJson = builder.WithVariable<string>("ClarifiedJson", "").Persisted();
        // The person's own answers to the clarifying questions; final acceptance checks each thing they ask for.
        var clarifyAnswers = builder.WithVariable<string>("ClarifyAnswers", "").Persisted();

        var scoreAmbiguity = new DispatchWorkflow
        {
            Id = "ScoreAmbiguity",
            Name = "Score Ambiguity",
            WorkflowDefinitionId = new("ambiguity-scoring"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["issueId"] = $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}",
                ["repository"] = repository.Get(ctx),
                ["requirement"] = workItemJson.Get(ctx),
                ["context"] = "",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        scoreAmbiguity.SetDisplayText("Score Ambiguity");

        var extractAmbiguity = Assign(ambiguityDecision, ctx =>
        {
            var result = subResult.Get(ctx);
            ambiguityStatus.Set(ctx, ReadString(result, "status"));
            ambiguityScore.Set(ctx, ReadDouble(result, "score"));
            ambiguityThreshold.Set(ctx, ReadDouble(result, "threshold"));
            ambiguityAssessment.Set(ctx, ReadString(result, "assessment"));
            return (object)ReadString(result, "decision");
        }, "ExtractAmbiguity", "Extract Ambiguity");

        var ambiguityOk = StepGate("AmbiguityOk", "Ambiguity Scored?",
            ctx => IsAmbiguityDecisionUsable(ambiguityDecision.Get(ctx)),
            failedStepId, failedDetail, "ambiguity-scoring",
            ctx => $"ambiguity-scoring returned no usable decision (status '{ambiguityStatus.Get(ctx)}')");

        // The two verdict nodes are declared with literal Id/Name so the static workflow-map
        // generator (packages/workflow-viewer) can read them; ConfigureVerdict wires the inputs.
        RecordAutomationVerdictActivity ConfigureVerdict(
            RecordAutomationVerdictActivity record, string stage,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> clarity)
        {
            record.Stage = new Input<string>(stage);
            record.Clarity = new Input<string?>(ctx => clarity(ctx));
            record.AmbiguityScore = new Input<double>(ctx => ambiguityScore.Get(ctx));
            record.AmbiguityThreshold = new Input<double>(ctx => ambiguityThreshold.Get(ctx));
            record.FixedCheckpoints = new Input<string[]?>(ctx => FixedHumanCheckpoints(requireProdApproval.Get(ctx)));
            record.Repository = new Input<string?>(ctx => repository.Get(ctx));
            record.IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx));
            record.TenantId = new Input<string?>(ctx => tenantId.Get(ctx));
            record.SetDisplayText(record.Name ?? record.Id);
            return record;
        }

        var recordVerdictAtIntake = new RecordAutomationVerdictActivity
        {
            Id = "RecordVerdictAtIntake",
            Name = "Record Automation Verdict (intake)",
        };
        ConfigureVerdict(recordVerdictAtIntake, "intake",
            ctx => ambiguityDecision.Get(ctx) == AmbiguityDecisionClarify
                ? AutomationVerdict.ClarityUnclear
                : AutomationVerdict.ClarityClear);

        var needsClarification = new FlowDecision(ctx => ambiguityDecision.Get(ctx) == AmbiguityDecisionClarify)
        {
            Id = "NeedsClarification",
            Name = "Needs Clarification?",
        };
        needsClarification.SetDisplayText("Needs Clarification?");

        var askClarifyingQuestions = new DispatchWorkflow
        {
            Id = "AskClarifyingQuestions",
            Name = "Ask Clarifying Questions",
            WorkflowDefinitionId = new("clarifying-questions"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = Guid.NewGuid(),
                ["issueId"] = $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}",
                ["requirement"] = workItemJson.Get(ctx),
                ["ambiguityContext"] = ambiguityAssessment.Get(ctx) ?? "",
                // The questions are posted on this issue, and a reply there resumes the wait.
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        askClarifyingQuestions.SetDisplayText("Ask Clarifying Questions");

        var extractClarification = Assign(clarifyRoute, ctx =>
        {
            var result = subResult.Get(ctx);
            var status = ReadString(result, "status");
            clarifyStatus.Set(ctx, status);
            var route = RouteClarification(result);
            clarifiedJson.Set(ctx, ReadString(result, "clarifiedRequirement"));
            clarifyAnswers.Set(ctx, ReadString(result, "answers"));
            clarifyHandOffMessage.Set(ctx, ClarificationHandOffMessage(status));
            return (object)route;
        }, "ExtractClarification", "Extract Clarification");

        var clarificationOutcome = new FlowSwitch
        {
            Id = "ClarificationOutcome",
            Name = "Clarification Outcome",
            Cases =
            {
                new FlowSwitchCase("Clarified", ctx => clarifyRoute.Get(ctx) == ClarifyRouteClarified),
                new FlowSwitchCase("HandOff", ctx => clarifyRoute.Get(ctx) == ClarifyRouteHandOff),
                new FlowSwitchCase("Failed", ctx => true),
            },
        };
        clarificationOutcome.SetDisplayText("Clarification Outcome");

        // Clarified: planning reads the enriched work item (see EffectiveWorkItem below).
        var applyClarification = Assign(requirementsJson,
            ctx => (object)EnrichWorkItem(workItemJson.Get(ctx), clarifiedJson.Get(ctx)),
            "ApplyClarification", "Apply Clarified Requirement");

        var recordVerdictAfterClarification = new RecordAutomationVerdictActivity
        {
            Id = "RecordVerdictAfterClarification",
            Name = "Record Automation Verdict (after clarification)",
        };
        ConfigureVerdict(recordVerdictAfterClarification, "after-clarification",
            _ => AutomationVerdict.ClarityClarified);

        var notifyClarified = NotifyIssue("NotifyClarified", repository, issueNumber,
            "✅ Thanks — the answers were incorporated into the requirements. Continuing to planning.");

        var clarificationFailed = StepGate("ClarificationFailed", "Clarification Failed",
            _ => false,
            failedStepId, failedDetail, "clarifying-questions",
            ctx => $"clarifying-questions did not produce a usable result (status '{clarifyStatus.Get(ctx)}')");

        // HandOff: awaited, so the label and the comment are confirmed before we report.
        var handOffClarification = new DispatchWorkflow
        {
            Id = "HandOffClarification",
            Name = "Hand Off: Requirements Unclear",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["message"] = clarifyHandOffMessage.Get(ctx),
                ["addLabels"] = new[] { "needs-human" },
                ["removeLabels"] = new[] { "tamma-processing" },
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        handOffClarification.SetDisplayText("Hand Off: Requirements Unclear");

        var clarificationHandOffPosted = StepGate("ClarificationHandOffPosted", "Hand-Off Posted?",
            ctx => IsIssueUpdateConfirmed(subResult.Get(ctx)),
            failedStepId, failedDetail, "clarification-handoff",
            ctx => "update-issue-status did not confirm the needs-human hand-off was posted: "
                   + DescribeIssueUpdateFailure(subResult.Get(ctx)));

        var emitClarificationHandedOff = new EmitCycleEventActivity
        {
            Id = "EmitClarificationHandedOff",
            Name = "Emit CYCLE.CLARIFICATION.HANDED_OFF",
            EventType = new Input<string>(_ => CycleEvents.ClarificationHandedOff),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            StepId = new Input<string?>(_ => "clarifying-questions"),
            // A timeout or an unanswered question is an outcome, not an error.
            OutcomeStatus = new Input<string?>(ctx => clarifyStatus.Get(ctx)),
        };
        emitClarificationHandedOff.SetDisplayText("Emit CYCLE.CLARIFICATION.HANDED_OFF");

        var reportClarificationNeedsHuman = new ReportCycleResultActivity
        {
            Id = "ReportClarificationNeedsHuman",
            Name = "Report Clarification Needs Human",
            Reason = new("needsHuman"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportClarificationNeedsHuman.SetDisplayText("Report Clarification Needs Human");

        // ================================================================
        // 1d. A triaged issue: triage already gathered context and asked the
        // clarifying questions, so the cycle reads those results and does not
        // gather context again. Triaged = an accepted triage decision, or the
        // tamma: kind + automation labels (split children carry those). When the
        // triage findings are missing, the cycle gathers context itself.
        // ================================================================
        var triageFindingsFound = builder.WithVariable<bool>("TriageFindingsFound", false).Persisted();
        var triageFindingsJson = builder.WithVariable<string>("TriageFindingsJson", "").Persisted();
        var triageClarificationFound = builder.WithVariable<bool>("TriageClarificationFound", false).Persisted();
        var triageClarificationJson = builder.WithVariable<string>("TriageClarificationJson", "").Persisted();

        var triagedAlready = new FlowDecision(ctx =>
            triageFound.Get(ctx) || TriageLabels.IsTriaged(ReadWorkItemLabels(workItemJson.Get(ctx))))
        {
            Id = "TriagedAlready",
            Name = "Triaged Already?",
        };
        triagedAlready.SetDisplayText("Triaged Already?");

        var readTriageFindings = new FetchLatestAcceptedDocumentActivity
        {
            Id = "ReadTriageFindings",
            Name = "Read Triage Findings",
            IssueId = new Input<string?>(ctx => CreationBindingHelper.ScopeIssueId(
                $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}", "triage-context")),
            DocumentTypeKey = new Input<string?>(_ => TriageBindingHelper.FindingsDocumentType),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Found = new Output<bool>(triageFindingsFound),
            DocumentJson = new Output<string>(triageFindingsJson),
        };
        readTriageFindings.SetDisplayText("Read Triage Findings");

        var readTriageClarification = new FetchLatestAcceptedDocumentActivity
        {
            Id = "ReadTriageClarification",
            Name = "Read Triage Clarification",
            IssueId = new Input<string?>(ctx => $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}"),
            DocumentTypeKey = new Input<string?>(_ => "clarification"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Found = new Output<bool>(triageClarificationFound),
            DocumentJson = new Output<string>(triageClarificationJson),
        };
        readTriageClarification.SetDisplayText("Read Triage Clarification");

        var useTriageResults = Assign(poSummary, ctx =>
        {
            if (triageClarificationFound.Get(ctx))
                requirementsJson.Set(ctx, EnrichWorkItem(workItemJson.Get(ctx), triageClarificationJson.Get(ctx)));
            return (object)(triageFindingsFound.Get(ctx) ? triageFindingsJson.Get(ctx) ?? "" : "");
        }, "UseTriageResults", "Use Triage Results");

        var triageFindingsUsable = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(poSummary.Get(ctx)))
        {
            Id = "TriageFindingsUsable",
            Name = "Triage Findings Found?",
        };
        triageFindingsUsable.SetDisplayText("Triage Findings Found?");

        // ================================================================
        // 2. Gather Context (sub-workflow)
        // ================================================================
        var gatherContext = new DispatchWorkflow
        {
            Id = "GatherContext",
            Name = "Gather Context",
            WorkflowDefinitionId = new("context-gathering"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["workItemJson"] = EffectiveWorkItem(workItemJson.Get(ctx), requirementsJson.Get(ctx)),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        gatherContext.SetDisplayText("Gather Context");

        var extractContext = Assign(poSummary, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null)
            {
                if (result.TryGetValue("summary", out var s)) poSummary.Set(ctx, s?.ToString() ?? "");
                if (result.TryGetValue("contextIds", out var ids)) contextIds.Set(ctx, ids?.ToString() ?? "");
            }
            return (object)(poSummary.Get(ctx));
        }, "ExtractContext", "Extract Context");

        // ================================================================
        // 3. Generate Plan (sub-workflow)
        // ================================================================
        var generatePlan = new DispatchWorkflow
        {
            Id = "GeneratePlan",
            Name = "Generate Plan",
            WorkflowDefinitionId = new("plan-generation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["poSummary"] = poSummary.Get(ctx),
                ["contextIds"] = contextIds.Get(ctx),
                ["workItemJson"] = EffectiveWorkItem(workItemJson.Get(ctx), requirementsJson.Get(ctx)),
                ["reviewNotes"] = reviewNotes.Get(ctx),
                ["revisionNumber"] = planRevisionCount.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        generatePlan.SetDisplayText("Generate Plan");

        var extractPlan = Assign(planJson, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null && result.TryGetValue("planJson", out var p))
                return (object)(p?.ToString() ?? "");
            return (object)"";
        }, "ExtractPlan", "Extract Plan");

        // ================================================================
        // 4. Review Plan (sub-workflow — 7-role panel)
        // ================================================================
        var reviewPlan = new DispatchWorkflow
        {
            Id = "ReviewPlan",
            Name = "Review Plan",
            WorkflowDefinitionId = new("plan-review"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["planJson"] = planJson.Get(ctx),
                ["contextIds"] = contextIds.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        reviewPlan.SetDisplayText("Review Plan");

        var extractReviewDecision = Assign(reviewDecision, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null)
            {
                if (result.TryGetValue("decision", out var d))
                {
                    var decision = d?.ToString() ?? "needsHuman";
                    if (result.TryGetValue("planJson", out var p)) planJson.Set(ctx, p?.ToString() ?? "");
                    if (result.TryGetValue("reviewNotes", out var notes)) reviewNotes.Set(ctx, notes?.ToString() ?? "");
                    return (object)decision;
                }
            }
            return (object)"needsHuman";
        }, "ExtractReviewDecision", "Extract Review Decision");

        // Review outcome routing
        var reviewOutcome = new FlowSwitch
        {
            Id = "ReviewOutcome",
            Name = "Review Outcome",
            Cases =
            {
                new FlowSwitchCase("Approved", ctx => reviewDecision.Get(ctx) == "approved"),
                new FlowSwitchCase("NeedsModification", ctx => reviewDecision.Get(ctx) == "needsModification"),
                new FlowSwitchCase("Defer", ctx => reviewDecision.Get(ctx) == "defer"),
                new FlowSwitchCase("Split", ctx => reviewDecision.Get(ctx) == "split"
                    && !TriageLabels.IsTriaged(ReadWorkItemLabels(workItemJson.Get(ctx)))),
                new FlowSwitchCase("NeedsHuman", ctx => true),
            },
        };
        reviewOutcome.SetDisplayText("Review Outcome");

        // ================================================================
        // 4a. Defer — create issues and finish
        // ================================================================
        var createDeferredIssues = new DispatchWorkflow
        {
            Id = "CreateDeferredIssues",
            Name = "Create Deferred Issues",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = subResult.Get(ctx)?.GetValueOrDefault("deferred")?.ToString() ?? "[]",
                // 40-8 D6 — thread the tenant so the child's ISSUES.CREATE* audit
                // events drain tenant-tagged (the drain reads the child's TenantId
                // variable, which create-issues fills from this input).
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
        };
        createDeferredIssues.SetDisplayText("Create Deferred Issues");

        // ================================================================
        // 4b. Split — create sub-issues and finish
        // ================================================================
        var createSplitIssues = new DispatchWorkflow
        {
            Id = "CreateSplitIssues",
            Name = "Create Sub-Issues",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = subResult.Get(ctx)?.GetValueOrDefault("split")?.ToString() ?? "[]",
                // 40-8 D6 — thread the tenant (see CreateDeferredIssues above).
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
        };
        createSplitIssues.SetDisplayText("Create Sub-Issues");

        // ================================================================
        // 5. Create Tasks (senior dev LLM — deep implementation plans)
        // ================================================================
        var createTasks = new DispatchWorkflow
        {
            Id = "CreateTasks",
            Name = "Create Tasks",
            WorkflowDefinitionId = new("task-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["planJson"] = planJson.Get(ctx),
                ["contextIds"] = contextIds.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                // The task-list reviewers judge the tasks against the issue.
                ["workItemJson"] = workItemJson.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        createTasks.SetDisplayText("Create Tasks");

        var extractTasks = Assign(tasksJson, ctx =>
        {
            var result = subResult.Get(ctx);
            tasksDocumentId.Set(ctx, result != null && result.TryGetValue("documentId", out var id) ? id?.ToString() ?? "" : "");
            if (result != null && result.TryGetValue("tasksJson", out var t))
                return (object)(t?.ToString() ?? "");
            return (object)"";
        }, "ExtractTasks", "Extract Tasks");

        // ================================================================
        // 6. Review Tasks (4-role: architect, senior dev, dev, QA)
        // ================================================================
        var reviewTasks = new DispatchWorkflow
        {
            Id = "ReviewTasks",
            Name = "Review Tasks",
            WorkflowDefinitionId = new("task-review"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tasksJson"] = tasksJson.Get(ctx),
                ["planJson"] = planJson.Get(ctx),
                ["tasksDocumentId"] = tasksDocumentId.Get(ctx),
                ["workItemJson"] = workItemJson.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        reviewTasks.SetDisplayText("Review Tasks");

        var extractTaskReview = Assign(taskReviewDecision, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null)
            {
                // P1 §Missing #9 — capture the revised tasksJson BEFORE returning the
                // decision so the needsChanges loop re-reviews the REVISED tasks, not
                // the stale set. (Previously this line was dead code after the return.)
                if (result.TryGetValue("tasksJson", out var t)) tasksJson.Set(ctx, t?.ToString() ?? "");
                if (result.TryGetValue("decision", out var d)) return (object)(d?.ToString() ?? "needsHuman");
            }
            return (object)"needsHuman";
        }, "ExtractTaskReview", "Extract Task Review");

        var taskReviewOutcome = new FlowSwitch
        {
            Id = "TaskReviewOutcome",
            Name = "Tasks Approved?",
            Cases =
            {
                new FlowSwitchCase("Approved", ctx => taskReviewDecision.Get(ctx) == "approved"),
                new FlowSwitchCase("NeedsChanges", ctx => taskReviewDecision.Get(ctx) == "needsChanges"),
                new FlowSwitchCase("NeedsHuman", ctx => true),
            },
        };
        taskReviewOutcome.SetDisplayText("Tasks Approved?");

        // ================================================================
        // 7. Create Branch
        // ================================================================
        var createBranch = new DispatchWorkflow
        {
            Id = "CreateBranch",
            Name = "Create Branch",
            WorkflowDefinitionId = new("branch-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["workItemJson"] = workItemJson.Get(ctx),
                // Thread the tenant so BRANCH.CREATED.* events are tenant-scoped
                // in the durable DCB drain (single-user → empty → platform-scope).
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        createBranch.SetDisplayText("Create Branch");

        var extractBranch = Assign(branchName, ctx =>
        {
            var result = subResult.Get(ctx);

            // Capture the branch step's success + failure classification so the
            // gate below can route a loud terminal (never a doomed PR). An
            // unreadable/absent result is treated as failure (no false success).
            var success = result != null
                && result.TryGetValue("success", out var s)
                && s is true;
            branchSuccess.Set(ctx, success);
            branchErrorCode.Set(ctx, result?.GetValueOrDefault("errorCode")?.ToString() ?? "branch-creation-failed");
            branchErrorReason.Set(ctx, result?.GetValueOrDefault("exitReason")?.ToString() ?? "branch creation failed");

            if (result != null && result.TryGetValue("branchName", out var b))
                return (object)(b?.ToString() ?? "");
            return (object)"";
        }, "ExtractBranch", "Extract Branch");

        // Gate the cycle on the branch step's success (IMPORTANT-5). Only a
        // created branch proceeds to createPR + the branch-created notify; a
        // failure routes to a loud terminal (no empty-head PR, no false notify).
        // Defaults to "Failed" so an unreadable result can never slip into PR
        // creation.
        var branchOutcomeSwitch = new FlowSwitch
        {
            Id = "BranchOutcomeSwitch",
            Name = "Branch Outcome",
            Cases =
            {
                new FlowSwitchCase("Created", ctx => branchSuccess.Get(ctx)),
                new FlowSwitchCase("Failed", ctx => true), // failure + any unreadable result
            },
        };
        branchOutcomeSwitch.SetDisplayText("Branch Outcome");

        var notifyBranchFailed = NotifyIssue("NotifyBranchFailed", repository, issueNumber,
            "❌ Branch creation failed. Needs human attention.",
            new[] { "tamma-error", "needs-human" }, new[] { "tamma-processing" });

        // ================================================================
        // 8. Create PR (draft, with implementation plan .md files)
        // ================================================================
        var createPR = new DispatchWorkflow
        {
            Id = "CreatePR",
            Name = "Create Draft PR",
            WorkflowDefinitionId = new("pull-request"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = ExtractWorkItemTitle(workItemJson.Get(ctx)),
                ["planJson"] = planJson.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["draft"] = true,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        createPR.SetDisplayText("Create Draft PR");

        var extractPR = Assign(prNumber, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null)
            {
                // 2026-08-13 (engine-driven E2E run 32): the dispatch result crosses a
                // SUSPENSION (the child runs on a bookmark), so the rehydrated dictionary
                // carries JSON-inferred CLR types — a JSON number comes back as long (or
                // JsonElement), NEVER int. `n is int` was silently false for a PR that
                // EXISTS, so PrOk failed the cycle right after GIT.PR_OPENED.SUCCESS.
                if (result.TryGetValue("prNumber", out var n) && CoerceInt(n) is int num && num > 0)
                    prNumber.Set(ctx, num);
                if (result.TryGetValue("prUrl", out var u)) prUrl.Set(ctx, u?.ToString() ?? "");
            }
            return (object)prNumber.Get(ctx);
        }, "ExtractPR", "Extract PR");

        // ================================================================
        // 9. Create Test Cases (from tasks, committed to PR branch)
        // ================================================================
        var createTestCases = new DispatchWorkflow
        {
            Id = "CreateTestCases",
            Name = "Create Test Cases",
            WorkflowDefinitionId = new("test-case-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["tasksJson"] = tasksJson.Get(ctx),
                ["contextIds"] = contextIds.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        createTestCases.SetDisplayText("Create Test Cases");

        // ================================================================
        // 10. TDD Loop (for each task in dependency order)
        // Each task: red → green → CI → refactor → commit
        // ================================================================
        var currentTaskIndex = builder.WithVariable<int>("CurrentTaskIndex", 0).Persisted();
        var totalTasks = builder.WithVariable<int>("TotalTasks", 0).Persisted();
        var currentTaskJson = builder.WithVariable<string>("CurrentTaskJson", "").Persisted();

        // Story 2-16 (#139) — run the tasks in dependency order: prerequisites first, ties in
        // list order, one at a time. ROUTE.TASK.SEQUENCED is emitted after re-entry settles,
        // with the order of the list the loop actually runs. The loop only advances when a task succeeds, so every
        // task lands before any task that depends on it starts. Crash re-entry sequences the
        // stored list the same way (TaskBreakdownDocument.TryRead), so indices line up.
        var taskSequenceError = builder.WithVariable<string>("TaskSequenceError", "").Persisted();
        var taskSequenceOrder = builder.WithVariable<string>("TaskSequenceOrder", "").Persisted();

        var initTaskLoop = Assign(totalTasks, ctx =>
        {
            currentTaskIndex.Set(ctx, 0);
            var sequence = TaskSequencer.Sequence(tasksJson.Get(ctx));
            if (!sequence.IsValid)
            {
                taskSequenceError.Set(ctx, $"The task list cannot be put in dependency order: {sequence.Error}");
                return (object)0;
            }
            taskSequenceError.Set(ctx, "");
            taskSequenceOrder.Set(ctx, System.Text.Json.JsonSerializer.Serialize(sequence.Order));
            tasksJson.Set(ctx, sequence.TasksJson);
            return (object)CountTasks(sequence.TasksJson);
        }, "InitTaskLoop", "Init Task Loop");

        var taskSequenceOk = StepGate("TaskSequenceOk", "Task Order Valid?",
            ctx => string.IsNullOrEmpty(taskSequenceError.Get(ctx)),
            failedStepId, failedDetail, "task-sequencing",
            ctx => taskSequenceError.Get(ctx));

        var emitTaskSequenced = new EmitRouteEventActivity
        {
            Id = "EmitTaskSequenced",
            Name = "Emit ROUTE.TASK.SEQUENCED",
            EventType = new Input<string>(_ => RouteEvents.TaskSequenced),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskOrder = new Input<string?>(ctx => taskSequenceOrder.Get(ctx)),
        };
        emitTaskSequenced.SetDisplayText("Emit Task Order");

        // Story 40-4 — crash re-entry for the task loop. A restarted cycle starts at the first
        // task that has not landed (git + AGENT_RUN.* events) instead of task 0, and runs the
        // STORED task list those indices refer to. A fresh issue, a switched-off seam or any
        // doubt gives index 0 (today's behaviour). Git/events disagreement fails the cycle loud.
        // Scope: the task loop only — earlier stages re-run as before.
        var taskResumeIndex = builder.WithVariable<int>("TaskResumeIndex", 0).Persisted();
        var taskResumeTasksJson = builder.WithVariable<string>("TaskResumeTasksJson", "").Persisted();
        var taskResumeInconsistency = builder.WithVariable<string>("TaskResumeInconsistency", "").Persisted();

        var computeTaskResumeIndex = new ComputeTaskResumeIndexActivity
        {
            Id = "ComputeTaskResumeIndex",
            Name = "Compute Task Resume Index",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            ResumeIndex = new Output<int>(taskResumeIndex),
            TasksJson = new Output<string>(taskResumeTasksJson),
            InconsistencyDetail = new Output<string>(taskResumeInconsistency),
        };
        computeTaskResumeIndex.SetDisplayText("Compute Task Resume Index");

        var taskResumeOk = StepGate("TaskResumeOk", "Task Re-Entry Consistent?",
            ctx => string.IsNullOrEmpty(taskResumeInconsistency.Get(ctx)),
            failedStepId, failedDetail, "task-reentry",
            ctx => taskResumeInconsistency.Get(ctx));

        var applyTaskResume = Assign(currentTaskIndex, ctx =>
        {
            var stored = taskResumeTasksJson.Get(ctx);
            var resume = taskResumeIndex.Get(ctx);
            if (resume > 0 && !string.IsNullOrWhiteSpace(stored))
            {
                tasksJson.Set(ctx, stored);
                // #139: the stored list is already in dependency order; record THAT order.
                taskSequenceOrder.Set(ctx, System.Text.Json.JsonSerializer.Serialize(TaskSequencer.Sequence(stored).Order));
                totalTasks.Set(ctx, CountTasks(stored));
                return (object)resume;
            }
            return (object)0;
        }, "ApplyTaskResume", "Apply Task Resume");

        var hasMoreTasks = new FlowDecision(ctx => currentTaskIndex.Get(ctx) < totalTasks.Get(ctx))
        {
            Id = "HasMoreTasks",
            Name = "More Tasks?"
        };
        hasMoreTasks.SetDisplayText("More Tasks?");

        var extractCurrentTask = Assign(currentTaskJson, ctx =>
        {
            try
            {
                var tasks = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(tasksJson.Get(ctx));
                var idx = currentTaskIndex.Get(ctx);
                return (object)tasks[idx].GetRawText();
            }
            catch { return (object)"{}"; }
        }, "ExtractCurrentTask", "Extract Current Task");

        // ================================================================
        // 10b. Task-Level Flow Router (Story 41-29 Part 3 / AC2 / AC3 / AC5)
        // Re-derives task kind durably from persisted CurrentTaskJson on every
        // iteration (no non-durable state → preserves [ResumeBehavior(Both)]).
        // `code` / `infra` / `chore` / absent → existing coding node (TddForTask);
        // `test` → test-case-creation; `investigation` → research; `design` →
        // design-proposal; `docs` → human-assigned deferral (ROUTE.TASK.DEFERRED_TO_HUMAN);
        // `unknown` → loud sink escalation (ROUTE.TASK.UNKNOWN_KIND).
        // `deployment-pipeline` is NEVER reachable from inside the task loop.
        // ================================================================
        var currentTaskKind = builder.WithVariable<string>("CurrentTaskKind", "code").Persisted();
        var currentTaskRawKind = builder.WithVariable<string>("CurrentTaskRawKind", "").Persisted();
        var currentTaskId = builder.WithVariable<string>("CurrentTaskId", "").Persisted();

        var extractCurrentTaskKind = Assign(currentTaskKind, ctx =>
        {
            var rawJson = currentTaskJson.Get(ctx);
            var resolved = PlanRouting.ResolveKind(rawJson);
            currentTaskRawKind.Set(ctx, resolved.RawKind ?? "");
            currentTaskId.Set(ctx, ReadTaskId(rawJson) ?? $"task-{currentTaskIndex.Get(ctx)}");
            return (object)resolved.KindWire;
        }, "ExtractCurrentTaskKind", "Extract Current Task Kind");

        var flowSwitchByKind = new FlowSwitch
        {
            Id = "FlowSwitchByKind",
            Name = "Route Task by Kind",
            Cases =
            {
                new FlowSwitchCase("Code", ctx => currentTaskKind.Get(ctx) == "code"),
                new FlowSwitchCase("Infra", ctx => currentTaskKind.Get(ctx) == "infra"),
                new FlowSwitchCase("Chore", ctx => currentTaskKind.Get(ctx) == "chore"),
                new FlowSwitchCase("Test", ctx => currentTaskKind.Get(ctx) == "test"),
                new FlowSwitchCase("Investigation", ctx => currentTaskKind.Get(ctx) == "investigation"),
                new FlowSwitchCase("Design", ctx => currentTaskKind.Get(ctx) == "design"),
                new FlowSwitchCase("Docs", ctx => currentTaskKind.Get(ctx) == "docs"),
                new FlowSwitchCase("Unknown", ctx => true),
            },
        };
        flowSwitchByKind.SetDisplayText("Route Task by Kind");

        var emitTaskDispatchedCoding = new EmitRouteEventActivity
        {
            Id = "EmitTaskDispatchedCoding",
            Name = "Emit ROUTE.TASK.DISPATCHED (coding)",
            EventType = new Input<string>(_ => RouteEvents.TaskDispatched),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            Kind = new Input<string?>(ctx => currentTaskKind.Get(ctx)),
            TargetWorkflow = new Input<string?>(_ => "tdd-for-task"),
        };
        emitTaskDispatchedCoding.SetDisplayText("Emit ROUTE.TASK.DISPATCHED (coding)");

        var emitTaskDispatchedTest = new EmitRouteEventActivity
        {
            Id = "EmitTaskDispatchedTest",
            Name = "Emit ROUTE.TASK.DISPATCHED (test)",
            EventType = new Input<string>(_ => RouteEvents.TaskDispatched),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            Kind = new Input<string?>(_ => "test"),
            TargetWorkflow = new Input<string?>(_ => "test-case-creation"),
        };
        emitTaskDispatchedTest.SetDisplayText("Emit ROUTE.TASK.DISPATCHED (test)");

        var dispatchTestTask = new DispatchWorkflow
        {
            Id = "DispatchTestTask",
            Name = "Dispatch Test Task (test-case-creation)",
            WorkflowDefinitionId = new("test-case-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tasksJson"] = $"[{currentTaskJson.Get(ctx)}]",
                ["contextIds"] = contextIds.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        dispatchTestTask.SetDisplayText("Dispatch Test Task (test-case-creation)");

        var testTaskOk = StepGate("TestTaskOk", "Test Task Succeeded?",
            ctx => IsRoutedSubWorkflowOk(subResult.Get(ctx)),
            failedStepId, failedDetail, "test-case-creation",
            ctx => $"test task '{currentTaskId.Get(ctx)}' failed in test-case-creation");

        var emitTaskDispatchedInvestigation = new EmitRouteEventActivity
        {
            Id = "EmitTaskDispatchedInvestigation",
            Name = "Emit ROUTE.TASK.DISPATCHED (investigation)",
            EventType = new Input<string>(_ => RouteEvents.TaskDispatched),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            Kind = new Input<string?>(_ => "investigation"),
            TargetWorkflow = new Input<string?>(_ => "research"),
        };
        emitTaskDispatchedInvestigation.SetDisplayText("Emit ROUTE.TASK.DISPATCHED (investigation)");

        var dispatchInvestigationTask = new DispatchWorkflow
        {
            Id = "DispatchInvestigationTask",
            Name = "Dispatch Investigation Task (research)",
            WorkflowDefinitionId = new("research"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueId"] = $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}",
                ["topic"] = currentTaskJson.Get(ctx),
                ["workItemJson"] = workItemJson.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        dispatchInvestigationTask.SetDisplayText("Dispatch Investigation Task (research)");

        var investigationTaskOk = StepGate("InvestigationTaskOk", "Investigation Task Succeeded?",
            ctx => IsRoutedSubWorkflowOk(subResult.Get(ctx)),
            failedStepId, failedDetail, "research",
            ctx => $"investigation task '{currentTaskId.Get(ctx)}' failed in research");

        var emitTaskDispatchedDesign = new EmitRouteEventActivity
        {
            Id = "EmitTaskDispatchedDesign",
            Name = "Emit ROUTE.TASK.DISPATCHED (design)",
            EventType = new Input<string>(_ => RouteEvents.TaskDispatched),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            Kind = new Input<string?>(_ => "design"),
            TargetWorkflow = new Input<string?>(_ => "design-proposal"),
        };
        emitTaskDispatchedDesign.SetDisplayText("Emit ROUTE.TASK.DISPATCHED (design)");

        var dispatchDesignTask = new DispatchWorkflow
        {
            Id = "DispatchDesignTask",
            Name = "Dispatch Design Task (design-proposal)",
            WorkflowDefinitionId = new("design-proposal"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueId"] = $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}",
                ["requirement"] = currentTaskJson.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        dispatchDesignTask.SetDisplayText("Dispatch Design Task (design-proposal)");

        var designTaskOk = StepGate("DesignTaskOk", "Design Task Succeeded?",
            ctx => IsRoutedSubWorkflowOk(subResult.Get(ctx)),
            failedStepId, failedDetail, "design-proposal",
            ctx => $"design task '{currentTaskId.Get(ctx)}' failed in design-proposal");

        // Docs task → docs-task (tech_writer writes and reviews the docs). Docs never block:
        // whatever docs-task reports, the loop moves on. Undone docs file an issue inside docs-task.
        var emitTaskDispatchedDocs = new EmitRouteEventActivity
        {
            Id = "EmitTaskDispatchedDocs",
            Name = "Emit ROUTE.TASK.DISPATCHED (docs)",
            EventType = new Input<string>(_ => RouteEvents.TaskDispatched),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            Kind = new Input<string?>(_ => "docs"),
            TargetWorkflow = new Input<string?>(_ => DocsTaskWorkflow.DefinitionId),
        };
        emitTaskDispatchedDocs.SetDisplayText("Emit ROUTE.TASK.DISPATCHED (docs)");

        var dispatchDocsTask = DocsTask("DispatchDocsTask", "Dispatch Docs Task (docs-task)", Tamma.Core.Docs.DocsWork.ModeTask,
            ctx => currentTaskJson.Get(ctx) ?? "", ctx => currentTaskIndex.Get(ctx), repository, branchName, baseBranch, issueNumber, prNumber, prUrl,
            workItemJson, conventions, tenantId, subResult);

        // Out-of-vocabulary task kind → loud escalation through shared sink (never TDD, never silent skip).
        var emitTaskUnknownKind = new EmitRouteEventActivity
        {
            Id = "EmitTaskUnknownKind",
            Name = "Emit ROUTE.TASK.UNKNOWN_KIND",
            EventType = new Input<string>(_ => RouteEvents.TaskUnknownKind),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TaskId = new Input<string?>(ctx => currentTaskId.Get(ctx)),
            RawKind = new Input<string?>(ctx => currentTaskRawKind.Get(ctx)),
        };
        emitTaskUnknownKind.SetDisplayText("Emit ROUTE.TASK.UNKNOWN_KIND");

        var unknownTaskKindEscalate = StepGate("UnknownTaskKindEscalate", "Unknown Task Kind Escalation",
            _ => false,
            failedStepId, failedDetail, "task-router",
            ctx => $"task '{currentTaskId.Get(ctx)}' has unknown kind '{currentTaskRawKind.Get(ctx)}' — escalated to human");

        // ────────────────────────────────────────────────────────────────
        // Story 40-2: TddForTask is a WaitForAgentRunActivity — it dispatches the
        // agent run and SUSPENDS on a durable GitHub Actions bookmark instead
        // of holding the instance Running inside an inline monitor. Outcomes:
        // Received (run finished — success or agent failure, split by TddResultOk),
        // Timeout (durable deadline), Failed (dispatch never succeeded).
        //
        // Input mapping (workflow vars -> AgentExecutionRequest):
        //   Repository    = repository
        //   BranchName    = branchName
        //   IssueNumber   = issueNumber
        //   IssueTitle    = workItemJson (title is carried in workItemJson)
        //   Task          = "implement"  (per-task TDD iteration)
        //   PlanJson      = currentTaskJson (the one-task slice)
        //   SessionId     = deterministic session id for this task
        //   AgentProvider = default "claude-code"
        //   Role / Action = PlanRouting.CodingAgentFor(task kind)
        //   TimeoutMinutes = 30 (TDD task default)
        //
        // Output: AgentExecutionResult is set on the activity's outputs and
        //   the "LastAgentExecutionResult" workflow variable. The loop
        //   simply advances to the next task on either outcome (matches
        //   prior behaviour of the DispatchWorkflow which did not branch).
        // ────────────────────────────────────────────────────────────────
        var tddForTask = new WaitForAgentRunActivity
        {
            Id = "TddForTask",
            Name = "TDD for Task (agent execution)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx)),
            Task = new Input<string>("implement"),
            PlanJson = new Input<string>(ctx => currentTaskJson.Get(ctx)),
            SessionId = new Input<string>(ctx =>
                TaskSessionId.For(issueNumber.Get(ctx), currentTaskIndex.Get(ctx))),
            AgentProvider = new Input<string>("claude-code"),
            // The role and action for the task's kind (code/chore → developer/implement-feature,
            // infra → devops/implement-infrastructure). The API validates the pair and puts
            // the tenant's resolved prompt in the run's plan.
            Role = new Input<string?>(ctx => PlanRouting.CodingAgentFor(currentTaskKind.Get(ctx)).Role),
            Action = new Input<string?>(ctx => PlanRouting.CodingAgentFor(currentTaskKind.Get(ctx)).Action),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            // Story 40-6 — recorded on the AGENT_RUN.* rows; 40-4 checks taskId per index.
            TaskIndex = new Input<int?>(ctx => currentTaskIndex.Get(ctx)),
            TaskId = new Input<string?>(ctx => ReadTaskId(currentTaskJson.Get(ctx))),
            Success = new Output<bool>(tddAgentSuccess),
            ErrorMessage = new Output<string?>(tddAgentError),
            FailureText = new Output<string?>(tddAgentFailure),
            FailureKind = new Output<string?>(tddAgentFailureKind),
            AgentModelFallback = new Input<string?>(ctx => authorModel.Get(ctx)),
            AgentModel = new Output<string?>(authorModel),
        };
        tddForTask.SetDisplayText("TDD for Task (agent execution)");

        // Story 40-2 — Received carries both agent success and agent-reported failure;
        // this gate splits them (success → advance, failure → bounded debug-retry).
        var tddResultOk = new FlowDecision(ctx => tddAgentSuccess.Get(ctx))
        {
            Id = "TddResultOk",
            Name = "Agent Run Succeeded?",
        };
        tddResultOk.SetDisplayText("Agent Run Succeeded?");

        // A run that stopped on a missing program (tamma-desktop #538) or on the agent's
        // question (#578) already asked the person: their stop, no answer, or a second
        // missing program ends the task. A debug retry would run the agent again and ask again.
        var tddStoppedOnMissingTool = new FlowDecision(ctx =>
            EndedByAPersonsAnswer(tddAgentFailureKind.Get(ctx)))
        {
            Id = "TddStoppedOnMissingTool",
            Name = "Stopped on a Missing Program?",
        };
        tddStoppedOnMissingTool.SetDisplayText("Stopped on a Missing Program?");

        var incrementTask = Assign(currentTaskIndex, ctx =>
            (object)(currentTaskIndex.Get(ctx) + 1),
            "IncrementTask", "Next Task");

        // ================================================================
        // 11a. The two pull-request gates before the human merge gate.
        //
        // (1) Security scan (security-scan, awaited): the runner's deterministic scan.
        //     blocked     → a person (needsHuman) with the findings on the PR. Never the
        //                   merge gate. Overriding a block is the catalogued action
        //                   effect:security.scan.override; no path here performs it.
        //     unavailable → recorded (SECURITY.SCAN.UNAVAILABLE + a PR comment) and treated
        //                   as not passed: the human merge gate decides.
        //     passed      → on to the review.
        // (2) Code review panel (code-review-panel, awaited): one read-only review run of
        //     the PR diff per panel role. Any request_changes → a person (needsHuman), with
        //     the findings posted on the PR. An unreadable result fails the cycle. Only an
        //     all-approve result reaches the merge gate. A platform with no read-only
        //     review mode skips the panel with an audit event and goes to the merge gate.
        //
        // Requested changes with actionable findings use the same fix run and budget
        // as final acceptance. The runner's fix task commits and pushes the changes.
        // ================================================================
        var recheckedAfterSync = builder.WithVariable<bool>("RecheckedAfterSync", false).Persisted();
        var scanStatus = builder.WithVariable<string>("SecurityScanStatus", "").Persisted();
        var prReviewDecision = builder.WithVariable<string>("PrReviewDecision", "").Persisted();
        // The commit each gate judged. Checked against the branch head when the merge gate
        // opens, and by the API right before the merge.
        var scannedSha = builder.WithVariable<string>("ScannedSha", "").Persisted();
        var reviewedSha = builder.WithVariable<string>("ReviewedSha", "").Persisted();
        var acceptedSha = builder.WithVariable<string>("AcceptedSha", "").Persisted();
        var reviewMembersJson = builder.WithVariable<string>("ReviewMembersJson", "[]").Persisted();
        var judgedSha = builder.WithVariable<string>("JudgedSha", "").Persisted();
        var judgedHeadDetail = builder.WithVariable<string>("JudgedHeadDetail", "").Persisted();
        var scanRunnerOutdated = builder.WithVariable<bool>("ScanRunnerOutdated", false).Persisted();

        // The base branch's Tamma runner is too old for the two gates. Not an error: a
        // person upgrades it. Comment with the upgrade command, record it, hand over.
        // (Each node is declared on its own line, with a literal id and name, so the
        // wiki's workflow map can read it from this source.)
        var notifyRunnerOutdatedAtScan = NotifyIssue("NotifyRunnerOutdatedAtScan", repository, issueNumber,
            "🔧 The Tamma runner on the base branch is too old to scan or review this pull request. "
            + Tamma.Core.CodeReview.CodeReviewPanel.RunnerUpgradeNote
            + " Until then a person needs to take this pull request from here.",
            new[] { "needs-human" }, tenantId: tenantId, waitForCompletion: true);
        var emitRunnerOutdatedAtScan = GateEvent("EmitRunnerOutdatedAtScan", "Emit REVIEW_GATES.RUNNER.OUTDATED",
            ReviewGateEvents.RunnerOutdated, Tamma.Core.CodeReview.CodeReviewPanel.RunnerOutdated,
            _ => Tamma.Core.CodeReview.CodeReviewPanel.RunnerUpgradeNote, issueNumber, prNumber, repository, tenantId);
        var reportRunnerOutdatedAtScan = NeedsHumanReport("ReportRunnerOutdatedAtScan", "Report Runner Outdated", issueNumber);

        var notifyRunnerOutdatedAtReview = NotifyIssue("NotifyRunnerOutdatedAtReview", repository, issueNumber,
            "🔧 The Tamma runner on the base branch is too old to scan or review this pull request. "
            + Tamma.Core.CodeReview.CodeReviewPanel.RunnerUpgradeNote
            + " Until then a person needs to take this pull request from here.",
            new[] { "needs-human" }, tenantId: tenantId, waitForCompletion: true);
        var emitRunnerOutdatedAtReview = GateEvent("EmitRunnerOutdatedAtReview", "Emit REVIEW_GATES.RUNNER.OUTDATED",
            ReviewGateEvents.RunnerOutdated, Tamma.Core.CodeReview.CodeReviewPanel.RunnerOutdated,
            _ => Tamma.Core.CodeReview.CodeReviewPanel.RunnerUpgradeNote, issueNumber, prNumber, repository, tenantId);
        var reportRunnerOutdatedAtReview = NeedsHumanReport("ReportRunnerOutdatedAtReview", "Report Runner Outdated", issueNumber);

        var scanRunnerOutdatedCheck = new FlowDecision(ctx => scanRunnerOutdated.Get(ctx))
        { Id = "ScanRunnerOutdated", Name = "Runner Too Old To Scan?" };
        scanRunnerOutdatedCheck.SetDisplayText("Runner Too Old To Scan?");

        var panelRunnerOutdatedCheck = new FlowDecision(ctx =>
            prReviewDecision.Get(ctx) == Tamma.Core.CodeReview.CodeReviewPanel.RunnerOutdated)
        { Id = "PanelRunnerOutdated", Name = "Runner Too Old To Review?" };
        panelRunnerOutdatedCheck.SetDisplayText("Runner Too Old To Review?");

        // The merge gate opens only for the commit that was judged. If the branch moved
        // since the scan and the review (or its head cannot be read), their results are
        // stale: a person takes over. Tamma never asks for approval to merge a head
        // nobody scanned.
        var checkJudgedHead = new CheckJudgedHeadActivity
        {
            Id = "CheckJudgedHead",
            Name = "Still The Judged Commit?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            ScannedSha = new Input<string?>(ctx => scannedSha.Get(ctx)),
            ReviewedSha = new Input<string?>(ctx => reviewedSha.Get(ctx)),
            AcceptedSha = new Input<string?>(ctx => acceptedSha.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            JudgedSha = new Output<string?>(judgedSha),
            Detail = new Output<string?>(judgedHeadDetail),
        };
        checkJudgedHead.SetDisplayText("Still The Judged Commit?");

        var notifyJudgedHeadStaleAtGate = NotifyIssue("NotifyJudgedHeadStaleAtGate", repository, issueNumber,
            "⏸️ The pull request branch changed after the security scan and code review ran (found when the merge gate was about to open), "
            + "so nobody has scanned or reviewed the commit it is at now. Tamma did not merge it. "
            + "A person needs to review the new commits, or re-run the cycle for this issue.",
            new[] { "needs-human" }, new[] { "tamma-processing" });
        var emitJudgedHeadStaleAtGate = GateEvent("EmitJudgedHeadStaleAtGate", "Emit REVIEW_GATES.HEAD.MOVED",
            ReviewGateEvents.HeadMoved, Tamma.Core.CodeReview.JudgedHead.Moved,
            ctx => "found when the merge gate was about to open: " + (judgedHeadDetail.Get(ctx) ?? ""),
            issueNumber, prNumber, repository, tenantId);
        var reportJudgedHeadStaleAtGate = NeedsHumanReport("ReportJudgedHeadStaleAtGate", "Report Stale Scan And Review", issueNumber);

        var notifyJudgedHeadStaleAtMerge = NotifyIssue("NotifyJudgedHeadStaleAtMerge", repository, issueNumber,
            "⏸️ The pull request branch changed after the security scan and code review ran (found right before the merge), "
            + "so nobody has scanned or reviewed the commit it is at now. Tamma did not merge it. "
            + "A person needs to review the new commits, or re-run the cycle for this issue.",
            new[] { "needs-human" }, new[] { "tamma-processing" });
        var emitJudgedHeadStaleAtMerge = GateEvent("EmitJudgedHeadStaleAtMerge", "Emit REVIEW_GATES.HEAD.MOVED",
            ReviewGateEvents.HeadMoved, Tamma.Core.CodeReview.JudgedHead.Moved,
            ctx => "found right before the merge: " + (judgedHeadDetail.Get(ctx) ?? ""),
            issueNumber, prNumber, repository, tenantId);
        var reportJudgedHeadStaleAtMerge = NeedsHumanReport("ReportJudgedHeadStaleAtMerge", "Report Stale Scan And Review", issueNumber);

        var securityScan = new DispatchWorkflow
        {
            Id = "SecurityScan",
            Name = "Security Scan",
            WorkflowDefinitionId = new("security-scan"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // Rework rounds, plus one after a merge-time branch sync.
                ["round"] = codeRevisionCount.Get(ctx) + (recheckedAfterSync.Get(ctx) ? 1 : 0),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        securityScan.SetDisplayText("Security Scan");

        // The child's result is checked: a status the gate knows, and proof that the
        // result was posted on the PR. Anything else fails the cycle loud.
        var securityScanOk = StepGate("SecurityScanOk", "Security Scan Reported?",
            ctx =>
            {
                var result = subResult.Get(ctx);
                scanStatus.Set(ctx, ReadString(result, "status"));
                scannedSha.Set(ctx, ReadString(result, "headSha"));
                scanRunnerOutdated.Set(ctx, ReadFlag(result, "runnerOutdated"));
                return IsSecurityScanResult(result);
            },
            failedStepId, failedDetail, "security-scan",
            ctx => DescribeSecurityScanFailure(subResult.Get(ctx)));

        var securityScanRoute = new FlowSwitch
        {
            Id = "SecurityScanRoute",
            Name = "Security Scan Result",
            Cases =
            {
                new FlowSwitchCase("Blocked", ctx => scanStatus.Get(ctx) == Tamma.Core.Security.SecurityScanGate.Blocked),
                new FlowSwitchCase("Passed", ctx => scanStatus.Get(ctx) == Tamma.Core.Security.SecurityScanGate.Passed),
                // unavailable: not passed, and not a block either. The human gate decides.
                new FlowSwitchCase("Unavailable", ctx => scanStatus.Get(ctx) == Tamma.Core.Security.SecurityScanGate.Unavailable),
            },
        };
        securityScanRoute.SetDisplayText("Security Scan Result");

        // The gate above only lets known statuses through, so no case can be missed today.
        // If one ever is, the switch's Default edge fails the cycle loud instead of ending
        // the run silently with nothing reported.
        var securityScanRouteUnknown = StepGate("SecurityScanRouteUnknown", "Security Scan Result Unknown",
            _ => false, failedStepId, failedDetail, "security-scan",
            ctx => $"the security scan returned a status the cycle cannot route: '{scanStatus.Get(ctx)}'");

        var notifySecurityBlocked = NotifyIssue("NotifySecurityScanBlocked", repository, issueNumber,
            "🛑 The security scan found a high or critical finding. The findings are on the pull request. Tamma will not take it to the merge gate: a person must fix the findings or decide to override the block.",
            new[] { "needs-human" });

        var reportSecurityBlocked = new ReportCycleResultActivity
        {
            Id = "ReportSecurityScanBlocked", Name = "Report Security Scan Blocked",
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportSecurityBlocked.SetDisplayText("Report Security Scan Blocked");

        var notifySecurityUnavailable = NotifyIssue("NotifySecurityScanUnavailable", repository, issueNumber,
            "⚠️ The security scan could not run, so it did not pass. The reason is on the pull request. The person at the merge gate decides.");

        var codeReviewPanel = new DispatchWorkflow
        {
            Id = "ReviewPanel",
            Name = "Code Review Panel",
            WorkflowDefinitionId = new("code-review-panel"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["authorModel"] = authorModel.Get(ctx) ?? "",
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx) ?? "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["conventions"] = conventions.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // Rework rounds, plus one after a merge-time branch sync.
                ["round"] = codeRevisionCount.Get(ctx) + (recheckedAfterSync.Get(ctx) ? 1 : 0),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        codeReviewPanel.SetDisplayText("Code Review Panel");

        var reviewPanelOk = StepGate("ReviewPanelOk", "Review Panel Gave A Result?",
            ctx =>
            {
                var result = subResult.Get(ctx);
                prReviewDecision.Set(ctx, ReadString(result, "decision"));
                reviewedSha.Set(ctx, ReadString(result, "headSha"));
                reviewMembersJson.Set(ctx, ReadString(result, "membersJson"));
                return IsReviewPanelResult(result);
            },
            failedStepId, failedDetail, "code-review",
            ctx => DescribeReviewPanelFailure(subResult.Get(ctx)));

        // True: every panel member approved, or the platform cannot run the panel (skipped
        // with an audit event). Both go on to the HUMAN merge gate. False: changes requested.
        var reviewApproved = new FlowDecision(ctx => ReviewPanelAllowsMergeGate(prReviewDecision.Get(ctx)))
        { Id = "ReviewApproved", Name = "Review Approved?" };
        reviewApproved.SetDisplayText("Review Approved?");

        var reviewCanRevise = new FlowDecision(ctx =>
            codeRevisionCount.Get(ctx) < Tamma.Core.Acceptance.FinalAcceptance.MaxRevisions
            && ReviewReworkFindings(reviewMembersJson.Get(ctx)).Count > 0)
        { Id = "ReviewCanRevise", Name = "Can Fix Review Findings?" };
        reviewCanRevise.SetDisplayText("Can Fix Review Findings?");

        var reviewChangesStillRequested = NotifyIssue("NotifyReviewChangesRequested", repository, issueNumber,
            "🔍 The code review panel requested changes. The findings are posted on the pull request. Tamma needs a person to address them.",
            new[] { "needs-human" });

        var reportReviewChangesRequested = new ReportCycleResultActivity
        {
            Id = "ReportReviewChangesRequested", Name = "Report Review Changes Requested",
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportReviewChangesRequested.SetDisplayText("Report Review Changes Requested");

        // ================================================================
        // 11c. Final acceptance (final-acceptance, awaited): does the change do what the
        //      issue asked, criterion by criterion? Runs after the review approves and
        //      before the PR is un-drafted.
        //      accept      → un-draft → merge gate.
        //      gaps        → one coding run with the gap list ("fix"), then CI, scan,
        //                    review and acceptance again. Spends the cycle's one revision
        //                    budget (FinalAcceptance.MaxRevisions), shared with review rework.
        //      needs_human → the child already wrote the comment and label: hand over.
        //      error / unreadable → the loud sink (nothing is delivered).
        // ================================================================
        var acceptanceDecision = builder.WithVariable<string>("AcceptanceDecision", "").Persisted();
        var acceptanceGapsJson = builder.WithVariable<string>("AcceptanceGapsJson", "[]").Persisted();
        var reworkSessionKey = builder.WithVariable<string>("ReworkSessionKey", "").Persisted();
        var acceptanceReworkSuccess = builder.WithVariable<bool>("AcceptanceReworkSuccess", false).Persisted();
        var acceptanceReworkError = builder.WithVariable<string>("AcceptanceReworkError", "").Persisted();
        // What the verifier is told about the tests. Set when CI passes.
        const string noCiSummary = "CI did not run for this revision. Judge from the diff and the tests in it.";
        var ciSummary = builder.WithVariable<string>("CiSummary", noCiSummary).Persisted();

        var finalAcceptance = new DispatchWorkflow
        {
            Id = "FinalAcceptance",
            Name = "Final Acceptance",
            WorkflowDefinitionId = new(FinalAcceptanceWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["authorModel"] = authorModel.Get(ctx) ?? "",
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx) ?? "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["requestAnswers"] = clarifyAnswers.Get(ctx) ?? "",
                ["conventions"] = conventions.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["testResults"] = ciSummary.Get(ctx) ?? "",
                ["reviewedSha"] = reviewedSha.Get(ctx) ?? "",
                ["canRevise"] = codeRevisionCount.Get(ctx) < Tamma.Core.Acceptance.FinalAcceptance.MaxRevisions,
                ["round"] = codeRevisionCount.Get(ctx),
                // The gaps the last acceptance round sent back (port of Desktop #505): the
                // same ones still open after the fix go to a person, not another round.
                ["previousGapsJson"] = acceptanceGapsJson.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        finalAcceptance.SetDisplayText("Final Acceptance");

        var acceptanceOk = StepGate("AcceptanceOk", "Acceptance Gave A Result?",
            ctx =>
            {
                var result = subResult.Get(ctx);
                acceptanceDecision.Set(ctx, ReadString(result, "decision"));
                var gaps = ReadString(result, "gapsJson");
                acceptanceGapsJson.Set(ctx, string.IsNullOrWhiteSpace(gaps) ? "[]" : gaps);
                acceptedSha.Set(ctx, ReadString(result, "headSha"));
                return IsAcceptanceResult(result)
                    && (acceptanceDecision.Get(ctx) != Tamma.Core.Acceptance.FinalAcceptance.Gaps
                        || codeRevisionCount.Get(ctx) < Tamma.Core.Acceptance.FinalAcceptance.MaxRevisions);
            },
            failedStepId, failedDetail, FinalAcceptanceWorkflow.DefinitionId,
            ctx => DescribeAcceptanceFailure(subResult.Get(ctx)));

        var acceptanceRoute = new FlowSwitch
        {
            Id = "AcceptanceRoute",
            Name = "Acceptance Result",
            Cases =
            {
                new FlowSwitchCase("Accept", ctx => acceptanceDecision.Get(ctx) == Tamma.Core.Acceptance.FinalAcceptance.Accept),
                new FlowSwitchCase("Gaps", ctx => acceptanceDecision.Get(ctx) == Tamma.Core.Acceptance.FinalAcceptance.Gaps),
                // needs_human (the gate above lets nothing else through)
                new FlowSwitchCase("NeedsHuman", ctx => true),
            },
        };
        acceptanceRoute.SetDisplayText("Acceptance Result");

        var reportAcceptanceNeedsHuman = NeedsHumanReport("ReportAcceptanceNeedsHuman", "Report Acceptance Needs Human", issueNumber);

        var incrementCodeRevision = Assign(codeRevisionCount, ctx =>
        {
            ciSummary.Set(ctx, noCiSummary);
            reworkSessionKey.Set(ctx, Guid.NewGuid().ToString("N"));
            acceptedSha.Set(ctx, "");
            return (object)(codeRevisionCount.Get(ctx) + 1);
        },
            "IncrCodeRevision", "Increment Code Revision");

        var notifyAcceptanceRework = NotifyIssue("NotifyAcceptanceRework", repository, issueNumber,
            "🔁 Sending the change back to implement the findings. CI, the scan, the review and final acceptance will run again.");

        // The gap fix: one coding run on the PR branch with the gap list as its plan slice.
        var acceptanceRework = new WaitForAgentRunActivity
        {
            Id = "AcceptanceRework",
            Name = "Fix Review Or Acceptance Findings",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx)),
            Task = new Input<string>("fix"),
            Role = new Input<string?>(AgentRole.Developer.ToWire()),
            Action = new Input<string?>(ctx => prReviewDecision.Get(ctx) == Tamma.Core.CodeReview.CodeReviewPanel.RequestChanges
                ? AgentAction.AddressReviewComments.ToWire()
                : AgentAction.ImplementFix.ToWire()),
            PlanJson = new Input<string>(ctx => prReviewDecision.Get(ctx) == Tamma.Core.CodeReview.CodeReviewPanel.RequestChanges
                ? ReviewReworkPlanJson(reviewMembersJson.Get(ctx), codeRevisionCount.Get(ctx))
                : AcceptanceReworkPlanJson(acceptanceGapsJson.Get(ctx), codeRevisionCount.Get(ctx))),
            SessionId = new Input<string>(ctx => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"adl-{issueNumber.Get(ctx)}-acceptance-fix-{codeRevisionCount.Get(ctx)}-{reworkSessionKey.Get(ctx)}")),
            AgentProvider = new Input<string>("claude-code"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(acceptanceReworkSuccess),
            FailureText = new Output<string?>(acceptanceReworkError),
            AgentModelFallback = new Input<string?>(ctx => authorModel.Get(ctx)),
            AgentModel = new Output<string?>(authorModel),
        };
        acceptanceRework.SetDisplayText("Fix Review Or Acceptance Findings");

        var acceptanceReworkOk = StepGate("AcceptanceReworkOk", "Gap Fix Succeeded?",
            ctx => acceptanceReworkSuccess.Get(ctx),
            failedStepId, failedDetail, "acceptance-rework",
            ctx => string.IsNullOrWhiteSpace(acceptanceReworkError.Get(ctx))
                ? "the run that fixes the acceptance gaps failed, timed out or could not be dispatched"
                : $"the run that fixes the acceptance gaps failed: {acceptanceReworkError.Get(ctx)}");

        // ================================================================
        // 11b-12. Merge-Approval Gate (sub-workflow — the human APPROVAL_GATE)
        //
        // Replaces the prior bare WaitForPRApprovalActivity (binary approve) +
        // fire-and-forget "merge" dispatch with the 3-way merge/test/reject gate
        // (merge-approval), delivering the PRD test/merge decision point and the
        // FR-19/FR-34 audit trail. On the Merge decision the gate dispatches the
        // SAME "merge" workflow (WaitForCompletion=true) the loop used before; on
        // Test it re-runs CI then re-decides; on Reject/Invalid it labels/escalates.
        // We wait for the gate so the cycle does not race ahead of the human.
        //
        // CRITICAL: the cycle MUST branch on the gate's `outcome` output. Only the
        // "merge" outcome may reach WaitForPRMerged (which blocks on a
        // `pr-merged-{pr}` webhook that fires ONLY on a real merge). reject /
        // escalated finish at a loud human-handoff / error terminal — wiring those
        // into WaitForPRMerged would hang the cycle forever (no webhook will ever
        // fire), leaving the issue stuck `tamma-processing` with no terminal
        // reported to the orchestrator.
        // ================================================================
        // Mark the PR READY FOR REVIEW before the merge gate. The cycle opens its PR
        // as a DRAFT (CreatePullRequest is passed draft = true) and GitHub REFUSES to
        // merge a draft PR — so without this step the cycle passes CI, asks a human to
        // approve the merge, and then the gate's approval path attempts a merge that
        // cannot succeed. Story 31-13 shipped the governed draft verb; this is where
        // the loop actually uses it. A failure must NOT reach the gate (approving a
        // merge that cannot happen is worse than failing loudly), so the Error outcome
        // routes to the shared fail-the-cycle sink.
        var markPrReady = new SetPullRequestDraftActivity
        {
            Id = "MarkPrReadyForReview",
            Name = "Mark PR Ready For Review",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Draft = new Input<bool>(false),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        markPrReady.SetDisplayText("Mark PR Ready For Review");

        // ── Epic 31 P2 — the §4 IS-SUPPORTED CHECK STEP for the un-draft edge
        // (the plan's first instance of the owner-decided mechanism). The check
        // consults the resolved driver's live capabilities BEFORE the action:
        // supported → run markPrReady exactly as today; unsupported → the
        // DG-1 alternative step (mark-satisfied-with-audit-event) and proceed
        // straight to the merge gate — the gate itself is preserved, only the
        // "not mergeable while cooking" guard is lost, and only on platforms
        // that cannot express it. Without this branch, every cycle on a
        // platform without SetDraft would perma-fail at this node (§4's "why
        // this is not optional").
        var checkUndraftSupported = new CheckPlatformCapabilityActivity
        {
            Id = "CheckUndraftSupported",
            Name = "Un-draft Supported?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            Capability = new Input<string>("PrLifecycle"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        checkUndraftSupported.SetDisplayText("Un-draft Supported?");

        // DG-1's alternative step — the un-draft is MARKED SATISFIED with a
        // loud audit row (silent skips are forbidden, §4.4); the cycle then
        // opens the merge gate. Shared by BOTH the check step's Unsupported
        // edge (the designed path) and markPrReady's Unsupported outcome (the
        // §4.3 safety net for a stale/lying probe).
        var markDraftSkipped = new EmitCycleEventActivity
        {
            Id = "MarkDraftSkipped",
            Name = "Emit GIT.PR_DRAFT_SET.SKIPPED",
            EventType = new Input<string>(_ => "GIT.PR_DRAFT_SET.SKIPPED"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            StepId = new Input<string?>("MarkPrReadyForReview"),
            ErrorDetail = new Input<string?>(
                "capability_unsupported: platform cannot toggle PR draft state; "
                + "un-draft marked satisfied per DG-1 and the cycle proceeds to the merge gate"),
        };
        markDraftSkipped.SetDisplayText("Emit GIT.PR_DRAFT_SET.SKIPPED");

        var mergeApprovalGate = new DispatchWorkflow
        {
            Id = "MergeApprovalGate",
            Name = "Merge Approval Gate",
            WorkflowDefinitionId = new("merge-approval"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                // The commit the scan and review judged: the merge happens only if the
                // branch is still at it. Empty when nothing was judged for a commit.
                ["expectedHeadSha"] = judgedSha.Get(ctx) ?? "",
                ["callerRetestsSync"] = true,
                // The merge must not close the issue: the cycle closes it after deploying.
                ["closeAssociatedIssue"] = false,
                // branch-sync at the gate needs the base and the work item (conflict prompt).
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true), // block until the human decides + the gate acts
            Result = new(subResult),       // capture the gate's outputs (incl. `outcome`)
        };
        mergeApprovalGate.SetDisplayText("Merge Approval Gate");

        // Gate outcome: "merge" | "reject" | "escalated" (MergeApprovalWorkflow's
        // `outcome` output). Defaults to "escalated" when the gate returns nothing
        // parseable so an unreadable result is treated as a loud non-merge (never a
        // silent merge), keeping the cycle on a terminal path.
        var gateOutcome = builder.WithVariable<string>("GateOutcome", "escalated").Persisted();
        var extractGateOutcome = Assign(gateOutcome, ctx =>
        {
            var result = subResult.Get(ctx);
            if (result != null && result.TryGetValue("outcome", out var o))
            {
                var token = o?.ToString();
                if (!string.IsNullOrWhiteSpace(token)) return (object)token;
            }
            return (object)"escalated";
        }, "ExtractGateOutcome", "Extract Gate Outcome");

        // Branch the cycle on the gate outcome. ONLY "merge" continues to
        // WaitForPRMerged; everything else reaches a loud terminal.
        var canRecheckAfterSync = new FlowDecision(ctx => !recheckedAfterSync.Get(ctx))
        {
            Id = "CanRecheckAfterSync", Name = "First Merge-Time Branch Change?",
        };
        canRecheckAfterSync.SetDisplayText("First Merge-Time Branch Change?");
        var markRecheckedAfterSync = Assign(recheckedAfterSync, _ => true, "MarkRecheckedAfterSync", "Record Branch Recheck");

        var gateOutcomeSwitch = new FlowSwitch
        {
            Id = "GateOutcomeSwitch",
            Name = "Gate Outcome",
            Cases =
            {
                new FlowSwitchCase("Merge", ctx => gateOutcome.Get(ctx) == "merge"),
                new FlowSwitchCase("Reject", ctx => gateOutcome.Get(ctx) == "reject"),
                // The merge was refused: the branch moved after it was scanned and reviewed.
                new FlowSwitchCase("Stale", ctx => gateOutcome.Get(ctx) == MergeApprovalWorkflow.StaleOutcome),
                // The branch was updated from its base at the gate (CI re-ran): nothing was
                // merged. Re-scan and re-review the new commit, then ask the person again.
                new FlowSwitchCase("Synced", ctx => gateOutcome.Get(ctx) == MergeApprovalWorkflow.SyncedOutcome),
                new FlowSwitchCase("Escalated", ctx => true), // escalated + any unknown
            },
        };
        gateOutcomeSwitch.SetDisplayText("Gate Outcome");

        var notifyBranchSyncedAtGate = NotifyIssue("NotifyBranchSyncedAtGate", repository, issueNumber,
            "🔄 The pull request head changed. Tamma will run CI, scan and review the new commit, then ask for merge approval again.");

        // Non-merge terminals: reject = human handoff; escalated = error report.
        var notifyMergeRejected = NotifyIssue("NotifyMergeRejected", repository, issueNumber,
            "🚫 PR rejected at the merge-approval gate. Needs human follow-up.",
            new[] { "tamma-rejected", "needs-human" }, new[] { "tamma-processing" });
        var notifyMergeEscalated = NotifyIssue("NotifyMergeEscalated", repository, issueNumber,
            "⚠️ Merge-approval gate escalated (failed merge / invalid decision). Needs human attention.",
            new[] { "tamma-error", "needs-human" }, new[] { "tamma-processing" });
        // Durable merge-SLA escalation (§Missing #6): the merge was approved but the
        // `pr-merged` webhook never arrived within the SLA. A human must check the PR /
        // merge status — a needs-human handoff, not a cycle error.
        var notifyMergeTimeout = NotifyIssue("NotifyMergeTimeout", repository, issueNumber,
            "⏰ Merge approved but not confirmed within the SLA (no merge webhook). Needs human attention.",
            new[] { "needs-human" }, new[] { "tamma-processing" });

        // ================================================================
        // 13. Wait for PR Merged (bookmark — blocks until merged)
        // ================================================================
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        var waitForMerged = new WaitForPRMergedActivity
        {
            Id = "WaitForPRMerged",
            Name = "Wait for PR Merged",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            // Epic 31 P4 M2 — the bookmark name folds tenant + repo in (the
            // merge-approval gate's SECURITY C2 convention) so the webhook
            // resume seam is tenant-scoped.
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitForMerged.SetDisplayText("Wait for PR Merged");

        // ================================================================
        // 14. Update & Close Issue
        // ================================================================
        // The only place the cycle closes the issue: after a successful deployment (the
        // PR body only references the issue and the merge is told not to close it). The
        // close runs first and must be confirmed; only then is the "resolved" comment and
        // the tamma-completed label posted, so a failed close never leaves a "resolved"
        // issue behind.
        var closeIssue = new DispatchWorkflow
        {
            Id = "CloseIssue",
            Name = "Close Issue",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["message"] = "",
                ["closeIssue"] = true,
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        closeIssue.SetDisplayText("Close Issue");

        var postResolved = new DispatchWorkflow
        {
            Id = "PostResolved",
            Name = "Post Resolved",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["message"] = "🎉 PR merged and deployed. Issue resolved.",
                ["addLabels"] = new[] { "tamma-completed" },
                ["removeLabels"] = new[] { "tamma-processing" },
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        postResolved.SetDisplayText("Post Resolved");

        var postResolvedOk = StepGate("PostResolvedOk", "Resolved Comment Posted?",
            ctx => IsIssueUpdateConfirmed(subResult.Get(ctx)),
            failedStepId, failedDetail, "close-issue",
            ctx => "the issue is closed but the resolved comment / labels were not confirmed: "
                   + DescribeIssueUpdateFailure(subResult.Get(ctx)));

        var closeIssueOk = StepGate("CloseIssueOk", "Issue Closed?",
            ctx => IsIssueUpdateConfirmed(subResult.Get(ctx)),
            failedStepId, failedDetail, "close-issue",
            ctx => "update-issue-status did not confirm the issue was closed: "
                   + DescribeIssueUpdateFailure(subResult.Get(ctx)));

        // ================================================================
        // 15. Deployment Pipeline (sub-workflow — dev → staging → production)
        // ================================================================
        var deploymentPipeline = new DispatchWorkflow
        {
            Id = "DeploymentPipeline",
            Name = "Deployment Pipeline",
            WorkflowDefinitionId = new("deployment-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["mergeSha"] = mergeSha.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["requireProdApproval"] = requireProdApproval.Get(ctx),
                ["skipRelease"] = !string.IsNullOrWhiteSpace(releaseConfigJson.Get(ctx)),
            }),
            WaitForCompletion = new(true), // wait — need deployment result before reporting
            Result = new(subResult),
        };
        deploymentPipeline.SetDisplayText("Deployment Pipeline");

        // ================================================================
        // Exit paths — all report to orchestrator
        // ================================================================
        var reportSuccess = new ReportCycleResultActivity
        {
            Id = "ReportSuccess", Name = "Report Success",
            Reason = new("success"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportSuccess.SetDisplayText("Report Success");

        var reportDeferred = new ReportCycleResultActivity
        {
            Id = "ReportDeferred", Name = "Report Deferred",
            Reason = new("deferred"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportDeferred.SetDisplayText("Report Deferred");

        var reportSplit = new ReportCycleResultActivity
        {
            Id = "ReportSplit", Name = "Report Split",
            Reason = new("split"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportSplit.SetDisplayText("Report Split");

        var reportNeedsHuman = new ReportCycleResultActivity
        {
            Id = "ReportNeedsHuman", Name = "Report Needs Human",
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportNeedsHuman.SetDisplayText("Report Needs Human");

        var reportError = new ReportCycleResultActivity
        {
            Id = "ReportError", Name = "Report Error",
            Reason = new("error"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportError.SetDisplayText("Report Error");

        // The merge gate's terminals get their OWN report activities. Wired to the shared
        // ReportNeedsHuman / ReportError, the report never ran from here (the notify ran,
        // then the cycle finished with no result reported). Runtime-tested in
        // SingleIssueCycleCrashReEntryTests.
        var reportMergeRejected = new ReportCycleResultActivity
        {
            Id = "ReportMergeRejected", Name = "Report Merge Rejected",
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportMergeRejected.SetDisplayText("Report Merge Rejected");

        var reportMergeEscalated = new ReportCycleResultActivity
        {
            Id = "ReportMergeEscalated", Name = "Report Merge Escalated",
            Reason = new("error"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportMergeEscalated.SetDisplayText("Report Merge Escalated");

        var reportMergeTimeout = new ReportCycleResultActivity
        {
            Id = "ReportMergeTimeout", Name = "Report Merge Timeout",
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        reportMergeTimeout.SetDisplayText("Report Merge Timeout");

        // ================================================================
        // Issue notifications (fire-and-forget sub-workflow dispatches)
        // ================================================================
        var notifyProcessing = NotifyIssue("NotifyProcessing", repository, issueNumber,
            "🤖 Tamma is processing this issue.", new[] { "tamma-processing" });
        var notifyInvalid = NotifyIssue("NotifyInvalid", repository, issueNumber,
            "❌ Cannot process this issue.", new[] { "tamma-error" });
        var notifyContextDone = NotifyIssue("NotifyContextDone", repository, issueNumber,
            "📋 Context gathered. Generating implementation plan...");
        var notifyPlanDone = NotifyIssue("NotifyPlanDone", repository, issueNumber,
            "📝 Plan generated. Sending for panel review...");
        var notifyPlanApproved = NotifyIssue("NotifyPlanApproved", repository, issueNumber,
            "✅ Plan approved. Creating implementation tasks...");
        var notifyDeferred = NotifyIssue("NotifyDeferred", repository, issueNumber,
            "⏸️ Items deferred to new issues. Closing.", new[] { "deferred" }, new[] { "tamma-processing" });
        var notifySplit = NotifyIssue("NotifySplit", repository, issueNumber,
            "🔀 Issue decomposed into sub-issues. Closing.", new[] { "split" }, new[] { "tamma-processing" });
        var notifyNeedsHuman = NotifyIssue("NotifyNeedsHuman", repository, issueNumber,
            "🙋 Needs human decision. See discussion.", new[] { "needs-human" });
        var notifyPlanRevision = NotifyIssue("NotifyPlanRevision", repository, issueNumber,
            "🔄 Plan needs modification. Revising...");
        var notifyTaskRevision = NotifyIssue("NotifyTaskRevision", repository, issueNumber,
            "🔄 Tasks need changes. Revising...");

        // Revision counters and max checks
        var incrementPlanRevision = Assign(planRevisionCount, ctx =>
            (object)(planRevisionCount.Get(ctx) + 1),
            "IncrPlanRevision", "Increment Plan Revision");

        var planMaxRevisionsCheck = new FlowDecision(ctx => planRevisionCount.Get(ctx) >= 3)
        {
            Id = "PlanMaxRevisions",
            Name = "Plan Max Revisions?"
        };
        planMaxRevisionsCheck.SetDisplayText("Plan Max Revisions?");

        var taskRevisionCount = builder.WithVariable<int>("TaskRevisionCount", 0).Persisted();
        var incrementTaskRevision = Assign(taskRevisionCount, ctx =>
            (object)(taskRevisionCount.Get(ctx) + 1),
            "IncrTaskRevision", "Increment Task Revision");

        var taskMaxRevisionsCheck = new FlowDecision(ctx => taskRevisionCount.Get(ctx) >= 3)
        {
            Id = "TaskMaxRevisions",
            Name = "Task Max Revisions?"
        };
        taskMaxRevisionsCheck.SetDisplayText("Task Max Revisions?");
        var notifyTasksApproved = NotifyIssue("NotifyTasksApproved", repository, issueNumber,
            "✅ Tasks approved. Starting implementation...");
        var notifyBranchCreated = NotifyIssue("NotifyBranchCreated", repository, issueNumber,
            "🌿 Branch created. Running TDD cycle...");
        var notifyTddDone = NotifyIssue("NotifyTddDone", repository, issueNumber,
            "✅ TDD complete. Creating PR...");
        var notifyCiPassed = NotifyIssue("NotifyCiPassed", repository, issueNumber,
            "✅ CI passed. Starting the security scan and the code review panel...");
        var notifyError = NotifyIssue("NotifyError", repository, issueNumber,
            "❌ Error encountered.", new[] { "tamma-error" }, new[] { "tamma-processing" });

        // ================================================================
        // Cycle-scoped DCB events (Phase A §Missing #1) — emitted at the
        // orchestration boundaries via the durable engine event drain
        // (TammaEventEmitter, NOT a direct IEventRepository). The composed
        // activities already auto-emit their own per-step events; these stamp the
        // cycle's own lifecycle so time-travel debugging can see when the roundabout
        // started, which step failed it, and whether it completed.
        // ================================================================
        var emitCycleStarted = new EmitCycleEventActivity
        {
            Id = "EmitCycleStarted", Name = "Emit CYCLE.STARTED",
            EventType = new Input<string>(_ => CycleEvents.Started),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        emitCycleStarted.SetDisplayText("Emit CYCLE.STARTED");

        // Delivery acknowledgements: written only after the platform confirmed the delivery,
        // independent of how the attempt ends (CYCLE.OUTCOME.RECORDED) or the re-entry marker.
        EmitCycleEventActivity DeliveryAck(string id, string kind)
        {
            var ack = new EmitCycleEventActivity
            {
                Id = id, Name = $"Emit CYCLE.DELIVERY.ACKNOWLEDGED ({kind})",
                EventType = new Input<string>(_ => CycleEvents.DeliveryAcknowledged),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DeliveryKind = new Input<string?>(_ => kind),
            };
            ack.SetDisplayText($"Emit CYCLE.DELIVERY.ACKNOWLEDGED ({kind})");
            return ack;
        }
        var ackAnswerDelivered = DeliveryAck("AckAnswerDelivered", "answer");
        var ackResolvedDelivered = DeliveryAck("AckResolvedDelivered", "resolved");

        var emitCycleCompleted = new EmitCycleEventActivity
        {
            Id = "EmitCycleCompleted", Name = "Emit CYCLE.COMPLETED",
            EventType = new Input<string>(_ => CycleEvents.Completed),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        emitCycleCompleted.SetDisplayText("Emit CYCLE.COMPLETED");

        // ================================================================
        // Shared LOUD fail-the-cycle sink (Phase A §Missing #1/#2). EVERY result
        // gate's failure edge converges here: stamp the cycle's CYCLE.STEP_FAILED
        // audit row (with the failing stepId + the underlying detail), fire the
        // tamma-error notification, then reportError → finish. No swallowed
        // COMPLETED, no proceed-with-empty-data, no dangling edge.
        // ================================================================
        var emitStepFailed = new EmitCycleEventActivity
        {
            Id = "EmitStepFailed", Name = "Emit CYCLE.STEP_FAILED",
            EventType = new Input<string>(_ => CycleEvents.StepFailed),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            StepId = new Input<string?>(ctx => failedStepId.Get(ctx)),
            ErrorDetail = new Input<string?>(ctx => failedDetail.Get(ctx)),
        };
        emitStepFailed.SetDisplayText("Emit CYCLE.STEP_FAILED");

        // ================================================================
        // Result-validation gates (Phase A §Missing #1/#2) — one per awaited
        // sub-workflow whose critical output the cycle MUST have to proceed. Each
        // gate's False edge routes to the shared fail-the-cycle sink (no empty/plain
        // fallback, no proceed-with-empty-data). The plan/task REVIEW steps already
        // self-validate to "needsHuman" (a loud terminal), and branch creation is
        // already gated by branchOutcomeSwitch — so those are not re-gated here.
        // ================================================================
        var contextOk = StepGate("ContextOk", "Context OK?",
            ctx => !string.IsNullOrWhiteSpace(poSummary.Get(ctx)) || !string.IsNullOrWhiteSpace(contextIds.Get(ctx)),
            failedStepId, failedDetail, "context-gathering",
            _ => "context-gathering returned no summary or context ids");

        var planOk = StepGate("PlanOk", "Plan OK?",
            ctx => !string.IsNullOrWhiteSpace(planJson.Get(ctx)),
            failedStepId, failedDetail, "plan-generation",
            _ => "plan-generation returned an empty plan");

        var tasksOk = StepGate("TasksOk", "Tasks OK?",
            ctx => HasTasks(tasksJson.Get(ctx)),
            failedStepId, failedDetail, "task-creation",
            _ => "task-creation returned no tasks (empty or unparseable task list)");
        // RESOLVED (SingleIssueCycle.md §Missing #6 — was a DEFERRED follow-up):
        // WaitForPRMerged is the ONLY unbounded human/webhook wait left in the cycle
        // (the old binary WaitForPRApprovalActivity was retired for the merge-approval
        // gate). It now arms a DURABLE `context.DelayFor` merge SLA alongside its
        // `pr-merged-{pr}` bookmark (Adl:PrMergeTimeoutMinutes, default 12h) and exposes
        // a `TimedOut` outcome — so a never-delivered merge webhook escalates to the
        // needs-human terminal (notifyMergeTimeout → reportNeedsHuman) instead of
        // hanging the loop forever. See the WaitForPRMerged wiring below and the
        // durable-timer precedents (WaitForCIResultsActivity / EscalateToSeniorActivity).

        var prOk = StepGate("PrOk", "PR OK?",
            ctx => prNumber.Get(ctx) > 0,
            failedStepId, failedDetail, "pull-request",
            _ => "pull-request returned no PR number (cannot wait on a non-existent PR)");

        var deployOk = StepGate("DeployOk", "Deploy OK?",
            ctx => IsDeploySuccessful(subResult.Get(ctx)),
            failedStepId, failedDetail, "deployment-pipeline",
            _ => "deployment-pipeline did not report a successful deployment");

        // ================================================================
        // TDD per-task FAILURE → tdd-with-debug-retry (Phase A §Missing #3/#4).
        // A failed agent run no longer advances the loop silently (false success).
        // It dispatches the EXISTING tdd-with-debug-retry sub-workflow (bounded
        // debug-retry) for the one-task slice; on its success the loop advances, on
        // its failure the cycle fails LOUD (needsHuman handoff). LLM/agent work stays
        // mediated — no direct provider call here.
        // ================================================================
        var dispatchTddRetry = new DispatchWorkflow
        {
            Id = "DispatchTddRetry",
            Name = "TDD Debug Retry (failed task)",
            WorkflowDefinitionId = new("tdd-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["storyId"] = $"adl-{issueNumber.Get(ctx)}-task-{currentTaskIndex.Get(ctx)}",
                ["planJson"] = currentTaskJson.Get(ctx),
                ["repositoryUrl"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                // What the task's agent run reported: the retry starts with a diagnosis of it.
                ["failure"] = string.IsNullOrWhiteSpace(tddAgentError.Get(ctx))
                    ? "the agent run for the task failed without a reason" : tddAgentError.Get(ctx)!,
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["conventions"] = conventions.Get(ctx) ?? "",
                ["role"] = PlanRouting.CodingAgentFor(currentTaskKind.Get(ctx)).Role,
                ["action"] = PlanRouting.CodingAgentFor(currentTaskKind.Get(ctx)).Action,
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        dispatchTddRetry.SetDisplayText("TDD Debug Retry (failed task)");

        var tddRetryOk = StepGate("TddRetryOk", "TDD Recovered?",
            ctx =>
            {
                var result = subResult.Get(ctx);
                return result != null && result.TryGetValue("success", out var s)
                    && (s is true || string.Equals(s?.ToString(), "True", StringComparison.OrdinalIgnoreCase));
            },
            failedStepId, failedDetail, "tdd-with-debug-retry",
            ctx => subResult.Get(ctx)?.GetValueOrDefault("errorMessage")?.ToString()
                   ?? "TDD did not converge for a task after debug retries");

        var notifyTddRetry = NotifyIssue("NotifyTddRetry", repository, issueNumber,
            "🔁 A task failed TDD — running bounded debug-retry...");
        var notifyTddFailed = NotifyIssue("NotifyTddFailed", repository, issueNumber,
            "❌ A task could not converge in TDD. Needs human attention.",
            new[] { "tamma-error", "needs-human" }, new[] { "tamma-processing" });

        // Story 40-2 — the agent-run wait timed out or never dispatched: escalate
        // (needs-human), never the debug-retry leg. Always takes False; it only stamps
        // the failed-step context for the shared CYCLE.STEP_FAILED sink.
        var tddWaitEscalate = StepGate("TddWaitEscalate", "Agent Run Timed Out / Not Dispatched",
            _ => false,
            failedStepId, failedDetail, "tdd-agent-run",
            ctx => tddAgentFailure.Get(ctx) ?? "the agent run timed out or could not be dispatched");

        // ================================================================
        // 10z. Docs impact check (docs-task, mode impact). tech_writer/review-docs reads the
        // branch diff: approve → no docs needed; changes → tech_writer writes them (one
        // revision). Docs never block the merge: undone docs file an issue inside docs-task.
        // ================================================================
        var docsImpactCheck = DocsTask("DocsImpactCheck", "Docs Impact Check (docs-task)", Tamma.Core.Docs.DocsWork.ModeImpact,
            _ => "", _ => -1, repository, branchName, baseBranch, issueNumber, prNumber, prUrl,
            workItemJson, conventions, tenantId, subResult);

        // ================================================================
        // branch-sync — right before the CI gate, bring the branch up to date with
        // its base (only when the platform says the merge needs it) and resolve
        // conflicts. Everything after (CI, scan, review panel, merge gate) then
        // sees the synced code, so the child does not re-run CI itself (reTest=false).
        // Synced → the CI gate. A person is needed → needs-human. Anything else →
        // the loud sink.
        // ================================================================
        var branchSync = new DispatchWorkflow
        {
            Id = "BranchSync",
            Name = "Branch Sync",
            WorkflowDefinitionId = new(BranchSyncWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["reTest"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        branchSync.SetDisplayText("Branch Sync");

        var branchSyncRoute = new FlowSwitch
        {
            Id = "BranchSyncRoute",
            Name = "Branch Sync Result",
            Cases =
            {
                new FlowSwitchCase("Synced", ctx =>
                    Tamma.Core.BranchSync.BranchSyncOutcome.IsSynced(ReadString(subResult.Get(ctx), "outcome"))),
                new FlowSwitchCase("NeedsHuman", ctx =>
                    ReadString(subResult.Get(ctx), "outcome") == Tamma.Core.BranchSync.BranchSyncOutcome.NeedsHuman),
            },
        };
        branchSyncRoute.SetDisplayText("Branch Sync Result");

        var branchSyncUnknown = StepGate("BranchSyncUnknown", "Branch Sync Result Unknown",
            _ => false, failedStepId, failedDetail, "branch-sync",
            ctx => $"branch-sync returned no outcome the cycle can route: '{ReadString(subResult.Get(ctx), "outcome")}'");

        var notifyBranchSyncNeedsHuman = NotifyIssue("NotifyBranchSyncNeedsHuman", repository, issueNumber,
            "⚠️ Tamma could not bring the pull request branch up to date with its base branch. The reason is on the pull request. A person needs to resolve the conflicts.",
            new[] { "needs-human" });
        var reportBranchSyncNeedsHuman = NeedsHumanReport("ReportBranchSyncNeedsHuman", "Report Branch Sync Needs Human", issueNumber);

        // ================================================================
        // CI gate after the TDD loop, before approval (Phase A §Missing #4) —
        // dispatch the EXISTING ci-with-debug-retry sub-workflow (bounded CI
        // debug-retry) for the PR branch. Passed → code review + merge gate;
        // failed → fail-the-cycle sink (no merge of red CI). Wires the previously
        // orphaned notifyCiPassed milestone notification.
        // ================================================================
        var ciGate = new DispatchWorkflow
        {
            Id = "CiGate",
            Name = "CI Gate (ci-with-debug-retry)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        ciGate.SetDisplayText("CI Gate (ci-with-debug-retry)");

        // ── Epic 31 P3 — the §4 IS-SUPPORTED CHECK STEP for the CI action
        // (owner mechanism, second instance after P2's un-draft edge). The
        // check consults the resolved driver's live capabilities BEFORE the CI
        // gate dispatches: supported → run ci-with-debug-retry exactly as
        // today; unsupported → the DG-7 alternative step below. Without this
        // branch a platform without CI dispatch would burn the full debug-retry
        // budget before failing the cycle.
        var checkCiSupported = new CheckPlatformCapabilityActivity
        {
            Id = "CheckCiSupported",
            Name = "CI Dispatch Supported?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            Capability = new Input<string>("Actions"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        checkCiSupported.SetDisplayText("CI Dispatch Supported?");

        // DG-7's alternative step — the CI gate is SKIPPED with a loud audit
        // row (silent skips are forbidden, §4.4) and the cycle routes to code
        // review + the HUMAN merge-approval gate: with the CI gate unsatisfied
        // the cycle can NEVER auto-merge — a human decides the merge, with the
        // CI.WORKFLOW_DISPATCH.SKIPPED event on the record. Shared by BOTH the
        // check step's Unsupported edge (the designed path) and the CI gate's
        // typed ciUnsupported result (the §4.3 safety net for a stale probe).
        var markCiSkipped = new EmitCycleEventActivity
        {
            Id = "MarkCiSkipped",
            Name = "Emit CI.WORKFLOW_DISPATCH.SKIPPED",
            EventType = new Input<string>(_ => "CI.WORKFLOW_DISPATCH.SKIPPED"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            StepId = new Input<string?>("CiGate"),
            ErrorDetail = new Input<string?>(
                "capability_unsupported: platform cannot dispatch CI workflows; "
                + "CI gate skipped per DG-7 — the cycle proceeds to code review and the HUMAN "
                + "merge-approval gate (never an auto-merge without CI)"),
        };
        markCiSkipped.SetDisplayText("Emit CI.WORKFLOW_DISPATCH.SKIPPED");

        // §4.3 safety net — the CI gate's result can carry ciUnsupported=true
        // (typed capability_unsupported observed INSIDE ci-with-debug-retry
        // when the check step's probe was stale/lying). Routes to the SAME
        // alternative step; only then does the pass/fail gate run.
        var ciUnsupportedRouter = new FlowDecision(ctx =>
        {
            var result = subResult.Get(ctx);
            return result != null && result.TryGetValue("ciUnsupported", out var u)
                && (u is true || string.Equals(u?.ToString(), "True", StringComparison.OrdinalIgnoreCase));
        })
        { Id = "CiUnsupportedRouter", Name = "CI Unsupported?" };
        ciUnsupportedRouter.SetDisplayText("CI Unsupported?");

        var ciOk = StepGate("CiOk", "CI Passed?",
            ctx =>
            {
                var result = subResult.Get(ctx);
                var passed = result != null && result.TryGetValue("passed", out var p)
                    && (p is true || string.Equals(p?.ToString(), "True", StringComparison.OrdinalIgnoreCase));
                if (passed) ciSummary.Set(ctx, "CI passed on the pull request branch (build and tests).");
                return passed;
            },
            failedStepId, failedDetail, "ci-with-debug-retry",
            ctx => subResult.Get(ctx)?.GetValueOrDefault("errorMessage")?.ToString()
                   ?? "CI did not pass after debug retries");

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart
        // ================================================================
        var flowchart = new Flowchart
        {
            Id = "SingleIssueCycleFlowchart",
            Start = initInputs,
            Activities =
            {
                // Main flow
                initInputs, readConventions, loadItem, emitLoadFailed, validateItem,
                // Story 41-29: Issue-level pre-route
                readTriage, resolveIssuePreRoute, emitIssuePrerouted, issuePreRoute,
                answerQuestion, extractQuestionAnswer, answerQuestionOk, notifyQuestionAnswered,
                questionAnswerPostedOk, ackAnswerDelivered, reportQuestionAnswered, reportPreRouteNeedsHuman,
                emitCycleStarted,
                triagedAlready, readTriageFindings, readTriageClarification, useTriageResults, triageFindingsUsable,
                // Ask for requirements before planning
                scoreAmbiguity, extractAmbiguity, ambiguityOk, recordVerdictAtIntake, needsClarification,
                askClarifyingQuestions, extractClarification, clarificationOutcome,
                applyClarification, recordVerdictAfterClarification, notifyClarified, clarificationFailed,
                handOffClarification, clarificationHandOffPosted, emitClarificationHandedOff, reportClarificationNeedsHuman,
                gatherContext, extractContext, contextOk,
                generatePlan, extractPlan, planOk,
                reviewPlan, extractReviewDecision, reviewOutcome,
                createDeferredIssues, createSplitIssues,
                createTasks, extractTasks, tasksOk,
                reviewTasks, extractTaskReview, taskReviewOutcome,
                createBranch, extractBranch, branchOutcomeSwitch, notifyBranchFailed,
                createPR, extractPR, prOk,
                createTestCases,
                initTaskLoop, taskSequenceOk, emitTaskSequenced, computeTaskResumeIndex, taskResumeOk, applyTaskResume,
                hasMoreTasks, extractCurrentTask,
                // Story 41-29: Task-level flow router
                extractCurrentTaskKind, flowSwitchByKind,
                emitTaskDispatchedCoding,
                emitTaskDispatchedTest, dispatchTestTask, testTaskOk,
                emitTaskDispatchedInvestigation, dispatchInvestigationTask, investigationTaskOk,
                emitTaskDispatchedDesign, dispatchDesignTask, designTaskOk,
                emitTaskDispatchedDocs, dispatchDocsTask, docsImpactCheck,
                emitTaskUnknownKind, unknownTaskKindEscalate,
                tddForTask, incrementTask,
                tddResultOk, tddStoppedOnMissingTool, tddWaitEscalate,
                dispatchTddRetry, tddRetryOk, notifyTddRetry, notifyTddFailed,
                branchSync, branchSyncRoute, branchSyncUnknown, notifyBranchSyncNeedsHuman, reportBranchSyncNeedsHuman,
                checkCiSupported, markCiSkipped, ciGate, ciUnsupportedRouter, ciOk, notifyCiPassed,
                securityScan, securityScanOk, securityScanRoute, securityScanRouteUnknown, notifySecurityBlocked, reportSecurityBlocked,
                scanRunnerOutdatedCheck, notifyRunnerOutdatedAtScan, emitRunnerOutdatedAtScan, reportRunnerOutdatedAtScan,
                panelRunnerOutdatedCheck, notifyRunnerOutdatedAtReview, emitRunnerOutdatedAtReview, reportRunnerOutdatedAtReview,
                checkJudgedHead, notifyJudgedHeadStaleAtGate, emitJudgedHeadStaleAtGate, reportJudgedHeadStaleAtGate,
                notifyJudgedHeadStaleAtMerge, emitJudgedHeadStaleAtMerge, reportJudgedHeadStaleAtMerge,
                notifySecurityUnavailable, codeReviewPanel, reviewPanelOk,
                reviewApproved,
                reviewCanRevise, reviewChangesStillRequested, reportReviewChangesRequested,
                finalAcceptance, acceptanceOk, acceptanceRoute, reportAcceptanceNeedsHuman,
                incrementCodeRevision, notifyAcceptanceRework, acceptanceRework, acceptanceReworkOk,
                checkUndraftSupported, markPrReady, markDraftSkipped, mergeApprovalGate,
                canRecheckAfterSync, markRecheckedAfterSync, notifyBranchSyncedAtGate,
                extractGateOutcome, gateOutcomeSwitch,
                notifyMergeRejected, notifyMergeEscalated, notifyMergeTimeout,
                waitForMerged, closeIssue, closeIssueOk, postResolved, postResolvedOk, deploymentPipeline, deployOk,
                emitCycleCompleted, ackResolvedDelivered,
                // Notifications (fire-and-forget)
                notifyProcessing, notifyInvalid, notifyContextDone,
                notifyPlanDone, notifyPlanApproved,
                notifyDeferred, notifySplit, notifyNeedsHuman,
                notifyPlanRevision, notifyTaskRevision,
                incrementPlanRevision, planMaxRevisionsCheck,
                incrementTaskRevision, taskMaxRevisionsCheck,
                notifyTasksApproved, notifyBranchCreated,
                notifyTddDone, notifyError,
                // Shared fail-the-cycle sink
                emitStepFailed,
                // Exit paths
                reportSuccess, reportDeferred, reportSplit,
                reportNeedsHuman, reportError, finish,
                reportMergeRejected, reportMergeEscalated, reportMergeTimeout,
            },
            Connections =
            {
                // 0. Init Inputs → Read Conventions → Load Work Item → Validate
                Connect(initInputs, readConventions),
                Connect(readConventions, loadItem),
                ConnectOutcome(loadItem, "Ready", validateItem),
                ConnectOutcome(loadItem, "Failed", emitLoadFailed),
                Connect(emitLoadFailed, reportError),

                // 1. Validate → 1b. Issue Pre-Route (Story 41-29)
                ConnectOutcome(validateItem, "Valid", readTriage),
                Connect(readTriage, resolveIssuePreRoute),
                Connect(resolveIssuePreRoute, emitIssuePrerouted),
                Connect(emitIssuePrerouted, issuePreRoute),

                // Pre-Route: Question → Answer sub-graph (never reaches GatherContext/GeneratePlan/CreateBranch)
                ConnectOutcome(issuePreRoute, "Question", answerQuestion),
                Connect(answerQuestion, extractQuestionAnswer),
                Connect(extractQuestionAnswer, answerQuestionOk),
                ConnectOutcome(answerQuestionOk, "True", notifyQuestionAnswered),
                Connect(notifyQuestionAnswered, questionAnswerPostedOk),
                ConnectOutcome(questionAnswerPostedOk, "True", ackAnswerDelivered),
                Connect(ackAnswerDelivered, reportQuestionAnswered),
                ConnectOutcome(questionAnswerPostedOk, "False", emitStepFailed),
                Connect(reportQuestionAnswered, finish),
                ConnectOutcome(answerQuestionOk, "False", emitStepFailed),

                // Pre-Route: NeedsHuman → defensive escalate terminal
                ConnectOutcome(issuePreRoute, "NeedsHuman", notifyNeedsHuman),
                ConnectOutcome(issuePreRoute, "NeedsHuman", reportPreRouteNeedsHuman),
                Connect(reportPreRouteNeedsHuman, finish),

                // Pre-Route: Plan (bug/feature/chore/docs/security) → existing pipeline unchanged
                ConnectOutcome(issuePreRoute, "Plan", notifyProcessing),
                ConnectOutcome(issuePreRoute, "Plan", emitCycleStarted),
                Connect(emitCycleStarted, triagedAlready),
                ConnectOutcome(triagedAlready, "False", scoreAmbiguity),

                // 1d. Triaged: reuse triage's findings and clarification.
                ConnectOutcome(triagedAlready, "True", readTriageFindings),
                Connect(readTriageFindings, readTriageClarification),
                Connect(readTriageClarification, useTriageResults),
                Connect(useTriageResults, triageFindingsUsable),
                ConnectOutcome(triageFindingsUsable, "True", contextOk),
                ConnectOutcome(triageFindingsUsable, "False", gatherContext),

                // 1c. Ask for requirements before planning.
                Connect(scoreAmbiguity, extractAmbiguity),
                Connect(extractAmbiguity, ambiguityOk),
                ConnectOutcome(ambiguityOk, "True", recordVerdictAtIntake),
                ConnectOutcome(ambiguityOk, "False", emitStepFailed),
                Connect(recordVerdictAtIntake, needsClarification),
                ConnectOutcome(needsClarification, "False", gatherContext),
                ConnectOutcome(needsClarification, "True", askClarifyingQuestions),
                Connect(askClarifyingQuestions, extractClarification),
                Connect(extractClarification, clarificationOutcome),
                //   answers incorporated → planning with the clarified requirement
                ConnectOutcome(clarificationOutcome, "Clarified", applyClarification),
                Connect(applyClarification, recordVerdictAfterClarification),
                Connect(recordVerdictAfterClarification, notifyClarified),
                Connect(recordVerdictAfterClarification, gatherContext),
                //   no answer / still unclear → honest needs-human hand-off
                ConnectOutcome(clarificationOutcome, "HandOff", handOffClarification),
                Connect(handOffClarification, clarificationHandOffPosted),
                ConnectOutcome(clarificationHandOffPosted, "True", emitClarificationHandedOff),
                ConnectOutcome(clarificationHandOffPosted, "False", emitStepFailed),
                Connect(emitClarificationHandedOff, reportClarificationNeedsHuman),
                Connect(reportClarificationNeedsHuman, finish),
                //   the clarification run itself failed → loud sink
                ConnectOutcome(clarificationOutcome, "Failed", clarificationFailed),
                ConnectOutcome(clarificationFailed, "False", emitStepFailed),
                ConnectOutcome(validateItem, "Invalid", notifyInvalid),
                ConnectOutcome(validateItem, "Invalid", reportError),

                // 2. Gather Context → extract → GATE (no-false-success) → notify +
                //    Generate Plan. An empty context fails the cycle LOUD (sink).
                Connect(gatherContext, extractContext),
                Connect(extractContext, contextOk),
                ConnectOutcome(contextOk, "True", notifyContextDone),
                ConnectOutcome(contextOk, "True", generatePlan),
                ConnectOutcome(contextOk, "False", emitStepFailed),

                // 3. Generate Plan → extract → GATE → notify + Review Plan.
                //    An empty plan fails the cycle LOUD (no review-of-nothing).
                Connect(generatePlan, extractPlan),
                Connect(extractPlan, planOk),
                ConnectOutcome(planOk, "True", notifyPlanDone),
                ConnectOutcome(planOk, "True", reviewPlan),
                ConnectOutcome(planOk, "False", emitStepFailed),

                // 4. Review Plan → Route
                Connect(reviewPlan, extractReviewDecision),
                Connect(extractReviewDecision, reviewOutcome),

                // Approved → notify + Create Tasks (parallel)
                ConnectOutcome(reviewOutcome, "Approved", notifyPlanApproved),
                ConnectOutcome(reviewOutcome, "Approved", createTasks),

                // Defer → notify + create issues + report (parallel)
                ConnectOutcome(reviewOutcome, "Defer", notifyDeferred),
                ConnectOutcome(reviewOutcome, "Defer", createDeferredIssues),
                Connect(createDeferredIssues, reportDeferred),
                Connect(reportDeferred, finish),

                // Split → notify + create issues + report (parallel)
                ConnectOutcome(reviewOutcome, "Split", notifySplit),
                ConnectOutcome(reviewOutcome, "Split", createSplitIssues),
                Connect(createSplitIssues, reportSplit),
                Connect(reportSplit, finish),

                // NeedsHuman → notify + report (parallel)
                // NeedsModification → increment → max check → loop or escalate
                ConnectOutcome(reviewOutcome, "NeedsModification", notifyPlanRevision),
                ConnectOutcome(reviewOutcome, "NeedsModification", incrementPlanRevision),
                Connect(incrementPlanRevision, planMaxRevisionsCheck),
                ConnectOutcome(planMaxRevisionsCheck, "False", generatePlan), // loop back
                ConnectOutcome(planMaxRevisionsCheck, "True", notifyNeedsHuman), // escalate
                ConnectOutcome(planMaxRevisionsCheck, "True", reportNeedsHuman),

                // NeedsHuman
                ConnectOutcome(reviewOutcome, "NeedsHuman", notifyNeedsHuman),
                ConnectOutcome(reviewOutcome, "NeedsHuman", reportNeedsHuman),
                Connect(reportNeedsHuman, finish),

                // 5. Create Tasks → extract → GATE → 6. Review Tasks.
                //    No tasks fails the cycle LOUD (no review-of-nothing).
                Connect(createTasks, extractTasks),
                Connect(extractTasks, tasksOk),
                ConnectOutcome(tasksOk, "True", reviewTasks),
                ConnectOutcome(tasksOk, "False", emitStepFailed),

                // 6. Review Tasks → Route
                Connect(reviewTasks, extractTaskReview),
                Connect(extractTaskReview, taskReviewOutcome),

                // Tasks approved → notify + Create Branch (parallel)
                ConnectOutcome(taskReviewOutcome, "Approved", notifyTasksApproved),
                ConnectOutcome(taskReviewOutcome, "Approved", createBranch),
                // Task NeedsChanges → increment → max check → loop or escalate
                ConnectOutcome(taskReviewOutcome, "NeedsChanges", notifyTaskRevision),
                ConnectOutcome(taskReviewOutcome, "NeedsChanges", incrementTaskRevision),
                Connect(incrementTaskRevision, taskMaxRevisionsCheck),
                ConnectOutcome(taskMaxRevisionsCheck, "False", createTasks), // loop back
                ConnectOutcome(taskMaxRevisionsCheck, "True", notifyNeedsHuman), // escalate
                ConnectOutcome(taskMaxRevisionsCheck, "True", reportNeedsHuman),

                // Task NeedsHuman
                ConnectOutcome(taskReviewOutcome, "NeedsHuman", notifyNeedsHuman),
                ConnectOutcome(taskReviewOutcome, "NeedsHuman", reportNeedsHuman),

                // 7. Create Branch → capture result → gate on success (IMPORTANT-5).
                //    The branch step must succeed before the cycle proceeds to PR
                //    creation; a failure routes to a loud terminal (no empty-head
                //    PR, no false "branch created" notify). Both outcomes reach Finish.
                Connect(createBranch, extractBranch),
                Connect(extractBranch, branchOutcomeSwitch),

                // Created → notify + Create Draft PR (parallel)
                ConnectOutcome(branchOutcomeSwitch, "Created", notifyBranchCreated),
                ConnectOutcome(branchOutcomeSwitch, "Created", createPR),

                // Failed → loud human-handoff/error terminal (never PR creation)
                ConnectOutcome(branchOutcomeSwitch, "Failed", notifyBranchFailed),
                ConnectOutcome(branchOutcomeSwitch, "Failed", reportError),

                // 8. Create Draft PR → extract → GATE → 9. Create Test Cases.
                //    prNumber<=0 fails the cycle LOUD (never wait on a non-existent PR).
                Connect(createPR, extractPR),
                Connect(extractPR, prOk),
                ConnectOutcome(prOk, "True", createTestCases),
                ConnectOutcome(prOk, "False", emitStepFailed),

                // 9. Create Test Cases → 10. TDD Loop
                Connect(createTestCases, initTaskLoop),
                // Story 40-4 — re-entry: init → compute resume index → consistent? → apply → loop.
                // Inconsistent (git vs events) → loud failure, never a guess.
                Connect(initTaskLoop, taskSequenceOk),
                ConnectOutcome(taskSequenceOk, "True", computeTaskResumeIndex),
                ConnectOutcome(taskSequenceOk, "False", emitStepFailed),
                Connect(computeTaskResumeIndex, taskResumeOk),
                ConnectOutcome(taskResumeOk, "True", applyTaskResume),
                ConnectOutcome(taskResumeOk, "False", notifyTddFailed),
                ConnectOutcome(taskResumeOk, "False", emitStepFailed),
                Connect(applyTaskResume, emitTaskSequenced),
                Connect(emitTaskSequenced, hasMoreTasks),

                // TDD Loop: more tasks? → extract task → TDD → (recover|advance) → loop
                // Story 19-5 AC-6 (node now WaitForAgentRunActivity, Story 40-2).
                // Completed → advance the loop. Failed → NO LONGER advances silently
                // (the false-success hole, §Missing #3): it routes through the EXISTING
                // tdd-with-debug-retry sub-workflow (bounded debug-retry). Recovered →
                // advance; not converged → fail the cycle LOUD (needs-human sink).
                ConnectOutcome(hasMoreTasks, "True", extractCurrentTask),
                // Story 41-29: extract kind → FlowSwitchByKind → mapped target → incrementTask (or sink)
                Connect(extractCurrentTask, extractCurrentTaskKind),
                Connect(extractCurrentTaskKind, flowSwitchByKind),

                // Code / Infra / Chore / absent → existing coding node (TddForTask) unchanged
                ConnectOutcome(flowSwitchByKind, "Code", emitTaskDispatchedCoding),
                ConnectOutcome(flowSwitchByKind, "Infra", emitTaskDispatchedCoding),
                ConnectOutcome(flowSwitchByKind, "Chore", emitTaskDispatchedCoding),
                Connect(emitTaskDispatchedCoding, tddForTask),

                // Test → test-case-creation → gate → incrementTask (or sink)
                ConnectOutcome(flowSwitchByKind, "Test", emitTaskDispatchedTest),
                Connect(emitTaskDispatchedTest, dispatchTestTask),
                Connect(dispatchTestTask, testTaskOk),
                ConnectOutcome(testTaskOk, "True", incrementTask),
                ConnectOutcome(testTaskOk, "False", emitStepFailed),

                // Investigation → research → gate → incrementTask (or sink)
                ConnectOutcome(flowSwitchByKind, "Investigation", emitTaskDispatchedInvestigation),
                Connect(emitTaskDispatchedInvestigation, dispatchInvestigationTask),
                Connect(dispatchInvestigationTask, investigationTaskOk),
                ConnectOutcome(investigationTaskOk, "True", incrementTask),
                ConnectOutcome(investigationTaskOk, "False", emitStepFailed),

                // Design → design-proposal → gate → incrementTask (or sink)
                ConnectOutcome(flowSwitchByKind, "Design", emitTaskDispatchedDesign),
                Connect(emitTaskDispatchedDesign, dispatchDesignTask),
                Connect(dispatchDesignTask, designTaskOk),
                ConnectOutcome(designTaskOk, "True", incrementTask),
                ConnectOutcome(designTaskOk, "False", emitStepFailed),

                // Docs (unbuilt Epic 41 target) → human-assigned deferral → advance loop
                ConnectOutcome(flowSwitchByKind, "Docs", emitTaskDispatchedDocs),
                Connect(emitTaskDispatchedDocs, dispatchDocsTask),
                Connect(dispatchDocsTask, incrementTask),

                // Unknown / out-of-vocab kind → loud escalation through shared sink (never TDD)
                ConnectOutcome(flowSwitchByKind, "Unknown", emitTaskUnknownKind),
                Connect(emitTaskUnknownKind, unknownTaskKindEscalate),
                ConnectOutcome(unknownTaskKindEscalate, "False", notifyNeedsHuman),
                ConnectOutcome(unknownTaskKindEscalate, "False", emitStepFailed),
                // Story 40-2: Received → TddResultOk (success → advance; agent failure →
                // the same debug-retry leg as before). Timeout / Failed (no run) → escalate.
                ConnectOutcome(tddForTask, WaitForAgentRunActivity.OutcomeReceived, tddResultOk),
                ConnectOutcome(tddResultOk, "True", incrementTask),
                ConnectOutcome(tddResultOk, "False", tddStoppedOnMissingTool),
                ConnectOutcome(tddStoppedOnMissingTool, "True", tddWaitEscalate),
                ConnectOutcome(tddStoppedOnMissingTool, "False", notifyTddRetry),
                ConnectOutcome(tddStoppedOnMissingTool, "False", dispatchTddRetry),
                ConnectOutcome(tddForTask, WaitForAgentRunActivity.OutcomeTimeout, tddWaitEscalate),
                ConnectOutcome(tddForTask, WaitForAgentRunActivity.OutcomeFailed, tddWaitEscalate),
                ConnectOutcome(tddWaitEscalate, "False", notifyTddFailed),
                ConnectOutcome(tddWaitEscalate, "False", emitStepFailed),
                Connect(dispatchTddRetry, tddRetryOk),
                ConnectOutcome(tddRetryOk, "True", incrementTask),
                // Not converged → loud needs-human handoff (notify + the shared sink,
                // which reports error). Never advance a still-broken task into a PR.
                ConnectOutcome(tddRetryOk, "False", notifyTddFailed),
                ConnectOutcome(tddRetryOk, "False", emitStepFailed),
                Connect(incrementTask, hasMoreTasks), // loop back

                // TDD Loop done → notify + CI GATE before merge (§Missing #4).
                // ci-with-debug-retry runs the PR branch through CI with bounded
                // debug-retry; only a PASS proceeds to code review + the merge gate.
                // A CI failure fails the cycle LOUD (no merge of red CI).
                ConnectOutcome(hasMoreTasks, "False", notifyTddDone),
                // Epic 31 P3 — §4 CHECK STEP before the CI action: supported →
                // the CI gate exactly as today; unsupported → the DG-7
                // alternative step (skip-with-audit → code review + the HUMAN
                // merge gate; never an auto-merge without CI).
                // branch-sync first: the CI gate and everything after see the synced code.
                // The docs impact check (docs-task, mode impact) runs once after the tasks.
                // It never blocks: whatever it reports, branch-sync runs next.
                ConnectOutcome(hasMoreTasks, "False", docsImpactCheck),
                Connect(docsImpactCheck, branchSync),
                Connect(branchSync, branchSyncRoute),
                ConnectOutcome(branchSyncRoute, "Synced", checkCiSupported),
                ConnectOutcome(branchSyncRoute, "NeedsHuman", notifyBranchSyncNeedsHuman),
                ConnectOutcome(branchSyncRoute, "NeedsHuman", reportBranchSyncNeedsHuman),
                Connect(reportBranchSyncNeedsHuman, finish),
                ConnectOutcome(branchSyncRoute, "Default", branchSyncUnknown),
                ConnectOutcome(branchSyncUnknown, "False", emitStepFailed),
                ConnectOutcome(checkCiSupported, "Supported", ciGate),
                ConnectOutcome(checkCiSupported, "Unsupported", markCiSkipped),
                // The CI gate's result routes through the §4.3 safety net
                // (typed ciUnsupported from inside ci-with-debug-retry) before
                // the pass/fail gate.
                Connect(ciGate, ciUnsupportedRouter),
                ConnectOutcome(ciUnsupportedRouter, "True", markCiSkipped),
                ConnectOutcome(ciUnsupportedRouter, "False", ciOk),
                ConnectOutcome(ciOk, "False", emitStepFailed),
                // DG-7 alternative step → code review + the un-draft check →
                // the HUMAN merge-approval gate (skips the false "CI passed"
                // milestone notification).
                Connect(markCiSkipped, securityScan),
                // CI passed → notify + security scan + code review panel + merge-approval gate.
                ConnectOutcome(ciOk, "True", notifyCiPassed),
                ConnectOutcome(ciOk, "True", securityScan),
                Connect(securityScan, securityScanOk),
                ConnectOutcome(securityScanOk, "False", emitStepFailed),
                // A runner too old to scan cannot review either: hand over with the upgrade note.
                ConnectOutcome(securityScanOk, "True", scanRunnerOutdatedCheck),
                ConnectOutcome(scanRunnerOutdatedCheck, "True", emitRunnerOutdatedAtScan),
                Connect(emitRunnerOutdatedAtScan, notifyRunnerOutdatedAtScan),
                Connect(notifyRunnerOutdatedAtScan, reportRunnerOutdatedAtScan),
                Connect(reportRunnerOutdatedAtScan, finish),
                ConnectOutcome(scanRunnerOutdatedCheck, "False", securityScanRoute),
                // A block never reaches the review or the merge gate: a person takes over.
                ConnectOutcome(securityScanRoute, "Blocked", notifySecurityBlocked),
                ConnectOutcome(securityScanRoute, "Blocked", reportSecurityBlocked),
                Connect(reportSecurityBlocked, finish),
                ConnectOutcome(securityScanRoute, "Default", securityScanRouteUnknown),
                ConnectOutcome(securityScanRouteUnknown, "False", emitStepFailed),
                ConnectOutcome(securityScanRoute, "Passed", codeReviewPanel),
                // Unavailable is not passed: say so on the issue, then let the human gate decide.
                ConnectOutcome(securityScanRoute, "Unavailable", notifySecurityUnavailable),
                ConnectOutcome(securityScanRoute, "Unavailable", codeReviewPanel),
                // The panel gates the merge: only an all-approve result (or a platform that
                // cannot run the panel) reaches the un-draft check and the merge gate.
                Connect(codeReviewPanel, reviewPanelOk),
                ConnectOutcome(reviewPanelOk, "False", emitStepFailed),
                ConnectOutcome(reviewPanelOk, "True", panelRunnerOutdatedCheck),
                ConnectOutcome(panelRunnerOutdatedCheck, "True", emitRunnerOutdatedAtReview),
                Connect(emitRunnerOutdatedAtReview, notifyRunnerOutdatedAtReview),
                Connect(notifyRunnerOutdatedAtReview, reportRunnerOutdatedAtReview),
                Connect(reportRunnerOutdatedAtReview, finish),
                ConnectOutcome(panelRunnerOutdatedCheck, "False", reviewApproved),
                // The review approved → final acceptance → un-draft (accept), back to
                // implement with the gap list (gaps, while the budget lasts), or a person.
                ConnectOutcome(reviewApproved, "True", finalAcceptance),
                Connect(finalAcceptance, acceptanceOk),
                ConnectOutcome(acceptanceOk, "False", emitStepFailed),
                ConnectOutcome(acceptanceOk, "True", acceptanceRoute),
                ConnectOutcome(acceptanceRoute, "Accept", checkUndraftSupported),
                ConnectOutcome(acceptanceRoute, "NeedsHuman", reportAcceptanceNeedsHuman),
                Connect(reportAcceptanceNeedsHuman, finish),
                ConnectOutcome(acceptanceRoute, "Gaps", incrementCodeRevision),
                Connect(incrementCodeRevision, notifyAcceptanceRework),
                Connect(incrementCodeRevision, acceptanceRework),
                ConnectOutcome(acceptanceRework, WaitForAgentRunActivity.OutcomeReceived, acceptanceReworkOk),
                ConnectOutcome(acceptanceRework, WaitForAgentRunActivity.OutcomeTimeout, acceptanceReworkOk),
                ConnectOutcome(acceptanceRework, WaitForAgentRunActivity.OutcomeFailed, acceptanceReworkOk),
                ConnectOutcome(acceptanceReworkOk, "False", emitStepFailed),
                // Fixed → CI, the scan, the review and acceptance all run again on the new commits.
                ConnectOutcome(acceptanceReworkOk, "True", checkCiSupported),
                ConnectOutcome(reviewApproved, "False", reviewCanRevise),
                ConnectOutcome(reviewCanRevise, "True", incrementCodeRevision),
                ConnectOutcome(reviewCanRevise, "False", reviewChangesStillRequested),
                ConnectOutcome(reviewCanRevise, "False", reportReviewChangesRequested),
                Connect(reportReviewChangesRequested, finish),
                // CI passed → §4 CHECK STEP → mark the PR ready (it was opened as a
                // draft, and GitHub cannot merge a draft) and only THEN open the
                // merge gate. A failed un-draft fails the cycle loud rather than
                // gating a merge that could never complete. Epic 31 P2: the check
                // step decides support BEFORE the action; unsupported routes to the
                // DG-1 alternative step (mark-satisfied-with-audit-event →
                // merge gate) instead of perma-failing the cycle. markPrReady's own
                // Unsupported outcome (exact capability_unsupported code) is the
                // §4.3 safety net onto the SAME alternative step.
                ConnectOutcome(checkUndraftSupported, "Supported", markPrReady),
                ConnectOutcome(checkUndraftSupported, "Unsupported", markDraftSkipped),
                ConnectOutcome(markPrReady, "DraftSet", checkJudgedHead),
                ConnectOutcome(markPrReady, "Error", emitStepFailed),
                ConnectOutcome(markPrReady, "Unsupported", markDraftSkipped),
                Connect(markDraftSkipped, checkJudgedHead),
                // The gate opens only for the commit that was scanned and reviewed.
                ConnectOutcome(checkJudgedHead, "Current", mergeApprovalGate),
                ConnectOutcome(checkJudgedHead, "Moved", notifyJudgedHeadStaleAtGate),
                ConnectOutcome(checkJudgedHead, "Moved", emitJudgedHeadStaleAtGate),
                ConnectOutcome(checkJudgedHead, "Unknown", notifyJudgedHeadStaleAtGate),
                ConnectOutcome(checkJudgedHead, "Unknown", emitJudgedHeadStaleAtGate),
                Connect(emitJudgedHeadStaleAtGate, reportJudgedHeadStaleAtGate),
                Connect(reportJudgedHeadStaleAtGate, finish),

                // 11b-12. Merge-Approval Gate (human merge/test/reject + acts on it)
                //         → branch on the gate `outcome`. ONLY merge → WaitForPRMerged.
                //         The gate dispatches the real "merge" workflow on approval;
                //         the loop then blocks on the merge webhook via waitForMerged
                //         before closing the issue. reject / escalated must NEVER reach
                //         waitForMerged (no webhook would ever fire → permanent hang) —
                //         they finish at a loud human-handoff / error terminal instead.
                Connect(mergeApprovalGate, extractGateOutcome),
                Connect(extractGateOutcome, gateOutcomeSwitch),

                // merge → wait for the real merge webhook (the only path to success)
                ConnectOutcome(gateOutcomeSwitch, "Merge", waitForMerged),

                // reject → human-handoff terminal (loud), never waitForMerged
                // Refused right before the merge because the branch moved: a person takes over.
                // synced → tell the issue, then the scan → review → gate path again.
                ConnectOutcome(gateOutcomeSwitch, "Synced", canRecheckAfterSync),
                ConnectOutcome(canRecheckAfterSync, "True", markRecheckedAfterSync),
                Connect(markRecheckedAfterSync, notifyBranchSyncedAtGate),
                Connect(markRecheckedAfterSync, checkCiSupported),
                ConnectOutcome(canRecheckAfterSync, "False", notifyJudgedHeadStaleAtMerge),
                ConnectOutcome(canRecheckAfterSync, "False", emitJudgedHeadStaleAtMerge),
                ConnectOutcome(gateOutcomeSwitch, "Stale", notifyJudgedHeadStaleAtMerge),
                ConnectOutcome(gateOutcomeSwitch, "Stale", emitJudgedHeadStaleAtMerge),
                Connect(emitJudgedHeadStaleAtMerge, reportJudgedHeadStaleAtMerge),
                Connect(reportJudgedHeadStaleAtMerge, finish),
                ConnectOutcome(gateOutcomeSwitch, "Reject", notifyMergeRejected),
                ConnectOutcome(gateOutcomeSwitch, "Reject", reportMergeRejected),
                Connect(reportMergeRejected, finish),

                // escalated (incl. a failed merge sub-workflow, CRITICAL-2) → error
                // terminal (loud), never waitForMerged
                ConnectOutcome(gateOutcomeSwitch, "Escalated", notifyMergeEscalated),
                ConnectOutcome(gateOutcomeSwitch, "Escalated", reportMergeEscalated),
                Connect(reportMergeEscalated, finish),

                // 13. Merged → Close Issue + Deployment Pipeline (parallel) — the
                //      happy path, now gated on the explicit "Merged" outcome so the
                //      durable merge-SLA "TimedOut" outcome can escalate separately.
                ConnectOutcome(waitForMerged, "Merged", deploymentPipeline),

                // 13b. Merge SLA elapsed with no merge webhook (§Missing #6) → the
                //      durable timer fires the "TimedOut" outcome: notify + needs-human
                //      handoff terminal. The loop can NEVER wait on the merge webhook
                //      forever — a lost/failed merge webhook now escalates deterministically.
                ConnectOutcome(waitForMerged, "TimedOut", notifyMergeTimeout),
                ConnectOutcome(waitForMerged, "TimedOut", reportMergeTimeout),
                Connect(reportMergeTimeout, finish),

                // 15. Deployment done → GATE on the deploy result (§Missing #11).
                //     A deployment failure must NOT report success — it routes to the
                //     loud sink. A successful deploy → notify + emit CYCLE.COMPLETED +
                //     report success → finish.
                Connect(deploymentPipeline, deployOk),
                ConnectOutcome(deployOk, "False", emitStepFailed),
                // Deployed → close the issue (awaited, confirmed) → CYCLE.COMPLETED → success.
                ConnectOutcome(deployOk, "True", closeIssue),
                Connect(closeIssue, closeIssueOk),
                ConnectOutcome(closeIssueOk, "True", postResolved),
                Connect(postResolved, postResolvedOk),
                ConnectOutcome(postResolvedOk, "True", ackResolvedDelivered),
                ConnectOutcome(postResolvedOk, "False", emitStepFailed),
                Connect(ackResolvedDelivered, emitCycleCompleted),
                ConnectOutcome(closeIssueOk, "False", emitStepFailed),
                Connect(emitCycleCompleted, reportSuccess),
                Connect(reportSuccess, finish),

                // Shared LOUD fail-the-cycle sink — every result gate's False edge +
                // the not-converged TDD path converge here: audit CYCLE.STEP_FAILED,
                // notify tamma-error, report error, finish. No dangling edge / hang.
                Connect(emitStepFailed, notifyError),
                Connect(emitStepFailed, reportError),

                // Error → finish (the binary-validate Invalid path + the sink).
                Connect(reportError, finish),
            }
        };

        // Convergence points with mutually exclusive inbound branches behind awaited
        // children, suspends or loops (the review is reached from "CI passed" or "CI
        // skipped"; the shared failure sink and the needs-human terminal from every gate).
        // Without explicit WaitAny joins Elsa treats them as implicit WaitAllActive joins
        // that never fire once a loop (the re-review) is in play — the run then ends
        // silently without its failure report (FlowJoins).
        // gatherContext is reached either straight from a clear request or after clarification.
        FlowJoins.WaitAny(flowchart, gatherContext, contextOk);
        FlowJoins.WaitAny(flowchart, emitJudgedHeadStaleAtMerge, securityScan, codeReviewPanel, emitStepFailed, reportError, notifyNeedsHuman, reportNeedsHuman, notifyTddFailed);
        builder.Root = flowchart;
    }

    // ── Ask for requirements before planning ─────────────────────────

    /// <summary>ambiguity-scoring's decision when the request needs clarification.</summary>
    internal const string AmbiguityDecisionClarify = "clarify";

    /// <summary>ambiguity-scoring's decision when the request is clear enough.</summary>
    internal const string AmbiguityDecisionProceed = "proceed";

    internal const string ClarifyRouteClarified = "clarified";
    internal const string ClarifyRouteHandOff = "handOff";
    internal const string ClarifyRouteFailed = "failed";

    /// <summary>Only an explicit clarify / proceed decision is usable; anything else (a failed
    /// or unreadable scoring run) goes to the loud sink.</summary>
    internal static bool IsAmbiguityDecisionUsable(string? decision)
        => decision is AmbiguityDecisionClarify or AmbiguityDecisionProceed;

    /// <summary>
    /// Route a clarifying-questions result. <c>clarified</c> with a resolved requirement →
    /// planning; <c>timed_out</c>, or answers that did not resolve the ambiguity → an honest
    /// needs-human hand-off; anything else (failed, missing) → the loud sink.
    /// </summary>
    internal static string RouteClarification(IDictionary<string, object>? result)
    {
        var status = ReadString(result, "status");
        var resolved = result != null && result.TryGetValue("resolved", out var r) && r switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(r?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
        return status switch
        {
            "clarified" when resolved => ClarifyRouteClarified,
            "clarified" => ClarifyRouteHandOff,
            "timed_out" => ClarifyRouteHandOff,
            // The questions could not be posted, so nobody could answer: hand off now.
            "delivery_failed" => ClarifyRouteHandOff,
            _ => ClarifyRouteFailed,
        };
    }

    /// <summary>The needs-human comment for a clarification hand-off.</summary>
    /// <remarks>
    /// Each message says what a re-queue will do, and it is true. On re-queue,
    /// clarifying-questions reads the people's replies after Tamma's latest clarify-round
    /// comment; if there are none it posts the questions again before it waits.
    /// <para>Only the "still unclear" hand-off starts a new round (carries the anchor): there the
    /// earlier replies were already incorporated. The timeout hand-off does NOT: no answer was
    /// taken in that round, so the replies since the questions comment — including any posted
    /// during the wait that never reached it — still count. The delivery-failed hand-off has no
    /// questions comment to follow, so it starts nothing either.</para>
    /// </remarks>
    internal static string ClarificationHandOffMessage(string? status) => status switch
    {
        "timed_out" => "🙋 Tamma asked clarifying questions on this issue but no answer arrived in time, so planning has not started. "
            + "Handing this issue to a person. To continue: answer the questions above in a reply (if you have not already), "
            + "then re-queue the issue. Tamma reads the replies posted since its questions by the issue author or someone with write access.",
        "delivery_failed" => "🙋 This request needs clarification before planning, but Tamma could not post its clarifying questions here, "
            + "so it is not waiting for answers. Handing this issue to a person. Re-queue the issue to have Tamma post the questions again.",
        _ => TammaCommentMarker.AppendClarifyAnchor(
            "🙋 Tamma read the answers, but the requirements are still not clear enough to plan safely. "
            + "Handing this issue to a person. To continue: reply below with more detail, then re-queue the issue. "
            + "If there is no new reply, Tamma posts the questions again and waits."),
    };

    /// <summary>Human gates this cycle always has, whatever the governance settings: the merge
    /// approval, and the production deploy approval when the operator forces it.</summary>
    internal static string[] FixedHumanCheckpoints(bool requireProdApproval)
        => requireProdApproval ? new[] { "merge-approval", "deploy-prod-approval" } : new[] { "merge-approval" };

    /// <summary>The work item planning reads: the clarified one when clarification ran.</summary>
    internal static string EffectiveWorkItem(string? workItemJson, string? requirementsJson)
        => string.IsNullOrWhiteSpace(requirementsJson) ? workItemJson ?? "" : requirementsJson!;

    /// <summary>
    /// Merge the clarification (the accepted resolution document) into the work item:
    /// the original fields are kept, <c>clarifiedRequirement</c> is added at the top level and
    /// the whole resolution under <c>clarification</c>. A non-JSON work item is kept under
    /// <c>original</c>. Never throws.
    /// </summary>
    internal static string EnrichWorkItem(string? workItemJson, string? clarificationJson)
    {
        var node = new System.Text.Json.Nodes.JsonObject();
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(workItemJson ?? "") is System.Text.Json.Nodes.JsonObject obj)
                node = obj;
            else
                node["original"] = workItemJson ?? "";
        }
        catch (JsonException)
        {
            node["original"] = workItemJson ?? "";
        }

        System.Text.Json.Nodes.JsonNode? clarification = null;
        try { clarification = System.Text.Json.Nodes.JsonNode.Parse(clarificationJson ?? ""); }
        catch (JsonException) { clarification = System.Text.Json.Nodes.JsonValue.Create(clarificationJson ?? ""); }

        if (clarification is System.Text.Json.Nodes.JsonObject c
            && c.TryGetPropertyValue("clarifiedRequirement", out var req) && req is not null)
            node["clarifiedRequirement"] = req.DeepClone();
        node["clarification"] = clarification;
        return node.ToJsonString();
    }

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    private static double ReadDouble(IDictionary<string, object>? result, string key)
    {
        if (result == null || !result.TryGetValue(key, out var v) || v is null) return 0d;
        return v switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            int i => i,
            long l => l,
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            _ => double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 0d,
        };
    }

    private static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(v?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };

    /// <summary>
    /// A security-scan child result the cycle can route on: a status the gate knows AND the
    /// result posted on the pull request. A missing result is not "passed".
    /// </summary>
    internal static bool IsSecurityScanResult(IDictionary<string, object>? result)
        => (ReadString(result, "status") is Tamma.Core.Security.SecurityScanGate.Passed
               or Tamma.Core.Security.SecurityScanGate.Blocked
               or Tamma.Core.Security.SecurityScanGate.Unavailable)
           && ReadFlag(result, "reported");

    internal static string DescribeSecurityScanFailure(IDictionary<string, object>? result)
    {
        if (result == null || result.Count == 0) return "the security scan gave no result";
        var status = ReadString(result, "status");
        if (!ReadFlag(result, "reported"))
            return $"the security scan result ({(status == "" ? "unknown" : status)}) could not be posted on the pull request: {ReadString(result, "error")}";
        return $"the security scan returned an unknown status '{status}'";
    }

    /// <summary>
    /// A code-review-panel child result the cycle can route on: approve, request_changes or
    /// skipped, with the result posted on the pull request. Unreadable is a failure.
    /// </summary>
    internal static bool IsReviewPanelResult(IDictionary<string, object>? result)
        => (ReadString(result, "decision") is Tamma.Core.CodeReview.CodeReviewPanel.Approve
               or Tamma.Core.CodeReview.CodeReviewPanel.RequestChanges
               or Tamma.Core.CodeReview.CodeReviewPanel.Skipped
               or Tamma.Core.CodeReview.CodeReviewPanel.RunnerOutdated)
           && ReadFlag(result, "findingsPosted");

    /// <summary>A final-acceptance child result the cycle can route on: accept, gaps or needs_human.</summary>
    internal static bool IsAcceptanceResult(IDictionary<string, object>? result)
        => ReadString(result, "decision") is Tamma.Core.Acceptance.FinalAcceptance.Accept
               or Tamma.Core.Acceptance.FinalAcceptance.Gaps
               or Tamma.Core.Acceptance.FinalAcceptance.NeedsHuman
           && ReadFlag(result, "recorded");

    internal static string DescribeAcceptanceFailure(IDictionary<string, object>? result)
    {
        if (result == null || result.Count == 0) return "final acceptance gave no result";
        var detail = ReadString(result, "detail");
        return string.IsNullOrWhiteSpace(detail)
            ? $"final acceptance returned '{ReadString(result, "decision")}' and did not record it on the issue"
            : $"final acceptance did not finish: {detail}";
    }

    private static IReadOnlyList<Tamma.Core.CodeReview.PanelFinding> ReviewReworkFindings(string? membersJson)
        => Tamma.Core.CodeReview.CodeReviewPanel.Findings(
            Tamma.Core.CodeReview.CodeReviewPanel.ParseMembers(membersJson)
                .Where(member => member.Decision == Tamma.Core.CodeReview.CodeReviewPanel.RequestChanges).ToList());

    internal static string ReviewReworkPlanJson(string? membersJson, int round)
        => JsonSerializer.Serialize(new
        {
            id = $"review-findings-{round}",
            kind = "code",
            title = "Address the code review findings",
            reviewFindings = ReviewReworkFindings(membersJson),
        });

    /// <summary>The plan slice of the gap-fix run: the gap list, nothing else. Pure.</summary>
    internal static string AcceptanceReworkPlanJson(string? gapsJson, int round)
    {
        System.Text.Json.Nodes.JsonNode? gaps;
        try { gaps = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(gapsJson) ? "[]" : gapsJson); }
        catch (JsonException) { gaps = new System.Text.Json.Nodes.JsonArray(); }
        return new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = $"acceptance-gaps-{round}",
            ["kind"] = "code",
            ["title"] = "Close the acceptance gaps",
            ["acceptanceGaps"] = gaps,
        }.ToJsonString();
    }

    /// <summary>Only an all-approve panel, or a panel the platform cannot run, goes to the merge gate.</summary>
    internal static bool ReviewPanelAllowsMergeGate(string? decision)
        => decision is Tamma.Core.CodeReview.CodeReviewPanel.Approve or Tamma.Core.CodeReview.CodeReviewPanel.Skipped;

    internal static string DescribeReviewPanelFailure(IDictionary<string, object>? result)
    {
        if (result == null || result.Count == 0) return "the code review panel gave no result";
        var decision = ReadString(result, "decision");
        var detail = ReadString(result, "detail");
        if (decision == Tamma.Core.CodeReview.CodeReviewPanel.Unreadable)
            return $"the code review panel gave no usable result: {detail}";
        if (!ReadFlag(result, "findingsPosted"))
            return $"the code review panel result ({(decision == "" ? "unknown" : decision)}) could not be posted on the pull request: {ReadString(result, "error")}";
        return $"the code review panel returned an unknown decision '{decision}'";
    }

    /// <summary>
    /// True only when an awaited update-issue-status child explicitly reported
    /// <c>success=true</c>. A missing result or missing flag is not a confirmation.
    /// </summary>
    internal static bool IsIssueUpdateConfirmed(IDictionary<string, object>? result)
    {
        if (result == null || !result.TryGetValue("success", out var s)) return false;
        return s switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(s?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static string DescribeIssueUpdateFailure(IDictionary<string, object>? result)
    {
        if (result == null || result.Count == 0) return "no result from the child workflow";
        var code = result.TryGetValue("errorCode", out var c) ? c?.ToString() : null;
        var reason = result.TryGetValue("exitReason", out var r) ? r?.ToString() : null;
        var parts = new[] { code, reason }.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        return parts.Length == 0 ? "the child reported no success" : string.Join(": ", parts);
    }

    /// <summary>The work item's label names (strings or {name} objects); empty when unreadable.</summary>
    internal static IReadOnlyList<string> ReadWorkItemLabels(string? workItemJson)
    {
        var labels = new List<string>();
        if (string.IsNullOrWhiteSpace(workItemJson)) return labels;
        try
        {
            using var doc = JsonDocument.Parse(workItemJson);
            // Case-insensitive: SelectWorkItemActivity and LoadWorkItemActivity serialize
            // WorkItem with default options ("Labels"); platform rows use "labels".
            var l = doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.EnumerateObject()
                    .FirstOrDefault(p => string.Equals(p.Name, "labels", StringComparison.OrdinalIgnoreCase)).Value
                : default;
            if (l.ValueKind == JsonValueKind.Array)
                foreach (var item in l.EnumerateArray())
                {
                    var name = item.ValueKind switch
                    {
                        JsonValueKind.String => item.GetString(),
                        JsonValueKind.Object when item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String => n.GetString(),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(name)) labels.Add(name!);
                }
        }
        catch (JsonException) { /* none */ }
        return labels;
    }

    /// <summary>
    /// Dispatch to update-issue-status. A handoff can wait for the notice before reporting completion.
    /// </summary>
    /// <summary>An awaited docs-task child. Its result never gates the cycle: docs never block a merge.</summary>
    private static DispatchWorkflow DocsTask(
        string id, string name, string mode, Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> taskJson,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, int> taskIndex,
        Variable<string> repository, Variable<string> branchName, Variable<string> baseBranch, Variable<int> issueNumber,
        Variable<int> prNumber, Variable<string> prUrl, Variable<string> workItemJson, Variable<string> conventions,
        Variable<string> tenantId, Variable<IDictionary<string, object>?> result)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id,
            Name = name,
            WorkflowDefinitionId = new(DocsTaskWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["mode"] = mode,
                ["taskJson"] = taskJson(ctx),
                ["taskIndex"] = taskIndex(ctx),
                ["repository"] = repository.Get(ctx) ?? "",
                ["branchName"] = branchName.Get(ctx) ?? "",
                ["baseBranch"] = baseBranch.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx) ?? "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["conventions"] = conventions.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(result),
        };
        dispatch.SetDisplayText(name);
        return dispatch;
    }

    private static DispatchWorkflow NotifyIssue(
        string id,
        Variable<string> repository,
        Variable<int> issueNumber,
        string message,
        string[]? addLabels = null,
        string[]? removeLabels = null,
        Variable<string>? tenantId = null,
        bool waitForCompletion = false)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id,
            Name = $"Notify: {message[..Math.Min(message.Length, 30)]}",
            WorkflowDefinitionId = new("update-issue-status"),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issueNumber"] = issueNumber.Get(ctx),
                    ["message"] = message,
                };
                if (addLabels != null) input["addLabels"] = addLabels;
                if (removeLabels != null) input["removeLabels"] = removeLabels;
                if (tenantId != null) input["tenantId"] = tenantId.Get(ctx);
                return input;
            }),
            WaitForCompletion = new(waitForCompletion),
        };
        dispatch.SetDisplayText($"Notify: {message[..Math.Min(message.Length, 30)]}");
        return dispatch;
    }

    /// <summary>
    /// Best-effort extraction of the work item's title from the work-item JSON
    /// so the PR step can render <c>[ADL] #n: {title}</c>. Returns "" when the
    /// JSON is absent / malformed / has no title field (the PR step degrades to
    /// a title-less form rather than failing).
    /// </summary>
    private static string ExtractWorkItemTitle(string? workItemJson)
    {
        if (string.IsNullOrWhiteSpace(workItemJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(workItemJson);
            foreach (var name in new[] { "title", "Title", "name", "Name" })
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(name, out var v) &&
                    v.ValueKind == JsonValueKind.String)
                    return v.GetString() ?? "";
            }
            return "";
        }
        catch
        {
            return "";
        }
    }

    private static SetVariable Assign(Variable variable, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object?> valueFunc, string id, string name)
    {
        var sv = new SetVariable { Id = id, Name = name, Variable = variable, Value = new Input<object?>(valueFunc) };
        sv.SetDisplayText(name);
        return sv;
    }

    /// <summary>
    /// A result-validation gate for an awaited sub-workflow (Phase A §Missing #1/#2).
    /// The <paramref name="isValid"/> predicate inspects the captured critical output;
    /// when it returns <c>false</c> it ALSO stamps <paramref name="failedStepId"/> /
    /// <paramref name="failedDetail"/> (via <paramref name="onFail"/>) so the shared
    /// fail-the-cycle sink surfaces WHICH step failed and WHY — never an empty/plain
    /// fallback, never a silent proceed. The <c>True</c> outcome continues the cycle;
    /// the <c>False</c> outcome must be wired to the error sink.
    /// </summary>
    /// <summary>
    /// Deploy-gate predicate (fail-closed). The <c>deployment-pipeline</c> sub-workflow
    /// reports its verdict under the <c>deploymentStatus</c> output key: <c>"success"</c>
    /// is the only passing value; every failure value (<c>"failed"</c>, <c>"failed:qa"</c>,
    /// <c>"failed:uat"</c>, <c>"failed:production"</c>) and ANY missing/null/unrecognised
    /// result FAILS the cycle. There is deliberately NO "no explicit signal → success"
    /// fallback — an absent or unrecognised deploy verdict must NOT report success.
    /// </summary>
    /// <summary>
    /// 2026-08-13 (engine-driven E2E run 32) — tolerant int read for dispatch-result
    /// values. A child's <c>SetOutput</c> int crosses the parent's suspension as a
    /// JSON number, which Elsa's object rehydration infers as <c>long</c> (or leaves
    /// as a <c>JsonElement</c>) — never <c>int</c>. Booleans survive as CLR bools,
    /// which is why the sibling gates' <c>is true</c> checks pass while a bare
    /// <c>is int</c> silently loses a REAL value. Null for anything non-numeric.
    /// </summary>
    internal static int? CoerceInt(object? value) => value switch
    {
        int i => i,
        long l and >= int.MinValue and <= int.MaxValue => (int)l,
        double d when double.IsInteger(d) && d is >= int.MinValue and <= int.MaxValue => (int)d,
        decimal m when decimal.Truncate(m) == m && m is >= int.MinValue and <= int.MaxValue => (int)m,
        string s when int.TryParse(s, out var parsed) => parsed,
        JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
        JsonElement { ValueKind: JsonValueKind.String } e when int.TryParse(e.GetString(), out var n) => n,
        _ => null,
    };

    internal static bool IsDeploySuccessful(IDictionary<string, object>? result)
    {
        if (result == null) return false;
        if (result.TryGetValue("deploymentStatus", out var ds))
            return string.Equals(ds?.ToString(), "success", StringComparison.OrdinalIgnoreCase);
        // No recognised deployment verdict → fail the cycle (fail-closed).
        return false;
    }

    /// <summary>
    /// Story 41-29 — fail-closed check for a routed non-coding task sub-workflow
    /// (<c>test-case-creation</c>, <c>research</c>, <c>design-proposal</c>). Passes
    /// when a non-null result dictionary is returned without an explicit failure/error
    /// status; a faulted/empty result routes to the shared <c>EmitStepFailed</c> sink.
    /// </summary>
    internal static bool IsRoutedSubWorkflowOk(IDictionary<string, object>? result)
    {
        if (result == null || result.Count == 0) return false;
        if (result.TryGetValue("success", out var s))
        {
            if (s is false || string.Equals(s?.ToString(), "false", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (result.TryGetValue("status", out var st))
        {
            var status = st?.ToString();
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "escalated", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Tasks-gate predicate (fail-closed). <c>task-creation</c> emits a JSON array under
    /// <c>tasksJson</c>; on failure it emits the empty-array sentinel <c>"[]"</c> (a
    /// non-blank string that a bare <c>IsNullOrWhiteSpace</c> check would wrongly pass,
    /// letting the TDD loop run zero iterations and a PR be created/merged with no
    /// implementation). Pass only when the payload parses to a JSON array with at least
    /// one element; an empty/blank/unparseable/non-array payload FAILS the cycle.
    /// </summary>
    /// <summary>
    /// Story 40-6 — the <c>id</c> of one task slice (<c>PlanTask.Id</c>), or <c>null</c> when
    /// the slice has none or does not parse. Never throws: a missing id only means 40-4 cannot
    /// verify the task and restarts the loop at 0.
    /// </summary>
    /// <summary>Story 40-4 — the number of tasks in a tasks JSON array (0 when unreadable).</summary>
    internal static int CountTasks(string? tasksJson)
    {
        if (string.IsNullOrWhiteSpace(tasksJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(tasksJson);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    internal static string? ReadTaskId(string? taskJson)
    {
        if (string.IsNullOrWhiteSpace(taskJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(taskJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String)
                return null;
            var value = id.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool HasTasks(string? tasksJson)
    {
        if (string.IsNullOrWhiteSpace(tasksJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(tasksJson);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                && doc.RootElement.GetArrayLength() > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static FlowDecision StepGate(
        string id, string name,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, bool> isValid,
        Variable<string> failedStepId, Variable<string> failedDetail,
        string stepId, Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> detail)
    {
        var gate = new FlowDecision(ctx =>
        {
            if (isValid(ctx)) return true;
            // Side-effect on the failing branch: record the loud failure context.
            failedStepId.Set(ctx, stepId);
            var d = detail(ctx);
            failedDetail.Set(ctx, string.IsNullOrWhiteSpace(d) ? $"{stepId} produced no usable result" : d);
            return false;
        })
        { Id = id, Name = name };
        gate.SetDisplayText(name);
        return gate;
    }

    /// <summary>A <see cref="ReviewGateEvents"/> audit node for one of the cycle's gate hand-overs.</summary>
    private static EmitReviewGateEventActivity GateEvent(
        string id, string name, string eventType, string outcome,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> detail,
        Variable<int> issueNumber, Variable<int> prNumber, Variable<string> repository, Variable<string> tenantId)
    {
        var emit = new EmitReviewGateEventActivity
        {
            Id = id,
            Name = name,
            EventType = new Input<string>(_ => eventType),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(_ => outcome),
            Detail = new Input<string?>(ctx => detail(ctx)),
        };
        emit.SetDisplayText(name);
        return emit;
    }

    /// <summary>The terminal report of a hand-over to a person (reason <c>needsHuman</c>).</summary>
    private static ReportCycleResultActivity NeedsHumanReport(string id, string name, Variable<int> issueNumber)
    {
        var report = new ReportCycleResultActivity
        {
            Id = id, Name = name,
            Reason = new("needsHuman"), IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
        };
        report.SetDisplayText(name);
        return report;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
