using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using I = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A start whose request stays on the computer: no title, no text, no original request.</summary>
[TestFixture]
public class DesktopStartWithoutTextTests
{
    /// <summary>No title at all, an empty one, and the sign a client sends where a title is still asked for.</summary>
    private static readonly string[] NoText = { "{LABELS}", "\"title\":\"\",\"summary\":\"\",{LABELS}", "\"title\":null,\"summary\":null,{LABELS}", "\"title\":\"-\",{LABELS}" };

    private static string Issue(string fields, params string[] labels)
        => "{" + fields.Replace("{LABELS}", "\"labels\":" + JsonSerializer.Serialize(labels), StringComparison.Ordinal) + "}";

    private static void HasThePlaceAndNoEmptyTitle(string brief)
    {
        NothingEmpty(brief);
        CountOf(brief, DesktopRequest.OnComputer).Should().Be(1, brief);
    }

    /// <summary>No empty bold, no empty quotes, no bare sign and no heading without anything under it.</summary>
    private static void NothingEmpty(string text)
    {
        text.Should().NotMatchRegex(@"\*\*\s*-?\s*\*\*").And.NotMatchRegex(@"'\s*-?\s*'").And.NotContain("\"\"").And.NotContain("\"-\"");
        text.Should().NotMatchRegex(@"## (Issue|Task|Original request)\s*(\n## |$)");
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;

    [TestCaseSource(nameof(NoText))]
    public void Every_step_of_the_issue_leaves_a_place_for_the_request(string fields)
    {
        foreach (var label in new[] { "tamma:docs", "tamma:feature" })
        foreach (var stage in new[] { I.Plan, I.Implement, I.Verify, I.Repair, I.Sync, I.Review, I.Accept, I.Push, I.OpenPr, I.Merge })
        {
            var s = I.Initial(Issue(fields, label), false, protocolVersion: "v2", acceptanceSupported: true) with { Stage = stage };
            if (!I.IsFanOutStage(s)) HasThePlaceAndNoEmptyTitle(I.StepFor(s).Brief);
        }
    }

    [TestCaseSource(nameof(NoText))]
    public void Every_step_of_the_coding_part_leaves_a_place_for_the_request(string fields)
    {
        foreach (var stage in new[] { C.Design, C.Red, C.Green, C.RedReview, C.Refactor, C.Verify, C.SelfReview })
            HasThePlaceAndNoEmptyTitle(C.StepFor(C.Initial(Issue(fields, "tamma:feature"), false, "v2") with
            {
                // The review of a changed test only starts with both hashes and a reason.
                Stage = stage, RedTestsSha256 = new string('a', 64), ProposedRedTestsSha256 = new string('b', 64), ProposedRedChangeReason = "red change reason 1",
            }).Brief);
    }

    [TestCaseSource(nameof(NoText))]
    public void Parts_are_named_without_a_title_and_have_one_place_for_the_request(string fields)
    {
        PartsOf(AtImplement(fields, "tamma:feature")).Should().ContainSingle().Which.Title.Should().BeEmpty();
        PartsOf(AtImplement(fields, "tamma:feature", "fanout:2")).Select(p => p.Title).Should().Equal("Part 1/2", "Part 2/2");
        PartsOf(AtImplement(fields, "tamma:docs", "fanout:2")).Select(p => p.Title).Should().Equal("Part 1/2", "Part 2/2");

        // Sent back by the person, with and without their words.
        foreach (var words in new[] { null, "Sort by the raw value.", new string('w', 3_990) })
        {
            var asked = I.Advance(
                I.Initial(Issue(fields, "tamma:feature"), false, protocolVersion: "v2", acceptanceSupported: true) with
                {
                    Stage = I.Accept, Replanned = true, Attempts = new Dictionary<string, int> { [I.Accept] = 2 },
                }, W.OutcomeNeedsRevision, null);
            PartsOf(I.ApplyHumanResponse(asked, false, "revise", words)).Should().ContainSingle().Which.Title.Should().Be("Revise");
        }

        var debug = JsonSerializer.Deserialize<List<DesktopChildRequest>>(
            C.FanOutJsonFor(C.Initial(Issue(fields, "tamma:feature"), false, "v2") with { Stage = C.Debug })!, DesktopStepMailbox.Json)!.Single();
        var task = I.ParseIssue(debug.IssueJson);
        (task.Title, task.OriginalRequest).Should().Be(("Debug", null));
        task.Summary.Should().EndWith(DesktopRequest.OnComputer);
    }

    /// <summary>The parts of a stage, each after a look at what its own first step says.</summary>
    private static List<IssueContext> PartsOf(DesktopCycleState s)
        => JsonSerializer.Deserialize<List<DesktopChildRequest>>(I.FanOutJsonFor(s)!, DesktopStepMailbox.Json)!.Select(r =>
        {
            HasThePlaceAndNoEmptyTitle(r.WorkflowId == C.WorkflowId
                ? C.StepFor(C.Initial(r.IssueJson, true, "v2")).Brief
                : I.StepFor(I.Initial(r.IssueJson, true, protocolVersion: "v2")).Brief);
            return I.ParseIssue(r.IssueJson);
        }).ToList();

    private static DesktopCycleState AtImplement(string fields, params string[] labels)
        => I.Initial(Issue(fields, labels), false, protocolVersion: "v2") with { Stage = I.Implement };

    [TestCaseSource(nameof(NoText))]
    public void The_question_about_the_plan_names_no_empty_title(string fields)
    {
        var s = I.Initial(Issue(fields, "plan-approval"), false, protocolVersion: "v2") with { Stage = I.Plan };
        I.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded"}""").PendingWait!.Question.Should().Be("Approve the plan?");
    }

    /// <summary>What a client does send is shown as before.</summary>
    [Test]
    public void A_title_or_a_text_that_is_sent_stays_in_the_briefs()
    {
        var brief = I.StepFor(I.Initial("""{"title":"Add CSV export","summary":"As CSV.","labels":["tamma:docs"]}""", false, protocolVersion: "v2")).Brief;
        brief.Should().Contain("## Issue\n\n**Add CSV export**\n\nAs CSV.\n\n").And.NotContain(DesktopRequest.OnComputer);
        I.StepFor(I.Initial("""{"title":"Add CSV export","labels":["tamma:docs"]}""", false, protocolVersion: "v2")).Brief
            .Should().Contain("**Add CSV export**").And.NotContain(DesktopRequest.OnComputer);
        I.StepFor(I.Initial("""{"summary":"As CSV.","labels":["tamma:docs"]}""", false, protocolVersion: "v2")).Brief
            .Should().Contain("## Issue\n\nAs CSV.\n\n").And.NotContain("**").And.NotContain(DesktopRequest.OnComputer);
    }

    /// <summary>
    /// The root cause a client found stays there: it sends a random value in the known form. A new value goes on without a question,
    /// the same one again is a cause that did not help. A bare sign says "the same" the second time, so it is not enough.
    /// </summary>
    [Test]
    public void A_root_cause_is_told_by_a_random_value_alone()
    {
        const string first = "root cause document sha256:5b1f0c7de2a94836b7d10f3e6c58a92d4e7b60f1a3c5d8927f04e6b1c2d39a58";
        const string second = "root cause document sha256:c07e92b4f61d3a5880e2d7496fb31c0a95d4e8276b1f3c0da78e5924b6f01d3c";

        var once = C.ApplyHumanResponse(NeedsDebug(Coding()), false, "retry", first, DesktopLoopSettle.ByOrchestrator);
        (once.Stage, once.PendingWait).Should().Be((C.Green, null));
        C.ApplyHumanResponse(NeedsDebug(once), false, "retry", second, DesktopLoopSettle.ByOrchestrator).PendingWait.Should().BeNull("another cause goes on too");
        C.ApplyHumanResponse(NeedsDebug(once), false, "retry", first, DesktopLoopSettle.ByOrchestrator).PendingWait!.ReasonCode.Should().Be("needs_debug");

        var sign = C.ApplyHumanResponse(NeedsDebug(Coding()), false, "retry", "-", DesktopLoopSettle.ByOrchestrator);
        sign.PendingWait.Should().BeNull();
        C.ApplyHumanResponse(NeedsDebug(sign), false, "retry", "-", DesktopLoopSettle.ByOrchestrator).PendingWait.Should().NotBeNull();

        static DesktopCodingState Coding() => C.Initial("{}", isChild: false, protocolVersion: "v2") with { Stage = C.Green };
        static DesktopCodingState NeedsDebug(DesktopCodingState s)
        {
            for (var i = 0; i < C.DefaultMaxGreenAttempts && s.PendingWait is null; i++)
                s = C.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":false}""");
            s.PendingWait!.ReasonCode.Should().Be("needs_debug");
            return s;
        }
    }

    /// <summary>On the real engine: every flow of the Desktop pool starts, and the catalog says so. On the SaaS pool a title stays required.</summary>
    [TestCase(CellPool.Desktop)]
    [TestCase(CellPool.Saas)]
    [Category(ElsaRuntimeHarness.Category)]
    public async Task Only_the_desktop_pool_starts_without_a_title(CellPool pool)
    {
        await using var cell = await BuildCellAsync(pool, SampleFlowCell.Flows.Append(SampleSubFlows.File("plan", Flow("", S("a")))).ToArray());
        var capabilities = new List<string> { "full_v3", "local_flows", BrainCellCapabilities.Acceptance };
        var catalog = (await cell.Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest
        {
            Caller = Caller(pool), ProtocolVersion = "v2", Capabilities = capabilities,
        }, default))).Value!;
        catalog.StartWithoutText.Should().Be(pool == CellPool.Desktop);
        BrainCellWire.Serialize(catalog).Contains("start_without_text", StringComparison.Ordinal).Should().Be(pool == CellPool.Desktop);

        var ids = catalog.Workflows.Where(w => w.Available).Select(w => w.Id).ToList();
        ids.Should().Contain("plan");
        if (pool == CellPool.Desktop) ids.Should().Contain(new[] { I.RootWorkflowId, C.WorkflowId, DesktopTriagePolicy.WorkflowId, DesktopRequirementsPolicy.WorkflowId });
        foreach (var id in ids)
        foreach (var issue in new[] { new IssueContext(), new IssueContext { Title = null!, Summary = null! }, new IssueContext { Title = "-" } })
        {
            var r = StartRequest(id, pool);
            var start = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
            {
                RunId = r.RunId, Caller = r.Caller, WorkflowId = id, Issue = issue, RunContext = r.RunContext, ProtocolVersion = "v2",
                Capabilities = capabilities, MeasuredFailure = r.MeasuredFailure,
            }, default));
            if (pool == CellPool.Saas && issue.Title != "-")
            {
                (start.StatusCode, start.Error).Should().Be((400, "invalid_issue"));
                continue;
            }
            // Debugging starts from a measured failure, which this start leaves out.
            if (id == DesktopDebugPolicy.WorkflowId && start.Error == "no_measured_failure") continue;
            start.Ok.Should().BeTrue($"{id}: {start.StatusCode} {start.Error}");
            if (start.Value!.Decision is InternalCellDecision.Execute step) NothingEmpty(step.Step.Brief);
        }
    }
}
