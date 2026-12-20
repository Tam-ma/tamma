using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;

using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows.Legacy;

/// <summary>
/// <c>DefinitionId = "git-commit-push"</c> (contract v1): <c>stage → hygiene-check → approve → commit → push → report</c>.
/// A staged secret ends the run as <c>blocked-secret</c> before approval. Every step except
/// <c>approve</c> runs on the client that holds the checkout; the cell sees step ids,
/// outcomes and counts only. Started through the brain-cell bridge (protocol v2).
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[]
{
    typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity),
})]
public class LegacyGitCommitPushWorkflow : LegacyRepoGitWorkflowBase
{
    internal const string WorkflowDefinitionId = RepoGitPolicy.GitCommitPushId;
    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Git Commit Push";
}

/// <summary>
/// <c>repo-hygiene</c> (contract v1): <c>hygiene-check → propose → approve → apply → report</c>.
/// Proposes <c>.gitignore</c> additions and files to untrack, applies them after approval,
/// and never rewrites history.
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[]
{
    typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity),
})]
public class LegacyRepoHygieneWorkflow : LegacyRepoGitWorkflowBase
{
    internal const string WorkflowDefinitionId = RepoGitPolicy.RepoHygieneId;
    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Repo Hygiene";
}

/// <summary>Shared Elsa shell: a loop over one client step or one human approval, then report.</summary>
public abstract class LegacyRepoGitWorkflowBase : WorkflowBase
{
    /// <summary>Workflow output: the typed outcome string.</summary>
    public const string OutcomeOutput = "outcome";

    protected abstract string DefinitionId { get; }
    protected abstract string DisplayName { get; }

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = DisplayName;
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = DefinitionId == RepoGitPolicy.GitCommitPushId
            ? "Repo hygiene: stage → hygiene-check → approve → commit → push → report. A staged secret blocks the commit."
            : "Repo hygiene: hygiene-check → propose → approve → apply → report.";

        var state = builder.WithVariable<string>("RepoGitStateJson", string.Empty).Persisted();
        var receipt = builder.WithVariable<string>("LastReceiptJson", string.Empty).Persisted();
        var choice = builder.WithVariable<string>("ApprovalChoice", string.Empty).Persisted();
        var timedOut = builder.WithVariable<bool>("ApprovalTimedOut", false).Persisted();
        var workflowId = DefinitionId;

        var init = new Inline(ctx =>
        {
            var pushOnly = ctx.WorkflowInput.TryGetValue(RepoGitPolicy.TriggerInput, out var trigger)
                && trigger is RepoGitPolicy.AgentPushTrigger;
            var protocolVersion = ctx.WorkflowInput.TryGetValue(DesktopCycleWorkflowBase.InputProtocolVersion, out var pv)
                ? pv?.ToString()
                : BrainCellProtocolVersion.V2;
            state.Set(ctx, RepoGitPolicy.Serialize(RepoGitPolicy.Initial(workflowId, pushOnly, protocolVersion)));
            RunContextRules.RecordBound(ctx);
        })
        {
            Id = "InitRepoGit",
            Name = "Init",
        };

        var step = new WaitForDesktopStepActivity
        {
            Id = "RunClientStep",
            Name = "Run Client Step",
            StageId = new(ctx => RepoGitPolicy.Deserialize(state.Get(ctx)).Step),
            StepJson = new(ctx => RepoGitPolicy.StepJsonFor(RepoGitPolicy.Deserialize(state.Get(ctx)))),
            ReceiptJson = new(receipt),
        };

        var approve = new WaitForHumanResponseActivity
        {
            Id = "Approve",
            Name = "Approve",
            StageId = new(RepoGitPolicy.Approve),
            WaitKind = new("action_approval"),
            ActionKey = new(ctx => RepoGitPolicy.Deserialize(state.Get(ctx)).WorkflowId),
            Question = new(ctx => RepoGitPolicy.ApprovalQuestion(RepoGitPolicy.Deserialize(state.Get(ctx)))),
            OptionsJson = new(RepoGitPolicy.ApprovalOptionsJson),
            Choice = new(choice),
            TimedOut = new(timedOut),
        };

        var advance = new Inline(ctx =>
        {
            var s = RepoGitPolicy.Deserialize(state.Get(ctx));
            var r = s.Step == RepoGitPolicy.Approve
                ? new RepoGitReceipt(RepoGitPolicy.ApprovalOutcome(choice.Get(ctx), timedOut.Get(ctx)))
                : RepoGitPolicy.ReadReceipt(receipt.Get(ctx));
            state.Set(ctx, RepoGitPolicy.Serialize(RepoGitPolicy.Advance(s, r)));
        })
        {
            Id = "AdvanceRepoGit",
            Name = "Advance",
        };

        var loopBody = new Sequence
        {
            Id = "RepoGitStepBody",
            Activities =
            {
                new If(ctx => RepoGitPolicy.Deserialize(state.Get(ctx)).Step == RepoGitPolicy.Approve)
                {
                    Id = "IsApprovalStep",
                    Then = approve,
                    Else = step,
                },
                advance,
            },
        };

        var loop = new While(ctx => !RepoGitPolicy.Deserialize(state.Get(ctx)).IsTerminal, loopBody)
        {
            Id = "RepoGitLoop",
            Name = "Step Loop",
        };

        var report = new Inline(ctx =>
        {
            var s = RepoGitPolicy.Deserialize(state.Get(ctx));
            var runId = ctx.WorkflowExecutionContext.CorrelationId;
            ctx.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
                DesktopStepMailbox.Serialize(RepoGitPolicy.TerminalDirective(s));
            ctx.WorkflowExecutionContext.Output[OutcomeOutput] = s.Outcome!;
            TammaEventEmitter.Emit(ctx, ctx.Activity, null, new TammaEvent
            {
                EventType = RepoGitPolicy.EventType(s),
                Status = s.Outcome is RepoGitPolicy.GitOutcomes.Failed or RepoGitPolicy.GitOutcomes.BlockedSecret
                    or RepoGitPolicy.HygieneOutcomes.SecretTrackedRotate ? "error" : "success",
                Data = RepoGitPolicy.EventData(s, runId),
                Tags = new Dictionary<string, object?> { ["workflowId"] = s.WorkflowId, ["runId"] = runId },
            });
            DesktopEventLedger.Append(ctx, DesktopRunEventKinds.RunFinished, stageId: "report", outcome: s.Outcome);
        })
        {
            Id = "Report",
            Name = "Report",
        };

        builder.Root = new Sequence
        {
            Id = "RepoGitSequence",
            Activities = { init, loop, report },
        };
    }
}
