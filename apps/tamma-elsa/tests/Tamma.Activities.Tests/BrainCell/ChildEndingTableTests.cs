using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Every way a child can end, with every receipt that can report it and every kind of route, played for the flow above it.
/// What has to come of a field is written down here by hand:
/// <list type="bullet">
///   <item>a question somebody has to answer, and a stop or a no of the person, never disappear;</item>
///   <item>a completed child whose receipt does not count never moves the run on or ends it well.</item>
/// </list>
/// Fields that do not exist: a child cancelled from outside, one that ran out of time and one that broke have no named outcome, and no choice of
/// the person ended them. A child that escalated or halted has nothing the client has to take, so its receipt changes nothing.
/// The coding run above its two flows is played in <see cref="DesktopCodingDisputeTests"/>.
/// </summary>
[TestFixture]
public class ChildEndingTableTests
{
    public enum Way { GoesOn, EndsWell, Asks, Stops }
    public enum Person { None, Answered, EndedIt }
    public enum Reported { Counts, RefusedByAWord, SentAsFailed }

    private const string Ask = """{"ask": {"choices": {"own_choice": {"goto": "own"} } } }""";

    /// <summary>A route of the child's result, and where it leads. The loops <c>used</c> and <c>spent</c> have no round left, <c>open</c> has one. A loop without
    /// an <c>else</c> takes the stage's <c>failed</c> route, which is also the only way from here to an undo.</summary>
    private static readonly (string Name, string Json, Way Way, string? Failed)[] Routes = new (string, string, Way, string?)[]
    {
        ("next", "\"next\"", Way.GoesOn, null),
        ("goto", """{"goto": "own"}""", Way.GoesOn, null),
        ("a loop with a round left", """{"goto": "own", "loop": "open", "else": "halt"}""", Way.GoesOn, null),
        ("a used-up loop that goes on", """{"goto": "fix", "loop": "used", "else": {"goto": "own"} }""", Way.GoesOn, null),
        ("a good end", """{"end": "over"}""", Way.EndsWell, null),
        ("complete", "\"complete\"", Way.EndsWell, null),
        ("a used-up loop that ends well", """{"goto": "fix", "loop": "used", "else": {"end": "over"} }""", Way.EndsWell, null),
        ("a question for the person", Ask, Way.Asks, null),
        ("a question the Orchestrator may answer", """{"ask": {"answers": "orchestrator", "choices": {"own_choice": {"goto": "own"} } } }""", Way.Asks, null),
        ("a used-up loop that asks", $$"""{"goto": "fix", "loop": "used", "else": {{Ask}} }""", Way.Asks, null),
        ("a used-up loop in a used-up loop that asks", $$"""{"goto": "fix", "loop": "used", "else": {"goto": "fix", "loop": "spent", "else": {{Ask}} } }""", Way.Asks, null),
        ("halt", "\"halt\"", Way.Stops, null),
        ("escalate", "\"escalate\"", Way.Stops, null),
        ("a bad end", """{"end": "bad"}""", Way.Stops, null),
        ("a used-up loop that halts", """{"goto": "fix", "loop": "used", "else": "halt"}""", Way.Stops, null),
        ("a used-up loop without another way", """{"goto": "fix", "loop": "used"}""", Way.Stops, null),
        ("a used-up loop that is undone", """{"goto": "fix", "loop": "used"}""", Way.Stops, """{"goto": "undo"}"""),
        ("a used-up loop whose failed route asks", """{"goto": "fix", "loop": "used"}""", Way.Asks, Ask),
        ("a used-up loop whose failed route goes on", """{"goto": "fix", "loop": "used"}""", Way.GoesOn, """{"goto": "own"}"""),
    };

    private static IEnumerable<string> RouteNames => Routes.Select(r => r.Name);

    /// <summary>The route of a child that did not finish, which is also the one of a finished child nobody could take.</summary>
    private static readonly string[] Fallbacks =
    {
        """{"goto": "fallback"}""", """{"ask": {"answers": "orchestrator", "choices": {"fallback_choice": {"goto": "fallback"} } } }""", "\"halt\"",
    };

    private const string Top = """ "outcomes": {"over": "complete", "bad": "escalate"}, "loops": {"open": {"max": 1}, "used": {"max": 1}, "spent": {"max": 1} } """;

    private static string[] After => new[]
    {
        S("own", """ "routes": {"failed": {"goto": "undo"} } """), S("fallback"), S("fix"), S("undo", """ "only_on_fail": true """),
    };

    /// <summary>The checker wants a way to every stage. The one to <c>own</c> is never taken here.</summary>
    private static string Rest(string? failed) => """, "depth_limit": {"goto": "own"}""" + (failed is null ? "" : $", \"failed\": {failed}");

    private static CatalogFlowState At(string route, string fallback, string? failed)
    {
        var s = CatalogFlowPolicy.Initial("sample", Flow(Top, After.Prepend(SampleSubFlows.Sub("work", "sample-child", $$"""
            "routes": {"named": {{route}}, "stopped_by_person": {{route}}, "completed": {{route}}, "escalated": {{fallback}}, "halted": "halt"{{Rest(failed)}} }
            """)).ToArray()));
        return Stored(s with { LoopCounts = new() { ["used"] = 1, ["spent"] = 1 } });
    }

    private static CatalogFlowState Stored(CatalogFlowState s) => CatalogFlowPolicy.Deserialize(CatalogFlowPolicy.Serialize(s));

    /// <summary>As the bridge does it: a success with a word that refuses it reaches this as a failed receipt.</summary>
    private static StepReceipt Receipt(Reported how) => new()
    {
        Status = how == Reported.Counts ? ReceiptStatus.Succeeded : ReceiptStatus.Failed, Notes = how == Reported.RefusedByAWord ? "step.failed" : null,
    };

    private static CatalogFlowState Join(CatalogFlowState s, DesktopChildResult child, Reported how)
    {
        var receipt = CatalogFlowPolicy.ChildReceiptJson(Receipt(how), child);
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForFanIn(receipt, new[] { child }, new[] { child.InstanceId }), receipt));
    }

    private static bool AsksWith(CatalogFlowState s, string choice) => s.PendingAsk?.Choices?.ContainsKey(choice) == true;

    private static bool Went(CatalogFlowState s, Way way) => way switch
    {
        Way.GoesOn => !s.IsTerminal && s.PendingAsk is null && s.CurrentStageId == "own" && s.FailedStageId is null,
        Way.EndsWell => s.IsTerminal && s.TerminalKind == DesktopDirectiveKinds.Complete,
        Way.Asks => !s.IsTerminal && AsksWith(s, "own_choice"),
        _ => s.IsTerminal ? s.TerminalKind != DesktopDirectiveKinds.Complete : s is { CurrentStageId: "undo", FailedStageId: "work" },
    };

    private static string Where(CatalogFlowState s)
        => s.IsTerminal ? $"ended {s.TerminalKind} {s.ReasonCode}" : $"at {s.CurrentStageId}, asks {string.Join(",", s.PendingAsk?.Choices?.Keys.ToArray() ?? Array.Empty<string>())}";

    [Test]
    public void A_completed_child([ValueSource(nameof(RouteNames))] string route, [Values("named", "stopped_by_person", null)] string? named)
    {
        var (_, json, way, failed) = Routes.Single(r => r.Name == route);
        var wrong = new List<string>();
        foreach (var person in Enum.GetValues<Person>())
        foreach (var how in Enum.GetValues<Reported>())
        foreach (var fallback in Fallbacks)
        {
            var s = Join(At(json, fallback, failed), new DesktopChildResult("child", "completed", FlowOutcome: named,
                EndedByPerson: person == Person.EndedIt, AnsweredByPerson: person != Person.None), how);
            var theirStop = person == Person.EndedIt && (named == "stopped_by_person" || way == Way.Stops);
            var right = how == Reported.Counts || way == Way.Asks || theirStop
                ? Went(s, way)
                // Nothing of its own way: not its next stage, not its end, not its question.
                : fallback.Contains("fallback_choice")
                    ? AsksWith(s, "fallback_choice") && s.PendingAsk!.Orchestrator == (person == Person.None)
                    : fallback.Contains("halt") ? s.IsTerminal && s.TerminalKind == DesktopDirectiveKinds.Halt
                    : !s.IsTerminal && s.CurrentStageId == "fallback";
            if (!right) wrong.Add($"{person}, {how}, else {fallback}: {Where(s)}");
        }
        wrong.Should().BeEmpty();
    }

    /// <summary>Its named outcome is no good result, and nothing the client has to take: the receipt changes nothing.</summary>
    [Test]
    public void A_child_that_escalated_with_a_named_outcome([ValueSource(nameof(RouteNames))] string route)
    {
        var (_, json, way, failed) = Routes.Single(r => r.Name == route);
        foreach (var person in Enum.GetValues<Person>())
        foreach (var how in Enum.GetValues<Reported>())
            Went(Join(At(json, "\"halt\"", failed), new DesktopChildResult("child", "escalated", FlowOutcome: "named",
                EndedByPerson: person == Person.EndedIt, AnsweredByPerson: person != Person.None), how), way).Should().BeTrue($"{person}, {how}");
    }

    [Test]
    public void A_child_that_did_not_finish([Values] Reported how)
    {
        const string goes = "\"next\"";
        foreach (var fallback in Fallbacks)
        {
            var gaveUp = Join(At(goes, fallback, null), new DesktopChildResult("child", "escalated"), how);
            (gaveUp.CurrentStageId == "own").Should().BeFalse();
            Went(gaveUp, Way.EndsWell).Should().BeFalse();
            foreach (var stopped in new[] { true, false })
            {
                var halted = Join(At(goes, fallback, null), new DesktopChildResult("child", "halted", Stopped: stopped), how);
                (halted.TerminalKind, halted.ReasonCode).Should().Be((DesktopDirectiveKinds.Halt, stopped ? "cancelled" : CatalogFlowPolicy.ReasonHalted));
            }
        }
    }

    /// <summary>A push, a pull request or a merge below was refused, or its undo failed. That comes before every route.</summary>
    [Test]
    public void A_child_with_a_refused_delivery([ValueSource(nameof(RouteNames))] string route)
    {
        var (_, json, _, failed) = Routes.Single(r => r.Name == route);
        foreach (var refusal in new[] { CatalogFlowPolicy.ReasonDeclined, CatalogFlowPolicy.ReasonUndoFailed })
        foreach (var outcome in new[] { "completed", "escalated", "halted" })
        foreach (var how in Enum.GetValues<Reported>())
            Join(At(json, Fallbacks[0], failed), new DesktopChildResult("child", outcome, FlowOutcome: outcome == "halted" ? null : "named", Refusal: refusal), how)
                .TerminalKind.Should().Be(DesktopDirectiveKinds.NotDelivered, $"{refusal}, {outcome}, {how}");
    }

    /// <summary>
    /// A child per target, all completed. The outcomes of the parts have no route, only the stage's one result does. A receipt that is sent as
    /// failed needs a part that failed, so only a refusing word is left.
    /// </summary>
    [Test]
    public void Completed_children_of_every_target([ValueSource(nameof(RouteNames))] string route)
    {
        var (_, json, way, failed) = Routes.Single(r => r.Name == route);
        var wrong = new List<string>();
        foreach (var person in Enum.GetValues<Person>())
        foreach (var counts in new[] { true, false })
        foreach (var fallback in Fallbacks)
        {
            var s = CatalogFlowPolicy.Initial("sample", Flow(Top, After.Prepend(SampleSubFlows.Sub("work", "sample-child", $$"""
                "for_each": {"from_stage": "list", "max": 2, "mode": "parallel"}, "routes": {"completed": {{json}}, "escalated": {{fallback}}, "halted": "halt"{{Rest(failed)}} }
                """)).Prepend(S("list")).ToArray()));
            s = CatalogFlowPolicy.Advance(s, "Succeeded", CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 }));
            s = Stored(s with { LoopCounts = new() { ["used"] = 1, ["spent"] = 1 } });
            s.CurrentStageId.Should().Be("work");
            var ids = new[] { "a", "b" };
            var children = ids.Select((_, i) => new DesktopChildRequest("sample-child", "developer", "{}", Target: i)).ToList();
            var results = ids.Select(id => new DesktopChildResult(id, "completed", FlowOutcome: "named", EndedByPerson: person == Person.EndedIt, AnsweredByPerson: person == Person.EndedIt || (person == Person.Answered && id == "b"))).ToList();
            var sent = new StepReceipt
            {
                Status = counts ? ReceiptStatus.Succeeded : ReceiptStatus.Failed,
                Items = ids.Select((_, i) => new StepReceiptItem { Id = $"target-{i}", Status = "succeeded" }).ToList(),
            };
            var receipt = CatalogFlowPolicy.ChildrenReceiptJson(sent, children, ids, results, counts);
            s = Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForFanIn(receipt, results, ids), receipt));
            var right = counts || way == Way.Asks || (person == Person.EndedIt && way == Way.Stops)
                ? Went(s, way)
                : fallback.Contains("fallback_choice") ? AsksWith(s, "fallback_choice") && s.PendingAsk!.Orchestrator == (person == Person.None)
                    : fallback.Contains("halt") ? s.IsTerminal && s.TerminalKind == DesktopDirectiveKinds.Halt
                    : !s.IsTerminal && s.CurrentStageId == "fallback";
            if (!right) wrong.Add($"{person}, counts {counts}, else {fallback}: {Where(s)}");
        }
        wrong.Should().BeEmpty();
    }

    /// <summary>The other part has not started yet, or its flow was not ended by the person's choice: the stage as a whole did not complete, or was not stopped by the person.</summary>
    [TestCase(false, "\"halt\"")]
    [TestCase(false, Ask)]
    [TestCase(true, "\"halt\"")]
    public void A_round_that_is_not_the_whole_stage_does_not_hold(bool last, string route)
    {
        var s = CatalogFlowPolicy.Initial("sample", Flow(Top, After.Prepend(SampleSubFlows.Sub("work", "sample-child", $$"""
            "for_each": {"from_stage": "list", "max": 2, "mode": "sequential"}, "routes": {"completed": {{route}}, "escalated": {"goto": "fallback"}, "halted": "halt"{{Rest(null)}} }
            """)).Prepend(S("list")).ToArray()));
        s = Stored(CatalogFlowPolicy.Advance(s, "Succeeded", CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 })));
        if (last) s = Part(s, 0, Person.None, counts: true);
        s = Part(s, last ? 1 : 0, Person.EndedIt, counts: false);
        (s.IsTerminal, s.PendingAsk, s.CurrentStageId).Should().Be((false, null, "fallback"));

        static CatalogFlowState Part(CatalogFlowState s, int target, Person person, bool counts)
        {
            s.CurrentStageId.Should().Be("work");
            var result = new[] { new DesktopChildResult("a", "completed", EndedByPerson: person == Person.EndedIt, AnsweredByPerson: person != Person.None) };
            var receipt = CatalogFlowPolicy.ChildrenReceiptJson(
                new StepReceipt { Status = counts ? ReceiptStatus.Succeeded : ReceiptStatus.Failed, Items = new() { new StepReceiptItem { Id = $"target-{target}", Status = "succeeded" } } },
                new[] { new DesktopChildRequest("sample-child", "developer", "{}", Target: target) }, new[] { "a" }, result, counts);
            return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForFanIn(receipt, result, new[] { "a" }), receipt));
        }
    }

    /// <summary>The result goes on, and only the next stage asks. That is no question of the child's, so the result is not used.</summary>
    [Test]
    public void A_question_of_the_next_stage_is_not_one_of_the_child([Values] bool counts)
    {
        var s = CatalogFlowPolicy.Initial("sample", Flow(""" "hashes": ["plan"] """, S("draft", """ "hash": {"lock": "plan"} """),
            SampleSubFlows.Sub("work", "sample-child", """ "routes": {"completed": "next", "escalated": {"goto": "fallback"}, "halted": "halt"} """),
            S("own", """ "hash": {"match": "plan"}, "routes": {"hash_changed": {"ask": {"choices": {"on": {"goto": "fallback"} } } } } """), S("fallback")));
        // Nothing is locked, so the stage after the child asks before it starts.
        s = Join(Stored(s with { StageIndex = 1 }), new DesktopChildResult("child", "completed"), counts ? Reported.Counts : Reported.SentAsFailed);
        (s.CurrentStageId, s.PendingAsk is not null).Should().Be(counts ? ("own", true) : ("fallback", false));
    }

    /// <summary>The stages at the end still run, and the run then stops as the person chose.</summary>
    [Test]
    public void A_persons_stop_holds_with_a_stage_at_the_end([Values] Reported how, [Values(Person.Answered, Person.EndedIt)] Person person)
    {
        var s = CatalogFlowPolicy.Initial("sample", Flow("", SampleSubFlows.Sub("work", "sample-child",
            """ "routes": {"completed": "halt", "escalated": {"goto": "fallback"}, "halted": "halt"} """), S("fallback"), S("tidy", """ "finally": true """)));
        s = Join(s, new DesktopChildResult("child", "completed", EndedByPerson: person == Person.EndedIt, AnsweredByPerson: true), how);
        if (how != Reported.Counts && person == Person.Answered) { s.CurrentStageId.Should().Be("fallback"); return; }
        s.CurrentStageId.Should().Be("tidy");
        s = CatalogFlowPolicy.Advance(s, "Succeeded", CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }));
        s.TerminalKind.Should().Be(DesktopDirectiveKinds.Halt);
    }
}
