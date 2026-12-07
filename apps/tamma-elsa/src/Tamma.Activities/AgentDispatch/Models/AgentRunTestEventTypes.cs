namespace Tamma.Activities.AgentDispatch.Models;

/// <summary>
/// The events a coding run's tests are recorded as, tagged like the run's wait events.
/// In its own <c>*EventTypes.cs</c> file so the event-name ratchet checks it.
/// </summary>
public static class AgentRunTestEventTypes
{
    /// <summary>The runner measured the project's tests for one phase of a coding run (<c>data.phase</c>).</summary>
    public const string Measured = "AGENT_RUN.TESTS.MEASURED";

    /// <summary>The runner's red and green checks. Status <c>error</c> for a refused red or failed green, <c>partial</c> when unverified.</summary>
    public const string Checked = "AGENT_RUN.TESTS.CHECKED";

    /// <summary>
    /// Final acceptance's verify run: whether the runner showed one exact string at runtime
    /// (<c>data.id</c>, <c>data.outcome</c>, the runs). Never the string itself. Status
    /// <c>success</c> when proven, <c>error</c> when not proven or not written in the added code,
    /// <c>partial</c> when the tests could not show it.
    /// </summary>
    public const string ExactStringChecked = "AGENT_RUN.EXACT_STRING.CHECKED";

    /// <summary>The event status for one exact string's check.</summary>
    public static string StatusFor(AgentExactCheck check) => check.Outcome switch
    {
        "proven" => "success",
        "not_proven" or "no_literal" => "error",
        _ => "partial",
    };

    /// <summary>
    /// The event status for a check: refused or failed is an error; success only when red and
    /// green both passed; anything else (unverified, or a run that stopped before green was
    /// checked) is partial.
    /// </summary>
    public static string StatusFor(AgentTestCheck check)
        => check.Red?.Outcome == "refused" || check.Green?.Outcome == "failed" ? "error"
            : check.Red?.Outcome == "passed" && check.Green?.Outcome == "passed" ? "success"
            : "partial";
}
