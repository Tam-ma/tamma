using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Security;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>pr-review-feedback</c> — answers review comments on a pull request Tamma opened.
/// Replaces <c>review-fix</c>, which nothing started and which changed no files.
///
/// <para>Started by <c>PrReviewWebhookHandler</c> through
/// <c>POST /elsa/api/adl/review-feedback/start</c>, one run per PR at a time (correlation id
/// <see cref="ReviewFeedbackEvents.CorrelationId"/>). Inputs: <c>repository</c>,
/// <c>prNumber</c>, <c>branchName</c>, <c>baseBranch</c>, <c>issueNumber</c>, <c>prUrl</c>,
/// <c>tenantId</c>, <c>priorRounds</c>.</para>
///
/// <para>Each round:</para>
/// <list type="number">
///   <item><b>Collect</b> the open review threads that need an answer (API; write access or
///     a known review bot; never Tamma's own). None → done.</item>
///   <item><b>Cap</b>: <see cref="ReviewFeedbackEvents.MaxRounds"/> rounds per PR, counted
///     from <c>REVIEW_FEEDBACK.ROUND.COMPLETED</c> events. Reached → label
///     <c>tamma:needs-human</c> and a summary comment.</item>
///   <item><b>Classify</b> each thread with senior_developer/triage-pr: fix, answer, decline
///     or needs-human. Unreadable → needs-human.</item>
///   <item><b>Fix</b> (only when a thread needs one): a coding-agent run
///     (<c>task=review-fix</c>) that commits and pushes, then <c>ci-with-debug-retry</c>,
///     <c>security-scan</c> and <c>code-review-panel</c> on the new head. Any failure →
///     needs-human.</item>
///   <item><b>Reply</b> in every thread; resolve fixed bot threads only; re-request review
///     from people whose latest review requested changes (after a clean fix); label
///     <c>tamma:needs-human</c> when a person is needed.</item>
///   <item>Round done. A person needed → stop. Otherwise collect again: comments that came
///     in during the round are picked up now.</item>
/// </list>
/// <para><c>tamma:fixing-review</c> is on the PR while a run works on it.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class PrReviewFeedbackWorkflow : WorkflowBase
{
    public const string DefinitionId = "pr-review-feedback";

    /// <summary>The coding-agent task the runner treats as "address these review threads".</summary>
    public const string FixTask = "review-fix";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "PR Review Feedback";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Answer review comments on a Tamma pull request: fix, answer, decline or hand to a person; at most 3 rounds";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var round = builder.WithVariable<int>("Round", 0).Persisted();
        var threadsJson = builder.WithVariable<string>("ThreadsJson", "[]").Persisted();
        var threadCount = builder.WithVariable<int>("ThreadCount", 0).Persisted();
        var changesRequestedBy = builder.WithVariable<string>("ChangesRequestedByJson", "[]").Persisted();
        var collectError = builder.WithVariable<string>("CollectError", "").Persisted();
        var llmResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var decisionsJson = builder.WithVariable<string>("DecisionsJson", "[]").Persisted();
        var fixOutcome = builder.WithVariable<string>("FixOutcome", ReviewFeedbackPlan.FixOutcomes.None).Persisted();
        var fixSuccess = builder.WithVariable<bool>("FixSuccess", false).Persisted();
        var fixError = builder.WithVariable<string>("FixError", "").Persisted();
        var commitSha = builder.WithVariable<string>("CommitSha", "").Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var gateDetail = builder.WithVariable<string>("GateDetail", "").Persisted();
        var replyFailures = builder.WithVariable<int>("ReplyFailures", 0).Persisted();
        var outcome = builder.WithVariable<string>("Outcome", "failed").Persisted();

        var defaultOutcome = new SetOutput { Id = "DefaultOutcome", OutputName = new("outcome"), OutputValue = new(_ => (object)"failed") };
        defaultOutcome.SetDisplayText("Default Outcome = failed");

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs", Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                prNumber.Set(ctx, ctx.GetInput<int>("prNumber"));
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                baseBranch.Set(ctx, ctx.GetInput<string>("baseBranch") ?? "");
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                prUrl.Set(ctx, ctx.GetInput<string>("prUrl") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                round.Set(ctx, ctx.GetInput<int>("priorRounds"));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        EmitReviewFeedbackEventActivity Emit(string id, string type, Func<Elsa.Expressions.Models.ExpressionExecutionContext, IDictionary<string, object?>> data)
        {
            var e = new EmitReviewFeedbackEventActivity
            {
                Id = id, Name = "Emit " + type,
                EventType = new Input<string>(_ => type),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Data = new Input<IDictionary<string, object?>?>(ctx => data(ctx)),
            };
            e.SetDisplayText("Emit " + type);
            return e;
        }

        PostReviewRepliesActivity Write(string id, string name,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?>? replies = null,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?>? reRequest = null,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string[]?>? add = null,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string[]?>? remove = null,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?>? comment = null)
        {
            var w = new PostReviewRepliesActivity
            {
                Id = id, Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                RepliesJson = new Input<string?>(ctx => replies?.Invoke(ctx)),
                ReRequestJson = new Input<string?>(ctx => reRequest?.Invoke(ctx)),
                AddLabels = new Input<string[]?>(ctx => add?.Invoke(ctx)),
                RemoveLabels = new Input<string[]?>(ctx => remove?.Invoke(ctx)),
                Comment = new Input<string?>(ctx => comment?.Invoke(ctx)),
            };
            w.SetDisplayText(name);
            return w;
        }

        var emitStarted = Emit("EmitStarted", ReviewFeedbackEvents.RunStarted, ctx => new Dictionary<string, object?> { ["priorRounds"] = round.Get(ctx) });
        var markFixing = Write("MarkFixing", "Label tamma:fixing-review", add: _ => new[] { ReviewFeedbackEvents.FixingLabel });

        // ── Collect ──
        var collect = new CollectReviewThreadsActivity
        {
            Id = "CollectThreads", Name = "Collect Review Threads",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            ThreadsJson = new Output<string>(threadsJson),
            ThreadCount = new Output<int>(threadCount),
            ChangesRequestedByJson = new Output<string>(changesRequestedBy),
            Error = new Output<string?>(collectError),
        };
        collect.SetDisplayText("Collect Review Threads");
        var emitCollectFailed = Emit("EmitCollectFailed", ReviewFeedbackEvents.CollectFailed,
            ctx => new Dictionary<string, object?> { ["errorReason"] = collectError.Get(ctx) });
        var setFailed = Assign(outcome, _ => "failed", "SetOutcomeFailed", "Outcome = failed");

        var hasThreads = new FlowDecision(ctx => threadCount.Get(ctx) > 0) { Id = "HasThreads", Name = "Threads To Answer?" };
        hasThreads.SetDisplayText("Threads To Answer?");
        var setDone = Assign(outcome, _ => "done", "SetOutcomeDone", "Outcome = done");

        // ── Round cap ──
        var capReached = new FlowDecision(ctx => round.Get(ctx) >= ReviewFeedbackEvents.MaxRounds) { Id = "RoundCapReached", Name = "Round Cap Reached?" };
        capReached.SetDisplayText("Round Cap Reached?");
        var emitEscalated = Emit("EmitEscalated", ReviewFeedbackEvents.RunEscalated,
            ctx => new Dictionary<string, object?> { ["errorReason"] = "round_cap_reached", ["rounds"] = round.Get(ctx), ["threads"] = threadCount.Get(ctx) });
        var escalate = Write("EscalateAtCap", "Hand To A Person (round cap)",
            add: _ => new[] { ReviewFeedbackEvents.NeedsHumanLabel },
            comment: ctx => $"🔁 Tamma has worked through {round.Get(ctx)} rounds of review comments on this pull request "
                + $"and {threadCount.Get(ctx)} thread(s) are still open. A person needs to take it from here.");
        var setEscalated = Assign(outcome, _ => "escalated", "SetOutcomeEscalated", "Outcome = escalated");

        // ── Classify ──
        var classify = new DispatchWorkflow
        {
            Id = "ClassifyThreads", Name = "Classify Threads (senior_developer/triage-pr)",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["agentRole"] = AgentRole.SeniorDeveloper.ToWire(),
                ["action"] = AgentAction.TriagePr.ToWire(),
                ["tenantId"] = tenantId.Get(ctx),
                ["sessionId"] = $"review-feedback-{prNumber.Get(ctx)}-{round.Get(ctx)}",
                ["variables"] = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["prNumber"] = prNumber.Get(ctx).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["threadsJson"] = SecurityHelpers.SanitizeForPrompt(ReviewFeedbackPlan.ForPrompt(threadsJson.Get(ctx))),
                },
                ["enableTools"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(llmResult),
        };
        classify.SetDisplayText("Classify Threads (senior_developer/triage-pr)");

        var readDecisions = new SetVariable
        {
            Id = "ReadDecisions", Name = "Read Decisions", Variable = decisionsJson,
            Value = new Input<object?>(ctx =>
            {
                var result = llmResult.Get(ctx);
                var ok = result != null && result.TryGetValue("success", out var s) && ResumeInput.AsBool(s);
                var text = ok && result!.TryGetValue("llmResponse", out var r) ? r?.ToString() : null;
                fixOutcome.Set(ctx, ReviewFeedbackPlan.FixOutcomes.None);
                fixError.Set(ctx, "");
                commitSha.Set(ctx, "");
                gateDetail.Set(ctx, "");
                return (object)JsonSerializer.Serialize(ReviewFeedbackPlan.ParseTriage(text, threadsJson.Get(ctx)));
            }),
        };
        readDecisions.SetDisplayText("Read Decisions");
        var emitClassified = Emit("EmitClassified", ReviewFeedbackEvents.ClassifiedSuccess,
            ctx => ReviewFeedbackPlan.Counts(decisionsJson.Get(ctx)));

        var anyFixes = new FlowDecision(ctx => ReviewFeedbackPlan.HasFixes(decisionsJson.Get(ctx))) { Id = "AnyFixes", Name = "Any Fixes?" };
        anyFixes.SetDisplayText("Any Fixes?");

        // ── Fix: a real coding-agent run that commits and pushes ──
        var fixRun = new WaitForAgentRunActivity
        {
            Id = "FixRun", Name = "Fix Review Comments (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => $"Review comments on PR #{prNumber.Get(ctx)}"),
            Task = new Input<string>(FixTask),
            Role = new Input<string?>(AgentRole.Developer.ToWire()),
            Action = new Input<string?>(AgentAction.AddressReviewComments.ToWire()),
            PlanJson = new Input<string>(ctx => ReviewFeedbackPlan.BuildFixPlanJson(threadsJson.Get(ctx), decisionsJson.Get(ctx), prNumber.Get(ctx))),
            SessionId = new Input<string>(ctx => $"review-fix-{prNumber.Get(ctx)}-{round.Get(ctx)}"),
            AgentProvider = new Input<string>("claude-code"),
            AgentConfigJson = new Input<string?>((string?)null),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(fixSuccess),
            ErrorMessage = new Output<string?>(fixError),
            CommitSha = new Output<string>(commitSha),
        };
        fixRun.SetDisplayText("Fix Review Comments (agent run)");

        // Received carries agent success and agent-reported failure. A run that pushed no
        // commit changed nothing, so the fixes did not land.
        var fixLanded = new FlowDecision(ctx => fixSuccess.Get(ctx) && !string.IsNullOrWhiteSpace(commitSha.Get(ctx)))
        { Id = "FixLanded", Name = "Fix Pushed?" };
        fixLanded.SetDisplayText("Fix Pushed?");
        var setFixFailed = Assign(fixOutcome, _ => ReviewFeedbackPlan.FixOutcomes.Failed, "SetFixFailed", "Fix = failed");
        var emitFixFailed = Emit("EmitFixFailed", ReviewFeedbackEvents.FixedFailed,
            ctx => new Dictionary<string, object?> { ["errorReason"] = string.IsNullOrWhiteSpace(fixError.Get(ctx)) ? "no_commit" : fixError.Get(ctx) });

        // ── Gates on the new head: CI, security scan, code review panel ──
        var ciGate = new DispatchWorkflow
        {
            Id = "CiGate", Name = "CI Gate (ci-with-debug-retry)",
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
        // A platform that cannot run CI is not a failure here: the review gates and the human
        // merge gate still apply.
        var ciOk = new FlowDecision(ctx => GateFlag(subResult.Get(ctx), "passed") || GateFlag(subResult.Get(ctx), "ciUnsupported"))
        { Id = "CiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");

        var securityScan = new DispatchWorkflow
        {
            Id = "SecurityScan", Name = "Security Scan",
            WorkflowDefinitionId = new("security-scan"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        securityScan.SetDisplayText("Security Scan");
        var scanOk = new FlowDecision(ctx =>
            SingleIssueCycleWorkflow.IsSecurityScanResult(subResult.Get(ctx))
            && GateString(subResult.Get(ctx), "status") != Tamma.Core.Security.SecurityScanGate.Blocked)
        { Id = "ScanOk", Name = "Scan Not Blocked?" };
        scanOk.SetDisplayText("Scan Not Blocked?");

        var reviewPanel = new DispatchWorkflow
        {
            Id = "ReviewPanel", Name = "Code Review Panel",
            WorkflowDefinitionId = new("code-review-panel"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["workItemJson"] = "",
                ["conventions"] = "",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        reviewPanel.SetDisplayText("Code Review Panel");
        var panelOk = new FlowDecision(ctx =>
            SingleIssueCycleWorkflow.IsReviewPanelResult(subResult.Get(ctx))
            && SingleIssueCycleWorkflow.ReviewPanelAllowsMergeGate(GateString(subResult.Get(ctx), "decision")))
        { Id = "PanelOk", Name = "Review Panel Approved?" };
        panelOk.SetDisplayText("Review Panel Approved?");

        var setGateFailedCi = Assign(fixOutcome, ctx => { gateDetail.Set(ctx, "ci"); return ReviewFeedbackPlan.FixOutcomes.GateFailed; }, "SetGateFailedCi", "Fix = gate failed (CI)");
        var setGateFailedScan = Assign(fixOutcome, ctx => { gateDetail.Set(ctx, "security-scan"); return ReviewFeedbackPlan.FixOutcomes.GateFailed; }, "SetGateFailedScan", "Fix = gate failed (scan)");
        var setGateFailedPanel = Assign(fixOutcome, ctx => { gateDetail.Set(ctx, "code-review-panel"); return ReviewFeedbackPlan.FixOutcomes.GateFailed; }, "SetGateFailedPanel", "Fix = gate failed (review)");
        var emitGateFailed = Emit("EmitGateFailed", ReviewFeedbackEvents.FixedFailed,
            ctx => new Dictionary<string, object?> { ["errorReason"] = "gate_failed", ["gate"] = gateDetail.Get(ctx), ["commitSha"] = commitSha.Get(ctx) });

        var setFixed = Assign(fixOutcome, _ => ReviewFeedbackPlan.FixOutcomes.Fixed, "SetFixed", "Fix = fixed");
        var emitFixed = Emit("EmitFixed", ReviewFeedbackEvents.FixedSuccess,
            ctx => new Dictionary<string, object?> { ["commitSha"] = commitSha.Get(ctx) });

        // ── Reply ──
        var reply = Write("ReplyOnThreads", "Reply On Threads",
            replies: ctx => JsonSerializer.Serialize(ReviewFeedbackPlan.BuildReplies(
                threadsJson.Get(ctx), decisionsJson.Get(ctx), fixOutcome.Get(ctx), commitSha.Get(ctx), fixError.Get(ctx))),
            reRequest: ctx => fixOutcome.Get(ctx) == ReviewFeedbackPlan.FixOutcomes.Fixed ? changesRequestedBy.Get(ctx) : null,
            add: ctx => ReviewFeedbackPlan.NeedsPerson(decisionsJson.Get(ctx), fixOutcome.Get(ctx))
                ? new[] { ReviewFeedbackEvents.NeedsHumanLabel } : null);
        reply.FailedCount = new Output<int>(replyFailures);
        var repliesOk = new FlowDecision(ctx => replyFailures.Get(ctx) == 0)
        { Id = "RepliesOk", Name = "Review Writes Succeeded?" };
        var emitReplyFailed = Emit("EmitReplyFailed", ReviewFeedbackEvents.RepliedFailed,
            ctx => new Dictionary<string, object?> { ["failedWrites"] = replyFailures.Get(ctx) });
        var emitReplied = Emit("EmitReplied", ReviewFeedbackEvents.RepliedSuccess,
            ctx => new Dictionary<string, object?> { ["fixOutcome"] = fixOutcome.Get(ctx) });

        var incrementRound = Assign(round, ctx => round.Get(ctx) + 1, "IncrementRound", "Round + 1");
        var emitRound = Emit("EmitRoundCompleted", ReviewFeedbackEvents.RoundCompleted,
            ctx => new Dictionary<string, object?>
            {
                ["round"] = round.Get(ctx),
                ["fixOutcome"] = fixOutcome.Get(ctx),
                ["needsHuman"] = replyFailures.Get(ctx) > 0 || ReviewFeedbackPlan.NeedsPerson(decisionsJson.Get(ctx), fixOutcome.Get(ctx)),
            });
        var needsPerson = new FlowDecision(ctx => replyFailures.Get(ctx) > 0 || ReviewFeedbackPlan.NeedsPerson(decisionsJson.Get(ctx), fixOutcome.Get(ctx)))
        { Id = "NeedsPerson", Name = "Person Needed?" };
        needsPerson.SetDisplayText("Person Needed?");
        var setNeedsHuman = Assign(outcome, _ => "needs_human", "SetOutcomeNeedsHuman", "Outcome = needs human");

        // ── End: drop the working label, report the outcome ──
        var unmarkFixing = Write("UnmarkFixing", "Remove tamma:fixing-review", remove: _ => new[] { ReviewFeedbackEvents.FixingLabel });
        var output = new Sequence
        {
            Id = "OutputResult", Name = "Output Result",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutputRounds", OutputName = new("rounds"), OutputValue = new(ctx => (object)round.Get(ctx)) }, "Output rounds"),
            },
        };
        output.SetDisplayText("Output Result");
        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "PrReviewFeedbackFlowchart", Name = "PR Review Feedback Flowchart",
            Start = defaultOutcome,
            Activities =
            {
                defaultOutcome, readInputs, emitStarted, markFixing,
                collect, emitCollectFailed, setFailed, hasThreads, setDone,
                capReached, emitEscalated, escalate, setEscalated,
                classify, readDecisions, emitClassified, anyFixes,
                fixRun, fixLanded, setFixFailed, emitFixFailed,
                ciGate, ciOk, securityScan, scanOk, reviewPanel, panelOk,
                setGateFailedCi, setGateFailedScan, setGateFailedPanel, emitGateFailed,
                setFixed, emitFixed,
                reply, repliesOk, emitReplied, emitReplyFailed, incrementRound, emitRound, needsPerson, setNeedsHuman,
                unmarkFixing, output, finish,
            },
            Connections =
            {
                Connect(defaultOutcome, readInputs),
                Connect(readInputs, emitStarted),
                Connect(emitStarted, markFixing),
                Connect(markFixing, collect),

                ConnectOutcome(collect, "Error", emitCollectFailed),
                Connect(emitCollectFailed, setFailed),
                Connect(setFailed, unmarkFixing),
                ConnectOutcome(collect, "Done", hasThreads),
                ConnectOutcome(hasThreads, "False", setDone),
                Connect(setDone, unmarkFixing),
                ConnectOutcome(hasThreads, "True", capReached),

                ConnectOutcome(capReached, "True", emitEscalated),
                Connect(emitEscalated, escalate),
                Connect(escalate, setEscalated),
                Connect(setEscalated, unmarkFixing),
                ConnectOutcome(capReached, "False", classify),

                Connect(classify, readDecisions),
                Connect(readDecisions, emitClassified),
                Connect(emitClassified, anyFixes),
                ConnectOutcome(anyFixes, "False", reply),
                ConnectOutcome(anyFixes, "True", fixRun),

                ConnectOutcome(fixRun, WaitForAgentRunActivity.OutcomeReceived, fixLanded),
                ConnectOutcome(fixRun, WaitForAgentRunActivity.OutcomeTimeout, setFixFailed),
                ConnectOutcome(fixRun, WaitForAgentRunActivity.OutcomeFailed, setFixFailed),
                ConnectOutcome(fixLanded, "False", setFixFailed),
                Connect(setFixFailed, emitFixFailed),
                Connect(emitFixFailed, reply),

                ConnectOutcome(fixLanded, "True", ciGate),
                Connect(ciGate, ciOk),
                ConnectOutcome(ciOk, "False", setGateFailedCi),
                ConnectOutcome(ciOk, "True", securityScan),
                Connect(securityScan, scanOk),
                ConnectOutcome(scanOk, "False", setGateFailedScan),
                ConnectOutcome(scanOk, "True", reviewPanel),
                Connect(reviewPanel, panelOk),
                ConnectOutcome(panelOk, "False", setGateFailedPanel),
                ConnectOutcome(panelOk, "True", setFixed),
                Connect(setGateFailedCi, emitGateFailed),
                Connect(setGateFailedScan, emitGateFailed),
                Connect(setGateFailedPanel, emitGateFailed),
                Connect(emitGateFailed, reply),
                Connect(setFixed, emitFixed),
                Connect(emitFixed, reply),

                Connect(reply, repliesOk),
                ConnectOutcome(repliesOk, "True", emitReplied),
                ConnectOutcome(repliesOk, "False", emitReplyFailed),
                Connect(emitReplyFailed, incrementRound),
                Connect(emitReplied, incrementRound),
                Connect(incrementRound, emitRound),
                Connect(emitRound, needsPerson),
                ConnectOutcome(needsPerson, "True", setNeedsHuman),
                Connect(setNeedsHuman, unmarkFixing),
                // No person needed: collect again. Comments that came in during this round
                // are answered now; nothing left ends the run.
                ConnectOutcome(needsPerson, "False", collect),

                Connect(unmarkFixing, output),
                Connect(output, finish),
            },
        };

        FlowJoins.WaitAny(flowchart, setFixFailed, emitGateFailed, reply, incrementRound, unmarkFixing);
        builder.Root = flowchart;
    }

    private static SetVariable Assign<T>(Variable<T> variable, Func<Elsa.Expressions.Models.ExpressionExecutionContext, T> value, string id, string name)
    {
        var a = new SetVariable { Id = id, Name = name, Variable = variable, Value = new Input<object?>(ctx => (object?)value(ctx)) };
        a.SetDisplayText(name);
        return a;
    }

    private static string GateString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    private static bool GateFlag(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(v?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
