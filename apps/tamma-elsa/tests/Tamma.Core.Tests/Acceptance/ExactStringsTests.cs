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

    // Port of tamma-desktop #627: gridcalc-sort v0.1.54 named `npm run calc` as the command that
    // shows a value, not as text the program shows. The gate asked for it written literally in
    // the change's code, which no correct change does, and the run looped on exact strings for
    // over two hours.
    [TestCase("The page and `npm run calc` must keep showing the same value for the same sheet.")]
    [TestCase("Reloading sometimes fixes it, and `npm run calc` on the exported file can show yet another number.")]
    [TestCase("`npm run calc` prints the sorted values.")]
    [TestCase("`gridcalc` displays 3 sheets.")]
    [TestCase("`npm run calc` is showing the wrong number.")]
    [TestCase("`npm run calc` prints the run time.")]
    [TestCase("`npm run calc` shows the load time.")]
    [TestCase("After a sort, `npm run calc` on the exported file prints the same values the page shows.")]
    [TestCase("One Undo puts the sheet back exactly as it was (formulas included); Redo sorts again; the sorted sheet survives a reload and `npm run calc` agrees with the page.")]
    public void AStringThatShowsSomethingElse_IsNotGated(string text)
        => ExactStrings.ToShow(text).Should().BeEmpty();

    [TestCase("`Saved` is shown under the button.", "Saved")]
    [TestCase("`Saved` shows when the sheet is stored.", "Saved")]
    [TestCase("`Saved: 3 rows` should display under the grid.", "Saved: 3 rows")]
    [TestCase("The label `Sort A→Z` gets displayed in the toolbar.", "Sort A→Z")]
    [TestCase("`Saved` shows every time the user saves.", "Saved")]
    [TestCase("`Saved` displays each time a sheet is stored.", "Saved")]
    [TestCase("`Saved` shows all the time.", "Saved")]
    [TestCase("The `Saved` message the user sees is shown in the footer.", "Saved")]
    [TestCase("The `Saved` label the toolbar has is displayed in bold.", "Saved")]
    public void AStringThatIsWhatIsShown_IsStillGated(string text, string expected)
        => ExactStrings.ToShow(text).Should().Equal(expected);

    // Review of the #627 port: a quoted string after the output word is what is shown, so the
    // command, route or cell before it is not.
    [TestCase("`npm run calc` prints \"42\".", "42")]
    [TestCase("`npm run calc` prints \"42\" to stdout.", "42")]
    [TestCase("`npm run calc` shows \"the same value\".", "the same value")]
    [TestCase("`GET /health` returns `{\"ok\":true}`.", "{\"ok\":true}")]
    [TestCase("Cell `A6` reads \"=SUM(A1:A4)\".", "=SUM(A1:A4)")]
    public void TheStringAfterTheOutputWord_IsTheOneShown(string text, string expected)
        => ExactStrings.ToShow(text).Should().Equal(expected);

    // "exactly" right after the string marks it, past a comma or a bracket.
    [TestCase("The cell must hold \"=SUM(A1:A4)\", verbatim.", "=SUM(A1:A4)")]
    [TestCase("The status must be \"Saved\", exactly.", "Saved")]
    [TestCase("The value must match \"OK\" (verbatim).", "OK")]
    public void ExactlyAfterTheString_PastPunctuation_MarksIt(string text, string expected)
        => ExactStrings.ToShow(text).Should().Equal(expected);

    [Test]
    public void TheGridcalcTicket_AsksForTheFormulaText_NotTheCommand()
    {
        const string ticket = "# GRID-112: Sort for lists, plus two bugs users reported\n\n## Bugs reported (symptoms from support)\n1. \"My totals sometimes show an old number, or 0, right after I change a value. Clicking around or reloading sometimes fixes it and sometimes doesn't, and `npm run calc` on the exported file can show yet another number.\" Seen most on sheets where people built the list bottom-up or put the total above the list.\n2. \"When I delete the last item of a list, the total under it turns into #CYCLE!. Deleting an item in the middle is fine.\" Same with deleting the last column of a range.\n\n## Constraints\n- Follow CONTRIBUTING.md and SPEC.md. No third-party packages, no build step, npm scripts unchanged.\n- The page and `npm run calc` must keep showing the same value for the same sheet.\n- One Undo puts the sheet back exactly as it was (formulas included); Redo sorts again; the sorted sheet survives a reload and `npm run calc` agrees with the page.\n";
        ExactStrings.ToShow(ticket).Should().NotContain("npm run calc");
        ExactStrings.ToShow("Given A1:A5 hold numbers and A7 holds \"=SUM(A1:A5)\", when the user deletes row 5, then the total formula (now in A6) reads \"=SUM(A1:A4)\", shows the sum of the remaining cells and does not show #CYCLE!.")
            .Should().Equal("=SUM(A1:A4)");
    }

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

    // ── Reuse: the mutation runs happen once (Desktop #574) ──

    [Test]
    public void TheStringsHash_IsTheRunnersHash()
        // printf '%s' 'Moved.' | shasum -a 256 — the runner hashes the same UTF-8 bytes.
        => ExactStrings.Sha256("Moved.").Should().Be("12206c35411a5e107b28d7644fbaa2b6fdff4c8c4f668acb8c63d9d20c91d163");

    private static readonly string Change = new('c', 64);

    private static string VerdictData(string outcome, string? sha = null, string files = "[{\"path\":\"src/a.js\",\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"}]",
        string change = "\"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc\"")
        => $$"""{"id":"ASK-2.1","outcome":"{{outcome}}","places":1,"capHit":true,"textSha256":"{{sha ?? ExactStrings.Sha256("Moved.")}}","changeSha256":{{change}},"files":{{files}},"reused":false}""";

    [TestCase("proven")]
    [TestCase("not_proven")]
    public void AVerdictAboutTheCode_CanBeKept(string outcome)
    {
        var v = ExactStrings.ReadVerdict(VerdictData(outcome))!;
        v.Should().BeEquivalentTo(new { Outcome = outcome, Places = 1, CapHit = true, TextSha256 = ExactStrings.Sha256("Moved."), ChangeSha256 = Change });
        v.Files.Should().Equal(("src/a.js", new string('a', 64)));
    }

    // Review of the #627 port: a verdict proven through the tests says so when it is reused.
    [Test]
    public void AVerdictProvenThroughTheTests_KeepsSayingSo()
    {
        var v = ExactStrings.ReadVerdict(VerdictData("proven").Replace("\"reused\":false", "\"reused\":false,\"inTests\":true"))!;
        v.InTests.Should().BeTrue();
        using var doc = JsonDocument.Parse(ExactStrings.WithPrevious(
            """{"exactStrings":[{"id":"ASK-2.1","text":"Moved."}]}""", new[] { v }));
        doc.RootElement.GetProperty("exactStrings")[0].GetProperty("previous").GetProperty("in_tests").GetBoolean().Should().BeTrue();
    }

    [Test]
    public void AVerdictThatCannotBeKept_IsNotRead()
    {
        ExactStrings.ReadVerdict(VerdictData("not_measured")).Should().BeNull("the tests could not run: that says nothing about the code");
        ExactStrings.ReadVerdict(VerdictData("no_literal")).Should().BeNull("looking for the literal runs no test, so it is done again");
        ExactStrings.ReadVerdict(VerdictData("proven", files: "[]")).Should().BeNull("no file holds the string: nothing to compare");
        ExactStrings.ReadVerdict(VerdictData("baseline_failing")).Should().BeNull();
        ExactStrings.ReadVerdict(VerdictData("proven", sha: "abc")).Should().BeNull();
        ExactStrings.ReadVerdict(VerdictData("proven", files: "null")).Should().BeNull("without the files there is nothing to compare");
        ExactStrings.ReadVerdict(VerdictData("proven", files: "[{\"path\":\"a\",\"sha256\":\"x\"}]")).Should().BeNull();
        ExactStrings.ReadVerdict("not json").Should().BeNull();
        ExactStrings.ReadVerdict(VerdictData("proven", change: "null")).Should().BeNull("a verdict recorded before runner 1.18.0 has no change: it is measured again");
        ExactStrings.ReadVerdict(VerdictData("proven", change: "\"abc\"")).Should().BeNull();
    }

    [Test]
    public void ThePlan_GetsTheNewestVerdictPerString_AndDropsAnyOtherPrevious()
    {
        var plan = """{"baseBranch":"main","exactStrings":[{"id":"ASK-2.1","text":"Moved.","previous":{"outcome":"proven"}},{"id":"ASK-2.2","text":"Other","previous":{"outcome":"proven"}}]}""";
        var newest = ExactStrings.ReadVerdict(VerdictData("not_proven"))!;
        var older = ExactStrings.ReadVerdict(VerdictData("proven"))!;
        using var doc = JsonDocument.Parse(ExactStrings.WithPrevious(plan, new[] { newest, older }));
        var strings = doc.RootElement.GetProperty("exactStrings");
        var previous = strings[0].GetProperty("previous");
        previous.GetProperty("outcome").GetString().Should().Be("not_proven");
        previous.GetProperty("cap_hit").GetBoolean().Should().BeTrue();
        previous.GetProperty("change_sha256").GetString().Should().Be(Change, "the runner keeps it only for the same test command and diff");
        previous.GetProperty("files")[0].GetProperty("sha256").GetString().Should().Be(new string('a', 64));
        previous.GetProperty("in_tests").GetBoolean().Should().BeFalse();
        strings[1].TryGetProperty("previous", out _).Should().BeFalse("only a recorded verdict is sent");
        ExactStrings.WithPrevious("""{"a":1}""", new[] { newest }).Should().Be("""{"a":1}""");
        ExactStrings.HasExactStrings(plan).Should().BeTrue();
        ExactStrings.HasExactStrings("""{"\u0065xactStrings":[{"id":"ASK-2.1","text":"x"}]}""").Should().BeTrue("the runner's jq reads an escaped key too");
        ExactStrings.WithPrevious("""{"exactStrings":[],"exactStrings":[]}""", new[] { newest })
            .Should().Be("""{"exactStrings":[],"exactStrings":[]}""", "an ambiguous plan is left as it is");
        ExactStrings.HasExactStrings("""{"exactStrings":[]}""").Should().BeFalse();
        ExactStrings.HasExactStrings("not json").Should().BeFalse();
    }

    [Test]
    public void AStringTheRunnerProved_LeavesTheVerifiersResult()
    {
        var results = new[] { new CriterionResult("ASK-2", FinalAcceptance.Met, "tested") };
        ExactStrings.Apply(results, new[] { Moved }, """[{"id":"ASK-2.1","outcome":"proven"}]""")
            .Should().Equal(results);
    }

    [TestCase("""[{"id":"ASK-2.1","outcome":"not_proven"}]""", "a test that passes")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"no_literal"}]""", "nor the test lines the change added")]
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
