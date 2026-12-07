using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.RunnerChannel;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// Port of Tamma Desktop #578 (every ask goes to the Orchestrator): the runner's agent asks a
/// question (Claude Code's AskUserQuestion) and the hook sends it to the tenant's Orchestrator
/// over the run's channel. The Orchestrator routes it by rule, at once: an agent's question is
/// the person's (rule <c>agent_question</c>, as Desktop's router), and only the Orchestrator
/// decides that. The runner then ends the run cleanly and the task waits for the answer.
/// </summary>
[TestFixture]
public class RunnerAgentQuestionTests
{
    private static readonly RunnerChannelSession Session = new(RunnerChannelSessionTests.Tenant, "sess-1", "acme/app", 42, DateTime.UtcNow.AddHours(1));

    private static Task<RunnerHandled> AskAsync(JsonObject data)
        => new RunnerAgentQuestionHandler().HandleAsync(Session, new RunnerMessage("q1", RunnerAgentQuestionHandler.MessageType, null, data), CancellationToken.None);

    private static JsonObject OneQuestion(string text = "Redis or Postgres for the session cache?") => new()
    {
        ["questions"] = new JsonArray(new JsonObject
        {
            ["question"] = text,
            ["header"] = "Cache",
            ["options"] = new JsonArray(new JsonObject { ["label"] = "Redis" }, new JsonObject { ["label"] = "Postgres" }),
        }),
        ["role"] = "developer",
    };

    [Test]
    public async Task TheAgentsQuestion_IsRoutedToAPerson_ByRule_AtOnce()
    {
        var handled = await AskAsync(OneQuestion());

        handled.Reply.Type.Should().Be("answer");
        handled.Reply.ReplyTo.Should().Be("q1");
        var data = handled.Reply.Data;
        data["decision"]!.GetValue<string>().Should().Be("person");
        data["routing"]!["to"]!.GetValue<string>().Should().Be("person");
        data["routing"]!["rule"]!.GetValue<string>().Should().Be("agent_question");
        data["routing"]!["kind"]!.GetValue<string>().Should().Be("agent_question");
        data["reason"]!.GetValue<string>().Should().Contain("person");
        handled.Failed.Should().BeFalse();
    }

    [Test]
    public async Task TheRecord_HoldsTheRouting_NotTheQuestionText()
    {
        var handled = await AskAsync(OneQuestion("Is the staging password hunter2?"));

        var record = JsonSerializer.Serialize(handled.Record);
        record.Should().Contain("agent_question").And.Contain("\"questions\":1");
        record.Should().NotContain("hunter2", "the question goes to the person through the task's wait, not the channel log");
    }

    [TestCase("waiting-on-person: Redis or Postgres?", "Redis or Postgres?")]
    [TestCase("waiting-on-person: Redis or Postgres? The partial work was not pushed.", "Redis or Postgres?")]
    public void TheRunsStop_IsReadAsTheQuestion(string error, string question)
    {
        Tamma.Activities.AgentDispatch.AgentQuestion.TryRead(error, out var read).Should().BeTrue();
        read.Should().Be(question);
    }

    [TestCase("{}")]
    [TestCase("""{"questions":[]}""")]
    [TestCase("""{"questions":[{"header":"no text"}]}""")]
    [TestCase("""{"questions":"Redis?"}""")]
    public async Task AMessageWithNoQuestion_IsABadRequest(string json)
    {
        var handled = await AskAsync((JsonObject)JsonNode.Parse(json)!);

        handled.Reply.Type.Should().Be("error");
        handled.Reply.Data["code"]!.GetValue<string>().Should().Be("bad_request");
    }

    [Test]
    public async Task TooManyQuestions_ALongQuestion_OrOneOfOnlySpaces_IsABadRequest()
    {
        var five = new JsonArray();
        for (var i = 0; i < 5; i++) five.Add(new JsonObject { ["question"] = $"Question {i}?" });
        var asks = new[]
        {
            new JsonObject { ["questions"] = five },
            new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["question"] = new string('q', 2001) }) },
            new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["question"] = " \t\n " }) },
        };

        foreach (var ask in asks)
        {
            var handled = await AskAsync(ask);
            handled.Reply.Data["code"]!.GetValue<string>().Should().Be("bad_request");
        }
    }

    [Test]
    public async Task TheRole_IsRecordedTrimmed_AndCapped()
    {
        var ask = OneQuestion();
        ask["role"] = "  " + new string('r', 100) + "  ";

        var handled = await AskAsync(ask);

        using var record = JsonDocument.Parse(JsonSerializer.Serialize(handled.Record));
        record.RootElement.GetProperty("role").GetString().Should().Be(new string('r', 64));
    }
}
