using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Security;

namespace Tamma.Core.Tests.Security;

[TestFixture]
public class SecurityScanGateTests
{
    private static SecurityScanner Ran(string name, string kind) => new(name, kind, SecurityScanner.Ran, null);
    private static SecurityScanner Unavailable(string name, string kind) => new(name, kind, SecurityScanner.Unavailable, "not installed");
    private static SecurityScanner NotApplicable(string name, string kind) => new(name, kind, SecurityScanner.NotApplicable, null);

    private static SecurityFinding Finding(string severity, string kind = "dependencies")
        => new("npm-audit", kind, severity, "GHSA-1", "lodash prototype pollution", "package-lock.json", null, "lodash", "4.17.0", "https://example.test/a");

    private static SecurityScanReport Report(IEnumerable<SecurityScanner> scanners, params SecurityFinding[] findings)
        => new("passed", scanners.ToList(), findings.ToList());

    private static readonly SecurityScanner[] AllRan =
    {
        Ran("gitleaks", SecurityScanner.KindSecrets), Ran("npm-audit", SecurityScanner.KindDependencies),
        Unavailable("semgrep", SecurityScanner.KindSast),
    };

    [Test]
    public void NoReport_IsUnavailable_NeverPassed()
    {
        var d = SecurityScanGate.Evaluate(null, "the scan run timed out");
        d.Status.Should().Be(SecurityScanGate.Unavailable);
        d.Detail.Should().Contain("timed out");
    }

    [Test]
    public void CleanReport_WithSecretsAndDependencyCoverage_Passes_EvenWithoutSast()
    {
        var d = SecurityScanGate.Evaluate(Report(AllRan));
        d.Status.Should().Be(SecurityScanGate.Passed);
        d.Detail.Should().Contain("semgrep", "a scanner that did not run is named even on a pass");
    }

    [TestCase("high")]
    [TestCase("critical")]
    [TestCase("CRITICAL")]
    public void AHighOrCriticalFinding_Blocks(string severity)
    {
        var d = SecurityScanGate.Evaluate(Report(AllRan, Finding("low"), Finding(severity)));
        d.Status.Should().Be(SecurityScanGate.Blocked);
        d.BlockingFindings.Should().ContainSingle();
    }

    [TestCase("medium")]
    [TestCase("moderate")]
    [TestCase("low")]
    [TestCase("info")]
    public void LowerSeverities_DoNotBlock(string severity)
        => SecurityScanGate.Evaluate(Report(AllRan, Finding(severity))).Status.Should().Be(SecurityScanGate.Passed);

    [Test]
    public void AFindingAlreadyOnTheBaseBranch_IsListedButDoesNotBlock()
    {
        var report = Report(AllRan, Finding("critical") with { Preexisting = true });
        var d = SecurityScanGate.Evaluate(report);
        d.Status.Should().Be(SecurityScanGate.Passed);
        SecurityScanGate.BuildComment(d, report).Should().Contain("already on the base branch");
        SecurityScanReport.Parse(report.ToJson())!.Findings.Single().Preexisting.Should().BeTrue();
    }

    [Test]
    public void AnUnknownSeverity_BlocksRatherThanPasses()
        => SecurityScanGate.Evaluate(Report(AllRan, Finding("weird"))).Status.Should().Be(SecurityScanGate.Blocked);

    [Test]
    public void TheRunnersOwnStatus_IsNotTrusted()
    {
        var lying = new SecurityScanReport("passed", AllRan, new[] { Finding("critical") });
        SecurityScanGate.Evaluate(lying).Status.Should().Be(SecurityScanGate.Blocked);
        var noScanners = new SecurityScanReport("passed", Array.Empty<SecurityScanner>(), Array.Empty<SecurityFinding>());
        SecurityScanGate.Evaluate(noScanners).Status.Should().Be(SecurityScanGate.Unavailable);
    }

    [Test]
    public void SecretsScannerDidNotRun_IsUnavailable()
    {
        var d = SecurityScanGate.Evaluate(Report(new[]
        {
            Unavailable("gitleaks", SecurityScanner.KindSecrets), Ran("npm-audit", SecurityScanner.KindDependencies),
        }));
        d.Status.Should().Be(SecurityScanGate.Unavailable);
        d.Detail.Should().Contain("gitleaks");
    }

    [Test]
    public void ADependencyScannerThatCouldNotRun_IsUnavailable_UnlessThePlatformReviewRan()
    {
        var localOnly = Report(new[]
        {
            Ran("gitleaks", SecurityScanner.KindSecrets), Ran("npm-audit", SecurityScanner.KindDependencies),
            Unavailable("dotnet-vulnerable", SecurityScanner.KindDependencies),
            Unavailable(SecurityScanner.DependencyReview, SecurityScanner.KindDependencies),
        });
        SecurityScanGate.Evaluate(localOnly).Status.Should().Be(SecurityScanGate.Unavailable);

        var platform = Report(new[]
        {
            Ran("gitleaks", SecurityScanner.KindSecrets), Ran(SecurityScanner.DependencyReview, SecurityScanner.KindDependencies),
            Unavailable("dotnet-vulnerable", SecurityScanner.KindDependencies),
        });
        SecurityScanGate.Evaluate(platform).Status.Should().Be(SecurityScanGate.Passed);
    }

    [Test]
    public void NoDependencyManifests_IsNotApplicable_AndDoesNotMakeTheScanUnavailable()
    {
        var d = SecurityScanGate.Evaluate(Report(new[]
        {
            Ran("gitleaks", SecurityScanner.KindSecrets),
            Unavailable(SecurityScanner.DependencyReview, SecurityScanner.KindDependencies),
            NotApplicable("npm-audit", SecurityScanner.KindDependencies),
            NotApplicable("dotnet-vulnerable", SecurityScanner.KindDependencies),
        }));
        d.Status.Should().Be(SecurityScanGate.Passed);
    }

    [Test]
    public void ABlockingFinding_BlocksEvenWhenAnotherScannerWasUnavailable()
    {
        var d = SecurityScanGate.Evaluate(Report(new[]
        {
            Unavailable("gitleaks", SecurityScanner.KindSecrets), Ran("npm-audit", SecurityScanner.KindDependencies),
        }, Finding("high")));
        d.Status.Should().Be(SecurityScanGate.Blocked);
    }

    [Test]
    public void Parse_ReadsTheRunnerShape_AndClampsIt()
    {
        var json = """
        {"status":"blocked",
         "scanners":[{"name":"gitleaks","kind":"secrets","status":"ran","reason":null},
                     {"name":"semgrep","kind":"sast","status":"unavailable","reason":"semgrep is not installed"}],
         "findings":[{"scanner":"gitleaks","kind":"secrets","severity":"critical","rule":"aws-access-token",
                      "title":"AWS access token","file":"src/a.cs","line":12,"package":null,"version":null,"url":null}]}
        """;
        var report = SecurityScanReport.Parse(json)!;
        report.Scanners.Should().HaveCount(2);
        report.Findings.Should().ContainSingle().Which.Line.Should().Be(12);

        SecurityScanReport.Parse(null).Should().BeNull();
        SecurityScanReport.Parse("nope").Should().BeNull();
        SecurityScanReport.Parse("{\"status\":\"passed\"}").Should().BeNull("a report without a scanner list proves nothing");

        var many = string.Join(",", Enumerable.Repeat("{\"scanner\":\"s\",\"kind\":\"sast\",\"severity\":\"low\",\"title\":\"t\"}", SecurityScanReport.MaxFindings + 50));
        SecurityScanReport.Parse($"{{\"scanners\":[{{\"name\":\"s\",\"kind\":\"sast\",\"status\":\"ran\"}}],\"findings\":[{many}]}}")!
            .Findings.Should().HaveCount(SecurityScanReport.MaxFindings);
    }

    [Test]
    public void Parse_KeepsTheFindingsTruncatedFlag_AndATruncatedCleanReportIsUnavailable()
    {
        var report = SecurityScanReport.Parse(
            "{\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}],\"findings\":[],\"truncated\":true}")!;
        report.Truncated.Should().BeTrue();
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable,
            "findings were cut, so a clean result is not proven");
    }

    [Test]
    public void Comment_ListsBlockingFindingsFirst_AndNeverInventsAPass()
    {
        var report = Report(AllRan, Finding("low"), Finding("critical", "secrets") with { File = "src/a.cs", Line = 12, Title = "AWS access token", Package = null });
        var decision = SecurityScanGate.Evaluate(report);
        var body = SecurityScanGate.BuildComment(decision, report);
        body.Should().Contain("blocked").And.Contain("src/a.cs:12").And.Contain("AWS access token");
        body.IndexOf("critical", StringComparison.Ordinal).Should().BeLessThan(body.IndexOf("| low", StringComparison.Ordinal));
        body.Should().Contain("semgrep").And.Contain("not installed");

        var unavailable = SecurityScanGate.Evaluate(null, "the runner has no scan mode");
        SecurityScanGate.BuildComment(unavailable, null).Should().Contain("could not run").And.Contain("not passed")
            .And.Contain("the runner has no scan mode");
    }

    [Test]
    public void Report_CarriesTheScannedCommit_FromTheRunnerShapeAndBackFromItsOwnJson()
    {
        var report = SecurityScanReport.Parse(
            "{\"head_sha\":\"9f2c1a7d\",\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}],\"findings\":[]}")!;
        report.HeadSha.Should().Be("9f2c1a7d");
        SecurityScanReport.Parse(report.ToJson())!.HeadSha.Should().Be("9f2c1a7d");
        SecurityScanReport.Parse("{\"scanners\":[]}")!.HeadSha.Should().BeNull();
    }

    [Test]
    public void PostedScannerText_CannotMentionAnyone_OrInjectHtml()
    {
        var report = Report(AllRan, Finding("critical") with { Title = "see @octocat <script>x</script>", Rule = "<b>r</b>" });
        var body = SecurityScanGate.BuildComment(SecurityScanGate.Evaluate(report), report);
        body.Should().NotContain("@octocat").And.NotContain("<script>").And.NotContain("<b>");
        body.Should().Contain("&lt;script&gt;");
    }

    [Test]
    public void SessionId_IsStable()
        => SecurityScanGate.SessionId(42).Should().Be("adl-42-scan-0");
}
