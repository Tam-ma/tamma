using Tamma.Core.Documents.Policy;
using Tamma.Data;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// The dial an agent's tool calls are decided under: the tenant's own setting (its base
/// acceptance rules), read once by an async caller and passed to
/// <see cref="IToolLoopAutonomyGate.Evaluate(string, string?, int)"/>. Port of Tamma Desktop
/// #595, where requirements and completion-check turns ran under a dial nobody set.
/// </summary>
public interface IToolLoopDialSource
{
    /// <summary>
    /// The ambient tenant's dial, the shipped dial when there is no tenant (nothing to read,
    /// as <c>AutonomyGateService</c> does), or <c>null</c> when the read failed (a database
    /// timeout included). A caller treats <c>null</c> as "decide nothing automatically" (fail
    /// closed): no grant, no remembered answer, no ask.
    /// </summary>
    Task<int?> ResolveAsync(CancellationToken ct);
}

/// <summary>Reads the dial from the tenant's base acceptance rules.</summary>
public sealed class TenantToolLoopDialSource(
    IAcceptanceRulesResolver rules, ITenantContext tenant, ILogger<TenantToolLoopDialSource> logger)
    : IToolLoopDialSource
{
    public async Task<int?> ResolveAsync(CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return AcceptanceDefaults.DefaultAutonomyLevel;
        try
        {
            var resolved = await rules.ResolveBaseForTenantAsync(tenantId, ct).ConfigureAwait(false);
            return resolved.Rules.AutonomyLevel;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "The tenant's dial could not be read (tenant {TenantId}); its tool calls are not allowed automatically.",
                tenantId);
            return null;
        }
    }
}
