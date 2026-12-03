using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Debugging;

namespace Tamma.Core.Tests.Debugging;

[TestFixture]
public class DebugFlowsTests
{
    [TestCase("local", "local")]
    [TestCase(" DEV ", "dev")]
    [TestCase("qa", "qa")]
    [TestCase("Staging", "staging")]
    [TestCase("prod", "prod")]
    [TestCase("", "prod")]
    [TestCase(null, "prod")]
    [TestCase("production-eu", "prod")]
    [TestCase("uat", "prod")]
    public void AnUnlabelledOrUnknownEnvironment_IsProd(string? input, string expected)
        => DebugEnvironment.Normalize(input).Should().Be(expected);

    [TestCase("local", DebugAccess.Auto)]
    [TestCase("dev", DebugAccess.Auto)]
    [TestCase("qa", DebugAccess.Ask)]
    [TestCase("staging", DebugAccess.Human)]
    [TestCase("prod", DebugAccess.Never)]
    [TestCase(null, DebugAccess.Never)]
    public void Attach_FollowsTheAccessTable(string? env, DebugAccess expected)
        => DebugAccessTable.Attach(env).Should().Be(expected);

    [Test]
    public void OnlyAutoAttaches_ProdNever()
    {
        DebugFlows.MayAttach("local").Should().BeTrue();
        DebugFlows.MayAttach("dev").Should().BeTrue();
        DebugFlows.MayAttach("qa").Should().BeFalse("ask is not done without a person");
        DebugFlows.MayAttach("staging").Should().BeFalse();
        DebugFlows.MayAttach("prod").Should().BeFalse();
        DebugFlows.MayAttach("anything-else").Should().BeFalse("an unlabelled environment is prod");
    }

    [Test]
    public void Telemetry_IsAlwaysAuto_ShellIsHumanFromStaging()
    {
        foreach (var env in new[] { "local", "dev", "qa", "staging", "prod" })
            DebugAccessTable.Telemetry(env).Should().Be(DebugAccess.Auto);
        DebugAccessTable.Shell("qa").Should().Be(DebugAccess.Ask);
        DebugAccessTable.Shell("staging").Should().Be(DebugAccess.Human);
        DebugAccessTable.Shell("prod").Should().Be(DebugAccess.Human);
    }

    [Test]
    public void FirstStep_LocalReproduces_EverythingElseReadsTelemetry()
    {
        DebugFlows.FirstStep("local").Should().Be(DebugFlows.Step.Reproduce);
        foreach (var env in new[] { "dev", "qa", "staging", "prod", "" })
            DebugFlows.FirstStep(env).Should().Be(DebugFlows.Step.Telemetry);
    }

    [Test]
    public void AfterTelemetry_RoutesEveryCase()
    {
        var ok = new TelemetryReport(true, "GET /orders 500 order_id=[REDACTED] took 3000ms", "", false);
        DebugFlows.AfterTelemetry("dev", ok).Should().Be(DebugFlows.Step.Diagnose);
        DebugFlows.AfterTelemetry("staging", ok).Should().Be(DebugFlows.Step.Diagnose);
        DebugFlows.AfterTelemetry("prod", ok).Should().Be(DebugFlows.Step.WithoutData);
        DebugFlows.AfterTelemetry(null, ok).Should().Be(DebugFlows.Step.WithoutData, "unlabelled is prod");
        DebugFlows.AfterTelemetry("prod", null).Should().Be(DebugFlows.Step.Failed);
        DebugFlows.AfterTelemetry("prod", ok with { Available = false }).Should().Be(DebugFlows.Step.NoTelemetry);
        DebugFlows.AfterTelemetry("dev", ok with { Evidence = "user jane@corp.io failed" }).Should().Be(DebugFlows.Step.Leak);
        DebugFlows.AfterTelemetry("prod", ok with { Evidence = "", Unredacted = true }).Should().Be(DebugFlows.Step.Leak);
        DebugFlows.AfterTelemetry("dev", ok with { Attached = true }).Should().Be(DebugFlows.Step.Diagnose);
        foreach (var env in new[] { "qa", "staging", "prod", "" })
            DebugFlows.AfterTelemetry(env, ok with { Attached = true }).Should().Be(DebugFlows.Step.Failed, "attaching there is not automatic");
    }

    [Test]
    public void ParseTelemetry_FailsClosed()
    {
        DebugFlows.ParseTelemetry(null).Should().BeNull();
        DebugFlows.ParseTelemetry("not json").Should().BeNull();
        DebugFlows.ParseTelemetry("{\"telemetry\":\"maybe\"}").Should().BeNull();
        DebugFlows.ParseTelemetry("{\"telemetry\":\"available\",\"evidence\":\"\"}").Should().BeNull("available needs evidence");

        var missing = DebugFlows.ParseTelemetry("{\"telemetry\":\"missing\"}");
        missing!.Available.Should().BeFalse();

        var ok = DebugFlows.ParseTelemetry("{\"telemetry\":\"available\",\"evidence\":\"500 on /x\",\"missingSignal\":\"no span on db call\",\"attached\":true}");
        ok!.Available.Should().BeTrue();
        ok.Evidence.Should().Be("500 on /x");
        ok.MissingSignal.Should().Be("no span on db call");
        ok.Attached.Should().BeTrue();

        var unredacted = DebugFlows.ParseTelemetry("{\"telemetry\":\"unredacted\",\"evidence\":\"jane@corp.io\"}");
        unredacted!.Unredacted.Should().BeTrue();
        unredacted.Evidence.Should().BeEmpty("the values are never kept");
    }

    [Test]
    public void ParseRebuildAndReproduce_NeedTheirFlag()
    {
        DebugFlows.ParseRebuild("{\"path\":\"x\"}").Should().BeNull();
        DebugFlows.ParseRebuild("{\"enoughSignal\":false,\"missingSignal\":\"span\"}")!.EnoughSignal.Should().BeFalse();
        DebugFlows.ParseReproduce("{\"how\":\"x\"}").Should().BeNull();
        DebugFlows.ParseReproduce("{\"reproduced\":\"yes\"}").Should().BeNull();
        var r = DebugFlows.ParseReproduce("{\"reproduced\":true,\"how\":\"dotnet test --filter X\"}");
        r!.Reproduced.Should().BeTrue();
        r.How.Should().Be("dotnet test --filter X");
    }

    [TestCase("contact jane.doe@example.com", "email")]
    [TestCase("auth eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.sig_part", "jwt")]
    [TestCase("Authorization: Bearer abcdefghijklmnop1234", "credential")]
    [TestCase("key=sk-ant-abcdef123456", "credential")]
    [TestCase("-----BEGIN RSA PRIVATE KEY-----", "private-key")]
    [TestCase("postgres://app:hunter2@db:5432/x", "credential")]
    [TestCase("card 4111 1111 1111 1111 declined", "card-number")]
    [TestCase("card 4111111111111111 declined", "card-number")]
    public void RedactionCheck_FindsLeaks(string evidence, string kind)
        => RedactionCheck.Find(evidence).Should().Contain(kind);

    [TestCase("GET /orders/[REDACTED] 500 in 3021ms")]
    [TestCase("ts=1733155200000 status=500 retries=3")]
    [TestCase("order_id=12345 amount=<decimal> user=<redacted>")]
    [TestCase("")]
    [TestCase(null)]
    public void RedactionCheck_PassesCleanEvidence(string? evidence)
        => RedactionCheck.IsClean(evidence).Should().BeTrue();

    [Test]
    public void CleanOrEmpty_DropsALeakyNote()
    {
        RedactionCheck.CleanOrEmpty("add order_id to the checkout span").Should().Be("add order_id to the checkout span");
        RedactionCheck.CleanOrEmpty("user bob@corp.io had no span").Should().BeEmpty();
    }

    [Test]
    public void Findings_AreObservabilityIssues_WithNoEvidence()
    {
        var noTelemetry = Single(DebugFlows.NoTelemetryFindingJson(null, 42));
        noTelemetry.Title.Should().Contain("prod");
        noTelemetry.Labels.Should().Equal(DebugFlows.FindingLabel);
        noTelemetry.Labels.Should().OnlyContain(l => l.StartsWith("tamma:"));

        var leak = Single(DebugFlows.LeakFindingJson("staging", new[] { "email", "jwt" }, 7));
        leak.Body.Should().Contain("email, jwt").And.Contain("#7");

        var blind = Single(DebugFlows.BlindSpotFindingJson(9, "user ann@corp.io had no trace"));
        blind.Body.Should().NotContain("ann@corp.io", "a leaky note is never written to an issue");
        Single(DebugFlows.BlindSpotFindingJson(9, "no span around the payment call")).Body
            .Should().Contain("no span around the payment call");
    }

    [Test]
    public void TelemetryPlan_NamesNoTool_AndForbidsAttachInProd()
    {
        var prod = JsonDocument.Parse(DebugFlows.TelemetryPlanJson(null, "500s on checkout")).RootElement;
        prod.GetProperty("environment").GetString().Should().Be("prod");
        prod.GetProperty("attachDebugger").GetString().Should().Be("not-allowed");
        prod.GetProperty("serverShell").GetString().Should().Be("not-allowed");
        prod.GetProperty("redacted").GetBoolean().Should().BeTrue();

        var dev = JsonDocument.Parse(DebugFlows.TelemetryPlanJson("dev", "x")).RootElement;
        dev.GetProperty("attachDebugger").GetString().Should().Be("allowed");

        var text = DebugFlows.TelemetryPlanJson("dev", "x").ToLowerInvariant();
        foreach (var tool in new[] { "datadog", "sentry", "grafana", "loki", "elastic", "cloudwatch" })
            text.Should().NotContain(tool, "the agent picks the tools");
    }

    [Test]
    public void Plans_CapEvidence()
    {
        var huge = new string('x', DebugFlows.MaxEvidenceChars * 2);
        DebugFlows.RebuildPlanJson("s", huge).Length.Should().BeLessThan(DebugFlows.MaxEvidenceChars + 2_000);
    }

    private static (string Title, string Body, string[] Labels) Single(string json)
    {
        var items = JsonDocument.Parse(json).RootElement;
        items.GetArrayLength().Should().Be(1);
        var o = items[0];
        return (o.GetProperty("title").GetString()!, o.GetProperty("body").GetString()!,
            o.GetProperty("labels").EnumerateArray().Select(l => l.GetString()!).ToArray());
    }
}
