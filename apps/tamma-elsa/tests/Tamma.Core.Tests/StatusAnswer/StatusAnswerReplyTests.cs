using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.StatusAnswer;

namespace Tamma.Core.Tests.StatusAnswer;

/// <summary>What a status reply is about, which part of it is shown, and in which language.</summary>
[TestFixture]
public sealed class StatusAnswerReplyTests
{
    private static readonly Guid Run = Guid.NewGuid();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static StatusSourceRecord Record(string id, string subject, string state, string title = "Work", string summary = "",
        StatusSourceKind kind = StatusSourceKind.EventStore, int minutesAgo = 0, string? repo = null, string? issue = null,
        int? pr = null, string? waitingOn = null) =>
        new(id, kind, title, $"https://dash.example/{id}", subject, state, summary, Now.AddMinutes(-minutesAgo), Run,
            WaitingOn: waitingOn, Repository: repo, PullRequestNumber: pr, IssueId: issue);

    private static StatusAnswerDraft Answer(string question, params StatusSourceRecord[] records)
    {
        var c = StatusAnswerFlowSelector.Classify(question);
        var kept = StatusSubjectMatcher.Filter(records, c);
        var reconciled = StatusAnswerReconciler.Reconcile(kept, new[] { StatusSourceKind.EventStore, StatusSourceKind.DecisionBoard });
        var draft = StatusAnswerFormatter.BuildDraft(Run, c, reconciled);
        StatusAnswerClaimChecker.Verify(draft, kept, reconciled).Passed.Should().BeTrue();
        return draft;
    }

    [Test]
    public void A_named_subject_gets_only_its_own_records_with_a_run_reported_by_its_end()
    {
        var reply = Answer("Is D15 done?",
            Record("e1", "workflow:r1", "running", "D15 status answer", minutesAgo: 9),
            Record("e2", "workflow:r1", "completed", "workflow:r1"),
            Record("e3", "workflow:r2", "running", "D150 other"),
            Record("e4", "issue:7", "failed", "Login page")).RenderedReply;

        reply.Should().Contain("**Done**").And.Contain("https://dash.example/e2");
        reply.Should().NotContain("D150").And.NotContain("Login page").And.NotContain("**Waiting**");
    }

    [TestCase("Is acme/shop#12 merged?", "a")]
    [TestCase("Is PR #42 merged?", "b")]
    [TestCase("Did wf-99 fail?", "c")]
    [TestCase("What is the status of acme/shop?", "ab")]
    [TestCase("Did we decide split-team?", "d")]
    public void A_number_a_run_id_a_repository_or_a_name_picks_its_records(string question, string expected)
    {
        var records = new[]
        {
            Record("a", "issue:12", "completed", repo: "acme/shop", issue: "12"),
            Record("b", "pr:acme/shop#42", "open", repo: "acme/shop", pr: 42),
            Record("c", "workflow:wf-99", "failed", repo: "acme/site"),
            Record("d", "split-team", "decided", repo: "acme/site"),
            Record("x", "issue:2", "completed", repo: "acme/site", issue: "2"),
        };

        var kept = StatusSubjectMatcher.Filter(records, StatusAnswerFlowSelector.Classify(question));

        string.Concat(kept.Select(r => r.SourceId)).Should().Be(expected);
    }

    [TestCase("#12", "acme/shop#12", true)]
    [TestCase("acme/shop#12", "12", true)]
    [TestCase("#12", "#2", false)]
    [TestCase("acme/shop#12", "acme/site#12", false)]
    [TestCase("TAM-4", "tam-4", true)]
    public void The_same_issue_is_known_by_its_number_and_repository(string a, string b, bool same) =>
        StatusSubjectMatcher.SameIssue(a, b).Should().Be(same);

    [Test]
    public void A_PR_number_given_beside_the_question_and_Arabic_marks_are_read()
    {
        StatusAnswerFlowSelector.Classify("Is it merged?", "acme/shop", defaultPullRequestNumber: 42).PullRequestNumber.Should().Be(42);
        StatusAnswerFlowSelector.Classify("ما الذي يَنْتَظِرُ؟").Focus.Should().Be("waiting");
    }

    [Test]
    public void A_passed_check_does_not_make_an_open_PR_done_and_cancelled_work_is_left_out_of_a_broad_answer()
    {
        var reply = Answer("Where are we?",
            Record("pr", "pr:acme/shop#4", "open", "PR #4", kind: StatusSourceKind.PullRequest, minutesAgo: 30),
            Record("ci", "pr:acme/shop#4", "completed", "CI"),
            Record("old", "issue:9", "cancelled", "Dropped idea"),
            Record("login", "event:1", "succeeded", "Some operation")).RenderedReply;

        reply.Should().Contain("PR #4: open").And.NotContain("**Done**").And.NotContain("Dropped idea");
        reply.Should().Contain("**Other activity**\n- Some operation: succeeded", "an operation that succeeded is not finished work");
    }

    [Test]
    public void A_broad_question_about_one_part_shows_that_part()
    {
        var records = new[]
        {
            Record("w", "issue:1", "waiting", "ADR-12", waitingOn: "owner"),
            Record("f", "issue:2", "failed", "Build"),
            Record("d", "issue:3", "completed", "Done thing"),
            Record("c", "workflow:9", "cancelled", "Cancelled run"),
        };

        Answer("What's waiting on me?", records).RenderedReply
            .Should().Contain("ADR-12: waiting (waiting on owner)").And.NotContain("Done thing").And.NotContain("Cancelled run");
        Answer("Why did the run fail?", records).RenderedReply.Should().Contain("Build: failed").And.NotContain("ADR-12");
        Answer("Why did the run stop?", records).RenderedReply.Should().Contain("Cancelled run: cancelled");
        Answer("What's done so far?", records).RenderedReply.Should().Contain("Done thing").And.NotContain("ADR-12");
        Answer("What's waiting on me?", records[2]).RenderedReply.Should().StartWith("Nothing is waiting.").And.Contain("not found in event store");
    }

    [Test]
    public void A_long_section_counts_what_it_leaves_out_and_the_reply_says_what_was_not_read()
    {
        var many = Enumerable.Range(0, StatusAnswerPolicy.MaxFactsPerSection + 3)
            .Select(i => Record($"e{i}", $"issue:{i}", "completed", $"Item {i}", minutesAgo: i)).ToArray();

        var draft = Answer("Where are we?", many);

        draft.Claims.Should().HaveCount(StatusAnswerPolicy.MaxFactsPerSection);
        draft.RenderedReply.Should().Contain("…and 3 more under \"Done\".")
            .And.Contain("Not checked: workflow/run status").And.Contain($"newest {StatusAnswerPolicy.EventRows} events");
    }

    [Test]
    public void An_Arabic_question_gets_an_Arabic_reply_that_passes_the_claim_check()
    {
        var draft = Answer("ما حالة D15؟", Record("e1", "issue:D15", "waiting", "D15", waitingOn: "owner"));
        draft.RenderedReply.Should().Contain("**بانتظار**").And.Contain("بانتظار owner").And.Contain("https://dash.example/e1")
            .And.NotContain("Waiting").And.NotContain("source");

        Answer("ما حالة D16؟").RenderedReply.Should().Contain("غير موجود في").And.Contain("سجل الأحداث");
    }

    [Test]
    public void Text_from_a_record_is_redacted_capped_and_cannot_reorder_the_reply()
    {
        var reply = Answer("Is D15 done?", Record("e1", "issue:D15", "waiting", "D15\u202Eevil\u200B\nnext",
            "Bearer abcdefghijklmnop1234567890 " + new string('x', 900))).RenderedReply;

        reply.Should().Contain("D15evil next").And.NotContain("\u202E").And.NotContain("abcdefghijklmnop1234567890");
        reply.Length.Should().BeLessThan(1500);
    }
}
