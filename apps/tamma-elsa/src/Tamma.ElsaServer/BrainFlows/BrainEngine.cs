namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// The cell engine API version: what a Brain flow definition may rely on in this cell. It rises
/// when the activities a definition can name, the bridge protocol or the event shapes change.
/// Every definition file declares <c>requires.engine</c> (<c>"&gt;=N"</c>); a cell loads only the versions
/// it can run, and leaves runs pinned to newer ones untouched (the bridge answers 409 needs_newer_cell for them).
/// </summary>
public static class BrainEngine
{
    /// <summary>This cell's engine API version.</summary>
    public const int ApiVersion = 30;

    /// <summary>Bridge protocol versions this cell speaks (<c>/internal/brain/v1/*</c>).</summary>
    public static readonly IReadOnlyList<string> ProtocolVersions = new[]
    {
        BrainCell.BrainCellProtocolVersion.V1,
        BrainCell.BrainCellProtocolVersion.V2,
        BrainCell.BrainCellProtocolVersion.V3,
    };

    /// <summary>The engine version that first spoke each bridge protocol version. Engine 1 shipped with v1–v3.</summary>
    public static readonly IReadOnlyDictionary<string, int> ProtocolSince = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [BrainCell.BrainCellProtocolVersion.V1] = 1,
        [BrainCell.BrainCellProtocolVersion.V2] = 1,
        [BrainCell.BrainCellProtocolVersion.V3] = 1,
    };

    /// <summary>The bridge protocol versions a cell on <paramref name="engine"/> speaks.</summary>
    public static IReadOnlyList<string> ProtocolsFor(int engine)
        => ProtocolVersions.Where(p => (ProtocolSince.TryGetValue(p, out var since) ? since : 1) <= engine).ToList();

    public const string CodingInitTypeName = "Tamma.BrainCell.DesktopCodingInitActivity";
    public const string RequirementsInitTypeName = "Tamma.BrainCell.DesktopRequirementsInitActivity";

    /// <summary>
    /// The engine version that introduced an activity type, or one of its inputs
    /// (<c>Type</c> or <c>Type.InputName</c>). Anything not listed came with engine 1. Add an entry
    /// when a new activity or input lands, with the raised <see cref="ApiVersion"/>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, int> Introduced = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [BrainCell.CatalogFlowActivities.InitTypeName] = 2,
        [BrainCell.CatalogFlowActivities.PrepareTypeName] = 2,
        [BrainCell.CatalogFlowActivities.AdvanceTypeName] = 2,
        [BrainCell.CatalogFlowActivities.FinishTypeName] = 2,
        [CodingInitTypeName + ".refusalRoutes"] = 22,
        [RequirementsInitTypeName + ".untilAnswered"] = 25,
        [RequirementsInitTypeName + ".maxChangeRounds"] = 25,
    };

    /// <summary>The first engine that has flows in the form <c>blocks.v1</c>. They have no activity that would say it.</summary>
    public const int BlocksSince = 30;

    /// <summary>The <c>reads_stages</c> field of a catalog spec stage.</summary>
    public const string SpecReadsStages = "stages.reads_stages";

    /// <summary>The failure route of a catalog spec stage, and the mark on the stages it leads to.</summary>
    public const string SpecOnFail = "stages.on_fail";
    public const string SpecOnlyOnFail = "stages.only_on_fail";

    /// <summary>The routing fields of a catalog spec: named loops, outcomes, and each stage's results, routes, choices and end stages.</summary>
    public const string SpecLoops = "loops";
    public const string SpecOutcomes = "outcomes";
    public const string SpecResult = "stages.result";
    public const string SpecRoutes = "stages.routes";
    public const string SpecChoices = "stages.choices";
    public const string SpecFinally = "stages.finally";

    /// <summary>A catalog spec stage that runs another flow.</summary>
    public const string SpecSubFlow = "stages.sub_flow";

    /// <summary>A catalog spec stage whose step repeats once per target.</summary>
    public const string SpecForEach = "stages.for_each";

    /// <summary>Flow inputs, conditional stages, output contracts, hash locks, waits without a deadline and loops without a cap.</summary>
    public const string SpecInputs = "inputs";
    public const string SpecHashes = "hashes";
    public const string SpecLoopWithoutMax = "loops without max";
    public const string SpecWhen = "stages.when";
    public const string SpecOutput = "stages.output";
    public const string SpecHash = "stages.hash";
    public const string SpecBinds = "stages.binds";
    public const string SpecTimeout = "stages.timeout";
    public const string SpecAskTimeout = "stages.routes.ask.timeout";

    /// <summary>Calls without a model, text the client fills, and questions from a stage's local output.</summary>
    public const string SpecCall = "stages.call";
    public const string SpecAfter = "stages.after";
    public const string SpecBriefFill = "stages.brief.fill";
    public const string SpecQuestionFill = "stages.human_approval_question.fill";
    public const string SpecQuestionsFrom = "stages.questions_from";
    public const string SpecAskQuestionsFrom = "stages.routes.ask.questions_from";

    /// <summary>A review by several roles in one step, and the flow a finished run offers next.</summary>
    public const string SpecSeats = "stages.seats";
    public const string SpecPass = "stages.pass";
    public const string SpecNextFlow = "stages.routes.end.next_flow";

    /// <summary>A catalog spec stage that runs another flow once per target.</summary>
    public const string SpecForEachFlow = "stages.for_each with sub_flow";

    /// <summary>A call that files an issue.</summary>
    public const string SpecFileIssue = "tracker_action file_issue";

    /// <summary>The stored prompt a catalog spec stage works with.</summary>
    public const string SpecPrompt = "stages.prompt";

    /// <summary>The calls that work on a list from a stage's reply, and the worktree calls (<see cref="BrainCell.CatalogCalls"/>).</summary>
    public const string SpecDataCalls = "tracker_action data_calls";

    /// <summary>An ask the client's Orchestrator may answer.</summary>
    public const string SpecAskAnswers = "stages.routes.ask.answers";

    /// <summary>The call that publishes a release.</summary>
    public const string SpecReleasePublish = "tracker_action git.release.publish";

    /// <summary>A catalog spec stage whose model turn may only read.</summary>
    public const string SpecReadOnly = "stages.read_only";

    /// <summary>The calls that merge the run's pull request on the code host and wait for a pull request's checks.</summary>
    public const string SpecPrMerge = "git_action merge_pull_request";
    public const string SpecPrChecksWait = "tracker_action forge.pr.checks.wait";

    /// <summary>The call that takes a preview environment down.</summary>
    public const string SpecPreviewTeardown = "tracker_action preview.teardown";

    /// <summary>The call that runs a shared flow of the client. The catalog says for each of those flows since when it is there.</summary>
    public const string SpecLocalFlowRun = "tracker_action local_flow.run";

    /// <summary>How often a step may correct a result that does not match its <c>output</c>.</summary>
    public const string SpecRepairTurns = "stages.output.repair_turns";

    /// <summary>A <c>revise</c> route of a delivery that goes back to verification and review, and comes to the delivery again.</summary>
    public const string SpecReviseDelivery = "stages.routes.revise back from a delivery";

    /// <summary>The call that deletes local branches, as the Git action it is, and the calls on a pull request of the code host. Before, all were a <c>tracker_action</c>.</summary>
    public const string SpecBranchDeleteLocal = "git_action git.branch.delete.local";
    public const string SpecForgeAction = "forge_action";

    /// <summary>A person's choice that goes on, or finishes, while something found is still open.</summary>
    public const string SpecAcceptsOpenFindings = "stages.routes.accepts_open_findings";

    /// <summary>Where a commit stage goes when there was nothing to commit.</summary>
    public const string SpecNothingToDo = "stages.routes.nothing_to_do";

    /// <summary>Engine version introducing durable temporary-error retry with backoff and time limit for safe-to-repeat steps.</summary>
    public const int EngineTemporaryErrorRetry = 27;

    /// <summary>Flow- or stage-level pause schedule (seconds) for automatic retries of temporary errors.</summary>
    public const string SpecRetryBackoff = "retry_backoff_seconds";

    /// <summary>Flow- or stage-level wall-clock retry time limit (seconds, default max(1200, sum)) counted from first failure.</summary>
    public const string SpecRetryTimeLimit = "retry_time_limit_seconds";

    /// <summary>Stage-level opt-out (<c>false</c> only) forbidding automatic retries of temporary errors on that stage.</summary>
    public const string SpecSafeToRepeat = "stages.safe_to_repeat";

    /// <summary>
    /// The engine version that introduced a field of the declarative catalog spec. An older cell
    /// drops a field it does not know without saying so, so a definition must declare the engine.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, int> SpecFieldsIntroduced = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [SpecReadsStages] = 3,
        [SpecOnFail] = 4,
        [SpecOnlyOnFail] = 4,
        [SpecLoops] = 5,
        [SpecOutcomes] = 5,
        [SpecResult] = 5,
        [SpecRoutes] = 5,
        [SpecChoices] = 5,
        [SpecFinally] = 5,
        [SpecSubFlow] = 6,
        [SpecForEach] = 7,
        [SpecInputs] = 8,
        [SpecHashes] = 8,
        [SpecLoopWithoutMax] = 8,
        [SpecWhen] = 8,
        [SpecOutput] = 8,
        [SpecHash] = 8,
        [SpecBinds] = 8,
        [SpecTimeout] = 8,
        [SpecAskTimeout] = 8,
        [SpecCall] = 9,
        [SpecAfter] = 9,
        [SpecBriefFill] = 9,
        [SpecQuestionFill] = 9,
        [SpecQuestionsFrom] = 9,
        [SpecAskQuestionsFrom] = 9,
        [SpecSeats] = 10,
        [SpecPass] = 10,
        [SpecNextFlow] = 10,
        [SpecForEachFlow] = 11,
        [SpecFileIssue] = 12,
        [SpecPrompt] = 13,
        [SpecDataCalls] = 14,
        [SpecAskAnswers] = 15,
        [SpecReleasePublish] = 16,
        [SpecReadOnly] = 17,
        [SpecPrMerge] = 18,
        [SpecPrChecksWait] = 18,
        [SpecPreviewTeardown] = 18,
        [SpecLocalFlowRun] = 19,
        [SpecRepairTurns] = 20,
        [SpecReviseDelivery] = 20,
        [SpecBranchDeleteLocal] = 21,
        [SpecForgeAction] = 21,
        [SpecAcceptsOpenFindings] = 23,
        [SpecNothingToDo] = 24,
        // Engine 26 is claimed by PR #909; temporary-error retry fields land in engine 27.
        [SpecRetryBackoff] = EngineTemporaryErrorRetry,
        [SpecRetryTimeLimit] = EngineTemporaryErrorRetry,
        [SpecSafeToRepeat] = EngineTemporaryErrorRetry,
    };

    /// <summary>A push, pull request or merge of <c>desktop-issue-cycle</c> with <c>needs_revision</c> goes back to verify.</summary>
    public const string RuleUnverifiedDelivery = "desktop-issue-cycle unverified_change";

    /// <summary>The Desktop cycles carry what Tamma assumed and who gave each answer (<c>DesktopAssumptions</c>).</summary>
    public const string RuleAssumptions = "desktop cycles assumptions";

    /// <summary>An automatic answer picks only an option marked for the Orchestrator, with or without a deadline (<c>AutomaticAnswers</c>).</summary>
    public const string RuleMarkedAnswers = "automatic answers only for marked options";

    /// <summary>A test change that was refused twice is the person's to decide (<c>coding.red_change_repeat</c>).</summary>
    public const string RuleRedChangeRepeat = "desktop-coding red_change_repeat";

    /// <summary>Only a measured failure leads to debugging; a refusal has its own count and question.</summary>
    public const string RuleRefusals = "desktop-coding refusals are not debugged";

    /// <summary>A refusal can be disputed once, on what was measured (<c>refusalRoutes</c>), and <c>needs_debug</c> hands on the measured failure.</summary>
    public const string RuleRefusalDispute = "desktop-coding refusal_disputed";

    /// <summary>Two outcomes of a disputed refusal can start a flow (<c>refusal_flow</c>).</summary>
    public const string RuleRefusalFlows = "desktop-coding refusal_flow";

    /// <summary>The flow about a missing tool can end with the person's choice to install it (<c>install_requested</c>).</summary>
    public const string RuleInstallRequested = "desktop-coding install_requested";

    /// <summary>A tool an agent said can be used, and that is missing again, is the person's to decide (<c>refusal.flow_skipped</c>).</summary>
    public const string RuleVouchedTools = "desktop-coding tool_vouched_for";

    /// <summary>The person can want a change first at the approval of a commit, push, pull request or merge, and a subtask asks for its own (<c>ApprovalChanges</c>).</summary>
    public const string RuleApprovalChanges = "desktop cycles request_changes";

    /// <summary>A verify step announces <c>accepts_checks_absent</c> and accepts <c>checks_absent</c> for checks a project does not define.</summary>
    public const string RuleChecksAbsent = "verify checks_absent";

    /// <summary>
    /// The engine version that introduced a rule of a coded flow. No definition names it, so nothing checks it:
    /// a version of the flow that counts on the rule declares the engine.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, int> CodedRulesIntroduced = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [RuleUnverifiedDelivery] = 20,
        [RuleAssumptions] = 20,
        [RuleMarkedAnswers] = 20,
        [RuleRedChangeRepeat] = 21,
        [RuleRefusals] = 21,
        [RuleRefusalDispute] = 22,
        [RuleRefusalFlows] = 22,
        [RuleInstallRequested] = 23,
        [RuleVouchedTools] = 23,
        [RuleApprovalChanges] = 26,
        [RuleChecksAbsent] = 28,
    };

    /// <summary>The engine version a definition needs to use <paramref name="activityType"/> (and the input, when given).</summary>
    public static int Since(string activityType, string? inputName = null)
    {
        var since = Introduced.TryGetValue(activityType, out var t) ? t : 1;
        if (inputName is not null && Introduced.TryGetValue($"{activityType}.{inputName}", out var i))
            since = Math.Max(since, i);
        return since;
    }
}
