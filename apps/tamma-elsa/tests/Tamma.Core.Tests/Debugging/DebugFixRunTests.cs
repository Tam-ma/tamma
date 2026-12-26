using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Debugging;

namespace Tamma.Core.Tests.Debugging;

/// <summary>
/// The rules of how the SaaS debugging workflow changes code: the fix is a runner run that
/// commits to the branch, its receipt carries the senior-engineer evidence, and CI must pass
/// on exactly the fix commit.
/// </summary>
[TestFixture]
public class DebugFixRunTests
{
    private const string FixSha = "abc123def4567890";
    private const string Files = "[\"src/Pager.cs\",\"tests/PagerTests.cs\"]";

    private static object Check(string code, string status = DebugChecklist.Done, int commands = 1)
        => new { check = code, status, commands = Enumerable.Repeat("dotnet test", commands).ToArray(), evidence = "ok" };

    /// <summary>A receipt with every checklist step done (tracing and traces unavailable, data n/a).</summary>
    private static string Receipt(
        bool fixedFlag = true, string regressionTest = "tests/PagerTests.cs", string[]? masking = null,
        Func<string, object?>? overrideCheck = null)
    {
        object? C(string code, string status = DebugChecklist.Done)
            => overrideCheck is not null && overrideCheck(code) is { } o ? o : Check(code, status);
        return JsonSerializer.Serialize(new
        {
            @fixed = fixedFlag,
            summary = "Fix off-by-one in the pager",
            regressionTest,
            checks = new[]
            {
                C("error_handling"), C("logging"), C("tracing", DebugChecklist.Unavailable),
                C("regression_test"), C("failure_path_tests"),
            }.Where(x => x is not null),
            verify = new[]
            {
                C("repro"), C("logs"), C("data", DebugChecklist.NotApplicable), C("traces", DebugChecklist.Unavailable),
            }.Where(x => x is not null),
            masking = masking ?? Array.Empty<string>(),
        });
    }

    // ── A fix commits to the branch ──

    [Test]
    public void AFixThatCommittedFilesWithFullEvidence_IsAccepted()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files, Receipt(), null);

        v.Accepted.Should().BeTrue(v.Detail);
        v.CommitSha.Should().Be(FixSha);
        v.FilesChanged.Should().BeEquivalentTo("src/Pager.cs", "tests/PagerTests.cs");
        v.RegressionTest.Should().Be("tests/PagerTests.cs");
        v.Summary.Should().Be("Fix off-by-one in the pager");
    }

    // ── No commit means not resolved ──

    [Test]
    public void ARunThatCommittedNothing_IsRejected_WithNoCommit()
    {
        var v = DebugFixRun.EvaluateFix(true, "", Files, Receipt(), null);

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(DebugFixRun.Reason.NoCommit);
        v.Detail.Should().Contain("committed nothing");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("[]")]
    [TestCase("not json")]
    public void ARunWithNoChangedFiles_IsRejected(string? files)
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, files, Receipt(), null);

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(DebugFixRun.Reason.NoChangedFiles);
    }

    [Test]
    public void ARunThatDidNotFinish_IsAFailedAttempt()
    {
        DebugFixRun.EvaluateFix(false, FixSha, Files, Receipt(), null).Reason.Should().Be(DebugFixRun.Reason.FixRunFailed);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("{not json")]
    [TestCase("[1,2]")]
    public void ARunWithNoReadableReceipt_IsRejected(string? report)
    {
        DebugFixRun.EvaluateFix(true, FixSha, Files, report, null).Reason.Should().Be(DebugFixRun.Reason.ReceiptMissing);
    }

    [Test]
    public void AReceiptThatSaysNotFixed_IsRejected()
    {
        DebugFixRun.EvaluateFix(true, FixSha, Files, Receipt(fixedFlag: false), null).Reason.Should().Be(DebugFixRun.Reason.NotFixed);
    }

    [Test]
    public void AFixThatMasksTheSymptom_IsRejected()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files, Receipt(masking: new[] { "skipped_test" }), null);

        v.Reason.Should().Be(DebugFixRun.Reason.Masking);
        v.Missing.Should().Contain("masking:skipped_test");
    }

    // ── The senior-engineer evidence ──

    [TestCase("logging")]
    [TestCase("error_handling")]
    [TestCase("failure_path_tests")]
    [TestCase("repro")]
    [TestCase("logs")]
    public void AMustRunCheckThatDidNotRun_IsMissingEvidence(string code)
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files,
            Receipt(overrideCheck: c => c == code ? Check(c, DebugChecklist.Unavailable) : null), null);

        v.Reason.Should().Be(DebugFixRun.Reason.EvidenceMissing);
        v.Missing.Should().Contain("check:" + code);
    }

    [Test]
    public void ACheckLeftOut_IsMissingEvidence()
    {
        var receipt = JsonNode.Parse(Receipt())!.AsObject();
        var checks = receipt["checks"]!.AsArray();
        checks.Remove(checks.First(c => c!["check"]!.GetValue<string>() == "tracing"));

        var v = DebugFixRun.EvaluateFix(true, FixSha, Files, receipt.ToJsonString(), null);

        v.Reason.Should().Be(DebugFixRun.Reason.EvidenceMissing);
        v.Missing.Should().Equal("check:tracing");
    }

    [Test]
    public void ACheckThatRanWithoutACommand_IsMissingEvidence()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files,
            Receipt(overrideCheck: c => c == "logging" ? Check(c, DebugChecklist.Done, commands: 0) : null), null);

        v.Missing.Should().Contain("commands:logging");
    }

    [Test]
    public void LoggingNotApplicable_IsStillRejected_BySaasFixEvaluation()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files,
            Receipt(overrideCheck: c => c == "logging" ? Check(c, DebugChecklist.NotApplicable, commands: 1) : null), null);

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(DebugFixRun.Reason.EvidenceMissing);
        v.Missing.Should().Contain("check:logging");
    }

    [Test]
    public void AFailedCheck_RejectsTheFix()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, Files,
            Receipt(overrideCheck: c => c == "logs" ? Check(c, DebugChecklist.Failed) : null), null);

        v.Reason.Should().Be(DebugFixRun.Reason.EvidenceMissing);
        v.Missing.Should().Contain("failed:logs");
    }

    // ── The regression test is present on the branch ──

    [Test]
    public void TheRegressionTestTheFixCommitted_IsOnTheBranch()
    {
        DebugFixRun.EvaluateFix(true, FixSha, Files, Receipt(), Array.Empty<string>())
            .RegressionTest.Should().Be("tests/PagerTests.cs");
    }

    [Test]
    public void TheRegressionTestAnEarlierRunCommitted_IsOnTheBranch()
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, "[\"src/Pager.cs\"]",
            Receipt(regressionTest: "tests/PagerRegressionTests.cs"), new[] { "tests/PagerRegressionTests.cs" });

        v.Accepted.Should().BeTrue(v.Detail);
        v.RegressionTest.Should().Be("tests/PagerRegressionTests.cs");
    }

    [TestCase("")]
    [TestCase("tests/NotCommitted.cs")]
    public void ARegressionTestThatIsNotOnTheBranch_RejectsTheFix(string named)
    {
        var v = DebugFixRun.EvaluateFix(true, FixSha, "[\"src/Pager.cs\"]", Receipt(regressionTest: named), null);

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(DebugFixRun.Reason.RegressionTestMissing);
    }

    [Test]
    public void TheRegressionRun_CountsOnlyWhenItReproducedAndCommitted()
    {
        const string report = "{\"reproduced\":true,\"how\":\"dotnet test --filter Pager\",\"testFiles\":[\"tests/PagerRegressionTests.cs\"]}";

        var ok = DebugFixRun.EvaluateRegression(true, "r1", "[\"tests/PagerRegressionTests.cs\"]", report);
        ok.Committed.Should().BeTrue();
        ok.CommitSha.Should().Be("r1");
        ok.TestFiles.Should().Equal("tests/PagerRegressionTests.cs");

        DebugFixRun.EvaluateRegression(true, "", "[\"tests/PagerRegressionTests.cs\"]", report).Committed.Should().BeFalse("nothing was committed");
        DebugFixRun.EvaluateRegression(true, "r1", "[]", report).Committed.Should().BeFalse("no file changed");
        DebugFixRun.EvaluateRegression(true, "r1", "[\"t.cs\"]", "{\"reproduced\":false}").Committed.Should().BeFalse("not reproduced");
        DebugFixRun.EvaluateRegression(false, "r1", "[\"t.cs\"]", report).Committed.Should().BeFalse("the run failed");
    }

    // ── CI ran on exactly the fix commit ──

    [Test]
    public void CiThatPassedOnTheFixCommit_Verifies()
    {
        DebugFixRun.Verify(new Dictionary<string, object> { ["ciConclusion"] = "success", ["headSha"] = FixSha.ToUpperInvariant() }, FixSha)
            .Should().Be(DebugFixRun.Verification.Verified);
    }

    [TestCase("0000000000000000")]
    [TestCase("")]
    public void CiThatPassedOnAnotherOrAnUnknownCommit_IsAMismatch(string headSha)
    {
        DebugFixRun.Verify(new Dictionary<string, object> { ["ciConclusion"] = "success", ["headSha"] = headSha }, FixSha)
            .Should().Be(DebugFixRun.Verification.ShaMismatch);
        DebugFixRun.Verify(new Dictionary<string, object> { ["ciConclusion"] = "success" }, FixSha)
            .Should().Be(DebugFixRun.Verification.ShaMismatch, "CI that reported no commit verifies nothing");
    }

    [Test]
    public void CiThatFailedOrCannotRun_IsNotVerified()
    {
        DebugFixRun.Verify(new Dictionary<string, object> { ["ciConclusion"] = "failure", ["headSha"] = FixSha }, FixSha)
            .Should().Be(DebugFixRun.Verification.TestsFailed);
        DebugFixRun.Verify(new Dictionary<string, object> { ["ciConclusion"] = "cancelled", ["headSha"] = FixSha }, FixSha)
            .Should().Be(DebugFixRun.Verification.TestsFailed);
        DebugFixRun.Verify(null, FixSha).Should().Be(DebugFixRun.Verification.TestsFailed);
        DebugFixRun.Verify(new Dictionary<string, object> { ["passed"] = false, ["ciUnsupported"] = true }, FixSha)
            .Should().Be(DebugFixRun.Verification.Unsupported);
    }

    [Test]
    public void TheCiConclusion_DecidesAPass_NotTheQualityGate()
    {
        // The CI wait carries no coverage, so the quality gate's "passed" can be false on a green run.
        DebugFixRun.Verify(new Dictionary<string, object> { ["passed"] = false, ["ciConclusion"] = "success", ["headSha"] = FixSha }, FixSha)
            .Should().Be(DebugFixRun.Verification.Verified);
        DebugFixRun.Verify(new Dictionary<string, object> { ["passed"] = true, ["headSha"] = FixSha }, FixSha)
            .Should().Be(DebugFixRun.Verification.TestsFailed, "no CI conclusion, no pass");
    }

    [Test]
    public void CiRanOn_NeedsBothShas()
    {
        DebugFixRun.CiRanOn(FixSha, FixSha).Should().BeTrue();
        DebugFixRun.CiRanOn(null, FixSha).Should().BeFalse();
        DebugFixRun.CiRanOn(FixSha, "").Should().BeFalse();
    }

    // ── The plans ──

    [Test]
    public void TheFixPlan_CarriesTheChecklistTheReceiptAndTheRegressionTest()
    {
        var plan = JsonNode.Parse(DebugFixRun.FixPlanJson(
            "pages repeat", "off-by-one", "use <", new[] { "src/Pager.cs" }, "1 failed",
            new[] { "tests/PagerRegressionTests.cs" }, "BugInvestigation", 2))!.AsObject();

        plan["kind"]!.GetValue<string>().Should().Be(DebugFixRun.FixPlanKind);
        plan["attempt"]!.GetValue<int>().Should().Be(2);
        plan["regressionTestFiles"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Equal("tests/PagerRegressionTests.cs");
        plan["checklist"]!.AsArray().Select(x => x!["check"]!.GetValue<string>()).Should().Equal(DebugChecklist.FixReport);
        plan["afterTheFix"]!.AsArray().Select(x => x!["check"]!.GetValue<string>()).Should().Equal(DebugChecklist.VerifyReport);
        plan["reportFormat"]!.AsObject().Select(p => p.Key)
            .Should().Equal("fixed", "summary", "regressionTest", "checks", "verify", "masking");
        plan.ContainsKey("instructions").Should().BeFalse("how to work is the stored prompt's");
    }

    // ── The testing-pipeline auto-fix ──

    private static string QualityReceipt(bool fixedFlag = true, string[]? masking = null, Func<string, object?>? overrideCheck = null)
    {
        object? C(string code, string status = DebugChecklist.Done)
            => overrideCheck is not null && overrideCheck(code) is { } o ? o : Check(code, status);
        return JsonSerializer.Serialize(new
        {
            @fixed = fixedFlag,
            summary = "fixed the lint errors",
            checks = new[]
            {
                C("fix_issues"), C("error_handling", DebugChecklist.NotApplicable), C("logging", DebugChecklist.NotApplicable),
                C("tests", DebugChecklist.NotApplicable), C("rerun_checks"),
            }.Where(x => x is not null),
            masking = masking ?? Array.Empty<string>(),
        });
    }

    [Test]
    public void AQualityFixThatCommittedFilesWithTheEvidence_IsAccepted_WithoutARegressionTest()
    {
        var v = DebugFixRun.EvaluateQualityFix(true, FixSha, Files, QualityReceipt());

        v.Accepted.Should().BeTrue(v.Detail);
        v.CommitSha.Should().Be(FixSha);
        v.FilesChanged.Should().HaveCount(2);
        v.Summary.Should().Be("fixed the lint errors");
    }

    [TestCase(false, FixSha, Files, DebugFixRun.Reason.FixRunFailed)]
    [TestCase(true, "", Files, DebugFixRun.Reason.NoCommit)]
    [TestCase(true, FixSha, "[]", DebugFixRun.Reason.NoChangedFiles)]
    public void AQualityFixWithNoCommit_IsAFailure_NeverAPass(bool runOk, string sha, string files, string reason)
    {
        var v = DebugFixRun.EvaluateQualityFix(runOk, sha, files, QualityReceipt());

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(reason);
    }

    [Test]
    public void AQualityFixThatReportsThePreFixHead_PushedNothing()
    {
        var v = DebugFixRun.EvaluateQualityFix(true, "BASE123", Files, QualityReceipt(), previousHeadSha: "base123");

        v.Accepted.Should().BeFalse();
        v.Reason.Should().Be(DebugFixRun.Reason.NoCommit);
        DebugFixRun.EvaluateQualityFix(true, FixSha, Files, QualityReceipt(), previousHeadSha: "base123").Accepted.Should().BeTrue();
    }

    [Test]
    public void AQualityFixReceipt_IsRequired_AndMustSayFixed()
    {
        DebugFixRun.EvaluateQualityFix(true, FixSha, Files, null).Reason.Should().Be(DebugFixRun.Reason.ReceiptMissing);
        DebugFixRun.EvaluateQualityFix(true, FixSha, Files, QualityReceipt(fixedFlag: false)).Reason.Should().Be(DebugFixRun.Reason.NotFixed);
    }

    [Test]
    public void AQualityFixThatHidesAnIssue_IsRejected()
    {
        var v = DebugFixRun.EvaluateQualityFix(true, FixSha, Files, QualityReceipt(masking: new[] { "symptom_suppressed" }));

        v.Reason.Should().Be(DebugFixRun.Reason.Masking);
        v.Missing.Should().Equal("masking:symptom_suppressed");
    }

    [TestCase("fix_issues")]
    [TestCase("rerun_checks")]
    public void AQualityFixMustRunCheckThatDidNotRun_IsMissingEvidence(string code)
    {
        var v = DebugFixRun.EvaluateQualityFix(true, FixSha, Files,
            QualityReceipt(overrideCheck: c => c == code ? Check(c, DebugChecklist.Unavailable) : null));

        v.Reason.Should().Be(DebugFixRun.Reason.EvidenceMissing);
        v.Missing.Should().Contain("check:" + code);
    }

    [Test]
    public void AQualityFixWithAFailedRerun_IsRejected()
    {
        var v = DebugFixRun.EvaluateQualityFix(true, FixSha, Files,
            QualityReceipt(overrideCheck: c => c == "rerun_checks" ? Check(c, DebugChecklist.Failed) : null));

        v.Accepted.Should().BeFalse();
        v.Missing.Should().Contain("failed:rerun_checks");
    }

    [Test]
    public void TheQualityFixPlan_CarriesTheIssuesTheChecklistAndTheReceipt()
    {
        var plan = JsonNode.Parse(DebugFixRun.QualityFixPlanJson(
            "[{\"category\":\"Lint\",\"message\":\"3 lint error(s)\"}]", "major issues", 2))!.AsObject();

        plan["kind"]!.GetValue<string>().Should().Be(DebugFixRun.QualityFixPlanKind);
        plan["attempt"]!.GetValue<int>().Should().Be(2);
        plan["issues"]!.AsArray().Should().ContainSingle();
        plan["checklist"]!.AsArray().Select(x => x!["check"]!.GetValue<string>()).Should().Equal(DebugChecklist.QualityFixReport);
        plan["reportFormat"]!.AsObject().Select(p => p.Key).Should().Equal("fixed", "summary", "checks", "masking");
        plan.ContainsKey("instructions").Should().BeFalse("how to work is the stored prompt's");
    }

    [Test]
    public void TheQualityFixPlan_ToleratesUnreadableIssues()
    {
        var plan = JsonNode.Parse(DebugFixRun.QualityFixPlanJson("not json", null, 1))!.AsObject();
        plan["issues"]!.AsArray().Should().BeEmpty();
    }

    [TestCase(42, "adl-7", 42)]
    [TestCase(0, "adl-7", 7)]
    [TestCase(0, "story-x", 0)]
    [TestCase(0, null, 0)]
    public void IssueNumber_ComesFromTheInputOrTheStoryId(int given, string? storyId, int expected)
    {
        DebugFixRun.IssueNumberFrom(given, storyId).Should().Be(expected);
    }
}
