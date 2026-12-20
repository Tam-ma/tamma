using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>Semver, ranges, the bump rules, file parsing and the safety bounds, on synthetic input.</summary>
[TestFixture]
public class FlowVersioningTests
{
    // ── semver and ranges ───────────────────────────────────────────────

    [TestCase("1.0.0", true)]
    [TestCase("10.20.30", true)]
    [TestCase("01.0.0", false)]
    [TestCase("1.0", false)]
    [TestCase("1.0.0-beta", false)]
    [TestCase("v1.0.0", false)]
    [TestCase("", false)]
    public void Parses_only_plain_major_minor_patch(string text, bool ok)
        => FlowSemVer.TryParse(text, out _).Should().Be(ok);

    [TestCase("1.0.0", "1.0.1", FlowBump.Patch)]
    [TestCase("1.0.9", "1.1.0", FlowBump.Minor)]
    [TestCase("1.9.9", "2.0.0", FlowBump.Major)]
    [TestCase("1.2.0", "1.2.0", FlowBump.None)]
    [TestCase("1.2.0", "1.1.0", FlowBump.None)]
    public void Bump_between_versions(string from, string to, FlowBump bump)
        => FlowSemVer.Parse(from).BumpTo(FlowSemVer.Parse(to)).Should().Be(bump);

    [TestCase("^1.2.0", "1.2.0", true)]
    [TestCase("^1.2.0", "1.9.3", true)]
    [TestCase("^1.2.0", "1.1.9", false)]
    [TestCase("^1.2.0", "2.0.0", false)]
    [TestCase("~1.2.0", "1.2.7", true)]
    [TestCase("~1.2.0", "1.3.0", false)]
    [TestCase("1.2.0", "1.2.0", true)]
    [TestCase("1.2.0", "1.2.1", false)]
    public void Ranges_match_compatible_versions(string range, string version, bool matches)
        => FlowVersionRange.Parse(range).Matches(FlowSemVer.Parse(version)).Should().Be(matches);

    [TestCase(">=1", 1)]
    [TestCase(">=12", 12)]
    [TestCase("1", 0)]
    [TestCase(">=0", 0)]
    [TestCase(">= 1", 0)]
    [TestCase(">=x", 0)]
    [TestCase(">=1.0", 1)]
    [TestCase(">=1.0.0", 1)]
    [TestCase(">=1.1", 2)]
    [TestCase(">=1.", 0)]
    public void Engine_requirement_is_greater_or_equal_n(string text, int engine)
        => BrainFlowCatalog.ParseEngineRequirement(text).Should().Be(engine);

    // ── file parsing ────────────────────────────────────────────────────

    [Test]
    public void Parses_the_version_metadata()
    {
        var f = BrainFlowCatalog.Parse(Flow(version: "1.2.3", engine: ">=2", flows: new() { ["child"] = "^1.0.0" }), "demo/1.2.3.json");
        f.Key.Should().Be("demo@1.2.3");
        f.RequiresEngine.Should().Be(2);
        f.Subflows.Should().ContainKey("child").WhoseValue.ToString().Should().Be("^1.0.0");
        f.RunsIn(CellPool.Desktop).Should().BeTrue();
        f.RunsIn(CellPool.Saas).Should().BeFalse();
    }

    [TestCase("demo/1.0.1.json", "must be named demo/1.0.0.json")]
    [TestCase("other/1.0.0.json", "must be named demo/1.0.0.json")]
    public void Refuses_a_file_at_the_wrong_path(string path, string message)
        => FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow(), path))
            .Should().Throw<FormatException>().WithMessage($"*{message}*");

    [Test]
    public void Refuses_bad_metadata()
    {
        FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow(version: "1.0"))).Should().Throw<FormatException>().WithMessage("*major.minor.patch*");
        FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow(engine: "1"))).Should().Throw<FormatException>().WithMessage("*requires.engine*");
        FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow(flows: new() { ["child"] = "latest" }))).Should().Throw<FormatException>().WithMessage("*child*range*");
        FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow(pools: "[\"moon\"]"))).Should().Throw<FormatException>().WithMessage("*pools*");
        FluentActions.Invoking(() => BrainFlowCatalog.Parse(Flow().Replace("\"requires\"", "\"needs\""))).Should().Throw<FormatException>().WithMessage("*missing requires*");
    }

    // ── bump rules ──────────────────────────────────────────────────────

    [Test]
    public void A_value_change_is_a_patch()
        => Required(Flow(), Flow(version: "1.0.1", literal: "41")).Should().Be(FlowBump.Patch);

    [Test]
    public void An_added_step_is_minor_and_a_removed_or_retyped_step_is_major()
    {
        Required(Flow(), Flow(version: "1.1.0", extraStep: true)).Should().Be(FlowBump.Minor);
        Required(Flow(version: "1.1.0", extraStep: true), Flow(version: "2.0.0")).Should().Be(FlowBump.Major);
        Required(Flow(), Flow(version: "2.0.0", stepType: "Elsa.End")).Should().Be(FlowBump.Major);
    }

    [Test]
    public void Workflow_contract_changes_are_major_and_additions_minor()
    {
        Required(Flow(), Flow(version: "1.1.0", outcomes: "[\"Done\",\"Failed\"]")).Should().Be(FlowBump.Minor);
        Required(Flow(outcomes: "[\"Done\",\"Failed\"]"), Flow(version: "2.0.0")).Should().Be(FlowBump.Major);
    }

    [Test]
    public void A_higher_engine_other_pools_or_new_sub_flow_pins_are_minor()
    {
        Required(Flow(), Flow(version: "1.1.0", engine: ">=2")).Should().Be(FlowBump.Minor);
        Required(Flow(), Flow(version: "1.1.0", pools: "[\"desktop\",\"saas\"]")).Should().Be(FlowBump.Minor);
        Required(Flow(), Flow(version: "1.1.0", flows: new() { ["child"] = "^1.0.0" })).Should().Be(FlowBump.Minor);
    }

    [Test]
    public void A_rollback_republishes_an_earlier_version_as_a_patch()
    {
        var v100 = BrainFlowCatalog.Parse(Flow());
        var v110 = BrainFlowCatalog.Parse(Flow(version: "1.1.0", extraStep: true));
        var rollback = BrainFlowCatalog.Parse(Flow(version: "1.1.1", rollbackOf: "1.0.0"));
        FlowBumpRules.Required(v110, rollback, new[] { v100 }).Required.Should().Be(FlowBump.Patch);

        // Naming rollbackOf does not excuse content that differs from that version.
        var fake = BrainFlowCatalog.Parse(Flow(version: "1.1.1", rollbackOf: "1.0.0", literal: "7"));
        FlowBumpRules.Required(v110, fake, new[] { v100 }).Required.Should().Be(FlowBump.Major);
    }

    [Test]
    public void Identical_content_needs_no_bump()
        => Required(Flow(), Flow(version: "1.0.1")).Should().Be(FlowBump.None);

    private static FlowBump Required(string previous, string next)
        => FlowBumpRules.Required(BrainFlowCatalog.Parse(previous), BrainFlowCatalog.Parse(next)).Required;

    private static string Flow(
        string version = "1.0.0", string engine = ">=1", Dictionary<string, string>? flows = null, string pools = "[\"desktop\"]",
        string outcomes = "[\"Done\"]", bool extraStep = false, string stepType = "Elsa.WriteLine", string literal = "42",
        string? rollbackOf = null)
    {
        var requires = new JsonObject { ["engine"] = engine };
        if (flows is not null)
        {
            var f = new JsonObject();
            foreach (var (k, v) in flows) f[k] = v;
            requires["flows"] = f;
        }
        var props = new JsonObject { ["tamma:flowVersion"] = version, ["tamma:pools"] = JsonNode.Parse(pools) };
        if (rollbackOf is not null) props["tamma:rollbackOf"] = rollbackOf;
        var activities = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "Step1", ["type"] = stepType, ["version"] = 1,
                ["text"] = new JsonObject { ["typeName"] = "String", ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = literal } },
            },
        };
        if (extraStep) activities.Add(new JsonObject { ["id"] = "Step2", ["type"] = "Elsa.WriteLine", ["version"] = 1 });
        return new JsonObject
        {
            ["definitionId"] = "demo",
            ["name"] = "Demo",
            ["version"] = 1,
            ["requires"] = requires,
            ["customProperties"] = props,
            ["variables"] = new JsonArray(),
            ["outcomes"] = JsonNode.Parse(outcomes),
            ["root"] = new JsonObject
            {
                ["id"] = "Flowchart1", ["type"] = "Elsa.Flowchart", ["version"] = 1,
                ["activities"] = activities, ["connections"] = new JsonArray(),
            },
        }.ToJsonString();
    }

    // ── safety bounds ───────────────────────────────────────────────────

    private const string IssueJson = "{\"title\":\"t\"}";

    [Test]
    public void An_explicit_fan_out_width_wins_over_the_flow_default()
    {
        DesktopCyclePolicy.FanOutWidthFor(new[] { "fanout:2" }, fanOutLabels: null, defaultWidth: 8).Should().Be(2);
        DesktopCyclePolicy.FanOutWidthFor(new[] { "fanout" }, fanOutLabels: null, defaultWidth: 8).Should().Be(8);
    }

    [Test]
    public void The_client_is_told_the_flow_definitions_retry_budget()
    {
        var withBudget = DesktopCyclePolicy.Initial(IssueJson, isChild: true, stageRetries: new Dictionary<string, int> { ["implement"] = 0 });
        DesktopCyclePolicy.StepFor(withBudget).MaxRetries.Should().Be(0);
        var without = DesktopCyclePolicy.Initial(IssueJson, isChild: true);
        DesktopCyclePolicy.StepFor(without).MaxRetries.Should().Be((byte)DesktopCyclePolicy.MaxRetriesFor(DesktopCyclePolicy.Implement));
    }

    /// <summary>Feeds each policy values far outside its bounds and checks it lands on the catalog's bounds.</summary>
    [Test]
    public void Policies_clamp_to_the_published_safety_bounds()
    {
        static BrainSafetyBounds.Bound B(string type, string input) => BrainSafetyBounds.For($"Tamma.BrainCell.{type}", input)!;

        var cycleHigh = DesktopCyclePolicy.Initial(IssueJson, isChild: false, defaultHumanWaitTimeoutSeconds: int.MaxValue,
            maxReviewRounds: 10_000, stepBudget: 10_000, fanOutDefaultWidth: 10_000,
            stageRetries: new Dictionary<string, int> { ["verify"] = 10_000 });
        cycleHigh.StepBudget.Should().Be(B("DesktopCycleInitActivity", "maxSteps").Max);
        cycleHigh.MaxReviewRounds.Should().Be(B("DesktopCycleInitActivity", "maxReviewRounds").Max);
        cycleHigh.StageRetries!["verify"].Should().Be(B("DesktopCycleInitActivity", "stageRetriesJson").Max);
        var cycleLow = DesktopCyclePolicy.Initial(IssueJson, isChild: false, stepBudget: -5,
            stageRetries: new Dictionary<string, int> { ["verify"] = -5 });
        cycleLow.StepBudget.Should().Be(B("DesktopCycleInitActivity", "maxSteps").Min);
        cycleLow.StageRetries!["verify"].Should().Be(B("DesktopCycleInitActivity", "stageRetriesJson").Min);

        var triage = DesktopTriagePolicy.Initial(IssueJson, stepBudget: 10_000, reviewRoundLimit: 10_000, retryLimit: 10_000);
        triage.StepBudget.Should().Be(B("DesktopTriageInitActivity", "maxSteps").Max);
        triage.ReviewRoundLimit.Should().Be(B("DesktopTriageInitActivity", "maxReviewRounds").Max);
        triage.RetryLimit.Should().Be(B("DesktopTriageInitActivity", "maxRetries").Max);

        var coding = DesktopCodingPolicy.Initial(IssueJson, isChild: false, maxGreenAttempts: 10_000, waitTimeoutSeconds: int.MaxValue,
            maxReviewRounds: 10_000, stepBudget: 10_000, debugRoundLimit: 10_000);
        coding.StepBudget.Should().Be(B("DesktopCodingInitActivity", "maxSteps").Max);
        coding.DebugRoundLimit.Should().Be(B("DesktopCodingInitActivity", "maxDebugRounds").Max);
        coding.MaxGreenAttempts.Should().Be(B("DesktopCodingInitActivity", "maxGreenAttempts").Max);
        coding.WaitTimeoutSeconds.Should().Be(B("DesktopCodingInitActivity", "waitTimeoutSeconds").Max);

        var debug = DesktopDebugPolicy.Initial(maxReproAttempts: 10_000, maxRounds: 10_000, maxFixRounds: 10_000,
            waitTimeoutSeconds: 1, maxInstrumentRounds: 10_000, intakeRoundLimit: 10_000, retryLimit: 10_000);
        debug.MaxReproAttempts.Should().Be(B("DesktopDebugInitActivity", "maxReproAttempts").Max);
        debug.MaxRounds.Should().Be(B("DesktopDebugInitActivity", "maxRounds").Max);
        debug.MaxFixRounds.Should().Be(B("DesktopDebugInitActivity", "maxFixRounds").Max);
        debug.MaxInstrumentRounds.Should().Be(B("DesktopDebugInitActivity", "maxInstrumentRounds").Max);
        debug.IntakeRoundLimit.Should().Be(B("DesktopDebugInitActivity", "maxIntakeRounds").Max);
        debug.RetryLimit.Should().Be(B("DesktopDebugInitActivity", "maxRetries").Max);
        debug.WaitTimeoutSeconds.Should().Be(B("DesktopDebugInitActivity", "waitTimeoutSeconds").Min);

        var requirements = DesktopRequirementsPolicy.Initial(maxRounds: 10_000, waitTimeoutSeconds: int.MaxValue, retryLimit: 10_000);
        requirements.MaxRounds.Should().Be(B("DesktopRequirementsInitActivity", "maxRounds").Max);
        requirements.RetryLimit.Should().Be(B("DesktopRequirementsInitActivity", "maxRetries").Max);
        requirements.WaitTimeoutSeconds.Should().Be(B("DesktopRequirementsInitActivity", "waitTimeoutSeconds").Max);
        WaitForHumanResponseActivity.MaxTimeoutSeconds.Should().Be(B("DesktopRequirementsInitActivity", "waitTimeoutSeconds").Max);
    }
}
