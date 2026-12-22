using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Debugging;

namespace Tamma.Core.Tests.Debugging;

[TestFixture]
public class TddTaskRunTests
{
    [TestCase("a", "b", "b", null)]
    [TestCase("a", "b", "", TddTaskRun.Reason.ResultMissing)]
    [TestCase("a", "a", "", TddTaskRun.Reason.ResultMissing)]
    [TestCase("a", "a", "a", TddTaskRun.Reason.NothingPushed)]
    [TestCase("a", "a", "b", TddTaskRun.Reason.NothingPushed)]
    [TestCase("a", "b", "c", TddTaskRun.Reason.HeadMismatch)]
    [TestCase("", "b", "b", TddTaskRun.Reason.BranchUnreadable)]
    [TestCase("a", "", "b", TddTaskRun.Reason.BranchUnreadable)]
    public void JudgePush_BelievesTheBranch_NotTheAgent(string before, string after, string reported, string? expected)
        => TddTaskRun.JudgePush(before, after, reported).Should().Be(expected);

    [Test]
    public void PlanJson_KeepsTheTask_AndAddsWhatFailedBefore()
    {
        var first = JsonNode.Parse(TddTaskRun.PlanJson("""{"id":"T1","title":"x"}""", "", ""))!;
        first["id"]!.ToString().Should().Be("T1");
        first["previousAttempt"].Should().BeNull();

        var retry = JsonNode.Parse(TddTaskRun.PlanJson("Add a total", "2 tests fail", """[{"Description":"off by one"}]"""))!;
        retry["description"]!.ToString().Should().Be("Add a total");
        retry["previousAttempt"]!["failure"]!.ToString().Should().Be("2 tests fail");
        retry["previousAttempt"]!["diagnosis"]![0]!["Description"]!.ToString().Should().Be("off by one");
    }

    [Test]
    public void PlanJson_CutsLongEvidence_AndRemovesCredentials()
    {
        var token = "ghp_" + new string('a', 36);
        var many = "[" + string.Join(",", Enumerable.Range(0, 50).Select(i => $$"""{"Rank":{{i}},"Description":"{{new string('d', 500)}}"}""")) + "]";
        var plan = TddTaskRun.PlanJson("x", $"clone failed for {token} " + new string('f', 20_000), many);

        plan.Should().NotContain(token);
        plan.Length.Should().BeLessThan(20_000);
        JsonNode.Parse(plan)!["previousAttempt"]!["diagnosis"]!.AsArray().Count.Should().BeInRange(1, 49);
    }

    [Test]
    public void Describe_IsFixedWords_AndOnlyFailureHasTheEvidence()
    {
        var ci = new Dictionary<string, object> { ["teachingFeedback"] = "expected 3 but was 4" };
        TddTaskRun.Failure(TddTaskRun.Reason.TestsFailed, "the agent said", "abc", ci)
            .Should().Be("the tests failed on the pushed commit (abc): the agent said\nteachingFeedback: expected 3 but was 4");
        TddTaskRun.Describe(TddTaskRun.Reason.TestsFailed).Should().Be("the tests failed on the pushed commit");
        TddTaskRun.Describe("text that is no reason code").Should().Be("the TDD cycle failed");
        TddTaskRun.IsRetryable(TddTaskRun.Reason.ResultMissing).Should().BeTrue();
    }

    [TestCase("", false)]
    [TestCase("{}", false)]
    [TestCase("Add a total", true)]
    [TestCase("""{"id":"T1"}""", true)]
    public void HasTask(string task, bool expected) => TddTaskRun.HasTask(task).Should().Be(expected);
}
