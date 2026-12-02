using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Pool-level capability gate for an Elsa host. Keeps full Elsa management,
/// seeding and Studio available in Desktop cells while disabling SaaS-only
/// capabilities (GitHub Actions dispatch, ADL watchdog, remote SaaS DCB drain)
/// with typed <c>CELL.UNSUPPORTED_IN_POOL</c> results instead of stripping the engine.
/// </summary>
public interface ICellCapabilityPolicy
{
    /// <summary>Pool identifier (<c>desktop</c> | <c>saas</c> | <c>standalone</c>).</summary>
    string Pool { get; }

    /// <summary>True when <c>GitHubActionsExecutor</c> / <c>workflow_dispatch</c> is permitted.</summary>
    bool AllowsGitHubActionsDispatch { get; }

    /// <summary>True when the autonomous ADL loop watchdog is permitted.</summary>
    bool AllowsAdlWatchdog { get; }

    /// <summary>True when draining <c>tamma:events</c> to the remote SaaS <c>Tamma.Api</c> is permitted.</summary>
    bool AllowsRemoteEventDrain { get; }
}

public sealed record CellCapabilityPolicy(
    string Pool,
    bool AllowsGitHubActionsDispatch,
    bool AllowsAdlWatchdog,
    bool AllowsRemoteEventDrain) : ICellCapabilityPolicy
{
    public const string UnsupportedInPoolCode = "CELL.UNSUPPORTED_IN_POOL";

    public static CellCapabilityPolicy Standalone { get; } = new(
        Pool: "standalone",
        AllowsGitHubActionsDispatch: true,
        AllowsAdlWatchdog: true,
        AllowsRemoteEventDrain: true);

    public static CellCapabilityPolicy Saas { get; } = new(
        Pool: "saas",
        AllowsGitHubActionsDispatch: true,
        AllowsAdlWatchdog: true,
        AllowsRemoteEventDrain: true);

    public static CellCapabilityPolicy Desktop { get; } = new(
        Pool: "desktop",
        AllowsGitHubActionsDispatch: false,
        AllowsAdlWatchdog: false,
        AllowsRemoteEventDrain: false);
}

/// <summary>
/// Capability-gated <see cref="IAgentDispatchService"/> for Desktop cells: never
/// issues a network call and resolves to a typed <c>CELL.UNSUPPORTED_IN_POOL</c> result.
/// </summary>
public sealed class DesktopPoolUnsupportedAgentDispatchService : IAgentDispatchService
{
    private readonly ICellCapabilityPolicy _capabilities;

    public DesktopPoolUnsupportedAgentDispatchService(ICellCapabilityPolicy? capabilities = null)
    {
        _capabilities = capabilities ?? CellCapabilityPolicy.Desktop;
    }

    public Task<AgentDispatchResult> DispatchAsync(
        AgentExecutionRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(AgentDispatchResult.UnsupportedInPoolResult(_capabilities.Pool, "workflow_dispatch"));
}

/// <summary>
/// Capability-gated <see cref="IAgentMonitorService"/> for Desktop cells: never
/// polls GitHub Actions and resolves to a typed <c>CELL.UNSUPPORTED_IN_POOL</c> result.
/// </summary>
public sealed class DesktopPoolUnsupportedAgentMonitorService : IAgentMonitorService
{
    private readonly ICellCapabilityPolicy _capabilities;

    public DesktopPoolUnsupportedAgentMonitorService(ICellCapabilityPolicy? capabilities = null)
    {
        _capabilities = capabilities ?? CellCapabilityPolicy.Desktop;
    }

    public Task<AgentMonitorResult> MonitorAsync(
        AgentExecutionRequest request,
        DateTime dispatchedAfter,
        AgentMonitorOptions options,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new AgentMonitorResult(
            WorkflowRunId: 0,
            Status: "completed",
            Conclusion: CellCapabilityPolicy.UnsupportedInPoolCode,
            WorkflowRunUrl: string.Empty,
            DurationSeconds: 0,
            ArtifactsUrl: string.Empty));
}

/// <summary>
/// Capability-gated <see cref="IAgentResultCollectorService"/> for Desktop cells:
/// never collects GitHub Actions artifacts and returns a typed <c>CELL.UNSUPPORTED_IN_POOL</c> result.
/// </summary>
public sealed class DesktopPoolUnsupportedAgentResultCollectorService : IAgentResultCollectorService
{
    private readonly ICellCapabilityPolicy _capabilities;

    public DesktopPoolUnsupportedAgentResultCollectorService(ICellCapabilityPolicy? capabilities = null)
    {
        _capabilities = capabilities ?? CellCapabilityPolicy.Desktop;
    }

    public Task<AgentExecutionResult> CollectAsync(
        AgentExecutionRequest request,
        AgentMonitorResult monitorResult,
        CancellationToken cancellationToken = default)
        => Task.FromResult(AgentExecutionResult.UnsupportedInPoolResult(
            request.AgentProvider, _capabilities.Pool, "github_actions_collect"));
}
