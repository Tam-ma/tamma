using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Runs <c>tdd-cycle</c> and <c>tdd-with-debug-retry</c> on the real engine with the agent run,
/// the branch reads, CI and the diagnosis faked.
/// </summary>
[TestFixture]
public class TddCycleExecutionTests
{
    private const string Before = "aaaaaaa1";
    private const string Pushed = "bbbbbbb2";
    private const string Tenant = "11111111-1111-1111-1111-111111111111";

    private static Dictionary<string, object> Input(params (string Key, object Value)[] more)
    {
        var input = new Dictionary<string, object>
        {
            ["storyId"] = "adl-7-task-0", ["taskDescription"] = """{"id":"T1","title":"Add a total"}""",
            ["repositoryUrl"] = "acme/shop", ["branchName"] = "tamma/7-total", ["tenantId"] = Tenant,
        };
        foreach (var (key, value) in more) input[key] = value;
        return input;
    }

    private static Answer Ran(string commit = Pushed) =>
        new("Received", ("Success", true), ("CommitSha", commit), ("FilesChangedJson", """["src/total.cs"]"""));

    private static Answer Ci(string conclusion, string sha) =>
        Answer.Child(("passed", conclusion == "success"), ("ciConclusion", conclusion), ("headSha", sha), ("teachingFeedback", "1 of 9 tests failed"));

    private static Task<ScriptedRun> Cycle(Func<string, Answer?> script, Dictionary<string, object>? input = null) =>
        ScriptedWorkflowRunner.RunAsync(new TddWorkflow(), input ?? Input(), (id, _) => script(id) ?? id switch
        {
            "ReadHeadBefore" => new(null, ("Sha", Before)),
            "ReadHeadAfter" => new(null, ("Sha", Pushed)),
            "DoTask" => Ran(),
            "RunTests" => Ci("success", Pushed),
            _ => null,
        });

    [Test]
    public async Task ATestedCommitOnTheBranch_IsTheOnlySuccess()
    {
        var run = await Cycle(_ => null);

        run.Incidents.Should().BeEmpty(run.ToString());
        run.Output["success"].Should().Be(true);
        run.Output["commitSha"].Should().Be(Pushed);
        run.Output["filesChanged"].Should().Be("""["src/total.cs"]""");
        run.Count("UpdateCodeIndex").Should().Be(1);
    }

    [TestCase(Before, TestName = "The agent says done and reports the old commit")]
    [TestCase("ccccccc3", TestName = "The agent says done and reports a commit it never pushed")]
    [TestCase("", TestName = "The agent says done and reports no commit")]
    public async Task DoneButNothingPushed_IsAFailure(string reported)
    {
        var run = await Cycle(id => id switch
        {
            "DoTask" => Ran(reported),
            "ReadHeadAfter" => new(null, ("Sha", Before)),
            _ => null,
        });

        run.Output["success"].Should().Be(false, run.ToString());
        run.Output["finishReason"].Should().Be("nothing-pushed");
        run.Output["retryable"].Should().Be(true);
        run.Output["commitSha"].Should().Be("");
        run.Output["errorMessage"].ToString().Should().Contain("pushed no commit");
        run.Count("RunTests").Should().Be(0);
    }

    [Test]
    public async Task ARejectedPush_WhileSomeoneElseMovedTheBranch_IsAFailure()
    {
        var run = await Cycle(id => id == "DoTask" ? Ran("ccccccc3") : null);

        run.Output["success"].Should().Be(false, run.ToString());
        run.Output["finishReason"].Should().Be("head-mismatch");
        run.Count("RunTests").Should().Be(0);
    }

    [TestCase("failure", Pushed, "tests-failed", true)]
    [TestCase("success", "ddddddd4", "ci-sha-mismatch", false)]
    [TestCase("failure", "ddddddd4", "ci-sha-mismatch", false)]
    [TestCase("cancelled", Pushed, "tests-not-run", false)]
    public async Task TheTestsMustPassOnThePushedCommit(string conclusion, string sha, string reason, bool retryable)
    {
        var run = await Cycle(id => id == "RunTests" ? Ci(conclusion, sha) : null);

        run.Output["success"].Should().Be(false, run.ToString());
        run.Output["finishReason"].Should().Be(reason);
        run.Output["retryable"].Should().Be(retryable);
        if (retryable) run.Output["errorMessage"].ToString().Should().Contain("1 of 9 tests failed");
    }

    [Test]
    public async Task AFailedRun_IsRetryable_ButAPersonsStopIsNot()
    {
        var failed = await Cycle(id => id == "DoTask" ? new("Received", ("Success", false), ("ErrorMessage", "build broke")) : null);
        failed.Output["finishReason"].Should().Be("run-failed", failed.ToString());
        failed.Output["retryable"].Should().Be(true);
        failed.Output["errorMessage"].ToString().Should().Contain("build broke");

        var stopped = await Cycle(id => id == "DoTask"
            ? new("Received", ("Success", false), ("FailureKind", Tamma.Activities.AgentDispatch.Models.AgentFailureKinds.WaitingOnPerson)) : null);
        stopped.Output["finishReason"].Should().Be("stopped-by-person", stopped.ToString());
        stopped.Output["retryable"].Should().Be(false);
    }

    [TestCase("Timeout")]
    [TestCase("Failed")]
    public async Task ARunThatDidNotFinish_IsAFailure(string outcome)
    {
        var run = await Cycle(id => id == "DoTask" ? new(outcome, ("ErrorMessage", "no runner")) : null);
        run.Output["success"].Should().Be(false, run.ToString());
        run.Output["finishReason"].Should().Be("run-not-finished");
    }

    [Test]
    public async Task WithoutATaskOrAReadableBranch_NoAgentRuns()
    {
        var noTask = await Cycle(_ => null, Input(("taskDescription", "")));
        noTask.Output["finishReason"].Should().Be("no-branch", noTask.ToString());
        noTask.Count("DoTask").Should().Be(0);

        var unreadable = await Cycle(id => id == "ReadHeadBefore" ? new(null, ("Sha", "")) : null);
        unreadable.Output["finishReason"].Should().Be("branch-unreadable", unreadable.ToString());
        unreadable.Count("DoTask").Should().Be(0);
    }

    // ── The retry loop ───────────────────────────────────────────────────

    private static Task<ScriptedRun> Retry(Dictionary<string, object> input, Func<string, int, Answer?> script) =>
        ScriptedWorkflowRunner.RunAsync(new TddWithDebugRetryWorkflow(), input, script);

    private static Dictionary<string, object> Failed(params (string Key, object Value)[] more) =>
        new(Input(more)) { ["planJson"] = """{"id":"T1"}""", ["failure"] = "2 tests fail" };

    private static readonly Answer NotYet = Answer.Child(
        ("success", false), ("retryable", true), ("finishReason", "nothing-pushed"), ("errorMessage", "pushed no commit to the branch"));

    [Test]
    public async Task AFailedTask_IsDiagnosedFirst_ThenRetriedUntilItsCommitPasses()
    {
        var run = await Retry(Failed(), (id, n) => id == "DispatchTddCycle"
            ? n == 1 ? NotYet : Answer.Child(("success", true), ("commitSha", Pushed)) : null);

        run.Incidents.Should().BeEmpty(run.ToString());
        run.Path.Where(p => p is "DispatchTddDiagnosis" or "DispatchTddCycle").Should()
            .Equal("DispatchTddDiagnosis", "DispatchTddCycle", "DispatchTddDiagnosis", "DispatchTddCycle");
        run.Output["success"].Should().Be(true);
        run.Output["commitSha"].Should().Be(Pushed);
    }

    [Test]
    public async Task WithoutAKnownFailure_TheFirstCycleNeedsNoDiagnosis()
    {
        var input = Failed();
        input.Remove("failure");
        var run = await Retry(input, (id, _) => id == "DispatchTddCycle" ? Answer.Child(("success", true)) : null);

        run.Count("DispatchTddDiagnosis").Should().Be(0, run.ToString());
        run.Output["success"].Should().Be(true);
    }

    [Test]
    public async Task AnAgentThatNeverPushes_EndsAsAFailure_WhenTheBudgetIsUsedUp()
    {
        var run = await Retry(Failed(("maxRetries", 2)), (id, _) => id == "DispatchTddCycle" ? NotYet : null);

        run.Count("DispatchTddCycle").Should().Be(2, run.ToString());
        run.Events.Last().Should().Be(TddDebugEvents.RetryExhausted);
        run.Output["success"].Should().Be(false);
        run.Output["finishReason"].Should().Be("tdd-not-converged");
        run.Output["tddDebugAttempt"].Should().Be(2);
        run.Output["errorMessage"].ToString().Should().Contain("pushed no commit");
    }

    [Test]
    public async Task AFailureAnotherRunCannotFix_StopsAtOnce()
    {
        var run = await Retry(Failed(), (id, _) => id == "DispatchTddCycle"
            ? Answer.Child(("success", false), ("retryable", false), ("finishReason", "stopped-by-person"), ("errorMessage", "stopped")) : null);

        run.Count("DispatchTddCycle").Should().Be(1, run.ToString());
        run.Events.Last().Should().Be(TddDebugEvents.RetryStopped);
        run.Output["finishReason"].Should().Be("stopped-by-person");
    }

    [Test]
    public async Task ACycleWithoutAResult_IsAFailure()
    {
        var run = await Retry(Failed(), (_, _) => null);
        run.Output["success"].Should().Be(false, run.ToString());
        run.Output["finishReason"].Should().Be("tdd-no-result");
    }
}
