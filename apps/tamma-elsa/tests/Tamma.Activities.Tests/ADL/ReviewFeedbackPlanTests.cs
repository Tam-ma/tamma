using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.ADL;

[TestFixture]
public class ReviewFeedbackPlanTests
{
    private static string Threads(params (string Id, string Path, bool Bot)[] threads) =>
        JsonSerializer.Serialize(threads.Select(t => new ReviewThreadDto
        {
            Id = t.Id,
            Path = t.Path,
            Line = 10,
            IsBot = t.Bot,
            Comments = new List<ReviewThreadCommentDto> { new() { Author = t.Bot ? "coderabbitai[bot]" : "alice", IsBot = t.Bot, Body = $"comment on {t.Id}" } },
        }).ToList());

    private static string Decisions(params (string Id, string Decision, string Reply)[] d) =>
        JsonSerializer.Serialize(d.Select(x => new ReviewFeedbackPlan.ThreadDecision(x.Id, x.Decision, x.Reply)).ToList());

    [Test]
    public void ParseTriage_ReadsOneDecisionPerThread_InThreadOrder()
    {
        var threads = Threads(("t1", "a.cs", false), ("t2", "b.cs", true));
        var response = """
            Here you go:
            {"threads":[{"threadId":"t2","decision":"FIX","reply":""},{"threadId":"t1","decision":"answer","reply":"It is cached."}]}
            """;

        var result = ReviewFeedbackPlan.ParseTriage(response, threads);

        result.Select(d => (d.ThreadId, d.Decision, d.Reply)).Should().Equal(
            ("t1", "answer", "It is cached."),
            ("t2", "fix", ""));
    }

    [Test]
    public void ParseTriage_FailsClosed_ToNeedsHuman()
    {
        var threads = Threads(("t1", "a.cs", false), ("t2", "a.cs", false), ("t3", "a.cs", false));
        var response = """{"threads":[{"threadId":"t1","decision":"maybe","reply":"x"},{"threadId":"t2","decision":"decline","reply":""}]}""";

        ReviewFeedbackPlan.ParseTriage(response, threads).Select(d => d.Decision)
            .Should().AllBe(ReviewFeedbackPlan.NeedsHuman, "unknown decision, decline without a reason, and a skipped thread are all unclear");
        ReviewFeedbackPlan.ParseTriage("not json", threads).Select(d => d.Decision)
            .Should().AllBe(ReviewFeedbackPlan.NeedsHuman);
    }

    [Test]
    public void BuildReplies_ResolvesFixedBotThreadsOnly()
    {
        var threads = Threads(("bot", "a.cs", true), ("person", "a.cs", false), ("q", "b.cs", false), ("no", "b.cs", true), ("h", "c.cs", false));
        var decisions = Decisions(("bot", "fix", ""), ("person", "fix", ""), ("q", "answer", "Because X."),
            ("no", "decline", "It conflicts with the plan."), ("h", "needs-human", "Which API version?"));

        var replies = ReviewFeedbackPlan.BuildReplies(threads, decisions, ReviewFeedbackPlan.FixOutcomes.Fixed, "abcdef1234", null)
            .ToDictionary(r => r.ThreadId);

        replies["bot"].Should().Be(new ReviewFeedbackPlan.ThreadReply("bot", "Fixed in abcdef1.", true));
        replies["person"].Resolve.Should().BeFalse("people resolve their own threads");
        replies["person"].Body.Should().StartWith("Fixed in abcdef1.");
        replies["q"].Body.Should().Be("Because X.");
        replies["no"].Body.Should().Be("Not changing this: It conflicts with the plan.");
        replies["no"].Resolve.Should().BeFalse("a declined bot thread stays open");
        replies["h"].Body.Should().Contain("needs a person");
    }

    [Test]
    public void BuildReplies_FailedFix_SaysSo_AndResolvesNothing()
    {
        var threads = Threads(("bot", "a.cs", true));
        var decisions = Decisions(("bot", "fix", ""));

        var failed = ReviewFeedbackPlan.BuildReplies(threads, decisions, ReviewFeedbackPlan.FixOutcomes.Failed, null, "agent timed out").Single();
        failed.Resolve.Should().BeFalse();
        failed.Body.Should().Contain("could not apply").And.Contain("agent timed out");

        var gate = ReviewFeedbackPlan.BuildReplies(threads, decisions, ReviewFeedbackPlan.FixOutcomes.GateFailed, "abcdef1234", null).Single();
        gate.Resolve.Should().BeFalse();
        gate.Body.Should().Contain("did not pass");
    }

    [Test]
    public void NeedsPerson_WhenAnyThreadNeedsHuman_OrFixesDidNotLand()
    {
        var fixOnly = Decisions(("t1", "fix", ""));
        ReviewFeedbackPlan.NeedsPerson(fixOnly, ReviewFeedbackPlan.FixOutcomes.Fixed).Should().BeFalse();
        ReviewFeedbackPlan.NeedsPerson(fixOnly, ReviewFeedbackPlan.FixOutcomes.Failed).Should().BeTrue();
        ReviewFeedbackPlan.NeedsPerson(fixOnly, ReviewFeedbackPlan.FixOutcomes.GateFailed).Should().BeTrue();
        ReviewFeedbackPlan.NeedsPerson(Decisions(("t1", "answer", "x")), ReviewFeedbackPlan.FixOutcomes.None).Should().BeFalse();
        ReviewFeedbackPlan.NeedsPerson(Decisions(("t1", "needs-human", "x")), ReviewFeedbackPlan.FixOutcomes.None).Should().BeTrue();
    }

    [Test]
    public void BuildFixPlanJson_ListsOnlyFixThreads_GroupedByFile()
    {
        var threads = Threads(("t1", "b.cs", false), ("t2", "a.cs", true), ("t3", "a.cs", false), ("t4", "c.cs", false));
        var decisions = Decisions(("t1", "fix", ""), ("t2", "fix", ""), ("t3", "fix", ""), ("t4", "answer", "x"));

        using var doc = JsonDocument.Parse(ReviewFeedbackPlan.BuildFixPlanJson(threads, decisions, 42));
        var root = doc.RootElement;
        root.GetProperty("task").GetString().Should().Be("review-fix");
        root.GetProperty("prNumber").GetInt32().Should().Be(42);
        var files = root.GetProperty("files").EnumerateArray().ToList();
        files.Select(f => f.GetProperty("path").GetString()).Should().Equal("a.cs", "b.cs");
        files[0].GetProperty("threads").EnumerateArray().Select(t => t.GetProperty("threadId").GetString()).Should().Equal("t2", "t3");
    }

    [Test]
    public void Events_FollowTheNamingRule()
    {
        foreach (var name in new[]
                 {
                     ReviewFeedbackEvents.RunStarted, ReviewFeedbackEvents.RunSkipped, ReviewFeedbackEvents.RunEscalated,
                     ReviewFeedbackEvents.CollectFailed, ReviewFeedbackEvents.ClassifiedSuccess, ReviewFeedbackEvents.FixedSuccess,
                     ReviewFeedbackEvents.FixedFailed, ReviewFeedbackEvents.RepliedSuccess, ReviewFeedbackEvents.RoundCompleted,
                 })
        {
            name.Split('.').Length.Should().BeInRange(3, 4, name);
            name.Should().MatchRegex("^[A-Z_.]+$");
        }
        ReviewFeedbackEvents.MaxRounds.Should().Be(3);
    }
}
