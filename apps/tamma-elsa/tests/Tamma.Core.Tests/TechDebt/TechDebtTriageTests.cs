using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents.Types;
using Tamma.Core.TechDebt;

namespace Tamma.Core.Tests.TechDebt;

/// <summary>
/// Story 41-11 — the pure rules of the tech-debt sweep: which open issues it triages, in what
/// order, under which key, and which labels it writes back.
/// </summary>
[TestFixture]
public class TechDebtTriageTests
{
    private static DebtIssue Issue(int number, params string[] labels)
        => new(number, $"Issue {number}", "body", labels, $"https://example.test/{number}");

    // ── reading the engine's issue page ──────────────────────────────────

    [Test]
    public void An_engine_issue_page_is_read_with_label_objects_or_strings()
    {
        var json = """
            {"issues":[
              {"number":7,"title":"Slow query","body":"b","html_url":"u7","labels":[{"name":"tech-debt"},{"name":"tamma:p2"}]},
              {"number":9,"title":"Flaky","body":null,"html_url":"u9","labels":["known-issue"]}
            ],"total":2}
            """;

        var page = TechDebtTriage.ParseIssuePage(json);

        page.Should().NotBeNull();
        page!.Should().HaveCount(2);
        page[0].Should().BeEquivalentTo(new DebtIssue(7, "Slow query", "b", new[] { "tech-debt", "tamma:p2" }, "u7"));
        page[1].Number.Should().Be(9);
        page[1].Labels.Should().Equal("known-issue");
        page[1].Body.Should().BeEmpty();
    }

    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{\"total\":0}")]
    [TestCase("{\"issues\":{}}")]
    public void An_unreadable_issue_page_is_null_not_an_empty_list(string json)
        => TechDebtTriage.ParseIssuePage(json).Should().BeNull("an unreadable page must fail the sweep, not look like no debt");

    [Test]
    public void Issues_without_a_number_are_left_out_of_a_page()
        => TechDebtTriage.ParseIssuePage("{\"issues\":[{\"title\":\"x\"},{\"number\":0},{\"number\":3,\"title\":\"ok\"}]}")!
            .Select(i => i.Number).Should().Equal(3);

    // ── choosing the items ───────────────────────────────────────────────

    [Test]
    public void Already_triaged_or_handed_over_issues_are_skipped_and_counted()
    {
        var issues = new[]
        {
            Issue(1, "tech-debt"),
            Issue(2, "tech-debt", "tamma:chore", "tamma:assist"),
            Issue(3, "known-issue", TriageLabels.NeedsHuman),
            Issue(4, "known-issue", TriageLabels.Triaging),
            Issue(5, "known-issue", TriageLabels.Error),
        };

        var selection = TechDebtTriage.Select(issues, 20);

        selection.Items.Select(i => i.Number).Should().Equal(1);
        selection.AlreadyHandled.Should().Be(4);
        selection.LeftForNextRun.Should().Be(0);
    }

    [Test]
    public void An_issue_with_both_labels_is_triaged_once()
        => TechDebtTriage.Select(new[] { Issue(4, "tech-debt"), Issue(4, "tech-debt", "known-issue") }, 20)
            .Items.Select(i => i.Number).Should().Equal(4);

    [Test]
    public void Items_run_highest_filed_priority_first_then_oldest_first()
    {
        var issues = new[]
        {
            Issue(10, "tech-debt"),
            Issue(11, "tech-debt", "tamma:p3"),
            Issue(12, "known-issue", "tamma:p0"),
            Issue(13, "tech-debt", "tamma:p2"),
            Issue(5, "tech-debt", "tamma:p2"),
        };

        TechDebtTriage.Select(issues, 20).Items.Select(i => i.Number).Should().Equal(12, 5, 13, 11, 10);
    }

    [Test]
    public void A_sweep_takes_at_most_the_limit_and_says_how_many_wait()
    {
        var issues = Enumerable.Range(1, 30).Select(n => Issue(n, "tech-debt")).ToList();

        var selection = TechDebtTriage.Select(issues, 20);

        selection.Items.Should().HaveCount(20);
        selection.Items.Select(i => i.Number).Should().Equal(Enumerable.Range(1, 20));
        selection.LeftForNextRun.Should().Be(10);
    }

    [TestCase(0, TechDebtTriage.MaxItemsCap)]
    [TestCase(-3, TechDebtTriage.MaxItemsCap)]
    [TestCase(5, 5)]
    [TestCase(1000, TechDebtTriage.MaxItemsCap)]
    public void The_item_limit_is_kept_in_range(int asked, int used)
        => TechDebtTriage.ClampMaxItems(asked).Should().Be(used);

    [Test]
    public void By_default_a_sweep_starts_every_open_item_and_the_limit_is_only_a_runaway_guard()
    {
        TechDebtTriage.DefaultMaxItems.Should().Be(TechDebtTriage.MaxItemsCap,
            "nothing promises a next run, so a sweep must not stop while it is still making progress");
        var issues = Enumerable.Range(1, 60).Select(n => Issue(n, "tech-debt")).ToList();

        var selection = TechDebtTriage.Select(issues, 0);

        selection.Items.Should().HaveCount(60);
        selection.LeftForNextRun.Should().Be(0);
    }

    // ── stale tamma:triaging marks ───────────────────────────────────────

    [Test]
    public void A_marked_issue_with_no_active_run_is_triaged_again()
    {
        var issues = new[] { Issue(1, "tech-debt", TriageLabels.Triaging), Issue(2, "tech-debt", TriageLabels.Triaging) };

        var selection = TechDebtTriage.Select(issues, 0, activeRunIssues: new HashSet<int> { 2 });

        selection.Items.Select(i => i.Number).Should().Equal(new[] { 1 }, "#1's mark is stale; #2 is being triaged now");
        selection.StaleMarks.Should().Be(1);
        selection.AlreadyHandled.Should().Be(1);
    }

    [Test]
    public void Without_knowing_which_runs_are_active_every_mark_is_respected()
    {
        var selection = TechDebtTriage.Select(new[] { Issue(1, "tech-debt", TriageLabels.Triaging) }, 0, activeRunIssues: null);

        selection.Items.Should().BeEmpty("a mark may belong to a live run; triaging it again would triage it twice");
        selection.StaleMarks.Should().Be(0);
    }

    [TestCase(TriageLabels.NeedsHuman)]
    [TestCase(TriageLabels.Error)]
    public void A_mark_next_to_another_handled_label_never_reopens_the_issue(string other)
    {
        var selection = TechDebtTriage.Select(new[] { Issue(1, "tech-debt", TriageLabels.Triaging, other) }, 0, new HashSet<int>());
        selection.Items.Should().BeEmpty();
    }

    [Test]
    public void A_triaged_issue_with_a_leftover_mark_is_not_triaged_again()
    {
        var selection = TechDebtTriage.Select(
            new[] { Issue(1, "tech-debt", "tamma:chore", "tamma:auto", TriageLabels.Triaging) }, 0, new HashSet<int>());
        selection.Items.Should().BeEmpty();
    }

    // ── which sweep owns an issue ────────────────────────────────────────

    [TestCase("tech-debt-triage", "{\"repository\":\"Acme/App\"}", true)]
    [TestCase("tech-debt-triage", "{\"repository\":\" acme/app \",\"maxItems\":5}", true)]
    [TestCase("tech-debt-triage", "{\"repository\":\"acme/other\"}", false)]
    [TestCase("tech-debt-triage", "{}", false)]
    [TestCase("tech-debt-triage", "not json", false)]
    [TestCase("tech-debt-triage", null, false)]
    [TestCase("issue-triage", "{\"repository\":\"acme/app\"}", false)]
    public void A_schedule_covers_a_repository_only_when_it_runs_the_sweep_for_it(string definitionId, string? inputJson, bool covers)
        => TechDebtTriage.ScheduleCovers(definitionId, inputJson, "acme/app").Should().Be(covers);


    [TestCase("tech-debt")]
    [TestCase("Known-Issue")]
    [TestCase(" tech-debt ")]
    public void An_issue_filed_as_debt_belongs_to_the_tech_debt_sweep(string label)
        => TechDebtTriage.IsDebtIssue(new[] { "bug", label }).Should().BeTrue(
            "issue-triage leaves it alone, so the two sweeps never triage one issue");

    [Test]
    public void Other_issues_are_not_debt()
    {
        TechDebtTriage.IsDebtIssue(new[] { "bug", "tamma:p1" }).Should().BeFalse();
        TechDebtTriage.IsDebtIssue(Array.Empty<string>()).Should().BeFalse();
        TechDebtTriage.IsDebtIssue(new[] { "tech-debt-ish" }).Should().BeFalse();
    }

    // ── keys and prompt input ────────────────────────────────────────────

    [Test]
    public void The_item_key_is_the_repository_and_issue_number()
    {
        TechDebtTriage.ItemIssueId("Acme/App ", 42).Should().Be("techdebt:acme/app#42");
        TechDebtTriage.ItemIssueId("acme/app", 42).Should().Be(TechDebtTriage.ItemIssueId("ACME/app", 42),
            "a repeat sweep must find the same lifecycle instance");
        TechDebtTriage.ItemIssueId("acme/app", 42).Should().NotBe(TechDebtTriage.ItemIssueId("acme/app", 43));
        TechDebtTriage.ItemIssueId("acme/app", 42).Should().NotBe(TechDebtTriage.ItemIssueId("acme/other", 42));
    }

    [Test]
    public void The_item_json_names_the_debt_kind()
    {
        var json = TechDebtTriage.ItemJson(Issue(8, "known-issue", "tamma:p1"));

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        doc.RootElement.GetProperty("number").GetInt32().Should().Be(8);
        doc.RootElement.GetProperty("debtKind").GetString().Should().Be("known-issue");
        doc.RootElement.GetProperty("filedPriority").GetString().Should().Be("p1");
        doc.RootElement.GetProperty("labels").GetArrayLength().Should().Be(2);

        using var debt = System.Text.Json.JsonDocument.Parse(TechDebtTriage.ItemJson(Issue(9, "tech-debt")));
        debt.RootElement.GetProperty("debtKind").GetString().Should().Be("tech-debt");
        debt.RootElement.GetProperty("filedPriority").GetString().Should().BeEmpty();
    }

    // ── labels written back ──────────────────────────────────────────────

    private const string Decision =
        "{\"kind\":\"backend-bug\",\"priority\":\"p1\",\"complexity\":\"medium\",\"automation\":\"assist\",\"reasoning\":\"r\"}";

    // ── how an item run ended ────────────────────────────────────────────

    [TestCase("accepted", null, DebtItemOutcome.Accepted)]
    [TestCase("rejected", null, DebtItemOutcome.NotAccepted)]
    [TestCase("escalated", "decision-expired", DebtItemOutcome.NotAccepted)]
    [TestCase("escalated", "review-undecidable", DebtItemOutcome.NotAccepted)]
    [TestCase("escalated", "ambiguity-above-threshold", DebtItemOutcome.NotAccepted)]
    [TestCase("escalated", "rounds-exhausted", DebtItemOutcome.NotAccepted)]
    [TestCase("escalated", "validation-exhausted", DebtItemOutcome.RunFailed)]
    [TestCase("escalated", "delivery-failed", DebtItemOutcome.RunFailed)]
    [TestCase("", null, DebtItemOutcome.RunFailed)]
    [TestCase(null, null, DebtItemOutcome.RunFailed)]
    [TestCase("something-new", null, DebtItemOutcome.RunFailed)]
    public void A_run_that_failed_is_told_apart_from_a_decision_that_was_not_accepted(
        string? status, string? outcome, DebtItemOutcome expected)
        => TechDebtTriage.Classify(status, outcome).Should().Be(expected);

    // ── labels written back ──────────────────────────────────────────────

    [Test]
    public void An_accepted_decision_writes_its_labels_and_replaces_the_filed_priority()
    {
        var change = TechDebtTriage.LabelChange(DebtItemOutcome.Accepted, Decision, new[] { "tech-debt", "tamma:p3" });

        change.Add.Should().BeEquivalentTo("tamma:backend-bug", "tamma:p1", "tamma:assist");
        change.Remove.Should().BeEquivalentTo("tamma:p3", TriageLabels.Triaging);
        TriageLabels.IsTriaged(change.Add).Should().BeTrue("the next sweep and issue-triage must both skip it");
    }

    [Test]
    public void The_same_filed_priority_is_not_removed()
        => TechDebtTriage.LabelChange(DebtItemOutcome.Accepted, Decision, new[] { "tamma:p1" }).Remove
            .Should().Equal(TriageLabels.Triaging);

    [Test]
    public void A_decision_that_was_not_accepted_hands_the_issue_to_a_person()
    {
        var change = TechDebtTriage.LabelChange(DebtItemOutcome.NotAccepted, null, new[] { "tech-debt", "tamma:p2" });

        change.Add.Should().Equal(TriageLabels.NeedsHuman);
        change.Remove.Should().Equal(new[] { TriageLabels.Triaging }, "the filed priority stays when nobody decided a new one");
        TriageLabels.SkipTriage(change.Add).Should().BeTrue();
    }

    [Test]
    public void A_run_that_failed_is_marked_as_an_error_not_handed_to_a_person()
    {
        var change = TechDebtTriage.LabelChange(DebtItemOutcome.RunFailed, Decision, new[] { "tech-debt", "tamma:p2" });

        change.Add.Should().Equal(new[] { TriageLabels.Error }, "the same label issue-triage writes when its run fails");
        change.Add.Should().NotContain(TriageLabels.NeedsHuman);
        change.Remove.Should().Equal(TriageLabels.Triaging);
    }

    [TestCase("{\"priority\":\"p1\",\"automation\":\"auto\",\"reasoning\":\"r\"}")]
    [TestCase("not json")]
    [TestCase("")]
    public void An_accepted_decision_without_a_kind_also_goes_to_a_person(string decisionJson)
    {
        var change = TechDebtTriage.LabelChange(DebtItemOutcome.Accepted, decisionJson, new[] { "tech-debt" });

        change.Add.Should().Contain(TriageLabels.NeedsHuman);
        change.Remove.Should().Contain(TriageLabels.Triaging);
        TriageLabels.SkipTriage(change.Add).Should().BeTrue("otherwise every sweep would triage it again");
    }

    [Test]
    public void The_issue_comment_says_what_happened()
    {
        TechDebtTriage.Message(DebtItemOutcome.Accepted, new[] { "tamma:backend-bug", "tamma:p1", "tamma:assist" })
            .Should().Contain("tamma:p1").And.Contain("tech-debt sweep");
        TechDebtTriage.Message(DebtItemOutcome.NotAccepted, new[] { TriageLabels.NeedsHuman })
            .Should().Contain("A person should decide");
        TechDebtTriage.Message(DebtItemOutcome.RunFailed, new[] { TriageLabels.Error })
            .Should().Contain("failed").And.Contain(TriageLabels.Error);
    }

    // ── events ───────────────────────────────────────────────────────────

    [Test]
    public void Each_item_outcome_has_a_wire_name()
    {
        TechDebtTriage.OutcomeWire(DebtItemOutcome.Accepted).Should().Be("accepted");
        TechDebtTriage.OutcomeWire(DebtItemOutcome.NotAccepted).Should().Be("not-accepted");
        TechDebtTriage.OutcomeWire(DebtItemOutcome.RunFailed).Should().Be("run-failed");
    }

    [Test]
    public void A_person_s_decision_and_a_started_item_are_not_failures()
    {
        TechDebtTriage.Events.ItemStarted.Should().Be("TECH_DEBT.SWEEP.ITEM_STARTED");
        TechDebtTriage.Events.ItemNeedsHuman.Should().Be("TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN");
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.ItemStarted).Should().BeFalse();
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.ItemNeedsHuman).Should().BeFalse(
            "handing an issue to a person is a decision, not an error");
    }

    [Test]
    public void Failure_events_are_marked_as_failures()
    {
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.SweepFailed).Should().BeTrue();
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.ItemFailed).Should().BeTrue();
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.Item).Should().BeFalse();
        TechDebtTriage.Events.IsFailureEvent(TechDebtTriage.Events.Completed).Should().BeFalse();
        new[] { TechDebtTriage.Events.Started, TechDebtTriage.Events.Item, TechDebtTriage.Events.ItemFailed,
                TechDebtTriage.Events.Completed, TechDebtTriage.Events.SweepFailed }
            .Should().OnlyContain(e => e.StartsWith("TECH_DEBT.SWEEP.")).And.OnlyHaveUniqueItems();
    }
}
