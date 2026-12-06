using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Acceptance;

namespace Tamma.Core.Tests.Acceptance;

/// <summary>
/// Final acceptance checks what the person asked for, item by item, not only the criteria
/// triage wrote. The request below is the roombook issue from the Tamma Desktop v0.1.46
/// benchmark, word for word: the requirements there dropped "another room", and a completion
/// check that read only the criteria passed the run. The same can happen here when triage's
/// acceptance criteria leave a goal of the issue out.
/// </summary>
[TestFixture]
public class AskedItemsTests
{
    private const string Request = "# Move a booking instead of cancelling and re-booking\n\n## Context\nRoombook can book, repeat and cancel, but it cannot move a meeting. People cancel and book again, and somebody else often takes the slot in between. Recurring meetings are worse: they rebuild the whole series. Everyone who subscribes to a room's calendar feed (.ics) then sees the meeting vanish and a new one appear, and loses the reminders and notes they had on it. Separately, the ops team reported two bugs with the London room, our 24-hour night desk.\n\n## Goals\n- Move a booking from the page to another time, another day or another room. That includes recurring meetings.\n- A moved meeting keeps its length.\n- The new time is entered in the new room's local time, like everything else in Roombook.\n\n## Bugs reported\n1. **Night of 25 October (the clocks went back in London).** The ops team books the London room by the API, in UTC. Their 00:30–01:30 UTC booking was accepted, and so was another team's 01:00–01:30 UTC booking: two teams were in the room at once. The same night, a booking for 01:00–02:00 UTC was refused as \"already booked\", although the room was empty then.\n2. **London room, end of the day.** The last half hour (23:30–00:00) can never be booked: the page says \"a booking must not span two days\". The ops team's weekly 23:00–00:00 handover can't be booked as a series either.\n\n## Constraints\n- Everything that works today keeps working: no double booking, crash safety, room-local times, the strict RFC 5545 feed, old data files.\n- A moved meeting is the same meeting in people's calendars. Their calendar must update it in place, not show it twice or drop it and add a new one.\n- A moved meeting that belongs to a series is still part of that series. \"Cancel the whole series\" cancels it too.\n- Moving must never double-book, and must never lose the original meeting. That holds when somebody books the new slot at the same moment, and when the server crashes right after a move was confirmed.\n- Follow CONTRIBUTING.md (labels and data-testid for new controls, tests, no packages).\n\n## Acceptance criteria\n- From the page I can pick a booking and move it to a free time, day or room. The page then shows it at its new place and says so.\n- A move that can't be done changes nothing, and the page says why.\n- The room feeds show the moved meeting at its new time. After a room change it is in the new room's feed and gone from the old one's.\n- Both reported bugs are fixed, with tests that would have caught them.\n- At least 5 new node:test tests.\n\n## Open questions\n- When I move one meeting of a recurring series, what happens to the others?\n- If some of the new times are taken or outside opening hours, what should happen?";

    /// <summary>The person's answer to the clarifying questions, as they sent it.</summary>
    private const string FollowUp = "For a recurring meeting, ask: \"this one\" or \"this and following\". \"This and following\" shifts every later meeting by the same amount, the same number of days and the same new local start time, and they all stay in the one series. If any new time is taken or outside opening hours, refuse the whole move, say which dates, and leave everything as it was. Yes, use npm run test and npm run lint as the checks.";

    /// <summary>The criteria triage wrote from the clarified requirement: the room move is gone.</summary>
    private const string CriteriaWithoutRoom = """
        {"issueId":"o/roombook#7","criteria":[
          {"id":"AC-1","form":"checklist","statement":"A booking can be moved to another time or day in the same room.","verifiable":true},
          {"id":"AC-2","form":"checklist","statement":"Both reported London bugs are fixed, with tests.","verifiable":true}
        ]}
        """;

    private static string WorkItem(string? body = Request)
        => JsonSerializer.Serialize(new { title = "Move a booking instead of cancelling and re-booking", body });

    private static string Answers(params string[] bodies)
        => string.Join("\n\n", bodies.Select(b => $"Answer posted on the issue by @person:\n\n{b}"));

    private static string Comments(params (string Id, string Status)[] results)
        => JsonSerializer.Serialize(results.Select(r => new { file = r.Id, line = "", severity = r.Status, comment = "evidence" }));

    [Test]
    public void AGoalTheCriteriaDropped_IsStillChecked_AndItsGapBlocksAcceptance()
    {
        var checkList = FinalAcceptance.CheckList(CriteriaWithoutRoom, WorkItem(), Answers(FollowUp));
        var room = checkList.Single(c => c.Text.Contains("another room", StringComparison.Ordinal));
        room.Id.Should().StartWith("ASK-");

        // The verifier met both criteria and said the room move is not built.
        var results = FinalAcceptance.ReadVerification(checkList,
            Comments(checkList.Select(c => (c.Id, c.Id == room.Id ? FinalAcceptance.Unmet : FinalAcceptance.Met)).ToArray()));
        var po = new ProductOwnerDecision(FinalAcceptance.Accept, Array.Empty<AcceptanceGap>(), "Looks done.");

        var outcome = FinalAcceptance.Decide(results, po, canRevise: true);

        outcome.Decision.Should().Be(FinalAcceptance.Gaps, "the issue asked for a move to another room and it was not built");
        outcome.Gaps.Select(g => g.CriterionId).Should().Equal(room.Id);
    }

    [Test]
    public void TheCheckList_KeepsTheCriteriaFirst_ThenTheAskedItemsInTheOrderThePersonWroteThem()
    {
        var checkList = FinalAcceptance.CheckList(CriteriaWithoutRoom, WorkItem(), Answers(FollowUp));
        checkList.Take(2).Select(c => c.Id).Should().Equal("AC-1", "AC-2");
        checkList.Skip(2).Select(c => c.Id).Should().Equal(
            Enumerable.Range(1, checkList.Count - 2).Select(i => $"ASK-{i}"));
    }

    [Test]
    public void AMessageWithLists_GivesItsListItems_WithoutQuestionsOrContext()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(WorkItem(), null));
        var quotes = items.Select(i => i.Quote).ToList();

        quotes.Should().Contain("Move a booking from the page to another time, another day or another room. That includes recurring meetings.");
        quotes.Should().Contain(q => q.StartsWith("**Night of 25 October", StringComparison.Ordinal));
        quotes.Should().Contain("At least 5 new node:test tests.");
        quotes.Should().NotContain(q => q.EndsWith('?'), "questions are not asks");
        quotes.Should().NotContain(q => q.StartsWith("Roombook can book", StringComparison.Ordinal),
            "a message with lists gives its list items, not its context paragraph");
        items.Should().OnlyContain(i => i.Kind == AskedSourceKind.Issue);
        items.Should().HaveCount(15);
    }

    [Test]
    public void AnAnswer_GivesItsSentences_AndDeferralsAreNotItems()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(WorkItem(), Answers(FollowUp, "I don't know, use your best judgment.")));
        var answers = items.Where(i => i.Kind == AskedSourceKind.Answer).Select(i => i.Quote).ToList();

        answers.Should().Contain("If any new time is taken or outside opening hours, refuse the whole move, say which dates, and leave everything as it was.");
        answers.Should().Contain("Yes, use npm run test and npm run lint as the checks.");
        answers.Should().NotContain(a => a.Contains("best judgment", StringComparison.Ordinal));
        answers.Should().NotContain(a => a.StartsWith("Answer posted", StringComparison.Ordinal));
    }

    [Test]
    public void TheSameWords_GiveTheSameItemsWithTheSameIds()
    {
        var a = AskedItems.Build(AskedItems.FromIssue(WorkItem(), Answers(FollowUp)));
        var b = AskedItems.Build(AskedItems.FromIssue(WorkItem(), Answers(FollowUp)));
        a.Should().Equal(b);
    }

    [Test]
    public void AnItemSaidTwice_IsOneItem()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(
            WorkItem("- Add a PATCH endpoint.\n- add a patch endpoint"), null));
        items.Should().ContainSingle();
    }

    [Test]
    public void CodeBlocksAndTaskBoxes_AreReadAsThePersonMeantThem()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(
            WorkItem("- [ ] Export the report as CSV\n- [x] Keep the PDF export\n\n```yaml\n- not: an item\n```"), null));
        items.Select(i => i.Quote).Should().Equal("Export the report as CSV", "Keep the PDF export");
    }

    [Test]
    public void AWorkItemWithNoBody_AsksForItsTitle()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(WorkItem(body: null), null));
        items.Select(i => i.Quote).Should().Equal("Move a booking instead of cancelling and re-booking");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    public void NoReadableWorkItem_GivesNoIssueItems(string? workItemJson)
        => AskedItems.FromIssue(workItemJson, null).Should().BeEmpty();

    [Test]
    public void AnswersWithoutTheHeader_AreOneAnswer()
    {
        var sources = AskedItems.FromIssue(null, "Also fix the CSV encoding.");
        sources.Should().ContainSingle().Which.Kind.Should().Be(AskedSourceKind.Answer);
    }

    [Test]
    public void NoAskedItems_LeavesTheCriteriaAsTheyWere()
        => FinalAcceptance.CheckList(CriteriaWithoutRoom, null, null).Select(c => c.Id).Should().Equal("AC-1", "AC-2");

    [Test]
    public void NoCriteria_GivesAnEmptyCheckList_SoTheRunStillGoesToAPerson()
        => FinalAcceptance.CheckList("{}", WorkItem(), Answers(FollowUp)).Should().BeEmpty();

    // ── Review findings on #642 ───────────────────────────────────────────

    [Test]
    public void AnAnswerWithNoAuthor_IsSplitOnItsHeader_AndTheHeaderIsNoItem()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(null, "Answer posted on the issue:\n\nPATCH is in scope."));
        items.Select(i => i.Quote).Should().Equal("PATCH is in scope.");
    }

    [Test]
    public void ATemplatedBody_GivesOnlyThePersonsWords()
    {
        const string body = "<!-- Describe the bug -->\n**Environment**\n\n| col | col2 |\n|---|---|\n| a | b |\n\n![shot](https://example.com/a.png)\n\nhttps://example.com/docs\n\nPlease add PATCH support.";
        AskedItems.Build(AskedItems.FromIssue(WorkItem(body), null)).Select(i => i.Quote)
            .Should().Equal("Please add PATCH support.");
    }

    [Test]
    public void AMultiLineHtmlComment_IsSkipped()
        => AskedItems.Build(AskedItems.FromIssue(WorkItem("<!--\nThanks for filing.\nFill this in.\n-->\nAdd a CSV export."), null))
            .Select(i => i.Quote).Should().Equal("Add a CSV export.");

    [TestCase("* * *")]
    [TestCase("- - -")]
    public void AThematicBreak_IsNotAListThatHidesTheSentences(string rule)
    {
        var items = AskedItems.Build(AskedItems.FromIssue(WorkItem($"Add PATCH support to the API. It must be tested.\n\n{rule}"), null));
        items.Select(i => i.Quote).Should().Equal("Add PATCH support to the API.", "It must be tested.");
    }

    [Test]
    public void AListItemsContinuationLine_StaysWithIt()
        => AskedItems.Build(AskedItems.FromIssue(WorkItem("- Add export\n  that supports CSV and Excel.\n- Keep PDF."), null))
            .Select(i => i.Quote).Should().Equal("Add export that supports CSV and Excel.", "Keep PDF.");

    [Test]
    public void JsonAnswers_GiveTheirTextValues()
    {
        var items = AskedItems.Build(AskedItems.FromIssue(null, "{\"q1\":\"Support PATCH too.\",\"q2\":[\"Keep the CSV export.\"]}"));
        items.Select(i => i.Quote).Should().Equal("Support PATCH too.", "Keep the CSV export.");
    }

    [Test]
    public void AnAskedGap_CarriesThePersonsWords_SoTheFixRunKnowsWhatToBuild()
    {
        var checkList = FinalAcceptance.CheckList(CriteriaWithoutRoom, WorkItem(), null);
        var room = checkList.Single(c => c.Text.Contains("another room", StringComparison.Ordinal));
        var results = FinalAcceptance.ReadVerification(checkList,
            Comments(checkList.Select(c => (c.Id, c.Id == room.Id ? FinalAcceptance.Unmet : FinalAcceptance.Met)).ToArray()));

        var outcome = FinalAcceptance.Decide(results,
            new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), ""), canRevise: true, checkList);

        outcome.Gaps.Single().Missing.Should().Contain("another room");
    }
}
