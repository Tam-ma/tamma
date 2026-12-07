using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Acceptance;

namespace Tamma.Core.Tests.Acceptance;

/// <summary>
/// Port of tamma-desktop #574 (round 5): a quoted string the person asks the program to show
/// needs runtime evidence. The runner changes the literal and a passing test must fail. This
/// side picks the strings (from the request, never from the source) and turns a string the
/// runner did not prove into a gap.
/// </summary>
[TestFixture]
public class ExactStringsTests
{
    [TestCase("The page must show “No rooms free on 25 October. Try another day.” when the day is full.",
        "No rooms free on 25 October. Try another day.")]
    [TestCase("Return exactly `{\"ok\":true}` from the health check.", "{\"ok\":true}")]
    [TestCase("The converter prints \"€50.00 → $54.25\" for 50 euros.", "€50.00 → $54.25")]
    [TestCase("Format prices like this:\n\n`€50.00 → $54.25`", "€50.00 → $54.25")]
    [TestCase("Write \"Saved.\" to the status bar.", "Saved.")]
    [TestCase("The error message is \"Room not found\".", "Room not found")]
    public void AStringTheProgramIsAskedToShow_IsGated(string text, string expected)
        => ExactStrings.ToShow(text).Should().Equal(expected);

    [TestCase("Add `PATCH /rooms/{id}` and make the page show the rate.")]
    [TestCase("Don't show \"Error 500\" to the user.")]
    [TestCase("The page must never display \"undefined\".")]
    [TestCase("Use `npm run test` as the check.")]
    [TestCase("Ask: \"this one\" or \"this and following\".")]
    public void AStringNotAskedToBeShown_IsNotGated(string text)
        => ExactStrings.ToShow(text).Should().BeEmpty();

    [Test]
    public void OnlyTheStringInTheShowingClause_IsGated()
        => ExactStrings.ToShow("The old page said `Booked`, now it must show `Moved to 10:00`.")
            .Should().Equal("Moved to 10:00");

    [Test]
    public void TheStrings_AreNumberedPerCheckListEntry_AndTooLongOnesAreLeftOut()
    {
        var list = new List<(string Id, string Text)>
        {
            ("AC-1", "The page shows \"Moved.\" after a move."),
            ("ASK-2", "Show \"A\" and also print \"B: 2\"."),
            ("ASK-3", "Print \"" + new string('x', 201) + "\"."),
        };
        ExactStrings.FromCheckList(list).Should().Equal(
            new ExactString("AC-1.1", "AC-1", "Moved."),
            new ExactString("ASK-2.1", "ASK-2", "A"),
            new ExactString("ASK-2.2", "ASK-2", "B: 2"));
    }

    [Test]
    public void AnAskedItemsString_IsReadAsThePersonWroteIt_NotInsideTheVerifiersFraming()
    {
        const string criteria = """{"criteria":[{"id":"AC-1","form":"checklist","statement":"A booking can be moved.","verifiable":true}]}""";
        var workItem = JsonSerializer.Serialize(new { title = "Move", body = "- After a move the page must show \"Moved to 10:00\"." });

        // The verifier's line wraps the item in quotes of its own, which hide the string.
        ExactStrings.FromCheckList(FinalAcceptance.CheckList(criteria, workItem, null)).Should().BeEmpty();
        ExactStrings.FromCheckList(FinalAcceptance.CheckListAsWritten(criteria, workItem, null))
            .Should().Equal(new ExactString("ASK-1.1", "ASK-1", "Moved to 10:00"));
    }

    [Test]
    public void AQuoteWrappedOntoTwoLines_IsOneLine()
        => ExactStrings.FromCheckList(new[] { ("AC-1", "The page shows \"Moved to\n  10:00\" after a move.") })
            .Should().Equal(new ExactString("AC-1.1", "AC-1", "Moved to 10:00"));

    [Test]
    public void AtMostFiftyStrings_AreSent_AndOnlyFromEntriesTheResultCanName()
    {
        var list = Enumerable.Range(1, 60).Select(i => ($"AC-{i}", $"Show \"S{i}\".")).Prepend(("odd id", "Show \"X\".")).ToList();
        var strings = ExactStrings.FromCheckList(list);
        strings.Should().HaveCount(ExactStrings.MaxStrings);
        strings[0].Id.Should().Be("AC-1.1");
    }

    [Test]
    public void ThePlan_CarriesTheStrings_ForTheRunner()
    {
        var plan = ExactStrings.PlanWith("""{"baseBranch":"main","model":"m"}""",
            new[] { new ExactString("ASK-2.1", "ASK-2", "Moved.") });
        using var doc = JsonDocument.Parse(plan);
        doc.RootElement.GetProperty("baseBranch").GetString().Should().Be("main");
        var s = doc.RootElement.GetProperty("exactStrings")[0];
        (s.GetProperty("id").GetString(), s.GetProperty("text").GetString()).Should().Be(("ASK-2.1", "Moved."));
        ExactStrings.PlanWith("""{"a":1}""", Array.Empty<ExactString>()).Should().Be("""{"a":1}""");
    }

    private static readonly ExactString Moved = new("ASK-2.1", "ASK-2", "Moved.");

    [Test]
    public void AStringTheRunnerProved_LeavesTheVerifiersResult()
    {
        var results = new[] { new CriterionResult("ASK-2", FinalAcceptance.Met, "tested") };
        ExactStrings.Apply(results, new[] { Moved }, """[{"id":"ASK-2.1","outcome":"proven"}]""")
            .Should().Equal(results);
    }

    [TestCase("""[{"id":"ASK-2.1","outcome":"not_proven"}]""", "a test that passes")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"no_literal"}]""", "not written literally")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"baseline_failing"}]""", "failed before")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"not_measured"}]""", "could not be run")]
    [TestCase("[]", "did not report")]
    [TestCase(null, "did not report")]
    public void AStringTheRunnerDidNotProve_IsAGap_EvenWhenTheVerifierSaidMet(string? check, string why)
    {
        var results = new[] { new CriterionResult("ASK-2", FinalAcceptance.Met, "tested"), new CriterionResult("AC-1", FinalAcceptance.Met, "ok") };
        var applied = ExactStrings.Apply(results, new[] { Moved }, check);
        applied[0].Status.Should().Be(FinalAcceptance.Unmet);
        applied[0].Evidence.Should().StartWith("Not shown exact: add an enabled test that asserts the produced output equals or contains ASK-2's \"Moved.\" written literally")
            .And.Contain(why);
        applied[1].Should().Be(results[1]);
    }
}
