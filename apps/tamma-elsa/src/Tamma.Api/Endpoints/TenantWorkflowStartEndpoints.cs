using System.Collections.Frozen;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Auth;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Core;
using Tamma.Core.Deploy;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Data;
using Tamma.Data.Entities;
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
        // Story D15-26 — live-source status-answer job (read-only gather, reconcile, computed claim check, fix-stale).
        "status-answer",
    };
}

/// <summary>
/// What a tenant member may not set when starting a run (<see cref="TenantWorkflowStartEndpoints"/>):
/// policy, which owners and admins set through the policy and config endpoints, never per run, and
/// identity the server sets. The rules a run uses are resolved on the server
/// (<see cref="RulesDocumentType"/>).
/// </summary>
public static class TenantStartPolicy
{
    /// <summary>Policy and identity inputs, refused by name (any letter case).</summary>
    public static readonly FrozenSet<string> PolicyInputNames = new[]
    {
        // who accepts and how documents are reviewed
        "acceptanceRulesJson", "panelRulesJson", "panelDecisionRule", "reviewersJson", "reviewerIds",
        "reviewerRole", "reviewWorkflowDefinitionId", "deliveryWorkflowDefinitionId", "decisionExpiryMinutes",
        // approvals, autonomy, providers, tools
        "requireDevApproval", "requireStagingApproval", "requireProdApproval",
        "autonomyLevel", "dial", "providerChain", "allowedProviders", "provider", "model",
        "enableTools", "producerEnableTools", "tools", "allowedTools",
        // the autonomous loop's configuration: which issues it picks up and who it assigns them to
        "configJson", "issueLabels", "autoLabels", "labels", "botAssignee",
        // retry budgets
        "maxBasicRetries", "maxDebugRetries",
        // identity and the lifecycle's own wiring, set by the server or the workflow
        "sessionId", "initiatedBy", "conversationId", "chatTurnId", "correlationId",
        "documentType", "producerRole", "producerAction", "producerVariablesJson", "feedbackVariableName",
        "validationContextJson", "parentDocumentId", "contextIds", "skillLevel",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Names shaped like policy, so a new policy input is refused before it is listed above.
    private static readonly Regex[] PolicyShapes =
    {
        new("rules?(json)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^require.*approval$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("autonom", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("provider|model", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("tools?$|enabletools", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("config", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("approv|reviewer|decider|acceptor", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("definitionid$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("expir|retr(y|ies)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("labels?$|assignee", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    };

    /// <summary>Whether a start input is policy or identity a tenant member may not set.</summary>
    public static bool IsPolicyInput(string key)
        => PolicyInputNames.Contains(key) || PolicyShapes.Any(p => p.IsMatch(key));

    /// <summary>
    /// The workflows that read <c>acceptanceRulesJson</c>, and the document type their rules are for.
    /// The server resolves the tenant's rules for that type and passes them to the run.
    /// </summary>
    public static readonly FrozenDictionary<string, DocumentTypeKey> RulesDocumentType =
        new Dictionary<string, DocumentTypeKey>(StringComparer.Ordinal)
        {
            ["issue-decomposition"] = DocumentTypeKey.Decomposition,
            ["plan-generation"] = DocumentTypeKey.Plan,
            ["research"] = DocumentTypeKey.Findings,
            ["design-proposal"] = DocumentTypeKey.Design,
            ["adr-authoring"] = DocumentTypeKey.Prose,
            ["backlog-prioritization"] = DocumentTypeKey.BacklogOrdering,
        }.ToFrozenDictionary(StringComparer.Ordinal);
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
///   <item>Policy and identity inputs (<see cref="TenantStartPolicy"/>: acceptance rules,
///     approvals, the loop's configuration, labels and assignee, retry budgets, the decision
///     expiry, session and correlation ids) ⇒ 403 naming every one, recorded as
///     <see cref="StartRefusedEvent"/>, and nothing starts. Owners and admins set policy through
///     the policy and config endpoints, never per run.</item>
///   <item>A workflow that reads acceptance rules gets the tenant's own rules for its document
///     type (<see cref="TenantStartPolicy.RulesDocumentType"/>), resolved on the server. With no
///     tenant rule the workflow keeps its own default; if the rules can't be read ⇒ 503 and
///     nothing starts, never the shipped default in their place.</item>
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
    private const string AcceptanceRulesKey = "acceptanceRulesJson";

    /// <summary>A tenant start refused because its input set policy.</summary>
    public const string StartRefusedEvent = "WORKFLOW.START.REFUSED";

    public static async Task<IResult> Start(
        string definitionId,
        [FromBody] TenantWorkflowStartRequest? body,
        ITenantContext tenantContext,
        ClaimsPrincipal user,
        IWorkflowInitiationAuthorizer authorizer,
        IElsaWorkflowService elsa,
        IInstallationRepository installations,
        IAcceptanceRulesResolver acceptanceRules,
        IEventRepository events,
        CancellationToken ct,
        ILoggerFactory? loggers = null)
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

        // Policy is never set per run: refuse the whole start, naming every policy input. Checked
        // after authorization, so only a caller allowed to use the repository writes a refusal under it.
        var policyKeys = input.Keys.Where(TenantStartPolicy.IsPolicyInput).ToList();
        if (policyKeys.Count > 0)
        {
            var message = $"'{definitionId}' was not started: {string.Join(", ", policyKeys)} "
                + (policyKeys.Count == 1 ? "is" : "are")
                + " policy, which owners and admins set through the policy and config endpoints, not per run.";
            try
            {
                await events.AppendAsync(new DomainEvent
                {
                    Id = UuidV7.NewGuid(),
                    Type = StartRefusedEvent,
                    TenantId = tenantId,
                    Tags = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["tenantId"] = tenantId.ToString("D"),
                        ["userId"] = userId.ToString("D"),
                        ["repository"] = repository,
                    }),
                    Metadata = """{"workflowVersion":"1.0.0","eventSource":"tenant-workflow-start"}""",
                    Data = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["definitionId"] = definitionId,
                        ["repository"] = repository,
                        ["rejectedInputKeys"] = policyKeys,
                        ["reason"] = message,
                    }),
                    CreatedAt = DateTime.UtcNow,
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The refusal stands even when it can't be recorded.
                loggers?.CreateLogger(typeof(TenantWorkflowStartEndpoints)).LogError(ex,
                    "Could not record the refused start of {Definition} on {Repo}", definitionId, repository);
            }
            return Results.Json(
                new { error = "policy_input_not_allowed", rejectedInputKeys = policyKeys, message },
                statusCode: StatusCodes.Status403Forbidden);
        }

        input[TenantIdKey] = tenantId.ToString("D");
        input[RepositoryKey] = repository;

        // The tenant's own acceptance rules for the run's document type. A tenant with no rule of
        // its own (the shipped default wins) passes none, so the workflow keeps its own default, as
        // for every other start. Rules that can't be read stop the start.
        if (TenantStartPolicy.RulesDocumentType.TryGetValue(definitionId, out var documentType))
        {
            ResolvedAcceptanceRules resolved;
            try
            {
                resolved = await acceptanceRules.ResolveForTenantAsync(tenantId, documentType, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Json(
                    new { error = "acceptance_rules_unavailable", message = $"The tenant's acceptance rules for {documentType.ToWire()} could not be read, so '{definitionId}' was not started." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            if (resolved.Source != AcceptanceRulesSource.SystemDefault)
                input[AcceptanceRulesKey] = AcceptanceRulesJson.Serialize(resolved.Rules);
        }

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
