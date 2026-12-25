using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// What a client may know of a flow version before it runs: whether it delivers changes, and its roles. A
/// catalog flow says it in its spec. A coded flow says it with the steps its own policy hands out.
/// </summary>
public sealed class BrainFlowFacts
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<BrainRole>> _roles;

    /// <summary>Everything that needs the file's JSON, read once. The pins of its children are not here: they come from the index.</summary>
    public BrainFlowFacts(BrainFlowFile file)
    {
        Spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        TargetInputs = BrainFlowSubflows.TargetInputsOf(file);
        RefusalFlows = BrainFlowValidator.RefusalFlowsOf(file);
        AsksUntilAnswered = BrainFlowValidator.AsksUntilAnswered(file);
        var coded = CodedStepsOf(file.FlowId, protocolVersion: null);
        DeliversChanges = (Spec is null && coded is null) || Spec?.Stages.Any(CatalogFlowPolicy.ReachesOutside) == true || coded?.Any(ReachesOutside) == true;
        _roles = new[] { BrainCellProtocolVersion.V1, BrainCellProtocolVersion.V2, BrainCellProtocolVersion.V3 }
            .ToDictionary(v => v, v => RolesOf(Spec, file.FlowId, v), StringComparer.Ordinal);
    }

    /// <summary>The spec a run uses; null for a coded flow. Shared between requests, so never changed.</summary>
    public CatalogFlowSpec? Spec { get; }

    /// <summary>Of the inputs a caller with a flow per target gives: the ones this flow declares.</summary>
    public List<string> TargetInputs { get; }

    /// <summary>The flows its <c>refusalRoutes</c> can start.</summary>
    public IReadOnlySet<string> RefusalFlows { get; }

    /// <summary>Requirements without a limit on question rounds: the client must say what settled an open point.</summary>
    public bool AsksUntilAnswered { get; }

    /// <summary>
    /// A stage of this version can change something outside the run's own worktree (a commit, a push, a pull
    /// request, a merge, a tracker or production change). True when nobody can say. The flows it starts are not looked at.
    /// </summary>
    public bool DeliversChanges { get; }

    /// <summary>Each role once, in stage order.</summary>
    public IReadOnlyList<BrainRole> RolesFor(string? protocolVersion) => _roles[BrainCellProtocolVersion.Normalize(protocolVersion)];

    private static IReadOnlyList<BrainRole> RolesOf(CatalogFlowSpec? spec, string flowId, string protocolVersion)
        => (spec is not null
                ? spec.Stages.Select(s => BrainCellFlowRegistry.TryParseCanonicalRole(s.Role, out var role) ? role : (BrainRole?)null).OfType<BrainRole>()
                : CodedStepsOf(flowId, protocolVersion)?.Select(s => s.Role) ?? Enumerable.Empty<BrainRole>())
            .Distinct().ToList();

    /// <summary>A step without a call has its action in its brief (the tracker steps of triage).</summary>
    private static bool ReachesOutside(InternalStep step) => step.ExactCalls.Count == 0 || step.ExactCalls.Any(call => call switch
    {
        ExactCall.ProviderTurn turn => CatalogFlowPolicy.ReachOutside(turn.AllowedTools),
        ExactCall.VerifyGate => false,
        ExactCall.GitAction git => CatalogCalls.Find(CatalogCalls.GitAction, git.ActionKey)?.Changes ?? true,
        _ => true,
    });

    /// <summary>
    /// The steps of a coded root, in stage order; null for any other flow. Left out: the steps that need a
    /// review that ran out of rounds or a deferred finding (settle, file_issue), which every one of these
    /// flows that has them also has a commit before.
    /// </summary>
    private static IReadOnlyList<InternalStep>? CodedStepsOf(string flowId, string? protocolVersion)
    {
        var issue = BrainCellWire.Serialize(new IssueContext { Title = "catalog" });
        switch (flowId)
        {
            case DesktopCyclePolicy.RootWorkflowId:
                var cycle = DesktopCyclePolicy.Initial(issue, isChild: false, protocolVersion: protocolVersion);
                return Steps(stage => DesktopCyclePolicy.StepFor(cycle with { Stage = stage }),
                    DesktopCyclePolicy.Plan, DesktopCyclePolicy.Implement, DesktopCyclePolicy.Verify, DesktopCyclePolicy.Repair, DesktopCyclePolicy.Sync,
                    DesktopCyclePolicy.Review, DesktopCyclePolicy.Accept, DesktopCyclePolicy.Push, DesktopCyclePolicy.OpenPr, DesktopCyclePolicy.Merge);
            case DesktopCodingPolicy.WorkflowId:
                var coding = DesktopCodingPolicy.Initial(issue, isChild: false, protocolVersion);
                return Steps(stage => DesktopCodingPolicy.StepFor(coding with { Stage = stage }),
                    DesktopCodingPolicy.Design, DesktopCodingPolicy.Red, DesktopCodingPolicy.Green, DesktopCodingPolicy.RedReview,
                    DesktopCodingPolicy.Refactor, DesktopCodingPolicy.Verify, DesktopCodingPolicy.SelfReview);
            case DesktopDebugPolicy.WorkflowId:
                var debug = DesktopDebugPolicy.Initial(protocolVersion: protocolVersion);
                return Steps(stage => DesktopDebugPolicy.StepFor(debug with { Stage = stage }),
                    DesktopDebugPolicy.Intake, DesktopDebugPolicy.Gather, DesktopDebugPolicy.Instrument, DesktopDebugPolicy.Reproduce,
                    DesktopDebugPolicy.Hypothesize, DesktopDebugPolicy.Experiment, DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicy.RootCauseReview,
                    DesktopDebugPolicy.Fix, DesktopDebugPolicy.Verify, DesktopDebugPolicy.Review);
            case DesktopRequirementsPolicy.WorkflowId:
                var requirements = DesktopRequirementsPolicy.Initial(protocolVersion: protocolVersion);
                return Steps(stage => DesktopRequirementsPolicy.StepFor(requirements with { Stage = stage }),
                    DesktopRequirementsPolicy.Assess, DesktopRequirementsPolicy.Ask, DesktopRequirementsPolicy.Incorporate, DesktopRequirementsPolicy.Write);
            case DesktopTriagePolicy.WorkflowId:
                var triage = DesktopTriagePolicy.Initial(issue, protocolVersion);
                InternalStep Triage(string stage) => DesktopTriagePolicy.StepFor(triage with { Stage = stage });
                return Steps(Triage, DesktopTriagePolicy.Mark, DesktopTriagePolicy.Context, DesktopTriagePolicy.Score, DesktopTriagePolicy.Ask,
                        DesktopTriagePolicy.Fold, DesktopTriagePolicy.Criteria, DesktopTriagePolicy.Draft)
                    .Concat(Enumerable.Range(0, DesktopTriagePolicy.PanelSeats)
                        .Select(i => DesktopTriagePolicy.StepFor(triage with { Stage = DesktopTriagePolicy.ReviewStage(i, triage.IsV3), ReviewIndex = i })))
                    .Append(Triage(DesktopTriagePolicy.Decompose))
                    .Concat(Enumerable.Range(0, DesktopTriagePolicy.SplitReviewSeats)
                        .Select(i => DesktopTriagePolicy.StepFor(triage with { Stage = DesktopTriagePolicy.SplitReviewStage(i), SplitReviewIndex = i })))
                    .Concat(Steps(Triage, DesktopTriagePolicy.SplitDecide, DesktopTriagePolicy.CreateChildren, DesktopTriagePolicy.WriteLabels, DesktopTriagePolicy.Unmark))
                    .ToList();
            case RepoGitPolicy.GitCommitPushId:
                return Repo(RepoGitPolicy.Stage, RepoGitPolicy.HygieneCheck, RepoGitPolicy.Commit, RepoGitPolicy.Push);
            case RepoGitPolicy.RepoHygieneId:
                return Repo(RepoGitPolicy.HygieneCheck, RepoGitPolicy.Propose, RepoGitPolicy.Apply);
            default:
                return null;
        }

        IReadOnlyList<InternalStep> Repo(params string[] steps)
            => Steps(step => RepoGitPolicy.StepFor(RepoGitPolicy.Initial(flowId, protocolVersion: protocolVersion) with { Step = step }), steps);

        static IReadOnlyList<InternalStep> Steps(Func<string, InternalStep> stepFor, params string[] stages) => stages.Select(stepFor).ToList();
    }
}
