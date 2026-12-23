using System.Text.Json;
using Elsa.Workflows;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Testing;
using Tamma.Activities.Testing.Models;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Every workflow with a loop in its main flowchart, run with every retry failing: the run must
/// still set its outputs and record its last event (issue #734). Only the outside work is faked
/// (<see cref="ScriptedWorkflowRunner"/>). <see cref="LoopGraphExecutionTests"/> checks the same
/// graphs for every loop, exit and number of laps.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class RetryLoopExecutionTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private static readonly Answer Received = new("Received", ("Success", true));

    private static Dictionary<string, object> Input(params (string Key, object Value)[] more)
    {
        var input = new Dictionary<string, object>
        {
            ["repository"] = "acme/shop", ["branchName"] = "feat/x", ["baseBranch"] = "main",
            ["issueNumber"] = 7, ["issueTitle"] = "Pages repeat", ["tenantId"] = Tenant,
        };
        foreach (var (key, value) in more) input[key] = value;
        return input;
    }

    private static async Task<ScriptedRun> Run(WorkflowBase workflow, Dictionary<string, object> input, Func<string, int, Answer?> script)
    {
        var run = await ScriptedWorkflowRunner.RunAsync(workflow, input, script);
        run.Status.Should().Be(WorkflowStatus.Finished, run.ToString());
        run.Incidents.Should().BeEmpty(run.ToString());
        return run;
    }

    private static Answer Report(object report, string outcome = "Received") =>
        new(outcome, ("Success", true), ("ReportJson", JsonSerializer.Serialize(report)));

    private static Answer Review(string decision) =>
        new("Received", ("Success", true), ("CommitSha", "aaaaaaa1"), ("ReviewDecision", decision), ("ReviewSummary", "still leaks an email"), ("ReviewCommentsJson", "[]"));

    private static object Check(string code, string status = "done") =>
        new { check = code, status, commands = new[] { "dotnet test" }, evidence = "ok" };

    // ── Agent write / review loops ──

    [Test]
    public async Task AddLogging_WhenEveryDataCheckAsksForChanges_SetsItsOutputsAndRejects()
    {
        var run = await Run(new AddLoggingWorkflow(),
            Input(("gapJson", """{"where":"src/Pay.cs","missing":"payment id","why":"no trace"}""")), (id, _) => id switch
            {
                "AddLoggingTrackingIssue" => Answer.Child(("itemsJson", """[{"number":12}]""")),
                "AddLoggingBranch" => Answer.Child(("success", true), ("branchName", "tamma/log")),
                "WriteLogging" => Received,
                "ResolveDataCheckPrompt" => new("Resolved"),
                "DataCheck" => Review("request_changes"),
                "AddLoggingNotifyIssue" => new("Updated"),
                _ => null,
            });

        run.Count("WriteLogging").Should().Be(3);
        run.Events.Last().Should().Be("LOG.SIGNAL.REJECTED");
        run.Output["outcome"].Should().Be("needs-human");
        run.Output["issueNumber"].Should().Be(12);
        run.Output.Should().ContainKeys("prNumber", "detail");
    }

    [Test]
    public async Task ProdLoggingSetup_WhenEveryDataCheckAsksForChanges_SetsItsOutputsAndFails()
    {
        var run = await Run(new ProdLoggingSetupWorkflow(), Input(("mode", "setup")), (id, _) => id switch
        {
            "ObsTrackingIssue" => Answer.Child(("itemsJson", """[{"number":12}]""")),
            "ObsBranch" => Answer.Child(("success", true), ("branchName", "tamma/obs")),
            "PlanObservability" => Report(new { backend = "loki", summary = "ship logs", cost = "0", planPath = "docs/obs.md" }),
            "ImplementObservability" => Received,
            "ResolveObsDataCheckPrompt" => new("Resolved"),
            "ObsDataCheck" => Review("request_changes"),
            "ObsNotifyIssue" => new("Updated"),
            _ => null,
        });

        run.Count("ImplementObservability").Should().Be(3);
        run.Events.Last().Should().Be("OBS.SETUP.FAILED");
        run.Output["outcome"].Should().Be("needs-human");
        run.Output.Should().ContainKeys("mode", "issueNumber", "prNumber", "detail");
    }

    [Test]
    public async Task DocsTask_WhenEveryReviewAsksForChanges_SetsItsOutputsAndCompletes()
    {
        var run = await Run(new DocsTaskWorkflow(), Input(("taskJson", """{"id":"t1","title":"Docs"}""")), (id, _) => id switch
        {
            "WriteDocs" => Received,
            "ResolveDocsReviewPrompt" => new("Resolved"),
            "ReviewDocs" => Review("request_changes"),
            "FileDocsIssue" => new("Success", ("IssueNumbersJson", "[31]")),
            "PostDocsUndone" => new("Posted"),
            _ => null,
        });

        run.Count("WriteDocs").Should().Be(2);
        run.Events.Last().Should().Be("DOCS.TASK.COMPLETED");
        run.Output["status"].Should().Be("needs-human");
        run.Output["issueNumber"].Should().Be(31);
        run.Output.Should().ContainKeys("success", "detail", "error");
    }

    [Test]
    public async Task CodeReviewPanel_WhenEveryReviewerAsksForChanges_SetsItsOutputsAndCompletes()
    {
        var run = await Run(new CodeReviewPanelWorkflow(), Input(("prNumber", 9)), (id, _) => id switch
        {
            "CheckReviewRunSupported" => new("Supported"),
            "ResolveMemberPrompt" => new("Resolved"),
            "ReviewRun" => Review("request_changes"),
            "PostPanelFindings" => new("Posted"),
            _ => null,
        });

        run.Count("ReviewRun").Should().BeGreaterThan(1);
        run.Events.Last().Should().Be("CODE_REVIEW.PANEL.COMPLETED");
        run.Output["decision"].Should().Be("request_changes");
        run.Output.Should().ContainKeys("membersJson", "findingsCount", "headSha", "findingsPosted", "error");
    }

    [TestCase("round trip")]
    [TestCase("review")]
    public async Task Db_WhenEveryMigrationAttemptFails_SetsItsOutputsAndCompletes(string failing)
    {
        var run = await Run(new DbWorkflow(),
            Input(("kind", "migration"), ("environment", "local"), ("request", "add a column"), ("credentialName", "TAMMA_DB_LOCAL")),
            (id, _) => id switch
            {
                "DbBranch" => Answer.Child(("success", true), ("branchName", "tamma/db")),
                "DbWriteMigration" => Report(new { roundTrip = failing == "review" ? "pass" : "fail", files = new[] { "001.sql" }, detail = "down failed" }),
                "DbReviewMigration" => Report(new { decision = "concerns", concerns = new[] { "drops a column" } }),
                _ => null,
            });

        run.Count("DbWriteMigration").Should().Be(3);
        run.Events.TakeLast(2).Should().Equal("DB.MIGRATION.FAILED", "DB.TASK.COMPLETED");
        run.Output["outcome"].Should().Be("needs_human");
        run.Output.Should().ContainKeys("detail", "prNumber");
    }

    // ── Debugging loops ──

    [Test]
    public async Task DebugByEnvironment_WhenEveryReproductionFails_SetsItsOutputsAndCompletes()
    {
        var run = await Run(new DebugByEnvironmentWorkflow(), Input(("environment", "local"), ("symptom", "500")),
            (id, _) => id == "ReproduceLocally" ? Report(new { reproduced = false, how = "no luck" }) : null);

        run.Count("ReproduceLocally").Should().Be(2);
        run.Events.TakeLast(2).Should().Equal("DEBUG.REPRODUCED.FAILED", "DEBUG.ENV.COMPLETED");
        run.Output["success"].Should().Be(false);
        run.Output.Should().ContainKeys("status", "environment", "findingIssue", "detail", "error");
    }

    [Test]
    public async Task DebugWithoutData_WhenEveryReproductionFails_SetsItsOutputsAndFails()
    {
        var run = await Run(new DebugWithoutDataWorkflow(), Input(("evidence", "NullReference in Pager"), ("symptom", "500")), (id, _) => id switch
        {
            "RebuildPath" => Report(new { enoughSignal = true, missingSignal = "page size" }),
            "GenerateFakeData" => Report(new { reproduced = false, how = "no luck" }),
            "FileDebugFinding" => new("Success", ("IssueNumbersJson", "[31]")),
            _ => null,
        });

        run.Count("GenerateFakeData").Should().Be(2);
        run.Events.Last().Should().Be("DEBUG.REPRO.FAILED");
        run.Output["success"].Should().Be(false);
        run.Output["findingIssue"].Should().Be(31);
        run.Output.Should().ContainKeys("status", "reproduction", "regressionCommitSha", "regressionTestFilesJson", "detail", "error");
    }

    // ── Test and CI loops ──

    [Test]
    public async Task CiWithDebugRetry_WhenCiNeverPasses_SetsItsOutputs()
    {
        var run = await Run(new CiWithDebugRetryWorkflow(), Input(("maxRetries", 2)), (id, _) => id switch
        {
            "DispatchTestingPipeline" => Answer.Child(("passed", false)),
            "DispatchCiDebugging" => Answer.Child(("success", true), ("status", "resolved")),
            _ => null,
        });

        run.Count("DispatchTestingPipeline").Should().Be(3);
        run.Output["passed"].Should().Be(false);
        run.Output["ciRetryCount"].Should().Be(2);
        run.Output["errorMessage"].Should().Be("CI debug retry limit reached (2 attempts)");
    }

    [Test]
    public async Task Testing_WhenEveryAutoFixLeavesIssues_SetsItsOutputsAndEscalates()
    {
        var receipt = JsonSerializer.Serialize(new
        {
            @fixed = true, summary = "fixed lint", masking = Array.Empty<string>(),
            checks = new[]
            {
                Check("fix_issues"), Check("error_handling", "not_applicable"), Check("logging", "not_applicable"),
                Check("tests", "not_applicable"), Check("rerun_checks"),
            },
        });
        var run = await Run(new TestingWorkflow(), new()
        {
            ["SessionId"] = Guid.NewGuid(), ["Repository"] = "acme/shop", ["Branch"] = "feat/x", ["tenantId"] = Tenant, ["maxRetries"] = 3,
        }, (id, n) => id switch
        {
            "TriggerCI" or "ReTriggerCI" => new(null, ("Result", new CITriggerResult { Success = true, RunId = $"r{n}" })),
            "WaitForCIResults" => new("Received", ("Results", new CIResultsPayload { RunId = "r0", HeadSha = "aaaaaaa0" })),
            "WaitForCIResultsRetry" => new("Received", ("Results", new CIResultsPayload { RunId = $"r{n}", HeadSha = $"bbbbbbb{n}" })),
            "EvaluateResults" or "EvaluateRetryResults" => new("MajorIssues", ("EvaluationResult", new QualityGateResult { Summary = "3 lint errors" })),
            "ApplyFix" => new("Received", ("Success", true), ("CommitSha", $"bbbbbbb{n}"), ("FilesChangedJson", """["src/a.cs"]"""), ("ReportJson", receipt)),
            _ => null,
        });

        run.Count("ApplyFix").Should().BeGreaterThan(1);
        run.Events.Last().Should().Be(TestingEvents.GateEscalated);
        run.Output["passed"].Should().Be(false);
        run.Output["escalated"].Should().Be(true);
        run.Output["escalationReason"].Should().Be(TestingEvents.ReasonRetryExhausted);
        run.Output.Should().ContainKeys("qualityReport", "teachingFeedback");
    }

    // ── Item loops and producers ──

    [Test]
    public async Task IssueTriage_WithSeveralItems_ReportsCompletion()
    {
        var run = await Run(new IssueTriageWorkflow(), Input(), (id, _) => id == "FetchItems"
            ? new(null, ("ItemsJson", """[{"number":1,"type":"issue"},{"number":2,"type":"issue"},{"number":3,"type":"issue"}]"""), ("TotalCount", 3))
            : null);

        run.Count("DispatchTriageCycle").Should().Be(3);
        run.Count("ReportTriageComplete").Should().Be(1);
    }

    [Test]
    public async Task SingleReviewer_WhenEveryReplyIsUnusable_SetsItsOutputsAndFails()
    {
        var run = await Run(new SingleReviewerWorkflow(),
            Input(("reviewerRole", "architect"), ("subjectJson", """{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"plan"}"""), ("issueId", "7")),
            (id, _) => id == "DispatchReviewerCall" ? Answer.Child(("success", true), ("llmResponse", "no json here")) : null);

        run.Count("DispatchReviewerCall").Should().BeGreaterThan(1);
        run.Events.Last().Should().Be("DOCUMENT.VALIDATED.FAILED");
        run.Output["success"].Should().Be(false);
        run.Output["failureKind"].Should().Be("validation-exhausted");
        run.Output.Should().ContainKey("violationsJson");
    }

    [Test]
    public async Task StatusAnswer_WhenNoClaimIsEverVerified_SetsItsOutputs()
    {
        var run = await Run(new StatusAnswerWorkflow(), Input(("question", "is #7 done?")), (id, n) => id switch
        {
            "Gather" => new(null, ("NextAttempt", n + 1)),
            "VerifyClaims" => new(null, ("ClaimsPassed", false)),
            "FixStale" => new(null, ("FinalReply", "I could not verify that.")),
            _ => null,
        });

        run.Count("Gather").Should().BeGreaterThan(1);
        run.Count("FallbackVerifiedAnswer").Should().Be(1);
        run.Output["claimsVerified"].Should().Be(false);
        run.Output.Should().ContainKeys("runId", "status", "answer", "gatherAttempts", "staleArtifactsJson", "staleFixesJson");
    }

    [Test]
    public async Task TechDebtTriage_WhenEveryItemFails_SetsItsOutputsAndCompletes()
    {
        var issues = JsonSerializer.Serialize(Enumerable.Range(1, 3)
            .Select(n => new Tamma.Core.TechDebt.DebtIssue(n, $"Debt {n}", "", new[] { "tech-debt" }, "")));
        var run = await Run(new TechDebtTriageWorkflow(), Input(("maxItems", 5)), (id, n) => id switch
        {
            "ClaimSweep" => new("Claimed"),
            "FetchDebtIssues" => new("Success", ("IssuesJson", issues)),
            "FindActiveRuns" => new(null, ("Known", true), ("ActiveIssuesJson", "[]")),
            // The first item cannot be marked, the others cannot be started: both failure paths.
            "MarkTriaging" => Answer.Child(("success", n > 1)),
            "StartItemTriage" => new("Failure", ("FailureReason", "engine busy")),
            _ => null,
        });

        run.Events.Count(e => e == "TECH_DEBT.SWEEP.ITEM_FAILED").Should().Be(3);
        run.Events.Last().Should().Be("TECH_DEBT.SWEEP.COMPLETED");
        run.Output["outcome"].Should().Be("completed");
        run.Output["failed"].Should().Be(3);
        run.Output.Should().ContainKeys("started", "leftForNextRun", "truncated", "failureReason");
    }

    [Test]
    public async Task LlmCall_WhenNoSlotFreesForSeveralChecksAndEveryProviderFails_SetsItsOutputs()
    {
        // The wait for a free slot has no limit, so the loop ends when a slot frees.
        var run = await Run(new LlmCallWorkflow(), Input(("agentRole", "developer"), ("action", "implement-feature")),
            (id, n) => id == "CheckConcurrency" ? new(n <= 4 ? "AtLimit" : "OK") : null);

        run.Count("ConcurrencyDelay").Should().Be(4);
        run.Output["success"].Should().Be(false);
        run.Output.Should().ContainKeys("workflowOutput", "llmResponse", "providerUsed", "costUsd", "tokensUsed");
    }

    // ── Approval and review loops ──

    [Test]
    public async Task MergeApproval_WhenEveryAnswerIsTestAgain_SetsItsOutputsAndEscalates()
    {
        var run = await Run(new MergeApprovalWorkflow(), Input(("prNumber", 9)), (id, _) =>
            id == "WaitMergeApproval" ? new("Test", ("Decision", "test"), ("Approver", "alice"), ("Feedback", "run it again")) : null);

        run.Count("WaitMergeApproval").Should().Be(3);
        run.Events.Last().Should().Be("MERGE_APPROVAL.ESCALATED");
        run.Output["outcome"].Should().Be("escalated");
        run.Output.Should().ContainKeys("decision", "feedback", "approver");
    }

    [Test]
    public async Task PrReviewFeedback_WhenThreadsNeverClose_SetsItsOutputsAndEscalates()
    {
        var threads = """[{"id":"t1","path":"a.cs","line":1,"comments":[{"author":"bob","body":"why?"}]}]""";
        var run = await Run(new PrReviewFeedbackWorkflow(), Input(("prNumber", 9)), (id, _) => id switch
        {
            "CollectThreads" => new("Done", ("ThreadsJson", threads), ("ThreadCount", 1)),
            "ClassifyThreads" => Answer.Child(("success", true),
                ("llmResponse", """{"threads":[{"threadId":"t1","decision":"answer","reply":"because"}]}""")),
            _ => null,
        });

        run.Count("CollectThreads").Should().Be(4);
        run.Events.Last().Should().Be("REVIEW_FEEDBACK.RUN.ESCALATED");
        run.Output["outcome"].Should().Be("escalated");
        run.Output["rounds"].Should().Be(3);
    }

    [Test]
    public async Task CodeReview_WhenEveryReviewAsksForChanges_SetsItsOutputAndRejects()
    {
        var run = await Run(new CodeReviewWorkflow(), CodeReviewInput(), (id, n) => CodeReviewAnswer(id) ?? id switch
        {
            "MonitorReview" => new("ChangesRequested"),
            "DeliverGuidance" => new("Delivered"),
            "WaitForFixes" => new("FixesReceived"),
            "EscalateReview" => new("Rejected"),
            _ => null,
        });

        run.Count("MonitorReview").Should().Be(3);
        run.Events.Last().Should().Be("CODE_REVIEW.FAILED");
        ReviewResult(run).Success.Should().BeFalse();
    }

    [Test]
    public async Task CodeReview_WhenEveryMergeFails_SetsItsOutputAndRecordsTheFailure()
    {
        var run = await Run(new CodeReviewWorkflow(), CodeReviewInput(), (id, n) => CodeReviewAnswer(id) ?? id switch
        {
            "MonitorReview" => new("Approved"),
            "MergeAndComplete" => new("Failed"),
            "EscalateMerge" => new("Resolved"),
            _ => null,
        });

        run.Count("MergeAndComplete").Should().Be(2, "the merge is tried again once, then given up");
        run.Events.SkipWhile(e => e != "CODE_REVIEW.MERGED.FAILED").Should().Equal(
            "CODE_REVIEW.MERGED.FAILED", "CODE_REVIEW.ESCALATION_RESOLVED",
            "CODE_REVIEW.MERGED.FAILED", "CODE_REVIEW.MERGED.FAILED");
        ReviewResult(run).EscalationResolution.Should().Be("merge-loop-exhausted");
    }

    [Test]
    public async Task CodeReview_WhenTheFirstMergeFailsAndTheSecondPasses_RecordsTheMerge()
    {
        var run = await Run(new CodeReviewWorkflow(), CodeReviewInput(), (id, n) => CodeReviewAnswer(id) ?? id switch
        {
            "MonitorReview" => new("Approved"),
            "MergeAndComplete" => new(n == 1 ? "Failed" : "Merged"),
            "EscalateMerge" => new("Resolved"),
            _ => null,
        });

        run.Count("MergeAndComplete").Should().Be(2);
        run.Events.SkipWhile(e => e != "CODE_REVIEW.MERGED.FAILED").Should().Equal(
            "CODE_REVIEW.MERGED.FAILED", "CODE_REVIEW.ESCALATION_RESOLVED", "CODE_REVIEW.MERGED.SUCCESS");
        ReviewResult(run).Success.Should().BeTrue();
        ReviewResult(run).EscalationResolution.Should().Be("resolved");
    }

    private static Tamma.Activities.Review.Models.CodeReviewWorkflowResult ReviewResult(ScriptedRun run) =>
        run.Output.Should().ContainKey("result").WhoseValue.Should().BeOfType<Tamma.Activities.Review.Models.CodeReviewWorkflowResult>().Subject;

    private static Dictionary<string, object> CodeReviewInput() => new()
    {
        ["SessionId"] = Guid.NewGuid().ToString(), ["StoryId"] = "S-1", ["JuniorId"] = "J-1", ["TenantId"] = Tenant,
        ["RepositoryUrl"] = "acme/shop", ["BranchName"] = "feat/x", ["SkillLevel"] = 3,
    };

    private static Answer? CodeReviewAnswer(string id) => id switch
    {
        "BindConfig" => new(null, ("MaxIterations", 3)),
        "ValidateInputs" => new("Valid"),
        "CreatePR" => new(null, ("Result", new Tamma.Activities.Review.Models.PRCreationResult { Success = true, PRNumber = 9, PRUrl = "u" })),
        _ => null,
    };

    [Test]
    public async Task DocumentLifecycle_WhenEveryDraftIsInvalid_SetsItsOutputsAndEscalates()
    {
        const string draft = "{}";
        var run = await Run(new DocumentLifecycleWorkflow(), new()
        {
            ["producerRole"] = "senior_developer", ["producerAction"] = "decompose-issue", ["producerVariablesJson"] = "{}",
            ["documentType"] = "decomposition", ["issueId"] = "issue-1", ["correlationId"] = "corr-1", ["tenantId"] = Tenant,
        }, (id, _) => id is "DispatchProduce" or "DispatchRepair" or "DispatchRevise"
            ? Answer.Child(("success", true), ("llmResponse", draft)) : null);

        run.Events.Last().Should().Be("DOCUMENT.ESCALATED");
        run.Output["status"].Should().Be("escalated");
        run.Output["outcome"].Should().Be("validation-exhausted");
        run.Output.Should().ContainKeys("documentId", "lifecycleResult", "sessionId", "error");
    }

    [Test]
    public async Task Debugging_WhenNoFixPassesTheTests_SetsItsOutputsAndEscalates()
    {
        var receipt = JsonSerializer.Serialize(new
        {
            @fixed = true, summary = "off by one", regressionTest = "tests/PagerTests.cs", masking = Array.Empty<string>(),
            checks = new[] { Check("error_handling"), Check("logging"), Check("tracing", "unavailable"), Check("regression_test"), Check("failure_path_tests") },
            verify = new[] { Check("repro"), Check("logs"), Check("data", "not_applicable"), Check("traces", "unavailable"), Check("regression") },
        });
        var hypotheses = new List<Tamma.Activities.Debug.Models.Hypothesis> { new() { Rank = 1, Description = "off by one", Confidence = 0.9m } };
        var run = await Run(new DebuggingWorkflow(), new()
        {
            ["sessionId"] = Guid.NewGuid(), ["storyId"] = "adl-7", ["debugContextMode"] = "TddFailure", ["errorOutput"] = "1 failed",
            ["relevantFiles"] = "[]", ["repositoryUrl"] = "acme/shop", ["branchName"] = "feat/x", ["skillLevel"] = 3,
            ["tenantId"] = Tenant, ["issueNumber"] = 7,
        }, (id, n) => id switch
        {
            "classifyContext" => new("TddFailure"),
            "contextTimeout" => new("Armed"),
            "dispatchDiagnosis" => Answer.Child(("accepted", true), ("diagnosisDocumentId", "d1"), ("hypothesesJson", JsonSerializer.Serialize(hypotheses))),
            "selectHypothesis" => new(null, ("Result", hypotheses[0])),
            "applyFix" => new("Received", ("Success", true), ("CommitSha", $"bbbbbbb{n}"),
                ("FilesChangedJson", """["src/Pager.cs","tests/PagerTests.cs"]"""), ("ReportJson", receipt)),
            "runTests" => Answer.Child(("passed", false), ("ciConclusion", "failure")),
            _ => null,
        });

        run.Count("applyFix").Should().BeGreaterThan(1);
        // Every round has its own diagnosis, and a later one is told what was tried.
        var diagnoses = run.Dispatched("dispatchDiagnosis").ToList();
        diagnoses.Should().HaveCount(run.Count("applyFix"));
        diagnoses.Select(d => d["sessionId"]).Should().OnlyHaveUniqueItems();
        diagnoses[0]["previousContext"].Should().Be("");
        diagnoses[1]["previousContext"].ToString().Should().Contain("off by one").And.Contain("PreviousAttempts");
        diagnoses[1]["supersedesDocumentId"].Should().Be("d1");
        run.Events.Last().Should().Be("DEBUG.ESCALATED.FAILED");
        run.Output["success"].Should().Be(false);
        run.Output["escalationReason"].Should().Be("max-iterations-reached");
        run.Output.Should().ContainKeys("status", "debugReport", "escalationDetail", "iterations", "diagnosisDocumentId");
    }

    // ── Mentorship: the terminals write the session's end state ──

    [TestCase("assessment")]
    [TestCase("plan")]
    [TestCase("review")]
    [TestCase("quality")]
    [TestCase("blocker")]
    public async Task Mentorship_WhenOneStageKeepsFailing_EndsAtASenior(string failing)
    {
        var run = await Run(new MentorshipWorkflow(), new()
        {
            ["sessionId"] = Guid.NewGuid().ToString(), ["storyId"] = "S-1", ["juniorId"] = "J-1", ["tenantId"] = Tenant,
        }, (id, n) => id == "DiagnoseBlocker" && n > 3 ? new("Escalate") : Mentorship(id, failing));

        run.Path.TakeLast(1).Should().Equal("Paused");
        run.Count("EscalateToSenior").Should().Be(1);
    }

    [Test]
    public async Task Mentorship_WhenTheSessionTimesOutAfterRepeatedBlockers_EndsAtTheTimeoutStep()
    {
        var run = await Run(new MentorshipWorkflow(), new()
        {
            ["sessionId"] = Guid.NewGuid().ToString(), ["storyId"] = "S-1", ["juniorId"] = "J-1", ["tenantId"] = Tenant,
        }, (id, n) => id switch
        {
            "MonitorProgress" => new("Stalled"),
            "DiagnoseBlocker" => new("Assistance"),
            "CheckSessionAfterTdd" => new(n < 4 ? "Active" : "TimedOut"),
            _ => Mentorship(id, "none"),
        });

        run.Count("StartImplementation").Should().Be(4);
        run.Path.Last().Should().Be("Timeout");
    }

    private static Answer? Mentorship(string id, string failing) => id switch
    {
        "ValidateStory" => new("Valid"),
        "AssessJuniorCapability" => new(failing == "assessment" ? "Partial" : "Correct"),
        "ClarifyRequirements" => new("Clarified"),
        "PlanDecomposition" => new("Planned"),
        "ReviewPlan" => new(failing == "plan" ? "NeedsAdjustment" : "Approved"),
        "AdjustPlan" => new("Adjusted"),
        "StartImplementation" => new("Started"),
        "EnsureStoryBranch" => new("Created"),
        "CheckSessionAfterTdd" or "CheckSessionAfterReview" => new("Active"),
        "MonitorProgress" => new(failing == "blocker" ? "Stalled" : "Complete"),
        "DiagnoseBlocker" => new("Hint"),
        "ProvideHint" or "ProvideGuidance" or "ProvideAssistance" => new("Done"),
        "EscalateToSenior" => new("Escalated"),
        "QualityGateCheck" => new(failing == "quality" ? "Failed" : "Passed"),
        "AutoFixIssues" => new("ManualFixNeeded"),
        "ManualFixRequired" => new("NeedHelp"),
        "PrepareCodeReview" => new("Prepared"),
        "MonitorReview" => new("ChangesRequested"),
        "GuideFixes" => new("Guided"),
        "ReRequestReview" => new("ReviewRequested"),
        _ => null,
    };

    // ── The issue cycle ──

    [Test]
    public async Task SingleIssueCycle_WhenALaterTaskNeverPasses_NotifiesTheIssueAndReportsTheError()
    {
        var run = await Run(new SingleIssueCycleWorkflow(), Input(("workItemJson", """{"title":"x"}""")), (id, _) => Cycle(id) ?? id switch
        {
            "ReviewPlan" => Answer.Child(("decision", "approved")),
            "DispatchDocsTask" => Answer.Child(("success", true), ("status", "approved")),
            "TddForTask" => new("Received", ("Success", false), ("ErrorMessage", "2 tests fail")),
            "DispatchTddRetry" => Answer.Child(("success", false), ("errorMessage", "2 tests fail")),
            _ => null,
        });

        run.Count("NotifyTddFailed").Should().Be(1);
        run.Count("ReportError").Should().Be(1);
        run.Events.Last().Should().Be("CYCLE.STEP_FAILED");
    }

    [TestCase("Received", true)]
    [TestCase("Failed", false)]
    [TestCase("Timeout", false)]
    public async Task SingleIssueCycle_GivesATasksFullErrorToTheRetryOnly(string outcome, bool retried)
    {
        const string theirText = "what the agent wrote";
        var run = await Run(new SingleIssueCycleWorkflow(), Input(("workItemJson", """{"title":"x"}""")), (id, _) => Cycle(id) ?? id switch
        {
            "ReviewPlan" => Answer.Child(("decision", "approved")),
            "DispatchDocsTask" => Answer.Child(("success", true), ("status", "approved")),
            "TddForTask" => new(outcome, ("Success", false), ("ErrorMessage", theirText), ("FailureText", "fixed words")),
            "DispatchTddRetry" => Answer.Child(("success", false), ("errorMessage", "still fails")),
            _ => null,
        });

        run.Events.Last().Should().Be("CYCLE.STEP_FAILED");
        var retries = run.Dispatched("DispatchTddRetry");
        if (retried) retries.Should().ContainSingle().Which["failure"].Should().Be(theirText);
        else
        {
            retries.Should().BeEmpty();
            run.Inputs.SelectMany(i => i.Inputs.Values).Select(v => v?.ToString()).Should().Contain(v => v != null && v.Contains("fixed words"));
        }
        run.Inputs.Where(i => i.Id != "DispatchTddRetry").SelectMany(i => i.Inputs.Values)
            .Select(v => v is string s ? s : System.Text.Json.JsonSerializer.Serialize(v)).Should().NotContain(v => v.Contains(theirText));
    }

    [Test]
    public async Task SingleIssueCycle_WhenEveryPlanNeedsChanges_ReportsThatAPersonIsNeeded()
    {
        var run = await Run(new SingleIssueCycleWorkflow(), Input(("workItemJson", """{"title":"x"}""")), (id, _) => Cycle(id) ?? id switch
        {
            "ReviewPlan" => Answer.Child(("decision", "needsModification")),
            _ => null,
        });

        run.Count("GeneratePlan").Should().Be(3);
        run.Count("NotifyNeedsHuman").Should().Be(1);
        run.Count("ReportNeedsHuman").Should().Be(1);
    }

    private static Answer? Cycle(string id)
    {
        const string tasks = """[{"id":"t1","title":"Docs","kind":"docs"},{"id":"t2","title":"Code","kind":"code","dependsOn":["t1"]}]""";
        return id switch
        {
            "LoadWorkItem" => new("Ready", ("LoadedWorkItemJson", """{"title":"x"}""")),
            "ValidateWorkItem" => new("Valid"),
            "ScoreAmbiguity" => Answer.Child(("decision", "proceed")),
            "GatherContext" => Answer.Child(("success", true), ("contextIds", "c1"), ("poSummary", "do it")),
            "GeneratePlan" => Answer.Child(("success", true), ("planJson", """{"summary":"p"}""")),
            "CreateTasks" => Answer.Child(("success", true), ("tasksJson", tasks)),
            "ReviewTasks" => Answer.Child(("decision", "approved"), ("tasksJson", tasks)),
            "CreateBranch" => Answer.Child(("success", true), ("branchName", "tamma/x")),
            "CreatePR" => Answer.Child(("success", true), ("prNumber", 9), ("prUrl", "u")),
            _ => null,
        };
    }
}
