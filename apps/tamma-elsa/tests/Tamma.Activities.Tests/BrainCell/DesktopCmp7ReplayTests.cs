using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Replay of benchmark cmp7 (u3gridcalc-sort1, full setup). Self-review rejected three times,
/// each round on a new major finding tied to AC-4, and each fix made real progress:
/// SUM changes after sorting (tests 40→42), then the same bug in AVERAGE (42→44), then a NaN sort
/// key. On main the child coding run ended <c>retries_exhausted</c> after the third round because
/// self-review had a fixed budget of 3. A run that improves every round must not be stopped by a
/// round counter. Uses only fields that exist on main, so it shows the failure there.
/// </summary>
[TestFixture]
public class DesktopCmp7ReplayTests
{
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Test]
    public void Cmp7_three_rounds_each_fixing_the_last_finding_carry_on_and_complete()
    {
        var s = AtSelfReview(P.Initial(
            BrainCellWire.Serialize(new IssueContext { Title = "Sort rows A→Z and Z→A", Summary = "AC-4: totals outside the sorted range keep their value.", Labels = new() }),
            isChild: true, "v2"));

        var rounds = new[]
        {
            Rejected(("sum_order", "major", "acceptance"), ("temp_dirs", "minor", "test")),
            Rejected(("avg_order", "major", "acceptance"), ("temp_dirs", "minor", "test")),
            Rejected(("nan_sort_key", "major", "acceptance"), ("temp_dirs", "minor", "test")),
        };
        foreach (var receipt in rounds)
        {
            s.Stage.Should().Be(P.SelfReview);
            s = P.Advance(s, W.OutcomeNeedsRevision, receipt);
            s.IsTerminal.Should().BeFalse($"round made progress, but the run ended {s.ReasonCode}: {s.Message}");
            s.Stage.Should().Be(P.Green);
            s = Step(s, P.Green, GreenOk());
            s = Step(s, P.Verify, VerifyOk());
        }

        s = P.Advance(s, W.OutcomeSucceeded, SelfReview(approved: true, ("temp_dirs", "minor", "test")));
        s.Stage.Should().Be(P.Complete, $"ended {s.ReasonCode}: {s.Message}");
        P.ChildOutcomeOf(s).Should().Be("completed");
        P.ResultOf(s).ReviewNotes!.Select(n => n.Id).Should().Equal("temp_dirs");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static DesktopCodingState AtSelfReview(DesktopCodingState s)
    {
        s = Step(s, P.Design, Ok(P.Design));
        s = Step(s, P.Red, RedOk());
        s = Step(s, P.Green, GreenOk());
        s = Step(s, P.Refactor, RefactorOk());
        s = Step(s, P.Verify, VerifyOk());
        s.Stage.Should().Be(P.SelfReview);
        return s;
    }

    private static DesktopCodingState Step(DesktopCodingState s, string stage, string receipt)
    {
        s.Stage.Should().Be(stage);
        return P.Advance(s, W.OutcomeSucceeded, receipt);
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}; all good" }).ToList();

    private static string Rejected(params (string Id, string Severity, string Category)[] issues)
        => SelfReviewReceipt(false, issues);

    private static string SelfReview(bool approved, params (string Id, string Severity, string Category)[] issues)
        => SelfReviewReceipt(approved, issues);

    private static string SelfReviewReceipt(bool approved, (string Id, string Severity, string Category)[] issues)
        => P.ReceiptJsonFor(P.SelfReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewApproved = approved,
            TestsPassed = true,
            ReviewIssues = issues.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList(),
            Coding = new CodingReceipt { Checks = AllDone(P.SelfReview) },
        })!;

    private static string Ok(string stage) => P.ReceiptJsonFor(stage, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    })!;

    private static string RedOk() => P.ReceiptJsonFor(P.Red, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt
        {
            Checks = AllDone(P.Red), TestsWritten = 40, TestsFailed = 40, FailReason = P.FailAssertion, RedTestsSha256 = RedSha,
        },
    })!;

    private static string GreenOk() => P.ReceiptJsonFor(P.Green, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha },
    })!;

    private static string RefactorOk() => P.ReceiptJsonFor(P.Refactor, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    })!;

    private static string VerifyOk() => P.ReceiptJsonFor(P.Verify, new StepReceipt
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    })!;
}
