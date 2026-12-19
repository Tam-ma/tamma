using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopTriagePolicy;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class DesktopTriagePolicyTests
{
    private const string Ok = WaitForDesktopStepActivity.OutcomeSucceeded;
    private const string Fail = WaitForDesktopStepActivity.OutcomeFailed;

    private static DesktopTriageState Start(string v = "v2", string labels = "[]")
        => P.Initial($$"""{"title":"Fix login","labels":{{labels}}}""", v);

    private static string Triage(string fields) => "{\"triage\":{" + fields + "}}";
    private const string Draft = "\"kind\":\"backend-bug\",\"priority\":\"p1\",\"automation\":\"auto\",\"split\":false";

    private static DesktopTriageState To(DesktopTriageState s, params (string Outcome, string? Receipt)[] steps)
    {
        foreach (var (o, r) in steps) s = P.Advance(s, o, r);
        return s;
    }

    private static DesktopTriageState Review(DesktopTriageState s, params bool[] votes)
    {
        foreach (var vote in votes)
            s = P.Advance(s, Ok, vote ? """{"review_approved":true}""" : """{"review_approved":false}""");
        return s;
    }

    [Test]
    public void Clear_issue_runs_mark_context_score_criteria_draft_review_labels()
    {
        var s = To(Start(),
            (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft)));
        s = Review(s, true, true, false, true);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
        P.StepFor(s).Brief.Should().Contain("tamma:auto").And.NotContain("Fix login");

        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Unmark);
        P.StepFor(s).Brief.Should().Contain("tamma:triaging");
        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Complete);
        P.RunOutcomeOf(s).Should().Be("completed");
    }

    [Test]
    public void Ambiguous_issue_waits_with_no_deadline()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"ambiguous\"")));
        s.Stage.Should().Be(P.Ask);
        s = P.Advance(s, Ok, null);
        s.PendingWait.Should().NotBeNull();
        s.PendingWait!.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);
        P.StepJsonFor(s).Should().BeNull();

        P.ApplyHumanResponse(s, false, "answer").Stage.Should().Be(P.Fold);
        var skipped = P.ApplyHumanResponse(s, false, "skip");
        skipped.Stage.Should().Be(P.Criteria);
        skipped.Assumed.Should().BeTrue();
        var human = P.ApplyHumanResponse(s, false, "needs-human");
        human.Stage.Should().Be(P.WriteLabels);
        human.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void V1_client_carries_on_as_written()
    {
        var s = To(Start("v1"), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"ambiguous\"")));
        s.Stage.Should().Be(P.Criteria);
        s.Assumed.Should().BeTrue();
    }

    [Test]
    public void Out_of_vocab_draft_is_revised()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null));
        s = P.Advance(s, Ok, Triage("\"kind\":\"enhancement\",\"priority\":\"p1\",\"automation\":\"auto\""));
        s.Stage.Should().Be(P.Draft);
        s.IsRevision.Should().BeTrue();
    }

    [Test]
    public void Rejected_review_revises_twice_then_needs_human()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null), (Ok, Triage(Draft)));
        for (var i = 0; i < P.MaxReviewRounds; i++)
        {
            s = Review(s, true, false, true, false);
            s.Stage.Should().Be(P.Draft);
            s = P.Advance(s, Ok, Triage(Draft));
        }
        s = Review(s, true, false, true, false);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void Split_creates_children_with_parent_labels()
    {
        var s = To(Start("v3"), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))));
        s = Review(s, true, true, true, false);
        s.Stage.Should().Be(P.Decompose);
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.SplitReviewStage(0));
        s = Review(s, true, true, false, true);
        s.Stage.Should().Be(P.CreateChildren);
        P.StepFor(s).Brief.Should().Contain("tamma:backend-bug, tamma:p1, tamma:auto");
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Contain("tamma:split");
    }

    [Test]
    public void Too_few_pieces_keeps_the_issue_whole()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))));
        s = Review(s, true, true, true, false);
        s = P.Advance(s, Ok, Triage("\"child_count\":1"));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().NotContain("tamma:split");
    }

    [Test]
    public void Failing_step_asks_the_person_and_carries_on_or_stops_with_the_error_label()
    {
        var asked = To(Start(), (Ok, null), (Fail, null), (Fail, null), (Fail, null));
        asked.Stage.Should().Be(P.Context);
        asked.PendingWait!.ReasonCode.Should().Be("step_failed");
        asked.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        asked.PendingWait.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);

        var carried = P.ApplyHumanResponse(asked, false, "retry");
        carried.Stage.Should().Be(P.Context);
        carried.Attempts.Should().BeEmpty();
        P.StepJsonFor(carried).Should().NotBeNull();

        var stopped = P.ApplyHumanResponse(asked, false, "abort");
        stopped.Stage.Should().Be(P.WriteLabels);
        stopped.Labels.Should().Equal("tamma:error");
    }

    [Test]
    public void Failing_cleanup_steps_ask_the_person_too()
    {
        var labels = To(Start() with { Stage = P.WriteLabels }, (Fail, null), (Fail, null), (Fail, null));
        labels.IsTerminal.Should().BeFalse();
        labels.PendingWait!.ReasonCode.Should().Be("step_failed");
        P.ApplyHumanResponse(labels, false, "retry").Stage.Should().Be(P.WriteLabels);
        var gaveUp = P.ApplyHumanResponse(labels, false, "abort");
        gaveUp.Stage.Should().Be(P.Unmark);
        gaveUp.ReasonCode.Should().Be("labels_not_written");

        var unmark = To(Start() with { Stage = P.Unmark }, (Fail, null), (Fail, null), (Fail, null));
        unmark.IsTerminal.Should().BeFalse();
        P.ApplyHumanResponse(unmark, false, "retry").Stage.Should().Be(P.Unmark);
        P.ApplyHumanResponse(unmark, false, "abort").ReasonCode.Should().Be("marker_not_removed");
    }

    [Test]
    public void V1_failing_step_ends_with_error_label_and_failing_label_write_escalates()
    {
        var s = To(Start("v1"), (Ok, null), (Fail, null), (Fail, null), (Fail, null));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:error");

        s = To(s, (Fail, null), (Fail, null), (Fail, null));
        s.Stage.Should().Be(P.Unmark);
        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void Already_triaged_child_is_not_triaged_again()
    {
        var s = Start(labels: """["tamma:feature","tamma:assist"]""");
        s.Stage.Should().Be(P.Complete);
        s.ReasonCode.Should().Be("already_triaged");
    }

    [Test]
    public void Expired_or_over_budget_run_still_gets_marker_cleanup()
    {
        var s = P.Advance(Start() with { Stage = P.Context }, WaitForDesktopStepActivity.OutcomeExpired, null);
        s.Stage.Should().Be(P.Unmark);
        P.Advance(s, Ok, null).Stage.Should().Be(P.Halt);

        // The step cap is for v1 clients only.
        s = P.Advance(Start("v1") with { Stage = P.Context, Steps = P.MaxSteps }, Ok, null);
        s.Stage.Should().Be(P.WriteLabels);
        P.Advance(s, Ok, null).Stage.Should().Be(P.Unmark);
        P.Advance(Start() with { Stage = P.Context, Steps = P.MaxSteps * 10 }, Ok, null).Stage.Should().Be(P.Score);
    }

    [Test]
    public void Cell_input_only_contains_closed_triage_fields()
    {
        var issue = P.SafeIssueJson(new IssueContext
        {
            Title = "private title",
            Summary = "private summary",
            Labels = ["private label", "tamma:feature", "tamma:auto"]
        });
        issue.Should().NotContain("private");
        P.Initial(issue).ReasonCode.Should().Be("already_triaged");

        var receipt = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Notes = "private notes",
            ActionKey = "private key",
            Triage = new TriageReceipt { Kind = "private kind", Priority = "HIGH", Automation = "tamma-auto", Split = true }
        });
        receipt.Should().NotContain("private").And.Contain("\"priority\":\"p1\"").And.Contain("\"automation\":\"auto\"");
    }

    // ── D15-1 / D15-2: canonical roles, specialist votes, split team (CT-3) ──

    private const string NeedsRevision = WaitForDesktopStepActivity.OutcomeNeedsRevision;
    private const string ApproveReceipt = """{"status":"succeeded","review_approved":true}""";
    private const string RejectReceipt = """{"status":"succeeded","review_approved":false}""";

    private static DesktopTriageState AtReview(bool split = false, string v = "v3")
        => To(Start(v), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(split ? Draft.Replace("\"split\":false", "\"split\":true") : Draft)));

    private static DesktopTriageState AtSplitReview()
    {
        var s = Review(AtReview(split: true), true, true, true, true);
        s.Stage.Should().Be(P.Decompose);
        return P.Advance(s, Ok, Triage("\"child_count\":3"));
    }

    [Test]
    public void Every_stage_runs_under_its_canonical_role_never_planner_or_reviewer()
    {
        var s = Start("v3");
        P.StepFor(s).Role.Should().Be(BrainRole.Orchestrator);
        P.StepFor(s).ExactCalls.Should().BeEmpty();

        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Context);
        P.StepFor(s).Role.Should().Be(BrainRole.Developer);

        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Score);
        P.StepFor(s).Role.Should().Be(BrainRole.ProductOwner);

        var ask = P.Advance(s, Ok, Triage("\"clarity\":\"ambiguous\""));
        P.StepFor(ask).Role.Should().Be(BrainRole.ProductOwner);
        P.StepFor(P.ApplyHumanResponse(P.Advance(ask, Ok, null), false, "answer")).Role.Should().Be(BrainRole.ProductOwner);

        s = P.Advance(s, Ok, Triage("\"clarity\":\"clear\""));
        s.Stage.Should().Be(P.Criteria);
        P.StepFor(s).Role.Should().Be(BrainRole.ProductOwner);
        s = P.Advance(s, Ok, null);
        P.StepFor(s).Role.Should().Be(BrainRole.ProductOwner);

        s = P.Advance(s, Ok, Triage(Draft));
        s = Review(s, true, true, true, true);
        s.Stage.Should().Be(P.WriteLabels);
        P.StepFor(s).Role.Should().Be(BrainRole.Orchestrator);
        P.StepFor(s).ExactCalls.Should().BeEmpty();
        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Unmark);
        P.StepFor(s).Role.Should().Be(BrainRole.Orchestrator);
        P.StepFor(s).ExactCalls.Should().BeEmpty();
    }

    [Test]
    public void Decision_review_uses_four_specialist_seats_each_casting_its_own_vote()
    {
        var s = AtReview();
        var seen = new List<(string Stage, BrainRole Role)>();
        for (var i = 0; i < 4; i++)
        {
            var step = P.StepFor(s);
            step.ReviewVote.Should().BeTrue();
            step.OutputSchema.Should().Be(P.ReviewVoteOutputSchema);
            step.ExactCalls.Should().ContainSingle()
                .Which.Should().BeOfType<ExactCall.ProviderTurn>()
                .Which.Role.Should().Be(step.Role);
            seen.Add((s.Stage, step.Role));
            s = P.Advance(s, Ok, ApproveReceipt);
        }
        seen.Should().Equal(
            ("decision.review.developer", BrainRole.Developer),
            ("decision.review.tester", BrainRole.Tester),
            (P.PentesterReviewStage, BrainRole.Pentester),
            ("decision.review.devops", BrainRole.Devops));
        seen.Select(x => x.Role).Should().NotContain(BrainRole.Reviewer);
    }

    [Test]
    public void Three_to_one_approves_and_a_reject_vote_through_needs_revision_is_counted()
    {
        // The step activity routes a succeeded review_approved:false receipt to needs_revision.
        var s = AtReview();
        s = P.Advance(s, Ok, ApproveReceipt);
        s = P.Advance(s, NeedsRevision, RejectReceipt);
        s.Stage.Should().Be(P.PentesterReviewStage);
        s.ReviewApprovals.Should().Be(1);
        s.Attempts.Should().BeEmpty("a reject vote is a valid answer, not a retry");
        s = P.Advance(s, Ok, ApproveReceipt);
        s = P.Advance(s, Ok, ApproveReceipt);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
    }

    [Test]
    public void Two_to_two_revises_the_draft_at_most_twice()
    {
        var s = AtReview();
        for (var round = 0; round < P.MaxReviewRounds; round++)
        {
            s = P.Advance(s, Ok, ApproveReceipt);
            s = P.Advance(s, NeedsRevision, RejectReceipt);
            s = P.Advance(s, Ok, ApproveReceipt);
            s = P.Advance(s, NeedsRevision, RejectReceipt);
            s.Stage.Should().Be(P.Draft);
            s.IsRevision.Should().BeTrue();
            s = P.Advance(s, Ok, Triage(Draft));
        }
        s = Review(s, true, false, true, false);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void Malformed_or_failed_vote_retries_the_same_seat_without_corrupting_the_tally()
    {
        var s = AtReview();
        s = P.Advance(s, Ok, ApproveReceipt);
        s = P.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Stage.Should().Be("decision.review.tester");
        s.ReviewApprovals.Should().Be(1);
        s.Attempts["decision.review.tester"].Should().Be(1);

        s = P.Advance(s, Fail, """{"status":"failed","review_approved":true}""");
        s.Stage.Should().Be("decision.review.tester");
        s.ReviewApprovals.Should().Be(1);

        s = P.Advance(s, NeedsRevision, """{"status":"failed","review_approved":false}""");
        s.Stage.Should().Be("decision.review.tester");
        s.ReviewApprovals.Should().Be(1);

        s = P.Advance(s, Ok, ApproveReceipt);
        s.Stage.Should().Be(P.PentesterReviewStage);
        s.ReviewApprovals.Should().Be(2);
    }

    [Test]
    public void Legacy_security_review_stage_is_still_accepted_for_the_pentester_seat()
    {
        var s = Review(AtReview(), true, true);
        s.Stage.Should().Be(P.PentesterReviewStage);
        var legacy = s with { Stage = P.LegacySecurityReviewStage };
        P.StepFor(legacy).Role.Should().Be(BrainRole.Pentester);
        P.Advance(legacy, Ok, ApproveReceipt).Stage.Should().Be("decision.review.devops");
    }

    [Test]
    public void Split_is_drafted_by_developer_and_voted_by_four_seats_then_created_by_orchestrator()
    {
        var s = Review(AtReview(split: true), true, true, true, true);
        P.StepFor(s).Role.Should().Be(BrainRole.Developer);
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));

        var seats = new List<BrainRole>();
        for (var i = 0; i < 4; i++)
        {
            var step = P.StepFor(s);
            step.ReviewVote.Should().BeTrue();
            seats.Add(step.Role);
            s = P.Advance(s, Ok, i == 1 ? RejectReceipt : ApproveReceipt);
        }
        seats.Should().Equal(BrainRole.ProductOwner, BrainRole.Tester, BrainRole.Pentester, BrainRole.Devops);
        s.Stage.Should().Be(P.CreateChildren);
        P.StepFor(s).Role.Should().Be(BrainRole.Orchestrator);
        s.ChildCount.Should().Be(3);
    }

    [Test]
    public void Split_without_majority_redrafts_twice_then_the_orchestrator_decides()
    {
        var s = AtSplitReview();
        for (var round = 0; round < P.MaxReviewRounds; round++)
        {
            s = Review(s, true, false, true, false);
            s.Stage.Should().Be(P.Decompose);
            s.IsRevision.Should().BeTrue();
            s = P.Advance(s, Ok, Triage("\"child_count\":3"));
            s.Stage.Should().Be(P.SplitReviewStage(0));
        }
        s = Review(s, false, false, true, true);
        s.Stage.Should().Be(P.SplitDecide);
        var decide = P.StepFor(s);
        decide.Role.Should().Be(BrainRole.Orchestrator);
        decide.ReviewVote.Should().BeTrue();

        P.Advance(s, Ok, ApproveReceipt).Stage.Should().Be(P.CreateChildren);
        var whole = P.Advance(s, NeedsRevision, RejectReceipt);
        whole.Stage.Should().Be(P.WriteLabels);
        whole.Labels.Should().NotContain("tamma:split");
    }

    [TestCase(P.Mark, false)]
    [TestCase(P.CreateChildren, false)]
    [TestCase(P.WriteLabels, false)]
    [TestCase(P.Unmark, false)]
    [TestCase(P.Context, true)]
    [TestCase(P.Draft, true)]
    [TestCase(P.PentesterReviewStage, true)]
    [TestCase(P.Decompose, true)]
    public void Receipt_keeps_executed_role_on_ai_turns_and_drops_it_on_bookkeeping(string stage, bool kept)
    {
        var json = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewApproved = true,
            ExecutedRole = BrainRole.Pentester,
        }, stage);
        if (kept) json.Should().Contain("\"executed_role\":\"pentester\"");
        else json.Should().NotContain("executed_role");
    }

    [Test]
    public void V3_is_kept_as_v3_and_keeps_v2_behaviour()
    {
        var s = Start("v3");
        s.ProtocolVersion.Should().Be("v3");
        s = To(s, (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"ambiguous\"")));
        s.Stage.Should().Be(P.Ask);
    }

    [TestCase("v1")]
    [TestCase("v2")]
    public void V1_and_v2_clients_keep_the_legacy_roles_and_no_new_fields(string v)
    {
        var s = Start(v);
        P.StepFor(s).Role.Should().Be(BrainRole.Orchestrator);
        s = P.Advance(s, Ok, null);
        var context = P.StepFor(s);
        context.Role.Should().Be(BrainRole.Planner);
        context.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Role.Should().Be(BrainRole.Planner);

        s = AtReview(v: v);
        for (var i = 0; i < 4; i++)
        {
            var step = P.StepFor(s);
            step.Role.Should().Be(BrainRole.Reviewer);
            step.ExactCalls.OfType<ExactCall.ProviderTurn>().Single().Role.Should().Be(BrainRole.Reviewer);
            step.ReviewVote.Should().BeNull();
            step.OutputSchema.Should().BeNull();
            BrainCellWire.Serialize(step).Should().NotContain("review_vote").And.NotContain("output_schema");
            s = P.Advance(s, Ok, ApproveReceipt);
        }
        s.Stage.Should().Be(P.WriteLabels);
    }

    [Test]
    public void State_round_trips()
    {
        var s = To(Start(), (Ok, null));
        P.Deserialize(P.Serialize(s)).Should().BeEquivalentTo(s);
    }

    // ── v1/v2 compatibility: released Desktops only know the old stage ids ──

    /// <summary>The stage ids a released (v1/v2) Desktop's triage.rs accepts a vote on.</summary>
    private static readonly string[] s_releasedReviewStages =
        ["decision.review.developer", "decision.review.tester", "decision.review.security", "decision.review.devops"];

    [TestCase("v1")]
    [TestCase("v2")]
    public void V1_and_v2_review_stages_keep_the_released_ids(string v)
    {
        var s = AtReview(v: v);
        var seen = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            seen.Add(s.Stage);
            P.StepFor(s).StageId.Should().Be(s.Stage);
            s = P.Advance(s, Ok, ApproveReceipt);
        }
        seen.Should().Equal(s_releasedReviewStages);
        s.Stage.Should().Be(P.WriteLabels);
    }

    [Test]
    public void V3_review_stages_use_the_pentester_seat()
    {
        var s = AtReview(v: "v3");
        var seen = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            seen.Add(s.Stage);
            s = P.Advance(s, Ok, ApproveReceipt);
        }
        seen.Should().Equal("decision.review.developer", "decision.review.tester", P.PentesterReviewStage, "decision.review.devops");
    }

    [TestCase("v1")]
    [TestCase("v2")]
    public void V1_and_v2_split_goes_straight_from_decompose_to_create_children(string v)
    {
        var s = Review(AtReview(split: true, v: v), true, true, true, true);
        s.Stage.Should().Be(P.Decompose);
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.CreateChildren);
        s.ChildCount.Should().Be(3);
        s.Stage.Should().NotStartWith("split.review.").And.NotBe(P.SplitDecide);
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Contain("tamma:split");
    }

    /// <summary>
    /// A v2 run saved by the cell before this change, paused at a decision-review seat, carries
    /// on through the released stage ids and finishes.
    /// </summary>
    [TestCase(1, "decision.review.developer")]
    [TestCase(2, "decision.review.tester")]
    public void V2_run_in_flight_at_a_review_seat_finishes_on_the_released_ids(int votesBefore, string pausedAt)
    {
        var running = AtReview(v: "v2");
        for (var i = 1; i < votesBefore; i++) running = P.Advance(running, Ok, ApproveReceipt);
        running.Stage.Should().Be(pausedAt);

        // As the old cell stored it: no split-review fields.
        var json = System.Text.Json.Nodes.JsonNode.Parse(P.Serialize(running))!.AsObject();
        json.Remove("splitReviewRounds");
        json.Remove("splitReviewIndex");
        json.Remove("splitReviewApprovals");
        var s = P.Deserialize(json.ToJsonString());
        s.Stage.Should().Be(pausedAt);

        var seen = new List<string>();
        while (s.Stage.StartsWith("decision.review.", StringComparison.Ordinal))
        {
            seen.Add(s.Stage);
            P.StepFor(s).StageId.Should().Be(s.Stage);
            s = P.Advance(s, Ok, ApproveReceipt);
        }
        seen.Should().Equal(s_releasedReviewStages.Skip(votesBefore - 1));
        s.Stage.Should().Be(P.WriteLabels);
    }

    [Test]
    public void A_seat_gets_a_fresh_retry_budget_in_each_review_round()
    {
        var s = AtReview();
        // Round 1: the tester seat spends its whole retry budget on malformed votes, then votes.
        s = P.Advance(s, Ok, ApproveReceipt);
        for (var i = 0; i < P.MaxRetries; i++)
            s = P.Advance(s, Ok, """{"status":"succeeded"}""");
        s.Attempts["decision.review.tester"].Should().Be(P.MaxRetries);
        s = P.Advance(s, NeedsRevision, RejectReceipt);
        s = P.Advance(s, NeedsRevision, RejectReceipt);
        s = P.Advance(s, Ok, ApproveReceipt);
        s.Stage.Should().Be(P.Draft);
        s = P.Advance(s, Ok, Triage(Draft));

        // Round 2: one malformed vote is a retry again, not a "step failed" question.
        s = P.Advance(s, Ok, ApproveReceipt);
        s.Stage.Should().Be("decision.review.tester");
        s.Attempts.Should().NotContainKey("decision.review.tester");
        s = P.Advance(s, Ok, """{"status":"succeeded"}""");
        s.PendingWait.Should().BeNull();
        s.Attempts["decision.review.tester"].Should().Be(1);
    }

    [Test]
    public void A_v3_vote_cast_under_another_role_is_retried_not_counted()
    {
        var s = AtReview();
        s = P.Advance(s, Ok, """{"status":"succeeded","review_approved":true,"executed_role":"tester"}""");
        s.Stage.Should().Be("decision.review.developer");
        s.ReviewApprovals.Should().Be(0);
        s.Attempts["decision.review.developer"].Should().Be(1);

        s = P.Advance(s, Ok, """{"status":"succeeded","review_approved":true,"executed_role":"developer"}""");
        s.Stage.Should().Be("decision.review.tester");
        s.ReviewApprovals.Should().Be(1);

        // A receipt with no executed_role (an older v3 Desktop) still counts.
        s = P.Advance(s, Ok, ApproveReceipt);
        s.Stage.Should().Be(P.PentesterReviewStage);
        s.ReviewApprovals.Should().Be(2);
    }
}
