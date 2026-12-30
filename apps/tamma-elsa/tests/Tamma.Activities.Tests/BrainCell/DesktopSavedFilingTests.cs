using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using F = Tamma.ElsaServer.BrainCell.DesktopFileIssue;
using I = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The whole way of an issue that needs an approval, with a client that keeps approvals the way <c>deferred_issue.rs</c> does: bound to
/// every field of the call. From the level on that the person set for it, the client files without a question. A filing saved without the
/// mark of its text is made new, and that ordinary rule for a new text applies to it.
/// </summary>
[TestFixture]
public class DesktopSavedFilingTests
{
    private const string Mark = "abcdefghij";
    private static readonly string[] NotShown = { "RATIONALE-TEXT", "IMPACT-TEXT", "PROBABILITY-TEXT", "SEVERITY-TEXT" };

    /// <summary>The client's side of one run.</summary>
    private sealed class Client
    {
        private const int CardChars = 300;
        /// <summary>From this level on, issues are filed without a question.</summary>
        private const int FilesByItself = 65;
        private string? _asked, _approved;
        // In memory only.
        private ExactCall.FileIssue? _call;
        public List<ExactCall.FileIssue> Filed { get; } = new();
        /// <summary>What the person set at present.</summary>
        public int Level { get; set; } = 50;

        /// <summary>The outcome it reports for the step.</summary>
        public string Run(InternalStep step)
        {
            _call = step.ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>().Subject;
            var key = KeyOf(_call);
            if (_approved == key || Level >= FilesByItself)
            {
                Filed.Add(_call);
                return W.OutcomeSucceeded;
            }
            if (_asked == key) return W.OutcomeDenied;
            _asked = key;
            return W.OutcomeNeedsApproval;
        }

        public void Restart() => _call = null;

        /// <summary>What the person reads: the client's own card, or after a restart the server's question.</summary>
        public string Card(PendingHumanWait wait)
            => _call is not { } call ? wait.Question
                : $"File the issue \"{call.Title}\" ({string.Join(", ", call.Labels)})? It says: \"" + (call.Body.Trim().Length > CardChars ? call.Body.Trim()[..CardChars] + "…" : call.Body.Trim()) + "\"";

        public void Answer(string choice)
        {
            if (choice == F.ChoiceApprove) _approved = _asked;
            else if (choice == F.ChoiceSkip) _asked = _approved = null;
        }

        private static string KeyOf(ExactCall.FileIssue c)
        {
            static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
            return $"file-issue:run-1:{Hash(c.Title.Trim())[..16]}:" + Hash(JsonSerializer.Serialize(new { kind = c.Kind, title = c.Title, body = c.Body, labels = c.Labels, when = c.When, finding_ids = c.FindingIds }))[..32];
        }
    }

    /// <summary>One flow's handlers, with its state as it is saved between them.</summary>
    private sealed record Flow(Func<string, string, string> Advance, Func<string, string, string> Answer, Func<string, (InternalStep? Step, PendingHumanWait? Wait, DesktopFiling Filing)> Look, Func<string, DesktopFiling, bool, string> With);

    private static readonly StepReceipt FiledReceipt = new()
    {
        Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
        FiledIssue = new FiledIssueReceipt { Number = 42, Url = "https://github.com/acme/app/issues/42", Reused = false, DocLocation = "dev_bugs" },
    };

    private static Flow FlowOf(string flow) => flow switch
    {
        "coding" => new(
            (json, outcome) => C.Serialize(C.Advance(C.Deserialize(json) with { RunMark = Mark }, outcome, outcome == W.OutcomeSucceeded ? C.ReceiptJsonFor(C.FileIssue, FiledReceipt) : null)),
            (json, choice) => C.Serialize(C.ApplyHumanResponse(C.Deserialize(json) with { RunMark = Mark }, false, choice, null)),
            json => C.Deserialize(json) is var s && s.PendingWait is null && s.Stage == C.FileIssue ? (C.StepFor(s), null, s.Filing!) : (null, s.PendingWait, s.Filing!),
            (json, filing, open) => C.Deserialize(json) is var s ? C.Serialize(s with { Filing = filing, PendingWait = open ? s.PendingWait : null }) : json),
        "debug" => new(
            (json, outcome) => D.Serialize(D.Advance(D.Deserialize(json) with { RunMark = Mark }, outcome, outcome == W.OutcomeSucceeded ? D.ReceiptJsonFor(FiledReceipt, D.FileIssue) : null)),
            (json, choice) => D.Serialize(D.ApplyHumanResponse(D.Deserialize(json) with { RunMark = Mark }, false, choice)),
            json => D.Deserialize(json) is var s && s.PendingWait is null && s.Stage == D.FileIssue ? (D.StepFor(s), null, s.Filing!) : (null, s.PendingWait, s.Filing!),
            (json, filing, open) => D.Deserialize(json) is var s ? D.Serialize(s with { Filing = filing, PendingWait = open ? s.PendingWait : null }) : json),
        _ => new(
            (json, outcome) => I.Serialize(I.Advance(I.Deserialize(json) with { RunMark = Mark }, outcome, outcome == W.OutcomeSucceeded ? BrainCellWire.Serialize(FiledReceipt) : null)),
            (json, choice) => I.Serialize(I.ApplyHumanResponse(I.Deserialize(json) with { RunMark = Mark }, false, choice, null)),
            json => I.Deserialize(json) is var s && s.PendingWait is null && s.Stage == I.FileIssue ? (I.StepFor(s), null, s.Filing!) : (null, s.PendingWait, s.Filing!),
            (json, filing, open) => I.Deserialize(json) is var s ? I.Serialize(s with { Filing = filing, PendingWait = open ? s.PendingWait : null }) : json),
    };

    /// <summary>Below the level for filing by itself, before and after: the new text is a question, and its answer holds.</summary>
    [Test]
    public void The_new_text_of_a_saved_issue_is_a_question_where_the_level_asks_for_one(
        [Values("coding", "debug", "cycle")] string name, [Values] bool withFix, [Values] bool restarted, [Values("approve", "skip")] string second, [Values(50, 10)] int level)
    {
        var flow = FlowOf(name);
        var json = DesktopSavedRunTests.Saved(name + "-filing" + (withFix ? "-with-fix" : string.Empty));
        json.Should().NotContain("textShown");
        var saved = flow.Look(json);
        var client = new Client();
        // The client asked about the saved text, and the person approves that now.
        client.Run(F.StepFor(saved.Filing)).Should().Be(W.OutcomeNeedsApproval);
        client.Level = level;
        if (restarted) client.Restart();
        client.Answer("approve");

        json = flow.Answer(json, "approve");
        var (step, wait, filing) = flow.Look(json);
        wait.Should().BeNull("the client has the rule");
        (filing.Approved, filing.Status).Should().Be((false, F.Pending));
        step!.Brief.Should().NotContain("approved");
        client.Run(step).Should().Be(W.OutcomeNeedsApproval, "its approval was for another text");
        client.Filed.Should().BeEmpty();

        json = flow.Advance(json, W.OutcomeNeedsApproval);
        (step, wait, _) = flow.Look(json);
        step.Should().BeNull();
        if (restarted) client.Restart();
        // Either card shows all of it.
        var call = (ExactCall.FileIssue)F.StepFor(flow.Look(json).Filing).ExactCalls.Single();
        client.Card(wait!).Should().Contain(call.Title).And.Contain(call.Body).And.NotContainAny(NotShown);
        call.Title.Should().EndWith($" (run {Mark})");
        call.Body.Contains("Pool the handles.").Should().Be(withFix);
        client.Answer(second);

        json = flow.Answer(json, second);
        (step, wait, filing) = flow.Look(json);
        wait.Should().BeNull();
        if (second == "skip")
        {
            (step, filing.Status, filing.Reason).Should().Be((null, F.NotFiled, F.Skipped));
            client.Level = 100;
            client.Filed.Should().BeEmpty("no step is left that a higher level could carry out");
            return;
        }
        client.Run(step!).Should().Be(W.OutcomeSucceeded, "it is the call the person approved");
        json = flow.Advance(json, W.OutcomeSucceeded);
        flow.Look(json).Filing.Status.Should().Be(F.Filed);
        client.Filed.Should().ContainSingle().Which.Should().BeEquivalentTo(call);
        BrainCellWire.Serialize(client.Filed[0]).Should().NotContainAny(NotShown);
    }

    /// <summary>From that level on the new text is filed as every other issue of the run: without a question, and only that text.</summary>
    [Test]
    public void The_new_text_of_a_saved_issue_is_filed_where_the_level_files_by_itself([Values("coding", "debug", "cycle")] string name, [Values] bool restarted)
    {
        var flow = FlowOf(name);
        var json = DesktopSavedRunTests.Saved(name + "-filing");
        var client = new Client();
        client.Run(F.StepFor(flow.Look(json).Filing)).Should().Be(W.OutcomeNeedsApproval);
        client.Level = 100;
        if (restarted) client.Restart();
        client.Answer("approve");

        json = flow.Answer(json, "approve");
        var step = flow.Look(json).Step!;
        step.Brief.Should().NotContain("approved");
        client.Run(step).Should().Be(W.OutcomeSucceeded);
        flow.Look(flow.Advance(json, W.OutcomeSucceeded)).Filing.Status.Should().Be(F.Filed);
        var filed = client.Filed.Should().ContainSingle().Subject;
        filed.Title.Should().EndWith($" (run {Mark})");
        BrainCellWire.Serialize(filed).Should().NotContainAny(NotShown);
    }

    /// <summary>A no is about the issue, not about its text: nothing of it goes out later, whatever the level is then.</summary>
    [Test]
    public void A_no_to_a_saved_issue_holds_at_every_level(
        [Values("coding", "debug", "cycle")] string name, [Values(50, 10, 100)] int level, [Values] bool restarted, [Values] bool typoFirst, [Values] bool atTheClient)
    {
        var flow = FlowOf(name);
        var json = DesktopSavedRunTests.Saved(name + "-filing");
        var client = new Client();
        client.Run(F.StepFor(flow.Look(json).Filing)).Should().Be(W.OutcomeNeedsApproval);
        client.Level = level;
        if (restarted) client.Restart();
        if (typoFirst) json = flow.Answer(json, "aprove");
        client.Answer("skip");

        // The client answers the question, or reports the no as the outcome of the step.
        json = atTheClient ? flow.Advance(flow.With(json, flow.Look(json).Filing, false), W.OutcomeDenied) : flow.Answer(json, "skip");
        var (step, wait, filing) = flow.Look(json);
        (step, wait).Should().Be(((InternalStep?)null, (PendingHumanWait?)null));
        (filing.Status, filing.Reason).Should().Be((F.NotFiled, atTheClient ? F.Denied : F.Skipped));
        client.Filed.Should().BeEmpty();
    }

    /// <summary>The step was out when the run was saved, before its question or after an approval.</summary>
    [Test]
    public void A_saved_step_that_needs_an_approval_goes_out_again_as_a_new_one([Values("coding", "debug", "cycle")] string name, [Values] bool approved)
    {
        var flow = FlowOf(name);
        var json = DesktopSavedRunTests.Saved(name + "-filing");
        json = flow.With(json, flow.Look(json).Filing with { Approved = approved }, false);

        json = flow.Advance(json, W.OutcomeNeedsApproval);
        var (step, wait, filing) = flow.Look(json);
        wait.Should().BeNull();
        filing.Approved.Should().BeFalse();
        BrainCellWire.Serialize(step!).Should().NotContainAny(NotShown);
        // The next time it is a question, and a no stays one.
        flow.Look(flow.Advance(json, W.OutcomeNeedsApproval)).Wait!.Question.Should().Contain(((ExactCall.FileIssue)step!.ExactCalls.Single()).Body);
        flow.Look(flow.Advance(json, W.OutcomeDenied)).Filing.Reason.Should().Be(F.Denied);
    }

    [Test]
    public void The_text_of_a_saved_issue_is_short_enough_for_the_clients_card_and_says_what_is_left_out()
    {
        var flow = FlowOf("coding");
        var json = DesktopSavedRunTests.Saved("coding-filing-with-fix");
        var filing = flow.Look(json).Filing;
        DesktopFiling New(DesktopFiling f) => flow.Look(flow.Answer(flow.With(json, f, true), "approve")).Filing;

        var longFix = New(filing with { Body = filing.Body.Replace("Pool the handles.", new string('f', 400)) });
        longFix.Body.Should().Contain("A suggested fix was left out").And.NotContain("fff").And.Contain(filing.FindingIds.Single());

        var many = New(filing with { FindingIds = Enumerable.Range(0, 60).Select(i => $"finding-{i:00}").ToList(), Title = new string('t', F.MaxTitleChars) });
        many.Body.Should().Contain("Pool the handles.").And.Contain("- `finding-00`").And.MatchRegex(@"- and \d+ more, not listed here");
        // The data of the call names no finding that its text only counts.
        many.FindingIds.Should().NotBeEmpty().And.Equal(Regex.Matches(many.Body, "`(finding-[0-9]{2})`").Select(m => m.Groups[1].Value));
        ((ExactCall.FileIssue)F.StepFor(many).ExactCalls.Single()).FindingIds.Should().Equal(many.FindingIds);
        many.Body.Should().Contain($"and {60 - many.FindingIds.Count} more, not listed here");
        many.Title.Should().EndWith($"t… (run {Mark})").And.HaveLength(F.MaxTitleChars);

        New(filing with { FindingIds = Array.Empty<string>() }).Body.Should().Contain("gave no finding ids");
        foreach (var f in new[] { longFix, many })
        {
            WireText.Length(f.Body).Should().BeLessThanOrEqualTo(300);
            (f.Body.Split("```").Length % 2).Should().Be(1, "every fence is closed");
            F.ApprovalWait(f, F.Stage, 1, 60).Question.Length.Should().BeLessThanOrEqualTo(WireText.MaxQuestionChars);
        }
    }

    /// <summary>An answer that is none of the options asks the same again, and an approval after it is one for the earlier text too.</summary>
    [Test]
    public void A_typo_or_a_skip_at_a_saved_issue_files_nothing()
    {
        var flow = FlowOf("coding");
        var json = DesktopSavedRunTests.Saved("coding-filing");
        flow.Look(flow.Answer(json, "skip")).Filing.Reason.Should().Be(F.Skipped);
        var again = flow.Answer(json, "aprove");
        flow.Look(again).Wait!.Question.Should().Contain("is not one of the options");
        flow.Look(flow.Answer(again, "approve")).Filing.Approved.Should().BeFalse();
    }

    /// <summary>A run of this version asks once.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void A_new_issue_needs_one_approval(bool restarted)
    {
        var flow = FlowOf("coding");
        var json = C.Serialize(DesktopFileIssueTests.CodingDeferred("tech_debt", "backlog"));
        var client = new Client();
        client.Run(flow.Look(json).Step!).Should().Be(W.OutcomeNeedsApproval);
        json = flow.Advance(json, W.OutcomeNeedsApproval);
        flow.Look(json).Wait.Should().NotBeNull();
        if (restarted) client.Restart();
        client.Answer("approve");
        json = flow.Answer(json, "approve");
        client.Run(flow.Look(json).Step!).Should().Be(W.OutcomeSucceeded);
        flow.Look(flow.Advance(json, W.OutcomeSucceeded)).Filing.Status.Should().Be(F.Filed);
    }
}
