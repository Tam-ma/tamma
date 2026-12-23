using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Dependencies;

namespace Tamma.Core.Tests.Dependencies;

[TestFixture]
public class DependencyUpdatesTests
{
    private static DependencyCandidate C(string pkg, string kind, string? cve = null, string? verdict = null, string? severity = null)
        => new(pkg, "npm", "1.0.0", kind == "major" ? "2.0.0" : "1.1.0", kind, cve, severity, verdict, "why", []);

    [Test]
    public void Group_OrdersSecurityThenPatchMinorThenEachIncludedMajorAlone()
    {
        var plan = DependencyGrouping.Group(new[]
        {
            C("a", "patch"),
            C("b", "minor", cve: "CVE-1"),
            C("c", "major", verdict: "include"),
            C("d", "minor"),
            C("e", "major", verdict: "include"),
        }, critical: false);

        plan.Groups.Select(g => g.Name).Should().Equal(
            DependencyGrouping.SecurityGroup, DependencyGrouping.PatchMinorGroup, "major: c 2.0.0", "major: e 2.0.0");
        plan.Groups[0].Packages.Select(p => p.Package).Should().Equal("b");
        plan.Groups[1].Packages.Select(p => p.Package).Should().Equal("a", "d");
        plan.MajorsReviewed.Should().Be(2);
    }

    [Test]
    public void Group_AMajorGoesInOnlyWithAnIncludeVerdict()
    {
        var plan = DependencyGrouping.Group(new[]
        {
            C("skip", "major", verdict: "skip"),
            C("work", "major", verdict: "needs-work"),
            C("none", "major"),
            C("odd", "major", verdict: "maybe"),
            C("sec", "major", cve: "CVE-2", verdict: "needs-work"),
        }, critical: false);

        plan.Groups.Should().BeEmpty();
        plan.SkippedMajors.Select(m => m.Package).Should().Equal("skip");
        plan.MajorsNeedingWork.Select(m => m.Package).Should().Equal("work", "none", "odd", "sec");
        plan.NothingToDo.Should().BeFalse();
    }

    [Test]
    public void Group_ASecurityMajorThatIsIncludedGoesWithTheSecurityFixes()
    {
        var plan = DependencyGrouping.Group(new[] { C("x", "major", cve: "CVE-3", verdict: "include") }, critical: false);
        plan.Groups.Should().ContainSingle(g => g.Name == DependencyGrouping.SecurityGroup);
    }

    [Test]
    public void Group_ACriticalRunTakesOnlySecurityFixes()
    {
        var plan = DependencyGrouping.Group(new[]
        {
            C("a", "patch"),
            C("b", "patch", cve: "CVE-9", severity: "critical"),
            C("c", "major", verdict: "needs-work"),
        }, critical: true);

        plan.Groups.Should().ContainSingle().Which.Packages.Select(p => p.Package).Should().Equal("b");
        plan.MajorsNeedingWork.Should().BeEmpty();
    }

    [Test]
    public void Group_NothingFound_IsNothingToDo()
        => DependencyGrouping.Group([], critical: false).NothingToDo.Should().BeTrue();

    [Test]
    public void ParseScanReport_ReadsCandidates()
    {
        var list = DependencyGrouping.ParseScanReport("""
            {"candidates":[{"package":"lodash","ecosystem":"npm","from":"4.17.20","to":"4.17.21","kind":"Patch","cve":"CVE-2021-23337","severity":"high"},
                           {"package":"react","from":"17.0.2","to":"18.2.0","kind":"major","verdict":"Needs-Work","reason":"hooks","breakingChanges":["root api"]}]}
            """);

        list.Should().HaveCount(2);
        list![0].Kind.Should().Be("patch");
        list[0].IsSecurityFix.Should().BeTrue();
        list[1].Verdict.Should().Be("needs-work");
        list[1].BreakingChanges.Should().Equal("root api");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{}")]
    [TestCase("""{"candidates":{}}""")]
    [TestCase("""{"candidates":[{"package":"a","to":"2","kind":"huge"}]}""")]
    [TestCase("""{"candidates":[{"package":"a","kind":"patch"}]}""")]
    [TestCase("""{"candidates":[{"to":"2","kind":"patch"}]}""")]
    [TestCase("""{"candidates":["a"]}""")]
    public void ParseScanReport_FailsClosed(string? json)
        => DependencyGrouping.ParseScanReport(json).Should().BeNull();

    [Test]
    public void ParseScanReport_AnEmptyListIsValid()
        => DependencyGrouping.ParseScanReport("""{"candidates":[]}""").Should().BeEmpty();

    [Test]
    public void ParseApplyReport_AGroupNotMarkedAppliedFailed()
    {
        var groups = new[]
        {
            new DependencyGroup("security fixes", []),
            new DependencyGroup("patch and minor updates", []),
            new DependencyGroup("major: react 18.2.0", []),
        };
        var result = DependencyGrouping.ParseApplyReport("""
            {"groups":[{"name":"security fixes","applied":true},{"name":"patch and minor updates","applied":false,"reason":"tests failed"}]}
            """, groups);

        result!.Applied.Should().Equal("security fixes");
        result.Failed.Select(f => f.Name).Should().Equal("patch and minor updates", "major: react 18.2.0");
        result.Failed[0].Reason.Should().Be("tests failed");
        result.AnyApplied.Should().BeTrue();
    }

    [TestCase(null)]
    [TestCase("nope")]
    [TestCase("""{"groups":"x"}""")]
    public void ParseApplyReport_UnreadableIsNull(string? json)
        => DependencyGrouping.ParseApplyReport(json, [new DependencyGroup("g", [])]).Should().BeNull();

    [Test]
    public void Alerts_ParseBothShapes_AndFindCritical()
    {
        var alerts = DependencyAlerts.Parse("""
            [{"type":"dependabot-alert","severity":"critical","metadata":{"package":"a","currentVersion":"1","fixVersion":"2","cveId":"CVE-1"}},
             {"package":"b","severity":"low","cve":"CVE-2"},
             {"severity":"high"}]
            """);

        alerts.Select(a => a.Package).Should().Equal("a", "b");
        alerts[0].Cve.Should().Be("CVE-1");
        alerts[0].IsCritical.Should().BeTrue();
        DependencyAlerts.AnyCritical(alerts).Should().BeTrue();
        DependencyAlerts.AnyCritical(alerts.Skip(1)).Should().BeFalse();
        DependencyAlerts.Parse("garbage").Should().BeEmpty();
    }

    [Test]
    public void SplitTriageItems_CriticalAlertsRunAlone_OthersTogether_RestStayInTriage()
    {
        var items = """
            [{"type":"issue","number":7,"title":"bug"},
             {"type":"dependabot-alert","severity":"critical","metadata":{"package":"a","cveId":"CVE-1"}},
             {"type":"dependabot-alert","severity":"medium","metadata":{"package":"b"}},
             {"type":"codeql-alert","title":"sql injection"},
             {"type":"dependabot-alert","severity":"Critical","metadata":{"package":"c"}},
             {"type":"dependabot-alert","severity":"low","metadata":{"package":"d"}}]
            """;

        var (kept, count, runs) = DependencyAlerts.SplitTriageItems(items);

        count.Should().Be(2);
        kept.Should().Contain("bug").And.Contain("codeql-alert").And.NotContain("dependabot-alert");
        runs.Should().HaveCount(3);
        DependencyAlerts.Parse(runs[0]).Select(a => a.Package).Should().Equal("a");
        DependencyAlerts.Parse(runs[1]).Select(a => a.Package).Should().Equal("c");
        DependencyAlerts.Parse(runs[2]).Select(a => a.Package).Should().Equal("b", "d");
    }

    [Test]
    public void SplitTriageItems_NoAlerts_NoRuns()
    {
        var (_, count, runs) = DependencyAlerts.SplitTriageItems("""[{"type":"issue"}]""");
        count.Should().Be(1);
        runs.Should().BeEmpty();
    }

    [Test]
    public void TrackingIssue_ScheduledIsShared_CriticalIsItsOwn()
    {
        DependencyGrouping.TrackingIssue([], critical: false).Title.Should().Be("Dependency updates");
        var alerts = new[] { new DependencyAlert("lodash", "4.17.20", "4.17.21", "CVE-2021-23337", "critical") };
        DependencyGrouping.TrackingIssue(alerts, critical: true).Title.Should().Be("Security update: lodash (CVE-2021-23337)");
    }

    [Test]
    public void TheApplyPlan_CarriesWhatItsPromptNames_AndNoInstructions()
    {
        var plan = JsonDocument.Parse(DependencyGrouping.ApplyPlanJson(DependencyGrouping.Group([C("a", "patch")], false), "acme/shop", "main")).RootElement;

        plan.TryGetProperty("task", out _).Should().BeFalse("the stored prompt says what to do");
        plan.GetProperty("repository").GetString().Should().Be("acme/shop");
        var group = plan.GetProperty("approvedUpdates")[0];
        group.GetProperty("name").GetString().Should().Be("patch and minor updates");
        group.GetProperty("packages")[0].GetProperty("package").GetString().Should().Be("a");
        plan.TryGetProperty("instructions", out _).Should().BeFalse();
    }

    [TestCase(true, "only the packages in alerts")]
    [TestCase(false, "every dependency of the repository")]
    public void TheScanPlan_SaysItsScope(bool critical, string scope)
        => JsonDocument.Parse(DependencyGrouping.ScanPlanJson([], critical, "main")).RootElement
            .GetProperty("scope").GetString().Should().Be(scope);

    [Test]
    public void IssueDrafts_LabelMajorsAndTheAllFailedCase()
    {
        var majors = DependencyGrouping.MajorIssueDrafts([C("react", "major", verdict: "needs-work")]);
        JsonSerializer.Serialize(majors).Should().Contain("tamma:deps-major").And.Contain("Update react to 2.0.0");

        var failed = DependencyGrouping.AllFailedIssueDraft(
            new DependencyApplyResult([], [("security fixes", "tests failed")]), new DateOnly(2026, 12, 2));
        JsonSerializer.Serialize(failed).Should().Contain("Dependency updates failed (2026-12-02)").And.Contain("tests failed");
    }

    [Test]
    public void PullRequestSummary_ListsGroupsCvesAndSkips()
    {
        var plan = DependencyGrouping.Group(new[]
        {
            C("lodash", "patch", cve: "CVE-1"),
            C("axios", "minor"),
            C("react", "major", verdict: "skip"),
            C("vue", "major", verdict: "needs-work"),
        }, false);
        var text = DependencyGrouping.PullRequestSummary(plan,
            new DependencyApplyResult(["security fixes"], [("patch and minor updates", "build failed")]));

        text.Should().Contain("✅ security fixes").And.Contain("fixes CVE-1")
            .And.Contain("❌ patch and minor updates").And.Contain("build failed")
            .And.Contain("`react` 2.0.0").And.Contain("`vue` 2.0.0").And.Contain("Dependabot");
    }

    [Test]
    public void EventNames_AreCanonical()
    {
        foreach (var name in new[]
                 {
                     DependencyUpdateEvents.Started, DependencyUpdateEvents.NothingToDo, DependencyUpdateEvents.MajorReviewed,
                     DependencyUpdateEvents.GroupFailed, DependencyUpdateEvents.PrOpened, DependencyUpdateEvents.IssueFiled,
                     DependencyUpdateEvents.Completed, DependencyUpdateEvents.Escalated, DependencyUpdateEvents.Failed,
                 })
            name.Should().MatchRegex(@"^DEPS(\.[A-Z][A-Z0-9_]*){2}$");
        DependencyUpdateEvents.IsFailure(DependencyUpdateEvents.Failed).Should().BeTrue();
        DependencyUpdateEvents.IsFailure(DependencyUpdateEvents.PrOpened).Should().BeFalse();
    }
}
