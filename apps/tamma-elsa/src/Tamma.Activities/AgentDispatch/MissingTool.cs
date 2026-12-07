using System.Text;

namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// A program the agent needed and could not install (port of tamma-desktop #538). The runner
/// tells the agent to install a missing program into the checkout first and, only when it
/// cannot, to end its reply with <c>MISSING_TOOL: &lt;program&gt; — &lt;why&gt;</c>. The runner
/// stops the run with failure kind <see cref="Models.AgentFailureKinds.MissingTool"/> and the
/// error <c>missing-tool: &lt;program&gt; — &lt;why&gt;</c>, which this reads. Tamma then asks
/// the person once (<see cref="WaitForAgentRunActivity"/>): skip the checks that need the
/// program, use an alternative, or stop.
/// </summary>
public static class MissingTool
{
    /// <summary>How the runner's error message for this stop begins.</summary>
    public const string ErrorPrefix = "missing-tool:";

    public const int MaxProgramChars = 80;
    public const int MaxWhyChars = 400;
    /// <summary>The person's words for an alternative, as the next run gets them.</summary>
    public const int MaxNoteChars = 1000;

    /// <summary>Skip the checks that need the program; the next run reports them as not applicable.</summary>
    public const string Skip = "skip";
    /// <summary>Do it another way; the person's words reach the next run.</summary>
    public const string Alternative = "alternative";
    /// <summary>End the task as failed.</summary>
    public const string Stop = "stop";

    public static readonly IReadOnlyList<string> Choices = new[] { Skip, Alternative, Stop };

    /// <summary>Why a second missing program after the answer is not asked about.</summary>
    public const string AfterAnswerReason = "missing_tool_after_answer";
    /// <summary>No answer came before the hold ran out.</summary>
    public const string NoAnswerReason = "no_answer";
    /// <summary>The answer came, but the next run could not be dispatched.</summary>
    public const string NotDispatchedReason = "not_dispatched";

    private static readonly string[] Separators = { " — ", " – ", " -- ", " - " };

    /// <summary>The known answer in lower case, or null.</summary>
    public static string? NormalizeAnswer(string? raw)
    {
        var a = raw?.Trim().ToLowerInvariant();
        return a is Skip or Alternative or Stop ? a : null;
    }

    /// <summary>
    /// Read the runner's stop. False when the message is not one, or names no program.
    /// </summary>
    public static bool TryRead(string? errorMessage, out string program, out string why)
    {
        program = string.Empty;
        why = string.Empty;
        if (errorMessage is null || !errorMessage.StartsWith(ErrorPrefix, StringComparison.Ordinal)) return false;
        var rest = errorMessage[ErrorPrefix.Length..];
        // The runner asks for an em dash; an agent may write another dash.
        var (dash, width) = (-1, 0);
        foreach (var separator in Separators)
        {
            var at = rest.IndexOf(separator, StringComparison.Ordinal);
            if (at >= 0 && (dash < 0 || at < dash)) (dash, width) = (at, separator.Length);
        }
        var name = dash < 0 ? rest : rest[..dash];
        program = NormalizeProgram(OneLine(name, 400));
        why = dash < 0 ? string.Empty : OneLine(rest[(dash + width)..], MaxWhyChars);
        return program.Length > 0;
    }

    /// <summary>
    /// One name for a program however the agent spelled it: <c>npx wrangler</c>,
    /// <c>pnpm dlx wrangler</c>, <c>yarn dlx wrangler</c>, <c>bunx wrangler</c>,
    /// <c>wrangler@4</c>, <c>./node_modules/.bin/wrangler</c> and <c>wrangler dev</c> are all
    /// <c>wrangler</c>.
    /// </summary>
    public static string NormalizeProgram(string raw)
    {
        var words = OneLine(raw, 400).Trim('`', '"', '\'', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count >= 2 && words[0] is "pnpm" or "yarn" && words[1] == "dlx") words.RemoveRange(0, 2);
        else if (words.Count >= 1 && words[0] is "npx" or "bunx" or "pnpx") words.RemoveAt(0);
        // Flags of the runner itself (npx --yes wrangler).
        while (words.Count > 0 && words[0].StartsWith('-')) words.RemoveAt(0);
        if (words.Count == 0) return string.Empty;

        var name = words[0].Trim('`', '"', '\'');
        name = name[(name.LastIndexOf('/') + 1)..];
        var at = name.IndexOf('@');
        if (at > 0) name = name[..at];
        return Cap(name, MaxProgramChars);
    }

    /// <summary>One line: control characters become spaces, runs of spaces one, capped.</summary>
    public static string OneLine(string? text, int cap)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(Math.Min(text.Length, cap * 2));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length > cap * 2) break;
        }
        return Cap(sb.ToString(), cap);
    }

    private static string Cap(string s, int cap)
    {
        if (s.Length <= cap) return s;
        var end = cap - 1;
        if (char.IsHighSurrogate(s[end - 1])) end--; // never half a character
        return s[..end] + "…";
    }
}

/// <summary>
/// The missing-program question's events (port of tamma-desktop #538). Each carries the
/// task's tags (tenant, repository, branch, session), like the provider-limit events.
/// </summary>
public static class MissingToolEventTypes
{
    /// <summary>
    /// The agent could not install a program; the task waits for the person's answer
    /// (<c>data.program</c>, <c>data.why</c>, <c>data.choices</c>; <c>data.rerunBookmark</c>
    /// names the wait, open until <c>data.holdUntil</c>).
    /// </summary>
    public const string Asked = "AGENT_RUN.MISSING_TOOL.ASKED";

    /// <summary>The person answered (<c>data.answer</c>, <c>data.note</c>, <c>data.requestedBy</c>).</summary>
    public const string Answered = "AGENT_RUN.MISSING_TOOL.ANSWERED";

    /// <summary>
    /// The question ends without a run that has the program: missing again after the answer,
    /// so no second question (<c>data.reason</c> = <c>missing_tool_after_answer</c>); no answer
    /// before the hold ran out (<c>no_answer</c>); or the next run could not be dispatched
    /// (<c>not_dispatched</c>).
    /// </summary>
    public const string Escalated = "AGENT_RUN.MISSING_TOOL.ESCALATED";

    public static readonly IReadOnlyList<string> All = new[] { Asked, Answered, Escalated };

    public static string StatusFor(string type) => type switch
    {
        Asked => "started",
        Escalated => "error",
        _ => "success",
    };
}
