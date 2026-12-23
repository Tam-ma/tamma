using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.CiHealth;

namespace Tamma.Core.Tests.CiHealth;

[TestFixture]
public sealed class CiHealthRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static CiRunCompleted Run(int attempt, string conclusion = "failure", string runId = "100", string sha = "abc1234def")
        => new("o/r", runId, attempt, sha, conclusion, "https://ci/100");

    private static CiHealthLedger Ledger(params CiHealthRecord[] records) => new(records);

    [Test]
    public void First_failure_reruns()
    {
        CiHealthDecider.OnFailure(Run(1), Ledger()).Should().Be(CiFailureAction.Rerun);
    }

    [Test]
    public void First_failure_is_handled_once()
    {
        var ledger = Ledger(new CiHealthRecord(CiHealthEvents.RerunRequested, Now, "100", "abc1234def", Jobs: ["test"]));
        CiHealthDecider.OnFailure(Run(1), ledger).Should().Be(CiFailureAction.Ignore, "the same failure redelivered never reruns twice");
    }

    [Test]
    public void Failing_again_after_tammas_rerun_is_broken_once_per_sha()
    {
        var rerun = new CiHealthRecord(CiHealthEvents.RerunRequested, Now, "100", "abc1234def", Jobs: ["test"]);
        CiHealthDecider.OnFailure(Run(2), Ledger(rerun)).Should().Be(CiFailureAction.Broken);

        var broken = new CiHealthRecord(CiHealthEvents.MainBroken, Now, "100", "abc1234def");
        CiHealthDecider.OnFailure(Run(2), Ledger(rerun, broken)).Should().Be(CiFailureAction.Ignore);
    }

    [Test]
    public void A_rerun_tamma_did_not_ask_for_means_a_person_is_on_it()
    {
        CiHealthDecider.OnFailure(Run(2), Ledger()).Should().Be(CiFailureAction.StandDown);
        var stood = new CiHealthRecord(CiHealthEvents.StoodDown, Now, "100");
        CiHealthDecider.OnFailure(Run(2), Ledger(stood)).Should().Be(CiFailureAction.Ignore);
    }

    [Test]
    public void Only_real_failures_count()
    {
        CiHealthDecider.IsFailure("failure").Should().BeTrue();
        CiHealthDecider.IsFailure("timed_out").Should().BeTrue();
        CiHealthDecider.IsFailure("cancelled").Should().BeFalse();
        CiHealthDecider.IsFailure("skipped").Should().BeFalse();
    }

    [Test]
    public void A_passing_rerun_records_the_failed_jobs_as_flakes_once()
    {
        var rerun = new CiHealthRecord(CiHealthEvents.RerunRequested, Now, "100", "abc1234def", Jobs: ["unit", "lint"]);
        CiHealthDecider.FlakesFor(Run(2, "success"), Ledger(rerun)).Should().Equal("unit", "lint");
        CiHealthDecider.FlakesFor(Run(1, "success"), Ledger(rerun)).Should().BeEmpty();
        CiHealthDecider.FlakesFor(Run(2, "success"), Ledger()).Should().BeEmpty("a person's rerun is not Tamma's flake");

        var recorded = new CiHealthRecord(CiHealthEvents.FlakeRecorded, Now, "100", Job: "unit");
        CiHealthDecider.FlakesFor(Run(2, "success"), Ledger(rerun, recorded)).Should().BeEmpty();
    }

    [Test]
    public void Three_flakes_in_14_days_quarantine_once()
    {
        CiHealthRecord Flake(int daysAgo, string run) => new(CiHealthEvents.FlakeRecorded, Now.AddDays(-daysAgo), run, Job: "unit");

        Ledger(Flake(1, "a"), Flake(2, "b")).ShouldQuarantine("unit", Now).Should().BeFalse();
        Ledger(Flake(1, "a"), Flake(2, "b"), Flake(20, "c")).ShouldQuarantine("unit", Now).Should().BeFalse("the third is outside 14 days");
        Ledger(Flake(1, "a"), Flake(2, "b"), Flake(13, "c")).ShouldQuarantine("unit", Now).Should().BeTrue();

        var started = new CiHealthRecord(CiHealthEvents.QuarantineStarted, Now.AddDays(-30), Job: "unit");
        Ledger(started, Flake(1, "a"), Flake(2, "b"), Flake(3, "c")).ShouldQuarantine("unit", Now)
            .Should().BeFalse("a test a person restored is never quarantined again");
    }

    [Test]
    public void Main_red_follows_the_latest_broken_or_recovered()
    {
        Ledger().IsMainRed.Should().BeFalse();
        var broken = new CiHealthRecord(CiHealthEvents.MainBroken, Now.AddHours(-2), "1", "a");
        Ledger(broken).IsMainRed.Should().BeTrue();
        Ledger(broken, new CiHealthRecord(CiHealthEvents.MainRecovered, Now.AddHours(-1), "2", "b")).IsMainRed.Should().BeFalse();
    }

    [Test]
    public void Recovering_one_workflow_keeps_the_hold_for_another_broken_workflow()
    {
        var ledger = Ledger(
            new CiHealthRecord(CiHealthEvents.MainBroken, Now.AddHours(-3), "1", "a", Workflow: "test"),
            new CiHealthRecord(CiHealthEvents.MainBroken, Now.AddHours(-2), "2", "a", Workflow: "lint"),
            new CiHealthRecord(CiHealthEvents.MainRecovered, Now.AddHours(-1), "3", "b", Workflow: "lint"));

        ledger.IsMainRed.Should().BeTrue();
        ledger.RecoversWith("test").Should().BeTrue();
        ledger.RecoversWith("lint").Should().BeFalse();
        ledger.RecoversWith(null).Should().BeFalse();
    }

    [Test]
    public void Merge_hold_spares_the_fix_for_tammas_ci_broken_issue()
    {
        var ledger = Ledger(
            new CiHealthRecord(CiHealthEvents.MainBroken, Now.AddHours(-2), "1", "a"),
            new CiHealthRecord(CiHealthEvents.IssueFiled, Now.AddHours(-1), "1", "a", IssueNumber: 42, Kind: CiHealthEvents.KindCiBroken));

        ledger.HoldsMerge(7).Should().BeTrue();
        ledger.HoldsMerge(0).Should().BeTrue();
        ledger.HoldsMerge(42).Should().BeFalse();
        Ledger().HoldsMerge(7).Should().BeFalse();
    }

    [Test]
    public void Issues_to_close_are_those_filed_since_the_last_recovery()
    {
        var ledger = Ledger(
            new CiHealthRecord(CiHealthEvents.IssueFiled, Now.AddDays(-3), IssueNumber: 1, Kind: CiHealthEvents.KindCiBroken),
            new CiHealthRecord(CiHealthEvents.MainRecovered, Now.AddDays(-2)),
            new CiHealthRecord(CiHealthEvents.MainBroken, Now.AddDays(-1), "b"),
            new CiHealthRecord(CiHealthEvents.IssueFiled, Now.AddDays(-1), "b", IssueNumber: 2, Kind: CiHealthEvents.KindCiBroken),
            new CiHealthRecord(CiHealthEvents.IssueFiled, Now.AddDays(-1), IssueNumber: 3, Kind: CiHealthEvents.KindFlaky));

        ledger.CiBrokenIssuesFor(null).Should().Equal(2);
    }

    [Test]
    public void Log_tail_comes_from_the_latest_rerun_of_the_job()
    {
        var ledger = Ledger(
            new CiHealthRecord(CiHealthEvents.RerunRequested, Now.AddDays(-2), "1", Jobs: ["unit"], LogTail: "old"),
            new CiHealthRecord(CiHealthEvents.RerunRequested, Now.AddDays(-1), "2", Jobs: ["unit"], LogTail: "new"));
        ledger.LastLogTailFor("unit").Should().Be("new");
        ledger.LastLogTailFor("lint").Should().BeNull();
    }
}

[TestFixture]
public sealed class CiHealthPlanTests
{
    [Test]
    public void Diagnosis_is_read_from_the_answer()
    {
        var d = CiHealthPlan.ParseDiagnosis("""Here: {"status":"succeeded","summary":"The parser broke.","data":{"class":"CODE","suspect_change":{"ref":"abcdef1234"}}} done""");
        d.Cause.Should().Be("code");
        d.CulpritSha.Should().Be("abcdef1234");
        d.Summary.Should().Be("The parser broke.");
    }

    [TestCase(null)]
    [TestCase("no json here")]
    [TestCase("{not json}")]
    // A diagnosis that did not finish names nothing, whatever else it says.
    [TestCase("""{"summary":"x","data":{"class":"code","suspect_change":{"ref":"abcdef1234"}}}""")]
    [TestCase("""{"status":"failed","summary":"x","data":{"class":"code","suspect_change":{"ref":"abcdef1234"}}}""")]
    [TestCase("""{"status":"blocked","summary":"x","data":{"class":"code","suspect_change":{"ref":"abcdef1234"}}}""")]
    [TestCase("""{"status":"SUCCEEDED ","summary":"x","data":{"class":"code"}}""")]
    [TestCase("""{"status":true,"summary":"x","data":{"class":"code"}}""")]
    [TestCase("""{"status":"failed","status":"succeeded","summary":"x","data":{"class":"code"}}""")]
    public void An_unreadable_or_unfinished_diagnosis_is_none(string? text)
    {
        CiHealthPlan.ParseDiagnosis(text).Should().Be(CiDiagnosis.NotDiagnosed);
    }

    [Test]
    public void A_culprit_that_is_not_a_sha_is_dropped()
    {
        CiHealthPlan.ParseDiagnosis("""{"status":"succeeded","summary":"x","data":{"class":"code","suspect_change":{"ref":"the last one"}}}""").CulpritSha.Should().BeNull();
        CiHealthPlan.ParseDiagnosis("""{"status":"succeeded","summary":"x","data":{"class":"code","suspect_change":null}}""").CulpritSha.Should().BeNull();
    }

    [TestCase("code", "null", "code")]
    [TestCase("test", "false", "code")]
    [TestCase("environment", "null", "infra")]
    [TestCase("service", "null", "infra")]
    [TestCase("test", "true", "flaky")]
    [TestCase("cannot_classify", "null", "unknown")]
    [TestCase("weird", "null", "unknown")]
    public void The_class_of_the_reply_gives_the_cause(string cls, string intermittent, string cause) =>
        CiHealthPlan.ParseDiagnosis($"{{\"status\":\"succeeded\",\"summary\":\"x\",\"data\":{{\"class\":\"{cls}\",\"intermittent\":{intermittent}}}}}")
            .Cause.Should().Be(cause);

    [Test]
    public void Revert_only_a_single_tamma_merge_named_as_the_code_cause()
    {
        var merges = new[] { new TammaMerge("abcdef1234567890", 12), new TammaMerge("1111111aaaa", 13) };

        CiHealthPlan.PickRevert(new CiDiagnosis("code", "abcdef1", "s"), merges).Should().Be(merges[0]);
        CiHealthPlan.PickRevert(new CiDiagnosis("infra", "abcdef1", "s"), merges).Should().BeNull();
        CiHealthPlan.PickRevert(new CiDiagnosis("code", null, "s"), merges).Should().BeNull();
        CiHealthPlan.PickRevert(new CiDiagnosis("code", "9999999", "s"), merges).Should().BeNull("a person's commit is never reverted by Tamma");
    }

    [Test]
    public void Tamma_merges_round_trip()
    {
        var json = CiHealthPlan.SerializeTammaMerges([new TammaMerge("abc", 5)]);
        CiHealthPlan.ParseTammaMerges(json).Should().Equal(new TammaMerge("abc", 5));
        CiHealthPlan.ParseTammaMerges("garbage").Should().BeEmpty();
    }

    [Test]
    public void Broken_issue_is_ready_only_without_a_revert()
    {
        var d = new CiDiagnosis("code", null, "broke");
        var ready = CiHealthPlan.BrokenIssueDraftJson("abc1234567", "https://run", d, revert: null);
        ready.Should().Contain(CiHealthLabels.CiBroken).And.Contain("tamma-auto").And.Contain("priority-critical")
            .And.Contain("CI is broken on main at abc1234");

        var tracking = CiHealthPlan.BrokenIssueDraftJson("abc1234567", "https://run", d, new TammaMerge("abc", 9));
        tracking.Should().Contain(CiHealthLabels.CiBroken).And.NotContain("tamma-auto").And.Contain("#9");
    }

    [Test]
    public void Without_a_diagnosis_the_issue_waits_for_a_person()
    {
        var issue = CiHealthPlan.BrokenIssueDraftJson("abc1234567", "https://run", CiHealthPlan.ParseDiagnosis("""{"status":"failed"}"""), revert: null);

        issue.Should().Contain(CiHealthLabels.CiBroken).And.NotContain("tamma-auto").And.Contain("A person needs to look");
    }

    [Test]
    public void First_issue_number_is_read_from_create_issues_output()
    {
        CiHealthPlan.FirstIssueNumber("[41,42]").Should().Be(41);
        CiHealthPlan.FirstIssueNumber("[]").Should().Be(0);
        CiHealthPlan.FirstIssueNumber("x").Should().Be(0);
    }

    [Test]
    public void Plans_name_the_commit_and_the_issue()
    {
        using var revert = System.Text.Json.JsonDocument.Parse(CiHealthPlan.RevertPlanJson(new TammaMerge("abcdef123", 7), "fff"));
        revert.RootElement.GetProperty("change").GetString().Should().Contain("abcdef123").And.Contain("#7");
        revert.RootElement.GetProperty("task").GetString().Should().Contain("fff");
        using var quarantine = System.Text.Json.JsonDocument.Parse(CiHealthPlan.QuarantinePlanJson("unit", 55, "log"));
        quarantine.RootElement.GetProperty("job").GetString().Should().Be("unit");
        quarantine.RootElement.GetProperty("issueNumber").GetInt32().Should().Be(55);
        quarantine.RootElement.GetProperty("logTail").GetString().Should().Be("log");
    }
}
