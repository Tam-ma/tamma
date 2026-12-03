using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Services;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Workflows a tenant may start through
/// <c>POST /api/workflows/definitions/{definitionId}/start</c>. Closed list:
/// anything not named here (control-plane workflows such as
/// <c>create-tenant</c>, <c>delete-tenant</c>, <c>clean-up-failed-tenant</c>,
/// <c>rotate-secret</c>, <c>hourly-analytics-rollup</c>, internal child
/// workflows, and unknown ids) is refused with 403. Platform admins start
/// those through the platform-only Elsa proxy.
/// </summary>
public static class TenantStartableWorkflows
{
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        "adl-orchestrator",
        "single-issue-cycle",
        "issue-triage",
        "triage-item-cycle",
        "issue-decomposition",
        "plan-generation",
        "research",
        "code-review",
        "debugging",
        "design-proposal",
        "adr-authoring",
        "assessment",
        "mentorship",
        "backlog-prioritization",
    };
}

public sealed record TenantWorkflowStartRequest(Dictionary<string, JsonElement>? Input);

public sealed record TenantWorkflowStartResponse(string InstanceId);

/// <summary>
/// Tenant-scoped workflow start. Replaces tenant use of the raw Elsa proxy
/// (elsa.tamma.dev), which forwards with the engine's admin API key and so
/// cannot scope a start to the caller's tenant.
/// <list type="bullet">
///   <item>The tenant comes from the verified membership that
///     <c>TenantContextMiddleware</c> binds; none bound ⇒ 403.</item>
///   <item>Only <see cref="TenantStartableWorkflows.Allowed"/> may be started;
///     anything else ⇒ 403.</item>
///   <item>A <c>tenantId</c> in the input (any casing) that is not the
///     caller's tenant ⇒ 403. The input always carries the caller's
///     tenant as <c>tenantId</c>.</item>
/// </list>
/// </summary>
public static class TenantWorkflowStartEndpoints
{
    private const string TenantIdKey = "tenantId";

    public static async Task<IResult> Start(
        string definitionId,
        [FromBody] TenantWorkflowStartRequest? body,
        ITenantContext tenantContext,
        IElsaWorkflowService elsa)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Forbidden("tenant_required");

        if (string.IsNullOrEmpty(definitionId) || !TenantStartableWorkflows.Allowed.Contains(definitionId))
            return Forbidden("workflow_not_startable");

        var input = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in body?.Input ?? [])
        {
            if (string.Equals(key, TenantIdKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTenant(value, tenantId))
                    return Forbidden("tenant_mismatch");
                continue;
            }
            input[key] = value;
        }
        input[TenantIdKey] = tenantId.ToString("D");

        var instanceId = await elsa.StartWorkflowAsync(definitionId, input).ConfigureAwait(false);
        return Results.Accepted(value: new TenantWorkflowStartResponse(instanceId));
    }

    private static bool IsTenant(JsonElement value, Guid tenantId) =>
        value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var parsed)
        && parsed == tenantId;

    private static IResult Forbidden(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status403Forbidden);
}
