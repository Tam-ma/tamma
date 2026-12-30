using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using A = Tamma.ElsaServer.BrainCell.DesktopAssumptions;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using K = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using R = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;
using T = Tamma.ElsaServer.BrainCell.DesktopTriagePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// What Tamma chose stays apart from what the person said, in every coded Desktop flow, and the steps that
/// judge the work get the original request and the assumptions (tamma #859).
/// </summary>
[TestFixture]
public class DesktopAssumptionsTests
{
    private const string Orchestrator = DesktopLoopSettle.ByOrchestrator;
    private const string Request = "ORIGINAL-REQUEST export orders as CSV";

    // ── reading ─────────────────────────────────────────────────────────

    [Test]
    public void Only_a_description_is_enough_and_counts_as_a_possible_change()
    {
        var a = Read("""[{"description":"Exports use a comma."}]""").Should().ContainSingle().Subject;
        a.Description.Should().Be("Exports use a comma.");
        a.KeepsExisting.Should().BeFalse();
        Read("""["Exports use a comma."]""").Should().ContainSingle().Which.Description.Should().Be("Exports use a comma.");
    }

    [Test]
    public void What_the_cell_sends_always_has_a_description()
    {
        var sent = JsonNode.Parse(A.Json(Read("""[{"about":"separator","chose":"comma","keeps_existing":true,"why":"as today"}]"""))!)!.AsArray().Single()!;
        sent["description"]!.GetValue<string>().Should().Be("separator: comma");
        sent["keeps_existing"]!.GetValue<bool>().Should().BeTrue();
        sent.AsObject().ContainsKey("ask_id").Should().BeFalse();
        sent.AsObject().ContainsKey("changes").Should().BeFalse();
    }

    /// <summary>Nothing a client puts in the field refuses the step it came with.</summary>
    [TestCase("""{"status":"succeeded","assumptions":[{"about":"a","chose":"b","keeps_existing":true,"why":"c","new_key":{"x":1}}]}""", 1)]
    [TestCase("""{"status":"succeeded","assumptions":[{"description":"d","ask_id":7,"keeps_existing":"yes","changes":null}]}""", 1)]
    [TestCase("""{"status":"succeeded","assumptions":[{},null,3,"",{"why":"only why"}]}""", null)]
    [TestCase("""{"status":"succeeded","assumptions":[]}""", 0)]
    [TestCase("""{"status":"succeeded","assumptions":"none"}""", null)]
    [TestCase("""{"status":"succeeded","assumptions":null}""", null)]
    [TestCase("""{"status":"succeeded"}""", null)]
    public void A_receipt_is_read_whatever_the_list_holds(string json, int? kept)
        => (BrainCellWire.Deserialize<StepReceipt>(json).Assumptions?.Count).Should().Be(kept);

    [Test]
    public void Secrets_and_personal_data_are_redacted_in_every_text_before_it_is_kept()
    {
        const string secret = "ghp_abcdefghijklmnop0123456789";
        var json = $$"""[{"description":"{{new string('d', 280)}} {{secret}}","about":"mail jo@example.com","chose":"Bearer abc.def","changes":"/Users/jo/app","why":"sk-ant-abc123","ask_id":"{{secret}}"},"postgres://u:p@db/x"]""";
        var kept = A.Json(Read(json))!;
        kept.Should().Contain("[REDACTED").And.NotContainAny("ghp_", "jo@example", "abc.def", "/Users/jo", "sk-ant-", "u:p@");
        Read(json)[0].AskId.Should().BeNull();
        A.Json(A.Read(kept)).Should().Be(kept, "reading it again changes nothing");
    }

    [Test]
    public void The_same_question_or_subject_is_updated_not_added()
    {
        var merged = A.Merge(
            Read("""[{"about":"Separator","ask_id":"r1q1","chose":"comma"},{"about":"header row","chose":"none"}]"""),
            Read("""[{"about":"the separator","ask_id":"r1q1","chose":"semicolon"},{"about":"Header row!","chose":"one"},{"about":"encoding","chose":"utf-8"}]"""));
        merged.Select(a => a.Chose).Should().Equal("semicolon", "one", "utf-8");
    }

    [Test]
    public void Over_the_limit_the_possible_changes_are_kept()
    {
        var keeps = Enumerable.Range(0, A.MaxCount).Select(i => new Assumption { Description = $"k{i}", KeepsExisting = true }).ToList();
        A.Merge(keeps, new[] { new Assumption { Description = "changes" } }).Should().HaveCount(A.MaxCount).And.Contain(a => a.Description == "changes");
    }

    // ── requirements ────────────────────────────────────────────────────

    [Test]
    public void The_approval_calls_out_only_what_may_change_existing_behaviour()
    {
        var s = Requirements(Two);
        s.PendingWait!.Question.Should().Contain("header row").And.NotContain("separator");
        s.Assumptions.Should().HaveCount(2);

        var many = "[" + string.Join(",", Enumerable.Range(0, A.MaxCount).Select(i => $$"""{"description":"{{i}} {{Words(280)}}"}""")) + "]";
        Requirements(many).PendingWait!.Question.Length.Should().BeLessThanOrEqualTo(1_000, "the gateway refuses a longer question");
        Requirements(many).PendingWait!.Question.Should().EndWith("more.");

        Requirements(null).PendingWait!.Question.Should().Be("Approve these requirements, or ask for a change.");
    }

    [Test]
    public void Only_the_write_step_replaces_the_list_and_an_unreadable_one_never_does()
    {
        var s = R.Advance(R.Initial() with { Stage = R.Incorporate }, W.OutcomeSucceeded, Receipt(Two));
        s.Assumptions.Should().HaveCount(2);
        foreach (var stage in new[] { R.Assess, R.Ask, R.Incorporate, R.Write })
            foreach (var unreadable in new[] { "null", "\"none\"", "{}", "[{}, 3]" })
                R.Advance(s with { Stage = stage }, W.OutcomeSucceeded, Receipt(unreadable)).Assumptions.Should().HaveCount(2, $"{unreadable} at {stage}");
        foreach (var stage in new[] { R.Assess, R.Ask, R.Incorporate })
        {
            R.Advance(s with { Stage = stage }, W.OutcomeSucceeded, Receipt("[]")).Assumptions.Should().HaveCount(2, stage);
            R.Advance(s with { Stage = stage }, W.OutcomeSucceeded, Receipt("""["Dates stay in UTC."]""")).Assumptions.Should().HaveCount(3, stage);
        }
        R.Advance(s with { Stage = R.Write }, W.OutcomeSucceeded, Receipt("""["Dates stay in UTC."]""")).Assumptions.Should().ContainSingle();
        R.Advance(s with { Stage = R.Write }, W.OutcomeSucceeded, Receipt("[]")).Assumptions.Should().BeEmpty();
    }

    // ── what the work assumed reaches the person ────────────────────────

    [Test]
    public void The_plan_approval_and_final_acceptance_call_out_what_changes_existing_behaviour()
    {
        var plan = C.Advance(Cycle("tamma:docs", labels: "plan-approval"), W.OutcomeSucceeded,
            """{"status":"succeeded","assumptions":["The old endpoint goes away."]}""");
        plan.PendingWait!.Question.Should().Contain("header row").And.Contain("The old endpoint goes away.").And.NotContain("separator");

        // Final acceptance asks the person only when it did not pass: no question is added for the assumptions.
        var accept = Cycle("tamma:docs") with { Stage = C.Accept, Replanned = true, Attempts = new Dictionary<string, int> { [C.Accept] = 99 } };
        foreach (var outcome in new[] { W.OutcomeFailed, W.OutcomeBlocked })
        {
            var asked = C.Advance(accept, outcome, $$"""{"status":"failed","notes":"{{new string('n', 2_000)}}"}""").PendingWait!;
            asked.Question.Should().Contain("Final acceptance").And.Contain("header row");
            asked.Question.Length.Should().BeLessThanOrEqualTo(1_000);
        }

        var many = Enumerable.Range(0, A.MaxCount).Select(i => new Assumption { Description = $"{i} " + Words(A.MaxTextChars - 4) }).ToList();
        for (var used = 0; used <= 900; used += 50)
            (used + A.ChangesNote(many, used).Length).Should().BeLessThanOrEqualTo(1_000, "the gateway refuses a longer question");
        A.ChangesNote(many, 900).Should().Contain("16 thing(s)");
    }

    [Test]
    public void Every_flow_that_completes_reports_what_its_steps_assumed()
    {
        const string receipt = """{"status":"succeeded","assumptions":["The old endpoint goes away."]}""";
        foreach (var stage in new[] { C.Plan, C.Implement })
            C.TerminalDirective(C.Advance(Cycle("tamma:docs") with { Stage = stage }, W.OutcomeSucceeded, receipt) with { Stage = C.Complete, PendingWait = null })
                .AssumptionsJson.Should().Contain("The old endpoint goes away.", stage);
        foreach (var stage in new[] { K.Design, K.Green })
            K.TerminalDirective(K.Advance(Coding() with { Stage = stage }, W.OutcomeSucceeded, receipt) with { Stage = K.Complete, PendingWait = null })
                .AssumptionsJson.Should().Contain("The old endpoint goes away.", stage);
        D.TerminalDirective(D.Advance(D.Initial() with { Stage = D.Fix }, W.OutcomeSucceeded, receipt) with { Stage = D.Complete, PendingWait = null })
            .AssumptionsJson.Should().Contain("The old endpoint goes away.");
        T.TerminalDirective(T.Advance(T.Initial(T.SafeIssueJson(Issue("x")), "v2") with { Stage = T.Fold }, W.OutcomeSucceeded, receipt) with { Stage = T.Complete, PendingWait = null })
            .AssumptionsJson.Should().Contain("The old endpoint goes away.");
    }

    [Test]
    public void The_requirements_steps_state_the_rules()
    {
        string Brief(string stage) => R.StepFor(R.Initial() with { Stage = stage }).Brief;
        Brief(R.Assess).Should().Contain("Do not ask what the request or the repository already answers");
        Brief(R.Ask).Should().Contain("do not repeat a question that was answered");
        Brief(R.Incorporate).Should().Contain("never as an answer of the person").And.Contain("\"description\"");
        Brief(R.Write).Should().Contain("`source`: `request`, `answer`, `existing`").And.Contain("`assumption`");
    }

    /// <summary>
    /// Desktop 0.1.70 allows only these keys in a question: any other makes the whole reply unreadable to it.
    /// </summary>
    [Test]
    public void A_question_object_never_has_another_key()
    {
        var question = new WaitQuestion { Id = "r1q1", Text = "Which separator?", Options = new() { "Comma" } };
        typeof(WaitQuestion).GetProperties().Should().HaveCount(3, "a new field here breaks every reply with a question on Desktop 0.1.70");
        var wire = JsonNode.Parse(BrainCellWire.Serialize(new InternalAwaitHuman
        {
            WaitId = "w", StageId = R.Approve, Kind = HumanWaitKind.PlanDecision, Question = "Approve?", ExpiresAtMs = 0,
            Questions = new() { question }, Assumptions = Read(Two),
        }))!.AsObject();
        wire["assumptions"]!.AsArray().Should().HaveCount(2, "the list sits beside the questions");
        wire["questions"]!.AsArray().Single()!.AsObject().Select(k => k.Key).Should().BeEquivalentTo("id", "text", "options");
    }

    // ── the original request and the assumptions reach every judging step ──

    [Test]
    public void Every_judging_step_of_the_cycle_gets_the_request_the_assumptions_and_the_rule()
    {
        foreach (var isChild in new[] { false, true })
            foreach (var stage in new[] { C.Verify, C.Review, C.Accept })
                Judged(C.StepFor(Cycle("tamma:docs", isChild) with { Stage = stage }).Brief);
    }

    [Test]
    public void Every_judging_step_of_coding_gets_the_request_the_assumptions_and_the_rule()
    {
        foreach (var stage in new[] { K.RedReview, K.Verify, K.SelfReview })
            Judged(K.StepFor(Coding() with { Stage = stage }).Brief);
    }

    [Test]
    public void Triage_and_debug_reviews_get_the_assumptions_and_are_sent_to_the_request_on_the_computer()
    {
        var issue = Issue("bug");
        var debug = D.Initial(assumptions: BrainCellWire.Deserialize<IssueContext>(D.SafeIssueJson(issue)).Assumptions);
        foreach (var stage in new[] { D.Verify, D.Review }) OnComputer(D.StepFor(debug with { Stage = stage }).Brief);

        var triage = T.Initial(T.SafeIssueJson(issue), "v3");
        foreach (var stage in new[] { T.ReviewStage(0, v3: true), T.SplitReviewStage(0), T.SplitDecide })
            OnComputer(T.StepFor(triage with { Stage = stage }).Brief);

        static void OnComputer(string brief)
            => brief.Should().Contain("header row").And.Contain("is a finding").And.Contain("original request is on this computer")
                .And.NotContain("ORIGINAL-REQUEST");
    }

    [Test]
    public void Children_get_the_assumptions_and_a_revision_child_still_gets_the_whole_request()
    {
        var s = Cycle("fanout:2") with { Stage = C.Implement };
        Children(C.FanOutJsonFor(s)!).Should().HaveCount(2).And.OnlyContain(i => i.Assumptions!.Count == 2 && i.OriginalRequest == null);

        var revision = Children(C.FanOutJsonFor(s with { FannedOut = true, IsRevision = true, LastNotes = new string('n', 4_000) })!).Single();
        revision.OriginalRequest.Should().Be(Request);
        var child = K.Initial(BrainCellWire.Serialize(revision), isChild: true);
        Judged(K.StepFor(child with { Stage = K.SelfReview }).Brief);

        // The debug child: the request in its own field, whole, whatever the failure notes push out of the summary.
        var bug = Children(K.FanOutJsonFor(child with { Stage = K.Debug, LastNotes = new string('n', 4_000) })!).Single();
        bug.Assumptions.Should().HaveCount(2);
        bug.OriginalRequest.Should().Be(Request);
        Children(K.FanOutJsonFor(Coding() with { Stage = K.Debug })!).Single().OriginalRequest.Should().Be(Request);
        foreach (var stage in new[] { D.Intake, D.Fix, D.Verify, D.Review })
            D.StepFor(D.Initial(originalRequest: bug.OriginalRequest) with { Stage = stage }).Brief.Should().Contain(Request, stage);
    }

    [Test]
    public void What_a_child_assumed_reaches_the_parents_review()
    {
        var coding = K.Advance(K.Initial(BrainCellWire.Serialize(Issue("feature", assumptions: null)), isChild: true),
            W.OutcomeSucceeded, """{"status":"succeeded","assumptions":[{"description":"Child chose a stream writer."}]}""");
        var done = K.TerminalDirective(coding with { Stage = K.Complete });
        var results = JsonSerializer.Serialize(new[] { new DesktopChildResult("c1", "completed", AssumptionsJson: done.AssumptionsJson) }, DesktopStepMailbox.Json);

        var parent = C.Advance(Cycle("tamma:feature") with { Stage = C.Implement }, W.OutcomeSucceeded, """{"status":"succeeded"}""", results);
        parent.Stage.Should().Be(C.Verify);
        C.StepFor(parent with { Stage = C.Review }).Brief.Should().Contain("Child chose a stream writer.").And.Contain("header row");
    }

    // ── who said it ─────────────────────────────────────────────────────

    [TestCase(DesktopLoopSettle.ByPerson, "person")]
    [TestCase(Orchestrator, "Orchestrator")]
    [TestCase(DesktopLoopSettle.ByUnknown, "unknown author")]
    public void The_author_of_an_answer_stays_with_it(string by, string name)
    {
        var plan = C.Advance(Cycle("tamma:docs", labels: "plan-approval"), W.OutcomeSucceeded, """{"status":"succeeded"}""");
        plan.PendingWait.Should().NotBeNull();
        var cycle = C.ApplyHumanResponse(plan, false, "revise", "Keep the old header.", by);
        C.StepFor(cycle).Brief.Should().Contain($"Answer from the {name}:").And.Contain("> Keep the old header.");
        // Later steps too, long after the notes were replaced.
        cycle = C.Advance(cycle, W.OutcomeSucceeded, """{"status":"succeeded","notes":"planned"}""") with { PendingWait = null, Stage = C.Review };
        cycle.LastNotesBy.Should().BeNull();
        C.StepFor(cycle).Brief.Should().Contain($"answer at plan: the {name}: \"Keep the old header.\"");

        var coding = K.ApplyHumanResponse(K.Advance(Coding(), W.OutcomeBlocked, null), false, "retry", "Use the existing writer.", by);
        K.StepFor(coding).Brief.Should().Contain($"Answer from the {name}:").And.Contain($"answer at design: the {name}");

        var debug = D.ApplyHumanResponse(D.Advance(D.Initial(), W.OutcomeBlocked, null), false, "retry", by: by);
        D.StepFor(debug).Brief.Should().Contain($"added what the intake step needed: the {name}");

        var triage = T.ApplyHumanResponse(T.Advance(T.Initial(T.SafeIssueJson(Issue("x")), "v2") with { Stage = T.Ask }, W.OutcomeSucceeded, """{"status":"succeeded"}"""), false, "answer", by);
        triage.Stage.Should().Be(T.Fold);
        T.StepFor(triage).Brief.Should().Contain($"Fold the {name}'s answers").And.Contain($"answers to the clarifying questions: the {name}");
    }

    [TestCase("user", DesktopLoopSettle.ByPerson)]
    [TestCase("auto", Orchestrator)]
    [TestCase(null, DesktopLoopSettle.ByUnknown)]
    [TestCase("", DesktopLoopSettle.ByUnknown)]
    [TestCase("someone", DesktopLoopSettle.ByUnknown)]
    public void Only_user_is_the_person(string? wire, string by) => DesktopAuthors.From(wire).Should().Be(by);

    [Test]
    public void An_unknown_authors_approval_approves_no_assumption()
    {
        var plan = C.Advance(Cycle("tamma:docs", labels: "plan-approval"), W.OutcomeSucceeded, """{"status":"succeeded"}""");
        var brief = C.StepFor(C.ApplyHumanResponse(plan, false, "approve", "Fine.", DesktopLoopSettle.ByUnknown) with { Stage = C.Review }).Brief;
        brief.Should().Contain("answer at plan: the unknown author").And.Contain("do not take that for the person, or for an approval of an assumption")
            .And.Contain("Tamma chose these. The person did not say them.").And.Contain("header row");
    }

    [Test]
    public void A_direction_the_orchestrator_wrote_is_not_recorded_as_the_persons()
    {
        var settle = new ReviewSettle { Seq = 1, ReviewStage = C.Review, Mode = DesktopReviewSettle.Orchestrator, Trigger = DesktopReviewProgress.StuckReason };
        var wait = DesktopLoopSettle.WaitFor(settle with { Decision = DesktopReviewSettle.Person }, "settle", 1, -1, "Stuck.", null, "");
        DesktopLoopSettle.Answer(settle, wait, "retry", "Go left.", Orchestrator).Should().BeOfType<LoopAnswer.Continue>().Which.By.Should().Be(Orchestrator);
        DesktopLoopSettle.Answer(settle, wait, "retry", "Go left.").Should().BeOfType<LoopAnswer.Continue>().Which.By.Should().Be(DesktopLoopSettle.ByPerson);
    }

    // ── bounds, older clients, runs in flight ───────────────────────────

    [Test]
    public void The_longest_briefs_stay_inside_the_gateway_bounds()
    {
        var most = Enumerable.Range(0, A.MaxCount).Select(i => new Assumption
        {
            // Words, not one long run of letters: that would be redacted as a secret.
            Description = Words(A.MaxTextChars), About = i + Words(A.MaxAboutChars - 2), AskId = string.Concat(Enumerable.Repeat("q-", 31)) + i,
            Chose = Words(A.MaxTextChars), Changes = Words(A.MaxTextChars), Why = Words(A.MaxTextChars),
        }).ToList();
        var issue = BrainCellWire.Serialize(new IssueContext
        {
            Title = new string('t', 256), Summary = new string('s', 4_000), OriginalRequest = new string('o', 4_000),
            Labels = Enumerable.Repeat(new string('l', 64), 16).ToList(), Assumptions = most,
        });
        IReadOnlyList<SaidAtWait> said = Array.Empty<SaidAtWait>();
        for (var i = 0; i < 40; i++) said = DesktopAuthors.Add(said, "answer at self_review", Orchestrator, new string('y', 4_000));

        var cycle = C.Initial(issue, isChild: true) with { IsRevision = true, LastNotes = new string('n', 4_000), LastNotesBy = Orchestrator, Said = said };
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Repair, C.Review, C.Accept, C.Push, C.OpenPr, C.Merge })
            C.StepFor(cycle with { Stage = stage }).Brief.Length.Should().BeLessThanOrEqualTo(32_000, stage);

        var coding = K.Initial(issue, isChild: true) with
        {
            IsRevision = true, LastNotes = new string('n', 3_000), LastNotesBy = Orchestrator, Said = said, LoopDirection = new string('z', 4_000), IsRevisionRun = true,
        };
        foreach (var stage in new[] { K.Design, K.Red, K.Green, K.RedReview, K.Refactor, K.Verify, K.SelfReview })
            K.StepFor(coding with { Stage = stage }).Brief.Length.Should().BeLessThanOrEqualTo(32_000, stage);
        coding = coding with { LastNotes = new string('n', 4_000), LastNotesBy = DesktopLoopSettle.ByPerson };

        // The same after the person sent the work back, with the longest words there are.
        var back = C.ApplyHumanResponse(C.Advance(C.Initial(issue, isChild: false, protocolVersion: "v2", acceptanceSupported: true) with
        {
            Stage = C.Accept, Said = said.Select(w => w with { By = DesktopLoopSettle.ByPerson }).ToList(),
        }, W.OutcomeBlocked, null), false, "revise", new string('p', 4_000));
        var part = System.Text.Json.JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(back)!, DesktopStepMailbox.Json)!.Single().IssueJson;
        coding = coding with { IssueJson = part };
        foreach (var stage in new[] { K.Design, K.Red, K.Green, K.RedReview, K.Refactor, K.Verify, K.SelfReview })
            K.StepFor(coding with { Stage = stage }).Brief.Should().Contain(new string('p', 4_000)).And.Subject.Length.Should().BeLessThanOrEqualTo(32_000, stage);

        // The same with a line break after every letter, and as many findings as the rounds of a review can bring.
        var lines = string.Concat(Enumerable.Repeat("p\n", 1_999)) + "pp";
        var ids = Enumerable.Range(0, 640).Select(i => $"finding-{i:000}-" + new string('i', 20)).ToList();
        var backInLines = C.ApplyHumanResponse(C.Advance(C.Initial(issue, isChild: false, protocolVersion: "v2", acceptanceSupported: true) with { Stage = C.Accept }, W.OutcomeBlocked, null), false, "revise", lines);
        coding = coding with
        {
            IssueJson = System.Text.Json.JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(backInLines)!, DesktopStepMailbox.Json)!.Single().IssueJson,
            LastNotes = lines, LoopDirection = string.Concat(Enumerable.Repeat("z\n", 2_000)).Trim(), SelfReviewLoop = new ReviewLoop { SeenIds = ids },
        };
        foreach (var stage in new[] { K.Design, K.Red, K.Green, K.RedReview, K.Refactor, K.Verify, K.SelfReview })
            K.StepFor(coding with { Stage = stage }).Brief.Should().Contain(lines).And.Contain("## Assumptions").And.Subject.Length.Should().BeLessThanOrEqualTo(32_000, stage);
        K.StepFor(coding with { Stage = K.SelfReview }).Brief.Should().Contain(ids[^1]).And.Contain("older ones");
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Repair, C.Review, C.Accept })
            C.StepFor(cycle with { Stage = stage, LastNotes = lines, LastNotesBy = DesktopLoopSettle.ByPerson, LoopDirection = coding.LoopDirection, LoopDirectionBy = DesktopLoopSettle.ByPerson })
                .Brief.Should().Contain(lines).And.Subject.Length.Should().BeLessThanOrEqualTo(32_000, stage);
    }

    [Test]
    public void A_client_that_knows_nothing_of_assumptions_never_sees_the_field()
    {
        var s = Requirements(null);
        R.TerminalDirective(R.ApplyHumanResponse(s, false, R.ChoiceApprove)).AssumptionsJson.Should().BeNull();
        var cycle = C.Initial(BrainCellWire.Serialize(Issue("tamma:docs", assumptions: null)), isChild: false);
        C.TerminalDirective(cycle with { Stage = C.Complete }).AssumptionsJson.Should().BeNull();
        C.StepFor(cycle with { Stage = C.Review }).Brief.Should().NotContain("## Assumptions").And.NotContain("## Who said what");
        BrainCellWire.Serialize(new CompleteBody { StageId = "done" }).Should().NotContain("assumptions");
    }

    /// <summary>A state engine 19 stored has none of the new fields; each flow carries on from it.</summary>
    [Test]
    public void A_run_started_on_engine_19_goes_on()
    {
        var requirements = R.Deserialize(AsEngine19(R.Serialize(Requirements(null))));
        R.ApplyHumanResponse(requirements, false, R.ChoiceChange, Orchestrator).Stage.Should().Be(R.Incorporate);
        R.ApplyHumanResponse(requirements, false, R.ChoiceApprove).Stage.Should().Be(R.Complete);

        var plain = BrainCellWire.Serialize(Issue("tamma:docs", assumptions: null));
        var cycle = C.Deserialize(AsEngine19(C.Serialize(C.Initial(plain, isChild: false) with { Stage = C.Review })));
        C.StepFor(cycle).Brief.Should().Contain(Request);
        C.Advance(cycle, W.OutcomeSucceeded, """{"status":"succeeded","review_approved":true}""").Stage.Should().NotBe(C.Review);

        var coding = K.Deserialize(AsEngine19(K.Serialize(K.Initial(plain, isChild: false, protocolVersion: "v2"))));
        K.ApplyHumanResponse(K.Advance(coding, W.OutcomeBlocked, null), false, "retry", "Go on.").Said.Should().ContainSingle();
        var debug = D.Deserialize(AsEngine19(D.Serialize(D.Initial())));
        D.ApplyHumanResponse(D.Advance(debug, W.OutcomeBlocked, null), false, "retry").Said.Should().ContainSingle();
        var triage = T.Deserialize(AsEngine19(T.Serialize(T.Initial(plain, "v2") with { Stage = T.Ask })));
        T.ApplyHumanResponse(T.Advance(triage, W.OutcomeSucceeded, """{"status":"succeeded"}"""), false, "answer").Stage.Should().Be(T.Fold);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private const string Two = """
        [{"description":"Exports stay comma separated.","about":"separator","ask_id":"r1q1","chose":"comma","keeps_existing":true,"why":"as today"},
         {"description":"Exports get a header row.","about":"header row","chose":"add one","keeps_existing":false,"changes":"exports had no header","why":"the importer needs it"}]
        """;

    private static string Words(int length) => string.Concat(Enumerable.Repeat("word ", length)).Substring(0, length - 1) + "x";

    private static List<Assumption> Read(string json) => A.Of($$"""{"assumptions":{{json}}}""")!;

    private static string Receipt(string assumptions) => $$"""{"status":"succeeded","assumptions":{{assumptions}}}""";

    private static IssueContext Issue(string label, string? assumptions = Two, params string[] labels) => new()
    {
        Title = "CSV export", Summary = Request, Labels = labels.Prepend(label).ToList(),
        Assumptions = assumptions is null ? null : Read(assumptions),
    };

    private static DesktopCycleState Cycle(string label, bool isChild = false, params string[] labels)
        => C.Initial(BrainCellWire.Serialize(Issue(label, Two, labels)), isChild, protocolVersion: "v2");

    private static DesktopCodingState Coding() => K.Initial(BrainCellWire.Serialize(Issue("tamma:feature")), isChild: false, protocolVersion: "v2");

    private static DesktopRequirementsState Requirements(string? assumptions)
        => R.Advance(R.Initial() with { Stage = R.Write }, W.OutcomeSucceeded, BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Assumptions = assumptions is null ? null : Read(assumptions),
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('a', 64), ByteLen = 1 } },
        }));

    private static List<IssueContext> Children(string json)
        => JsonSerializer.Deserialize<List<DesktopChildRequest>>(json, DesktopStepMailbox.Json)!
            .Select(c => BrainCellWire.Deserialize<IssueContext>(c.IssueJson)).ToList();

    private static void Judged(string brief)
        => brief.Should().Contain("ORIGINAL-REQUEST").And.Contain("header row").And.Contain("Tamma chose these")
            .And.Contain("Compare the result with the original request").And.Contain("is a finding");

    private static string AsEngine19(string state)
    {
        var json = JsonNode.Parse(state)!.AsObject();
        foreach (var added in new[] { "assumptions", "said", "lastNotesBy", "loopDirectionBy" }) json.Remove(added);
        return json.ToJsonString();
    }
}
