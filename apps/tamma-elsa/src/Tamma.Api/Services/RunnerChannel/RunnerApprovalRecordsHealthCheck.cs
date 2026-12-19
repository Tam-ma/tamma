using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Unhealthy while the runner channel's records cannot be saved
/// (<see cref="RunnerChannelSocketHost.RecordsFailing"/>): clear allows of runner tool calls are
/// refused until a record is saved again, so monitoring sees the outage on <c>/health</c>. Healthy
/// again at the first saved record. Not on the readiness probe: the state is the database's, and
/// pulling the pod out of service would not bring it back. Names no tenant, session or call.
/// </summary>
public sealed class RunnerApprovalRecordsHealthCheck(RunnerChannelSocketHost host) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(host.RecordsFailing
            ? new HealthCheckResult(context.Registration?.FailureStatus ?? HealthStatus.Unhealthy,
                "Runner channel records cannot be saved: automatic tool approvals are refused until one is.")
            : HealthCheckResult.Healthy("Runner channel records are being saved."));
}
