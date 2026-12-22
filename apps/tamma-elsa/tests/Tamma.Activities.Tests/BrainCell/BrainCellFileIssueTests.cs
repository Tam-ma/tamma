using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The call that files an issue for deferred work (<c>file_issue</c>), engine 12.</summary>
[TestFixture]
public class BrainCellFileIssueTests
{
    private static readonly string Look = S("look", """
        "output": {"report": {"level": {"enum": ["p2", "p3"]}}, "local": {"summary": {"max_chars": 100}, "details": {"max_chars": 500}}}
        """);
    private const string Reads = """ "reads_stages": ["look"] """;
    private const string Title = """ "title": {"fill": "Later: {look.summary}"} """;
    private const string Body = """ "body": {"fill": "{look.details}"} """;

    private static string Entry(string args) => $"{{\"type\": \"tracker_action\", \"key\": \"file_issue\", \"params\": {{ {args} }} }}";
    private static string FileIssue(string args) => Call("defer", $"\"type\": \"tracker_action\", \"key\": \"file_issue\", \"params\": {{ {args} }}", Reads);

    [Test]
    public void The_client_gets_the_texts_as_templates_and_the_labels()
    {
        var stage = FileIssue($$"""{{Title}}, {{Body}}, "labels": ["tech-debt", {"fill": "tamma:{look.level}"}]""");
        Accepted("", Look, stage);
        var step = CatalogFlowPolicy.StepFor(Send(Begin(null, "", Look, stage), report: """{"level": "p2"}"""));
        BrainCellWire.Serialize(step.ExactCalls.Should().ContainSingle().Subject).Should().Be(
            """{"type":"tracker_action","action":"file_issue","params":{"title":{"fill":"Later: {look.summary}"},"body":{"fill":"{look.details}"},"labels":["tech-debt",{"fill":"tamma:{look.level}"}]}}""");
        step.ReadsStages.Should().Equal("look");
        step.MaxRetries.Should().Be(0, "a second try could file it twice");
    }

    [Test]
    public void It_can_be_plain_text_without_labels_and_come_after_a_models_turn()
    {
        Accepted("", Look, FileIssue(""" "title": "Tidy the parser later", "body": "It is slow.\nSee the notes." """));
        Accepted("", Look, After("b", Entry($"{Title}, {Body}"), Reads));
    }

    [TestCase(""" "title": "x" """, "needs param 'body'")]
    [TestCase(""" "body": "x" """, "needs param 'title'")]
    [TestCase(""" "title": " ", "body": "x" """, "param 'title' of file_issue is a text of 1 to 200 characters")]
    [TestCase(""" "title": 1, "body": "x" """, "param 'title' of file_issue is a text")]
    [TestCase(""" "title": ["x"], "body": "x" """, "param 'title' of file_issue is a text")]
    [TestCase(""" "title": "x", "body": "x", "labels": ["bug"] """, "param 'labels'")]
    [TestCase(""" "title": "x", "body": "x", "labels": ["tamma:auto"] """, "param 'labels'")]
    [TestCase(""" "title": "x", "body": "x", "labels": [{"fill": "{look.summary}"}] """, "only an enum or an input")]
    [TestCase(""" "title": "x", "body": "x", "assignee": "y" """, "has no param")]
    [TestCase(""" "title": {"fill": "{look.other}"}, "body": "x" """, "names a field that the stage does not declare")]
    [TestCase(""" "title": "Later: {look.summary}", "body": "x" """, "text with { or } must be written as")]
    public void Wrong_params_are_refused(string args, string because) => Refused(because, "", Look, FileIssue(args));

    [Test]
    public void A_text_that_is_too_long_is_refused()
    {
        static string Of(int title, int body) => FileIssue($"\"title\": \"{new string('t', title)}\", \"body\": \"{new string('b', body)}\"");
        Accepted("", Look, Of(200, 4000));
        Refused("param 'title' of file_issue is a text of 1 to 200 characters", "", Look, Of(201, 1));
        Refused("param 'body' of file_issue is a text of 1 to 4000 characters", "", Look, Of(1, 4001));
        Refused("param 'title' of file_issue: a text to fill has at most 200 characters", "", Look,
            FileIssue($$"""  "title": {"fill": "{look.summary}{{new string('t', 187)}}"}, {{Body}} """));
    }

    [Test]
    public void Only_a_done_call_counts_and_a_no_is_not_a_refused_delivery()
    {
        var at = Send(Begin(null, "", Look, FileIssue($"{Title}, {Body}"), S("next")), report: """{"level": "p2"}""");
        CatalogFlowState With(ActionOutcome? outcome, ReceiptStatus status = ReceiptStatus.Succeeded) => Send(at, status, action: outcome, role: null);
        With(ActionOutcome.Done).CurrentStageId.Should().Be("next");
        Ended(With(null, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, "stage_failed");
        // What a client that does not know the key answers: a person decides.
        With(null, ReceiptStatus.Blocked).PendingAsk!.ReasonCode.Should().Be("blocked");
        Ended(With(ActionOutcome.Denied), DesktopDirectiveKinds.Escalate, "blocked");
    }

    [Test]
    public void Only_a_flow_with_this_key_needs_engine_12()
    {
        var spec = Flow("", Look, FileIssue($"{Title}, {Body}"));
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(12);
        CatalogFlowPolicy.RequiredEngine(Flow("", Look, After("b", Entry($"{Title}, {Body}"), Reads))).Should().Be(12);
        CatalogFlowPolicy.RequiredEngine(Flow("", Call("a", """ "type": "tracker_action", "key": "split.create" """))).Should().Be(9);
        BrainEngine.ApiVersion.Should().Be(12);

        var file = SampleSubFlows.File("sample", spec);
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=12", ">=11"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    [Test]
    public void The_catalog_gives_the_key_its_own_engine_and_the_text_limits()
    {
        var tracker = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())["calls"]!.AsArray().Single(c => c!["type"]!.GetValue<string>() == "tracker_action")!;
        tracker["since_engine"]!.GetValue<int>().Should().Be(9);
        var keys = tracker["keys"]!.AsArray();
        keys.Where(k => k!["since_engine"] is not null).Should().ContainSingle();
        keys.Single(k => k!["key"]!.GetValue<string>() == "file_issue")!.ToJsonString().Should().Be(
            """{"key":"file_issue","since_engine":12,"changes_something":true,"delivers":false,"params":{"body":{"type":"text","required":true,"fill":true,"max_chars":4000},"labels":{"type":"text_list","required":false,"fill":true,"values":["known-issue","tamma:p0","tamma:p1","tamma:p2","tamma:p3","tech-debt"]},"title":{"type":"text","required":true,"fill":true,"max_chars":200}}}""");
    }
}
