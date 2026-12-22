using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.CodeIndex;
using Tamma.Activities.Testing;
using Tamma.Api.Services.Agents;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// TDD cycle: does one task as one agent run on the task's branch, then tests what was pushed.
///
/// <para>The agent writes the tests and the code in the customer's runner, with the stored prompt
/// of its role and action (default developer / implement-feature), and pushes. The cycle succeeds
/// only when the head of the branch, read from the platform before and after the run, moved to the
/// run's commit, and CI passed on exactly that commit (<see cref="TddTaskRun"/>). An agent that
/// says it is done but pushed nothing is a failure.</para>
///
/// Flow:
///   Init → branch and task given? → read head → agent run → read head → new commit pushed?
///     → testing-pipeline → passed on that commit? → update code index → success
///   Every "no" ends in the one failure terminal with its reason.
///
/// Inputs:  taskDescription (the task's JSON or text), repositoryUrl, branchName, tenantId,
///          failure and diagnosis (what the last attempt left, on a retry), storyId, issueNumber,
///          workItemJson, conventions, role, action, sessionId, skillLevel
/// Outputs: success, commitSha, filesChanged, finishReason, errorMessage (fixed words), failure (the
///          full evidence, for the next run and the diagnosis only), retryable
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class TddWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "TDD Cycle";
        builder.DefinitionId = "tdd-cycle";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Does one task as an agent run on its branch and tests the pushed commit";

        // MUST be named "TenantId": the agent run and the event drain read the tenant by that name.
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var testSessionId = builder.WithVariable<Guid>("TestSessionId", default).Persisted();
        var storyId = builder.WithVariable<string>("StoryId", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var role = builder.WithVariable<string>("Role", "").Persisted();
        var action = builder.WithVariable<string>("Action", "").Persisted();
        var skillLevel = builder.WithVariable<int>("SkillLevel", 5).Persisted();
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var planJson = builder.WithVariable<string>("PlanJson", "{}").Persisted();

        var headBefore = builder.WithVariable<string>("HeadBefore", "").Persisted();
        var headAfter = builder.WithVariable<string>("HeadAfter", "").Persisted();
        var runOk = builder.WithVariable<bool>("RunOk", false).Persisted();
        var runError = builder.WithVariable<string?>("RunError", null).Persisted();
        var runFailureKind = builder.WithVariable<string?>("RunFailureKind", null).Persisted();
        var runCommit = builder.WithVariable<string>("RunCommit", "").Persisted();
        var runCommitIsItsOwn = builder.WithVariable<bool>("RunCommitIsItsOwn", false).Persisted();
        var runFiles = builder.WithVariable<string>("RunFiles", "[]").Persisted();
        var testResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        // Empty while nothing went wrong; set by the step that found the problem.
        var finishReason = builder.WithVariable<string>("FinishReason", "").Persisted();
        var failure = builder.WithVariable<string>("Failure", "").Persisted();

        string Fail(ExpressionExecutionContext ctx, string? reason, string? error = null, string? sha = null,
            IDictionary<string, object>? ci = null)
        {
            if (reason is not null) failure.Set(ctx, TddTaskRun.Failure(reason, error, sha, ci));
            return reason ?? "";
        }

        var init = new SetVariable<string>(finishReason, ctx =>
        {
            tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
            // Callers pass a mentorship session id or a "tdd-…" key; CI needs a Guid.
            testSessionId.Set(ctx, Guid.TryParse(ctx.GetInput<object>("sessionId")?.ToString(), out var sid) && sid != Guid.Empty
                ? sid : Guid.NewGuid());
            var story = ctx.GetInput<string>("storyId") ?? "";
            storyId.Set(ctx, story);
            issueNumber.Set(ctx, DebugFixRun.IssueNumberFrom(ctx.GetInput<int?>("issueNumber") ?? 0, story));
            workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
            conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
            var givenRole = ctx.GetInput<string>("role");
            var givenAction = ctx.GetInput<string>("action");
            var given = !string.IsNullOrWhiteSpace(givenRole) && !string.IsNullOrWhiteSpace(givenAction);
            role.Set(ctx, given ? givenRole! : AgentRole.Developer.ToWire());
            action.Set(ctx, given ? givenAction! : AgentAction.ImplementFeature.ToWire());
            if (ctx.GetInput<int?>("skillLevel") is > 0 and int level) skillLevel.Set(ctx, level);
            var repo = TriggerCIActivity.NormalizeRepository(ctx.GetInput<string>("repositoryUrl") ?? "");
            repository.Set(ctx, repo);
            var branch = ctx.GetInput<string>("branchName") ?? "";
            branchName.Set(ctx, branch);
            var task = ctx.GetInput<string>("taskDescription");
            planJson.Set(ctx, TddTaskRun.PlanJson(task, ctx.GetInput<string>("failure"), ctx.GetInput<string>("diagnosis")));
            return Fail(ctx, string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(branch) || !TddTaskRun.HasTask(task)
                ? TddTaskRun.Reason.NoBranch : null);
        })
        { Id = "InitTddCycle", Name = "Init Inputs" };
        init.SetDisplayText("Init Inputs");

        FlowDecision NoProblem(string id, string name)
        {
            var d = new FlowDecision(ctx => string.IsNullOrEmpty(finishReason.Get(ctx))) { Id = id, Name = name };
            d.SetDisplayText(name);
            return d;
        }

        ReadBranchHeadActivity ReadHead(string id, string name, Variable<string> into)
        {
            var a = new ReadBranchHeadActivity
            {
                Id = id,
                Name = name,
                Repository = new(ctx => repository.Get(ctx) ?? ""),
                BranchName = new(ctx => branchName.Get(ctx) ?? ""),
                TenantId = new(ctx => tenantId.Get(ctx)),
                Sha = new Output<string>(into),
            };
            a.SetDisplayText(name);
            return a;
        }

        var inputsGiven = NoProblem("InputsGiven", "Branch And Task Given?");
        var readHeadBefore = ReadHead("ReadHeadBefore", "Read Branch Head (before)", headBefore);

        // Without a starting commit, a push could not be proved afterwards: no agent run is spent.
        var checkHeadBefore = new SetVariable<string>(finishReason, ctx =>
            Fail(ctx, string.IsNullOrWhiteSpace(headBefore.Get(ctx)) ? TddTaskRun.Reason.BranchUnreadable : null))
        { Id = "CheckHeadBefore", Name = "Check Starting Commit" };
        checkHeadBefore.SetDisplayText("Check Starting Commit");
        var headKnown = NoProblem("HeadKnown", "Starting Commit Known?");

        var doTask = new WaitForAgentRunActivity
        {
            Id = "DoTask",
            Name = "Do The Task (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx) ?? ""),
            Task = new Input<string>("implement"),
            Role = new Input<string?>(ctx => role.Get(ctx)),
            Action = new Input<string?>(ctx => action.Get(ctx)),
            PlanJson = new Input<string>(ctx => planJson.Get(ctx) ?? "{}"),
            // One run per cycle instance, so the instance id names it.
            SessionId = new Input<string>(ctx => $"tdd-{ctx.GetWorkflowExecutionContext().Id}"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runOk),
            ErrorMessage = new Output<string?>(runError),
            FailureKind = new Output<string?>(runFailureKind),
            CommitSha = new Output<string>(runCommit),
            CommitShaFromResult = new Output<bool>(runCommitIsItsOwn),
            FilesChangedJson = new Output<string>(runFiles),
        };
        doTask.SetDisplayText("Do The Task (agent run)");

        var readRun = new SetVariable<string>(finishReason, ctx => Fail(ctx,
            runOk.Get(ctx) ? null
            : SingleIssueCycleWorkflow.EndedByAPersonsAnswer(runFailureKind.Get(ctx)) ? TddTaskRun.Reason.StoppedByPerson
            : TddTaskRun.Reason.RunFailed,
            runError.Get(ctx)))
        { Id = "ReadRun", Name = "Read Agent Run" };
        readRun.SetDisplayText("Read Agent Run");

        var runNotFinished = new SetVariable<string>(finishReason, ctx =>
            Fail(ctx, TddTaskRun.Reason.RunNotFinished, runError.Get(ctx)))
        { Id = "RunNotFinished", Name = "Agent Run Did Not Finish" };
        runNotFinished.SetDisplayText("Agent Run Did Not Finish");

        var runSucceeded = NoProblem("RunSucceeded", "Agent Run Succeeded?");
        var readHeadAfter = ReadHead("ReadHeadAfter", "Read Branch Head (after)", headAfter);

        var checkPush = new SetVariable<string>(finishReason, ctx =>
            Fail(ctx, TddTaskRun.JudgePush(headBefore.Get(ctx), headAfter.Get(ctx),
                runCommitIsItsOwn.Get(ctx) ? runCommit.Get(ctx) : null)))
        { Id = "CheckPush", Name = "Check The Push" };
        checkPush.SetDisplayText("Check The Push");
        var commitPushed = NoProblem("CommitPushed", "New Commit On The Branch?");

        // No auto-fix inside the pipeline (maxRetries 1): CI must judge exactly the pushed commit.
        var runTests = new DispatchWorkflow
        {
            Id = "RunTests",
            Name = "Test The Pushed Commit",
            WorkflowDefinitionId = new("testing-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["SessionId"] = testSessionId.Get(ctx),
                ["Repository"] = repository.Get(ctx) ?? "",
                ["Branch"] = branchName.Get(ctx) ?? "",
                ["SkillLevel"] = skillLevel.Get(ctx),
                ["maxRetries"] = 1,
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(testResult),
        };
        runTests.SetDisplayText("Test The Pushed Commit");

        var readTests = new SetVariable<string>(finishReason, ctx =>
        {
            var ci = testResult.Get(ctx);
            var pushed = headAfter.Get(ctx);
            return Fail(ctx, TddTaskRun.JudgeTests(ci, pushed), sha: pushed, ci: ci);
        })
        { Id = "ReadTests", Name = "Read Test Result" };
        readTests.SetDisplayText("Read Test Result");
        var testsPassed = NoProblem("TestsPassed", "Tests Passed On That Commit?");

        var updateCodeIndex = new UpdateCodeIndexActivity
        {
            Id = "UpdateCodeIndex",
            Name = "Update Code Index",
            ChangedFilesJson = new Input<string?>(ctx => runFiles.Get(ctx)),
            RepositoryPath = new Input<string?>(ctx => repository.Get(ctx)),
        };
        updateCodeIndex.SetDisplayText("Update Code Index");

        Sequence Outputs(string id, string name, bool success)
        {
            SetOutput Out(string output, Func<ExpressionExecutionContext, object> value)
                => WithLabel(new SetOutput { Id = $"{id}_{output}", Name = $"Set {output}", OutputName = new(output), OutputValue = new(ctx => value(ctx)) }, $"Set {output}");
            var s = new Sequence
            {
                Id = id,
                Name = name,
                Activities =
                {
                    Out("success", _ => success),
                    Out("commitSha", ctx => success ? headAfter.Get(ctx) ?? "" : ""),
                    Out("filesChanged", ctx => success ? runFiles.Get(ctx) ?? "[]" : "[]"),
                    Out("finishReason", ctx => finishReason.Get(ctx) ?? ""),
                    Out("errorMessage", ctx => success ? "" : TddTaskRun.Describe(finishReason.Get(ctx))),
                    Out("failure", ctx => success ? "" : failure.Get(ctx) ?? ""),
                    Out("retryable", ctx => !success && TddTaskRun.IsRetryable(finishReason.Get(ctx))),
                }
            };
            s.SetDisplayText(name);
            return s;
        }

        var succeeded = Outputs("SetCompletedOutputs", "Set Completed Outputs", success: true);
        var failed = Outputs("SetFailedOutputs", "Set Failed Outputs", success: false);
        var finish = new Finish { Id = "FinishTddCycle", Name = "Finish" };
        finish.SetDisplayText("Finish");

        builder.Root = new Flowchart
        {
            Id = "TddCycleFlowchart",
            Name = "TDD Cycle Flowchart",
            Start = init,
            Activities =
            {
                init, inputsGiven, readHeadBefore, checkHeadBefore, headKnown, doTask, readRun, runNotFinished,
                runSucceeded, readHeadAfter, checkPush, commitPushed, runTests, readTests, testsPassed,
                updateCodeIndex, succeeded, failed, finish
            },
            Connections =
            {
                Connect(init, inputsGiven),
                ConnectOutcome(inputsGiven, "True", readHeadBefore),
                ConnectOutcome(inputsGiven, "False", failed),
                Connect(readHeadBefore, checkHeadBefore),
                Connect(checkHeadBefore, headKnown),
                ConnectOutcome(headKnown, "True", doTask),
                ConnectOutcome(headKnown, "False", failed),

                ConnectOutcome(doTask, WaitForAgentRunActivity.OutcomeReceived, readRun),
                ConnectOutcome(doTask, WaitForAgentRunActivity.OutcomeTimeout, runNotFinished),
                ConnectOutcome(doTask, WaitForAgentRunActivity.OutcomeFailed, runNotFinished),
                Connect(runNotFinished, failed),
                Connect(readRun, runSucceeded),
                ConnectOutcome(runSucceeded, "True", readHeadAfter),
                ConnectOutcome(runSucceeded, "False", failed),

                Connect(readHeadAfter, checkPush),
                Connect(checkPush, commitPushed),
                ConnectOutcome(commitPushed, "True", runTests),
                ConnectOutcome(commitPushed, "False", failed),

                Connect(runTests, readTests),
                Connect(readTests, testsPassed),
                ConnectOutcome(testsPassed, "True", updateCodeIndex),
                ConnectOutcome(testsPassed, "False", failed),

                Connect(updateCodeIndex, succeeded),
                Connect(succeeded, finish),
                Connect(failed, finish),
            }
        };
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
