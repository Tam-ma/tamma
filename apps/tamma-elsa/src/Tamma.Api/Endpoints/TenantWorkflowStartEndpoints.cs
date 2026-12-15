using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Auth;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Core.Deploy;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Workflows a tenant may start through
/// <c>POST /api/workflows/definitions/{definitionId}/start</c>. Closed list:
/// anything not named here (control-plane workflows such as
/// <c>create-tenant</c>, <c>delete-tenant</c>, <c>clean-up-failed-tenant</c>,
/// <c>rotate-secret</c>, <c>hourly-analytics-rollup</c>, internal child
/// workflows, and unknown ids) is refused with 403. Platform admins start
/// those through the platform-only Elsa proxy. Every workflow here takes its
/// repository from the <c>repository</c> input, which the route authorizes.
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
        "design-proposal",
        "adr-authoring",
        "mentorship",
        "backlog-prioritization",
        // Story 41-31 — roll production back to the last known-good release (the run itself
        // asks a person and checks effect:deploy.rollback before anything runs).
        "emergency-rollback",
        // Story 41-22 — run an incident: diagnosis, response plan, an approved rollback when the
        // plan asks for one (through emergency-rollback, which always waits for a person), and
        // a postmortem.
        "incident-response",
        // Story 41-11 — triage the repository's open tech-debt and known-issue issues now,
        // instead of waiting for the scheduled run.
        "tech-debt-triage",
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
///   <item>A <c>repository</c> (<c>owner/name</c>) is required and must pass
///     <see cref="IWorkflowInitiationAuthorizer"/> for the caller (the same
///     check chat-started workflows use) ⇒ otherwise 403.
///     <c>repositoryUrl</c> is refused so a second repository can't ride
///     along.</item>
/// </list>
/// </summary>
public static class TenantWorkflowStartEndpoints
{
    private const string TenantIdKey = "tenantId";
    private const string RepositoryKey = "repository";
    private const string RepositoryUrlKey = "repositoryUrl";
    private const string BaseBranchKey = "baseBranch";
    private const string SingleIssueCycle = "single-issue-cycle";
    private const string TargetRefKey = "targetRef";
    private const string BadRefKey = "badRef";
    private const string IncidentResponseDefinitionId = "incident-response";

    public static async Task<IResult> Start(
        string definitionId,
        [FromBody] TenantWorkflowStartRequest? body,
        ITenantContext tenantContext,
        ClaimsPrincipal user,
        IWorkflowInitiationAuthorizer authorizer,
        IElsaWorkflowService elsa,
        IInstallationRepository installations,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Forbidden("tenant_required");
        if (user.GetUserId() is not Guid userId || userId == Guid.Empty)
            return Forbidden("user_required");

        if (string.IsNullOrEmpty(definitionId) || !TenantStartableWorkflows.Allowed.Contains(definitionId))
            return Forbidden("workflow_not_startable");

        var input = new Dictionary<string, object>(StringComparer.Ordinal);
        string? repository = null;
        foreach (var (key, value) in body?.Input ?? [])
        {
            if (string.Equals(key, TenantIdKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTenant(value, tenantId))
                    return Forbidden("tenant_mismatch");
                continue;
            }
            if (string.Equals(key, RepositoryUrlKey, StringComparison.OrdinalIgnoreCase))
                return Forbidden("repository_url_not_allowed");
            if (string.Equals(key, RepositoryKey, StringComparison.OrdinalIgnoreCase))
            {
                var repo = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(repo) || (repository is not null && repository != repo))
                    return Forbidden("repository_invalid");
                repository = repo;
                continue;
            }
            input[key] = value;
        }
        if (repository is null)
            return Forbidden("repository_required");

        // Story 41-31 — an explicit rollback target, and the bad release (badRef), must each be a
        // commit SHA, tag or branch name, because both reach a tool-enabled prompt. Refuse it here
        // with a clear error; the workflow checks it again for its other callers (chat, other
        // workflows), and always waits for a person. Story 41-22 — incident-response passes badRef
        // on to emergency-rollback, so its badRef is checked the same way.
        var checksTarget = definitionId == EmergencyRollback.DefinitionId;
        if (checksTarget || definitionId == IncidentResponseDefinitionId)
        {
            foreach (var (key, value) in input.Where(kv => string.Equals(kv.Key, BadRefKey, StringComparison.OrdinalIgnoreCase)
                || (checksTarget && string.Equals(kv.Key, TargetRefKey, StringComparison.OrdinalIgnoreCase))))
            {
                var target = value is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString()
                    : value is JsonElement { ValueKind: JsonValueKind.Null } ? null
                    : "\u0000";
                if (!EmergencyRollback.IsValidTargetRef(target))
                    return Results.Json(new { error = "target_ref_invalid" }, statusCode: StatusCodes.Status400BadRequest);
            }
        }

        var decision = await authorizer.AuthorizeAsync(userId, tenantId, repository, definitionId, ct)
            .ConfigureAwait(false);
        if (!decision.Allowed)
            return Forbidden("repository_not_authorized");

        input[TenantIdKey] = tenantId.ToString("D");
        input[RepositoryKey] = repository;

        // Story 18-4 AC5: a single-issue run started without a base branch (the onboarding
        // first run, a manual start) uses the installation's default branch. The ADL loop
        // reads the settings itself on every pass (SelectWorkItemActivity).
        // A null or blank baseBranch counts as not given.
        foreach (var key in input.Keys.Where(k => string.Equals(k, BaseBranchKey, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (input[key] is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined }
                || (input[key] is JsonElement { ValueKind: JsonValueKind.String } e && string.IsNullOrWhiteSpace(e.GetString())))
                input.Remove(key);
        }
        if (definitionId == SingleIssueCycle && !input.Keys.Any(k => string.Equals(k, BaseBranchKey, StringComparison.OrdinalIgnoreCase)))
        {
            var settings = await InstallationSettingsEndpoints.ResolveForRepoAsync(installations, tenantId, repository)
                .ConfigureAwait(false);
            if (settings.DefaultBranch is { } branch)
                input[BaseBranchKey] = branch;
        }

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
