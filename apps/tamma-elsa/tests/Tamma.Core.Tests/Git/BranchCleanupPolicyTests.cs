using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Git;

namespace Tamma.Core.Tests.Git;

[TestFixture]
public class BranchCleanupPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private const string Bot = "tamma-agent[bot]";

    private static BranchCleanupFacts Facts(
        string name = "tamma/1-x",
        bool isProtected = false,
        bool isDefault = false,
        bool complete = true,
        string[]? authors = null,
        BranchCleanupPr[]? prs = null,
        DateTimeOffset? lastCommit = null,
        bool? inUse = false)
        => new(name, isProtected, isDefault, complete, authors ?? [Bot], prs ?? [], lastCommit ?? Now.AddDays(-60), inUse);

    private static BranchCleanupPr Merged(int daysAgo = 1) => new(BranchCleanupPrState.Merged, Now.AddDays(-daysAgo));
    private static BranchCleanupPr Closed(int daysAgo) => new(BranchCleanupPrState.Closed, Now.AddDays(-daysAgo));
    private static BranchCleanupPr Open() => new(BranchCleanupPrState.Open, null);

    private static BranchCleanupDecision Decide(BranchCleanupFacts f) => BranchCleanupPolicy.Decide(f, Now);

    // ── delete ──

    [Test]
    public void Merged_pr_deletes()
        => Decide(Facts(prs: [Merged()], lastCommit: Now)).Should().Be(BranchCleanupDecision.Delete("pr_merged"));

    [Test]
    public void Legacy_adl_branch_is_handled_too()
        => Decide(Facts(name: "adl/9-y", prs: [Merged()])).Action.Should().Be(BranchCleanupAction.Delete);

    [Test]
    public void Closed_unmerged_more_than_7_days_ago_deletes()
        => Decide(Facts(prs: [Closed(8)])).Should().Be(BranchCleanupDecision.Delete("pr_closed"));

    [Test]
    public void No_pr_and_no_commit_in_30_days_deletes()
        => Decide(Facts(lastCommit: Now.AddDays(-31))).Should().Be(BranchCleanupDecision.Delete("stale"));

    [Test]
    public void No_own_commits_counts_as_no_human_commit()
        => Decide(Facts(authors: [], prs: [Merged()])).Action.Should().Be(BranchCleanupAction.Delete);

    // ── keep ──

    [Test]
    public void Closed_within_7_days_keeps()
        => Decide(Facts(prs: [Closed(6)])).Should().Be(BranchCleanupDecision.Keep("recently_closed"));

    [Test]
    public void Latest_of_several_closed_prs_counts()
        => Decide(Facts(prs: [Closed(30), Closed(2)])).Reason.Should().Be("recently_closed");

    [Test]
    public void No_pr_with_recent_commit_keeps()
        => Decide(Facts(lastCommit: Now.AddDays(-29))).Should().Be(BranchCleanupDecision.Keep("recent_commit"));

    [Test]
    public void Human_commit_keeps_even_when_merged()
        => Decide(Facts(authors: [Bot, "Jane Dev"], prs: [Merged()])).Should().Be(BranchCleanupDecision.Keep("human_commit"));

    [Test]
    public void Empty_author_name_counts_as_human()
        => Decide(Facts(authors: [""], prs: [Merged()])).Reason.Should().Be("human_commit");

    [Test]
    public void Open_pr_keeps_even_when_an_older_pr_merged()
        => Decide(Facts(prs: [Merged(), Open()])).Should().Be(BranchCleanupDecision.Keep("open_pr"));

    [Test]
    public void Running_flow_keeps()
        => Decide(Facts(prs: [Merged()], inUse: true)).Should().Be(BranchCleanupDecision.Keep("in_use"));

    [Test]
    public void Running_flow_check_unknown_keeps()
        => Decide(Facts(prs: [Merged()], inUse: null)).Reason.Should().Be("in_use");

    [Test]
    public void Incomplete_facts_keep()
        => Decide(Facts(complete: false, prs: [Merged()])).Should().Be(BranchCleanupDecision.Keep("unsure"));

    [Test]
    public void Unknown_close_time_keeps()
        => Decide(Facts(prs: [new BranchCleanupPr(BranchCleanupPrState.Closed, null)])).Reason.Should().Be("unsure");

    [Test]
    public void Unknown_last_commit_keeps()
        => Decide(Facts() with { LastCommitAt = null }).Reason.Should().Be("unsure");

    [Test]
    public void Protected_or_default_keeps()
    {
        Decide(Facts(isProtected: true, prs: [Merged()])).Reason.Should().Be("protected");
        Decide(Facts(isDefault: true, prs: [Merged()])).Reason.Should().Be("protected");
    }

    [Test]
    public void Non_tamma_branch_keeps()
        => Decide(Facts(name: "feature/x", prs: [Merged()])).Reason.Should().Be("not_tamma_branch");

    [TestCase("tamma-agent[bot]", true)]
    [TestCase("my-app[BOT]", true)]
    [TestCase("Jane Dev", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void IsAutomationAuthor(string? name, bool expected)
        => BranchCleanupPolicy.IsAutomationAuthor(name).Should().Be(expected);
}
