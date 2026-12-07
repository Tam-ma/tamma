using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Core.BranchSync;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Brings a Tamma pull request branch up to date with its base and resolves conflicts
/// (definition <c>branch-sync</c>).
///
/// <list type="number">
///   <item>Read the repo's <c>.tamma/config.json</c> (conventions, <c>branchUpdate</c>).</item>
///   <item>Ask the platform: up to date → done. Behind and the merge needs it → the platform
///     merges the base in (rebase only when the config asks and every commit is Tamma's).
///     Conflicting → step 3.</item>
///   <item>Conflicts: one agent run (<c>developer/resolve-conflicts</c>, runner
///     <c>task=resolve-conflicts</c>) merges the base in and resolves the files. Any file the
///     agent is unsure about, and any conflict in a migration or CI config, fails the run.
///     The platform is then asked again: still conflicting → a person.</item>
///   <item>When the branch changed and <c>reTest</c> is set, CI runs again
///     (<c>ci-with-debug-retry</c>). A failure → a person.</item>
/// </list>
///
/// <para>Inputs: <c>repository, prNumber, branchName, baseBranch, issueNumber, tenantId,
/// workItemJson, reTest, conflictsOnly</c> (the base-push path leaves a branch that is
/// only behind alone). Outputs: <c>outcome</c> (<see cref="BranchSyncOutcome"/>),
/// <c>changed</c>, <c>detail</c>. A person is told on the pull request; the caller labels
/// the issue.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class BranchSyncWorkflow : WorkflowBase
{
    public const string DefinitionId = "branch-sync";

    /// <summary>The runner task of a conflict-resolution run.</summary>
    public const string ResolveTask = "resolve-conflicts";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Branch Sync";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Bring a Tamma branch up to date with its base; resolve conflicts or hand them to a person";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var reTest = builder.WithVariable<bool>("ReTest", false).Persisted();
        var conflictsOnly = builder.WithVariable<bool>("ConflictsOnly", false).Persisted();
        var sessionId = builder.WithVariable<string>("SessionId", "").Persisted();

        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var syncError = builder.WithVariable<string>("SyncError", "").Persisted();
        var syncMethod = builder.WithVariable<string>("SyncMethod", "").Persisted();
        var planJson = builder.WithVariable<string>("ResolvePlanJson", "").Persisted();
        var promptError = builder.WithVariable<string>("PromptError", "").Persisted();
        var agentSuccess = builder.WithVariable<bool>("AgentSuccess", false).Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var ciResult = builder.WithVariable<IDictionary<string, object>>("CiResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", BranchSyncOutcome.NeedsHuman).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();

        var init = new SetVariable
        {
            Id = "InitBranchSync",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                prNumber.Set(ctx, ctx.GetInput<int>("prNumber"));
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                reTest.Set(ctx, ctx.GetInput<bool>("reTest"));
                conflictsOnly.Set(ctx, ctx.GetInput<bool>("conflictsOnly"));
                sessionId.Set(ctx, ResolveSessionId(ctx.GetInput<int>("issueNumber"), ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadBranchSyncConfig",
            Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
        };
        readConfig.SetDisplayText("Read Repo Config");

        var sync = new SyncBranchActivity
        {
            Id = "SyncBranch",
            Name = "Sync Branch From Base",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            BranchName = new Input<string?>(ctx => branchName.Get(ctx)),
            ConflictsOnly = new Input<bool>(ctx => conflictsOnly.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Method = new Output<string?>(syncMethod),
            Error = new Output<string?>(syncError),
        };
        sync.SetDisplayText("Sync Branch From Base");

        EmitBranchEventActivity Event(string id, string name, string type, Func<ExpressionExecutionContext, string> data)
        {
            var e = new EmitBranchEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(type),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx => data(ctx)),
            };
            e.SetDisplayText(name);
            return e;
        }

        string Data(ExpressionExecutionContext ctx, string? extraKey = null, string? extraValue = null)
            => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["prNumber"] = prNumber.Get(ctx),
                ["branch"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                [extraKey ?? "detail"] = extraValue ?? detail.Get(ctx),
            });

        var emitChecked = Event("EmitSyncChecked", "Emit BRANCH.SYNC.CHECKED", BranchEvents.SyncChecked, ctx => Data(ctx));
        var emitUpdated = Event("EmitSyncUpdated", "Emit BRANCH.SYNC.UPDATED.SUCCESS", BranchEvents.SyncUpdatedSuccess,
            ctx => Data(ctx, "method", syncMethod.Get(ctx)));
        var emitConflict = Event("EmitConflictDetected", "Emit BRANCH.CONFLICT.DETECTED", BranchEvents.ConflictDetected, ctx => Data(ctx));
        var emitResolved = Event("EmitConflictResolved", "Emit BRANCH.CONFLICT.RESOLVED.SUCCESS", BranchEvents.ConflictResolvedSuccess, ctx => Data(ctx));
        var emitResolveFailed = Event("EmitConflictResolveFailed", "Emit BRANCH.CONFLICT.RESOLVED.FAILED", BranchEvents.ConflictResolvedFailed, ctx => Data(ctx));
        var emitEscalated = Event("EmitSyncEscalated", "Emit BRANCH.SYNC.ESCALATED", BranchEvents.SyncEscalated, ctx => Data(ctx));

        SetVariable Outcome(string id, string name, string value, Func<ExpressionExecutionContext, string>? why = null)
        {
            var s = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = outcome,
                Value = new Input<object?>(ctx =>
                {
                    if (why is not null) detail.Set(ctx, why(ctx));
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        var upToDate = Outcome("SetUpToDate", "Up To Date", BranchSyncOutcome.UpToDate, _ => "the branch is up to date with its base");
        var updated = Outcome("SetUpdated", "Updated From Base", BranchSyncOutcome.Updated,
            ctx => $"the platform updated the branch from {baseBranch.Get(ctx)} ({syncMethod.Get(ctx)})");
        var syncFailed = Outcome("SetSyncFailed", "Sync Failed", BranchSyncOutcome.NeedsHuman,
            ctx => $"the branch could not be updated from {baseBranch.Get(ctx)}: {syncError.Get(ctx)}");
        var promptFailed = Outcome("SetPromptFailed", "Prompt Unavailable", BranchSyncOutcome.NeedsHuman,
            ctx => $"the conflicts could not be handed to an agent: {promptError.Get(ctx)}");
        var resolveFailed = Outcome("SetResolveFailed", "Resolution Failed", BranchSyncOutcome.NeedsHuman,
            ctx => DescribeResolveFailure(agentError.Get(ctx)));
        var stillConflicting = Outcome("SetStillConflicting", "Still Conflicting", BranchSyncOutcome.NeedsHuman,
            ctx => string.IsNullOrWhiteSpace(syncError.Get(ctx))
                ? "the agent pushed a resolution but the pull request still conflicts with its base"
                : $"the resolution could not be checked: {syncError.Get(ctx)}");
        var resolved = Outcome("SetResolved", "Conflicts Resolved", BranchSyncOutcome.Resolved,
            ctx => $"an agent resolved the conflicts with {baseBranch.Get(ctx)}");
        var ciFailed = Outcome("SetCiFailed", "CI Failed After Sync", BranchSyncOutcome.NeedsHuman,
            ctx => $"tests failed after the branch was updated from {baseBranch.Get(ctx)}: {ReadString(ciResult.Get(ctx), "errorMessage")}");

        var resolvePrompt = new ResolveConflictsPromptActivity
        {
            Id = "ResolveConflictsPrompt",
            Name = "Resolve Conflicts Prompt",
            WorkItemJson = new Input<string?>(ctx => workItemJson.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Conventions = new Input<string?>(ctx => conventions.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            PlanJson = new Output<string?>(planJson),
            Error = new Output<string?>(promptError),
        };
        resolvePrompt.SetDisplayText("Resolve Conflicts Prompt");

        var resolveRun = new WaitForAgentRunActivity
        {
            Id = "ResolveConflicts",
            Name = "Resolve Conflicts (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(_ => ""),
            Task = new Input<string>(ResolveTask),
            WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
            PlanJson = new Input<string>(ctx => planJson.Get(ctx) ?? "{}"),
            SessionId = new Input<string>(ctx => sessionId.Get(ctx)),
            AgentProvider = new Input<string>("claude-code"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(agentSuccess),
            ErrorMessage = new Output<string?>(agentError),
        };
        resolveRun.SetDisplayText("Resolve Conflicts (agent run)");

        var resolveOk = new FlowDecision(ctx => agentSuccess.Get(ctx)) { Id = "ResolveRunOk", Name = "Agent Resolved?" };
        resolveOk.SetDisplayText("Agent Resolved?");

        // The agent's word is not proof: ask the platform again.
        var recheck = new SyncBranchActivity
        {
            Id = "RecheckBranch",
            Name = "Check Conflicts Are Gone",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            BranchName = new Input<string?>(ctx => branchName.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Error = new Output<string?>(syncError),
        };
        recheck.SetDisplayText("Check Conflicts Are Gone");

        var reTestDecision = new FlowDecision(ctx => reTest.Get(ctx)) { Id = "ReTest", Name = "Run CI Again?" };
        reTestDecision.SetDisplayText("Run CI Again?");

        var ciGate = new DispatchWorkflow
        {
            Id = "BranchSyncCi",
            Name = "CI After Sync (ci-with-debug-retry)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(ciResult),
        };
        ciGate.SetDisplayText("CI After Sync (ci-with-debug-retry)");

        var ciOk = new FlowDecision(ctx => IsCiAcceptable(ciResult.Get(ctx))) { Id = "BranchSyncCiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");

        var postNeedsHuman = new PostPullRequestFindingsActivity
        {
            Id = "PostSyncNeedsHuman",
            Name = "Tell A Person On The PR",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Body = new Input<string?>(ctx => NeedsHumanComment(baseBranch.Get(ctx), detail.Get(ctx))),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        postNeedsHuman.SetDisplayText("Tell A Person On The PR");

        var outputs = new Sequence
        {
            Id = "SetBranchSyncOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetBranchSyncOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetBranchSyncChanged", OutputName = new("changed"), OutputValue = new(ctx => (object)BranchSyncOutcome.Changed(outcome.Get(ctx))) }, "Set Changed"),
                WithLabel(new SetOutput { Id = "SetBranchSyncDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishBranchSync", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "BranchSyncFlowchart",
            Start = init,
            Activities =
            {
                init, readConfig, sync, emitChecked, emitUpdated, emitConflict, emitResolved, emitResolveFailed, emitEscalated,
                upToDate, updated, syncFailed, promptFailed, resolveFailed, stillConflicting, resolved, ciFailed,
                resolvePrompt, resolveRun, resolveOk, recheck, reTestDecision, ciGate, ciOk, postNeedsHuman, outputs, finish,
            },
            Connections =
            {
                Connect(init, readConfig),
                Connect(readConfig, sync),

                ConnectOutcome(sync, "UpToDate", upToDate),
                Connect(upToDate, emitChecked),
                Connect(emitChecked, outputs),

                ConnectOutcome(sync, "Updated", updated),
                Connect(updated, emitUpdated),
                Connect(emitUpdated, reTestDecision),

                ConnectOutcome(sync, "Error", syncFailed),
                Connect(syncFailed, emitEscalated),

                ConnectOutcome(sync, "Conflict", emitConflict),
                Connect(emitConflict, resolvePrompt),
                ConnectOutcome(resolvePrompt, "Failed", promptFailed),
                Connect(promptFailed, emitEscalated),
                ConnectOutcome(resolvePrompt, "Resolved", resolveRun),
                ConnectOutcome(resolveRun, "Received", resolveOk),
                ConnectOutcome(resolveRun, "Timeout", resolveFailed),
                ConnectOutcome(resolveRun, "Failed", resolveFailed),
                ConnectOutcome(resolveOk, "False", resolveFailed),
                Connect(resolveFailed, emitResolveFailed),
                Connect(emitResolveFailed, emitEscalated),
                ConnectOutcome(resolveOk, "True", recheck),
                ConnectOutcome(recheck, "UpToDate", resolved),
                ConnectOutcome(recheck, "Updated", resolved),
                ConnectOutcome(recheck, "Conflict", stillConflicting),
                ConnectOutcome(recheck, "Error", stillConflicting),
                Connect(stillConflicting, emitResolveFailed),
                Connect(resolved, emitResolved),
                Connect(emitResolved, reTestDecision),

                ConnectOutcome(reTestDecision, "False", outputs),
                ConnectOutcome(reTestDecision, "True", ciGate),
                Connect(ciGate, ciOk),
                ConnectOutcome(ciOk, "True", outputs),
                ConnectOutcome(ciOk, "False", ciFailed),
                Connect(ciFailed, emitEscalated),

                Connect(emitEscalated, postNeedsHuman),
                ConnectOutcome(postNeedsHuman, "Posted", outputs),
                ConnectOutcome(postNeedsHuman, "Failed", outputs),

                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, resolveFailed, emitResolveFailed, emitEscalated, reTestDecision, resolved, stillConflicting, outputs);
        builder.Root = flowchart;
    }

    /// <summary>Agent session id of one conflict-resolution run: unique per branch-sync run,
    /// so a second sync of the same issue never resumes the first one's wait.</summary>
    public static string ResolveSessionId(int issueNumber, string? workflowInstanceId)
    {
        var id = (workflowInstanceId ?? "").Replace("-", "", StringComparison.Ordinal);
        var suffix = id.Length > 12 ? id[..12] : id;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"adl-{issueNumber}-sync-{suffix}");
    }

    /// <summary>
    /// CI after a sync is acceptable when it passed. A platform that cannot run CI
    /// (<c>ciUnsupported</c>) is let through: the caller's human gate decides, as it does
    /// for the cycle's own CI gate. A missing result is a failure.
    /// </summary>
    public static bool IsCiAcceptable(IDictionary<string, object>? result)
        => ReadFlag(result, "passed") || ReadFlag(result, "ciUnsupported");

    /// <summary>Why a resolution run failed, in words a person can act on.</summary>
    public static string DescribeResolveFailure(string? agentError)
        => string.IsNullOrWhiteSpace(agentError)
            ? "the conflict-resolution run did not finish"
            : $"the conflict-resolution run stopped: {agentError.Trim()}";

    /// <summary>The PR comment that hands the branch to a person.</summary>
    public static string NeedsHumanComment(string? baseBranch, string? detail)
        => $"⚠️ Tamma could not bring this branch up to date with `{(string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch)}`: "
           + $"{(string.IsNullOrWhiteSpace(detail) ? "the sync did not finish" : detail.Trim())}.\n\n"
           + "A person needs to merge the base branch into this branch and resolve the conflicts. "
           + "Tamma does not resolve conflicts in database migrations or CI configuration itself.";

    private static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v)
           && (v is true || string.Equals(v?.ToString(), "True", StringComparison.OrdinalIgnoreCase));

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
