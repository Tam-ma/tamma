using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Unhealthy while any tenant's runner-channel records cannot be saved
/// (<see cref="RunnerRecordHealth.AnyFailing"/>): nothing is allowed automatically for that tenant's
/// runner until its records are saved again, so monitoring sees the outage on <c>/health</c>. Healthy again
/// once every tenant's queued records are saved. Not on the readiness probe: the state is the
/// database's, and pulling the pod out of service would not bring it back. Names no tenant,
/// session or call.
/// </summary>
public sealed class RunnerApprovalRecordsHealthCheck(RunnerRecordHealth health) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(health.AnyFailing
            ? new HealthCheckResult(context.Registration?.FailureStatus ?? HealthStatus.Unhealthy,
                "Runner channel records cannot be saved: no tool call is approved automatically until they are.")
            : HealthCheckResult.Healthy("Runner channel records are being saved."));
}
