using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Release;

namespace Tamma.Activities.Tests.Release;

[TestFixture]
public class ReleaseFlowTextTests
{
    private const string Commits = """[{"sha":"abcdef1234","message":"feat: add x\n\nbody"},{"sha":"12","message":"fix: y"}]""";

    [Test]
    public void ChangeList_IsOneShortLinePerCommit()
        => ReleaseFlowText.ChangeList(Commits).Should().Be("- abcdef1 feat: add x\n- 12 fix: y");

    [Test]
    public void CommitMessages_KeepTheBody_ForTheVersionRule()
        => ReleaseFlowText.CommitMessages(Commits).Should().Equal("feat: add x\n\nbody", "fix: y");

    [TestCase(null)]
    [TestCase("not json")]
    [TestCase("{}")]
    public void UnreadableCommits_AreEmpty(string? json)
    {
        ReleaseFlowText.ChangeList(json).Should().BeEmpty();
        ReleaseFlowText.CommitMessages(json).Should().BeEmpty();
    }

    [Test]
    public void ReadStrings_DropsBlanks_AndUnreadableIsEmpty()
    {
        ReleaseFlowText.ReadStrings("""["a","", " "]""").Should().Equal("a");
        ReleaseFlowText.ReadStrings("nope").Should().BeEmpty();
    }

    [Test]
    public void LlmReply_IsTheTextOfASuccessfulCall_ElseNull()
    {
        ReleaseFlowText.LlmReply(new Dictionary<string, object> { ["success"] = true, ["llmResponse"] = " notes " })
            .Should().Be("notes");
        ReleaseFlowText.LlmReply(new Dictionary<string, object> { ["success"] = false, ["llmResponse"] = "x" }).Should().BeNull();
        ReleaseFlowText.LlmReply(new Dictionary<string, object> { ["success"] = true, ["llmResponse"] = "  " }).Should().BeNull();
        ReleaseFlowText.LlmReply(null).Should().BeNull();
    }

    [Test]
    public void AgentPlan_CarriesVersionNotesAndConfig_ButNamesNoTool()
    {
        var json = ReleaseFlowText.AgentPlanJson("1.2.0", "v1.1.0", "### Added\n- x", """{"changelog":"HISTORY.md"}""");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("version").GetString().Should().Be("1.2.0");
        root.GetProperty("tag").GetString().Should().Be("v1.2.0");
        root.GetProperty("releaseNotes").GetString().Should().Contain("- x");
        root.GetProperty("releaseConfig").GetProperty("changelog").GetString().Should().Be("HISTORY.md");
        root.TryGetProperty("tasks", out _).Should().BeFalse("how to work is the stored prompt's");

        using var noConfig = JsonDocument.Parse(ReleaseFlowText.AgentPlanJson("0.1.0", "", "n", null));
        noConfig.RootElement.GetProperty("releaseConfig").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Test]
    public void PullRequestBody_HasTheNotesAndSaysWhatMergingDoes()
    {
        var body = ReleaseFlowText.PullRequestBody("1.2.0", "v1.1.0", "### Fixed\n- y");
        body.Should().Contain("## Release 1.2.0").And.Contain("Changes since v1.1.0").And.Contain("- y")
            .And.Contain("Merging this pull request releases v1.2.0");
        ReleaseFlowText.PullRequestBody("0.1.0", "", "n").Should().Contain("First release.");
    }

    [Test]
    public void CollectRead_FailsClosed_WithoutASuccessfulAnswer()
    {
        CollectReleaseChangesActivity.Read(null).Error.Should().NotBeNull();
        CollectReleaseChangesActivity.Read(new GitCallResponse { Success = false, FailureCode = "NOT_FOUND" }).Error.Should().Be("NOT_FOUND");
    }

    [Test]
    public void CollectRead_MapsTagCommitsAndBlockers()
    {
        var read = CollectReleaseChangesActivity.Read(new GitCallResponse
        {
            Success = true,
            LastReleaseTag = "v1.0.0",
            Commits = new[] { new GitCommitSummaryDto { Sha = "s1", Message = "feat: a" } },
            ReleaseBlockers = new[] { "#3 broken" },
        });
        read.Error.Should().BeNull();
        read.LastTag.Should().Be("v1.0.0");
        read.CommitCount.Should().Be(1);
        ReleaseFlowText.CommitMessages(read.CommitsJson).Should().Equal("feat: a");
        ReleaseFlowText.ReadStrings(read.BlockersJson).Should().Equal("#3 broken");
    }

    [Test]
    public void GitStepCheck_FailsClosed()
    {
        ReleaseGitStepActivity.Check("bogus", new GitCallResponse { Success = true }).Should().NotBeNull();
        ReleaseGitStepActivity.Check("close-pr", new GitCallResponse { Success = true }).Should().NotBeNull();
        ReleaseGitStepActivity.Check(ReleaseGitStepActivity.CreateBranch, null).Should().NotBeNull();
        ReleaseGitStepActivity.Check(ReleaseGitStepActivity.OpenPullRequest, new GitCallResponse { Success = true, PrNumber = 0 })
            .Should().Be("the pull request was not created");
        ReleaseGitStepActivity.Check(ReleaseGitStepActivity.OpenPullRequest, new GitCallResponse { Success = true, PrNumber = 9 }).Should().BeNull();
    }

    [Test]
    public void ReleaseEvent_TagsRepoAndVersion()
    {
        var evt = EmitReleaseEventActivity.BuildTammaEvent(
            Tamma.Core.Release.ReleaseEvents.Failed, "acme/w", "1.2.0", Guid.Empty, new Dictionary<string, object?> { ["reason"] = "x" });
        evt.Status.Should().Be("error");
        evt.Tags!["repository"].Should().Be("acme/w");
        evt.Tags["version"].Should().Be("1.2.0");
        evt.Data!["reason"].Should().Be("x");
    }
}
