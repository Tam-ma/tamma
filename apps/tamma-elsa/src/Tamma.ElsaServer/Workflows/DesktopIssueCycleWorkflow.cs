using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Wave 15A — the tamma-brain <b>cell</b> issue cycle (<c>DefinitionId = "desktop-issue-cycle"</c>)
/// driven step by step by a Desktop or SaaS client through the gateway's
/// <c>/internal/brain/v1/*</c> hop.
///
/// <para>Shape: <c>plan → implement → verify ⇄ repair → review → complete</c>. An issue
/// labelled <c>fanout</c> / <c>epic</c> / <c>fanout:N</c> fans the implement stage out to N
/// <see cref="DesktopSubtaskWorkflow"/> children and fans back in before verify. Revisions retry
/// a stage while its budget lasts; exhaustion escalates. The rules are
/// <see cref="DesktopCyclePolicy"/>; this class is the Elsa shell around them: a persisted
/// state variable, a <see cref="While"/> loop over ONE <see cref="WaitForDesktopStepActivity"/>
/// (the only suspend point), and a finish step that writes the terminal directive.</para>
///
/// <para>Started by <c>ElsaBrainCellBridgeService</c> with input <c>issueJson</c> (the wire
/// <c>IssueContext</c>) and the run's tenant / pool / versions as instance properties.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForDesktopStepActivity) })]
public class DesktopIssueCycleWorkflow : DesktopCycleWorkflowBase
{
    public const string WorkflowDefinitionId = DesktopCyclePolicy.RootWorkflowId;

    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Desktop Issue Cycle";
    protected override bool IsChild => false;
}

/// <summary>
/// Wave 15A — one fanned-out part of a <see cref="DesktopIssueCycleWorkflow"/>
/// (<c>DefinitionId = "desktop-subtask"</c>): <c>implement → verify ⇄ repair → complete</c>.
/// Child-only: the bridge starts it at fan-out and refuses it as a root workflow. Its
/// <c>brainOutcome</c> output (<c>completed</c> / <c>escalated</c> / <c>halted</c>) is what the
/// parent's fan-in is checked against.
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForDesktopStepActivity) })]
public class DesktopSubtaskWorkflow : DesktopCycleWorkflowBase
{
    public const string WorkflowDefinitionId = DesktopCyclePolicy.ChildWorkflowId;

    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Desktop Subtask";
    protected override bool IsChild => true;
}

/// <summary>The shared Elsa shell of the desktop cycle workflows.</summary>
public abstract class DesktopCycleWorkflowBase : WorkflowBase
{
    /// <summary>Workflow input: the wire <c>IssueContext</c> JSON.</summary>
    public const string InputIssueJson = "issueJson";

    protected abstract string DefinitionId { get; }
    protected abstract string DisplayName { get; }
    protected abstract bool IsChild { get; }

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = DisplayName;
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = IsChild
            ? "tamma-brain cell sub-workflow: implement → verify ⇄ repair → complete, one client step at a time"
            : "tamma-brain cell issue cycle: plan → implement (optional fan-out) → verify ⇄ repair → review → complete, one client step at a time";

        var cycle = builder.WithVariable<string>("CycleStateJson", string.Empty).Persisted();
        var outcome = builder.WithVariable<string>("LastOutcome", string.Empty).Persisted();
        var receipt = builder.WithVariable<string>("LastReceiptJson", string.Empty).Persisted();
        var childResults = builder.WithVariable<string>("LastChildResultsJson", string.Empty).Persisted();
        var isChild = IsChild;

        var init = new Inline(ctx =>
        {
            var issueJson = ctx.GetWorkflowInput<string>(InputIssueJson);
            cycle.Set(ctx, DesktopCyclePolicy.Serialize(DesktopCyclePolicy.Initial(issueJson, isChild)));
        })
        {
            Id = "InitCycle",
            Name = "Init Cycle",
        };

        var wait = new WaitForDesktopStepActivity
        {
            Id = "WaitForDesktopStep",
            Name = "Wait For Desktop Step",
            StageId = new(ctx => State(cycle.Get(ctx)).Stage),
            StepJson = new(ctx => DesktopCyclePolicy.StepJsonFor(State(cycle.Get(ctx)))),
            FanOutJson = new(ctx => DesktopCyclePolicy.FanOutJsonFor(State(cycle.Get(ctx)))),
            AwaitAll = new(true),
            Outcome = new(outcome),
            ReceiptJson = new(receipt),
            ChildResultsJson = new(childResults),
        };

        var advance = new Inline(ctx =>
        {
            var next = DesktopCyclePolicy.Advance(
                State(cycle.Get(ctx)), outcome.Get(ctx) ?? string.Empty, receipt.Get(ctx));
            cycle.Set(ctx, DesktopCyclePolicy.Serialize(next));
        })
        {
            Id = "AdvanceCycle",
            Name = "Advance Cycle",
        };

        var loop = new While(ctx => !State(cycle.Get(ctx)).IsTerminal,
            new Sequence { Id = "StepLoopBody", Activities = { wait, advance } })
        {
            Id = "StepLoop",
            Name = "Step Loop",
        };

        var finish = new Inline(ctx =>
        {
            var final = State(cycle.Get(ctx));
            ctx.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
                DesktopStepMailbox.Serialize(DesktopCyclePolicy.TerminalDirective(final));
            ctx.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = DesktopCyclePolicy.ChildOutcomeOf(final);
        })
        {
            Id = "FinishCycle",
            Name = "Finish Cycle",
        };

        builder.Root = new Sequence
        {
            Id = "DesktopCycleSequence",
            Activities = { init, loop, finish },
        };
    }

    private static DesktopCycleState State(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? throw new InvalidOperationException("Desktop cycle state is not initialised.")
            : DesktopCyclePolicy.Deserialize(json);
}
