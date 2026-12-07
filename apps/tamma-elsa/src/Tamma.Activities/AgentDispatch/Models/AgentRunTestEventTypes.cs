namespace Tamma.Activities.AgentDispatch.Models;

/// <summary>
/// The events a coding run's measured tests are recorded as (tagged like the run's wait events).
/// In its own <c>*EventTypes.cs</c> file so the event-name ratchet checks it.
/// </summary>
public static class AgentRunTestEventTypes
{
    /// <summary>The runner measured the project's tests for one phase of a coding run (<c>data.phase</c>).</summary>
    public const string Measured = "AGENT_RUN.TESTS.MEASURED";
}
