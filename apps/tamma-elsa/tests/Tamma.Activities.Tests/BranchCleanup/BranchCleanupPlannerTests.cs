using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BranchCleanup;
using Tamma.Activities.LlmCall.Models;
using Tamma.Core.Git;

namespace Tamma.Activities.Tests.BranchCleanup;

[TestFixture]
public class RunningFlowBranchesTests
{
    private const string Repo = "acme/widgets";

    private static RunningFlowBranches Flows(params Dictionary<string, object>[] inputs)
        => RunningFlowBranches.FromRawInputs(inputs);

    [Test]
    public void Cycle_for_the_same_issue_uses_the_branch()
        => Flows(new Dictionary<string, object> { ["repository"] = Repo, ["issueNumber"] = 42 })
            .Uses(Repo, "tamma/42-add-login").Should().BeTrue();

    [Test]
    public void Repository_match_ignores_case_and_json_values_are_read()
    {
        var input = JsonSerializer.Deserialize<Dictionary<string, object>>(
            """{ "repository": "ACME/Widgets", "issueNumber": 42 }""")!;
        Flows(input).Uses(Repo, "adl/42-x").Should().BeTrue();
    }

    [Test]
    public void Cycle_for_another_issue_does_not()
        => Flows(new Dictionary<string, object> { ["repository"] = Repo, ["issueNumber"] = 7 })
            .Uses(Repo, "tamma/42-add-login").Should().BeFalse();

    [Test]
    public void Same_issue_in_another_repo_does_not()
        => Flows(new Dictionary<string, object> { ["repository"] = "acme/other", ["issueNumber"] = 42 })
            .Uses(Repo, "tamma/42-add-login").Should().BeFalse();

    [Test]
    public void Flow_with_the_branch_name_as_input_uses_it()
        => Flows(new Dictionary<string, object> { ["headBranch"] = "tamma/42-add-login" })
            .Uses(Repo, "tamma/42-add-login").Should().BeTrue();

    [Test]
    public void Repo_flow_without_an_issue_does_not()
        => Flows(new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = "t" })
            .Uses(Repo, "tamma/42-add-login").Should().BeFalse();

    [Test]
    public void Branch_without_issue_number_is_unsure_when_an_issue_flow_runs_on_the_repo()
        => Flows(new Dictionary<string, object> { ["repository"] = Repo, ["issueNumber"] = 1 })
            .Uses(Repo, "tamma/release-notes").Should().BeTrue();

    [Test]
    public void No_running_flows_means_not_in_use()
        => Flows().Uses(Repo, "tamma/42-add-login").Should().BeFalse();
}

[TestFixture]
public class BranchCleanupPlannerTests
{
    private const string Repo = "acme/widgets";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static GitCleanupBranchDto Branch(string name, string prState, int prDaysAgo = 10) => new()
    {
        Name = name,
        FactsComplete = true,
        CommitAuthors = ["tamma-agent[bot]"],
        PullRequests = [new GitCleanupPrDto { State = prState, ClosedAt = prState == "open" ? null : Now.AddDays(-prDaysAgo).UtcDateTime }],
        LastCommitAt = Now.AddDays(-prDaysAgo).UtcDateTime,
    };

    [Test]
    public void Plans_one_decision_per_branch()
    {
        var plan = BranchCleanupPlanner.Plan(Repo,
            [Branch("tamma/1-a", "merged"), Branch("tamma/2-b", "open"), Branch("adl/3-c", "closed", 3)],
            new RunningFlowBranches([]), Now);

        plan.Select(p => (p.Name, p.Decision.Action)).Should().Equal(
            ("tamma/1-a", BranchCleanupAction.Delete),
            ("tamma/2-b", BranchCleanupAction.Keep),
            ("adl/3-c", BranchCleanupAction.Keep));
    }

    [Test]
    public void Running_flow_keeps_a_merged_branch()
    {
        var running = RunningFlowBranches.FromRawInputs([new Dictionary<string, object> { ["repository"] = Repo, ["issueNumber"] = 1 }]);
        BranchCleanupPlanner.Plan(Repo, [Branch("tamma/1-a", "merged")], running, Now)
            .Single().Decision.Should().Be(BranchCleanupDecision.Keep("in_use"));
    }

    [Test]
    public void Without_the_running_flow_check_everything_is_kept()
        => BranchCleanupPlanner.Plan(Repo, [Branch("tamma/1-a", "merged")], null, Now)
            .Single().Decision.Action.Should().Be(BranchCleanupAction.Keep);

    [Test]
    public void Unknown_pr_state_is_unsure()
        => BranchCleanupPlanner.Plan(Repo, [Branch("tamma/1-a", "weird")], new RunningFlowBranches([]), Now)
            .Single().Decision.Should().Be(BranchCleanupDecision.Keep("unsure"));
}
