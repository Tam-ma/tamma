using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Status;

namespace Tamma.Core.Tests.Status;

/// <summary>D15-26 step 4 — every claim sourced with a full link; unknown is "not found in X, Y".</summary>
[TestFixture]
public sealed class StatusAnswerRendererTests
{
    private static GatheredSource Live(string id, string key, string state, string? summary = null) => new()
    {
        SourceId = id,
        ReadInRunId = "wf",
        EntityKey = key,
        Kind = LiveSourceKind.WorkflowRuns,
        Tier = SourceTier.Live,
        Seq = 1,
        RecordedAt = DateTimeOffset.Parse("2026-12-18T00:00:00Z"),
        State = state,
        Title = $"title {id}",
        Summary = summary ?? string.Empty,
        Link = $"https://dash.example/events/{id.GetHashCode() & 0xff}",
    };

    [Test]
    public void Every_claim_line_carries_its_full_source_link()
    {
        var r = StatusReconciler.Reconcile(new[]
        {
            Live("a", "run:a", "completed"),
            Live("b", "run:b", "waiting") with { WaitingOn = "member role" },
            Live("c", "run:c", "running"),
        }, new[] { "workflow runs" });
        var out_ = StatusAnswerRenderer.Render(r, "status?");

        out_.Should().Contain("**Done**").And.Contain("**Waiting**").And.Contain("**Next**");
        out_.Should().Contain("\\[waiting on: member role\\]");
        foreach (var line in out_.Split('\n').Where(l => l.StartsWith("- ")))
            line.Should().MatchRegex(@"\(\[source\]\(https://dash\.example/events/\d+\)\)", "line: {0}", line);
    }

    [Test]
    public void The_answer_shows_what_was_asked_and_files_unknown_states_under_other()
    {
        var r = StatusReconciler.Reconcile(new[]
        {
            Live("a", "run:a", "completed"),
            Live("b", "run:b", "waiting"),
            Live("c", "run:c", "cancelled"),
            Live("d", "run:d", "recorded"),
        }, new[] { "workflow runs" });

        var all = StatusAnswerRenderer.Render(r, "status?");
        all.Should().Contain("**Other activity**").And.Contain("title d");
        all.Should().Contain("\\[waiting on: not recorded\\]");

        var waiting = StatusAnswerRenderer.Render(r with { Focus = ClaimBucket.Waiting }, "What's waiting on me?");
        waiting.Should().Contain("title b").And.NotContain("title a");
    }

    [Test]
    public void Nothing_found_says_not_found_in_the_sources_checked()
    {
        var r = StatusReconciler.Reconcile(Array.Empty<GatheredSource>(), new[] { "decision board", "event store" }) with { Focus = ClaimBucket.Waiting };
        var text = StatusAnswerRenderer.Render(r, "What's waiting on me?");
        text.Should().StartWith("Not found in decision board, event store for \"What's waiting on me?\".");
        text.Should().Contain("Nothing is waiting");
    }

    [Test]
    public void A_turn_that_read_no_source_never_says_nothing_is_waiting()
    {
        var r = StatusReconciler.Reconcile(Array.Empty<GatheredSource>(), Array.Empty<string>())
            with { Focus = ClaimBucket.Waiting, SourcesUnread = new[] { "workflow runs" } };
        var text = StatusAnswerRenderer.Render(r, "What's waiting on me?");
        text.Should().StartWith("Could not read this workspace's records");
        text.Should().NotContain("Nothing is waiting");
        text.Should().Contain("Could not read: workflow runs.");
    }

    [Test]
    public void A_broad_failure_question_lists_failed_work_only()
    {
        var r = StatusReconciler.Reconcile(new[]
        {
            Live("a", "run:a", "failed"),
            Live("b", "run:b", "waiting"),
            Live("c", "run:c", "completed"),
        }, new[] { "workflow runs" }) with { Focus = ClaimBucket.Waiting, FailedOnly = true };
        var text = StatusAnswerRenderer.Render(r, "Why did the run fail?");
        text.Should().Contain("title a").And.NotContain("title b").And.NotContain("title c");
    }

    [Test]
    public void Stale_docs_are_flagged_visibly_with_both_links()
    {
        var doc = Live("doc", "decision:x", "awaiting_approval") with
        {
            Tier = SourceTier.DocOrPrBody, Kind = LiveSourceKind.PullRequests, Link = "https://github.com/o/r/pull/7", Title = "PR #7",
        };
        var live = Live("live", "decision:x", "decided") with { Kind = LiveSourceKind.DecisionBoard, Link = "https://dash.example/tasks?session=1" };
        var text = StatusAnswerRenderer.Render(StatusReconciler.Reconcile(new[] { doc, live }, new[] { "x" }), "did we decide x?");
        text.Should().Contain("**Stale docs / PR bodies flagged**")
            .And.Contain("[stale source](https://github.com/o/r/pull/7)")
            .And.Contain("[live source](https://dash.example/tasks?session=1)");
    }

    [Test]
    public void Long_sections_are_capped_and_counted_not_dropped_silently()
    {
        var many = Enumerable.Range(0, 15).Select(i => Live($"r{i}", $"run:r{i}", "completed")).ToList();
        var text = StatusAnswerRenderer.Render(StatusReconciler.Reconcile(many, new[] { "workflow runs" }), "status?");
        text.Should().Contain("…and 3 more");
    }

    [Test]
    public void Rendered_text_is_redacted_single_line_and_free_of_bidi_and_control_characters()
    {
        var r = StatusReconciler.Reconcile(new[]
        {
            Live("a", "run:a", "failed", "Authorization: Bearer abcdefghijklmnop12345 then\nnext line ‮‏\u0007 end ghp_abcdefghijklmnop"),
        }, new[] { "workflow runs" });
        var text = StatusAnswerRenderer.Render(r, "q");
        text.Should().NotContain("abcdefghijklmnop12345").And.NotContain("ghp_abcdefghijklmnop");
        text.Should().Contain("\\[REDACTED\\]");
        text.Any(ch => ch is '‮' or '‏' or '\u0007').Should().BeFalse();
        text.Split('\n').Count(l => l.Contains("title a")).Should().Be(1, "a claim stays on one line");
    }

    [Test]
    public void The_question_is_cleaned_before_it_is_echoed()
    {
        var r = StatusReconciler.Reconcile(Array.Empty<GatheredSource>(), new[] { "event store" });
        var text = StatusAnswerRenderer.Render(r, "is D15 done? token=supersecretvalue123 ‮");
        text.Should().NotContain("supersecretvalue123").And.NotContain("‮");
    }

    [Test]
    public void Stored_text_cannot_forge_a_link_bold_run_or_tag_in_the_reply()
    {
        var r = StatusReconciler.Reconcile(new[]
        {
            Live("a", "run:a", "failed", "[click](https://evil.example) **bold** <img src=x> `code` \\ back") with
            {
                Title = "[phish](https://evil.example/p) title",
            },
        }, new[] { "workflow run events" });
        var text = StatusAnswerRenderer.Render(r, "[q](https://evil.example/q)?");

        // Every markdown-significant character of stored text is backslash-escaped, so the only
        // unescaped "](" in the reply is a link the job itself wrote.
        text.Should().Contain("\\[click\\]\\(https://evil.example\\)")
            .And.Contain("\\*\\*bold\\*\\*")
            .And.Contain("\\<img src=x\\>")
            .And.Contain("\\`code\\`")
            .And.Contain("\\\\ back");
        System.Text.RegularExpressions.Regex.Matches(text, @"(?<!\\)\]\(").Count
            .Should().Be(text.Split('\n').Count(l => l.StartsWith("- ")),
                "only the one job-written [source](…) link per claim line is a real link");
        text.Should().NotContain("[phish](").And.NotContain("[q](");
    }

    [Test]
    public void A_link_target_cannot_end_early_or_carry_markup()
    {
        StatusAnswerRenderer.LinkTarget("https://dash.example/a b)c(d<e>f[g]h\\i")
            .Should().Be("https://dash.example/a%20b%29c%28d%3Ce%3Ef%5Bg%5Dh%5Ci");
    }
}
