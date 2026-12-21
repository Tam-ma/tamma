using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.CodeIndex;
using Tamma.Activities.Debug;
using Tamma.Activities.Documents;
using Tamma.Activities.Security;
using Tamma.Activities.Debug.Models;
using Tamma.Api.Services.Agents;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using Endpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Debugging sub-workflow: systematic AI-driven debugging with 3 entry modes.
///
/// Modes:
///   - TddFailure: tests fail during GREEN phase -- focus on making tests pass
///   - RuntimeError: unexpected runtime errors -- broader investigation
///   - BugInvestigation: pre-implementation bug investigation -- TDD for bugs
///
/// Flow:
///   1. ReadInputs -> Initialize (start time, iteration, max iterations from config)
///   2. ClassifyDebugContext -> route by mode; emit DEBUG.SESSION.STARTED
///   3. FlowFork: parallel context gathering, durably bounded by a 15s timeout
///      (ContextCollectionTimeoutActivity / Debugging:ContextCollectionTimeoutSeconds)
///   4. Serialize collector outputs to string variables (partial on timeout)
///   5. AIDiagnosis (mediated call-LLM) -> ranked hypotheses; DEBUG.DIAGNOSIS.SUCCESS/FAILED
///   6. Debug loop (max N iterations, graph-enforced bound):
///      a. Select highest-confidence untried hypothesis; DEBUG.HYPOTHESIS.SELECTED
///      b. BugInvestigation: a runner run (tester / write-regression-test) commits a failing
///         regression test to the branch (skipped when the caller already committed one); CI
///         must FAIL on exactly that commit (AC7)
///      c. Apply the fix: a runner run (developer / implement-fix, task <c>fix</c>) on the
///         branch, which commits and pushes. The API workspace is never used. The run must
///         commit changed files and write a receipt with the senior-engineer checklist
///         (<see cref="DebugChecklist"/>); no commit, no files, no receipt, missing evidence,
///         masking or no regression test escalates with that reason
///      d. Run tests (testing-pipeline, no auto-fix) on the branch
///      e. Pass on exactly the fix commit -> RecordResolution -> done (DEBUG.RESOLVED.SUCCESS);
///         a pass on another commit escalates (ci-sha-mismatch)
///      f. Fail -> mark hypothesis outcome + FixAttempt -> RefineHypothesis -> loop
///   7. No repository/branch / no hypothesis / max iterations / invalid regression test / a
///      rejected fix -> CompileDebugReport -> serialize DebugResult -> escalate (DEBUG.ESCALATED)
///      with escalationReason and escalationDetail
///
/// Invoked as child workflow via DispatchWorkflow or standalone via ELSA REST API.
/// Callers (TddWithDebugRetry / CiWithDebugRetry / debug-by-environment / debug-without-data)
/// pass sessionId/storyId/debugContextMode/errorOutput/repositoryUrl/branchName/skillLevel and
/// (optionally) tenantId, issueNumber, conventions, and a regression test they already
/// committed (regressionTestFilesJson + regressionCommitSha).
/// </summary>
[ResumeBehavior(ResumeMode.Both, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class DebuggingWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Debugging";
        builder.DefinitionId = "debugging";
        builder.Version = WorkflowVersions.ComputedVersion;

        // ---- Workflow variables ----
        var sessionId = builder.WithVariable<Guid>().Persisted();
        var storyId = builder.WithVariable<string>().Persisted();
        var debugContextMode = builder.WithVariable<string>().Persisted();
        var errorOutput = builder.WithVariable<string>().Persisted();
        var relevantFiles = builder.WithVariable<string>().Persisted();
        var issueDescription = builder.WithVariable<string>().Persisted();
        var repositoryUrl = builder.WithVariable<string>().Persisted();
        var branchName = builder.WithVariable<string>().Persisted();
        var workspaceRoot = builder.WithVariable<string>().Persisted();
        var skillLevel = builder.WithVariable<int>().Persisted();
        // Named "TenantId" so MediatedLlmText.ResolveTenantId + the event drain resolve
        // the tenant scope from this ambient variable (SaaS prompts/conventions/creds).
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();

        // Typed result variables for collector activity outputs (bound via Output<T>)
        var collectErrorsResult = builder.WithVariable<ErrorMessages>().Persisted();
        var collectCodeResult = builder.WithVariable<RelevantCode>().Persisted();
        var collectGitResult = builder.WithVariable<GitHistoryContext>().Persisted();
        var collectTestsResult = builder.WithVariable<TestResultsContext>().Persisted();
        var collectReproResult = builder.WithVariable<ReproductionSteps>().Persisted();

        // Gathered context variables (string serializations consumed by AIDiagnosis)
        var errorMessages = builder.WithVariable<string>().Persisted();
        var relevantCode = builder.WithVariable<string>().Persisted();
        var gitHistory = builder.WithVariable<string>().Persisted();
        var testResults = builder.WithVariable<string>().Persisted();
        var reproductionSteps = builder.WithVariable<string>().Persisted();

        // Typed result variables for diagnosis/hypothesis activities
        var selectedHypothesisVar = builder.WithVariable<Hypothesis?>().Persisted();
        var refinedDiagnosisVar = builder.WithVariable<DiagnosisResult>().Persisted();

        // Story 39-15 (D4) — the debug-diagnosis lifecycle binding replaces AIDiagnosisActivity.
        var priorDiagnosisId = builder.WithVariable<string>("PriorDiagnosisId", "").Persisted();
        var diagnosisLifecycleResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var diagnosisDocumentId = builder.WithVariable<string>("DiagnosisDocumentId", "").Persisted();
        var diagnosisFailureReason = builder.WithVariable<string>("DiagnosisFailureReason", "").Persisted();
        var diagnosisProducedFlag = builder.WithVariable<bool>().Persisted();
        // 39-10 re-entry position (the child lifecycle owns the accept-gate bookmark).
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson = builder.WithVariable<string>().Persisted();

        // Diagnosis & loop variables
        var hypothesesJson = builder.WithVariable<string>().Persisted();
        var iterationContextJson = builder.WithVariable<string>().Persisted();
        var currentIteration = builder.WithVariable<int>().Persisted();
        var maxIterations = builder.WithVariable<int>().Persisted();
        var selectedHypothesisJson = builder.WithVariable<string>().Persisted();
        var debugStartTime = builder.WithVariable<string>().Persisted();
        var debugResultJson = builder.WithVariable<string>().Persisted();
        var allFilesModified = builder.WithVariable<string>().Persisted();
        var attemptsJson = builder.WithVariable<string>().Persisted();
        var regressionTestWritten = builder.WithVariable<bool>().Persisted();
        var contextGatherDone = builder.WithVariable<bool>().Persisted();
        var debugStatus = builder.WithVariable<string>().Persisted();
        var escalationReason = builder.WithVariable<string>().Persisted();
        var runTestsOutput = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var regressionRunOutput = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // The runner runs (regression test, fix) and what they left on the branch.
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var runKey = builder.WithVariable<string>("RunKey", "").Persisted();
        var regressionCommit = builder.WithVariable<string>("RegressionCommit", "").Persisted();
        var regressionFilesJson = builder.WithVariable<string>("RegressionFilesJson", "[]").Persisted();
        var regressionTestPath = builder.WithVariable<string>("RegressionTestPath", "").Persisted();
        var regRunOk = builder.WithVariable<bool>("RegressionRunOk", false).Persisted();
        var regRunCommit = builder.WithVariable<string>("RegressionRunCommit", "").Persisted();
        var regRunFiles = builder.WithVariable<string>("RegressionRunFiles", "").Persisted();
        var regRunReport = builder.WithVariable<string>("RegressionRunReport", "").Persisted();
        var fixRunOk = builder.WithVariable<bool>("FixRunOk", false).Persisted();
        var fixRunError = builder.WithVariable<string>("FixRunError", "").Persisted();
        var fixRunCommit = builder.WithVariable<string>("FixRunCommit", "").Persisted();
        var fixRunFiles = builder.WithVariable<string>("FixRunFiles", "").Persisted();
        var fixRunReport = builder.WithVariable<string>("FixRunReport", "").Persisted();
        var fixCommit = builder.WithVariable<string>("FixCommit", "").Persisted();
        var fixSummary = builder.WithVariable<string>("FixSummary", "").Persisted();
        var fixOutcome = builder.WithVariable<string>("FixOutcome", "").Persisted();
        var verification = builder.WithVariable<string>("Verification", "").Persisted();
        var escalationDetail = builder.WithVariable<string>("EscalationDetail", "").Persisted();
        var compileReportResultVar = builder.WithVariable<DebugReport>().Persisted();

        // ---- Activities ----

        // 0. Read workflow inputs into named variables (no auto-binding for anonymous vars).
        var readInputs = new SetVariable<string>(debugStartTime,
            ctx =>
            {
                var sid = ctx.GetInput<Guid>("sessionId");
                if (sid != Guid.Empty) sessionId.Set(ctx, sid);
                var story = ctx.GetInput<string>("storyId");
                if (!string.IsNullOrEmpty(story)) storyId.Set(ctx, story);
                var mode = ctx.GetInput<string>("debugContextMode");
                debugContextMode.Set(ctx, string.IsNullOrEmpty(mode) ? "RuntimeError" : mode);
                var err = ctx.GetInput<string>("errorOutput");
                if (!string.IsNullOrEmpty(err)) errorOutput.Set(ctx, err);
                var files = ctx.GetInput<string>("relevantFiles");
                if (!string.IsNullOrEmpty(files)) relevantFiles.Set(ctx, files);
                var issue = ctx.GetInput<string>("issueDescription");
                if (!string.IsNullOrEmpty(issue)) issueDescription.Set(ctx, issue);
                var repo = ctx.GetInput<string>("repositoryUrl");
                if (!string.IsNullOrEmpty(repo)) repositoryUrl.Set(ctx, repo);
                var branch = ctx.GetInput<string>("branchName");
                if (!string.IsNullOrEmpty(branch)) branchName.Set(ctx, branch);
                var wsRoot = ctx.GetInput<string>("workspaceRoot");
                if (!string.IsNullOrEmpty(wsRoot)) workspaceRoot.Set(ctx, wsRoot);
                var skill = ctx.GetInput<int>("skillLevel");
                if (skill > 0) skillLevel.Set(ctx, skill);
                var tenant = ctx.GetInput<string>("tenantId");
                if (!string.IsNullOrEmpty(tenant)) tenantId.Set(ctx, tenant);
                // 39-15 (D4) — the retry orchestrator threads the prior attempt's diagnosis id
                // so attempt N's Diagnosis supersedes N-1's (the technical note's time-travel).
                var prior = ctx.GetInput<string>("priorDiagnosisDocumentId");
                if (!string.IsNullOrEmpty(prior)) priorDiagnosisId.Set(ctx, prior);

                // The runner runs: the issue they belong to, the repo conventions, a key that
                // keeps their session ids unique, and a regression test the caller committed.
                issueNumber.Set(ctx, DebugFixRun.IssueNumberFrom(ctx.GetInput<int>("issueNumber"), story));
                var title = ctx.GetInput<string>("issueTitle");
                issueTitle.Set(ctx, string.IsNullOrWhiteSpace(title) ? story ?? "" : title);
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                runKey.Set(ctx, sid != Guid.Empty ? sid.ToString("N") : ctx.GetWorkflowExecutionContext().Id);
                var committedTests = DebugFixRun.ParseFiles(ctx.GetInput<string>("regressionTestFilesJson"));
                var committedSha = ctx.GetInput<string>("regressionCommitSha");
                if (committedTests.Count > 0 && !string.IsNullOrWhiteSpace(committedSha))
                {
                    regressionFilesJson.Set(ctx, JsonSerializer.Serialize(committedTests));
                    regressionCommit.Set(ctx, committedSha.Trim());
                }

                return DateTime.UtcNow.ToString("o");
            })
        { Id = "readInputs", Name = "Read Inputs & Init Start Time" };
        readInputs.SetDisplayText("Read Inputs & Init Start Time");

        // 39-10/39-15 (D8) — the generic re-entry gate (the accept-gate suspend lives inside
        // the dispatched debug-diagnosis child lifecycle, which this workflow awaits).
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => DebugDiagnosisWorkflow.DeriveIssueId(sessionId.Get(ctx).ToString(), storyId.Get(ctx))),
            DocumentType = new("diagnosis"),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => DebugDiagnosisWorkflow.DeriveIssueId(sessionId.Get(ctx).ToString(), storyId.Get(ctx))),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var initIteration = new SetVariable<int>(currentIteration, _ => 1)
        { Id = "initIteration", Name = "Initialize Iteration" };
        initIteration.SetDisplayText("Initialize Iteration");

        // #13 (cheap): MaxIterations from Debugging:MaxIterations config (default 5).
        var initMaxIterations = new SetVariable<int>(maxIterations,
            ctx =>
            {
                var cfg = ctx.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                var raw = cfg["Debugging:MaxIterations"];
                return int.TryParse(raw, out var n) && n > 0 ? n : 5;
            })
        { Id = "initMaxIterations", Name = "Initialize Max Iterations" };
        initMaxIterations.SetDisplayText("Initialize Max Iterations");

        var initFilesModified = new SetVariable<string>(allFilesModified, _ => "[]")
        { Id = "initFilesModified", Name = "Initialize Files Modified" };
        initFilesModified.SetDisplayText("Initialize Files Modified");

        var initAttempts = new SetVariable<string>(attemptsJson, _ => "[]")
        { Id = "initAttempts", Name = "Initialize Attempts" };
        initAttempts.SetDisplayText("Initialize Attempts");

        var initRegressionTest = new SetVariable<bool>(regressionTestWritten, _ => false)
        { Id = "initRegressionTest", Name = "Initialize Regression Test Flag" };
        initRegressionTest.SetDisplayText("Initialize Regression Test Flag");

        var initContextDone = new SetVariable<bool>(contextGatherDone, _ => false)
        { Id = "initContextDone", Name = "Initialize Context Gather Flag" };
        initContextDone.SetDisplayText("Initialize Context Gather Flag");

        var initIterationContext = new SetVariable<string>(iterationContextJson,
            _ => "{\"currentIteration\":0,\"hypotheses\":[],\"previousAttempts\":[]}")
        { Id = "initIterationContext", Name = "Initialize Iteration Context" };
        initIterationContext.SetDisplayText("Initialize Iteration Context");

        // 2. Classify debug context
        var classify = new ClassifyDebugContextActivity
        {
            Id = "classifyContext",
            Name = "Classify Debug Context",
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            SessionId = new Input<Guid>(ctx => sessionId.Get(ctx))
        };
        classify.SetDisplayText("Classify Debug Context");

        // 3. Context-specific emphasis logging (one per branch, all converge)
        var tddEmphasis = new WriteLine("Debug mode: TDD Failure -- emphasizing test output and implementation code")
        { Id = "tddEmphasis", Name = "TDD Emphasis" };
        tddEmphasis.SetDisplayText("TDD Emphasis");

        var runtimeEmphasis = new WriteLine("Debug mode: Runtime Error -- emphasizing stack traces and recent changes")
        { Id = "runtimeEmphasis", Name = "Runtime Emphasis" };
        runtimeEmphasis.SetDisplayText("Runtime Emphasis");

        var bugEmphasis = new WriteLine("Debug mode: Bug Investigation -- emphasizing issue description and reproduction steps")
        { Id = "bugEmphasis", Name = "Bug Emphasis" };
        bugEmphasis.SetDisplayText("Bug Emphasis");

        // #8: DEBUG.SESSION.STARTED (after classify)
        var emitSessionStarted = new EmitDebugEventActivity
        {
            Id = "emitSessionStarted", Name = "Emit DEBUG.SESSION.STARTED",
            EventType = new Input<string>(_ => DebugEvents.SessionStarted),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
        };
        emitSessionStarted.SetDisplayText("Emit DEBUG.SESSION.STARTED");

        // 4. Parallel context gathering activities -- Result output wired to typed variables
        var collectErrors = new CollectErrorMessagesActivity
        {
            Id = "collectErrors",
            Name = "Collect Error Messages",
            ErrorOutput = new Input<string>(ctx => errorOutput.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            RepositoryUrl = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            Result = new Output<ErrorMessages>(collectErrorsResult)
        };
        collectErrors.SetDisplayText("Collect Error Messages");

        var collectCode = new CollectRelevantCodeActivity
        {
            Id = "collectCode",
            Name = "Collect Relevant Code",
            RelevantFiles = new Input<List<string>?>(ctx =>
            {
                var files = relevantFiles.Get(ctx);
                if (string.IsNullOrEmpty(files)) return null;
                try { return JsonSerializer.Deserialize<List<string>>(files); }
                catch { return new List<string> { files }; }
            }),
            RepositoryUrl = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            WorkspaceRoot = new Input<string?>(ctx => workspaceRoot.Get(ctx)),
            Result = new Output<RelevantCode>(collectCodeResult)
        };
        collectCode.SetDisplayText("Collect Relevant Code");

        var collectGit = new CollectGitHistoryActivity
        {
            Id = "collectGit",
            Name = "Collect Git History",
            RepositoryUrl = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            WorkspaceRoot = new Input<string?>(ctx => workspaceRoot.Get(ctx)),
            RelevantFiles = new Input<List<string>?>(ctx =>
            {
                var files = relevantFiles.Get(ctx);
                if (string.IsNullOrEmpty(files)) return null;
                try { return JsonSerializer.Deserialize<List<string>>(files); }
                catch { return new List<string> { files }; }
            }),
            Result = new Output<GitHistoryContext>(collectGitResult)
        };
        collectGit.SetDisplayText("Collect Git History");

        var collectTests = new CollectTestResultsActivity
        {
            Id = "collectTests",
            Name = "Collect Test Results",
            RepositoryUrl = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            ErrorOutput = new Input<string>(ctx => errorOutput.Get(ctx) ?? ""),
            Result = new Output<TestResultsContext>(collectTestsResult)
        };
        collectTests.SetDisplayText("Collect Test Results");

        var collectRepro = new CollectReproductionStepsActivity
        {
            Id = "collectRepro",
            Name = "Collect Reproduction Steps",
            IssueDescription = new Input<string>(ctx => issueDescription.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? "RuntimeError"),
            Result = new Output<ReproductionSteps>(collectReproResult)
        };
        collectRepro.SetDisplayText("Collect Reproduction Steps");

        // 5. FlowFork for parallel context gathering (5 collectors + 1 durable timeout guard)
        var fork = new FlowFork
        {
            Id = "contextFork",
            Name = "Context Fork",
            Branches = new Input<ICollection<string>>(new List<string>
            {
                "CollectErrors",
                "CollectCode",
                "CollectGit",
                "CollectTests",
                "CollectRepro",
                "Timeout"
            })
        };
        fork.SetDisplayText("Context Fork");

        // #11 AC4: durable 15s context-collection timeout racing the collectors.
        var contextTimeout = new ContextCollectionTimeoutActivity
        {
            Id = "contextTimeout",
            Name = "Context Collection Timeout",
            SessionId = new Input<string>(ctx => sessionId.Get(ctx).ToString())
        };
        contextTimeout.SetDisplayText("Context Collection Timeout");

        // 6. FlowJoin -- waits for all 5 collectors (the timeout branch resumes separately).
        var join = new FlowJoin
        {
            Id = "contextJoin",
            Name = "Context Join",
            Mode = new Input<FlowJoinMode>(FlowJoinMode.WaitAll)
        };
        join.SetDisplayText("Context Join");

        // #11: guard so the FIRST of (join-completed / timeout-fired) proceeds to
        // serialization and the second is short-circuited.
        var contextGatherGate = new FlowDecision(ctx =>
        {
            // True == first to arrive (proceed); set the flag so the loser short-circuits.
            if (contextGatherDone.Get(ctx)) return false;
            contextGatherDone.Set(ctx, true);
            return true;
        })
        { Id = "contextGatherGate", Name = "Context Gathered First?" };
        contextGatherGate.SetDisplayText("Context Gathered First?");

        var contextGateSink = new WriteLine("Context already gathered -- short-circuiting the slower context branch")
        { Id = "contextGateSink", Name = "Context Gate Sink" };
        contextGateSink.SetDisplayText("Context Gate Sink");

        var joinLog = new WriteLine("Debug context gathered -- proceeding to serialization")
        { Id = "joinLog", Name = "Join Log" };
        joinLog.SetDisplayText("Join Log");

        // 6a. Serialize typed collector outputs to string variables for AIDiagnosis
        // (a collector that timed out / errored leaves its var null -> serialized as "").
        var serializeErrors = new SetVariable<string>(errorMessages,
            ctx =>
            {
                var result = collectErrorsResult.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "";
            })
        { Id = "serializeErrors", Name = "Serialize Error Messages" };
        serializeErrors.SetDisplayText("Serialize Error Messages");

        var serializeCode = new SetVariable<string>(relevantCode,
            ctx =>
            {
                var result = collectCodeResult.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "";
            })
        { Id = "serializeCode", Name = "Serialize Relevant Code" };
        serializeCode.SetDisplayText("Serialize Relevant Code");

        var serializeGit = new SetVariable<string>(gitHistory,
            ctx =>
            {
                var result = collectGitResult.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "";
            })
        { Id = "serializeGit", Name = "Serialize Git History" };
        serializeGit.SetDisplayText("Serialize Git History");

        var serializeTests = new SetVariable<string>(testResults,
            ctx =>
            {
                var result = collectTestsResult.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "";
            })
        { Id = "serializeTests", Name = "Serialize Test Results" };
        serializeTests.SetDisplayText("Serialize Test Results");

        var serializeRepro = new SetVariable<string>(reproductionSteps,
            ctx =>
            {
                var result = collectReproResult.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "";
            })
        { Id = "serializeRepro", Name = "Serialize Reproduction Steps" };
        serializeRepro.SetDisplayText("Serialize Reproduction Steps");

        // 7. Diagnosis via the debug-diagnosis lifecycle binding (Story 39-15 D4) — replaces the
        // retired AIDiagnosisActivity's hand-built prompt + direct mediated call. Production now
        // rides the (senior_developer, debug-rootcause) registry cell through the generic lifecycle.
        var dispatchDiagnosis = new DispatchWorkflow
        {
            Id = "dispatchDiagnosis",
            Name = "Dispatch Debug Diagnosis",
            WorkflowDefinitionId = new(DebugDiagnosisWorkflow.DebugDiagnosisDefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(ctx).ToString(),
                ["storyId"] = storyId.Get(ctx) ?? "",
                ["mode"] = debugContextMode.Get(ctx) ?? "RuntimeError",
                ["errorContext"] = errorMessages.Get(ctx) ?? "",
                ["codeContext"] = relevantCode.Get(ctx) ?? "",
                ["gitContext"] = gitHistory.Get(ctx) ?? "",
                ["testContext"] = testResults.Get(ctx) ?? "",
                ["reproductionContext"] = reproductionSteps.Get(ctx) ?? "",
                ["previousContext"] = iterationContextJson.Get(ctx) ?? "",
                ["supersedesDocumentId"] = priorDiagnosisId.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // The diagnosis reads the failing code; its producer's read tool needs the repository.
                ["repository"] = repositoryUrl.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(diagnosisLifecycleResult)
        };
        dispatchDiagnosis.SetDisplayText("Dispatch Debug Diagnosis");

        // 7a. Read the typed diagnosis exit -> hypothesesJson (the legacy Hypothesis[] the loop
        // slices), diagnosisDocumentId, produced flag, failure reason. Fail-closed via the shared
        // binding helper: an unreadable/non-accepted exit yields "[]" and a FAILED routing.
        var readDiagnosisExit = new SetVariable<string>(hypothesesJson,
            ctx =>
            {
                var result = diagnosisLifecycleResult.Get(ctx);
                var legacy = LifecycleBindingHelper.ReadString(result ?? new Dictionary<string, object>(), "hypothesesJson") ?? "[]";
                var accepted = string.Equals(
                    LifecycleBindingHelper.ReadString(result ?? new Dictionary<string, object>(), "accepted"),
                    "True", StringComparison.OrdinalIgnoreCase);
                var docId = LifecycleBindingHelper.ReadString(result ?? new Dictionary<string, object>(), "diagnosisDocumentId") ?? "";
                var reason = LifecycleBindingHelper.ReadString(result ?? new Dictionary<string, object>(), "failureReason") ?? "";

                var produced = accepted && DiagnosisBindingHelper.HasUsableHypotheses(legacy);
                diagnosisProducedFlag.Set(ctx, produced);
                diagnosisDocumentId.Set(ctx, docId);
                diagnosisFailureReason.Set(ctx, string.IsNullOrEmpty(reason) ? DebugEvents.ReasonNoHypothesis : reason);
                return produced ? legacy : "[]";
            })
        { Id = "readDiagnosisExit", Name = "Read Diagnosis Exit" };
        readDiagnosisExit.SetDisplayText("Read Diagnosis Exit");

        // #8: DEBUG.DIAGNOSIS.SUCCESS / .FAILED (failed == diagnosis lifecycle did not accept a
        // usable Diagnosis). The typed produced flag replaces the old DiagnosisResult gate.
        var diagnosisProduced = new FlowDecision(ctx => diagnosisProducedFlag.Get(ctx))
        { Id = "diagnosisProduced", Name = "Diagnosis Produced?" };
        diagnosisProduced.SetDisplayText("Diagnosis Produced?");

        var emitDiagnosisSuccess = new EmitDebugEventActivity
        {
            Id = "emitDiagnosisSuccess", Name = "Emit DEBUG.DIAGNOSIS.SUCCESS",
            EventType = new Input<string>(_ => DebugEvents.DiagnosisSuccess),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
        };
        emitDiagnosisSuccess.SetDisplayText("Emit DEBUG.DIAGNOSIS.SUCCESS");

        var emitDiagnosisFailed = new EmitDebugEventActivity
        {
            Id = "emitDiagnosisFailed", Name = "Emit DEBUG.DIAGNOSIS.FAILED",
            EventType = new Input<string>(_ => DebugEvents.DiagnosisFailed),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            // Carry the diagnosis's own failure reason (e.g. diagnosis-parse-failure)
            // into the event data; genuinely-empty hypotheses keep the legacy reason.
            Reason = new Input<string?>(ctx => diagnosisFailureReason.Get(ctx)),
        };
        emitDiagnosisFailed.SetDisplayText("Emit DEBUG.DIAGNOSIS.FAILED");

        // 8. Select hypothesis -- outputs typed Hypothesis?, wired to selectedHypothesisVar
        var selectHypothesis = new SelectHypothesisActivity
        {
            Id = "selectHypothesis",
            Name = "Select Hypothesis",
            HypothesesJson = new Input<string>(ctx => hypothesesJson.Get(ctx) ?? "[]"),
            CurrentIteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Result = new Output<Hypothesis?>(selectedHypothesisVar)
        };
        selectHypothesis.SetDisplayText("Select Hypothesis");

        // 8a. Serialize selected hypothesis to selectedHypothesisJson string variable
        var serializeSelectedHypothesis = new SetVariable<string>(selectedHypothesisJson,
            ctx =>
            {
                var result = selectedHypothesisVar.Get(ctx);
                return result != null ? JsonSerializer.Serialize(result) : "null";
            })
        { Id = "serializeSelectedHypothesis", Name = "Serialize Selected Hypothesis" };
        serializeSelectedHypothesis.SetDisplayText("Serialize Selected Hypothesis");

        // 9. Check if hypothesis was selected (not null/exhausted)
        var hasHypothesis = new FlowDecision(ctx =>
        {
            var json = selectedHypothesisJson.Get(ctx);
            return !string.IsNullOrEmpty(json) && json != "null";
        })
        { Id = "hasHypothesis", Name = "Has Hypothesis?" };
        hasHypothesis.SetDisplayText("Has Hypothesis?");

        // #8: DEBUG.HYPOTHESIS.SELECTED
        var emitHypothesisSelected = new EmitDebugEventActivity
        {
            Id = "emitHypothesisSelected", Name = "Emit DEBUG.HYPOTHESIS.SELECTED",
            EventType = new Input<string>(_ => DebugEvents.HypothesisSelected),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Hypothesis = new Input<string?>(ctx => DescribeHypothesis(selectedHypothesisVar.Get(ctx))),
        };
        emitHypothesisSelected.SetDisplayText("Emit DEBUG.HYPOTHESIS.SELECTED");

        // Escalation reasons: the code goes to escalationReason, the plain-English detail to
        // escalationDetail; both reach the caller.
        SetVariable<string> SetReason(string id, string name, Func<ExpressionExecutionContext, string> reason,
            Func<ExpressionExecutionContext, string>? detail = null)
        {
            var a = new SetVariable<string>(escalationReason, ctx =>
            {
                var r = reason(ctx);
                escalationDetail.Set(ctx, detail?.Invoke(ctx) ?? DebugFixRun.DetailFor(r));
                return r;
            })
            { Id = id, Name = name };
            a.SetDisplayText(name);
            return a;
        }

        // 1a. A fix is committed to the branch by a runner run, so without a repository and a
        // branch there is nothing to fix on: escalate at once.
        var hasRepoBranch = new FlowDecision(ctx =>
            !string.IsNullOrWhiteSpace(repositoryUrl.Get(ctx)) && !string.IsNullOrWhiteSpace(branchName.Get(ctx)))
        { Id = "hasRepoBranch", Name = "Repository And Branch Given?" };
        hasRepoBranch.SetDisplayText("Repository And Branch Given?");
        var setNoBranchReason = SetReason("setNoBranchReason", "Set No-Branch Reason", _ => DebugFixRun.Reason.NoBranch);

        // 10. BugInvestigation guard: a committed, failing regression test before any fix.
        var isBugMode = new FlowDecision(ctx =>
            debugContextMode.Get(ctx) == "BugInvestigation" && !regressionTestWritten.Get(ctx))
        { Id = "isBugMode", Name = "Is Bug Mode?" };
        isBugMode.SetDisplayText("Is Bug Mode?");

        // The caller (debug-by-environment / debug-without-data) already committed one.
        var hasCommittedRepro = new FlowDecision(ctx =>
            !string.IsNullOrWhiteSpace(regressionCommit.Get(ctx))
            && DebugFixRun.ParseFiles(regressionFilesJson.Get(ctx)).Count > 0)
        { Id = "hasCommittedRepro", Name = "Regression Test Already Committed?" };
        hasCommittedRepro.SetDisplayText("Regression Test Already Committed?");

        // The regression test is written in the customer's runner on the branch, which commits it.
        var writeRegressionTest = new WaitForAgentRunActivity
        {
            Id = "writeRegressionTest",
            Name = "Write Regression Test (agent run)",
            Repository = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx) ?? ""),
            Task = new Input<string>(DebugFixRun.RegressionTask),
            Role = new Input<string?>(AgentRole.Tester.ToWire()),
            Action = new Input<string?>(AgentAction.WriteRegressionTest.ToWire()),
            PlanJson = new Input<string>(ctx => DebugFixRun.RegressionPlanJson(
                DefectText(issueDescription.Get(ctx), errorOutput.Get(ctx)),
                DescribeHypothesis(selectedHypothesisVar.Get(ctx)),
                errorMessages.Get(ctx), currentIteration.Get(ctx))),
            SessionId = new Input<string>(ctx => $"dbg-{runKey.Get(ctx)}-regression"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(regRunOk),
            CommitSha = new Output<string>(regRunCommit),
            FilesChangedJson = new Output<string>(regRunFiles),
            ReportJson = new Output<string?>(regRunReport),
        };
        writeRegressionTest.SetDisplayText("Write Regression Test (agent run)");

        // Read what the run committed: only a reproduced, committed test counts.
        var captureRegressionFile = new SetVariable<string>(regressionCommit, ctx =>
        {
            var v = DebugFixRun.EvaluateRegression(regRunOk.Get(ctx), regRunCommit.Get(ctx), regRunFiles.Get(ctx), regRunReport.Get(ctx));
            if (v.Committed)
            {
                regressionFilesJson.Set(ctx, JsonSerializer.Serialize(v.TestFiles));
                allFilesModified.Set(ctx, MergeFiles(allFilesModified.Get(ctx), v.TestFiles.ToList()));
            }
            regRunReport.Set(ctx, "");
            return v.CommitSha;
        })
        { Id = "captureRegressionFile", Name = "Read Regression Test Run" };
        captureRegressionFile.SetDisplayText("Read Regression Test Run");

        var regressionCommitted = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(regressionCommit.Get(ctx)))
        { Id = "regressionCommitted", Name = "Regression Test Committed?" };
        regressionCommitted.SetDisplayText("Regression Test Committed?");

        var setRegressionNotCommittedReason = SetReason("setRegressionNotCommittedReason",
            "Set Regression-Not-Committed Reason", _ => DebugFixRun.Reason.RegressionNotCommitted);

        // #4 AC7: run CI on the regression commit and REQUIRE it to FAIL before fixing. No
        // auto-fix inside the pipeline (maxRetries 1): the fix is this workflow's job.
        var runRegressionTest = new DispatchWorkflow
        {
            Id = "runRegressionTest",
            Name = "Run Regression Test",
            WorkflowDefinitionId = new("testing-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(ctx),
                ["Repository"] = repositoryUrl.Get(ctx) ?? "",
                ["Branch"] = branchName.Get(ctx) ?? "",
                ["SkillLevel"] = skillLevel.Get(ctx),
                ["maxRetries"] = 1,
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(regressionRunOutput)
        };
        runRegressionTest.SetDisplayText("Run Regression Test");

        // AC7 guard: the regression test must FAIL (reproduce the bug) on the regression commit.
        // honor Debugging:BugInvestigation:RequireRegressionTest (default true).
        var regressionFailsAsExpected = new FlowDecision(ctx =>
        {
            var cfg = ctx.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            var requireRaw = cfg["Debugging:BugInvestigation:RequireRegressionTest"];
            var require = !bool.TryParse(requireRaw, out var r) || r; // default true
            if (!require) return true; // guard disabled -> proceed to fix

            return RegressionReproducedOn(regressionRunOutput.Get(ctx), regressionCommit.Get(ctx));
        })
        { Id = "regressionFailsAsExpected", Name = "Regression Fails As Expected?" };
        regressionFailsAsExpected.SetDisplayText("Regression Fails As Expected?");

        var markRegressionTestWritten = new SetVariable<bool>(regressionTestWritten, _ => true)
        { Id = "markRegressionTestWritten", Name = "Mark Regression Test Written" };
        markRegressionTestWritten.SetDisplayText("Mark Regression Test Written");

        // AC7: regression test PASSED (did not reproduce the bug) -> abort/escalate.
        var setRegressionInvalidReason = SetReason("setRegressionInvalidReason", "Set Regression Invalid Reason",
            _ => DebugEvents.ReasonRegressionInvalid,
            ctx => DebugFixRun.CiRanOn(ReadOutput(regressionRunOutput.Get(ctx), "headSha"), regressionCommit.Get(ctx))
                ? "CI passed on the regression test commit, so the test does not reproduce the bug"
                : $"CI did not fail on the regression test commit {Short(regressionCommit.Get(ctx))}");

        var emitRegressionInvalid = new EmitDebugEventActivity
        {
            Id = "emitRegressionInvalid", Name = "Emit DEBUG.REGRESSION_TEST.INVALID",
            EventType = new Input<string>(_ => DebugEvents.RegressionInvalid),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Reason = new Input<string?>(ctx => escalationReason.Get(ctx)),
        };
        emitRegressionInvalid.SetDisplayText("Emit DEBUG.REGRESSION_TEST.INVALID");

        // 11. Apply the fix: a runner run on the PR branch (developer / implement-fix, task fix),
        // which commits and pushes. Nothing is edited in the API's workspace.
        var applyFix = new WaitForAgentRunActivity
        {
            Id = "applyFix",
            Name = "Apply Fix (agent run)",
            Repository = new Input<string>(ctx => repositoryUrl.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx) ?? ""),
            Task = new Input<string>(DebugFixRun.FixTask),
            Role = new Input<string?>(AgentRole.Developer.ToWire()),
            Action = new Input<string?>(AgentAction.ImplementFix.ToWire()),
            PlanJson = new Input<string>(ctx =>
            {
                var h = selectedHypothesisVar.Get(ctx);
                return DebugFixRun.FixPlanJson(
                    DefectText(issueDescription.Get(ctx), errorOutput.Get(ctx)),
                    h?.Description, h?.SuggestedFix, h?.AffectedFiles,
                    Failures(errorMessages.Get(ctx), testResults.Get(ctx)),
                    DebugFixRun.ParseFiles(regressionFilesJson.Get(ctx)),
                    debugContextMode.Get(ctx), currentIteration.Get(ctx));
            }),
            SessionId = new Input<string>(ctx => $"dbg-{runKey.Get(ctx)}-fix{currentIteration.Get(ctx)}"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(fixRunOk),
            ErrorMessage = new Output<string?>(fixRunError),
            CommitSha = new Output<string>(fixRunCommit),
            FilesChangedJson = new Output<string>(fixRunFiles),
            ReportJson = new Output<string?>(fixRunReport),
        };
        applyFix.SetDisplayText("Apply Fix (agent run)");

        // Judge the run (DebugFixRun.EvaluateFix): Accepted, RunFailed (a failed attempt), or
        // Rejected (no commit, no files, no receipt, missing evidence, masking, no regression test).
        var readFix = new SetVariable<string>(fixOutcome, ctx =>
        {
            var v = DebugFixRun.EvaluateFix(fixRunOk.Get(ctx), fixRunCommit.Get(ctx), fixRunFiles.Get(ctx),
                fixRunReport.Get(ctx), DebugFixRun.ParseFiles(regressionFilesJson.Get(ctx)));
            fixRunReport.Set(ctx, "");
            fixCommit.Set(ctx, v.Accepted ? v.CommitSha : "");
            fixSummary.Set(ctx, v.Summary);
            if (!string.IsNullOrWhiteSpace(v.CommitSha))
                allFilesModified.Set(ctx, MergeFiles(allFilesModified.Get(ctx), v.FilesChanged.ToList()));
            if (v.RegressionTest.Length > 0)
            {
                regressionTestPath.Set(ctx, v.RegressionTest);
                regressionFilesJson.Set(ctx, MergeFiles(regressionFilesJson.Get(ctx), v.RegressionTest));
            }
            if (v.Accepted) return FixAccepted;
            escalationReason.Set(ctx, v.Reason);
            var runError = fixRunError.Get(ctx);
            escalationDetail.Set(ctx, string.IsNullOrWhiteSpace(runError) || v.Reason != DebugFixRun.Reason.FixRunFailed
                ? v.Detail
                : $"{v.Detail}: {runError}");
            return v.Reason == DebugFixRun.Reason.FixRunFailed ? FixRunFailed : FixRejected;
        })
        { Id = "readFix", Name = "Read Fix Run" };
        readFix.SetDisplayText("Read Fix Run");

        // #8: DEBUG.FIX.ATTEMPTED (carries success flag in data)
        var emitFixAttempted = new EmitDebugEventActivity
        {
            Id = "emitFixAttempted", Name = "Emit DEBUG.FIX.ATTEMPTED",
            EventType = new Input<string>(_ => DebugEvents.FixAttempted),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Hypothesis = new Input<string?>(ctx => DescribeHypothesis(selectedHypothesisVar.Get(ctx))),
            FixSucceeded = new Input<bool>(ctx => fixOutcome.Get(ctx) == FixAccepted),
            Reason = new Input<string?>(ctx => fixOutcome.Get(ctx) == FixAccepted ? null : escalationReason.Get(ctx)),
        };
        emitFixAttempted.SetDisplayText("Emit DEBUG.FIX.ATTEMPTED");

        // #3 no-false-success: only an accepted, committed fix goes on to CI.
        var fixApplied = new FlowSwitch
        {
            Id = "fixApplied",
            Name = "Fix Committed?",
            Cases =
            {
                new FlowSwitchCase(FixAccepted, ctx => fixOutcome.Get(ctx) == FixAccepted),
                new FlowSwitchCase(FixRunFailed, ctx => fixOutcome.Get(ctx) == FixRunFailed),
                new FlowSwitchCase(FixRejected, _ => true),
            },
        };
        fixApplied.SetDisplayText("Fix Committed?");

        // 12. Run tests via testing-pipeline on the branch, now at the fix commit (tenant-scoped,
        // no auto-fix inside the pipeline: CI must run on exactly the fix commit).
        var runTests = new DispatchWorkflow
        {
            Id = "runTests",
            Name = "Run Tests",
            WorkflowDefinitionId = new("testing-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(ctx),
                ["Repository"] = repositoryUrl.Get(ctx) ?? "",
                ["Branch"] = branchName.Get(ctx) ?? "",
                ["SkillLevel"] = skillLevel.Get(ctx),
                ["maxRetries"] = 1,
                ["tenantId"] = tenantId.Get(ctx) ?? ""
            }),
            WaitForCompletion = new(true),
            Result = new(runTestsOutput)
        };
        runTests.SetDisplayText("Run Tests");

        // 13. Verified only when CI passed on exactly the fix commit (DebugFixRun.Verify).
        var verifyFix = new SetVariable<string>(verification, ctx =>
        {
            var v = DebugFixRun.Verify(runTestsOutput.Get(ctx), fixCommit.Get(ctx));
            if (v == DebugFixRun.Verification.ShaMismatch)
            {
                var ran = ReadOutput(runTestsOutput.Get(ctx), "headSha");
                escalationReason.Set(ctx, DebugFixRun.Reason.CiShaMismatch);
                escalationDetail.Set(ctx, string.IsNullOrWhiteSpace(ran)
                    ? $"CI passed but did not report its commit, so it is not known to have run on the fix commit {Short(fixCommit.Get(ctx))}"
                    : $"CI passed on {Short(ran)}, not on the fix commit {Short(fixCommit.Get(ctx))}");
            }
            else if (v == DebugFixRun.Verification.Unsupported)
            {
                escalationReason.Set(ctx, DebugFixRun.Reason.CiUnsupported);
                escalationDetail.Set(ctx, DebugFixRun.DetailFor(DebugFixRun.Reason.CiUnsupported));
            }
            return v;
        })
        { Id = "verifyFix", Name = "Read CI On Fix Commit" };
        verifyFix.SetDisplayText("Read CI On Fix Commit");

        var testsPass = new FlowSwitch
        {
            Id = "testsPass",
            Name = "Tests Pass On The Fix Commit?",
            Cases =
            {
                new FlowSwitchCase(DebugFixRun.Verification.Verified, ctx => verification.Get(ctx) == DebugFixRun.Verification.Verified),
                new FlowSwitchCase(DebugFixRun.Verification.ShaMismatch, ctx => verification.Get(ctx) == DebugFixRun.Verification.ShaMismatch),
                new FlowSwitchCase(DebugFixRun.Verification.Unsupported, ctx => verification.Get(ctx) == DebugFixRun.Verification.Unsupported),
                new FlowSwitchCase(DebugFixRun.Verification.TestsFailed, _ => true),
            },
        };
        testsPass.SetDisplayText("Tests Pass On The Fix Commit?");

        var emitTestsPassed = new EmitDebugEventActivity
        {
            Id = "emitTestsPassed", Name = "Emit DEBUG.TESTS.PASSED",
            EventType = new Input<string>(_ => DebugEvents.TestsPassed),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
        };
        emitTestsPassed.SetDisplayText("Emit DEBUG.TESTS.PASSED");

        var emitTestsFailed = new EmitDebugEventActivity
        {
            Id = "emitTestsFailed", Name = "Emit DEBUG.TESTS.FAILED",
            EventType = new Input<string>(_ => DebugEvents.TestsFailed),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
        };
        emitTestsFailed.SetDisplayText("Emit DEBUG.TESTS.FAILED");

        // 14. Record resolution (tests passed)
        var recordResolution = new RecordResolutionActivity
        {
            Id = "recordResolution",
            Name = "Record Resolution",
            SessionId = new Input<Guid>(ctx => sessionId.Get(ctx)),
            StoryId = new Input<string>(ctx => storyId.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? ""),
            RootCause = new Input<string>(ctx => DescribeHypothesis(selectedHypothesisVar.Get(ctx)) ?? "unknown"),
            FixApproach = new Input<string>(ctx => string.IsNullOrWhiteSpace(fixSummary.Get(ctx))
                ? selectedHypothesisVar.Get(ctx)?.SuggestedFix ?? "unknown"
                : fixSummary.Get(ctx)),
            FilesChangedJson = new Input<string>(ctx => allFilesModified.Get(ctx) ?? "[]"),
            Attempts = new Input<int>(ctx => currentIteration.Get(ctx)),
            StartTime = new Input<string>(ctx => debugStartTime.Get(ctx) ?? DateTime.UtcNow.ToString("o"))
        };
        recordResolution.SetDisplayText("Record Resolution");

        var updateCodeIndex = new UpdateCodeIndexActivity
        {
            Id = "UpdateCodeIndex",
            Name = "Update Code Index",
            ChangedFilesJson = new Input<string?>(ctx => allFilesModified.Get(ctx)),
            RepositoryPath = new Input<string?>(ctx => repositoryUrl.Get(ctx))
        };
        updateCodeIndex.SetDisplayText("Update Code Index");

        // #1 / #16: serialize a real DebugResult (status=Resolved) into debugResultJson.
        var serializeResolvedResult = new SetVariable<string>(debugResultJson,
            ctx => BuildResolvedResultJson(
                selectedHypothesisVar.Get(ctx),
                selectedHypothesisJson.Get(ctx),
                hypothesesJson.Get(ctx),
                allFilesModified.Get(ctx),
                currentIteration.Get(ctx),
                regressionTestWritten.Get(ctx)))
        { Id = "serializeResolvedResult", Name = "Serialize Resolved Result" };
        serializeResolvedResult.SetDisplayText("Serialize Resolved Result");

        var setResolvedStatus = new SetVariable<string>(debugStatus, _ => DebugStatus.Resolved.ToString())
        { Id = "setResolvedStatus", Name = "Set Resolved Status" };
        setResolvedStatus.SetDisplayText("Set Resolved Status");

        var emitResolved = new EmitDebugEventActivity
        {
            Id = "emitResolved", Name = "Emit DEBUG.RESOLVED.SUCCESS",
            EventType = new Input<string>(_ => DebugEvents.ResolvedSuccess),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Hypothesis = new Input<string?>(ctx => DescribeHypothesis(selectedHypothesisVar.Get(ctx))),
        };
        emitResolved.SetDisplayText("Emit DEBUG.RESOLVED.SUCCESS");

        var setResolvedOutputs = new Sequence
        {
            Id = "setResolvedOutputs",
            Name = "Set Resolved Outputs",
            Activities =
            {
                WithLabel(new WriteLine("Debug resolved -- fix committed to the branch and verified by CI on that commit") { Id = "setResolved", Name = "Log Resolved" }, "Log Resolved"),
                WithLabel(new SetOutput { Id = "outputResolvedSuccess", Name = "Output Resolved Success", OutputName = new("success"), OutputValue = new(ctx => (object)true) }, "Output Resolved Success"),
                WithLabel(new SetOutput { Id = "outputResolvedStatus", Name = "Output Resolved Status", OutputName = new("status"), OutputValue = new(ctx => (object)(debugStatus.Get(ctx) ?? DebugStatus.Resolved.ToString())) }, "Output Resolved Status"),
                WithLabel(new SetOutput { Id = "outputResolution", Name = "Output Resolution", OutputName = new("resolution"), OutputValue = new(ctx => (object)(debugResultJson.Get(ctx) ?? "{}")) }, "Output Resolution"),
                WithLabel(new SetOutput { Id = "outputResolvedIterations", Name = "Output Resolved Iterations", OutputName = new("iterations"), OutputValue = new(ctx => (object)currentIteration.Get(ctx)) }, "Output Resolved Iterations"),
                WithLabel(new SetOutput { Id = "outputResolvedDiagnosisDocId", Name = "Output Diagnosis Document Id", OutputName = new("diagnosisDocumentId"), OutputValue = new(ctx => (object)(diagnosisDocumentId.Get(ctx) ?? "")) }, "Output Diagnosis Document Id"),
                WithLabel(new SetOutput { Id = "outputFixCommitSha", Name = "Output Fix Commit", OutputName = new("fixCommitSha"), OutputValue = new(ctx => (object)(fixCommit.Get(ctx) ?? "")) }, "Output Fix Commit"),
                WithLabel(new SetOutput { Id = "outputRegressionTest", Name = "Output Regression Test", OutputName = new("regressionTest"), OutputValue = new(ctx => (object)(regressionTestPath.Get(ctx) ?? "")) }, "Output Regression Test"),
                WithLabel(new SetOutput { Id = "outputFilesChanged", Name = "Output Files Changed", OutputName = new("filesChanged"), OutputValue = new(ctx => (object)(allFilesModified.Get(ctx) ?? "[]")) }, "Output Files Changed")
            }
        };
        setResolvedOutputs.SetDisplayText("Set Resolved Outputs");

        // 15. Test-fail branch: record outcome + attempt, then refine hypothesis.
        // #5: mark the tried hypothesis DidNotFix/MadeWorse + append a FixAttempt.
        var recordFailedAttempt = new SetVariable<string>(attemptsJson,
            ctx => AppendFailedAttempt(
                attemptsJson.Get(ctx),
                selectedHypothesisVar.Get(ctx),
                currentIteration.Get(ctx),
                testResults.Get(ctx),
                allFilesModified.Get(ctx)))
        { Id = "recordFailedAttempt", Name = "Record Failed Attempt" };
        recordFailedAttempt.SetDisplayText("Record Failed Attempt");

        // recordFailedAttempt updated hypothesesJson out-of-band; persist it too.
        var persistOutcomeHypotheses = new SetVariable<string>(hypothesesJson,
            ctx => MarkHypothesisOutcome(
                hypothesesJson.Get(ctx),
                selectedHypothesisVar.Get(ctx),
                collectTestsResult.Get(ctx),
                runTestsOutput.Get(ctx)))
        { Id = "persistOutcomeHypotheses", Name = "Persist Hypothesis Outcomes" };
        persistOutcomeHypotheses.SetDisplayText("Persist Hypothesis Outcomes");

        var refineHypothesis = new RefineHypothesisActivity
        {
            Id = "refineHypothesis",
            Name = "Refine Hypothesis",
            SessionId = new Input<Guid>(ctx => sessionId.Get(ctx)),
            TriedHypothesisJson = new Input<string>(ctx => selectedHypothesisJson.Get(ctx) ?? "{}"),
            TestResults = new Input<string>(ctx => testResults.Get(ctx) ?? ""),
            UpdatedErrors = new Input<string>(ctx => errorMessages.Get(ctx) ?? ""),
            IterationContextJson = new Input<string>(ctx => iterationContextJson.Get(ctx) ?? "{}"),
            Result = new Output<DiagnosisResult>(refinedDiagnosisVar)
        };
        refineHypothesis.SetDisplayText("Refine Hypothesis");

        // 15a. Serialize refined diagnosis to hypothesesJson and update iterationContextJson
        var serializeRefinedHypotheses = new SetVariable<string>(hypothesesJson,
            ctx =>
            {
                var result = refinedDiagnosisVar.Get(ctx);
                return result?.Hypotheses != null
                    ? JsonSerializer.Serialize(result.Hypotheses)
                    : "[]";
            })
        { Id = "serializeRefinedHypotheses", Name = "Serialize Refined Hypotheses" };
        serializeRefinedHypotheses.SetDisplayText("Serialize Refined Hypotheses");

        var updateIterationContext = new SetVariable<string>(iterationContextJson,
            ctx =>
            {
                var iterCtx = new DebugIterationContext
                {
                    CurrentIteration = currentIteration.Get(ctx),
                    Hypotheses = refinedDiagnosisVar.Get(ctx)?.Hypotheses ?? new List<Hypothesis>(),
                    PreviousAttempts = DeserializeAttempts(attemptsJson.Get(ctx)),
                    LatestTestResults = testResults.Get(ctx) ?? "",
                    LatestErrors = errorMessages.Get(ctx) ?? "",
                    AllFilesModified = DeserializeFiles(allFilesModified.Get(ctx)),
                    RegressionTestWritten = regressionTestWritten.Get(ctx)
                };
                return JsonSerializer.Serialize(iterCtx);
            })
        { Id = "updateIterationContext", Name = "Update Iteration Context" };
        updateIterationContext.SetDisplayText("Update Iteration Context");

        // 16. Increment iteration
        var incrementIteration = new SetVariable<int>(currentIteration,
            ctx => currentIteration.Get(ctx) + 1)
        { Id = "incrementIteration", Name = "Increment Iteration" };
        incrementIteration.SetDisplayText("Increment Iteration");

        // #12: graph-enforced loop bound -- explicit FlowDecision on currentIteration>maxIterations.
        var iterationsExhausted = new FlowDecision(ctx =>
            currentIteration.Get(ctx) > maxIterations.Get(ctx))
        { Id = "iterationsExhausted", Name = "Iterations Exhausted?" };
        iterationsExhausted.SetDisplayText("Iterations Exhausted?");

        var setMaxIterationsReason = SetReason("setMaxIterationsReason", "Set Max Iterations Reason",
            _ => DebugEvents.ReasonMaxIterations,
            ctx => $"no hypothesis fixed the defect in {maxIterations.Get(ctx)} attempts");

        var setNoHypothesisReason = SetReason("setNoHypothesisReason", "Set No-Hypothesis Reason",
            _ => DebugEvents.ReasonNoHypothesis,
            _ => "the diagnosis gave no hypothesis to try");

        // 17. Compile debug report (escalation)
        var compileReport = new CompileDebugReportActivity
        {
            Id = "compileReport",
            Name = "Compile Debug Report",
            SessionId = new Input<Guid>(ctx => sessionId.Get(ctx)),
            StoryId = new Input<string>(ctx => storyId.Get(ctx) ?? ""),
            DebugContextMode = new Input<string>(ctx => debugContextMode.Get(ctx) ?? ""),
            HypothesesJson = new Input<string>(ctx => hypothesesJson.Get(ctx) ?? "[]"),
            AttemptsJson = new Input<string>(ctx => attemptsJson.Get(ctx) ?? "[]"),
            RemainingFailures = new Input<string>(ctx => testResults.Get(ctx) ?? ""),
            FilesInvestigated = new Input<string>(ctx => allFilesModified.Get(ctx) ?? "[]"),
            StartTime = new Input<string>(ctx => debugStartTime.Get(ctx) ?? DateTime.UtcNow.ToString("o")),
            Result = new Output<DebugReport>(compileReportResultVar)
        };
        compileReport.SetDisplayText("Compile Debug Report");

        var setEscalatedStatus = new SetVariable<string>(debugStatus, _ => DebugStatus.Escalated.ToString())
        { Id = "setEscalatedStatus", Name = "Set Escalated Status" };
        setEscalatedStatus.SetDisplayText("Set Escalated Status");

        // #1 / #16: serialize a real DebugResult (status=Escalated) into debugResultJson.
        var serializeEscalatedResult = new SetVariable<string>(debugResultJson,
            ctx => BuildEscalatedResultJson(
                compileReportResultVar.Get(ctx),
                hypothesesJson.Get(ctx),
                allFilesModified.Get(ctx),
                currentIteration.Get(ctx),
                regressionTestWritten.Get(ctx)))
        { Id = "serializeEscalatedResult", Name = "Serialize Escalated Result" };
        serializeEscalatedResult.SetDisplayText("Serialize Escalated Result");

        var emitEscalated = new EmitDebugEventActivity
        {
            Id = "emitEscalated", Name = "Emit DEBUG.ESCALATED",
            EventType = new Input<string>(_ => DebugEvents.Escalated),
            SessionId = new Input<string?>(ctx => sessionId.Get(ctx).ToString()),
            StoryId = new Input<string?>(ctx => storyId.Get(ctx)),
            Mode = new Input<string?>(ctx => debugContextMode.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Iteration = new Input<int>(ctx => currentIteration.Get(ctx)),
            MaxIterations = new Input<int>(ctx => maxIterations.Get(ctx)),
            Reason = new Input<string?>(ctx =>
            {
                var r = escalationReason.Get(ctx);
                return string.IsNullOrEmpty(r) ? DebugEvents.ReasonMaxIterations : r;
            }),
        };
        emitEscalated.SetDisplayText("Emit DEBUG.ESCALATED");

        var setEscalatedOutputs = new Sequence
        {
            Id = "setEscalatedOutputs",
            Name = "Set Escalated Outputs",
            Activities =
            {
                WithLabel(new WriteLine("Debug ESCALATED -- could not resolve, report compiled") { Id = "setEscalated", Name = "Log Escalated" }, "Log Escalated"),
                WithLabel(new SetOutput { Id = "outputEscalatedSuccess", Name = "Output Escalated Success", OutputName = new("success"), OutputValue = new(ctx => (object)false) }, "Output Escalated Success"),
                WithLabel(new SetOutput { Id = "outputEscalatedStatus", Name = "Output Escalated Status", OutputName = new("status"), OutputValue = new(ctx => (object)(debugStatus.Get(ctx) ?? DebugStatus.Escalated.ToString())) }, "Output Escalated Status"),
                WithLabel(new SetOutput { Id = "outputDebugReport", Name = "Output Debug Report", OutputName = new("debugReport"), OutputValue = new(ctx => (object)(debugResultJson.Get(ctx) ?? "{}")) }, "Output Debug Report"),
                WithLabel(new SetOutput { Id = "outputEscalatedReason", Name = "Output Escalated Reason", OutputName = new("escalationReason"), OutputValue = new(ctx => (object)(string.IsNullOrEmpty(escalationReason.Get(ctx)) ? DebugEvents.ReasonMaxIterations : escalationReason.Get(ctx)!)) }, "Output Escalated Reason"),
                WithLabel(new SetOutput { Id = "outputEscalatedDetail", Name = "Output Escalated Detail", OutputName = new("escalationDetail"), OutputValue = new(ctx => (object)(escalationDetail.Get(ctx) ?? "")) }, "Output Escalated Detail"),
                WithLabel(new SetOutput { Id = "outputEscalatedIterations", Name = "Output Escalated Iterations", OutputName = new("iterations"), OutputValue = new(ctx => (object)currentIteration.Get(ctx)) }, "Output Escalated Iterations"),
                WithLabel(new SetOutput { Id = "outputEscalatedDiagnosisDocId", Name = "Output Diagnosis Document Id", OutputName = new("diagnosisDocumentId"), OutputValue = new(ctx => (object)(diagnosisDocumentId.Get(ctx) ?? "")) }, "Output Diagnosis Document Id")
            }
        };
        setEscalatedOutputs.SetDisplayText("Set Escalated Outputs");

        // 18. Final finish
        var finish = new Finish { Id = "finish", Name = "Complete: Debugging Done" };
        finish.SetDisplayText("Complete: Debugging Done");

        // ---- Build Flowchart ----
        var flowchart = new Flowchart
        {
            Id = "DebuggingFlowchart",
            Name = "Debugging Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, computeReEntry, initIteration, initMaxIterations,
                initFilesModified, initAttempts, initRegressionTest, initContextDone, initIterationContext,
                hasRepoBranch, setNoBranchReason,
                classify,
                tddEmphasis, runtimeEmphasis, bugEmphasis,
                emitSessionStarted,
                fork,
                collectErrors, collectCode, collectGit, collectTests, collectRepro, contextTimeout,
                join, contextGatherGate, contextGateSink, joinLog,
                serializeErrors, serializeCode, serializeGit, serializeTests, serializeRepro,
                dispatchDiagnosis, readDiagnosisExit, diagnosisProduced, emitDiagnosisSuccess, emitDiagnosisFailed,
                selectHypothesis, serializeSelectedHypothesis, hasHypothesis, emitHypothesisSelected,
                isBugMode, hasCommittedRepro, writeRegressionTest, captureRegressionFile, regressionCommitted,
                setRegressionNotCommittedReason, runRegressionTest,
                regressionFailsAsExpected, markRegressionTestWritten,
                setRegressionInvalidReason, emitRegressionInvalid,
                applyFix, readFix, emitFixAttempted, fixApplied,
                runTests, verifyFix, testsPass, emitTestsPassed, emitTestsFailed,
                recordResolution, updateCodeIndex, serializeResolvedResult, setResolvedStatus, emitResolved, setResolvedOutputs,
                recordFailedAttempt, persistOutcomeHypotheses,
                refineHypothesis, serializeRefinedHypotheses, updateIterationContext,
                incrementIteration, iterationsExhausted,
                setMaxIterationsReason, setNoHypothesisReason,
                compileReport, setEscalatedStatus, serializeEscalatedResult, emitEscalated, setEscalatedOutputs,
                finish
            },
            Connections =
            {
                // Initialization chain
                new(readInputs, computeReEntry),
                new(computeReEntry, initIteration),
                new(initIteration, initMaxIterations),
                new(initMaxIterations, initFilesModified),
                new(initFilesModified, initAttempts),
                new(initAttempts, initRegressionTest),
                new(initRegressionTest, initContextDone),
                new(initContextDone, initIterationContext),
                new(initIterationContext, hasRepoBranch),

                // No repository or branch: a fix cannot be committed -> escalate at once.
                new(new Endpoint(hasRepoBranch, "True"), new Endpoint(classify)),
                new(new Endpoint(hasRepoBranch, "False"), new Endpoint(setNoBranchReason)),
                new(setNoBranchReason, compileReport),

                // Classification branches (FlowNode outcomes)
                new(new Endpoint(classify, "TddFailure"), new Endpoint(tddEmphasis)),
                new(new Endpoint(classify, "RuntimeError"), new Endpoint(runtimeEmphasis)),
                new(new Endpoint(classify, "BugInvestigation"), new Endpoint(bugEmphasis)),

                // All emphasis branches converge -> session started -> fork
                new(tddEmphasis, emitSessionStarted),
                new(runtimeEmphasis, emitSessionStarted),
                new(bugEmphasis, emitSessionStarted),
                new(emitSessionStarted, fork),

                // Fork branches to parallel collection activities + the timeout guard
                new(new Endpoint(fork, "CollectErrors"), new Endpoint(collectErrors)),
                new(new Endpoint(fork, "CollectCode"), new Endpoint(collectCode)),
                new(new Endpoint(fork, "CollectGit"), new Endpoint(collectGit)),
                new(new Endpoint(fork, "CollectTests"), new Endpoint(collectTests)),
                new(new Endpoint(fork, "CollectRepro"), new Endpoint(collectRepro)),
                new(new Endpoint(fork, "Timeout"), new Endpoint(contextTimeout)),

                // All 5 collection activities converge at FlowJoin (WaitAll)
                new(collectErrors, join),
                new(collectCode, join),
                new(collectGit, join),
                new(collectTests, join),
                new(collectRepro, join),

                // Join (all collected) AND timeout (partial) both funnel through the gate.
                new(join, contextGatherGate),
                new(new Endpoint(contextTimeout, "TimedOut"), new Endpoint(contextGatherGate)),
                new(new Endpoint(contextTimeout, "Armed"), new Endpoint(contextGateSink)),

                // Gate: first to arrive proceeds; the loser short-circuits.
                new(new Endpoint(contextGatherGate, "True"), new Endpoint(joinLog)),
                new(new Endpoint(contextGatherGate, "False"), new Endpoint(contextGateSink)),

                // Join -> log -> serialize collector outputs
                new(joinLog, serializeErrors),
                new(serializeErrors, serializeCode),
                new(serializeCode, serializeGit),
                new(serializeGit, serializeTests),
                new(serializeTests, serializeRepro),

                // Serialization -> debug-diagnosis lifecycle binding -> read typed exit
                new(serializeRepro, dispatchDiagnosis),
                new(dispatchDiagnosis, readDiagnosisExit),
                new(readDiagnosisExit, diagnosisProduced),

                // Diagnosis success/failed event, then select hypothesis
                new(new Endpoint(diagnosisProduced, "True"), new Endpoint(emitDiagnosisSuccess)),
                new(new Endpoint(diagnosisProduced, "False"), new Endpoint(emitDiagnosisFailed)),
                new(emitDiagnosisSuccess, selectHypothesis),
                // Diagnosis produced nothing -> still try select (will exhaust) -> escalate path.
                new(emitDiagnosisFailed, selectHypothesis),

                // Select Hypothesis -> serialize selected -> check
                new(selectHypothesis, serializeSelectedHypothesis),
                new(serializeSelectedHypothesis, hasHypothesis),

                // Has hypothesis? Yes -> emit selected -> bug-mode guard
                new(new Endpoint(hasHypothesis, "True"), new Endpoint(emitHypothesisSelected)),
                new(emitHypothesisSelected, isBugMode),

                // Has hypothesis? No -> set reason -> escalate
                new(new Endpoint(hasHypothesis, "False"), new Endpoint(setNoHypothesisReason)),
                new(setNoHypothesisReason, compileReport),

                // Bug mode? Yes -> a committed regression test (the caller's, or a runner run's)
                new(new Endpoint(isBugMode, "True"), new Endpoint(hasCommittedRepro)),
                new(new Endpoint(hasCommittedRepro, "True"), new Endpoint(runRegressionTest)),
                new(new Endpoint(hasCommittedRepro, "False"), new Endpoint(writeRegressionTest)),
                new(new Endpoint(writeRegressionTest, WaitForAgentRunActivity.OutcomeReceived), new Endpoint(captureRegressionFile)),
                new(new Endpoint(writeRegressionTest, WaitForAgentRunActivity.OutcomeTimeout), new Endpoint(setRegressionNotCommittedReason)),
                new(new Endpoint(writeRegressionTest, WaitForAgentRunActivity.OutcomeFailed), new Endpoint(setRegressionNotCommittedReason)),
                new(captureRegressionFile, regressionCommitted),
                new(new Endpoint(regressionCommitted, "True"), new Endpoint(runRegressionTest)),
                new(new Endpoint(regressionCommitted, "False"), new Endpoint(setRegressionNotCommittedReason)),
                new(setRegressionNotCommittedReason, emitRegressionInvalid),
                new(runRegressionTest, regressionFailsAsExpected),

                // Regression FAILS on its commit as expected -> mark written -> apply fix
                new(new Endpoint(regressionFailsAsExpected, "True"), new Endpoint(markRegressionTestWritten)),
                new(markRegressionTestWritten, applyFix),

                // Regression PASSES (does not reproduce) -> escalate (AC7)
                new(new Endpoint(regressionFailsAsExpected, "False"), new Endpoint(setRegressionInvalidReason)),
                new(setRegressionInvalidReason, emitRegressionInvalid),
                new(emitRegressionInvalid, compileReport),

                // Bug mode? No -> apply fix directly
                new(new Endpoint(isBugMode, "False"), new Endpoint(applyFix)),

                // Apply fix (runner run) -> read what it committed -> emit attempted -> route
                new(new Endpoint(applyFix, WaitForAgentRunActivity.OutcomeReceived), new Endpoint(readFix)),
                new(new Endpoint(applyFix, WaitForAgentRunActivity.OutcomeTimeout), new Endpoint(readFix)),
                new(new Endpoint(applyFix, WaitForAgentRunActivity.OutcomeFailed), new Endpoint(readFix)),
                new(readFix, emitFixAttempted),
                new(emitFixAttempted, fixApplied),

                // Accepted -> CI on the fix commit. Run failed -> failed attempt -> refine.
                // Rejected (no commit, no files, no receipt, missing evidence...) -> escalate.
                new(new Endpoint(fixApplied, FixAccepted), new Endpoint(runTests)),
                new(new Endpoint(fixApplied, FixRunFailed), new Endpoint(recordFailedAttempt)),
                new(new Endpoint(fixApplied, FixRejected), new Endpoint(compileReport)),

                // Run tests -> verified only on exactly the fix commit
                new(runTests, verifyFix),
                new(verifyFix, testsPass),

                // Verified -> emit passed -> record resolution
                new(new Endpoint(testsPass, DebugFixRun.Verification.Verified), new Endpoint(emitTestsPassed)),
                new(emitTestsPassed, recordResolution),
                new(recordResolution, updateCodeIndex),
                new(updateCodeIndex, serializeResolvedResult),
                new(serializeResolvedResult, setResolvedStatus),
                new(setResolvedStatus, emitResolved),
                new(emitResolved, setResolvedOutputs),
                new(setResolvedOutputs, finish),

                // CI passed on another commit, or cannot run -> escalate (not resolved)
                new(new Endpoint(testsPass, DebugFixRun.Verification.ShaMismatch), new Endpoint(compileReport)),
                new(new Endpoint(testsPass, DebugFixRun.Verification.Unsupported), new Endpoint(compileReport)),

                // Tests failed -> emit failed -> record attempt -> outcomes -> refine
                new(new Endpoint(testsPass, DebugFixRun.Verification.TestsFailed), new Endpoint(emitTestsFailed)),
                new(emitTestsFailed, recordFailedAttempt),
                new(recordFailedAttempt, persistOutcomeHypotheses),
                new(persistOutcomeHypotheses, refineHypothesis),
                new(refineHypothesis, serializeRefinedHypotheses),
                new(serializeRefinedHypotheses, updateIterationContext),
                new(updateIterationContext, incrementIteration),

                // #12: graph-enforced loop bound on increment.
                new(incrementIteration, iterationsExhausted),
                new(new Endpoint(iterationsExhausted, "True"), new Endpoint(setMaxIterationsReason)),
                new(setMaxIterationsReason, compileReport),
                // Within budget -> select next hypothesis (loop back)
                new(new Endpoint(iterationsExhausted, "False"), new Endpoint(selectHypothesis)),

                // Escalation path -> status -> serialize -> emit -> outputs
                new(compileReport, setEscalatedStatus),
                new(setEscalatedStatus, serializeEscalatedResult),
                new(serializeEscalatedResult, emitEscalated),
                new(emitEscalated, setEscalatedOutputs),
                new(setEscalatedOutputs, finish)
            }
        };
        // Convergence points behind a suspend (agent runs, child workflows) proceed on the
        // first branch that arrives; their inbound branches are mutually exclusive.
        FlowJoins.WaitAny(flowchart, setRegressionNotCommittedReason, runRegressionTest, emitRegressionInvalid,
            applyFix, readFix, recordFailedAttempt, compileReport, finish);
        builder.Root = flowchart;
    }

    // ====================================================================
    // Pure helpers (no Elsa context) — file/attempt/result building.
    // ====================================================================

    // The fix run's outcomes (DebugFixRun.EvaluateFix): committed and accepted; the run did not
    // finish (a failed attempt); or rejected (escalates with the verdict's reason).
    private const string FixAccepted = "Accepted";
    private const string FixRunFailed = "RunFailed";
    private const string FixRejected = "Rejected";

    /// <summary>
    /// Whether a <c>debugging</c> result resolved the defect: <c>success=true</c>, which the
    /// workflow sets only after CI passed on the fix commit. A missing result is not resolved. Pure.
    /// </summary>
    public static bool IsResolved(IDictionary<string, object>? debugResult)
        => debugResult is not null && debugResult.TryGetValue("success", out var s)
           && (s is true || string.Equals(s?.ToString(), "True", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why a <c>debugging</c> result was not resolved, for the caller's error message:
    /// "reason: detail", or a fixed sentence when the result carries neither. Pure.
    /// </summary>
    public static string DescribeEscalation(IDictionary<string, object>? debugResult)
    {
        if (debugResult is null) return "the debugging workflow returned no result";
        var reason = ReadOutput(debugResult, "escalationReason");
        var detail = ReadOutput(debugResult, "escalationDetail");
        if (reason.Length == 0 && detail.Length == 0) return "the debugging workflow escalated without a reason";
        if (detail.Length == 0 || detail == reason) return reason;
        return reason.Length == 0 ? detail : $"{reason}: {detail}";
    }

    /// <summary>The defect the runner runs are given: the issue, else the error output. Pure.</summary>
    public static string DefectText(string? issueDescription, string? errorOutput)
        => !string.IsNullOrWhiteSpace(issueDescription) ? issueDescription! : errorOutput ?? "";

    /// <summary>The collected errors and test results the fix run is given. Pure.</summary>
    public static string Failures(string? errorMessages, string? testResults)
    {
        var failures = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(errorMessages)) failures.Append("Errors:\n").Append(errorMessages).Append('\n');
        if (!string.IsNullOrWhiteSpace(testResults)) failures.Append("Test results:\n").Append(testResults).Append('\n');
        return failures.ToString();
    }

    /// <summary>
    /// Whether CI reproduced the bug on the regression commit: the pipeline ran and failed, and
    /// it ran on exactly that commit. A failure on some other commit proves nothing. Pure.
    /// </summary>
    public static bool RegressionReproducedOn(IDictionary<string, object>? output, string? regressionCommit)
        => DebugFixRun.CiFailed(output) && DebugFixRun.CiRanOn(ReadOutput(output, "headSha"), regressionCommit);

    private static string ReadOutput(IDictionary<string, object>? output, string key)
        => output is not null && output.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static string Short(string? sha)
        => string.IsNullOrWhiteSpace(sha) ? "(unknown)" : sha.Trim().Length > 12 ? sha.Trim()[..12] : sha.Trim();

    /// <summary>
    /// Whether the regression run reproduced the bug: the pipeline ran and did not pass.
    /// No result, or a platform that cannot run CI, is not a reproduction (the run escalates
    /// instead of applying a fix nothing was checked against). Pure.
    /// </summary>
    public static bool RegressionRunReproduced(IDictionary<string, object>? output)
    {
        if (output is null) return false;
        if (output.TryGetValue("ciUnsupported", out var u) && IsTrue(u)) return false;
        if (!output.TryGetValue("passed", out var p)) return false;
        return !IsTrue(p);

        static bool IsTrue(object? v) => v is true || (v is string s && bool.TryParse(s, out var b) && b);
    }

    private static string? DescribeHypothesis(Hypothesis? h)
        => string.IsNullOrEmpty(h?.Description) ? null : h!.Description;

    /// <summary>Merge a single file path into the JSON list var (dedup, drop empties).</summary>
    private static string MergeFiles(string? existingJson, string? newFile)
    {
        var list = DeserializeFiles(existingJson);
        if (!string.IsNullOrWhiteSpace(newFile) && !list.Contains(newFile))
            list.Add(newFile);
        return JsonSerializer.Serialize(list);
    }

    /// <summary>Merge a set of file paths into the JSON list var (dedup, drop empties).</summary>
    private static string MergeFiles(string? existingJson, List<string>? newFiles)
    {
        var list = DeserializeFiles(existingJson);
        if (newFiles != null)
        {
            foreach (var f in newFiles)
                if (!string.IsNullOrWhiteSpace(f) && !list.Contains(f))
                    list.Add(f);
        }
        return JsonSerializer.Serialize(list);
    }

    private static List<string> DeserializeFiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>(); }
        catch { return new List<string>(); }
    }

    private static List<FixAttempt> DeserializeAttempts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<FixAttempt>();
        try { return JsonSerializer.Deserialize<List<FixAttempt>>(json) ?? new List<FixAttempt>(); }
        catch { return new List<FixAttempt>(); }
    }

    private static List<Hypothesis> DeserializeHypotheses(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<Hypothesis>();
        try { return JsonSerializer.Deserialize<List<Hypothesis>>(json) ?? new List<Hypothesis>(); }
        catch { return new List<Hypothesis>(); }
    }

    /// <summary>
    /// #5: classify a failed attempt's outcome. MadeWorse when the failing-test count
    /// after the fix exceeds the pre-fix baseline (collectTests context); otherwise DidNotFix.
    /// </summary>
    private static HypothesisOutcome ClassifyOutcome(
        TestResultsContext? baseline, IDictionary<string, object>? testOutput)
    {
        var baselineFailing = baseline?.FailingTests ?? 0;
        var afterFailing = ExtractFailingCount(testOutput);
        if (afterFailing > baselineFailing && baselineFailing >= 0 && afterFailing >= 0)
            return HypothesisOutcome.MadeWorse;
        return HypothesisOutcome.DidNotFix;
    }

    private static int ExtractFailingCount(IDictionary<string, object>? testOutput)
    {
        if (testOutput == null) return -1;
        foreach (var key in new[] { "failingTests", "failedTests", "failures" })
        {
            if (testOutput.TryGetValue(key, out var v))
            {
                if (v is int i) return i;
                if (v is long l) return (int)l;
                if (int.TryParse(v?.ToString(), out var p)) return p;
            }
        }
        return -1;
    }

    /// <summary>
    /// #5: re-serialize hypothesesJson with the tried hypothesis's Outcome/FixAttempted set,
    /// so CompileDebugReport and the iteration context carry real outcomes.
    /// </summary>
    private static string MarkHypothesisOutcome(
        string? hypothesesJson, Hypothesis? tried,
        TestResultsContext? baseline, IDictionary<string, object>? testOutput)
    {
        var list = DeserializeHypotheses(hypothesesJson);
        if (tried != null)
        {
            var outcome = ClassifyOutcome(baseline, testOutput);
            var match = list.FirstOrDefault(h =>
                string.Equals(h.Description, tried.Description, StringComparison.Ordinal));
            if (match != null)
            {
                match.Outcome = outcome;
                match.FixAttempted = tried.SuggestedFix;
                match.FailureReason = outcome == HypothesisOutcome.MadeWorse
                    ? "Fix increased the failing-test count"
                    : "Fix did not make the tests pass";
            }
        }
        return JsonSerializer.Serialize(list);
    }

    /// <summary>
    /// #5: append a FixAttempt record (this iteration) to attemptsJson. The
    /// outcome-marking of the tried hypothesis is persisted separately by
    /// <see cref="MarkHypothesisOutcome"/> (the workflow's persistOutcomeHypotheses step).
    /// </summary>
    private static string AppendFailedAttempt(
        string? attemptsJson, Hypothesis? tried,
        int iteration, string? testResults, string? filesJson)
    {
        var attempts = DeserializeAttempts(attemptsJson);
        attempts.Add(new FixAttempt
        {
            Iteration = iteration,
            HypothesisDescription = tried?.Description ?? "unknown",
            Approach = tried?.SuggestedFix ?? "unknown",
            TestResult = Truncate(testResults, 2000),
            Resolved = false,
            FilesModified = DeserializeFiles(filesJson),
            StartedAt = DateTime.UtcNow
        });
        return JsonSerializer.Serialize(attempts);
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max]);

    /// <summary>#1: build the resolved DebugResult JSON.</summary>
    private static string BuildResolvedResultJson(
        Hypothesis? selected, string? selectedJson, string? hypothesesJson,
        string? filesJson, int iteration, bool regressionAdded)
    {
        // Mark the winning hypothesis FixedIssue in the surfaced list.
        var hypotheses = DeserializeHypotheses(hypothesesJson);
        if (selected != null)
        {
            var match = hypotheses.FirstOrDefault(h =>
                string.Equals(h.Description, selected.Description, StringComparison.Ordinal));
            if (match != null) match.Outcome = HypothesisOutcome.FixedIssue;
            else { selected.Outcome = HypothesisOutcome.FixedIssue; hypotheses.Insert(0, selected); }
        }

        var result = new DebugResult
        {
            Status = DebugStatus.Resolved,
            RootCause = selected?.Description ?? "unknown",
            FixApplied = selected?.SuggestedFix ?? "",
            Attempts = iteration,
            Hypotheses = hypotheses,
            RegressionTestAdded = regressionAdded,
            FilesChanged = DeserializeFiles(filesJson),
            DebugReport = ""
        };
        return JsonSerializer.Serialize(result);
    }

    /// <summary>#1: build the escalated DebugResult JSON from the compiled report.</summary>
    private static string BuildEscalatedResultJson(
        DebugReport? report, string? hypothesesJson,
        string? filesJson, int iteration, bool regressionAdded)
    {
        var hypotheses = report?.AllHypotheses != null && report.AllHypotheses.Count > 0
            ? report.AllHypotheses
            : DeserializeHypotheses(hypothesesJson);

        var result = new DebugResult
        {
            Status = DebugStatus.Escalated,
            RootCause = "",
            FixApplied = "",
            Attempts = iteration,
            Hypotheses = hypotheses,
            RegressionTestAdded = regressionAdded,
            FilesChanged = report?.FilesInvestigated != null && report.FilesInvestigated.Count > 0
                ? report.FilesInvestigated
                : DeserializeFiles(filesJson),
            DebugReport = report?.ReportText ?? ""
        };
        return JsonSerializer.Serialize(result);
    }
}
