namespace Tamma.Activities.AgentDispatch.Models;

// ================================================================
// Epic 19 — Agent Dispatch shared types
//
// These models flow through the dispatch, monitor, collect, and executor activities.
//
// Kept in a single file so the contract surface is easy to grok.
// Records are used intentionally — these values are immutable once a
// pipeline step completes, and equality-by-value keeps tests simple.
// ================================================================

/// <summary>
/// Stable string keys used in events + diagnostics to identify the
/// execution mode. Kept as string constants so they survive JSON
/// (de)serialization unchanged across the ELSA workflow boundary.
/// </summary>
public static class ExecutionModeNames
{
    public const string GitHubActions = "github_actions";
    public const string UnsupportedInPool = "unsupported_in_pool";
}

/// <summary>
/// Input to <see cref="IAgentExecutor.ExecuteAsync"/>. Contains everything
/// an agent needs to know to perform its task on the target branch.
///
/// <para>Shared by the executor and the <c>ExecuteAgentActivity</c> ELSA wrapper.</para>
/// </summary>
public sealed record AgentExecutionRequest(
    string Repository,
    string BranchName,
    int IssueNumber,
    string IssueTitle,
    string Task,
    string PlanJson,
    string SessionId,
    string AgentProvider,
    string? AgentConfigJson,
    string? WorkflowFileName,
    int TimeoutMinutes,
    // Story 38-2 — the acting tenant, threaded from the activity's Elsa context so
    // the thin phase services can send X-Tenant-Id on the mediated agent-dispatch
    // calls (the API asserts tenant↔repo before minting the installation token).
    Guid? TenantId = null,
    // Story 40-3 — set only by the suspending WaitForAgentRunActivity: the bookmark it
    // suspends on, its workflow instance, and the raw tenant segment folded into the
    // name. The mediated dispatch persists them as the durable agent_run_waits row.
    string? BookmarkName = null,
    string? WorkflowInstanceId = null,
    string? BookmarkTenantId = null,
    // The ref whose copy of the runner workflow runs (null = BranchName). A review or a
    // security scan sets it to the PR's base branch: the branch under review is then only
    // data, and cannot supply the workflow or the scripts that judge it.
    string? WorkflowRef = null,
    // The agent role and action wires for this run (e.g. developer / implement-feature).
    // The API validates the pair against RolePhaseMap and puts the tenant's resolved
    // prompt in the run's plan. Both null ⇒ today's runner instructions.
    string? Role = null,
    string? Action = null)
{
    /// <summary>The ref the run is dispatched on: <see cref="WorkflowRef"/>, or the work branch.</summary>
    public string RunRef => string.IsNullOrWhiteSpace(WorkflowRef) ? BranchName : WorkflowRef!;
}

/// <summary>
/// Unified result returned by every <see cref="IAgentExecutor"/>
/// implementation. Story 19-5 AC-7 / story 19-4 AC-4.
///
/// <para>Designed as a drop-in replacement for the existing TDD activity
/// outputs so <c>SingleIssueCycleWorkflow</c> can consume it without
/// branching on mode.</para>
/// </summary>
public sealed record AgentExecutionResult(
    bool Success,
    int? PrNumber,
    string? PrUrl,
    string CommitSha,
    string[] FilesChanged,
    int CommitsCount,
    bool? ChecksPassed,
    int TokensUsed,
    int DurationSeconds,
    string? ErrorMessage,
    string? AgentLogSummary,
    string AgentProvider,
    string? AgentVersion,
    string ExecutionMode,
    string? ReviewDecision = null,
    string? ReviewSummary = null,
    string? ReviewCommentsJson = null,
    bool UnsupportedInPool = false,
    string? ErrorCode = null,
    // task=security-scan only: the scan report as JSON (SecurityScanReport), null when the
    // run produced none.
    string? SecurityScanJson = null,
    // The structured report the plan asked the agent to write (.tamma/report.json), as
    // JSON; null when the run produced none.
    string? ReportJson = null,
    // Why the agent stopped, for a failed run (AgentFailureKinds); null otherwise.
    string? FailureKind = null,
    // How long each runner phase took, in order; null when the runner did not report it.
    IReadOnlyList<AgentRunPhase>? Phases = null,
    // The model that did the work (result.json agent_model); null when not reported.
    string? AgentModel = null,
    // The tests the runner measured after red and after green; null when not reported.
    IReadOnlyList<AgentTestMeasurement>? Tests = null,
    // The runner's red and green checks; null when not reported.
    AgentTestCheck? TestCheck = null,
    // What the agent's job could not run, for want of Docker or sudo; null when nothing.
    IReadOnlyList<AgentUnavailable>? Unavailable = null,
    // Addresses the agent's job tried to reach and was not allowed to; null when none.
    IReadOnlyList<string>? RefusedAddresses = null,
    // Final acceptance's verify run: whether each exact string was shown at runtime; null when not reported.
    IReadOnlyList<AgentExactCheck>? ExactCheck = null,
    // True when CommitSha is the one the run's own result names; false when it is the live
    // branch head read in its place, or there is none.
    bool CommitShaFromResult = false)
{
    /// <summary>
    /// Factory for a failed result with minimal context (used when dispatch
    /// itself never succeeds or the GHA workflow_run concludes with
    /// non-success).
    /// </summary>
    public static AgentExecutionResult Failed(
        string errorMessage,
        string agentProvider,
        string executionMode) =>
        new(
            Success: false,
            PrNumber: null,
            PrUrl: null,
            CommitSha: string.Empty,
            FilesChanged: System.Array.Empty<string>(),
            CommitsCount: 0,
            ChecksPassed: null,
            TokensUsed: 0,
            DurationSeconds: 0,
            ErrorMessage: errorMessage,
            AgentLogSummary: null,
            AgentProvider: agentProvider,
            AgentVersion: null,
            ExecutionMode: executionMode);

    public static AgentExecutionResult UnsupportedInPoolResult(
        string agentProvider,
        string pool,
        string capability) =>
        new(
            Success: false,
            PrNumber: null,
            PrUrl: null,
            CommitSha: string.Empty,
            FilesChanged: System.Array.Empty<string>(),
            CommitsCount: 0,
            ChecksPassed: null,
            TokensUsed: 0,
            DurationSeconds: 0,
            ErrorMessage: $"CELL.UNSUPPORTED_IN_POOL: capability '{capability}' is not supported in pool '{pool}'.",
            AgentLogSummary: null,
            AgentProvider: agentProvider,
            AgentVersion: null,
            ExecutionMode: ExecutionModeNames.UnsupportedInPool,
            UnsupportedInPool: true,
            ErrorCode: "CELL.UNSUPPORTED_IN_POOL");
}

/// <summary>
/// Story 19-2 output — outcome of dispatching a workflow_dispatch event.
/// The GitHub API returns 204 with no body on success; we carry an
/// <c>DispatchedAt</c> timestamp so the monitoring phase can filter
/// out pre-existing runs on the same branch.
/// </summary>
public sealed record AgentDispatchResult(
    bool Success,
    string? WorkflowRunUrl,
    string? ErrorMessage,
    DateTime DispatchedAt,
    bool UnsupportedInPool = false,
    string? ErrorCode = null)
{
    public static AgentDispatchResult UnsupportedInPoolResult(string pool, string capability) =>
        new(
            Success: false,
            WorkflowRunUrl: null,
            ErrorMessage: $"CELL.UNSUPPORTED_IN_POOL: capability '{capability}' is not supported in pool '{pool}'.",
            DispatchedAt: DateTime.UtcNow,
            UnsupportedInPool: true,
            ErrorCode: "CELL.UNSUPPORTED_IN_POOL");
}

/// <summary>
/// Story 19-3 output — terminal state of the monitored workflow_run.
/// </summary>
public sealed record AgentMonitorResult(
    long WorkflowRunId,
    string Status,
    string Conclusion,
    string WorkflowRunUrl,
    int DurationSeconds,
    string ArtifactsUrl);

/// <summary>
/// Schema of the <c>.tamma/result.json</c> artifact produced by the
/// agent runner (story 19-1). Parsed by <c>CollectAgentResultsActivity</c>
/// and merged into <see cref="AgentExecutionResult"/>.
/// </summary>
public sealed record AgentResultArtifact(
    bool Success,
    string Task,
    int IssueNumber,
    string BranchName,
    string TammaSessionId,
    string[] FilesChanged,
    int? PrNumber,
    string CommitSha,
    string? ErrorMessage,
    string? AgentLogSummary,
    int TokensUsed,
    int DurationSeconds,
    string AgentProvider,
    string? AgentVersion,
    ReviewVerdict? Review = null,
    Tamma.Core.Security.SecurityScanReport? SecurityScan = null,
    // The structured report the plan asked for (.tamma/report.json), as JSON; null when none.
    string? Report = null,
    AgentHygieneReceipt? Hygiene = null,
    // Why the agent stopped (AgentFailureKinds), for a run whose agent failed; null otherwise.
    string? FailureKind = null,
    // How long each runner phase took (result.json phases); null when absent or unreadable.
    IReadOnlyList<AgentRunPhase>? Phases = null,
    // The model that did the work (result.json agent_model, runner 1.12.0+); null when unknown.
    string? AgentModel = null,
    // The tests the runner measured after red and after green (result.json tests, runner 1.14.0+).
    IReadOnlyList<AgentTestMeasurement>? Tests = null,
    // The runner's red and green checks (result.json test_check, runner 1.15.0+).
    AgentTestCheck? TestCheck = null,
    // What the agent's job could not run (result.json unavailable, runner 1.27.0+).
    IReadOnlyList<AgentUnavailable>? Unavailable = null,
    // Addresses the agent's job was not allowed to reach (result.json refused_addresses, runner 1.28.0+).
    IReadOnlyList<string>? RefusedAddresses = null);

/// <summary>
/// Something the agent's job could not run because it has no Docker and no sudo (result.json
/// <c>unavailable</c>, runner 1.27.0+): a test, the test command, or the agent's own words.
/// It counts as neither passed nor failed; the project's CI runs it.
/// </summary>
public sealed record AgentUnavailable(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("needs")] string Needs)
{
    public static readonly IReadOnlyList<string> Reasons = new[] { "docker", "sudo" };
}

/// <summary>
/// A review run's exact-string check (runner 1.16.0+): its own artifact
/// (<c>tamma-exact-check</c>), uploaded after the result because the check runs the branch's
/// code. <see cref="Ms"/> is how long the check took; null when not reported.
/// </summary>
public sealed record AgentExactCheckReport(IReadOnlyList<AgentExactCheck> Strings, long? Ms);

/// <summary>
/// One phase of a coding run's tests as the runner measured them (result.json <c>tests</c>,
/// runner 1.14.0+, port of tamma-desktop #553/#574). After red and after green the runner runs
/// the project's tests and reads the results from the test runner's own report
/// (<see cref="Source"/> <c>report</c>), or from its output lines as a recorded fallback
/// (<c>lines</c>); <c>none</c> means nothing could be read (<see cref="Reason"/> says why) and is
/// never a pass. The agent's code runs inside the
/// tests, so this is evidence, not a trusted verdict.
/// </summary>
public sealed record AgentTestMeasurement(
    [property: System.Text.Json.Serialization.JsonPropertyName("phase")] string Phase,
    [property: System.Text.Json.Serialization.JsonPropertyName("source")] string Source,
    [property: System.Text.Json.Serialization.JsonPropertyName("format")] string? Format,
    [property: System.Text.Json.Serialization.JsonPropertyName("exitCode")] int? ExitCode,
    [property: System.Text.Json.Serialization.JsonPropertyName("timedOut")] bool TimedOut,
    [property: System.Text.Json.Serialization.JsonPropertyName("passedCount")] int PassedCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("failedCount")] int FailedCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("skippedCount")] int SkippedCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("passed")] IReadOnlyList<string> Passed,
    [property: System.Text.Json.Serialization.JsonPropertyName("failed")] IReadOnlyList<string> Failed,
    [property: System.Text.Json.Serialization.JsonPropertyName("skipped")] IReadOnlyList<string> Skipped,
    [property: System.Text.Json.Serialization.JsonPropertyName("tail")] string Tail,
    // Why nothing was read, for Source "none" (NoneReasons); null otherwise. A "none" phase is never a pass.
    [property: System.Text.Json.Serialization.JsonPropertyName("reason")] string? Reason = null)
{
    public static readonly IReadOnlyList<string> Phases = new[] { "baseline", "red", "green" };
    public static readonly IReadOnlyList<string> NoneReasons = new[] { "no_test_command", "parser_unavailable", "parser_failed", "nothing_readable" };
    public static readonly IReadOnlyList<string> Sources = new[] { "report", "lines", "none" };
    public static readonly IReadOnlyList<string> Formats = new[] { "jest-json", "junit-xml", "trx", "go-json", "libtest-json", "lines" };

    /// <summary>Most names kept per list; the counts are not capped.</summary>
    public const int MaxNames = 100;

    /// <summary>Longest name kept.</summary>
    public const int MaxNameChars = 200;

    /// <summary>Longest output tail kept (the end of the output).</summary>
    public const int MaxTailChars = 2000;

    /// <summary>Most phases kept per run: red, baseline, a second red, green.</summary>
    public const int MaxPhases = 4;
}

/// <summary>
/// The runner's red and green checks (result.json <c>test_check</c>, runner 1.15.0+, port of
/// tamma-desktop #553/#574), from its own measurements compared with a baseline at the start
/// commit. Never from what the agent says.
/// </summary>
public sealed record AgentTestCheck(
    [property: System.Text.Json.Serialization.JsonPropertyName("red")] AgentRedCheck? Red,
    [property: System.Text.Json.Serialization.JsonPropertyName("green")] AgentGreenCheck? Green);

/// <summary>
/// Red's check. <see cref="Outcome"/>: <c>passed</c>; <c>refused</c> (<see cref="Reasons"/>:
/// <c>no_failing_test</c>, <c>broke_old_tests</c>, <c>already_passing</c>), after one more red
/// turn; or <c>unverified</c> (<c>not_measured</c>), which is never a pass.
/// <see cref="Environment"/> lists tests that fail at the baseline too: not red's fault.
/// <see cref="Guards"/> are new tests tagged <c>[guard]</c>, which may pass at red.
/// </summary>
public sealed record AgentRedCheck(
    [property: System.Text.Json.Serialization.JsonPropertyName("outcome")] string Outcome,
    [property: System.Text.Json.Serialization.JsonPropertyName("attempts")] int? Attempts,
    [property: System.Text.Json.Serialization.JsonPropertyName("reasons")] IReadOnlyList<string> Reasons,
    [property: System.Text.Json.Serialization.JsonPropertyName("newFailing")] IReadOnlyList<string> NewFailing,
    [property: System.Text.Json.Serialization.JsonPropertyName("broken")] IReadOnlyList<string> Broken,
    [property: System.Text.Json.Serialization.JsonPropertyName("environment")] IReadOnlyList<string> Environment,
    [property: System.Text.Json.Serialization.JsonPropertyName("alreadyPassing")] IReadOnlyList<string> AlreadyPassing,
    [property: System.Text.Json.Serialization.JsonPropertyName("guards")] IReadOnlyList<string> Guards)
{
    public static readonly IReadOnlyList<string> Outcomes = new[] { "passed", "refused", "unverified" };
    public static readonly IReadOnlyList<string> ReasonWords = new[] { "not_measured", "no_failing_test", "broke_old_tests", "already_passing" };
}

/// <summary>Green's check: every test red added must pass (<c>failed</c> names those that do not).</summary>
public sealed record AgentGreenCheck(
    [property: System.Text.Json.Serialization.JsonPropertyName("outcome")] string Outcome,
    [property: System.Text.Json.Serialization.JsonPropertyName("failing")] IReadOnlyList<string> Failing)
{
    public static readonly IReadOnlyList<string> Outcomes = new[] { "passed", "failed", "unverified" };
}

/// <summary>
/// Whether the runner showed one exact string at runtime (result.json <c>exact_check</c>, runner
/// 1.16.0+, port of tamma-desktop #574 round 5). In final acceptance's verify run the runner
/// changes one character of the string where the change added it, at three points, and runs the
/// project's tests: a test that passed before must fail each time. <see cref="Outcome"/>:
/// <c>proven</c>, <c>not_proven</c>, <c>no_literal</c>, <c>baseline_failing</c> or
/// <c>not_measured</c>. Holds the string's id (<c>ASK-2.1</c>), never the string.
/// </summary>
public sealed record AgentExactCheck(
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("outcome")] string Outcome,
    [property: System.Text.Json.Serialization.JsonPropertyName("places")] int Places,
    [property: System.Text.Json.Serialization.JsonPropertyName("capHit")] bool CapHit,
    [property: System.Text.Json.Serialization.JsonPropertyName("runs")] IReadOnlyList<AgentExactRun> Runs,
    // SHA-256 of the string (runner 1.17.0+), so a later verify run can find this verdict.
    [property: System.Text.Json.Serialization.JsonPropertyName("textSha256")] string? TextSha256 = null,
    // The changed files that hold the string, tests included, with their hashes (runner 1.17.0+).
    [property: System.Text.Json.Serialization.JsonPropertyName("files")] IReadOnlyList<AgentExactFile>? Files = null,
    // The last verdict was kept without a test run: the same change, and the files holding the string did not change.
    [property: System.Text.Json.Serialization.JsonPropertyName("reused")] bool Reused = false,
    // SHA-256 of the test command and the whole diff the string was checked on (runner 1.18.0+,
    // tamma-desktop #574 round 6). A verdict is kept only for the same change.
    [property: System.Text.Json.Serialization.JsonPropertyName("changeSha256")] string? ChangeSha256 = null,
    // The places changed were the expected value in the change's added test lines: the code
    // builds the string at run time, so it holds no literal of it (runner 1.24.0+, port of
    // tamma-desktop #627).
    [property: System.Text.Json.Serialization.JsonPropertyName("inTests")] bool InTests = false)
{
    public static readonly IReadOnlyList<string> Outcomes = new[] { "proven", "not_proven", "no_literal", "baseline_failing", "not_measured" };

    /// <summary>Most strings kept per run.</summary>
    public const int MaxEntries = 50;

    /// <summary>Most runs kept per string: three points at each of three places.</summary>
    public const int MaxRuns = 9;

    /// <summary>Most places tried per string.</summary>
    public const int MaxPlaces = 3;

    /// <summary>Most failing test names kept per run.</summary>
    public const int MaxNames = 20;

    /// <summary>Most files holding the string kept.</summary>
    public const int MaxFiles = 50;

    /// <summary>Longest file path kept.</summary>
    public const int MaxPathChars = 512;
}

/// <summary>A changed file that holds an exact string, and the SHA-256 of its bytes.</summary>
public sealed record AgentExactFile(
    [property: System.Text.Json.Serialization.JsonPropertyName("path")] string Path,
    [property: System.Text.Json.Serialization.JsonPropertyName("sha256")] string Sha256);

/// <summary>
/// One change and test run: <see cref="Place"/> (1–3), <see cref="Point"/> (<c>first</c>,
/// <c>last</c>, <c>inner</c>), whether a test that passed before failed (<see cref="Caught"/>),
/// those tests (capped, redacted) and how long the run took.
/// </summary>
public sealed record AgentExactRun(
    [property: System.Text.Json.Serialization.JsonPropertyName("place")] int Place,
    [property: System.Text.Json.Serialization.JsonPropertyName("point")] string? Point,
    [property: System.Text.Json.Serialization.JsonPropertyName("caught")] bool Caught,
    [property: System.Text.Json.Serialization.JsonPropertyName("failingCount")] int FailingCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("failing")] IReadOnlyList<string> Failing,
    [property: System.Text.Json.Serialization.JsonPropertyName("ms")] long Ms)
{
    public static readonly IReadOnlyList<string> Points = new[] { "first", "last", "inner" };
}

/// <summary>
/// One runner phase and how long it took (result.json <c>phases</c>, runner 1.11.0+). The
/// phases are <see cref="Names"/>, in that order; a skipped step has no entry. The agent runs
/// the tests inside <c>agent</c>.
/// </summary>
public sealed record AgentRunPhase(
    [property: System.Text.Json.Serialization.JsonPropertyName("phase")] string Phase,
    [property: System.Text.Json.Serialization.JsonPropertyName("ms")] long Ms)
{
    /// <summary>A review's exact-string check, timed after the result is collected.</summary>
    public const string Exact = "exact";

    public static readonly IReadOnlyList<string> Names = new[] { "setup", "prepare", "agent", "scan", "push", "collect", Exact };
}

/// <summary>
/// Why a runner's agent stopped (result.json <c>failure_kind</c>, port of tamma-desktop #539).
/// For the three provider limits the runner tries to commit the work so far as partial
/// (trailer <c>Tamma-Partial</c>) and push it. It may not have: nothing changed, the secret
/// check blocked it, the push failed, or the task never pushes partial work (a conflict
/// resolution). Read the branch, not this word, to know what was pushed.
/// </summary>
public static class AgentFailureKinds
{
    /// <summary>The provider's usage limit or credits are used up.</summary>
    public const string QuotaExhausted = "quota_exhausted";
    /// <summary>The provider's rate limit was hit.</summary>
    public const string RateLimited = "rate_limited";
    /// <summary>The model is not available to the key.</summary>
    public const string ModelUnavailable = "model_unavailable";
    /// <summary>The agent needed a program it could not install (<see cref="AgentDispatch.MissingTool"/>); nothing was pushed.</summary>
    public const string MissingTool = "missing_tool";
    /// <summary>The agent asked a question the Orchestrator sent to a person
    /// (<see cref="AgentDispatch.AgentQuestion"/>). Not a failure: the work so far is pushed
    /// as partial, and the task waits for the answer.</summary>
    public const string WaitingOnPerson = "waiting_on_person";
    /// <summary>Any other agent failure; nothing was pushed.</summary>
    public const string AgentFailed = "agent_failed";

    /// <summary>The known word, or null for anything else.</summary>
    public static string? Normalize(string? value) => value switch
    {
        QuotaExhausted or RateLimited or ModelUnavailable or MissingTool or WaitingOnPerson or AgentFailed => value,
        _ => null,
    };

    /// <summary>True for a provider limit: the runner tried to push the work so far as partial.</summary>
    public static bool IsProviderLimit(string? value) => value is QuotaExhausted or RateLimited or ModelUnavailable;
}

/// <summary>
/// The runner's secret-file check before it commits (tamma-desktop
/// <c>docs/spec/REPO-HYGIENE-CONTRACT.md</c>, workflow <c>git-commit-push</c>,
/// step <c>hygiene-check</c>). Counts only — the runner never reports paths.
/// </summary>
/// <param name="Outcome"><c>clean</c>, <c>secret-staged</c> or <c>failed</c>.</param>
/// <param name="WorkflowOutcome"><c>pushed</c>, <c>blocked-secret</c> or <c>failed</c>.</param>
/// <param name="SecretCount">How many staged files matched the secret list.</param>
public sealed record AgentHygieneReceipt(
    string WorkflowId,
    string StepId,
    string Outcome,
    string WorkflowOutcome,
    int SecretCount);

/// <summary>
/// The structured verdict of a <c>task=review</c> run (result.json <c>review</c>). Present
/// only when the read-only review ended with a valid decision; a review without it is a
/// failed run, never an approval.
/// </summary>
public sealed record ReviewVerdict(string Decision, string Summary, IReadOnlyList<ReviewVerdictComment> Comments)
{
    public const string Approve = "approve";
    public const string RequestChanges = "request_changes";
}

/// <summary>One reviewer comment in a <see cref="ReviewVerdict"/>.</summary>
public sealed record ReviewVerdictComment(string File, int? Line, string Comment, string Severity);
