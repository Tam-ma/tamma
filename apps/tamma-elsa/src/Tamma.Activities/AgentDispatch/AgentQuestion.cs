namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// The agent's question for a person (port of tamma-desktop #578 over the runner channel).
/// The runner's agent asks with Claude Code's <c>AskUserQuestion</c>; the hook sends it to
/// the Orchestrator over the run's channel. When the Orchestrator routes it to a person, the
/// runner ends the run cleanly: the work so far is pushed as partial, and the run stops with
/// failure kind <see cref="Models.AgentFailureKinds.WaitingOnPerson"/> and the error
/// <c>waiting-on-person: &lt;question&gt;</c>, which this reads. The task then parks on the
/// re-run bookmark with no deadline (<see cref="WaitForAgentRunActivity"/>) until the person
/// answers, and the step is dispatched again with every answer so far.
/// </summary>
public static class AgentQuestion
{
    /// <summary>How the runner's error message for this stop begins.</summary>
    public const string ErrorPrefix = "waiting-on-person:";

    public const int MaxQuestionChars = 2000;

    /// <summary>What collect-results.sh appends to the error when the partial push failed.</summary>
    private const string PushFailedNote = "The partial work was not pushed.";
    /// <summary>The person's reply, as the next run gets it.</summary>
    public const int MaxAnswerChars = 4000;
    /// <summary>How many earlier answers the next run gets (the latest).</summary>
    public const int MaxAnswers = 20;
    /// <summary>
    /// The most the answers may take in the plan, in UTF-8 bytes: the plan travels in the
    /// workflow dispatch inputs, which GitHub caps at 65,535 bytes.
    /// </summary>
    public const int MaxAnswersBytes = 24 * 1024;

    /// <summary>The person replied (<c>note</c> holds the reply).</summary>
    public const string Reply = "reply";
    /// <summary>End the task.</summary>
    public const string Stop = "stop";

    /// <summary>The routing rule (as Desktop's <c>orchestrator_route</c>): the agent's question goes to a person.</summary>
    public const string RuleAgentQuestion = "agent_question";

    /// <summary>The known answer in lower case, or null.</summary>
    public static string? NormalizeAnswer(string? raw)
    {
        var a = raw?.Trim().ToLowerInvariant();
        return a is Reply or Stop ? a : null;
    }

    /// <summary>Read the runner's stop. False when the message is not one, or holds no question.</summary>
    public static bool TryRead(string? errorMessage, out string question)
    {
        question = string.Empty;
        if (errorMessage is null || !errorMessage.StartsWith(ErrorPrefix, StringComparison.Ordinal)) return false;
        question = errorMessage[ErrorPrefix.Length..].Trim();
        // collect-results.sh adds this when the push of the work so far failed; it is not
        // part of the question (the Asked event's data says nothing was lost either way).
        if (question.EndsWith(PushFailedNote, StringComparison.Ordinal))
            question = question[..^PushFailedNote.Length].TrimEnd();
        if (question.Length > MaxQuestionChars) question = question[..MaxQuestionChars];
        return question.Length > 0;
    }
}

/// <summary>The agent's question's events. Each carries the task's tags (tenant, repository, branch, session).</summary>
public static class AgentQuestionEventTypes
{
    /// <summary>
    /// The agent asked a person; the task waits for the answer (<c>data.question</c>,
    /// <c>data.routing</c>; <c>data.rerunBookmark</c> names the wait, open until answered).
    /// </summary>
    public const string Asked = "AGENT_RUN.QUESTION.ASKED";

    /// <summary>The person answered (<c>data.answer</c>: reply | stop, <c>data.requestedBy</c>).</summary>
    public const string Answered = "AGENT_RUN.QUESTION.ANSWERED";

    /// <summary>The answer came, but the next run could not be dispatched (<c>data.reason</c> = <c>not_dispatched</c>).</summary>
    public const string Escalated = "AGENT_RUN.QUESTION.ESCALATED";

    public static readonly IReadOnlyList<string> All = new[] { Asked, Answered, Escalated };

    public static string StatusFor(string type) => type switch
    {
        Asked => "started",
        Escalated => "error",
        _ => "success",
    };
}
