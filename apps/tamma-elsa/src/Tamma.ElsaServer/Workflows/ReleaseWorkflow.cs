using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Activities.Policy;
using Tamma.Activities.Release;
using Tamma.Activities.Security;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Release;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>release</c> — cuts a release of one repository from the changes merged since the last
/// release. Started on command (<c>POST /elsa/api/adl/release/start</c>) or by a tenant
/// schedule (<c>scheduled_triggers</c>, definition id <c>release</c>). Never after every merge.
///
/// <para>Inputs: <c>repository</c>, <c>baseBranch</c> (default main), <c>tenantId</c>,
/// optional <c>forceBump</c> (major / minor / patch; it can only raise the bump).</para>
///
/// <list type="number">
///   <item><b>Collect</b> the last release, the commits since it and the blockers (open
///     <c>tamma:release-blocker</c> issues, a red main). Nothing new → end. A blocker → end,
///     blocked.</item>
///   <item><b>Plan</b> with project_manager/coordinate-release. The version rule (a breaking
///     change is major, a feature is minor, anything else patch) sets the lowest bump; the plan
///     can only raise it. Plan blockers → end, blocked.</item>
///   <item><b>Notes</b> with tech_writer/write-release-notes.</item>
///   <item><b>Changelog and version</b>: an agent run (tech_writer/update-changelog) on
///     <c>tamma/release-vX.Y.Z</c> commits them. The agent picks the files and the tools.</item>
///   <item><b>Release pull request</b> with the notes, CI once (no debug retry), then the human
///     merge gate (<c>merge-approval</c>). A release PR is never merged without a person.</item>
///   <item><b>Publish</b>: after the merge, the action gate for <c>effect:git.release.create</c>
///     decides; then the tag and the platform release are created on the merge commit.</item>
///   <item><b>Deploy</b>: <c>deployment-pipeline</c> with the tag (its own gates apply; it cuts
///     no second release).</item>
/// </list>
/// <para>Every failure ends the run with a <c>RELEASE.*</c> event and a non-released outcome.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class ReleaseWorkflow : WorkflowBase
{
    public const string DefinitionId = "release";

    /// <summary>The action key the publish step asks the action gate about.</summary>
    public static readonly string ReleaseActionKey = "effect:" + ExternalEffect.GitReleaseCreate.ToWire();

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Release";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Cut a release from the changes since the last one: plan the version, write notes and changelog, open a release PR, wait for a human merge, then tag, publish and deploy";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        // Named TenantId so the engine event drain stamps the events on the tenant.
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var forceBump = builder.WithVariable<string>("ForceBump", "").Persisted();
        var trigger = builder.WithVariable<string>("Trigger", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var releaseConfigJson = builder.WithVariable<string>("ReleaseConfigJson", "").Persisted();
        var lastTag = builder.WithVariable<string>("LastTag", "").Persisted();
        var commitsJson = builder.WithVariable<string>("CommitsJson", "[]").Persisted();
        var commitCount = builder.WithVariable<int>("CommitCount", 0).Persisted();
        var blockersJson = builder.WithVariable<string>("BlockersJson", "[]").Persisted();
        var ruleBump = builder.WithVariable<string>("RuleBump", ReleasePlan.Patch).Persisted();
        var bump = builder.WithVariable<string>("Bump", "").Persisted();
        var version = builder.WithVariable<string>("Version", "").Persisted();
        var notes = builder.WithVariable<string>("Notes", "").Persisted();
        var releaseBranch = builder.WithVariable<string>("ReleaseBranch", "").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        var releaseUrl = builder.WithVariable<string>("ReleaseUrl", "").Persisted();
        var gateOutcome = builder.WithVariable<string>("GateOutcome", "").Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", true).Persisted();
        var gateReason = builder.WithVariable<string>("GateReason", "").Persisted();
        var gateAuthorizationId = builder.WithVariable<string>("GateAuthorizationId", "").Persisted();
        var agentSuccess = builder.WithVariable<bool>("AgentSuccess", false).Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var commitSha = builder.WithVariable<string>("CommitSha", "").Persisted();
        var stepError = builder.WithVariable<string>("StepError", "").Persisted();
        var failReason = builder.WithVariable<string>("FailReason", "").Persisted();
        var blockedReason = builder.WithVariable<string>("BlockedReason", "").Persisted();
        var llmResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var outcome = builder.WithVariable<string>("Outcome", ReleaseEvents.Outcomes.Failed).Persisted();

        var defaultOutcome = new SetOutput { Id = "DefaultOutcome", OutputName = new("outcome"), OutputValue = new(_ => (object)ReleaseEvents.Outcomes.Failed) };
        defaultOutcome.SetDisplayText("Default Outcome = failed");

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs", Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var b = ReadString(ctx.GetInput<object?>("baseBranch"));
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                tenantId.Set(ctx, Tamma.Activities.Core.TenantRunScope.Require(ReadString(ctx.GetInput<object?>("tenantId"))).ToString("D"));
                forceBump.Set(ctx, ReleasePlan.NormalizeBump(ReadString(ctx.GetInput<object?>("forceBump"))) ?? "");
                var t = ReadString(ctx.GetInput<object?>("trigger"));
                trigger.Set(ctx, string.IsNullOrWhiteSpace(t) ? "schedule" : t);
                return (object)ReadString(ctx.GetInput<object?>("repository"));
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        EmitReleaseEventActivity Emit(string id, string type, Func<Elsa.Expressions.Models.ExpressionExecutionContext, IDictionary<string, object?>> data)
        {
            var e = new EmitReleaseEventActivity
            {
                Id = id, Name = "Emit " + type,
                EventType = new Input<string>(_ => type),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                Version = new Input<string?>(ctx => version.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Data = new Input<IDictionary<string, object?>?>(ctx => data(ctx)),
            };
            e.SetDisplayText("Emit " + type);
            return e;
        }

        // Every failure lands here: one FAILED event and outcome = failed (or needs-human when
        // the release PR has already merged and a person has to finish by hand).
        SetVariable Fail(string id, string reason)
            => Assign(failReason, ctx => reason == "" ? (stepError.Get(ctx) ?? "") : reason, id, "Fail: " + reason);
        SetVariable Block(string id, string reason)
            => Assign(blockedReason, _ => reason, id, "Blocked: " + reason);

        var emitStarted = Emit("EmitStarted", ReleaseEvents.Started, ctx => new Dictionary<string, object?>
        {
            ["baseBranch"] = baseBranch.Get(ctx),
            ["trigger"] = trigger.Get(ctx),
            ["forceBump"] = forceBump.Get(ctx),
        });

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadRepoConfig", Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            Conventions = new Output<string>(conventions),
            ReleaseConfigJson = new Output<string>(releaseConfigJson),
        };
        readConfig.SetDisplayText("Read Repo Config");

        // ── Collect ──
        var collect = new CollectReleaseChangesActivity
        {
            Id = "CollectChanges", Name = "Collect Changes Since Last Release",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BaseBranch = new Input<string>(ctx => baseBranch.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            LastTag = new Output<string>(lastTag),
            CommitsJson = new Output<string>(commitsJson),
            CommitCount = new Output<int>(commitCount),
            BlockersJson = new Output<string>(blockersJson),
            Error = new Output<string?>(stepError),
        };
        collect.SetDisplayText("Collect Changes Since Last Release");
        var failCollect = Fail("FailCollect", "");

        var anyChanges = new FlowDecision(ctx => commitCount.Get(ctx) > 0) { Id = "AnyChanges", Name = "Anything New?" };
        anyChanges.SetDisplayText("Anything New?");
        var emitNothingNew = Emit("EmitNothingNew", ReleaseEvents.SkippedNothingNew,
            ctx => new Dictionary<string, object?> { ["lastTag"] = lastTag.Get(ctx) });
        var setNothingNew = Assign(outcome, _ => ReleaseEvents.Outcomes.NothingNew, "SetOutcomeNothingNew", "Outcome = nothing new");

        var anyBlockers = new FlowDecision(ctx => ReleaseFlowText.ReadStrings(blockersJson.Get(ctx)).Count > 0)
        { Id = "AnyBlockers", Name = "Release Blocked?" };
        anyBlockers.SetDisplayText("Release Blocked?");
        var blockOpen = Block("BlockOpenBlockers", "open_blockers");

        // The version rule's bump; a lower forceBump never lowers it.
        var computeRuleBump = Assign(ruleBump,
            ctx => ReleasePlan.Max(ReleasePlan.BumpFromCommits(ReleaseFlowText.CommitMessages(commitsJson.Get(ctx))), forceBump.Get(ctx)),
            "ComputeRuleBump", "Version Rule Bump");

        // ── Plan: project_manager/coordinate-release ──
        var plan = new DispatchWorkflow
        {
            Id = "PlanRelease", Name = "Plan Release (project_manager/coordinate-release)",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["agentRole"] = AgentRole.ProjectManager.ToWire(),
                ["action"] = AgentAction.CoordinateRelease.ToWire(),
                ["tenantId"] = tenantId.Get(ctx),
                ["sessionId"] = $"release-plan-{repository.Get(ctx)}-{lastTag.Get(ctx)}",
                ["variables"] = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["lastTag"] = string.IsNullOrWhiteSpace(lastTag.Get(ctx)) ? "(none: first release)" : lastTag.Get(ctx),
                    ["ruleBump"] = ruleBump.Get(ctx),
                    ["changes"] = SecurityHelpers.SanitizeForPrompt(ReleaseFlowText.ChangeList(commitsJson.Get(ctx))),
                    ["conventions"] = conventions.Get(ctx) ?? "",
                },
                ["enableTools"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(llmResult),
        };
        plan.SetDisplayText("Plan Release (project_manager/coordinate-release)");

        // Reads the plan and sets bump + version. Leaves bump empty when the plan or the last
        // tag is unreadable: the flow fails closed.
        var readPlan = new SetVariable
        {
            Id = "ReadPlan", Name = "Read Plan", Variable = bump,
            Value = new Input<object?>(ctx =>
            {
                var reply = ReleasePlan.ParsePlan(ReleaseFlowText.LlmReply(llmResult.Get(ctx)), ruleBump.Get(ctx));
                var last = lastTag.Get(ctx) ?? "";
                var parsed = ReleasePlan.ParseVersion(last);
                if (reply is null)
                {
                    stepError.Set(ctx, "plan_unreadable");
                    return (object)"";
                }
                if (last.Length > 0 && parsed is null)
                {
                    stepError.Set(ctx, "last_tag_not_semver");
                    return (object)"";
                }
                blockersJson.Set(ctx, JsonSerializer.Serialize(reply.Blockers));
                version.Set(ctx, ReleasePlan.Next(parsed, reply.Bump).ToString());
                return (object)reply.Bump;
            }),
        };
        readPlan.SetDisplayText("Read Plan");
        var planOk = new FlowDecision(ctx => !string.IsNullOrEmpty(bump.Get(ctx))) { Id = "PlanOk", Name = "Plan Readable?" };
        planOk.SetDisplayText("Plan Readable?");
        var failPlan = Fail("FailPlan", "");
        var planBlockers = new FlowDecision(ctx => ReleaseFlowText.ReadStrings(blockersJson.Get(ctx)).Count > 0)
        { Id = "PlanBlockers", Name = "Plan Says Hold?" };
        planBlockers.SetDisplayText("Plan Says Hold?");
        var blockPlan = Block("BlockPlan", "plan_blockers");
        var emitPlanned = Emit("EmitPlanned", ReleaseEvents.PlannedSuccess, ctx => new Dictionary<string, object?>
        {
            ["bump"] = bump.Get(ctx),
            ["ruleBump"] = ruleBump.Get(ctx),
            ["lastTag"] = lastTag.Get(ctx),
            ["changeCount"] = commitCount.Get(ctx),
        });

        // ── Notes: tech_writer/write-release-notes ──
        var writeNotes = new DispatchWorkflow
        {
            Id = "WriteNotes", Name = "Write Release Notes (tech_writer/write-release-notes)",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["agentRole"] = AgentRole.TechWriter.ToWire(),
                ["action"] = AgentAction.WriteReleaseNotes.ToWire(),
                ["tenantId"] = tenantId.Get(ctx),
                ["sessionId"] = $"release-notes-{repository.Get(ctx)}-{version.Get(ctx)}",
                ["variables"] = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["version"] = version.Get(ctx),
                    ["lastTag"] = string.IsNullOrWhiteSpace(lastTag.Get(ctx)) ? "(none: first release)" : lastTag.Get(ctx),
                    ["changes"] = SecurityHelpers.SanitizeForPrompt(ReleaseFlowText.ChangeList(commitsJson.Get(ctx))),
                    ["conventions"] = conventions.Get(ctx) ?? "",
                },
                ["enableTools"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(llmResult),
        };
        writeNotes.SetDisplayText("Write Release Notes (tech_writer/write-release-notes)");
        var readNotes = Assign(notes, ctx => ReleaseFlowText.LlmReply(llmResult.Get(ctx)) ?? "", "ReadNotes", "Read Notes");
        var notesOk = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(notes.Get(ctx))) { Id = "NotesOk", Name = "Notes Written?" };
        notesOk.SetDisplayText("Notes Written?");
        var failNotes = Fail("FailNotes", "notes_failed");

        // ── Branch + agent run: tech_writer/update-changelog ──
        var createBranch = new ReleaseGitStepActivity
        {
            Id = "CreateReleaseBranch", Name = "Create Release Branch",
            Operation = new Input<string>(ReleaseGitStepActivity.CreateBranch),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string?>(ctx => ReleasePlan.BranchName(ReleasePlan.ParseVersion(version.Get(ctx))!)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            CreatedBranch = new Output<string?>(releaseBranch),
            Error = new Output<string?>(stepError),
        };
        createBranch.SetDisplayText("Create Release Branch");
        var failBranch = Fail("FailBranch", "");

        var changelogRun = new WaitForAgentRunActivity
        {
            Id = "ChangelogRun", Name = "Changelog And Version (tech_writer/update-changelog)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => releaseBranch.Get(ctx)),
            IssueNumber = new Input<int>(0),
            IssueTitle = new Input<string>(ctx => $"Release v{version.Get(ctx)}"),
            Task = new Input<string>(ReleaseFlowText.AgentTask),
            Role = new Input<string?>(AgentRole.TechWriter.ToWire()),
            Action = new Input<string?>(AgentAction.UpdateChangelog.ToWire()),
            PlanJson = new Input<string>(ctx => ReleaseFlowText.AgentPlanJson(
                version.Get(ctx), lastTag.Get(ctx) ?? "", notes.Get(ctx) ?? "", releaseConfigJson.Get(ctx))),
            SessionId = new Input<string>(ctx => $"release-{ctx.GetWorkflowExecutionContext().Id}"),
            AgentConfigJson = new Input<string?>((string?)null),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(agentSuccess),
            ErrorMessage = new Output<string?>(agentError),
            CommitSha = new Output<string>(commitSha),
        };
        changelogRun.SetDisplayText("Changelog And Version (tech_writer/update-changelog)");
        // A run that pushed no commit changed nothing: the release would carry no version bump.
        var changelogLanded = new FlowDecision(ctx => agentSuccess.Get(ctx) && !string.IsNullOrWhiteSpace(commitSha.Get(ctx)))
        { Id = "ChangelogLanded", Name = "Changelog Committed?" };
        changelogLanded.SetDisplayText("Changelog Committed?");
        var failChangelog = Assign(failReason,
            ctx => string.IsNullOrWhiteSpace(agentError.Get(ctx)) ? "changelog_not_committed" : "changelog_failed: " + agentError.Get(ctx),
            "FailChangelog", "Fail: changelog");

        // ── Release PR ──
        var openPr = new ReleaseGitStepActivity
        {
            Id = "OpenReleasePr", Name = "Open Release Pull Request",
            Operation = new Input<string>(ReleaseGitStepActivity.OpenPullRequest),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string?>(ctx => releaseBranch.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            Title = new Input<string?>(ctx => $"Release v{version.Get(ctx)}"),
            Body = new Input<string?>(ctx => ReleaseFlowText.PullRequestBody(version.Get(ctx), lastTag.Get(ctx) ?? "", notes.Get(ctx) ?? "")),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            OpenedPrNumber = new Output<int>(prNumber),
            PrUrl = new Output<string?>(prUrl),
            Error = new Output<string?>(stepError),
        };
        openPr.SetDisplayText("Open Release Pull Request");
        var failPr = Fail("FailPr", "");
        var emitPrOpened = Emit("EmitPrOpened", ReleaseEvents.PrOpened, ctx => new Dictionary<string, object?>
        {
            ["prNumber"] = prNumber.Get(ctx),
            ["prUrl"] = prUrl.Get(ctx),
            ["branch"] = releaseBranch.Get(ctx),
        });

        // CI once: a failing release goes to a person, never to an automatic fix.
        var ciGate = new DispatchWorkflow
        {
            Id = "CiGate", Name = "CI Gate (no debug retry)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = releaseBranch.Get(ctx),
                ["issueNumber"] = 0,
                ["tenantId"] = tenantId.Get(ctx),
                ["maxRetries"] = 0,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        ciGate.SetDisplayText("CI Gate (no debug retry)");
        // A platform that cannot run CI is not a failure: the human merge gate still applies.
        var ciOk = new FlowDecision(ctx => GateFlag(subResult.Get(ctx), "passed") || GateFlag(subResult.Get(ctx), "ciUnsupported"))
        { Id = "CiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");
        var needsHumanCi = Assign(failReason, _ => "ci_failed", "NeedsHumanCi", "Needs human: CI failed");

        // ── Human merge gate ──
        var mergeApproval = new DispatchWorkflow
        {
            Id = "MergeApproval", Name = "Merge Approval (human)",
            WorkflowDefinitionId = new("merge-approval"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = releaseBranch.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = 0,
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["closeAssociatedIssue"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        mergeApproval.SetDisplayText("Merge Approval (human)");
        var mergeDecision = new FlowSwitch
        {
            Id = "MergeDecision", Name = "Merge Decision",
            Cases =
            {
                new FlowSwitchCase("Merge", ctx => GateString(subResult.Get(ctx), "outcome") == "merge"),
                new FlowSwitchCase("Reject", ctx => GateString(subResult.Get(ctx), "outcome") == "reject"),
            },
        };
        mergeDecision.SetDisplayText("Merge Decision");
        var needsHumanMerge = Assign(failReason,
            ctx => "merge_" + (string.IsNullOrEmpty(GateString(subResult.Get(ctx), "outcome")) ? "unknown" : GateString(subResult.Get(ctx), "outcome")),
            "NeedsHumanMerge", "Needs human: merge not done");

        var closePr = new ReleaseGitStepActivity
        {
            Id = "CloseReleasePr", Name = "Close Release Pull Request",
            Operation = new Input<string>(ReleaseGitStepActivity.ClosePullRequest),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Error = new Output<string?>(stepError),
        };
        closePr.SetDisplayText("Close Release Pull Request");
        var emitRejected = Emit("EmitRejected", ReleaseEvents.Rejected, ctx => new Dictionary<string, object?>
        {
            ["prNumber"] = prNumber.Get(ctx),
            ["prClosed"] = string.IsNullOrEmpty(stepError.Get(ctx)),
        });
        var setRejected = Assign(outcome, _ => ReleaseEvents.Outcomes.Rejected, "SetOutcomeRejected", "Outcome = rejected");

        var waitMerged = new WaitForPRMergedActivity
        {
            Id = "WaitForPRMerged", Name = "Wait for Release PR Merged",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitMerged.SetDisplayText("Wait for Release PR Merged");
        var needsHumanMergeTimeout = Assign(failReason, _ => "merge_timed_out", "NeedsHumanMergeTimeout", "Needs human: merge timed out");

        // ── Publish: the action gate decides; then tag + release ──
        var releaseGate = new CheckActionGateActivity
        {
            Id = "CheckReleaseGate", Name = "Check Release Gate",
            ActionKey = new Input<string>(ReleaseActionKey),
            Role = new Input<string?>(AgentRole.ProjectManager.ToWire()),
            Operation = new Input<string?>("release"),
            Target = new Input<string?>(ctx => $"{repository.Get(ctx)}@v{version.Get(ctx)}"),
            CorrelationId = new Input<string?>(ctx => ctx.GetWorkflowExecutionContext().Id),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
            AuthorizationId = new Output<string?>(gateAuthorizationId),
        };
        releaseGate.SetDisplayText("Check Release Gate");
        // An unreachable gate is not a grant: the deploy pipeline's fail-closed reading applies.
        var gateAutomates = new FlowDecision(ctx => DeploymentPipelineWorkflow.ProductionGateAutomates(gateEnforced.Get(ctx), gateOutcome.Get(ctx)))
        { Id = "GateAutomates", Name = "Release Automated?" };
        gateAutomates.SetDisplayText("Release Automated?");
        var blockGateHuman = Block("BlockGateHuman", "release_requires_human");
        var blockGateDenied = Block("BlockGateDenied", "release_denied");

        var createRelease = new CreateReleaseActivity
        {
            Id = "CreateRelease", Name = "Tag And Publish Release",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TagName = new Input<string>(ctx => "v" + version.Get(ctx)),
            TargetRef = new Input<string?>(ctx => mergeSha.Get(ctx)),
            ReleaseName = new Input<string?>(ctx => "v" + version.Get(ctx)),
            Body = new Input<string?>(ctx => notes.Get(ctx)),
            Draft = new Input<bool>(false),
            Prerelease = new Input<bool>(false),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            ReleaseUrl = new Output<string?>(releaseUrl),
            ErrorCode = new Output<string?>(stepError),
        };
        createRelease.SetDisplayText("Tag And Publish Release");
        var needsHumanTag = Assign(failReason, ctx => "tag_failed: " + stepError.Get(ctx), "NeedsHumanTag", "Needs human: tag failed");
        var emitTagged = Emit("EmitTagged", ReleaseEvents.TaggedSuccess, ctx => new Dictionary<string, object?>
        {
            ["tag"] = "v" + version.Get(ctx),
            ["mergeSha"] = mergeSha.Get(ctx),
            ["releaseUrl"] = releaseUrl.Get(ctx),
            ["prNumber"] = prNumber.Get(ctx),
        });

        // ── Deploy the tag (deployment-pipeline's own gates apply; it cuts no second release) ──
        var emitDeploy = Emit("EmitDeployDispatched", ReleaseEvents.DeployDispatched, ctx => new Dictionary<string, object?>
        {
            ["tag"] = "v" + version.Get(ctx),
            ["mergeSha"] = mergeSha.Get(ctx),
        });
        var deploy = new DispatchWorkflow
        {
            Id = "Deploy", Name = "Deploy Release",
            WorkflowDefinitionId = new("deployment-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["mergeSha"] = mergeSha.Get(ctx),
                ["issueNumber"] = 0,
                ["branchName"] = baseBranch.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["requireProdApproval"] = false,
                ["releaseTag"] = "v" + version.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        deploy.SetDisplayText("Deploy Release");
        var deployOk = new FlowDecision(ctx => GateString(subResult.Get(ctx), "deploymentStatus") == "success")
        { Id = "DeployOk", Name = "Deployed?" };
        deployOk.SetDisplayText("Deployed?");
        var setReleased = Assign(outcome, _ => ReleaseEvents.Outcomes.Released, "SetOutcomeReleased", "Outcome = released");
        var setDeployFailed = Assign(outcome, _ => ReleaseEvents.Outcomes.DeployFailed, "SetOutcomeDeployFailed", "Outcome = deploy failed");

        // ── Terminals ──
        var emitBlocked = Emit("EmitBlocked", ReleaseEvents.Blocked, ctx => new Dictionary<string, object?>
        {
            ["reason"] = blockedReason.Get(ctx),
            ["blockers"] = ReleaseFlowText.ReadStrings(blockersJson.Get(ctx)),
            ["gateOutcome"] = gateOutcome.Get(ctx),
            ["gateReason"] = gateReason.Get(ctx),
            ["authorizationId"] = gateAuthorizationId.Get(ctx),
            ["prNumber"] = prNumber.Get(ctx),
        });
        // Blocked before the merge: nothing was released. Blocked at the publish gate: the PR
        // merged, so a person finishes the release.
        var setBlocked = Assign(outcome,
            ctx => string.IsNullOrEmpty(mergeSha.Get(ctx)) ? ReleaseEvents.Outcomes.Blocked : ReleaseEvents.Outcomes.NeedsHuman,
            "SetOutcomeBlocked", "Outcome = blocked");

        var emitFailed = Emit("EmitFailed", ReleaseEvents.Failed, ctx => new Dictionary<string, object?>
        {
            ["reason"] = failReason.Get(ctx),
            ["prNumber"] = prNumber.Get(ctx),
            ["mergeSha"] = mergeSha.Get(ctx),
        });
        // Once a release PR exists, a person picks it up from here.
        var setFailed = Assign(outcome,
            ctx => prNumber.Get(ctx) > 0 ? ReleaseEvents.Outcomes.NeedsHuman : ReleaseEvents.Outcomes.Failed,
            "SetOutcomeFailed", "Outcome = failed");

        var output = new Sequence
        {
            Id = "OutputResult", Name = "Output Result",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutputVersion", OutputName = new("version"), OutputValue = new(ctx => (object)(version.Get(ctx) ?? "")) }, "Output version"),
                WithLabel(new SetOutput { Id = "OutputPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Output prNumber"),
                WithLabel(new SetOutput { Id = "OutputReleaseUrl", OutputName = new("releaseUrl"), OutputValue = new(ctx => (object)(releaseUrl.Get(ctx) ?? "")) }, "Output releaseUrl"),
            },
        };
        output.SetDisplayText("Output Result");
        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "ReleaseFlowchart", Name = "Release Flowchart",
            Start = defaultOutcome,
            Activities =
            {
                defaultOutcome, readInputs, emitStarted, readConfig,
                collect, failCollect, anyChanges, emitNothingNew, setNothingNew, anyBlockers, blockOpen,
                computeRuleBump, plan, readPlan, planOk, failPlan, planBlockers, blockPlan, emitPlanned,
                writeNotes, readNotes, notesOk, failNotes,
                createBranch, failBranch, changelogRun, changelogLanded, failChangelog,
                openPr, failPr, emitPrOpened, ciGate, ciOk, needsHumanCi,
                mergeApproval, mergeDecision, needsHumanMerge, closePr, emitRejected, setRejected,
                waitMerged, needsHumanMergeTimeout,
                releaseGate, gateAutomates, blockGateHuman, blockGateDenied,
                createRelease, needsHumanTag, emitTagged,
                emitDeploy, deploy, deployOk, setReleased, setDeployFailed,
                emitBlocked, setBlocked, emitFailed, setFailed,
                output, finish,
            },
            Connections =
            {
                Connect(defaultOutcome, readInputs),
                Connect(readInputs, emitStarted),
                Connect(emitStarted, readConfig),
                Connect(readConfig, collect),

                ConnectOutcome(collect, "Error", failCollect),
                ConnectOutcome(collect, "Done", anyChanges),
                ConnectOutcome(anyChanges, "False", emitNothingNew),
                Connect(emitNothingNew, setNothingNew),
                Connect(setNothingNew, output),
                ConnectOutcome(anyChanges, "True", anyBlockers),
                ConnectOutcome(anyBlockers, "True", blockOpen),
                ConnectOutcome(anyBlockers, "False", computeRuleBump),

                Connect(computeRuleBump, plan),
                Connect(plan, readPlan),
                Connect(readPlan, planOk),
                ConnectOutcome(planOk, "False", failPlan),
                ConnectOutcome(planOk, "True", planBlockers),
                ConnectOutcome(planBlockers, "True", blockPlan),
                ConnectOutcome(planBlockers, "False", emitPlanned),

                Connect(emitPlanned, writeNotes),
                Connect(writeNotes, readNotes),
                Connect(readNotes, notesOk),
                ConnectOutcome(notesOk, "False", failNotes),
                ConnectOutcome(notesOk, "True", createBranch),

                ConnectOutcome(createBranch, "Error", failBranch),
                ConnectOutcome(createBranch, "Done", changelogRun),
                ConnectOutcome(changelogRun, WaitForAgentRunActivity.OutcomeReceived, changelogLanded),
                ConnectOutcome(changelogRun, WaitForAgentRunActivity.OutcomeTimeout, failChangelog),
                ConnectOutcome(changelogRun, WaitForAgentRunActivity.OutcomeFailed, failChangelog),
                ConnectOutcome(changelogLanded, "False", failChangelog),
                ConnectOutcome(changelogLanded, "True", openPr),

                ConnectOutcome(openPr, "Error", failPr),
                ConnectOutcome(openPr, "Done", emitPrOpened),
                Connect(emitPrOpened, ciGate),
                Connect(ciGate, ciOk),
                ConnectOutcome(ciOk, "False", needsHumanCi),
                ConnectOutcome(ciOk, "True", mergeApproval),

                Connect(mergeApproval, mergeDecision),
                ConnectOutcome(mergeDecision, "Merge", waitMerged),
                ConnectOutcome(mergeDecision, "Reject", closePr),
                ConnectOutcome(mergeDecision, "Default", needsHumanMerge),
                ConnectOutcome(closePr, "Done", emitRejected),
                ConnectOutcome(closePr, "Error", emitRejected),
                Connect(emitRejected, setRejected),
                Connect(setRejected, output),

                ConnectOutcome(waitMerged, "Merged", releaseGate),
                ConnectOutcome(waitMerged, "TimedOut", needsHumanMergeTimeout),

                ConnectOutcome(releaseGate, CheckActionGateActivity.EdgeAutomated, gateAutomates),
                ConnectOutcome(releaseGate, CheckActionGateActivity.EdgeRequiresHuman, blockGateHuman),
                ConnectOutcome(releaseGate, CheckActionGateActivity.EdgeDenied, blockGateDenied),
                ConnectOutcome(gateAutomates, "True", createRelease),
                ConnectOutcome(gateAutomates, "False", blockGateHuman),

                ConnectOutcome(createRelease, "Error", needsHumanTag),
                ConnectOutcome(createRelease, "Created", emitTagged),
                Connect(emitTagged, emitDeploy),
                Connect(emitDeploy, deploy),
                Connect(deploy, deployOk),
                ConnectOutcome(deployOk, "True", setReleased),
                ConnectOutcome(deployOk, "False", setDeployFailed),
                Connect(setReleased, output),
                Connect(setDeployFailed, output),

                // Blocked terminal.
                Connect(blockOpen, emitBlocked),
                Connect(blockPlan, emitBlocked),
                Connect(blockGateHuman, emitBlocked),
                Connect(blockGateDenied, emitBlocked),
                Connect(emitBlocked, setBlocked),
                Connect(setBlocked, output),

                // Failure terminal.
                Connect(failCollect, emitFailed),
                Connect(failPlan, emitFailed),
                Connect(failNotes, emitFailed),
                Connect(failBranch, emitFailed),
                Connect(failChangelog, emitFailed),
                Connect(failPr, emitFailed),
                Connect(needsHumanCi, emitFailed),
                Connect(needsHumanMerge, emitFailed),
                Connect(needsHumanMergeTimeout, emitFailed),
                Connect(needsHumanTag, emitFailed),
                Connect(emitFailed, setFailed),
                Connect(setFailed, output),

                Connect(output, finish),
            },
        };

        FlowJoins.WaitAny(flowchart, failChangelog, emitRejected, blockGateHuman, emitBlocked, emitFailed, output);
        builder.Root = flowchart;
    }

    /// <summary>Schedule inputs arrive as <see cref="JsonElement"/>s; manual runs as strings.</summary>
    internal static string ReadString(object? raw) => raw switch
    {
        string s => s.Trim(),
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()?.Trim() ?? string.Empty,
        _ => string.Empty,
    };

    private static SetVariable Assign<T>(Variable<T> variable, Func<Elsa.Expressions.Models.ExpressionExecutionContext, T> value, string id, string name)
    {
        var a = new SetVariable { Id = id, Name = name, Variable = variable, Value = new Input<object?>(ctx => (object?)value(ctx)) };
        a.SetDisplayText(name);
        return a;
    }

    internal static string GateString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    internal static bool GateFlag(IDictionary<string, object>? result, string key)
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
