using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Core;
using Tamma.Core.CodeReview;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// The code review panel for a pull request (definition <c>code-review-panel</c>).
///
/// <para>One read-only review run of the PR diff per panel member, one after the other.
/// Each run is the runner's <c>task=review</c> mode with that role's prompt
/// (<c>senior_developer/code-review</c>, <c>security/code-review-security</c>,
/// <c>tester/code-review-coverage</c>, <c>architect/code-review-architecture</c> by
/// default). The roster comes from the panel rules (<c>panelRulesJson</c>, or
/// <see cref="CodeReviewPanelHelper.DefaultRulesJson"/>).</para>
///
/// <para>Result (<see cref="CodeReviewPanel.Aggregate"/>): any <c>request_changes</c> is
/// <c>request_changes</c>; a member without a verdict makes the panel <c>unreadable</c>;
/// only a full roster of approvals is <c>approve</c>. A run that times out or cannot be
/// dispatched stops the panel there. The result and every finding are posted on the pull
/// request.</para>
///
/// <para>A platform whose runner has no read-only review mode skips the panel with a
/// <c>CODE_REVIEW.PANEL.SKIPPED</c> event: <c>decision=skipped</c>.</para>
///
/// <para>A base branch whose Tamma runner is too old to review gives
/// <c>decision=runner_outdated</c>: the pull request comment says how to upgrade.</para>
///
/// <para>Outputs: <c>decision</c> (approve | request_changes | unreadable | skipped |
/// runner_outdated), <c>detail</c>, <c>membersJson</c>, <c>findingsCount</c>,
/// <c>findingsPosted</c>, <c>headSha</c> (the commit the members reviewed, or
/// <c>mixed</c>), <c>error</c>. The caller must check <c>findingsPosted</c> before it points anyone at
/// the pull request.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class CodeReviewPanelWorkflow : WorkflowBase
{
    public const string DefinitionId = "code-review-panel";

    public const string SkippedDetail =
        "this platform's runner has no read-only review mode, so the AI review panel did not run";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Code Review Panel";
        builder.DefinitionId = "code-review-panel";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Multi-role read-only review of a pull request diff; every member must approve";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var rulesJson = builder.WithVariable<string>("PanelRulesJson", "").Persisted();
        // The rework round (0 first). Each round's review runs get their own session ids.
        var round = builder.WithVariable<int>("Round", 0).Persisted();
        var runKey = builder.WithVariable<string>("RunKey", "").Persisted();
        // The model that wrote the change, so each reviewer runs on a different one (Desktop #503).
        var authorModel = builder.WithVariable<string>("AuthorModel", "").Persisted();
        var reviewerModelJson = builder.WithVariable<string>("ReviewerModelJson", "").Persisted();
        var runModel = builder.WithVariable<string>("RunModel", "").Persisted();

        var seatsJson = builder.WithVariable<string>("SeatsJson", "[]").Persisted();
        var seatsError = builder.WithVariable<string>("SeatsError", "").Persisted();
        var memberIndex = builder.WithVariable<int>("MemberIndex", 0).Persisted();
        var membersJson = builder.WithVariable<string>("MembersJson", "[]").Persisted();

        var reviewPlanJson = builder.WithVariable<string>("ReviewPlanJson", "").Persisted();
        var promptError = builder.WithVariable<string>("PromptError", "").Persisted();
        var runSuccess = builder.WithVariable<bool>("RunSuccess", false).Persisted();
        var runError = builder.WithVariable<string>("RunError", "").Persisted();
        var runDecision = builder.WithVariable<string>("RunDecision", "").Persisted();
        var runSummary = builder.WithVariable<string>("RunSummary", "").Persisted();
        var runCommentsJson = builder.WithVariable<string>("RunCommentsJson", "").Persisted();
        var runCommitSha = builder.WithVariable<string>("RunCommitSha", "").Persisted();
        var runErrorCode = builder.WithVariable<string>("RunErrorCode", "").Persisted();
        var runnerOutdated = builder.WithVariable<bool>("RunnerOutdated", false).Persisted();
        var headSha = builder.WithVariable<string>("HeadSha", "").Persisted();
        var lastRole = builder.WithVariable<string>("LastRole", "").Persisted();
        var lastOutcome = builder.WithVariable<string>("LastOutcome", "").Persisted();
        var lastDetail = builder.WithVariable<string>("LastDetail", "").Persisted();

        var decision = builder.WithVariable<string>("Decision", CodeReviewPanel.Unreadable).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var commentBody = builder.WithVariable<string>("CommentBody", "").Persisted();
        var inlineJson = builder.WithVariable<string>("InlineCommentsJson", "[]").Persisted();
        var findingsCount = builder.WithVariable<int>("FindingsCount", 0).Persisted();
        var postError = builder.WithVariable<string>("PostError", "").Persisted();

        var init = new SetVariable
        {
            Id = "InitCodeReviewPanel",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                prNumber.Set(ctx, ctx.GetInput<int>("prNumber"));
                prUrl.Set(ctx, ctx.GetInput<string>("prUrl") ?? "");
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                rulesJson.Set(ctx, ctx.GetInput<string>("panelRulesJson") ?? "");
                round.Set(ctx, ctx.GetInput<int>("round"));
                authorModel.Set(ctx, ctx.GetInput<string>("authorModel") ?? "");
                runKey.Set(ctx, Guid.NewGuid().ToString("N"));
                memberIndex.Set(ctx, 0);
                membersJson.Set(ctx, "[]");
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        // The roster comes from the panel rules. A bad roster is recorded and fails closed.
        var resolveSeats = new SetVariable
        {
            Id = "ResolvePanelSeats",
            Name = "Resolve Panel Seats",
            Variable = seatsJson,
            Value = new Input<object?>(ctx =>
            {
                try
                {
                    seatsError.Set(ctx, "");
                    return (object)CodeReviewPanelHelper.SerializeSeats(CodeReviewPanelHelper.ResolveSeats(rulesJson.Get(ctx)));
                }
                catch (Exception ex) when (ex is TammaError or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                {
                    seatsError.Set(ctx, $"the code review panel rules are not usable: {ex.Message}");
                    return (object)"[]";
                }
            }),
        };
        resolveSeats.SetDisplayText("Resolve Panel Seats");

        var seatsOk = new FlowDecision(ctx => string.IsNullOrWhiteSpace(seatsError.Get(ctx)))
        { Id = "PanelSeatsOk", Name = "Panel Has Seats?" };
        seatsOk.SetDisplayText("Panel Has Seats?");

        var checkSupported = new CheckReadOnlyRunSupportedActivity
        {
            Id = "CheckReviewRunSupported",
            Name = "Read-Only Review Supported?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        checkSupported.SetDisplayText("Read-Only Review Supported?");

        var emitSkipped = new EmitReviewGateEventActivity
        {
            Id = "EmitPanelSkipped",
            Name = "Emit CODE_REVIEW.PANEL.SKIPPED",
            EventType = new Input<string>(_ => ReviewGateEvents.PanelSkipped),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(_ => CodeReviewPanel.Skipped),
            Detail = new Input<string?>(_ => "capability_unsupported: " + SkippedDetail + "; the cycle goes to the human merge gate"),
        };
        emitSkipped.SetDisplayText("Emit CODE_REVIEW.PANEL.SKIPPED");

        var setSkipped = new SetVariable
        {
            Id = "SetPanelSkipped",
            Name = "Set Skipped",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                detail.Set(ctx, SkippedDetail);
                inlineJson.Set(ctx, "[]");
                commentBody.Set(ctx,
                    "## Tamma code review panel: did not run\n\n" +
                    char.ToUpperInvariant(SkippedDetail[0]) + SkippedDetail[1..] +
                    ". This is not an approval. A person must review this pull request at the merge gate.\n");
                return (object)CodeReviewPanel.Skipped;
            }),
        };
        setSkipped.SetDisplayText("Set Skipped");

        var hasMore = new FlowDecision(ctx =>
            CodeReviewPanelHelper.SeatAt(seatsJson.Get(ctx), memberIndex.Get(ctx)) is not null)
        { Id = "HasMoreReviewers", Name = "More Reviewers?" };
        hasMore.SetDisplayText("More Reviewers?");

        var resolvePrompt = new ResolveReviewPromptActivity
        {
            Id = "ResolveMemberPrompt",
            Name = "Resolve Reviewer Prompt",
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            WorkItemJson = new Input<string?>(ctx => workItemJson.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            PrUrl = new Input<string?>(ctx => prUrl.Get(ctx)),
            Conventions = new Input<string?>(ctx => conventions.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Role = new Input<string?>(ctx => CodeReviewPanelHelper.SeatAt(seatsJson.Get(ctx), memberIndex.Get(ctx))?.Role),
            Action = new Input<string?>(ctx => CodeReviewPanelHelper.SeatAt(seatsJson.Get(ctx), memberIndex.Get(ctx))?.Action),
            ChooseReviewerModel = new Input<bool>(true),
            AuthorModel = new Input<string?>(ctx => string.IsNullOrWhiteSpace(authorModel.Get(ctx)) ? null : authorModel.Get(ctx)),
            ReviewPlanJson = new Output<string?>(reviewPlanJson),
            ReviewerModelJson = new Output<string?>(reviewerModelJson),
            Error = new Output<string?>(promptError),
        };
        resolvePrompt.SetDisplayText("Resolve Reviewer Prompt");

        var reviewRun = new WaitForAgentRunActivity
        {
            Id = "ReviewRun",
            Name = "Review Pull Request (read-only run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            // The base branch's copy of the runner reviews the branch; the branch is only data.
            WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx) ?? ""),
            Task = new Input<string>("review"),
            PlanJson = new Input<string>(ctx => reviewPlanJson.Get(ctx)),
            SessionId = new Input<string>(ctx => CodeReviewPanel.SessionId(
                issueNumber.Get(ctx),
                CodeReviewPanelHelper.SeatAt(seatsJson.Get(ctx), memberIndex.Get(ctx))?.Role ?? "unknown",
                round.Get(ctx)) + "-" + runKey.Get(ctx)),
            AgentProvider = new Input<string>("claude-code"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runSuccess),
            ErrorMessage = new Output<string?>(runError),
            ErrorCode = new Output<string?>(runErrorCode),
            CommitSha = new Output<string>(runCommitSha),
            ReviewDecision = new Output<string?>(runDecision),
            ReviewSummary = new Output<string?>(runSummary),
            ReviewCommentsJson = new Output<string?>(runCommentsJson),
            AgentModel = new Output<string?>(runModel),
        };
        reviewRun.SetDisplayText("Review Pull Request (read-only run)");

        // Records the current member's result. `error` non-null means "no usable verdict".
        SetVariable Record(string id, string name, Func<Elsa.Expressions.Models.ExpressionExecutionContext, PanelMemberResult> build)
        {
            var record = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = membersJson,
                Value = new Input<object?>(ctx =>
                {
                    var member = build(ctx);
                    lastRole.Set(ctx, member.Role);
                    lastOutcome.Set(ctx, string.IsNullOrWhiteSpace(member.Error) ? member.Decision ?? "" : "no_verdict");
                    lastDetail.Set(ctx, member.Error ?? member.Summary ?? "");
                    return (object)CodeReviewPanel.AppendMember(membersJson.Get(ctx), member);
                }),
            };
            record.SetDisplayText(name);
            return record;
        }

        CodeReviewPanelHelper.Seat CurrentSeat(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
            => CodeReviewPanelHelper.SeatAt(seatsJson.Get(ctx), memberIndex.Get(ctx))
               ?? new CodeReviewPanelHelper.Seat("unknown", "unknown");

        var recordVerdict = Record("RecordMemberVerdict", "Record Reviewer Result", ctx =>
        {
            var seat = CurrentSeat(ctx);
            return ReadMember(seat.Role, seat.Action, runSuccess.Get(ctx), runDecision.Get(ctx),
                runSummary.Get(ctx), runCommentsJson.Get(ctx), runError.Get(ctx), runCommitSha.Get(ctx));
        });
        var recordPromptFailed = Record("RecordMemberPromptFailed", "Record Reviewer Prompt Failure", ctx =>
        {
            var seat = CurrentSeat(ctx);
            return new PanelMemberResult(seat.Role, seat.Action, null, null, null,
                string.IsNullOrWhiteSpace(promptError.Get(ctx)) ? "the review prompt could not be resolved" : promptError.Get(ctx));
        });
        var recordRunFailed = Record("RecordMemberRunFailed", "Record Reviewer Run Failure", ctx =>
        {
            var seat = CurrentSeat(ctx);
            // A runner too old to review is not a failed review: a person upgrades it.
            if (string.Equals(runErrorCode.Get(ctx)?.Trim(), CodeReviewPanel.RunnerOutdatedCode, StringComparison.Ordinal))
                runnerOutdated.Set(ctx, true);
            return new PanelMemberResult(seat.Role, seat.Action, null, null, null,
                string.IsNullOrWhiteSpace(runError.Get(ctx))
                    ? "the review run timed out or could not be dispatched"
                    : $"the review run timed out or could not be dispatched: {runError.Get(ctx)}");
        });

        EmitReviewGateEventActivity EmitMember(string id, string name)
        {
            var emit = new EmitReviewGateEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(_ => ReviewGateEvents.MemberReviewed),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Role = new Input<string?>(ctx => lastRole.Get(ctx)),
                Outcome = new Input<string?>(ctx => lastOutcome.Get(ctx)),
                Detail = new Input<string?>(ctx => lastDetail.Get(ctx)),
                // Which model reviewed, and whether it differs from the author's.
                DataJson = new Input<string?>(ctx => CodeReviewPanelHelper.MemberModelJson(
                    reviewerModelJson.Get(ctx), id == "EmitMemberVerdict" ? runModel.Get(ctx) : null)),
            };
            emit.SetDisplayText(name);
            return emit;
        }
        var emitVerdict = EmitMember("EmitMemberVerdict", "Emit CODE_REVIEW.MEMBER.REVIEWED");
        var emitPromptFailed = EmitMember("EmitMemberPromptFailed", "Emit CODE_REVIEW.MEMBER.REVIEWED (no prompt)");
        var emitRunFailed = EmitMember("EmitMemberRunFailed", "Emit CODE_REVIEW.MEMBER.REVIEWED (no run)");

        SetVariable Next(string id, string name)
        {
            var next = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = memberIndex,
                Value = new Input<object?>(ctx => (object)(memberIndex.Get(ctx) + 1)),
            };
            next.SetDisplayText(name);
            return next;
        }
        var nextAfterVerdict = Next("NextReviewerAfterVerdict", "Next Reviewer");
        var nextAfterPromptFailed = Next("NextReviewerAfterPromptFailure", "Next Reviewer (after a missing prompt)");

        var aggregate = new SetVariable
        {
            Id = "AggregatePanel",
            Name = "Aggregate Panel",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var members = CodeReviewPanel.ParseMembers(membersJson.Get(ctx));
                var roster = CodeReviewPanelHelper.ParseSeats(seatsJson.Get(ctx)).Select(s => s.Role).ToList();
                var verdict = string.IsNullOrWhiteSpace(seatsError.Get(ctx))
                    ? CodeReviewPanel.Aggregate(roster, members)
                    : new PanelVerdict(CodeReviewPanel.Unreadable, seatsError.Get(ctx));
                // The commit the members reviewed. The merge gate checks the branch is still there.
                headSha.Set(ctx, CodeReviewPanel.JudgedCommit(members) ?? "");
                findingsCount.Set(ctx, CodeReviewPanel.Findings(members).Count);
                if (runnerOutdated.Get(ctx) && verdict.Decision != CodeReviewPanel.RequestChanges)
                {
                    // The base branch's runner cannot review. Say what to do; this is a
                    // hand-over to a person, not a failed review.
                    detail.Set(ctx, CodeReviewPanel.RunnerUpgradeNote);
                    inlineJson.Set(ctx, "[]");
                    commentBody.Set(ctx,
                        "## Tamma code review panel: did not run\n\n" + CodeReviewPanel.RunnerUpgradeNote +
                        "\n\nThis is not an approval.\n");
                    return (object)CodeReviewPanel.RunnerOutdated;
                }
                detail.Set(ctx, verdict.Detail);
                commentBody.Set(ctx, CodeReviewPanel.BuildSummaryComment(verdict, members));
                inlineJson.Set(ctx, CodeReviewPanel.SerializeInlineComments(CodeReviewPanel.InlineComments(members)));
                return (object)verdict.Decision;
            }),
        };
        aggregate.SetDisplayText("Aggregate Panel");

        var emitCompleted = new EmitReviewGateEventActivity
        {
            Id = "EmitPanelCompleted",
            Name = "Emit CODE_REVIEW.PANEL.COMPLETED",
            EventType = new Input<string>(_ => ReviewGateEvents.PanelCompleted),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(ctx => decision.Get(ctx)),
            Detail = new Input<string?>(ctx => detail.Get(ctx)),
            DataJson = new Input<string?>(ctx => $"{{\"findingsCount\":{findingsCount.Get(ctx)},\"members\":{NonEmptyJson(membersJson.Get(ctx))}}}"),
        };
        emitCompleted.SetDisplayText("Emit CODE_REVIEW.PANEL.COMPLETED");

        var post = new PostPullRequestFindingsActivity
        {
            Id = "PostPanelFindings",
            Name = "Post Panel Result On PR",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Body = new Input<string?>(ctx => commentBody.Get(ctx)),
            InlineCommentsJson = new Input<string?>(ctx => inlineJson.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Error = new Output<string?>(postError),
        };
        post.SetDisplayText("Post Panel Result On PR");

        Sequence Outputs(string id, string name, bool posted) => new()
        {
            Id = id,
            Name = name,
            Activities =
            {
                WithLabel(new SetOutput { Id = id + "Decision", OutputName = new("decision"), OutputValue = new(ctx => (object)decision.Get(ctx)) }, "Set Decision"),
                WithLabel(new SetOutput { Id = id + "Detail", OutputName = new("detail"), OutputValue = new(ctx => (object)detail.Get(ctx)) }, "Set Detail"),
                WithLabel(new SetOutput { Id = id + "Members", OutputName = new("membersJson"), OutputValue = new(ctx => (object)membersJson.Get(ctx)) }, "Set Members"),
                WithLabel(new SetOutput { Id = id + "Findings", OutputName = new("findingsCount"), OutputValue = new(ctx => (object)findingsCount.Get(ctx)) }, "Set Findings Count"),
                WithLabel(new SetOutput { Id = id + "HeadSha", OutputName = new("headSha"), OutputValue = new(ctx => (object)(headSha.Get(ctx) ?? "")) }, "Set Reviewed Commit"),
                WithLabel(new SetOutput { Id = id + "Posted", OutputName = new("findingsPosted"), OutputValue = new(_ => (object)posted) }, "Set Findings Posted"),
                WithLabel(new SetOutput { Id = id + "Error", OutputName = new("error"), OutputValue = new(ctx => (object)(posted ? "" : postError.Get(ctx) ?? "")) }, "Set Error"),
            },
        };
        var postedOutputs = Outputs("PanelPosted", "Set Outputs (posted)", posted: true);
        var notPostedOutputs = Outputs("PanelNotPosted", "Set Outputs (not posted)", posted: false);

        var finish = new Finish { Id = "FinishCodeReviewPanel", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "CodeReviewPanelFlowchart",
            Start = init,
            Activities =
            {
                init, resolveSeats, seatsOk, checkSupported, emitSkipped, setSkipped, hasMore,
                resolvePrompt, reviewRun, recordVerdict, recordPromptFailed, recordRunFailed,
                emitVerdict, emitPromptFailed, emitRunFailed, nextAfterVerdict, nextAfterPromptFailed,
                aggregate, emitCompleted, post, postedOutputs, notPostedOutputs, finish,
            },
            Connections =
            {
                Connect(init, resolveSeats),
                Connect(resolveSeats, seatsOk),
                ConnectOutcome(seatsOk, "True", checkSupported),
                ConnectOutcome(seatsOk, "False", aggregate),

                // No read-only review mode on this platform: audit event, then say so on the PR.
                ConnectOutcome(checkSupported, "Supported", hasMore),
                ConnectOutcome(checkSupported, "Unsupported", emitSkipped),
                Connect(emitSkipped, setSkipped),
                Connect(setSkipped, post),

                // One review run per seat, in roster order.
                ConnectOutcome(hasMore, "True", resolvePrompt),
                ConnectOutcome(hasMore, "False", aggregate),
                ConnectOutcome(resolvePrompt, "Resolved", reviewRun),
                ConnectOutcome(resolvePrompt, "Failed", recordPromptFailed),
                Connect(recordPromptFailed, emitPromptFailed),
                Connect(emitPromptFailed, nextAfterPromptFailed),
                Connect(nextAfterPromptFailed, hasMore),

                ConnectOutcome(reviewRun, "Received", recordVerdict),
                Connect(recordVerdict, emitVerdict),
                Connect(emitVerdict, nextAfterVerdict),
                Connect(nextAfterVerdict, hasMore),

                // A run that timed out or was never dispatched: the next ones would too. Stop.
                ConnectOutcome(reviewRun, "Timeout", recordRunFailed),
                ConnectOutcome(reviewRun, "Failed", recordRunFailed),
                Connect(recordRunFailed, emitRunFailed),
                Connect(emitRunFailed, aggregate),

                Connect(aggregate, emitCompleted),
                Connect(emitCompleted, post),
                ConnectOutcome(post, "Posted", postedOutputs),
                ConnectOutcome(post, "Failed", notPostedOutputs),
                Connect(postedOutputs, finish),
                Connect(notPostedOutputs, finish),
            },
        };
        // Mutually exclusive branches that meet after the reviewer loop (FlowJoins).
        FlowJoins.WaitAny(flowchart, aggregate, post, finish);
        builder.Root = flowchart;
    }

    /// <summary>
    /// One member's result from a finished review run. A verdict counts only from a clean
    /// run with an exact <c>approve</c> or <c>request_changes</c>; anything else is an error.
    /// </summary>
    public static PanelMemberResult ReadMember(
        string role, string action, bool runSucceeded, string? decision, string? summary, string? commentsJson, string? runError,
        string? commitSha = null)
    {
        if (runSucceeded && (decision is CodeReviewPanel.Approve or CodeReviewPanel.RequestChanges))
        {
            // A verdict that names no commit is unreadable: nothing ties it to what is merged.
            if (string.IsNullOrWhiteSpace(commitSha))
                return new PanelMemberResult(role, action, null, null, null,
                    "the review run gave a verdict but did not name the commit it reviewed");
            return new PanelMemberResult(role, action, decision, summary, commentsJson, null, commitSha.Trim());
        }
        return new PanelMemberResult(role, action, null, null, null,
            string.IsNullOrWhiteSpace(runError)
                ? "the review run gave no verdict"
                : $"the review run gave no verdict: {runError}");
    }

    private static string NonEmptyJson(string? json) => string.IsNullOrWhiteSpace(json) ? "[]" : json;

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
