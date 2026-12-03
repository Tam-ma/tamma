using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Docs;
using Tamma.Api.Services.Agents;
using Tamma.Core.CiHealth;
using Tamma.Core.Docs;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Writes and reviews docs on a pull request branch (definition <c>docs-task</c>).
///
/// <list type="number">
///   <item><b>Write</b> (mode <c>task</c>): an agent run as <c>tech_writer</c> with the action
///     for the task's <c>docType</c> (<c>write-user-docs</c>, <c>write-api-docs</c> or
///     <c>write-runbook</c>). The agent puts the docs where the project keeps them and
///     commits to the branch.</item>
///   <item><b>Review</b>: a read-only review run as <c>tech_writer/review-docs</c> over the
///     branch diff. In mode <c>impact</c> the first review is the impact check: approve
///     means no docs are needed; changes means write them.</item>
///   <item>Changes → one revision write with the reviewer's notes, then review again.
///     Still changes → needs-human.</item>
/// </list>
///
/// <para>Docs never block a merge. A result that leaves docs undone (needs-human or failed)
/// files a <c>documentation</c> issue and the caller carries on.</para>
///
/// <para>Inputs: <c>repository, branchName, baseBranch, issueNumber, prNumber, prUrl,
/// workItemJson, conventions, tenantId, taskJson, mode</c> (task | impact).
/// Outputs: <c>success</c>, <c>status</c> (approved | not-needed | needs-human | failed),
/// <c>detail</c>, <c>issueNumber</c> (the filed docs issue, or 0), <c>error</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class DocsTaskWorkflow : WorkflowBase
{
    public const string DefinitionId = "docs-task";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Docs Task";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Write and review docs on a pull request branch; undone docs file an issue and never block the merge";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var taskJson = builder.WithVariable<string>("TaskJson", "").Persisted();
        var mode = builder.WithVariable<string>("Mode", DocsWork.ModeTask).Persisted();
        var sessionPrefix = builder.WithVariable<string>("SessionPrefix", "").Persisted();
        var taskIndex = builder.WithVariable<int>("TaskIndex", -1).Persisted();

        var writes = builder.WithVariable<int>("Writes", 0).Persisted();
        var reviews = builder.WithVariable<int>("Reviews", 0).Persisted();
        var writeAction = builder.WithVariable<string>("WriteAction", "").Persisted();
        var writePlanJson = builder.WithVariable<string>("WritePlanJson", "{}").Persisted();
        var reviewNotes = builder.WithVariable<string>("ReviewNotes", "").Persisted();
        var writeSuccess = builder.WithVariable<bool>("WriteSuccess", false).Persisted();
        var writeError = builder.WithVariable<string>("WriteError", "").Persisted();

        var reviewPlanJson = builder.WithVariable<string>("ReviewPlanJson", "").Persisted();
        var promptError = builder.WithVariable<string>("PromptError", "").Persisted();
        var reviewSuccess = builder.WithVariable<bool>("ReviewSuccess", false).Persisted();
        var reviewError = builder.WithVariable<string>("ReviewError", "").Persisted();
        var reviewDecision = builder.WithVariable<string>("ReviewDecision", "").Persisted();
        var reviewSummary = builder.WithVariable<string>("ReviewSummary", "").Persisted();
        var reviewCommentsJson = builder.WithVariable<string>("ReviewCommentsJson", "").Persisted();
        var verdict = builder.WithVariable<string>("Verdict", DocsWork.Verdict.None).Persisted();
        var nextStep = builder.WithVariable<string>("NextStep", DocsWork.Step.Write).Persisted();

        var status = builder.WithVariable<string>("Status", DocsWork.Status.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var issueNumbersJson = builder.WithVariable<string>("IssueNumbersJson", "[]").Persisted();

        var init = new SetVariable
        {
            Id = "InitDocsTask",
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
                var task = ctx.GetInput<string>("taskJson") ?? "";
                taskJson.Set(ctx, task);
                var m = ctx.GetInput<string>("mode") == DocsWork.ModeImpact ? DocsWork.ModeImpact : DocsWork.ModeTask;
                mode.Set(ctx, m);
                nextStep.Set(ctx, DocsWork.FirstStep(m));
                writeAction.Set(ctx, DocsWork.WriteActionFor(ctx.GetInput<string>("docType") ?? DocsWork.ReadDocType(task)));
                taskIndex.Set(ctx, m == DocsWork.ModeTask ? ctx.GetInput<int?>("taskIndex") ?? -1 : -1);
                sessionPrefix.Set(ctx, SessionPrefix(ctx.GetInput<int>("issueNumber"), ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitDocsEventActivity Event(string id, string name, Func<ExpressionExecutionContext, string> type,
            Func<ExpressionExecutionContext, Dictionary<string, object?>>? extra = null)
        {
            var e = new EmitDocsEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(ctx => type(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx =>
                {
                    var data = new Dictionary<string, object?>
                    {
                        ["mode"] = mode.Get(ctx),
                        ["taskId"] = DocsWork.ReadTaskId(taskJson.Get(ctx)),
                        ["action"] = writeAction.Get(ctx),
                        ["writes"] = writes.Get(ctx),
                    };
                    if (extra is not null)
                        foreach (var (k, v) in extra(ctx)) data[k] = v;
                    return System.Text.Json.JsonSerializer.Serialize(data);
                }),
            };
            e.SetDisplayText(name);
            return e;
        }

        var emitStarted = Event("EmitDocsStarted", "Emit DOCS.TASK.STARTED", _ => DocsEvents.TaskStarted);

        // The loop header: every write and every review comes back here.
        var nextSwitch = new FlowSwitch
        {
            Id = "DocsNextStep",
            Name = "Next Step",
            Cases =
            {
                new FlowSwitchCase(DocsWork.Step.Write, ctx => nextStep.Get(ctx) == DocsWork.Step.Write),
                new FlowSwitchCase(DocsWork.Step.Review, ctx => nextStep.Get(ctx) == DocsWork.Step.Review),
                new FlowSwitchCase(DocsWork.Step.Approved, ctx => nextStep.Get(ctx) == DocsWork.Step.Approved),
                new FlowSwitchCase(DocsWork.Step.NotNeeded, ctx => nextStep.Get(ctx) == DocsWork.Step.NotNeeded),
                new FlowSwitchCase(DocsWork.Step.NeedsHuman, ctx => nextStep.Get(ctx) == DocsWork.Step.NeedsHuman),
                new FlowSwitchCase(DocsWork.Step.Failed, _ => true),
            },
        };
        nextSwitch.SetDisplayText("Next Step");

        // ── Write ──
        var prepareWrite = new SetVariable
        {
            Id = "PrepareDocsWrite",
            Name = "Prepare Write",
            Variable = writePlanJson,
            Value = new Input<object?>(ctx => (object)DocsWork.WritePlanJson(mode.Get(ctx), taskJson.Get(ctx), reviewNotes.Get(ctx))),
        };
        prepareWrite.SetDisplayText("Prepare Write");

        var writeRun = new WaitForAgentRunActivity
        {
            Id = "WriteDocs",
            Name = "Write Docs (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx) ?? ""),
            Task = new Input<string>("implement"),
            PlanJson = new Input<string>(ctx => writePlanJson.Get(ctx) ?? "{}"),
            // A planned docs task runs under the cycle's task session, so a restarted cycle's
            // re-entry sees its commit as that task's work.
            SessionId = new Input<string>(ctx => WriteSessionId(sessionPrefix.Get(ctx), issueNumber.Get(ctx), taskIndex.Get(ctx), writes.Get(ctx))),
            TaskIndex = new Input<int?>(ctx => taskIndex.Get(ctx) >= 0 ? taskIndex.Get(ctx) : null),
            TaskId = new Input<string?>(ctx => taskIndex.Get(ctx) >= 0 ? DocsWork.ReadTaskId(taskJson.Get(ctx)) : null),
            Role = new Input<string?>(_ => AgentRole.TechWriter.ToWire()),
            Action = new Input<string?>(ctx => writeAction.Get(ctx)),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(writeSuccess),
            ErrorMessage = new Output<string?>(writeError),
        };
        writeRun.SetDisplayText("Write Docs (agent run)");

        var writeOk = new FlowDecision(ctx => writeSuccess.Get(ctx)) { Id = "WriteDocsOk", Name = "Docs Written?" };
        writeOk.SetDisplayText("Docs Written?");

        var countWrite = new SetVariable
        {
            Id = "CountDocsWrite",
            Name = "Count Write",
            Variable = writes,
            Value = new Input<object?>(ctx =>
            {
                nextStep.Set(ctx, DocsWork.Step.Review);
                return (object)(writes.Get(ctx) + 1);
            }),
        };
        countWrite.SetDisplayText("Count Write");

        var emitWritten = Event("EmitDocsWritten", "Emit DOCS.WRITTEN.SUCCESS", _ => DocsEvents.WrittenSuccess);

        var setWriteFailed = SetStatus("SetDocsWriteFailed", "Write Failed", status, detail, DocsWork.Status.Failed,
            ctx => string.IsNullOrWhiteSpace(writeError.Get(ctx))
                ? "the docs agent run did not finish"
                : $"the docs agent run failed: {writeError.Get(ctx)!.Trim()}");
        var emitWriteFailed = Event("EmitDocsWriteFailed", "Emit DOCS.WRITTEN.FAILED", _ => DocsEvents.WrittenFailed,
            ctx => new() { ["detail"] = detail.Get(ctx) });

        // ── Review ──
        var resolvePrompt = new ResolveReviewPromptActivity
        {
            Id = "ResolveDocsReviewPrompt",
            Name = "Resolve Docs Review Prompt",
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            WorkItemJson = new Input<string?>(ctx => workItemJson.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            PrUrl = new Input<string?>(ctx => prUrl.Get(ctx)),
            Conventions = new Input<string?>(ctx => conventions.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Role = new Input<string?>(_ => AgentRole.TechWriter.ToWire()),
            Action = new Input<string?>(_ => AgentAction.ReviewDocs.ToWire()),
            ReviewPlanJson = new Output<string?>(reviewPlanJson),
            Error = new Output<string?>(promptError),
        };
        resolvePrompt.SetDisplayText("Resolve Docs Review Prompt");

        var reviewRun = new WaitForAgentRunActivity
        {
            Id = "ReviewDocs",
            Name = "Review Docs (read-only run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            // The base branch's copy of the runner reviews the branch; the branch is only data.
            WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx) ?? ""),
            Task = new Input<string>("review"),
            PlanJson = new Input<string>(ctx => reviewPlanJson.Get(ctx) ?? "{}"),
            SessionId = new Input<string>(ctx => $"{sessionPrefix.Get(ctx)}-r{reviews.Get(ctx) + 1}"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(reviewSuccess),
            ErrorMessage = new Output<string?>(reviewError),
            ReviewDecision = new Output<string?>(reviewDecision),
            ReviewSummary = new Output<string?>(reviewSummary),
            ReviewCommentsJson = new Output<string?>(reviewCommentsJson),
        };
        reviewRun.SetDisplayText("Review Docs (read-only run)");

        var readReview = new SetVariable
        {
            Id = "ReadDocsReview",
            Name = "Read Review",
            Variable = verdict,
            Value = new Input<object?>(ctx =>
            {
                reviews.Set(ctx, reviews.Get(ctx) + 1);
                var v = DocsWork.ReadVerdict(reviewSuccess.Get(ctx), reviewDecision.Get(ctx));
                reviewNotes.Set(ctx, DocsWork.ReviewNotes(reviewSummary.Get(ctx), reviewCommentsJson.Get(ctx)));
                detail.Set(ctx, v == DocsWork.Verdict.None
                    ? $"the docs review gave no verdict{(string.IsNullOrWhiteSpace(reviewError.Get(ctx)) ? "" : $": {reviewError.Get(ctx)!.Trim()}")}"
                    : reviewSummary.Get(ctx) ?? "");
                nextStep.Set(ctx, DocsWork.Next(writes.Get(ctx), v));
                return (object)v;
            }),
        };
        readReview.SetDisplayText("Read Review");

        // A prompt that does not resolve, or a run that times out or never starts, gives no verdict.
        var noVerdict = new SetVariable
        {
            Id = "DocsReviewNoVerdict",
            Name = "No Review Verdict",
            Variable = verdict,
            Value = new Input<object?>(ctx =>
            {
                reviews.Set(ctx, reviews.Get(ctx) + 1);
                var why = !string.IsNullOrWhiteSpace(promptError.Get(ctx)) ? promptError.Get(ctx)
                    : !string.IsNullOrWhiteSpace(reviewError.Get(ctx)) ? reviewError.Get(ctx)
                    : "the review run timed out or could not be dispatched";
                detail.Set(ctx, $"the docs review gave no verdict: {why!.Trim()}");
                nextStep.Set(ctx, DocsWork.Step.Failed);
                return (object)DocsWork.Verdict.None;
            }),
        };
        noVerdict.SetDisplayText("No Review Verdict");

        var emitReview = Event("EmitDocsReviewed", "Emit DOCS.REVIEW.* / DOCS.IMPACT.*",
            ctx => DocsWork.ReviewEventType(mode.Get(ctx), writes.Get(ctx), verdict.Get(ctx)),
            ctx => new()
            {
                ["verdict"] = verdict.Get(ctx),
                ["needed"] = verdict.Get(ctx) == DocsWork.Verdict.Changes,
                ["detail"] = detail.Get(ctx),
            });

        var setApproved = SetStatus("SetDocsApproved", "Docs Approved", status, detail, DocsWork.Status.Approved, null);
        var setNotNeeded = SetStatus("SetDocsNotNeeded", "No Docs Needed", status, detail, DocsWork.Status.NotNeeded, null);
        var setNeedsHuman = SetStatus("SetDocsNeedsHuman", "Docs Need A Person", status, detail, DocsWork.Status.NeedsHuman,
            ctx => $"the docs reviewer still asked for changes after {writes.Get(ctx)} writes");
        var setReviewFailed = SetStatus("SetDocsReviewFailed", "Review Failed", status, detail, DocsWork.Status.Failed, null);

        // ── Undone docs: file an issue, never block ──
        var fileIssue = new CreateIssuesActivity
        {
            Id = "FileDocsIssue",
            Name = "File Docs Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssuesJson = new Input<string>(ctx => DocsWork.IssueDraftJson(
                issueNumber.Get(ctx), prNumber.Get(ctx), prUrl.Get(ctx), status.Get(ctx), detail.Get(ctx), reviewNotes.Get(ctx))),
            IssueNumbersJson = new Output<string>(issueNumbersJson),
        };
        fileIssue.SetDisplayText("File Docs Issue");

        var emitIssueFiled = Event("EmitDocsIssueFiled", "Emit DOCS.ISSUE.FILED", _ => DocsEvents.IssueFiled,
            ctx => new() { ["status"] = status.Get(ctx), ["docsIssue"] = CiHealthPlan.FirstIssueNumber(issueNumbersJson.Get(ctx)) });
        var emitIssueFailed = Event("EmitDocsIssueFailed", "Emit DOCS.ISSUE.FAILED", _ => DocsEvents.IssueFailed,
            ctx => new() { ["status"] = status.Get(ctx), ["detail"] = "the docs issue was not filed (a create-issues event has the reason)" });

        // Undone docs are always said on the pull request too, so the person merging sees it
        // even when the issue could not be filed.
        var postUndone = new PostPullRequestFindingsActivity
        {
            Id = "PostDocsUndone",
            Name = "Say Docs Are Undone On The PR",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Body = new Input<string?>(ctx => DocsWork.UndoneComment(status.Get(ctx), detail.Get(ctx),
                CiHealthPlan.FirstIssueNumber(issueNumbersJson.Get(ctx)))),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        postUndone.SetDisplayText("Say Docs Are Undone On The PR");

        var emitCompleted = Event("EmitDocsCompleted", "Emit DOCS.TASK.COMPLETED", _ => DocsEvents.TaskCompleted,
            ctx => new() { ["status"] = status.Get(ctx), ["detail"] = detail.Get(ctx) });

        var outputs = new Sequence
        {
            Id = "SetDocsTaskOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetDocsSuccess", OutputName = new("success"), OutputValue = new(ctx => (object)IsDone(status.Get(ctx))) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetDocsStatus", OutputName = new("status"), OutputValue = new(ctx => (object)status.Get(ctx)) }, "Set Status"),
                WithLabel(new SetOutput { Id = "SetDocsDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetDocsIssueNumber", OutputName = new("issueNumber"), OutputValue = new(ctx => (object)CiHealthPlan.FirstIssueNumber(issueNumbersJson.Get(ctx))) }, "Set Docs Issue"),
                WithLabel(new SetOutput { Id = "SetDocsError", OutputName = new("error"), OutputValue = new(ctx => (object)(IsDone(status.Get(ctx)) ? "" : detail.Get(ctx) ?? "")) }, "Set Error"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishDocsTask", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "DocsTaskFlowchart",
            Start = init,
            Activities =
            {
                init, emitStarted, nextSwitch,
                prepareWrite, writeRun, writeOk, countWrite, emitWritten, setWriteFailed, emitWriteFailed,
                resolvePrompt, reviewRun, readReview, noVerdict, emitReview,
                setApproved, setNotNeeded, setNeedsHuman, setReviewFailed,
                fileIssue, emitIssueFiled, emitIssueFailed, postUndone, emitCompleted, outputs, finish,
            },
            Connections =
            {
                Connect(init, emitStarted),
                Connect(emitStarted, nextSwitch),
                ConnectOutcome(nextSwitch, DocsWork.Step.Write, prepareWrite),
                ConnectOutcome(nextSwitch, DocsWork.Step.Review, resolvePrompt),
                ConnectOutcome(nextSwitch, DocsWork.Step.Approved, setApproved),
                ConnectOutcome(nextSwitch, DocsWork.Step.NotNeeded, setNotNeeded),
                ConnectOutcome(nextSwitch, DocsWork.Step.NeedsHuman, setNeedsHuman),
                ConnectOutcome(nextSwitch, DocsWork.Step.Failed, setReviewFailed),

                // Write → review.
                Connect(prepareWrite, writeRun),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeReceived, writeOk),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeTimeout, setWriteFailed),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeFailed, setWriteFailed),
                ConnectOutcome(writeOk, "False", setWriteFailed),
                ConnectOutcome(writeOk, "True", countWrite),
                Connect(countWrite, emitWritten),
                Connect(emitWritten, nextSwitch), // loop back
                Connect(setWriteFailed, emitWriteFailed),
                Connect(emitWriteFailed, fileIssue),

                // Review → next step.
                ConnectOutcome(resolvePrompt, "Resolved", reviewRun),
                ConnectOutcome(resolvePrompt, "Failed", noVerdict),
                ConnectOutcome(reviewRun, WaitForAgentRunActivity.OutcomeReceived, readReview),
                ConnectOutcome(reviewRun, WaitForAgentRunActivity.OutcomeTimeout, noVerdict),
                ConnectOutcome(reviewRun, WaitForAgentRunActivity.OutcomeFailed, noVerdict),
                Connect(readReview, emitReview),
                Connect(noVerdict, emitReview),
                Connect(emitReview, nextSwitch), // loop back

                Connect(setApproved, emitCompleted),
                Connect(setNotNeeded, emitCompleted),
                Connect(setNeedsHuman, fileIssue),
                Connect(setReviewFailed, fileIssue),

                ConnectOutcome(fileIssue, "Success", emitIssueFiled),
                ConnectOutcome(fileIssue, "Failure", emitIssueFailed),
                Connect(emitIssueFiled, postUndone),
                Connect(emitIssueFailed, postUndone),
                ConnectOutcome(postUndone, "Posted", emitCompleted),
                ConnectOutcome(postUndone, "Failed", emitCompleted),

                Connect(emitCompleted, outputs),
                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, setWriteFailed, noVerdict, emitReview, fileIssue, postUndone, emitCompleted);
        builder.Root = flowchart;
    }

    /// <summary>True when the docs are done: approved, or the impact check found none needed.</summary>
    public static bool IsDone(string? status) => status is DocsWork.Status.Approved or DocsWork.Status.NotNeeded;

    /// <summary>The write run's session id: the cycle's task session for a planned docs task
    /// (<c>adl-{issue}-task-{index}</c>), else one unique to this run and write.</summary>
    public static string WriteSessionId(string prefix, int issueNumber, int taskIndex, int writesDone)
        => taskIndex >= 0 ? TaskSessionId.For(issueNumber, taskIndex) : $"{prefix}-w{writesDone + 1}";

    /// <summary>Agent session id prefix: unique per docs-task run, so a second run never
    /// resumes the first one's wait.</summary>
    public static string SessionPrefix(int issueNumber, string? workflowInstanceId)
    {
        var id = (workflowInstanceId ?? "").Replace("-", "", StringComparison.Ordinal);
        var suffix = id.Length > 12 ? id[..12] : id;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"adl-{issueNumber}-docs-{suffix}");
    }

    private static SetVariable SetStatus(string id, string name, Elsa.Workflows.Memory.Variable<string> status,
        Elsa.Workflows.Memory.Variable<string> detail, string value, Func<ExpressionExecutionContext, string>? why)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = name,
            Variable = status,
            Value = new Input<object?>(ctx =>
            {
                if (why is not null) detail.Set(ctx, why(ctx));
                return (object)value;
            }),
        };
        s.SetDisplayText(name);
        return s;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
