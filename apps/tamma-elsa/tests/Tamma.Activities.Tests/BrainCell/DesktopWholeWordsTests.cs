using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using A = Tamma.ElsaServer.BrainCell.DesktopAssumptions;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using I = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>What the person wrote stays whole in the steps after it, up to what an answer may hold. Where something has no room, the brief says so.</summary>
[TestFixture]
public class DesktopWholeWordsTests
{
    private const string Person = DesktopLoopSettle.ByPerson;

    private static int Chars(string text) => text.EnumerateRunes().Count();

    /// <summary>An answer of <paramref name="length"/> characters with a start and an end of its own.</summary>
    private static string Long(string name, int length = 3_900)
        => $"{name}-start " + string.Concat(Enumerable.Repeat("word ", length / 5))[..(length - 2 * name.Length - 13)].TrimEnd().PadRight(length - 2 * name.Length - 13, 'd') + $" {name}-end.";

    private static IReadOnlyList<SaidAtWait> Said(params string[] words)
        => words.Aggregate((IReadOnlyList<SaidAtWait>)Array.Empty<SaidAtWait>(), (all, w) => DesktopAuthors.Add(all, "answer at verify", Person, w));

    private static DesktopCycleState Cycle(string stage, string label = "tamma:docs", string summary = "Export orders.")
        => I.Initial(BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = summary, Labels = new() { label } }), false, protocolVersion: "v2", acceptanceSupported: true) with { Stage = stage };

    private static DesktopCodingState Coding(string stage)
        => C.Initial("""{"title":"Add CSV export","summary":"Export orders.","labels":["tamma:feature"]}""", false, "v2") with { Stage = stage };

    /// <summary>What the person wrote about the plan, before they approved it, is in the brief of each part that works on it.</summary>
    [TestCase("tamma:feature")]
    [TestCase("tamma:feature", "fanout:3")]
    [TestCase("tamma:docs", "fanout:2")]
    public void An_answer_about_the_plan_reaches_every_part_of_the_first_pass(params string[] labels)
    {
        var words = Long("plan");
        var s = I.Initial(BrainCellWire.Serialize(new IssueContext { Title = "Add CSV export", Summary = "Export orders.", Labels = labels.ToList() }), false, protocolVersion: "v2");
        var ok = """{"status":"succeeded"}""";
        s = I.Advance(s, W.OutcomeBlocked, """{"status":"blocked"}""");
        s = I.Deserialize(I.Serialize(I.ApplyHumanResponse(s, false, "retry", words)));
        s = I.Deserialize(I.Serialize(I.Advance(s, W.OutcomeSucceeded, ok)));
        if (s.PendingWait is not null) s = I.Deserialize(I.Serialize(I.ApplyHumanResponse(s, false, "approve", null)));
        (s.Stage, s.IsRevision, s.FannedOut).Should().Be((I.Implement, false, false));

        var parts = JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)!;
        parts.Should().HaveCount(labels.Length == 1 ? 1 : labels[1][^1] - '0');
        foreach (var part in parts)
        {
            var brief = part.WorkflowId == C.WorkflowId
                ? C.StepFor(C.Initial(part.IssueJson, isChild: true, "v2")).Brief
                : I.StepFor(I.Initial(part.IssueJson, isChild: true, protocolVersion: "v2")).Brief;
            brief.Should().Contain(words);
        }
    }

    // ── who said what ───────────────────────────────────────────────────

    [Test]
    public void An_earlier_answer_of_the_person_is_whole_in_a_later_brief()
    {
        var (first, second) = (Long("first"), Long("second", 900));
        foreach (var brief in new[]
                 {
                     I.StepFor(Cycle(I.Review) with { Said = Said(first, second) }).Brief,
                     C.StepFor(Coding(C.SelfReview) with { Said = Said(first, second) }).Brief,
                 })
            brief.Should().Contain(first).And.Contain(second).And.NotContain("not shown here");
    }

    [Test]
    public void Later_answers_do_not_push_an_earlier_one_out()
    {
        var answers = Enumerable.Range(0, 12).Select(i => $"Answer number {i:00}.").ToArray();
        var brief = I.StepFor(Cycle(I.Review) with { Said = Said(answers) }).Brief;
        foreach (var answer in answers) brief.Should().Contain(answer);

        var most = I.StepFor(Cycle(I.Review) with { Said = Said(Enumerable.Range(0, 40).Select(i => $"Answer number {i:00}.").ToArray()) }).Brief;
        most.Should().Contain("Answer number 39.").And.NotContain("Answer number 00.").And.Contain("only the last 32 are kept");
    }

    [TestCase("word")]
    [TestCase("😀")]
    public void Answers_without_room_get_shorter_the_oldest_first_and_say_so(string word)
    {
        var answers = Enumerable.Range(0, 12).Select(i => $"n{i:00}-start " + string.Concat(Enumerable.Repeat(word + " ", 3_800 / (Chars(word) + 1))) + $"n{i:00}-end").ToArray();
        foreach (var brief in new[]
                 {
                     I.StepFor(Cycle(I.Review) with { Said = Said(answers) }).Brief,
                     C.StepFor(Coding(C.SelfReview) with { Said = Said(answers) }).Brief,
                 })
        {
            Chars(brief).Should().BeLessThanOrEqualTo(A.MaxBriefChars);
            brief.Should().Contain("n11-start").And.Contain("n11-end").And.NotContain("n00-end");
            brief.Should().MatchRegex(@"characters are not shown here|no longer kept here");
        }
        // The state does not grow without end either.
        Said(answers).Sum(s => s.Text?.Length ?? 0).Should().BeLessThan(60_000);
    }

    [Test]
    public void What_others_said_stays_short_and_is_marked_as_cut()
    {
        var said = DesktopAuthors.Add(Array.Empty<SaidAtWait>(), "answer at verify", DesktopLoopSettle.ByOrchestrator, Long("auto", 1_500));
        said[0].Text!.Length.Should().BeLessThanOrEqualTo(300);
        said[0].Text.Should().EndWith("…");
    }

    [Test]
    public void An_answer_that_is_longer_than_a_card_takes_says_that_it_was_cut()
    {
        var words = Long("answer", 4_400);
        var asked = I.Advance(Cycle(I.Push), W.OutcomeBlocked, """{"status":"blocked"}""");
        var cycle = I.ApplyHumanResponse(asked, false, "retry", words);
        cycle.LastNotes.Should().EndWith("[cut here: the person wrote more]").And.HaveLength(4_000);
        var coding = C.ApplyHumanResponse(C.Advance(Coding(C.Green), W.OutcomeBlocked, """{"status":"blocked"}"""), false, "retry", words);
        coding.LastNotes.Should().EndWith("[cut here: the person wrote more]").And.HaveLength(4_000);
    }

    // ── what a part gets ────────────────────────────────────────────────

    private static string PartJson(DesktopCycleState s)
        => JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)![0].IssueJson;

    [Test]
    public void A_part_has_the_direction_and_every_earlier_answer_whole()
    {
        var direction = Long("direction");
        var said = Said(Long("one", 700), Long("two", 700), direction, Long("three", 700), Long("four", 700), Long("five", 700));
        var s = Cycle(I.Implement, "tamma:feature", Long("request")) with
        {
            IsRevision = true, LoopDirection = direction, LoopDirectionBy = Person, Said = said, LastNotes = "The build failed.",
        };
        var part = I.ParseIssue(PartJson(s));
        part.Summary.Length.Should().BeLessThanOrEqualTo(4_000);
        var brief = C.StepFor(C.Initial(PartJson(s), isChild: true, "v2")).Brief;
        foreach (var name in new[] { "one", "two", "direction", "three", "four", "five", "request" }) brief.Should().Contain($"{name}-start").And.Contain($"{name}-end");
        brief.Should().Contain("The build failed.").And.NotContain("not shown here");

        // The same with an answer of the person's in place of findings.
        var answered = C.StepFor(C.Initial(PartJson(s with { LastNotes = Long("five", 700), LastNotesBy = Person }), isChild: true, "v2")).Brief;
        foreach (var name in new[] { "one", "two", "direction", "three", "four", "five", "request" }) answered.Should().Contain($"{name}-start").And.Contain($"{name}-end");
    }

    [TestCase("tamma:feature", "fanout:2")]
    [TestCase("tamma:docs", "fanout:2")]
    public void A_part_whose_instructions_leave_no_room_has_the_request_whole_all_the_same(params string[] labels)
    {
        var request = Long("request", 3_990);
        var s = I.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t", Summary = request, Labels = labels.ToList() }), false, protocolVersion: "v2") with { Stage = I.Implement };
        var child = JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)![0];
        I.ParseIssue(child.IssueJson).Summary.Should().NotContain("request-start wo", "it is there once, and not cut off");
        var brief = child.WorkflowId == C.WorkflowId ? C.StepFor(C.Initial(child.IssueJson, true, "v2")).Brief : I.StepFor(I.Initial(child.IssueJson, true, protocolVersion: "v2")).Brief;
        brief.Should().Contain(request);
    }

    [Test]
    public void A_debugging_part_gets_the_persons_answer_as_theirs_and_whole()
    {
        var words = Long("cause");
        var s = Coding(C.Debug) with { DebugAvailable = true, LastNotes = words, LastNotesBy = Person, FailureNotes = string.Concat(Enumerable.Repeat("2 tests fail. ", 140)) };
        var child = I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(s)!, DesktopStepMailbox.Json)![0].IssueJson);
        child.PersonSaid.Should().Equal(words);
        child.Summary.Should().NotContain("cause-start").And.Contain("2 tests fail.");
    }

    /// <summary>What a step or Tamma noted since does not push out what the person wrote.</summary>
    [Test]
    public void Debugging_gets_everything_the_person_wrote_the_direction_and_the_present_answer_included()
    {
        var said = Said("Keep the old export.", "Use the shared parser.");
        var s = Coding(C.Debug) with { DebugAvailable = true, Said = said, LastNotes = "2 tests fail.", LastNotesBy = null, FailureNotes = "2 tests fail." };
        s = s with { IssueJson = BrainCellWire.Serialize(new IssueContext { Title = "t", Summary = "Export orders.", PersonSaid = new() { "Said before this part." } }) };
        List<string>? Given(DesktopCodingState state)
            => I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(state)!, DesktopStepMailbox.Json)![0].IssueJson).PersonSaid;

        Given(s).Should().Equal("Said before this part.", "Keep the old export.", "Use the shared parser.");
        // In place and as they wrote it, or added when it is not kept yet.
        Given(s with { LastNotes = "Use the\nshared parser.", LastNotesBy = Person }).Should().Equal("Said before this part.", "Keep the old export.", "Use the\nshared parser.");
        Given(s with { LastNotes = "It is the cache.", LastNotesBy = Person }).Should().Equal("Said before this part.", "Keep the old export.", "Use the shared parser.", "It is the cache.");
        // Nobody else's words, and none of Tamma's.
        Given(s with { LoopDirection = "Stay with one table.", LoopDirectionBy = Person }).Should().HaveCount(4).And.Contain("Stay with one table.");
        Given(s with { LoopDirection = "Stay with one table.", LoopDirectionBy = DesktopLoopSettle.ByOrchestrator }).Should().HaveCount(3);
        Given(s with { LoopDirection = DesktopLoopSettle.DirectionIsLocal, LoopDirectionBy = Person }).Should().HaveCount(3);
        Given(s with { Said = DesktopAuthors.Add(said, "answer at green", DesktopLoopSettle.ByOrchestrator, "Not the person.") }).Should().HaveCount(3);
        Given(Coding(C.Debug) with { DebugAvailable = true }).Should().BeNull();

        // And the debugging that starts with it shows them.
        var child = I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(s)!, DesktopStepMailbox.Json)![0].IssueJson);
        DesktopDebugPolicy.StepFor(DesktopDebugPolicy.Initial(personSaid: child.PersonSaid) with { Stage = DesktopDebugPolicy.Hypothesize }).Brief
            .Should().Contain("Said before this part.").And.Contain("Keep the old export.").And.Contain("Use the shared parser.");
    }

    [Test]
    public void When_early_answers_had_to_go_the_first_entry_says_so()
    {
        const string gone = "[earlier answers are no longer kept here]";
        var said = Said(Enumerable.Range(0, 32).Select(i => $"Answer {i:00}.").ToArray());
        said.Select(w => w.Text).Should().NotContain(gone).And.Contain("Answer 00.");
        for (var i = 32; i < 40; i++)
        {
            said = i % 2 == 0 ? DesktopAuthors.Add(said, "answer at verify", Person, $"Answer {i:00}.") : DesktopAuthors.Add(said, "answer at verify", Person);
            said.Should().HaveCount(32);
            said.Count(w => w.Text == gone).Should().Be(1);
            said[0].Text.Should().Be(gone);
        }
        var others = Enumerable.Range(0, 40).Aggregate((IReadOnlyList<SaidAtWait>)Array.Empty<SaidAtWait>(), (all, i) => DesktopAuthors.Add(all, "answer at verify", DesktopLoopSettle.ByOrchestrator, $"Answer {i:00}."));
        others.Should().HaveCount(32).And.NotContain(w => w.Text == gone);
    }

    [Test]
    public void A_shortened_title_says_so()
    {
        var title = string.Concat(Enumerable.Repeat("word ", 60)).Trim();
        var issue = new IssueContext { Title = title, Summary = new string('x', 4_100), Labels = new() { "tamma:docs", "fanout:2" } };
        DesktopRequest.Section(issue).Should().Contain("…**").And.Contain("more characters are not shown here]");
        DesktopRequest.Section(new IssueContext { Title = "Add CSV export", Summary = "All." }).Should().Be("**Add CSV export**\n\nAll.\n\n");

        string Part(string label) => I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(
            I.Initial(BrainCellWire.Serialize(new IssueContext { Title = title, Summary = "s", Labels = new() { label, "fanout:2" } }), false, protocolVersion: "v2") with { Stage = I.Implement })!, DesktopStepMailbox.Json)![0].IssueJson).Title;
        foreach (var cut in new[]
                 {
                     Part("tamma:docs"), Part("tamma:feature"),
                     I.ParseIssue(JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(Coding(C.Debug) with { DebugAvailable = true, IssueJson = BrainCellWire.Serialize(issue) })!, DesktopStepMailbox.Json)![0].IssueJson).Title,
                 })
            (cut.Length <= 256 && cut.EndsWith('…')).Should().BeTrue(cut);

        var plan = I.Initial(BrainCellWire.Serialize(new IssueContext { Title = title, Summary = "s", Labels = new() { "plan-approval" } }), false, protocolVersion: "v2") with { Stage = I.Plan };
        I.Advance(plan, W.OutcomeSucceeded, """{"status":"succeeded"}""").PendingWait!.Question.Should().MatchRegex("^Approve the plan for 'word .*…'\\?$");
    }

    // ── assumptions ─────────────────────────────────────────────────────

    [TestCase(true)]
    [TestCase(false)]
    public void More_assumptions_than_a_list_holds_are_said_to_be_missing(bool lastOneKeeps)
    {
        var many = Enumerable.Range(0, 20).Select(i => new Assumption { Description = $"assumed {i:00}", KeepsExisting = i < 19 || lastOneKeeps }).ToList();
        var list = A.Merge(null, many);
        list.Should().HaveCount(A.MaxCount);
        list.Should().ContainSingle(a => a.Description.Contains("not listed"));
        A.Section(list).Should().Contain("not listed");

        // One more round keeps one such entry, and an entry that may change something is never behind one that says nothing does.
        var more = A.Merge(list, Enumerable.Range(20, 5).Select(i => new Assumption { Description = $"assumed {i:00}", KeepsExisting = false }).ToList());
        more.Should().HaveCount(A.MaxCount).And.ContainSingle(a => a.Description.Contains("not listed"));
        for (var i = 20; i < 25; i++) more.Should().Contain(a => a.Description == $"assumed {i:00}");
        var changing = A.Merge(null, Enumerable.Range(0, 20).Select(i => new Assumption { Description = $"changes {i:00}", KeepsExisting = false }).ToList());
        changing.Single(a => a.Description.Contains("not listed")).KeepsExisting.Should().BeFalse();
        A.Merge(changing, new[] { new Assumption { Description = "one that keeps", KeepsExisting = true } }).Single(a => a.Description.Contains("not listed")).KeepsExisting.Should().BeFalse();
    }
}
