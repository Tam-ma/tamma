using System.Diagnostics;
using System.Text.Json.Nodes;
using Tamma.Activities.AgentDispatch;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Port of Tamma Desktop #578 (every ask goes to the Orchestrator). The runner agent's question
/// (Claude Code's <c>AskUserQuestion</c>) comes here over the run's channel, and the Orchestrator
/// routes it at once, by rule. An agent's question is the person's: rule <c>agent_question</c>, as
/// on Desktop, where the Orchestrator answers a question itself only once LLM-judged asks land
/// (Desktop #587). The Orchestrator is the only one that decides to involve a person.
/// <para>
/// A person's answer is not a short wait, so the reply is not an answer the agent waits on: the
/// runner ends the step cleanly with a <c>waiting_on_person</c> result (work pushed to the
/// branch), and the task's <see cref="Tamma.Activities.AgentDispatch.WaitForAgentRunActivity"/>
/// parks on a durable bookmark until the person answers, then dispatches the step again.
/// </para>
/// The record holds the routing and the number of questions, never their text: the text reaches
/// the person through the task's wait (its <c>AGENT_RUN.QUESTION.ASKED</c> event).
/// </summary>
public sealed class RunnerAgentQuestionHandler : IRunnerMessageHandler
{
    public const string MessageType = "agent.question";

    /// <summary>The longest role recorded (as the tool-approval handler).</summary>
    private const int MaxRoleLength = 64;

    /// <summary>Claude Code asks at most four questions in one call.</summary>
    public const int MaxQuestions = 4;

    public string Type => MessageType;

    public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (message.Data["questions"] is not JsonArray questions || questions.Count == 0)
            return Bad(message, "questions is required (1 to 4 questions).");
        if (questions.Count > MaxQuestions)
            return Bad(message, $"at most {MaxQuestions} questions in one ask.");
        foreach (var q in questions)
        {
            var text = q is JsonObject o && o["question"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (string.IsNullOrWhiteSpace(text))
                return Bad(message, "each question needs its text in question.");
            if (text.Length > AgentQuestion.MaxQuestionChars)
                return Bad(message, $"a question is at most {AgentQuestion.MaxQuestionChars} characters.");
        }

        var routing = new { to = "person", rule = AgentQuestion.RuleAgentQuestion, kind = AgentQuestion.RuleAgentQuestion };
        var role = message.Data["role"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs.Trim() : null;
        if (role is { Length: > MaxRoleLength }) role = role[..MaxRoleLength];
        if (string.IsNullOrEmpty(role)) role = null;
        var ms = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
        return Task.FromResult(new RunnerHandled(
            RunnerMessage.Reply(message, "answer", new
            {
                decision = "person",
                routing,
                reason = "The Orchestrator sends an agent's question to a person. Stop here: your work is saved to the branch, "
                    + "and the task continues with the person's answer.",
            }),
            new { questions = questions.Count, role, decision = "person", routing, decisionMs = ms }));
    }

    private static Task<RunnerHandled> Bad(RunnerMessage message, string detail)
        => Task.FromResult(new RunnerHandled(RunnerMessage.Error(message, "bad_request", detail)));
}
