using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// Abstraction for executing an AI agent on a supported cloud runner.
/// </summary>
public interface IAgentExecutor
{
    /// <summary>
    /// Execute the agent and return the result. This is a potentially
    /// long-running operation (minutes). Implementations must honour
    /// <paramref name="cancellationToken"/>.
    /// </summary>
    Task<AgentExecutionResult> ExecuteAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The execution mode recorded on results and historic events.
    /// </summary>
    string Mode { get; }
}
