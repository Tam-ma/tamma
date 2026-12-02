using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Webhooks.Handlers;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.Webhooks;

[TestFixture]
public class BasePushBranchSyncWebhookHandlerTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    private static PModels.PullRequest Pr(string source, string target = "main", bool draft = false,
        PModels.PullRequestState state = PModels.PullRequestState.Open, string number = "5")
        => new(number, "Title", "Body", source, target, state, draft, "https://x", "tamma-agent[bot]",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    [Test]
    public void PushedBranch_ReadsHeadsOnly()
    {
        BasePushBranchSyncWebhookHandler.PushedBranch(Json("{\"ref\":\"refs/heads/main\"}")).Should().Be("main");
        BasePushBranchSyncWebhookHandler.PushedBranch(Json("{\"ref\":\"refs/tags/v1\"}")).Should().BeNull();
        BasePushBranchSyncWebhookHandler.PushedBranch(Json("{\"ref\":\"refs/heads/main\",\"deleted\":true}")).Should().BeNull();
        BasePushBranchSyncWebhookHandler.PushedBranch(Json("{}")).Should().BeNull();
    }

    [Test]
    public void SelectPullRequests_KeepsOpenNonDraftTammaPrsOnTheBase()
    {
        var prs = new[]
        {
            Pr("tamma/1-a", number: "1"),
            Pr("adl/2-b", number: "2"),
            Pr("feature/3", number: "3"),
            Pr("tamma/4-d", draft: true, number: "4"),
            Pr("tamma/5-e", target: "develop", number: "5"),
            Pr("tamma/6-f", state: PModels.PullRequestState.Closed, number: "6"),
        };
        BasePushBranchSyncWebhookHandler.SelectPullRequests(prs, "main").Select(p => p.Number)
            .Should().BeEquivalentTo(new[] { "1", "2" });
    }

    [Test]
    public void BuildInput_AsksForConflictsOnlyAndReTest()
    {
        var tenant = Guid.NewGuid();
        var input = BasePushBranchSyncWebhookHandler.BuildInput("o/r", "main", Pr("tamma/42-x", number: "9"), tenant);
        input["repository"].Should().Be("o/r");
        input["prNumber"].Should().Be(9);
        input["issueNumber"].Should().Be(42);
        input["baseBranch"].Should().Be("main");
        input["tenantId"].Should().Be(tenant.ToString("D"));
        input["conflictsOnly"].Should().Be(true);
        input["reTest"].Should().Be(true);
    }
}
