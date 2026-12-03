using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Observability;

namespace Tamma.Core.Tests.Observability;

[TestFixture]
public class LoggingFlowsTests
{
    [Test]
    public void AfterReview_ApproveMovesOn_ChangesRewritesUpToTheCap_NoVerdictFails()
    {
        LoggingFlow.AfterReview(LoggingFlow.Verdict.Approve, 1, LoggingFlow.Step.CodeReview).Should().Be(LoggingFlow.Step.CodeReview);
        LoggingFlow.AfterReview(LoggingFlow.Verdict.Changes, 1, LoggingFlow.Step.Ship).Should().Be(LoggingFlow.Step.Write);
        LoggingFlow.AfterReview(LoggingFlow.Verdict.Changes, 2, LoggingFlow.Step.Ship).Should().Be(LoggingFlow.Step.Write);
        LoggingFlow.AfterReview(LoggingFlow.Verdict.Changes, LoggingFlow.MaxWrites, LoggingFlow.Step.Ship).Should().Be(LoggingFlow.Step.NeedsHuman);
        LoggingFlow.AfterReview(LoggingFlow.Verdict.None, 1, LoggingFlow.Step.Ship).Should().Be(LoggingFlow.Step.Failed);
    }

    [Test]
    public void MaxWrites_IsOneWritePlusTwoRewrites() => LoggingFlow.MaxWrites.Should().Be(3);

    [Test]
    public void ReadVerdict_FailsClosed()
    {
        LoggingFlow.ReadVerdict(true, "APPROVE").Should().Be(LoggingFlow.Verdict.Approve);
        LoggingFlow.ReadVerdict(true, "request_changes").Should().Be(LoggingFlow.Verdict.Changes);
        LoggingFlow.ReadVerdict(false, "approve").Should().Be(LoggingFlow.Verdict.None);
        LoggingFlow.ReadVerdict(true, "comment").Should().Be(LoggingFlow.Verdict.None);
        LoggingFlow.ReadVerdict(true, null).Should().Be(LoggingFlow.Verdict.None);
    }

    [Test]
    public void DataCheck_FindingsAreALeak()
    {
        LoggingFlow.DataCheckEventType(LoggingFlow.Verdict.Approve).Should().Be("LOG.DATA_CHECK.PASSED");
        LoggingFlow.DataCheckEventType(LoggingFlow.Verdict.Changes).Should().Be("LOG.REDACTION.LEAK");
        LoggingFlow.DataCheckEventType(LoggingFlow.Verdict.None).Should().Be("LOG.DATA_CHECK.FAILED");
        ObservabilityEvents.IsFailure(ObservabilityEvents.RedactionLeak).Should().BeTrue();
        ObservabilityEvents.IsFailure(ObservabilityEvents.DataCheckPassed).Should().BeFalse();
    }

    [Test]
    public void DataRules_ForbidSecretsUserDataAndBodies()
        => LoggingFlow.DataRules.Should().Contain("secrets").And.Contain("user data").And.Contain("request and response bodies");

    [Test]
    public void Gap_NeedsWhereAndMissing()
    {
        LoggingGap.Parse("""{"where":"billing/charge","missing":"no log on retry","why":"blind","sourceIssue":12}""")
            .Should().Be(new LoggingGap("billing/charge", "no log on retry", "blind", 12));
        LoggingGap.Parse("""{"where":"billing/charge"}""").Should().BeNull();
        LoggingGap.Parse("""{"missing":"x"}""").Should().BeNull();
        LoggingGap.Parse("not json").Should().BeNull();
        LoggingGap.Parse(null).Should().BeNull();
    }

    [Test]
    public void AddLogging_IssueAndPlan_CarryTheGapAndTheDataRules()
    {
        var gap = new LoggingGap("billing/charge", "no log on retry", "could not see retries", 12);
        AddLogging.IssueTitle(gap).Should().Be("Add missing logging: billing/charge");
        AddLogging.IssueBody(gap).Should().Contain("#12").And.Contain("no log on retry");
        var plan = AddLogging.WritePlanJson(gap, "- remove the email field");
        plan.Should().Contain("billing/charge").And.Contain("dataRules").And.Contain("reviewNotes").And.Contain("remove the email field");
        AddLogging.WritePlanJson(gap, null).Should().NotContain("reviewNotes");
    }

    [Test]
    public void Mode_ExplicitWins_ElseCheckOnlyWhenRecorded()
    {
        ProdLogging.ResolveMode("setup", """{"backend":"x"}""").Should().Be(ProdLogging.ModeSetup);
        ProdLogging.ResolveMode("CHECK", "").Should().Be(ProdLogging.ModeCheck);
        ProdLogging.ResolveMode("", """{"backend":"x"}""").Should().Be(ProdLogging.ModeCheck);
        ProdLogging.ResolveMode(null, "").Should().Be(ProdLogging.ModeSetup);
        ProdLogging.ResolveMode(null, "{}").Should().Be(ProdLogging.ModeSetup);
        ProdLogging.ResolveMode(null, "[1]").Should().Be(ProdLogging.ModeSetup);
    }

    [Test]
    public void Plan_NeedsBackendAndSummary()
    {
        ObservabilityPlan.Parse("""{"backend":"what the host has","summary":"s","cost":"low","planPath":"docs/obs.md"}""")
            .Should().Be(new ObservabilityPlan("what the host has", "s", "low", "docs/obs.md"));
        ObservabilityPlan.Parse("""{"summary":"s"}""").Should().BeNull();
        ObservabilityPlan.Parse("""{"backend":"b"}""").Should().BeNull();
        ObservabilityPlan.Parse(null).Should().BeNull();
    }

    [Test]
    public void PlanSlice_LetsTheAgentChooseTheBackend()
    {
        var plan = ProdLogging.PlanPlanJson();
        plan.Should().Contain("already use").And.Contain(".tamma/report.json").And.Contain("redaction");
        // No backend is named by the flow.
        foreach (var product in new[] { "Grafana", "Loki", "Datadog", "Elastic", "CloudWatch", "Sentry", "Tempo" })
            plan.Should().NotContain(product);
    }

    [Test]
    public void ImplementSlice_RequiresRedactionTestAndTheConfigRecord()
    {
        var slice = ProdLogging.ImplementPlanJson(new ObservabilityPlan("b", "s", "c", "docs/obs.md"), "- fix");
        slice.Should().Contain("fake secret").And.Contain("fake email").And.Contain(".tamma/config.json").And.Contain("reviewNotes");
    }

    [Test]
    public void PlanComment_ShowsBackendAndCost()
    {
        ProdLogging.PlanComment(new ObservabilityPlan("b1", "the plan", "about 5 a month", "docs/obs.md"))
            .Should().Contain("b1").And.Contain("about 5 a month").And.Contain("Merging this pull request approves it");
    }

    [Test]
    public void IssueDraft_IsLabelledObservability()
        => LoggingFlow.IssueDraftJson("t", "b").Should().Contain("tamma:observability");

    [Test]
    public void FirstIssueNumber_ReadsCreateIssuesItems()
    {
        LoggingFlow.FirstIssueNumber("""[{"number":0},{"number":7}]""").Should().Be(7);
        LoggingFlow.FirstIssueNumber("").Should().Be(0);
        LoggingFlow.FirstIssueNumber("{}").Should().Be(0);
    }
}
