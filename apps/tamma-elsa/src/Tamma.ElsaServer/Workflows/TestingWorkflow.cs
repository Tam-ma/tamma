using System.Text.Json;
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
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.CodeIndex;
using Tamma.Activities.Testing;
using Tamma.Activities.Testing.Models;
using Tamma.Api.Services.Agents;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Testing sub-workflow: runs the full testing/quality pipeline with skill-level-aware
/// thresholds, a timeout-enforced bookmark-based CI wait, an LLM-mediated auto-fix loop,
/// teaching feedback, a complete DCB audit trail, and a mandatory escalation terminal.
///
/// <para>Build-out (completeness audit 2026-06-22, <c>Testing.md</c> Phase 1 P0 + Phase 2
/// P1):</para>
/// <list type="bullet">
///   <item><description><b>Auto-fix on the branch.</b> The MajorIssues path runs the fix in the
///     customer's runner (<c>WaitForAgentRunActivity</c>, developer / implement-fix, task
///     <c>fix</c>, plan kind <c>quality-fix</c>), which commits and pushes to the PR branch.
///     <c>DebugFixRun.EvaluateQualityFix</c> (shared with the <c>debugging</c> workflow) accepts
///     it only when the run committed changed files and its <c>.tamma/report.json</c> carries
///     the quality checklist evidence; anything else emits <c>GATE.AUTOFIX_REJECTED</c> and
///     escalates. CI is then re-run and its result counts only when it ran on exactly the fix
///     commit. An auto-fix with no commit is a failure, never a pass.</description></item>
///   <item><description><b>Reported numbers only.</b> The CI wait usually carries only the
///     run's conclusion. Coverage, lint and security CI did not report are "not reported"
///     (null), never 0: they neither pass nor fail the gate, and CI's own conclusion is the
///     baseline. A number CI did report and that misses the bar fails the gate
///     (<c>GATE.FAILED</c>, <c>passed=false</c>).</description></item>
///   <item><description><b>#2 — CI-wait timeout.</b> <c>WaitForCIResultsActivity</c> now
///     arms a durable scheduled timeout bookmark alongside the result bookmark and exposes
///     a <c>Timeout</c> outcome → the workflow takes a deterministic escalation edge if CI
///     never reports (no permanent hang).</description></item>
///   <item><description><b>#3 — DCB audit trail.</b> <c>EmitTestingEventActivity</c> emits
///     <c>TEST.CI_TRIGGERED.*</c>, <c>TEST.RESULTS_RECEIVED</c>, <c>TEST.CI_TIMED_OUT</c>,
///     <c>GATE.EVALUATED</c>, <c>GATE.AUTOFIX_COMMITTED</c>/<c>NOOP</c>, <c>GATE.PASSED</c>,
///     <c>GATE.FAILED</c> and <c>GATE.ESCALATED</c> via the durable engine drain.</description></item>
///   <item><description><b>#4 — fail fast on trigger failure.</b> A <c>FlowDecision</c> on
///     <c>CITriggerResult.Success</c> after each trigger routes a failed trigger to
///     escalation instead of proceeding into a dead CI wait with <c>RunId="unknown"</c>.
///     <c>TEST.CI_TRIGGERED.SUCCESS</c> is emitted only after that decision says the trigger
///     succeeded.</description></item>
///   <item><description><b>#5 — mandatory escalation terminal.</b> Critical, retry-exhausted,
///     ci-timeout, ci-trigger-failed, a rejected auto-fix and a CI run on the wrong commit all converge on a single escalation
///     terminal that emits <c>GATE.ESCALATED</c> with a structured reason and sets
///     <c>escalated=true</c> + <c>escalationReason</c> outputs so the parent loop can route
///     to a human gate. No infinite waits; no silent give-up.</description></item>
/// </list>
///
/// <para>Output contract (preserved, extended additively): <c>qualityReport</c> (JSON),
/// <c>passed</c> (bool), <c>teachingFeedback</c> (string) on every terminal path, plus the
/// new <c>escalated</c> (bool) + <c>escalationReason</c> (string) on the escalation path.
/// <c>passed</c> is only ever true on a real green gate result — never on a timeout, a
/// trigger failure, a no-op fix or a parse failure.</para>
///
/// <para><b>Deferred (P1 #6 — MinorIssues vs AllPass):</b> the MinorIssues outcome
/// INTENTIONALLY shares the AllPass check→report→pass path. Minor issues are
/// warning-severity and <c>passed</c> is reported truthfully (the report reflects the
/// warnings); a dedicated minor-auto-fix branch (generate→commit→re-evaluate for
/// <c>Severity==Warning</c> issues) is a follow-up, not faked here. The destructive cases
/// (MajorIssues / Critical) are the ones that gained real fix-generation + escalation.</para>
///
/// Inputs:  SessionId (Guid), Repository (string), Branch (string), SkillLevel (int),
///          ConsecutivePassCount (int), tenantId (string, optional), maxRetries (int, optional;
///          1 turns the auto-fix off), issueNumber (int, optional), storyId (string, optional;
///          the issue number is taken from its tail when issueNumber is not given)
/// Outputs: qualityReport, passed, teachingFeedback, escalated, escalationReason, headSha, ciConclusion
///          (the commit the last CI run ran on; empty when the platform did not report it),
///          fixCommitSha (the accepted auto-fix commit, when a pass came after one)
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class TestingWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Testing Pipeline";
        builder.DefinitionId = "testing-pipeline";
        builder.Version = WorkflowVersions.ComputedVersion;

        // ============================================
        // Workflow Variables
        // ============================================
        var sessionIdVar = builder.WithVariable<Guid>("SessionId", default).Persisted();
        var repositoryVar = builder.WithVariable<string>("Repository", "").Persisted();
        var branchVar = builder.WithVariable<string>("Branch", "").Persisted();
        var skillLevelVar = builder.WithVariable<int>("SkillLevel", 3).Persisted();
        var consecutivePassCountVar = builder.WithVariable<int>("ConsecutivePassCount", 0).Persisted();
        var attemptNumberVar = builder.WithVariable<int>("AttemptNumber", 1).Persisted();
        var maxAttemptsVar = builder.WithVariable<int>("MaxAttempts", 3).Persisted();
        // Tenant scope (empty/single-user → platform-scope). MUST be named
        // "TenantId": TriggerCIActivity / WaitForCIResultsActivity (and
        // EventPersistenceMiddleware) resolve tenant ambiently via
        // GetVariable("TenantId") — the old name "TenantIdTag" was invisible
        // to that lookup, so the CI trigger + the DG-5 poller ran
        // platform-scoped in SaaS (Epic 31 review, F-high).
        var tenantIdVar = builder.WithVariable<string>("TenantId", "").Persisted();
        // The terminal escalation reason (set just before routing into the escalation leg).
        var escalationReasonVar = builder.WithVariable<string>("EscalationReason", "").Persisted();
        // The real underlying failure detail surfaced on an escalation (never empty).
        var escalationDetailVar = builder.WithVariable<string>("EscalationDetail", "").Persisted();

        // Result variables — activities write directly to these via Output<T>(variable)
        var ciTriggerResultVar = builder.WithVariable<CITriggerResult>("CITriggerResult", default!).Persisted();
        var ciResultsVar = builder.WithVariable<CIResultsPayload>("CIResultsPayload", default!).Persisted();
        var evaluationResultVar = builder.WithVariable<QualityGateResult>("EvaluationResult", default!).Persisted();
        var coverageResultVar = builder.WithVariable<CoverageCheckResult>("CoverageResult", default!).Persisted();
        var lintResultVar = builder.WithVariable<LintCheckResult>("LintResult", default!).Persisted();
        var securityResultVar = builder.WithVariable<SecurityCheckResult>("SecurityResult", default!).Persisted();
        var qualityReportVar = builder.WithVariable<QualityReport>("QualityReport", default!).Persisted();
        var ciResultsFromWaitVar = builder.WithVariable<CIResultsPayload>("CIResultsFromWait", default!).Persisted();
        // The auto-fix runner run (developer / implement-fix, task fix) and what it left on the branch.
        var issueNumberVar = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var fixRunOkVar = builder.WithVariable<bool>("FixRunOk", false).Persisted();
        var fixRunErrorVar = builder.WithVariable<string?>("FixRunError", null).Persisted();
        var fixRunCommitVar = builder.WithVariable<string>("FixRunCommit", "").Persisted();
        var fixRunFilesVar = builder.WithVariable<string>("FixRunFiles", "[]").Persisted();
        var fixRunReportVar = builder.WithVariable<string?>("FixRunReport", null).Persisted();
        var fixFilesCountVar = builder.WithVariable<int>("FixFilesCount", 0).Persisted();
        // The accepted auto-fix commit: CI after the fix counts only when it ran on exactly this.
        var fixCommitVar = builder.WithVariable<string>("FixCommit", "").Persisted();

        // ============================================
        // Step 0: Initialize — read optional maxRetries + tenantId input
        // ============================================
        var initInputs = new SetVariable
        {
            Id = "InitTestingInputs",
            Name = "Init Inputs",
            Variable = maxAttemptsVar,
            Value = new Input<object?>(ctx =>
            {
                // 2026-08-13 (engine-driven E2E run 36): capture the CALLER'S
                // SessionId/Repository/Branch/SkillLevel inputs — every dispatcher
                // (TddWorkflow, CiWithDebugRetry, Debugging, Mentorship) passes
                // them, but nothing ever read them, so the variables kept their
                // defaults: the CI wait suspended with repository="" and the DG-5
                // /elsa/api/ci/waits listing (fail-closed on a blank repository)
                // silently HID the wait — no CI seat could ever resume it and
                // every TDD leg timed out.
                var sid = ctx.GetInput<Guid>("SessionId");
                if (sid != Guid.Empty) sessionIdVar.Set(ctx, sid);
                var repo = ctx.GetInput<string>("Repository");
                if (!string.IsNullOrWhiteSpace(repo)) repositoryVar.Set(ctx, repo);
                var branch = ctx.GetInput<string>("Branch");
                if (!string.IsNullOrWhiteSpace(branch)) branchVar.Set(ctx, branch);
                var skill = ctx.GetInput<int?>("SkillLevel");
                if (skill is > 0) skillLevelVar.Set(ctx, skill.Value);

                // Best-effort tenant tag (callers may not supply it; single-user → empty).
                var tenant = ctx.GetInput<string>("tenantId");
                if (!string.IsNullOrWhiteSpace(tenant)) tenantIdVar.Set(ctx, tenant);

                // The issue the auto-fix run belongs to (the runner commits under it).
                issueNumberVar.Set(ctx, DebugFixRun.IssueNumberFrom(
                    ctx.GetInput<int?>("issueNumber") ?? 0, ctx.GetInput<string>("storyId")));

                var inputMaxRetries = ctx.GetInput<int?>("maxRetries");
                return (object)(inputMaxRetries ?? maxAttemptsVar.Get(ctx));
            })
        };
        initInputs.SetDisplayText("Init Inputs");

        // ============================================
        // Step 1: Trigger CI Pipeline
        // ============================================
        var triggerCI = new TriggerCIActivity
        {
            Id = "TriggerCI",
            Name = "Trigger CI Pipeline",
            SessionId = new(ctx => sessionIdVar.Get(ctx)),
            Repository = new(ctx => repositoryVar.Get(ctx)),
            Branch = new(ctx => branchVar.Get(ctx)),
            Result = new(ciTriggerResultVar)
        };
        triggerCI.SetDisplayText("Trigger CI Pipeline");

        var emitCiTriggered = EmitEvent("EmitCiTriggered", TestingEvents.CiTriggeredSuccess,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx));

        // #4 — fail fast on trigger failure: gate on CITriggerResult.Success. CI_TRIGGERED.SUCCESS
        // is emitted only on the True edge, after the trigger actually succeeded.
        var triggerSucceeded = new FlowDecision(ctx => ciTriggerResultVar.Get(ctx)?.Success == true)
        { Id = "TriggerSucceeded", Name = "CI Trigger Succeeded?" };
        triggerSucceeded.SetDisplayText("CI Trigger Succeeded?");

        // Epic 31 P3 (§4.3 safety net) — the trigger's typed capability_unsupported
        // outcome routes to a DISTINCT terminal (passed=false, ciUnsupported=true)
        // that ci-with-debug-retry propagates upward WITHOUT burning debug retries:
        // an unsupported platform will answer identically on every retry. The
        // cycle-level alternative step (CI.WORKFLOW_DISPATCH.SKIPPED → human
        // merge-approval path) owns the audit event + routing.
        var triggerUnsupported = new FlowDecision(ctx => ciTriggerResultVar.Get(ctx)?.Unsupported == true)
        { Id = "TriggerUnsupported", Name = "CI Dispatch Unsupported?" };
        triggerUnsupported.SetDisplayText("CI Dispatch Unsupported?");

        // ============================================
        // Step 2: Wait for CI results (bookmark + durable timeout)
        // ============================================
        var waitForCI = new WaitForCIResultsActivity
        {
            Id = "WaitForCIResults",
            Name = "Wait for CI Results",
            SessionId = new(ctx => sessionIdVar.Get(ctx)),
            RunId = new(ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "unknown"),
            // DG-5 — the poller needs the repo on the bookmark payload.
            Repository = new(ctx => (string?)repositoryVar.Get(ctx)),
            TimeoutMinutes = new(30),
            Results = new(ciResultsFromWaitVar)
        };
        waitForCI.SetDisplayText("Wait for CI Results");

        // Store CI results into the shared variable via Inline
        var storeCIResults = new SetVariable
        {
            Id = "StoreCIResults",
            Name = "Store CI Results",
            Variable = ciResultsVar,
            Value = new(ctx => (object?)ciResultsFromWaitVar.Get(ctx))
        };
        storeCIResults.SetDisplayText("Store CI Results");

        var emitResultsReceived = EmitEvent("EmitResultsReceived", TestingEvents.ResultsReceived,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.ErrorDetail = new Input<string?>(ctx =>
                {
                    var r = ciResultsVar.Get(ctx);
                    return r == null ? null : $"build={r.BuildPassed}, failedTests={r.FailedTests}/{r.TotalTests}";
                });
            });

        // ============================================
        // Step 3: Evaluate results with outcome-based routing
        // ============================================
        var evaluateResults = new EvaluateResultsActivity
        {
            Id = "EvaluateResults",
            Name = "Evaluate CI Results",
            CIResults = new(ctx => ciResultsVar.Get(ctx)!),
            SkillLevel = new(ctx => skillLevelVar.Get(ctx)),
            ConsecutivePassCount = new(ctx => consecutivePassCountVar.Get(ctx)),
            EvaluationResult = new(evaluationResultVar)
        };
        evaluateResults.SetDisplayText("Evaluate CI Results");

        var emitGateEvaluated = EmitGateEvaluated("EmitGateEvaluated",
            sessionIdVar, repositoryVar, branchVar, tenantIdVar, ciResultsVar,
            evaluationResultVar, attemptNumberVar, maxAttemptsVar, skillLevelVar);
        // Separate GATE.EVALUATED emit for the MajorIssues branch so it can fan out to the
        // auto-fix guard WITHOUT the pass-path emit also routing into both legs (each
        // flowchart activity owns exactly one outbound edge set).
        var emitGateEvaluatedMajor = EmitGateEvaluated("EmitGateEvaluatedMajor",
            sessionIdVar, repositoryVar, branchVar, tenantIdVar, ciResultsVar,
            evaluationResultVar, attemptNumberVar, maxAttemptsVar, skillLevelVar);

        // ============================================
        // AllPass/MinorIssues path: detailed checks
        // ============================================
        var checkCoverage = MakeCoverage("CheckCoverage", "Check Code Coverage", ciResultsVar, skillLevelVar, coverageResultVar);
        var checkLinting = MakeLint("CheckLinting", "Check Linting Rules", ciResultsVar, skillLevelVar, lintResultVar);
        var checkSecurity = MakeSecurity("CheckSecurity", "Check Security Issues", ciResultsVar, skillLevelVar, securityResultVar);
        var generateReport = MakeReport("GenerateQualityReport", "Generate Quality Report",
            sessionIdVar, ciResultsVar, coverageResultVar, lintResultVar, securityResultVar, skillLevelVar, consecutivePassCountVar, qualityReportVar);

        var emitGatePassed = EmitEvent("EmitGatePassed", TestingEvents.GatePassed,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.Score = new Input<double>(ctx => qualityReportVar.Get(ctx)?.OverallScore ?? 0);
                a.SkillLevel = new Input<int>(ctx => skillLevelVar.Get(ctx));
            });

        // ============================================
        // Critical path: same checks, then escalate (no false pass)
        // ============================================
        var checkCoverageCritical = MakeCoverage("CheckCoverageCritical", "Check Coverage (Critical)", ciResultsVar, skillLevelVar, coverageResultVar);
        var checkLintCritical = MakeLint("CheckLintCritical", "Check Lint (Critical)", ciResultsVar, skillLevelVar, lintResultVar);
        var checkSecurityCritical = MakeSecurity("CheckSecurityCritical", "Check Security (Critical)", ciResultsVar, skillLevelVar, securityResultVar);
        var generateReportCritical = MakeReport("GenerateQualityReportCritical", "Generate Report (Critical)",
            sessionIdVar, ciResultsVar, coverageResultVar, lintResultVar, securityResultVar, skillLevelVar, consecutivePassCountVar, qualityReportVar);

        var setReasonCritical = new SetVariable
        {
            Id = "SetReasonCritical", Name = "Set Reason: Critical",
            Variable = escalationReasonVar,
            Value = new Input<object?>(_ => (object)TestingEvents.ReasonCritical)
        };
        setReasonCritical.SetDisplayText("Set Reason: Critical");
        var setDetailCritical = new SetVariable
        {
            Id = "SetDetailCritical", Name = "Set Detail: Critical",
            Variable = escalationDetailVar,
            Value = new Input<object?>(ctx => (object)(evaluationResultVar.Get(ctx)?.Summary ?? "Critical quality-gate failure"))
        };
        setDetailCritical.SetDisplayText("Set Detail: Critical");

        // ============================================
        // MajorIssues path: LLM-mediated GENERATE FIX -> commit -> verify changes
        // ============================================
        var maxAttemptGuard = new FlowDecision(ctx =>
            attemptNumberVar.Get(ctx) < maxAttemptsVar.Get(ctx))
        { Id = "MaxAttemptGuard", Name = "Fix Attempts Remaining?" };
        maxAttemptGuard.SetDisplayText("Fix Attempts Remaining?");

        // The auto-fix is committed to the PR branch by a runner run, so without a repository and
        // a branch there is nothing to fix on: escalate.
        var hasRepoBranch = new FlowDecision(ctx =>
            !string.IsNullOrWhiteSpace(repositoryVar.Get(ctx)) && !string.IsNullOrWhiteSpace(branchVar.Get(ctx)))
        { Id = "HasRepoBranch", Name = "Repository And Branch Given?" };
        hasRepoBranch.SetDisplayText("Repository And Branch Given?");

        // The fix run dispatches under the tenant; without one it cannot run: escalate.
        var hasTenant = new FlowDecision(ctx => Guid.TryParse(tenantIdVar.Get(ctx), out var t) && t != Guid.Empty)
        { Id = "HasTenant", Name = "Tenant Given?" };
        hasTenant.SetDisplayText("Tenant Given?");

        var setReasonNoTenant = SetReason("SetReasonNoTenant", "Set Reason: No Tenant",
            escalationReasonVar, escalationDetailVar,
            _ => TestingEvents.ReasonNoTenant, _ => "no tenant was given, so the auto-fix run could not be dispatched");

        var setReasonNoBranch = SetReason("SetReasonNoBranch", "Set Reason: No Branch",
            escalationReasonVar, escalationDetailVar,
            _ => DebugFixRun.Reason.NoBranch, _ => DebugFixRun.DetailFor(DebugFixRun.Reason.NoBranch));

        // The fix runs in the customer's runner on the PR branch (developer / implement-fix, task
        // fix, plan kind quality-fix), which commits and pushes. Nothing is edited in the API.
        var applyFix = new WaitForAgentRunActivity
        {
            Id = "ApplyFix",
            Name = "Apply Auto-Fix (agent run)",
            // owner/repo, the shape the dispatcher takes (the CI trigger normalizes the same way).
            Repository = new Input<string>(ctx => TriggerCIActivity.NormalizeRepository(repositoryVar.Get(ctx) ?? "")),
            BranchName = new Input<string>(ctx => branchVar.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            Task = new Input<string>(DebugFixRun.FixTask),
            Role = new Input<string?>(AgentRole.Developer.ToWire()),
            Action = new Input<string?>(AgentAction.ImplementFix.ToWire()),
            PlanJson = new Input<string>(ctx => DebugFixRun.QualityFixPlanJson(
                SerializeIssues(evaluationResultVar, ctx),
                evaluationResultVar.Get(ctx)?.Summary,
                attemptNumberVar.Get(ctx))),
            SessionId = new Input<string>(ctx => $"tp-{sessionIdVar.Get(ctx):N}-fix{attemptNumberVar.Get(ctx)}"),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            Success = new Output<bool>(fixRunOkVar),
            ErrorMessage = new Output<string?>(fixRunErrorVar),
            CommitSha = new Output<string>(fixRunCommitVar),
            FilesChangedJson = new Output<string>(fixRunFilesVar),
            ReportJson = new Output<string?>(fixRunReportVar),
        };
        applyFix.SetDisplayText("Apply Auto-Fix (agent run)");

        // Judge the run (DebugFixRun.EvaluateQualityFix): accepted only when it committed changed
        // files and its receipt carries the quality checklist evidence. The receipt is dropped
        // from the persisted state once read.
        var readFix = new SetVariable<string>(fixCommitVar, ctx =>
        {
            // The commit CI ran on before this fix: a run reporting it again pushed nothing new.
            var v = DebugFixRun.EvaluateQualityFix(
                fixRunOkVar.Get(ctx), fixRunCommitVar.Get(ctx), fixRunFilesVar.Get(ctx), fixRunReportVar.Get(ctx),
                ciResultsVar.Get(ctx)?.HeadSha);
            fixRunReportVar.Set(ctx, null);
            fixFilesCountVar.Set(ctx, v.FilesChanged.Count);
            if (v.Accepted) return v.CommitSha;
            escalationReasonVar.Set(ctx, v.Reason);
            var runError = fixRunErrorVar.Get(ctx);
            escalationDetailVar.Set(ctx, string.IsNullOrWhiteSpace(runError) || v.Reason != DebugFixRun.Reason.FixRunFailed
                ? v.Detail
                : $"{v.Detail}: {Cap(runError, 500)}");
            return "";
        })
        { Id = "ReadFix", Name = "Read Auto-Fix Run" };
        readFix.SetDisplayText("Read Auto-Fix Run");

        // An auto-fix with no accepted commit is a failure, never a pass: only a commit goes to CI.
        var fixAccepted = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(fixCommitVar.Get(ctx)))
        { Id = "FixAccepted", Name = "Auto-Fix Committed?" };
        fixAccepted.SetDisplayText("Auto-Fix Committed?");

        var emitAutofixCommitted = EmitEvent("EmitAutofixCommitted", TestingEvents.AutofixCommitted,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.FilesChanged = new Input<int>(ctx => fixFilesCountVar.Get(ctx));
                a.CommitSha = new Input<string?>(ctx => fixCommitVar.Get(ctx));
            });

        var emitAutofixRejected = EmitEvent("EmitAutofixRejected", TestingEvents.AutofixRejected,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.FilesChanged = new Input<int>(ctx => fixFilesCountVar.Get(ctx));
                a.CommitSha = new Input<string?>(ctx => fixRunCommitVar.Get(ctx));
                a.EscalationReason = new Input<string?>(ctx => escalationReasonVar.Get(ctx));
                a.ErrorDetail = new Input<string?>(ctx => escalationDetailVar.Get(ctx));
            });

        var updateCodeIndex = new UpdateCodeIndexActivity
        {
            Id = "UpdateCodeIndex",
            Name = "Update Code Index",
            ChangedFilesJson = new Input<string?>(ctx => fixRunFilesVar.Get(ctx)),
            RepositoryPath = new Input<string?>(ctx => repositoryVar.Get(ctx))
        };
        updateCodeIndex.SetDisplayText("Update Code Index");

        var incrementAttempt = new SetVariable<int>(attemptNumberVar, ctx =>
            attemptNumberVar.Get(ctx) + 1)
        {
            Id = "IncrementAttempt",
            Name = "Increment Fix Attempt"
        };
        incrementAttempt.SetDisplayText("Increment Fix Attempt");

        var reTriggerCI = new TriggerCIActivity
        {
            Id = "ReTriggerCI",
            Name = "Re-Trigger CI After Fix",
            SessionId = new(ctx => sessionIdVar.Get(ctx)),
            Repository = new(ctx => repositoryVar.Get(ctx)),
            Branch = new(ctx => branchVar.Get(ctx)),
            Result = new(ciTriggerResultVar)
        };
        reTriggerCI.SetDisplayText("Re-Trigger CI After Fix");

        var emitReCiTriggered = EmitEvent("EmitReCiTriggered", TestingEvents.CiTriggeredSuccess,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx));

        var reTriggerSucceeded = new FlowDecision(ctx => ciTriggerResultVar.Get(ctx)?.Success == true)
        { Id = "ReTriggerSucceeded", Name = "Re-Trigger Succeeded?" };
        reTriggerSucceeded.SetDisplayText("Re-Trigger Succeeded?");

        var waitForCIRetry = new WaitForCIResultsActivity
        {
            Id = "WaitForCIResultsRetry",
            Name = "Wait for CI Results (Retry)",
            SessionId = new(ctx => sessionIdVar.Get(ctx)),
            RunId = new(ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "unknown"),
            // DG-5 — the poller needs the repo on the bookmark payload.
            Repository = new(ctx => (string?)repositoryVar.Get(ctx)),
            TimeoutMinutes = new(30),
            Results = new(ciResultsFromWaitVar)
        };
        waitForCIRetry.SetDisplayText("Wait for CI Results (Retry)");

        var storeRetryResults = new SetVariable
        {
            Id = "StoreRetryResults",
            Name = "Store Retry CI Results",
            Variable = ciResultsVar,
            Value = new(ctx => (object?)ciResultsFromWaitVar.Get(ctx))
        };
        storeRetryResults.SetDisplayText("Store Retry CI Results");

        // The commit each CI run ran on, as the headSha output (empty when the platform did not
        // report it). The debugging workflow checks it is the fix commit before it resolves.
        var setOutputHeadSha = MakeOutput("SetOutputHeadSha", "headSha",
            ctx => (object)(ciResultsVar.Get(ctx)?.HeadSha ?? ""));
        var setOutputRetryHeadSha = MakeOutput("SetOutputRetryHeadSha", "headSha",
            ctx => (object)(ciResultsVar.Get(ctx)?.HeadSha ?? ""));
        // The platform's own verdict for the run (success, failure, cancelled, ...). Debugging
        // judges a fix by it, not by the quality gate: the CI wait carries no coverage numbers.
        var setOutputCiConclusion = MakeOutput("SetOutputCiConclusion", "ciConclusion",
            ctx => (object)(ciResultsVar.Get(ctx)?.Status ?? ""));
        var setOutputRetryCiConclusion = MakeOutput("SetOutputRetryCiConclusion", "ciConclusion",
            ctx => (object)(ciResultsVar.Get(ctx)?.Status ?? ""));

        var emitRetryResultsReceived = EmitEvent("EmitRetryResultsReceived", TestingEvents.ResultsReceived,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx));

        // CI after the fix counts only when it ran on exactly the fix commit (DebugFixRun.CiRanOn):
        // a pass on some other commit verifies nothing.
        var retryRanOnFix = new FlowDecision(ctx =>
            DebugFixRun.CiRanOn(ciResultsVar.Get(ctx)?.HeadSha, fixCommitVar.Get(ctx)))
        { Id = "RetryRanOnFixCommit", Name = "CI Ran On The Fix Commit?" };
        retryRanOnFix.SetDisplayText("CI Ran On The Fix Commit?");

        var setReasonShaMismatch = SetReason("SetReasonShaMismatch", "Set Reason: CI On Another Commit",
            escalationReasonVar, escalationDetailVar,
            _ => DebugFixRun.Reason.CiShaMismatch,
            ctx =>
            {
                var ran = ciResultsVar.Get(ctx)?.HeadSha;
                return string.IsNullOrWhiteSpace(ran)
                    ? $"CI did not report its commit, so it is not known to have run on the fix commit {Short(fixCommitVar.Get(ctx))}"
                    : $"CI ran on {Short(ran)}, not on the fix commit {Short(fixCommitVar.Get(ctx))}";
            });

        var evaluateRetryResults = new EvaluateResultsActivity
        {
            Id = "EvaluateRetryResults",
            Name = "Evaluate Retry Results",
            CIResults = new(ctx => ciResultsVar.Get(ctx)!),
            SkillLevel = new(ctx => skillLevelVar.Get(ctx)),
            ConsecutivePassCount = new(ctx => consecutivePassCountVar.Get(ctx)),
            EvaluationResult = new(evaluationResultVar)
        };
        evaluateRetryResults.SetDisplayText("Evaluate Retry Results");

        var emitRetryGateEvaluated = EmitGateEvaluated("EmitRetryGateEvaluated",
            sessionIdVar, repositoryVar, branchVar, tenantIdVar, ciResultsVar,
            evaluationResultVar, attemptNumberVar, maxAttemptsVar, skillLevelVar);
        var emitRetryGateEvaluatedMajor = EmitGateEvaluated("EmitRetryGateEvaluatedMajor",
            sessionIdVar, repositoryVar, branchVar, tenantIdVar, ciResultsVar,
            evaluationResultVar, attemptNumberVar, maxAttemptsVar, skillLevelVar);

        // Retry pass path: detailed checks
        var checkCoverageRetry = MakeCoverage("CheckCoverageRetry", "Check Coverage (Retry)", ciResultsVar, skillLevelVar, coverageResultVar);
        var checkLintRetry = MakeLint("CheckLintRetry", "Check Lint (Retry)", ciResultsVar, skillLevelVar, lintResultVar);
        var checkSecurityRetry = MakeSecurity("CheckSecurityRetry", "Check Security (Retry)", ciResultsVar, skillLevelVar, securityResultVar);
        var generateRetryReport = MakeReport("GenerateQualityReportRetry", "Generate Report (Retry)",
            sessionIdVar, ciResultsVar, coverageResultVar, lintResultVar, securityResultVar, skillLevelVar, consecutivePassCountVar, qualityReportVar);

        var emitRetryGatePassed = EmitEvent("EmitRetryGatePassed", TestingEvents.GatePassed,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.Score = new Input<double>(ctx => qualityReportVar.Get(ctx)?.OverallScore ?? 0);
                a.SkillLevel = new Input<int>(ctx => skillLevelVar.Get(ctx));
            });

        // Retry Critical / exhaustion escalation reason setters
        var setReasonRetryCritical = new SetVariable
        {
            Id = "SetReasonRetryCritical", Name = "Set Reason: Retry Critical",
            Variable = escalationReasonVar,
            Value = new Input<object?>(_ => (object)TestingEvents.ReasonCritical)
        };
        setReasonRetryCritical.SetDisplayText("Set Reason: Retry Critical");
        var setDetailRetryCritical = new SetVariable
        {
            Id = "SetDetailRetryCritical", Name = "Set Detail: Retry Critical",
            Variable = escalationDetailVar,
            Value = new Input<object?>(ctx => (object)(evaluationResultVar.Get(ctx)?.Summary ?? "Critical quality-gate failure on retry"))
        };
        setDetailRetryCritical.SetDisplayText("Set Detail: Retry Critical");

        var setReasonExhausted = new SetVariable
        {
            Id = "SetReasonExhausted", Name = "Set Reason: Retry Exhausted",
            Variable = escalationReasonVar,
            Value = new Input<object?>(_ => (object)TestingEvents.ReasonRetryExhausted)
        };
        setReasonExhausted.SetDisplayText("Set Reason: Retry Exhausted");
        var setDetailExhausted = new SetVariable
        {
            Id = "SetDetailExhausted", Name = "Set Detail: Retry Exhausted",
            Variable = escalationDetailVar,
            Value = new Input<object?>(ctx => (object)$"Auto-fix did not converge after {attemptNumberVar.Get(ctx)}/{maxAttemptsVar.Get(ctx)} attempt(s): {evaluationResultVar.Get(ctx)?.Summary ?? "major issues remain"}")
        };
        setDetailExhausted.SetDisplayText("Set Detail: Retry Exhausted");

        // ci-timeout / ci-trigger-failed reason setters
        var setReasonTimeout = new SetVariable
        {
            Id = "SetReasonTimeout", Name = "Set Reason: CI Timeout",
            Variable = escalationReasonVar,
            Value = new Input<object?>(_ => (object)TestingEvents.ReasonCiTimeout)
        };
        setReasonTimeout.SetDisplayText("Set Reason: CI Timeout");
        var setDetailTimeout = new SetVariable
        {
            Id = "SetDetailTimeout", Name = "Set Detail: CI Timeout",
            Variable = escalationDetailVar,
            Value = new Input<object?>(_ => (object)"CI did not report results before the timeout deadline")
        };
        setDetailTimeout.SetDisplayText("Set Detail: CI Timeout");

        var emitCiTimedOut = EmitEvent("EmitCiTimedOut", TestingEvents.CiTimedOut,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.ErrorDetail = new Input<string?>(_ => "CI wait timed out");
            });

        var setReasonTriggerFailed = new SetVariable
        {
            Id = "SetReasonTriggerFailed", Name = "Set Reason: Trigger Failed",
            Variable = escalationReasonVar,
            Value = new Input<object?>(_ => (object)TestingEvents.ReasonCiTriggerFailed)
        };
        setReasonTriggerFailed.SetDisplayText("Set Reason: Trigger Failed");
        var setDetailTriggerFailed = new SetVariable
        {
            Id = "SetDetailTriggerFailed", Name = "Set Detail: Trigger Failed",
            Variable = escalationDetailVar,
            Value = new Input<object?>(ctx => (object)(ciTriggerResultVar.Get(ctx)?.Error ?? "CI trigger failed"))
        };
        setDetailTriggerFailed.SetDisplayText("Set Detail: Trigger Failed");

        var emitCiTriggerFailed = EmitEvent("EmitCiTriggerFailed", TestingEvents.CiTriggeredFailed,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciTriggerResultVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.EscalationReason = new Input<string?>(_ => TestingEvents.ReasonCiTriggerFailed);
                a.ErrorDetail = new Input<string?>(ctx => ciTriggerResultVar.Get(ctx)?.Error ?? "CI trigger failed");
            });

        // ============================================
        // GATE FAILED — CI passed, but a coverage, lint or security number it REPORTED is below
        // the bar. Numbers CI did not report never get here (they are "not reported", not 0).
        // ============================================
        var reportPassed = new FlowDecision(ctx => qualityReportVar.Get(ctx)?.Passed == true)
        { Id = "ReportPassed", Name = "Quality Report Passed?" };
        reportPassed.SetDisplayText("Quality Report Passed?");
        var retryReportPassed = new FlowDecision(ctx => qualityReportVar.Get(ctx)?.Passed == true)
        { Id = "RetryReportPassed", Name = "Quality Report Passed (Retry)?" };
        retryReportPassed.SetDisplayText("Quality Report Passed (Retry)?");

        var setReasonGateFailed = SetReason("SetReasonGateFailed", "Set Reason: Quality Gate Failed",
            escalationReasonVar, escalationDetailVar,
            _ => TestingEvents.ReasonQualityGateFailed,
            ctx => DescribeGateFailure(qualityReportVar.Get(ctx)));

        var emitGateFailed = EmitEvent("EmitGateFailed", TestingEvents.GateFailed,
            sessionIdVar, repositoryVar, branchVar, tenantIdVar,
            runId: ctx => ciResultsVar.Get(ctx)?.RunId ?? "",
            attempt: ctx => attemptNumberVar.Get(ctx),
            maxAttempts: ctx => maxAttemptsVar.Get(ctx),
            configure: (a, _) =>
            {
                a.Score = new Input<double>(ctx => qualityReportVar.Get(ctx)?.OverallScore ?? -1);
                a.SkillLevel = new Input<int>(ctx => skillLevelVar.Get(ctx));
                a.EscalationReason = new Input<string?>(ctx => escalationReasonVar.Get(ctx));
                a.ErrorDetail = new Input<string?>(ctx => escalationDetailVar.Get(ctx));
                a.NotReported = new Input<string?>(ctx => string.Join(",", qualityReportVar.Get(ctx)?.NotReported ?? new List<string>()));
            });

        var setOutputGateFailedReport = MakeOutput("SetOutputGateFailedReport", "qualityReport",
            ctx => (object)JsonSerializer.Serialize(qualityReportVar.Get(ctx)));
        var setOutputGateFailedPassed = MakeOutput("SetOutputGateFailedPassed", "passed", _ => (object)false);
        var setOutputGateFailedFeedback = MakeOutput("SetOutputGateFailedFeedback", "teachingFeedback",
            ctx => (object)(qualityReportVar.Get(ctx)?.TeachingFeedback ?? escalationDetailVar.Get(ctx) ?? ""));
        var setOutputGateFailedEscalated = MakeOutput("SetOutputGateFailedEscalated", "escalated", _ => (object)false);
        var setOutputGateFailedReason = MakeOutput("SetOutputGateFailedReason", "escalationReason",
            ctx => (object)escalationReasonVar.Get(ctx));
        var finishGateFailed = new Finish { Id = "FinishGateFailed", Name = "Complete: Quality Gate Failed" };
        finishGateFailed.SetDisplayText("Complete: Quality Gate Failed");

        // ============================================
        // ESCALATION TERMINAL — mandatory after the bounded retry budget / on any hard
        // failure. Emits GATE.ESCALATED + sets escalated/escalationReason outputs so the
        // parent loop can route to a human gate. LOUD, never a silent give-up.
        // ============================================
        var emitGateEscalated = new EmitTestingEventActivity
        {
            Id = "EmitGateEscalated", Name = "Emit GATE.ESCALATED",
            EventType = new Input<string>(_ => TestingEvents.GateEscalated),
            SessionId = new Input<string?>(ctx => sessionIdVar.Get(ctx).ToString()),
            Repository = new Input<string?>(ctx => repositoryVar.Get(ctx)),
            Branch = new Input<string?>(ctx => branchVar.Get(ctx)),
            RunId = new Input<string?>(ctx => ciResultsVar.Get(ctx)?.RunId ?? ""),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            Attempt = new Input<int>(ctx => attemptNumberVar.Get(ctx)),
            MaxAttempts = new Input<int>(ctx => maxAttemptsVar.Get(ctx)),
            Outcome = new Input<string?>(ctx => evaluationResultVar.Get(ctx)?.Outcome.ToString()),
            EscalationReason = new Input<string?>(ctx => escalationReasonVar.Get(ctx)),
            ErrorDetail = new Input<string?>(ctx => escalationDetailVar.Get(ctx)),
        };
        emitGateEscalated.SetDisplayText("Emit GATE.ESCALATED");

        // ============================================
        // SetOutput activities (expose workflow outputs before each Finish)
        // ============================================
        var setOutputPassReport = MakeOutput("SetOutputPassReport", "qualityReport",
            ctx => (object)JsonSerializer.Serialize(qualityReportVar.Get(ctx)));
        var setOutputPassPassed = MakeOutput("SetOutputPassPassed", "passed",
            ctx => (object)(qualityReportVar.Get(ctx)?.Passed ?? true));
        var setOutputPassFeedback = MakeOutput("SetOutputPassFeedback", "teachingFeedback",
            ctx => (object)(qualityReportVar.Get(ctx)?.TeachingFeedback ?? ""));
        var setOutputPassEscalated = MakeOutput("SetOutputPassEscalated", "escalated", _ => (object)false);
        var setOutputPassReason = MakeOutput("SetOutputPassReason", "escalationReason", _ => (object)"");

        var setOutputRetryPassReport = MakeOutput("SetOutputRetryPassReport", "qualityReport",
            ctx => (object)JsonSerializer.Serialize(qualityReportVar.Get(ctx)));
        var setOutputRetryPassPassed = MakeOutput("SetOutputRetryPassPassed", "passed",
            ctx => (object)(qualityReportVar.Get(ctx)?.Passed ?? true));
        var setOutputRetryPassFeedback = MakeOutput("SetOutputRetryPassFeedback", "teachingFeedback",
            ctx => (object)(qualityReportVar.Get(ctx)?.TeachingFeedback ?? ""));
        var setOutputRetryPassEscalated = MakeOutput("SetOutputRetryPassEscalated", "escalated", _ => (object)false);
        var setOutputRetryPassReason = MakeOutput("SetOutputRetryPassReason", "escalationReason", _ => (object)"");
        var setOutputRetryPassFixCommit = MakeOutput("SetOutputRetryPassFixCommit", "fixCommitSha",
            ctx => (object)(fixCommitVar.Get(ctx) ?? ""));

        // Escalation/fail outputs — passed is ALWAYS false here (no false success).
        var setOutputFailReport = MakeOutput("SetOutputFailReport", "qualityReport",
            ctx => (object)JsonSerializer.Serialize(qualityReportVar.Get(ctx)));
        var setOutputFailPassed = MakeOutput("SetOutputFailPassed", "passed", _ => (object)false);
        var setOutputFailFeedback = MakeOutput("SetOutputFailFeedback", "teachingFeedback",
            ctx => (object)(qualityReportVar.Get(ctx)?.TeachingFeedback
                ?? $"Quality gate escalated to human review: {escalationDetailVar.Get(ctx)}"));
        var setOutputFailEscalated = MakeOutput("SetOutputFailEscalated", "escalated", _ => (object)true);
        var setOutputFailReason = MakeOutput("SetOutputFailReason", "escalationReason",
            ctx => (object)escalationReasonVar.Get(ctx));

        // ============================================
        // Finish activities
        // ============================================
        var finishPass = new Finish { Id = "FinishPass", Name = "Complete: Tests Passed" };
        finishPass.SetDisplayText("Complete: Tests Passed");
        var finishFail = new Finish { Id = "FinishFail", Name = "Complete: Escalated" };
        finishFail.SetDisplayText("Complete: Escalated");
        var finishRetryPass = new Finish { Id = "FinishRetryPass", Name = "Complete: Tests Passed After Retry" };
        finishRetryPass.SetDisplayText("Complete: Tests Passed After Retry");

        // Epic 31 P3 — the CI-unsupported terminal (never a pass, never an
        // escalation: the parent routes it to the §4 alternative step).
        var setOutputUnsupportedPassed = MakeOutput("SetOutputUnsupportedPassed", "passed", _ => (object)false);
        var setOutputUnsupportedFlag = MakeOutput("SetOutputUnsupportedFlag", "ciUnsupported", _ => (object)true);
        var setOutputUnsupportedEscalated = MakeOutput("SetOutputUnsupportedEscalated", "escalated", _ => (object)false);
        var setOutputUnsupportedReason = MakeOutput("SetOutputUnsupportedReason", "escalationReason",
            ctx => (object)(ciTriggerResultVar.Get(ctx)?.Error ?? "capability_unsupported: the platform cannot dispatch CI"));
        var finishUnsupported = new Finish { Id = "FinishCiUnsupported", Name = "Complete: CI Unsupported" };
        finishUnsupported.SetDisplayText("Complete: CI Unsupported");

        // ============================================
        // Build the Flowchart
        // ============================================
        var flowchart = new Flowchart { Id = "TestingPipelineFlowchart", Name = "Testing Pipeline Flowchart" };
        flowchart.SetDisplayText("Testing Pipeline Flowchart");

        var allActivities = new IActivity[]
        {
            initInputs,
            triggerCI, triggerSucceeded, emitCiTriggered,
            waitForCI, storeCIResults, setOutputHeadSha, setOutputCiConclusion, emitResultsReceived, evaluateResults, emitGateEvaluated, emitGateEvaluatedMajor,
            // AllPass/MinorIssues pass path
            checkCoverage, checkLinting, checkSecurity, generateReport, reportPassed, emitGatePassed,
            setOutputPassReport, setOutputPassPassed, setOutputPassFeedback, setOutputPassEscalated, setOutputPassReason, finishPass,
            // Critical path
            checkCoverageCritical, checkLintCritical, checkSecurityCritical, generateReportCritical,
            setReasonCritical, setDetailCritical,
            // MajorIssues auto-fix loop
            maxAttemptGuard, hasRepoBranch, setReasonNoBranch, hasTenant, setReasonNoTenant, applyFix, readFix, fixAccepted,
            emitAutofixCommitted, emitAutofixRejected,
            updateCodeIndex, incrementAttempt, reTriggerCI, reTriggerSucceeded, emitReCiTriggered,
            waitForCIRetry, storeRetryResults, setOutputRetryHeadSha, setOutputRetryCiConclusion, emitRetryResultsReceived,
            retryRanOnFix, setReasonShaMismatch,
            evaluateRetryResults, emitRetryGateEvaluated, emitRetryGateEvaluatedMajor,
            // Retry pass path
            checkCoverageRetry, checkLintRetry, checkSecurityRetry, generateRetryReport, retryReportPassed, emitRetryGatePassed,
            setOutputRetryPassReport, setOutputRetryPassPassed, setOutputRetryPassFeedback, setOutputRetryPassEscalated, setOutputRetryPassReason,
            setOutputRetryPassFixCommit, finishRetryPass,
            // Quality gate failed on reported numbers
            setReasonGateFailed, emitGateFailed, setOutputGateFailedReport, setOutputGateFailedPassed,
            setOutputGateFailedFeedback, setOutputGateFailedEscalated, setOutputGateFailedReason, finishGateFailed,
            // Escalation reason setters + terminal
            setReasonRetryCritical, setDetailRetryCritical, setReasonExhausted, setDetailExhausted,
            setReasonTimeout, setDetailTimeout, emitCiTimedOut,
            setReasonTriggerFailed, setDetailTriggerFailed, emitCiTriggerFailed,
            triggerUnsupported, setOutputUnsupportedPassed, setOutputUnsupportedFlag,
            setOutputUnsupportedEscalated, setOutputUnsupportedReason, finishUnsupported,
            emitGateEscalated,
            setOutputFailReport, setOutputFailPassed, setOutputFailFeedback, setOutputFailEscalated, setOutputFailReason, finishFail,
        };

        foreach (var activity in allActivities)
            flowchart.Activities.Add(activity);

        // ============================================
        // Wire connections
        // ============================================

        // Init -> Trigger -> trigger gate (the success event is emitted only on the True edge)
        Connect(flowchart, initInputs, triggerCI);
        Connect(flowchart, triggerCI, triggerSucceeded);
        // Trigger failed -> §4.3 typed-unsupported check FIRST (exact-code
        // match set by TriggerCIActivity), then the ordinary escalate chain.
        Connect(flowchart, triggerSucceeded, triggerUnsupported, "False");
        Connect(flowchart, triggerUnsupported, setOutputUnsupportedPassed, "True");
        Connect(flowchart, setOutputUnsupportedPassed, setOutputUnsupportedFlag);
        Connect(flowchart, setOutputUnsupportedFlag, setOutputUnsupportedEscalated);
        Connect(flowchart, setOutputUnsupportedEscalated, setOutputUnsupportedReason);
        Connect(flowchart, setOutputUnsupportedReason, finishUnsupported);
        Connect(flowchart, triggerUnsupported, setReasonTriggerFailed, "False");
        Connect(flowchart, setReasonTriggerFailed, setDetailTriggerFailed);
        Connect(flowchart, setDetailTriggerFailed, emitCiTriggerFailed);
        Connect(flowchart, emitCiTriggerFailed, emitGateEscalated);
        // Trigger ok -> emit CI_TRIGGERED.SUCCESS -> wait
        Connect(flowchart, triggerSucceeded, emitCiTriggered, "True");
        Connect(flowchart, emitCiTriggered, waitForCI);

        // Wait Received -> store -> emit -> evaluate -> emit gate
        Connect(flowchart, waitForCI, storeCIResults, "Received");
        Connect(flowchart, storeCIResults, setOutputHeadSha);
        Connect(flowchart, setOutputHeadSha, setOutputCiConclusion);
        Connect(flowchart, setOutputCiConclusion, emitResultsReceived);
        Connect(flowchart, emitResultsReceived, evaluateResults);
        Connect(flowchart, evaluateResults, emitGateEvaluated, "AllPass");
        Connect(flowchart, evaluateResults, emitGateEvaluated, "MinorIssues");
        // Wait Timeout -> escalate (ci-timeout)
        Connect(flowchart, waitForCI, setReasonTimeout, "Timeout");
        Connect(flowchart, setReasonTimeout, setDetailTimeout);
        Connect(flowchart, setDetailTimeout, emitCiTimedOut);
        Connect(flowchart, emitCiTimedOut, emitGateEscalated);

        // AllPass/MinorIssues -> checks -> report -> emit PASSED -> outputs -> finish
        Connect(flowchart, emitGateEvaluated, checkCoverage);
        Connect(flowchart, checkCoverage, checkLinting);
        Connect(flowchart, checkLinting, checkSecurity);
        Connect(flowchart, checkSecurity, generateReport);
        Connect(flowchart, generateReport, reportPassed);
        Connect(flowchart, reportPassed, emitGatePassed, "True");
        Connect(flowchart, reportPassed, setReasonGateFailed, "False");
        Connect(flowchart, emitGatePassed, setOutputPassReport);
        Connect(flowchart, setOutputPassReport, setOutputPassPassed);
        Connect(flowchart, setOutputPassPassed, setOutputPassFeedback);
        Connect(flowchart, setOutputPassFeedback, setOutputPassEscalated);
        Connect(flowchart, setOutputPassEscalated, setOutputPassReason);
        Connect(flowchart, setOutputPassReason, finishPass);

        // Critical -> emit gate -> checks -> report -> reason -> escalate
        var emitGateEvaluatedCritical = EmitGateEvaluated("EmitGateEvaluatedCritical",
            sessionIdVar, repositoryVar, branchVar, tenantIdVar, ciResultsVar,
            evaluationResultVar, attemptNumberVar, maxAttemptsVar, skillLevelVar);
        flowchart.Activities.Add(emitGateEvaluatedCritical);
        Connect(flowchart, evaluateResults, emitGateEvaluatedCritical, "Critical");
        Connect(flowchart, emitGateEvaluatedCritical, checkCoverageCritical);
        Connect(flowchart, checkCoverageCritical, checkLintCritical);
        Connect(flowchart, checkLintCritical, checkSecurityCritical);
        Connect(flowchart, checkSecurityCritical, generateReportCritical);
        Connect(flowchart, generateReportCritical, setReasonCritical);
        Connect(flowchart, setReasonCritical, setDetailCritical);
        Connect(flowchart, setDetailCritical, emitGateEscalated);

        // MajorIssues -> emit gate (major) -> guard
        Connect(flowchart, evaluateResults, emitGateEvaluatedMajor, "MajorIssues");
        Connect(flowchart, emitGateEvaluatedMajor, maxAttemptGuard);

        // Guard True (budget left) -> repo+branch? -> fix run on the branch -> judge it
        Connect(flowchart, maxAttemptGuard, hasRepoBranch, "True");
        Connect(flowchart, hasRepoBranch, hasTenant, "True");
        Connect(flowchart, hasTenant, applyFix, "True");
        Connect(flowchart, hasTenant, setReasonNoTenant, "False");
        Connect(flowchart, setReasonNoTenant, emitAutofixRejected);
        Connect(flowchart, hasRepoBranch, setReasonNoBranch, "False");
        Connect(flowchart, setReasonNoBranch, emitAutofixRejected);
        Connect(flowchart, applyFix, readFix, WaitForAgentRunActivity.OutcomeReceived);
        Connect(flowchart, applyFix, readFix, WaitForAgentRunActivity.OutcomeTimeout);
        Connect(flowchart, applyFix, readFix, WaitForAgentRunActivity.OutcomeFailed);
        Connect(flowchart, readFix, fixAccepted);
        // Committed and accepted -> emit committed -> index -> increment -> re-trigger
        Connect(flowchart, fixAccepted, emitAutofixCommitted, "True");
        Connect(flowchart, emitAutofixCommitted, updateCodeIndex);
        Connect(flowchart, updateCodeIndex, incrementAttempt);
        Connect(flowchart, incrementAttempt, reTriggerCI);
        Connect(flowchart, reTriggerCI, reTriggerSucceeded);
        // Re-trigger failed -> escalate (ci-trigger-failed); ok -> emit -> wait
        Connect(flowchart, reTriggerSucceeded, setReasonTriggerFailed, "False");
        Connect(flowchart, reTriggerSucceeded, emitReCiTriggered, "True");
        Connect(flowchart, emitReCiTriggered, waitForCIRetry);
        // No accepted commit (run failed, nothing committed, no evidence, masking) -> escalate
        Connect(flowchart, fixAccepted, emitAutofixRejected, "False");
        Connect(flowchart, emitAutofixRejected, emitGateEscalated);
        // Guard False (exhausted) -> reason -> escalate
        Connect(flowchart, maxAttemptGuard, setReasonExhausted, "False");
        Connect(flowchart, setReasonExhausted, setDetailExhausted);
        Connect(flowchart, setDetailExhausted, emitGateEscalated);

        // Retry wait Received -> store -> emit -> evaluate -> emit gate
        Connect(flowchart, waitForCIRetry, storeRetryResults, "Received");
        Connect(flowchart, storeRetryResults, setOutputRetryHeadSha);
        Connect(flowchart, setOutputRetryHeadSha, setOutputRetryCiConclusion);
        Connect(flowchart, setOutputRetryCiConclusion, emitRetryResultsReceived);
        // CI must have run on exactly the fix commit, else escalate (ci-sha-mismatch).
        Connect(flowchart, emitRetryResultsReceived, retryRanOnFix);
        Connect(flowchart, retryRanOnFix, evaluateRetryResults, "True");
        Connect(flowchart, retryRanOnFix, setReasonShaMismatch, "False");
        Connect(flowchart, setReasonShaMismatch, emitGateEscalated);
        Connect(flowchart, evaluateRetryResults, emitRetryGateEvaluated, "AllPass");
        Connect(flowchart, evaluateRetryResults, emitRetryGateEvaluated, "MinorIssues");
        // Retry wait Timeout -> escalate (ci-timeout)
        Connect(flowchart, waitForCIRetry, setReasonTimeout, "Timeout");

        // Retry pass path
        Connect(flowchart, emitRetryGateEvaluated, checkCoverageRetry);
        Connect(flowchart, checkCoverageRetry, checkLintRetry);
        Connect(flowchart, checkLintRetry, checkSecurityRetry);
        Connect(flowchart, checkSecurityRetry, generateRetryReport);
        Connect(flowchart, generateRetryReport, retryReportPassed);
        Connect(flowchart, retryReportPassed, emitRetryGatePassed, "True");
        Connect(flowchart, retryReportPassed, setReasonGateFailed, "False");
        Connect(flowchart, emitRetryGatePassed, setOutputRetryPassReport);
        Connect(flowchart, setOutputRetryPassReport, setOutputRetryPassPassed);
        Connect(flowchart, setOutputRetryPassPassed, setOutputRetryPassFeedback);
        Connect(flowchart, setOutputRetryPassFeedback, setOutputRetryPassEscalated);
        Connect(flowchart, setOutputRetryPassEscalated, setOutputRetryPassReason);
        Connect(flowchart, setOutputRetryPassReason, setOutputRetryPassFixCommit);
        Connect(flowchart, setOutputRetryPassFixCommit, finishRetryPass);

        // Quality gate failed on reported numbers -> GATE.FAILED -> outputs -> finish
        Connect(flowchart, setReasonGateFailed, emitGateFailed);
        Connect(flowchart, emitGateFailed, setOutputGateFailedReport);
        Connect(flowchart, setOutputGateFailedReport, setOutputGateFailedPassed);
        Connect(flowchart, setOutputGateFailedPassed, setOutputGateFailedFeedback);
        Connect(flowchart, setOutputGateFailedFeedback, setOutputGateFailedEscalated);
        Connect(flowchart, setOutputGateFailedEscalated, setOutputGateFailedReason);
        Connect(flowchart, setOutputGateFailedReason, finishGateFailed);

        // Retry MajorIssues -> emit gate (major) -> guard (loop)
        Connect(flowchart, evaluateRetryResults, emitRetryGateEvaluatedMajor, "MajorIssues");
        Connect(flowchart, emitRetryGateEvaluatedMajor, maxAttemptGuard);
        // Retry Critical -> reason -> escalate
        Connect(flowchart, evaluateRetryResults, setReasonRetryCritical, "Critical");
        Connect(flowchart, setReasonRetryCritical, setDetailRetryCritical);
        Connect(flowchart, setDetailRetryCritical, emitGateEscalated);

        // Escalation terminal -> fail outputs -> finish
        Connect(flowchart, emitGateEscalated, setOutputFailReport);
        Connect(flowchart, setOutputFailReport, setOutputFailPassed);
        Connect(flowchart, setOutputFailPassed, setOutputFailFeedback);
        Connect(flowchart, setOutputFailFeedback, setOutputFailEscalated);
        Connect(flowchart, setOutputFailEscalated, setOutputFailReason);
        Connect(flowchart, setOutputFailReason, finishFail);

        // Every convergence point joins mutually exclusive branches (escalation reasons, the two
        // CI waits' timeouts, the two gate-failed paths), so each proceeds on the first branch.
        // Without this Elsa's implicit WaitAll join would never run them (see FlowJoins).
        // FlowGraph tells forward from backward edges from the start node, so it must be set first.
        flowchart.Start = initInputs;
        var graph = new FlowGraph(flowchart.Connections, flowchart.Start);
        FlowJoins.WaitAny(flowchart, flowchart.Activities
            .Where(a => graph.GetForwardInboundConnections(a).Count >= 2).ToArray());

        builder.Root = flowchart;
    }

    // ================================================================
    // Activity factory helpers (keep the Build method readable)
    // ================================================================

    private static CheckCoverageActivity MakeCoverage(string id, string name,
        Variable<CIResultsPayload> ci, Variable<int> skill, Variable<CoverageCheckResult> result)
    {
        var a = new CheckCoverageActivity
        {
            Id = id, Name = name,
            CIResults = new(ctx => ci.Get(ctx)!),
            SkillLevel = new(ctx => skill.Get(ctx)),
            Result = new(result)
        };
        a.SetDisplayText(name);
        return a;
    }

    private static CheckLintingActivity MakeLint(string id, string name,
        Variable<CIResultsPayload> ci, Variable<int> skill, Variable<LintCheckResult> result)
    {
        var a = new CheckLintingActivity
        {
            Id = id, Name = name,
            CIResults = new(ctx => ci.Get(ctx)!),
            SkillLevel = new(ctx => skill.Get(ctx)),
            Result = new(result)
        };
        a.SetDisplayText(name);
        return a;
    }

    private static CheckSecurityActivity MakeSecurity(string id, string name,
        Variable<CIResultsPayload> ci, Variable<int> skill, Variable<SecurityCheckResult> result)
    {
        var a = new CheckSecurityActivity
        {
            Id = id, Name = name,
            CIResults = new(ctx => ci.Get(ctx)!),
            SkillLevel = new(ctx => skill.Get(ctx)),
            Result = new(result)
        };
        a.SetDisplayText(name);
        return a;
    }

    private static GenerateQualityReportActivity MakeReport(string id, string name,
        Variable<Guid> session, Variable<CIResultsPayload> ci,
        Variable<CoverageCheckResult> cov, Variable<LintCheckResult> lint, Variable<SecurityCheckResult> sec,
        Variable<int> skill, Variable<int> consecutive, Variable<QualityReport> result)
    {
        var a = new GenerateQualityReportActivity
        {
            Id = id, Name = name,
            SessionId = new(ctx => session.Get(ctx)),
            CIResults = new(ctx => ci.Get(ctx)!),
            CoverageResult = new(ctx => cov.Get(ctx)!),
            LintResult = new(ctx => lint.Get(ctx)!),
            SecurityResult = new(ctx => sec.Get(ctx)!),
            SkillLevel = new(ctx => skill.Get(ctx)),
            ConsecutivePassCount = new(ctx => consecutive.Get(ctx)),
            Result = new(result)
        };
        a.SetDisplayText(name);
        return a;
    }

    // 2026-08-13 (found by the engine-driven E2E): this parameter MUST be
    // Func<ExpressionExecutionContext, object>. With the former
    // Func<ActivityExecutionContext, object>, Input<object> has no matching
    // delegate constructor, so `new(value)` bound the LITERAL ctor and the Func
    // itself became the input's literal value — unserializable, which made the
    // workflow-definition store populator throw at startup and SKIP registering
    // this workflow AND every workflow after it in enumeration order
    // (testing-pipeline, triage-*, update-issue-status were all absent from the
    // engine's registry; NotifyIssue's update-issue-status dispatch then failed
    // "no published version" inside every cycle).
    private static SetOutput MakeOutput(
        string id, string outputName, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object> value)
    {
        var a = new SetOutput
        {
            Id = id,
            Name = $"Output: {outputName}",
            OutputName = new(outputName),
            OutputValue = new(value)
        };
        a.SetDisplayText($"Output: {outputName}");
        return a;
    }

    private static EmitTestingEventActivity EmitEvent(
        string id, string eventType,
        Variable<Guid> session, Variable<string> repo, Variable<string> branch, Variable<string> tenant,
        Func<ExpressionExecutionContext, string> runId,
        Func<ExpressionExecutionContext, int> attempt,
        Func<ExpressionExecutionContext, int> maxAttempts,
        Action<EmitTestingEventActivity, ActivityExecutionContext>? configure = null)
    {
        var a = new EmitTestingEventActivity
        {
            Id = id,
            Name = $"Emit {eventType}",
            EventType = new Input<string>(_ => eventType),
            SessionId = new Input<string?>(ctx => session.Get(ctx).ToString()),
            Repository = new Input<string?>(ctx => repo.Get(ctx)),
            Branch = new Input<string?>(ctx => branch.Get(ctx)),
            RunId = new Input<string?>(ctx => runId(ctx)),
            TenantId = new Input<string?>(ctx => tenant.Get(ctx)),
            Attempt = new Input<int>(ctx => attempt(ctx)),
            MaxAttempts = new Input<int>(ctx => maxAttempts(ctx)),
        };
        configure?.Invoke(a, default!);
        a.SetDisplayText($"Emit {eventType}");
        return a;
    }

    private static EmitTestingEventActivity EmitGateEvaluated(
        string id,
        Variable<Guid> session, Variable<string> repo, Variable<string> branch, Variable<string> tenant,
        Variable<CIResultsPayload> ci, Variable<QualityGateResult> eval,
        Variable<int> attempt, Variable<int> maxAttempts, Variable<int> skill)
    {
        var a = new EmitTestingEventActivity
        {
            Id = id,
            Name = "Emit GATE.EVALUATED",
            EventType = new Input<string>(_ => TestingEvents.GateEvaluated),
            SessionId = new Input<string?>(ctx => session.Get(ctx).ToString()),
            Repository = new Input<string?>(ctx => repo.Get(ctx)),
            Branch = new Input<string?>(ctx => branch.Get(ctx)),
            RunId = new Input<string?>(ctx => ci.Get(ctx)?.RunId ?? ""),
            TenantId = new Input<string?>(ctx => tenant.Get(ctx)),
            Attempt = new Input<int>(ctx => attempt.Get(ctx)),
            MaxAttempts = new Input<int>(ctx => maxAttempts.Get(ctx)),
            Outcome = new Input<string?>(ctx => eval.Get(ctx)?.Outcome.ToString()),
            Score = new Input<double>(ctx => eval.Get(ctx)?.OverallScore ?? -1),
            SkillLevel = new Input<int>(ctx => skill.Get(ctx)),
            NotReported = new Input<string?>(ctx => string.Join(",", eval.Get(ctx)?.NotReported ?? new List<string>())),
        };
        a.SetDisplayText("Emit GATE.EVALUATED");
        return a;
    }

    /// <summary>The issues the auto-fix run must address, as JSON for its plan.</summary>
    private static string SerializeIssues(Variable<QualityGateResult> eval, ExpressionExecutionContext ctx)
    {
        var issues = eval.Get(ctx)?.Issues
            .Where(i => i.Severity >= QualityIssueSeverity.Warning)
            .Select(i => new
            {
                category = i.Category.ToString(),
                severity = i.Severity.ToString(),
                message = i.Message,
                details = i.Details,
                file = i.FilePath,
                line = i.LineNumber,
                autoFixable = i.AutoFixable,
            })
            .ToList();
        return JsonSerializer.Serialize(issues ?? new());
    }

    /// <summary>Which reported checks failed the gate, in one line.</summary>
    internal static string DescribeGateFailure(QualityReport? report)
    {
        if (report is null) return "the quality report is missing";
        var failed = new List<string>();
        if (!report.BuildPassed) failed.Add("CI did not pass");
        if (!report.AllTestsPassed) failed.Add($"{report.FailedTests} test(s) failed");
        if (report.Coverage is { Reported: true, Passed: false }) failed.Add(report.Coverage.Message);
        if (report.Linting is { Reported: true, Passed: false }) failed.Add(report.Linting.Message);
        if (report.Security is { Reported: true, Passed: false }) failed.Add(report.Security.Message);
        return failed.Count == 0 ? "the quality gate failed" : string.Join("; ", failed);
    }

    /// <summary>Set the escalation reason and its plain-English detail.</summary>
    private static SetVariable<string> SetReason(string id, string name,
        Variable<string> reasonVar, Variable<string> detailVar,
        Func<ExpressionExecutionContext, string> reason, Func<ExpressionExecutionContext, string> detail)
    {
        var a = new SetVariable<string>(reasonVar, ctx =>
        {
            detailVar.Set(ctx, detail(ctx));
            return reason(ctx);
        })
        { Id = id, Name = name };
        a.SetDisplayText(name);
        return a;
    }

    private static string Short(string? sha)
        => string.IsNullOrWhiteSpace(sha) ? "(none)" : sha.Trim().Length > 12 ? sha.Trim()[..12] : sha.Trim();

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Helper to add a connection with default (unnamed) port.</summary>
    private static void Connect(Flowchart flowchart, IActivity source, IActivity target)
    {
        flowchart.Connections.Add(new Connection(source, target));
    }

    /// <summary>Helper to add a connection with a named source port (for FlowNode outcomes).</summary>
    private static void Connect(Flowchart flowchart, IActivity source, IActivity target, string sourcePort)
    {
        flowchart.Connections.Add(new Connection(
            new Elsa.Workflows.Activities.Flowchart.Models.Endpoint(source, sourcePort),
            new Elsa.Workflows.Activities.Flowchart.Models.Endpoint(target)));
    }
}
