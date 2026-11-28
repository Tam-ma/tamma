using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.Infrastructure;

internal sealed class ShippedRules : IAcceptanceRulesResolver
{
    private static ResolvedAcceptanceRules Resolved => new(
        AcceptanceDefaults.Rules, AcceptanceRulesSource.SystemDefault, 1, "base",
        DateTimeOffset.UtcNow);

    public Task<ResolvedAcceptanceRules> ResolveAsync(
        Guid? userId, DocumentTypeKey documentType, CancellationToken ct = default)
        => Task.FromResult(Resolved);
    public Task<ResolvedAcceptanceRules> ResolveForTenantAsync(
        Guid tenantId, DocumentTypeKey documentType, CancellationToken ct = default)
        => Task.FromResult(Resolved);
    public Task<ResolvedAcceptanceRules> ResolveBaseAsync(
        Guid? userId, CancellationToken ct = default)
        => Task.FromResult(Resolved);
    public Task<ResolvedAcceptanceRules> ResolveBaseForTenantAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Resolved);
}
