using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tamma.Activities.TechDebt;
using Tamma.Core.TechDebt;
using Tamma.Data.Abstractions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-11 — <see cref="IDebtSweepScheduleLookup"/> over the tenant schedules: true when the
/// scheduler is on and the tenant has an enabled <c>tech-debt-triage</c> schedule for the
/// repository. A schedule row while the scheduler is off never fires, so it does not count.
/// </summary>
public sealed class ScheduledDebtSweepLookup(IServiceScopeFactory scopes, IOptions<TenantScheduledTriggerOptions> options)
    : IDebtSweepScheduleLookup
{
    public async Task<bool> HasActiveSweepAsync(string tenantId, string repository, CancellationToken ct)
    {
        if (!options.Value.Enabled || !Guid.TryParse(tenantId, out var tenant) || string.IsNullOrWhiteSpace(repository))
            return false;
        using var scope = scopes.CreateScope();
        var triggers = await scope.ServiceProvider.GetRequiredService<IScheduledTriggerRepository>()
            .ListEnabledConcreteTriggersAsync(new[] { tenant }, ct).ConfigureAwait(false);
        return triggers.Any(t => t.TenantId == tenant && t.Enabled
                                 && TechDebtTriage.ScheduleCovers(t.DefinitionId, t.InputJson, repository));
    }
}
