using System.Security.Claims;
using Tamma.Api.Auth;
using System.Text.Json;
using Tamma.Api.Dtos.Agents;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;
using Tamma.Data;
using Tamma.Data.Repositories;
using Tamma.Data.Entities;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Agent configuration + resolver endpoints.
///
/// <c>GetConfig / UpdateConfig / ValidateConfig</c> manage the raw tenant
/// JSONB override stored in <c>agent_configs</c>. <c>ResolveAgent</c> and
/// <c>ResolveForPhase</c> produce a fully-merged <see cref="ResolvedAgentConfig"/>
/// via <see cref="IAgentResolverService"/>.
/// </summary>
public static class AgentEndpoints
{
    // -----------------------------------------------------------------------
    // Config CRUD — raw tenant override JSON
    // -----------------------------------------------------------------------

    /// <summary>Return the current tenant's agent config (or empty platform default marker).</summary>
    public static async Task<IResult> GetConfig(
        IAgentConfigRepository configRepo,
        ITenantContext tenantContext)
    {
        var config = await configRepo.GetAsync(tenantContext.TenantId);
        if (config is null)
        {
            return Results.Ok(new AgentConfigResponse(new { }, "platform-default", 0));
        }
        return Results.Ok(new AgentConfigResponse(
            JsonSerializer.Deserialize<object>(config.Config) ?? new { },
            "tenant-override",
            config.Version));
    }

    /// <summary>
    /// Upsert the tenant's agent config. Validates schema, increments
    /// version, and appends a domain event for audit.
    ///
    /// <para>
    /// Story 28-1 PR A (Decision #1): writes without a tenant context are
    /// rejected with 400. Platform defaults moved to code
    /// (<c>DefaultAgentConfig.ForRole</c>); the legacy "edit the platform
    /// default by PUTing with a null tenant" behaviour was a no-op that
    /// silently dropped the request AND emitted a false success audit
    /// event. Both lies are gone now: callers see an explicit 400 and no
    /// <c>AGENT_CONFIG.UPDATED.SUCCESS</c> hits the event store.
    /// </para>
    /// </summary>
    public static async Task<IResult> UpdateConfig(
        UpdateAgentConfigRequest req,
        IAgentConfigRepository configRepo,
        IEventRepository events,
        ITenantContext tenantContext,
        ClaimsPrincipal principal)
    {
        var configJson = JsonSerializer.Serialize(req.Config);
        // Schema-level validation before write
        var (valid, errors) = ValidateConfigShape(configJson);
        if (!valid)
        {
            return Results.BadRequest(new { valid = false, errors });
        }

        // Story 28-1 PR A: short-circuit before persistence + audit so we
        // don't poison the DCB stream with a SUCCESS event for a write that
        // never happened. Platform defaults are immutable from this surface.
        if (tenantContext.TenantId is null)
        {
            return Results.BadRequest(new
            {
                error = "no_tenant_context",
                detail = "PUT /api/v1/agents/config requires tenant context; " +
                         "platform defaults are immutable from this endpoint. " +
                         "Edit DefaultAgentConfig.ForRole in code instead.",
            });
        }

        var userGuid = principal.GetUserId();

        var saved = await configRepo.UpsertAsync(tenantContext.TenantId, configJson, userGuid);

        // Emit audit event (DCB pattern). Reachable only after a real write
        // — every emitted event corresponds to a state transition.
        await events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = "AGENT_CONFIG.UPDATED.SUCCESS",
            TenantId = tenantContext.TenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantContext.TenantId?.ToString(),
                userId = userGuid,
            }),
            Metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            }),
            Data = JsonSerializer.Serialize(new
            {
                version = saved.Version,
            }),
            CreatedAt = DateTime.UtcNow,
        });

        return Results.Ok(new AgentConfigResponse(
            JsonSerializer.Deserialize<object>(saved.Config) ?? new { },
            "tenant-override",
            saved.Version));
    }

    /// <summary>
    /// Validate the shape of a proposed config without persisting.
    /// Checks:
    /// <list type="bullet">
    ///   <item>Valid JSON (not malformed).</item>
    ///   <item>Root is an object.</item>
    ///   <item>If <c>roles</c> is present, each entry key is a valid role
    ///         (see <see cref="RolePhaseMap.ValidRoles"/>).</item>
    ///   <item>No forbidden prototype-pollution keys in role names.</item>
    /// </list>
    /// </summary>
    public static IResult ValidateConfig(ValidateConfigRequest req)
    {
        var configJson = JsonSerializer.Serialize(req.Config);
        var (valid, errors) = ValidateConfigShape(configJson);
        return Results.Ok(new { valid, errors });
    }

    // -----------------------------------------------------------------------
    // Resolver endpoints — merged (default + tenant override)
    // -----------------------------------------------------------------------

    /// <summary>
    /// GET <c>/api/v1/agents/{role}/resolve</c> — resolve the full agent
    /// config for a role with tenant override applied.
    /// </summary>
    public static async Task<IResult> ResolveAgent(
        string role,
        IAgentResolverService resolver,
        ITenantContext tenantContext)
    {
        try
        {
            var resolved = await resolver.ResolveAsync(tenantContext.TenantId, role);
            return Results.Ok(resolved);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (TammaError ex)
        {
            return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: PromptEndpoints.StatusOf(ex));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: 500);
        }
    }

    /// <summary>
    /// POST <c>/api/v1/agents/resolve-for-phase</c> — resolve the config
    /// for a specific (phase, role) pair. Body fields: <c>phase</c>,
    /// <c>role</c>.
    /// </summary>
    public static async Task<IResult> ResolveForPhase(
        ResolveForPhaseRequest req,
        IAgentResolverService resolver,
        ITenantContext tenantContext)
    {
        // The existing DTO uses (Phase, TaskType) where TaskType semantically
        // carries the role. Keeping the record shape backward-compatible.
        var role = string.IsNullOrWhiteSpace(req.TaskType) ? req.Role ?? string.Empty : req.TaskType;
        try
        {
            var resolved = await resolver.ResolveForPhaseAsync(
                tenantContext.TenantId, req.Phase, role, req.TaskOverrides);
            return Results.Ok(resolved);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (TammaError ex)
        {
            return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: PromptEndpoints.StatusOf(ex));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: 500);
        }
    }

    // -----------------------------------------------------------------------
    // Story 32-1 — first-class agent entity CRUD (/api/v1/agents)
    // -----------------------------------------------------------------------

    /// <summary>
    /// POST <c>/api/v1/agents</c> — create a first-class agent + its Version=1
    /// snapshot. <c>visibility</c> drives the gate: <c>public</c> requires the
    /// platform-admin claim (else 403); <c>private</c> derives the owner from
    /// the process mode (SaaS → tenant; single-user → user). Member-role
    /// callers are rejected by the <c>AgentManage</c> policy before reaching
    /// here; the public-write gate is enforced in-handler.
    /// </summary>
    public static async Task<IResult> CreateAgent(
        CreateAgentRequest req,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        Tamma.Api.Services.PromptStore.Published.PublishedPromptState? published = null)
    {
        if (string.IsNullOrWhiteSpace(req.Name))
        {
            return Results.BadRequest(new { error = "invalid_request", detail = "name is required." });
        }

        // Role must be a taxonomy-valid wire string (normalize legacy aliases).
        string canonicalRole;
        try
        {
            canonicalRole = AgentRoleExtensions.Parse(req.Role).ToWire();
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = "invalid_role", detail = ex.Message });
        }

        if (!TryParseVisibility(req.Visibility, out var visibility))
        {
            return Results.BadRequest(new
            {
                error = "invalid_visibility",
                detail = "visibility must be 'public' or 'private'.",
            });
        }

        var configJson = req.Config.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : req.Config.GetRawText();
        // Story 32-17 — visibility-aware validation: a public persona carrying a
        // populated prompts block is rejected (PROMPTS_NOT_ALLOWED_ON_PUBLIC)
        // before any row/event is written; private agents may carry prompts.
        var (valid, errors) = AgentConfigValidator.Validate(configJson, visibility, published);
        if (!valid)
        {
            return Results.BadRequest(new { valid = false, errors });
        }

        var agent = new Agent
        {
            Name = req.Name,
            Role = canonicalRole,
            Visibility = visibility,
        };

        if (visibility == AgentVisibility.Public)
        {
            // Public agents are platform-owned. Defence-in-depth: the route is
            // gated, but a private-owner could otherwise sneak a public create
            // through the AgentManage policy. Require platform-admin here.
            if (!IsPlatformAdmin(principal))
            {
                return Results.Json(
                    new { error = "forbidden", detail = "public agents require platform admin." },
                    statusCode: StatusCodes.Status403Forbidden);
            }
        }
        else
        {
            // Private — derive the owner from the process mode (CLAUDE.md
            // "Universal rule"). SaaS → tenant; single-user → user.
            if (tenantContext.TenantId is not Guid tid)
            {
                return Results.BadRequest(new
                {
                    error = "no_tenant_context",
                    detail = "a private agent in SaaS mode requires tenant context.",
                });
            }
            agent.OwnerTenantId = tid;
        }

        try
        {
            var created = await agents.CreateAsync(
                agent, configJson, req.Notes, principal.GetUserId());

            return Results.Created($"/api/v1/agents/{created.Id}", new CreateAgentResponse(
                created.Id, created.Name, created.Role,
                VisibilityWire(created.Visibility), StatusWire(created.Status),
                CurrentVersion: 1));
        }
        catch (TammaError ex)
        {
            return Results.BadRequest(new { error = ex.Code, detail = ex.Message });
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return Results.Conflict(new
            {
                error = "agent_name_conflict",
                detail = "an agent with this name/role already exists for this scope.",
            });
        }
    }

    /// <summary>
    /// POST <c>/api/v1/agents/{id}/versions</c> — publish a new immutable
    /// version. RBAC matches the agent's ownership (public → platform admin;
    /// private → owning tenant/user).
    /// </summary>
    public static async Task<IResult> PublishVersion(
        Guid id,
        PublishVersionRequest req,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        Tamma.Api.Services.PromptStore.Published.PublishedPromptState? published = null)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            // 404 (not 403) for an agent the caller cannot see — avoid leaking existence.
            return Results.NotFound();
        }
        if (!CanWriteAgent(agent, principal, tenantContext))
        {
            return Results.Json(
                new { error = "forbidden", detail = "not permitted to publish for this agent." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var configJson = req.Config.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : req.Config.GetRawText();
        // Story 32-17 — AC2 applies to publish-version too: validate the new
        // version's config against the EXISTING agent's visibility so a public
        // persona can't smuggle prompts in via a later version.
        var (valid, errors) = AgentConfigValidator.Validate(configJson, agent.Visibility, published);
        if (!valid)
        {
            return Results.BadRequest(new { valid = false, errors });
        }

        try
        {
            var version = await agents.PublishVersionAsync(
                id, configJson, req.Notes, principal.GetUserId());
            if (version is null)
            {
                return Results.NotFound();
            }
            return Results.Ok(new PublishVersionResponse(
                version.Id, version.Version, version.CreatedAt));
        }
        catch (TammaError ex)
        {
            return Results.BadRequest(new { error = ex.Code, detail = ex.Message });
        }
    }

    /// <summary>POST <c>/api/v1/agents/{id}/archive</c>.</summary>
    public static async Task<IResult> ArchiveAgent(
        Guid id,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            return Results.NotFound();
        }
        if (!CanWriteAgent(agent, principal, tenantContext))
        {
            return Results.Json(
                new { error = "forbidden", detail = "not permitted to archive this agent." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var archived = await agents.ArchiveAsync(id, principal.GetUserId());
        return archived is null
            ? Results.NotFound()
            : Results.Ok(new { id = archived.Id, status = StatusWire(archived.Status) });
    }

    /// <summary>
    /// GET <c>/api/agents</c> (and legacy <c>/api/v1/agents</c>) — list visible
    /// agents (all public ∪ the caller's own private). Cross-tenant private
    /// agents are never returned.
    ///
    /// <para>Story 32-2 AC5 — optional <c>?role=&amp;visibility=&amp;status=</c>
    /// filters NARROW the visibility-scoped set; they never widen it. The
    /// visibility scoping (<see cref="ResolvePrincipalScope"/> →
    /// <see cref="IAgentRepository.ListVisibleAsync"/>) runs FIRST, so a filter
    /// can only ever subset a tenant's own public ∪ own-private rows — another
    /// tenant's private agent can never surface, even with <c>visibility=private</c>.
    /// An absent/empty parameter means "no filter on that dimension". An unknown
    /// <c>role</c> → 400 (consistent with AC12's role validation); an unknown
    /// <c>visibility</c>/<c>status</c> wire string → 400.</para>
    /// </summary>
    public static async Task<IResult> ListAgents(
        IAgentRepository agents,
        ITenantAgentEnablementReader enablement,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        string? role = null,
        string? visibility = null,
        string? status = null,
        bool includeDisabled = false)
    {
        // Bind the wire params into the documented filter DTO + validate. Absent
        // / empty dimensions stay null (no filter). Validation mirrors the write
        // surface: unknown role/visibility/status → 400 before any DB read.
        var filter = new AgentListFilter(
            Role: string.IsNullOrWhiteSpace(role) ? null : role,
            Visibility: string.IsNullOrWhiteSpace(visibility) ? null : visibility,
            Status: string.IsNullOrWhiteSpace(status) ? null : status,
            IncludeDisabled: includeDisabled);

        string? roleFilter = null;
        if (filter.Role is not null)
        {
            // Normalize legacy aliases then validate against the canonical set —
            // same discipline as AC12's SelectForRole role validation.
            var canonicalRole = RolePhaseMap.NormalizeRole(filter.Role);
            if (!RolePhaseMap.ValidRoles.Contains(canonicalRole))
            {
                return Results.BadRequest(new
                {
                    error = "invalid_role",
                    detail = $"Unknown role '{filter.Role}'.",
                });
            }
            roleFilter = canonicalRole;
        }

        AgentVisibility? visibilityFilter = null;
        if (filter.Visibility is not null)
        {
            if (!TryParseVisibility(filter.Visibility, out var v))
            {
                return Results.BadRequest(new
                {
                    error = "invalid_visibility",
                    detail = "visibility must be 'public' or 'private'.",
                });
            }
            visibilityFilter = v;
        }

        AgentStatus? statusFilter = null;
        if (filter.Status is not null)
        {
            if (!TryParseStatus(filter.Status, out var s))
            {
                return Results.BadRequest(new
                {
                    error = "invalid_status",
                    detail = "status must be 'active' or 'archived'.",
                });
            }
            statusFilter = s;
        }

        var (tenantId, userId) = ResolvePrincipalScope(principal, tenantContext);
        // Visibility scoping FIRST — the filters below only NARROW this set, so
        // cross-tenant isolation is structurally preserved.
        var visible = await agents.ListVisibleAsync(tenantId, userId);

        var filtered = visible.Where(a =>
            (roleFilter is null || string.Equals(a.Role, roleFilter, StringComparison.Ordinal)) &&
            (visibilityFilter is null || a.Visibility == visibilityFilter) &&
            (statusFilter is null || a.Status == statusFilter))
            .ToList();

        // Story 32-18 — ENABLEMENT-AWARE listing. The default member view is
        // enabled(public) ∪ own-private; disabled public personas are hidden. A
        // single batch read (32-16 ListEnabledPublicAgentIdsAsync) gives the
        // enabled set; own-private agents are implicitly enabled (no row).
        var principalRecord = new Principal(tenantId, userId);
        var enabledPublicIds =
            (await enablement.ListEnabledPublicAgentIdsAsync(principalRecord)).ToHashSet();

        bool IsEnabled(Agent a) =>
            a.Visibility == AgentVisibility.Public
                ? enabledPublicIds.Contains(a.Id)
                : true; // own-private ⇒ implicitly enabled (visibility scoping already ran)

        // ?includeDisabled=true is owner/admin-only and ADDITIONALLY surfaces
        // disabled public personas (which the member view hides) with an `enabled`
        // flag per row — still subject to the visibility/status filters applied
        // above (it is NOT a literally-unfiltered catalog). Members never see
        // disabled public personas, so the flag is ignored for them.
        if (filter.IncludeDisabled && IsTenantAdminOrOwner(principal))
        {
            var full = filtered.Select(a => ToSummary(a) with { Enabled = IsEnabled(a) }).ToList();
            return Results.Ok(full);
        }

        var summaries = filtered
            .Where(IsEnabled)
            .Select(ToSummary)
            .ToList();
        return Results.Ok(summaries);
    }

    /// <summary>
    /// GET <c>/api/v1/agents/{id}</c> — a private agent not owned by the caller
    /// returns 404 (not 403, to avoid leaking existence).
    /// </summary>
    public static async Task<IResult> GetAgent(
        Guid id,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            return Results.NotFound();
        }

        var versions = await agents.ListVersionsAsync(id);
        return Results.Ok(new AgentDetail(
            agent.Id, agent.Name, agent.Role,
            VisibilityWire(agent.Visibility), StatusWire(agent.Status),
            agent.OwnerTenantId, agent.OwnerUserId, agent.CurrentVersionId,
            agent.CreatedAt, agent.UpdatedAt,
            versions.Select(v => new AgentVersionSummary(v.Id, v.Version, v.Notes, v.CreatedAt)).ToList()));
    }

    /// <summary>GET <c>/api/v1/agents/{id}/versions</c>.</summary>
    public static async Task<IResult> ListVersions(
        Guid id,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            return Results.NotFound();
        }
        var versions = await agents.ListVersionsAsync(id);
        return Results.Ok(versions
            .Select(v => new AgentVersionSummary(v.Id, v.Version, v.Notes, v.CreatedAt))
            .ToList());
    }

    /// <summary>GET <c>/api/v1/agents/{id}/versions/{version}</c>.</summary>
    public static async Task<IResult> GetVersion(
        Guid id,
        int version,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            return Results.NotFound();
        }
        var ver = await agents.GetVersionAsync(id, version);
        if (ver is null)
        {
            return Results.NotFound();
        }

        using var doc = JsonDocument.Parse(ver.ConfigJson);
        return Results.Ok(new AgentVersionDetail(
            ver.Id, ver.AgentId, ver.Version, doc.RootElement.Clone(),
            ver.Notes, ver.CreatedAt));
    }

    // -----------------------------------------------------------------------
    // Story 32-2 — entity-aware registry / resolution surface (/api/agents)
    // -----------------------------------------------------------------------

    /// <summary>
    /// GET <c>/api/agents/resolve?role=&amp;phase=</c> — resolve the EFFECTIVE
    /// first-class agent for the calling principal + role via the 32-2
    /// precedence chain. Returns the enriched <see cref="ResolvedAgentConfig"/>
    /// (carrying <c>AgentId</c>/<c>AgentVersion</c>/extended <c>Source</c>).
    /// Unknown role/phase → 400; unresolvable (no selection + no system default)
    /// → 404 with code <c>agent_resolve_no_default</c> (the fail-loud branch
    /// NEVER returns a blank config).
    /// </summary>
    public static async Task<IResult> Resolve(
        string? role,
        string? phase,
        IAgentResolverService resolver,
        string? action = null)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return Results.BadRequest(new { error = "invalid_request", detail = "role is required." });
        }

        try
        {
            // Story 32-18 — a phase (which doubles as the Epic-27 action) takes the
            // phase-eligibility path; otherwise the role-based path threads the
            // optional ?action= key to the persona prompt source.
            var resolved = string.IsNullOrWhiteSpace(phase)
                ? await resolver.ResolveForRoleAsync(role, string.IsNullOrWhiteSpace(action) ? null : action)
                : await resolver.ResolveForRoleAndPhaseAsync(phase, role);
            return Results.Ok(resolved);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = "invalid_role", detail = ex.Message });
        }
        catch (TammaError ex) when (ex.Code == AgentEventTypes.NoEnabledDefault)
        {
            // Story 32-18 — the principal has enabled no usable persona. No blank
            // config — fail loud. 404: no enabled agent resolvable for the role.
            return Results.Json(
                new { error = "agent_no_enabled_default", detail = ex.Message },
                statusCode: StatusCodes.Status404NotFound);
        }
        catch (TammaError ex) when (ex.Code == "AGENT.RESOLVE.NO_DEFAULT")
        {
            // No blank config — fail loud. 404: no agent resolvable for the role.
            return Results.Json(
                new { error = "agent_resolve_no_default", detail = ex.Message },
                statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: 500);
        }
    }

    /// <summary>
    /// PUT <c>/api/agents/role-selections/{role}</c> — select which agent serves
    /// a role for the calling principal. The target must be in (public ∪ own
    /// private) — a cross-tenant/non-existent target returns 404 (no existence
    /// leak). Member-role callers are 403'd by the <c>AgentManage</c> route
    /// policy before reaching here.
    /// </summary>
    public static async Task<IResult> SelectForRole(
        string role,
        SelectRoleRequest req,
        IAgentRegistryService registry,
        ClaimsPrincipal principal)
    {
        var canonicalRole = RolePhaseMap.NormalizeRole(role);
        if (!RolePhaseMap.ValidRoles.Contains(canonicalRole))
        {
            return Results.BadRequest(new
            {
                error = "invalid_role",
                detail = $"Unknown role '{role}'.",
            });
        }

        try
        {
            var selection = await registry.SelectForRoleAsync(
                canonicalRole, req.AgentId, principal.GetUserId());
            return Results.Ok(new AgentRoleSelectionResponse(
                selection.Role, selection.AgentId, selection.Visibility));
        }
        catch (TammaError ex) when (ex.Code == "AGENT.SELECT.NOT_FOUND")
        {
            // 404 (not 403) — never leak the existence of another tenant's agent.
            return Results.NotFound(new { error = "agent_not_found", detail = ex.Message });
        }
        catch (TammaError ex) when (ex.Code == AgentEventTypes.SelectNotEnabled)
        {
            // Story 32-18 — 409: the persona exists (it is in the catalog) but is
            // not enabled for the principal — a state conflict, not a missing
            // resource.
            return Results.Conflict(new { error = "agent_not_enabled", detail = ex.Message });
        }
        catch (TammaError ex)
        {
            return Results.BadRequest(new { error = ex.Code, detail = ex.Message });
        }
    }

    /// <summary>
    /// GET <c>/api/agents/role-selections</c> — the calling principal's current
    /// role→agent selection map.
    /// </summary>
    public static async Task<IResult> GetRoleSelections(IAgentRegistryService registry)
    {
        var selections = await registry.GetRoleSelectionsAsync();
        var response = selections.Values
            .Select(s => new AgentRoleSelectionResponse(s.Role, s.AgentId, s.Visibility))
            .OrderBy(s => s.Role, StringComparer.Ordinal)
            .ToList();
        return Results.Ok(response);
    }

    // -----------------------------------------------------------------------
    // Story 32-16 — per-tenant agent/persona enablement (catalog membership)
    // -----------------------------------------------------------------------

    /// <summary>
    /// GET <c>/api/agents/enablement</c> — the calling principal's enablement
    /// catalog view: every visible public persona with its <c>enabled</c> flag,
    /// plus own-private agents marked implicitly enabled. Reads are NOT gated —
    /// any tenant member may read (the group's <c>MemberAccess</c> gate applies).
    /// </summary>
    public static async Task<IResult> ListEnablement(ITenantAgentEnablementService svc)
    {
        var states = await svc.ListAsync();
        var response = states.Select(AgentEnablementResponse.From).ToList();
        return Results.Ok(response);
    }

    /// <summary>
    /// PUT <c>/api/agents/{agentId}/enablement</c> — enable (<c>{enabled:true}</c>)
    /// or disable (<c>{enabled:false}</c>) a public persona for the calling
    /// principal's catalog. Member-role callers are 403'd by the
    /// <c>AgentManage</c> route policy before reaching here. A target the principal
    /// cannot see → 404 (existence-leak-safe); disabling an own private/custom
    /// agent → 409.
    /// </summary>
    public static async Task<IResult> SetEnablement(
        Guid agentId,
        SetEnablementRequest req,
        ITenantAgentEnablementService svc)
    {
        try
        {
            var state = req.Enabled
                ? await svc.EnableAsync(agentId)
                : await svc.DisableAsync(agentId);
            return Results.Ok(AgentEnablementResponse.From(state));
        }
        catch (TammaError ex) when (ex.Code == "AGENT.ENABLEMENT.NOT_FOUND")
        {
            // 404 (not 403) — never leak the existence of another tenant's agent.
            return Results.NotFound(new { error = "agent_not_found", detail = ex.Message });
        }
        catch (TammaError ex) when (ex.Code == "AGENT.ENABLEMENT.PRIVATE_NOT_DISABLEABLE")
        {
            return Results.Conflict(new { error = "private_not_disableable", detail = ex.Message });
        }
        catch (TammaError ex)
        {
            return Results.BadRequest(new { error = ex.Code, detail = ex.Message });
        }
    }

    /// <summary>
    /// DELETE <c>/api/agents/{agentId}/enablement</c> — disable a public persona
    /// for the calling principal's catalog (alias for
    /// <c>PUT … {enabled:false}</c>). Same 404/409 discipline as
    /// <see cref="SetEnablement"/>.
    /// </summary>
    public static async Task<IResult> DisableEnablement(
        Guid agentId,
        ITenantAgentEnablementService svc)
    {
        try
        {
            var state = await svc.DisableAsync(agentId);
            return Results.Ok(AgentEnablementResponse.From(state));
        }
        catch (TammaError ex) when (ex.Code == "AGENT.ENABLEMENT.NOT_FOUND")
        {
            return Results.NotFound(new { error = "agent_not_found", detail = ex.Message });
        }
        catch (TammaError ex) when (ex.Code == "AGENT.ENABLEMENT.PRIVATE_NOT_DISABLEABLE")
        {
            return Results.Conflict(new { error = "private_not_disableable", detail = ex.Message });
        }
        catch (TammaError ex)
        {
            return Results.BadRequest(new { error = ex.Code, detail = ex.Message });
        }
    }

    /// <summary>
    /// POST <c>/api/agents/{id}/rollback</c> — rollback (AC 13): repoint the
    /// agent's active version at an EXISTING prior version (no new snapshot). The
    /// subsequent resolve returns that version's config. RBAC matches the agent's
    /// ownership (public → platform admin; private → owning tenant/user); same
    /// 404/403 discipline as publish.
    /// </summary>
    public static async Task<IResult> RollbackVersion(
        Guid id,
        RollbackVersionRequest req,
        IAgentRepository agents,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        var agent = await agents.GetByIdAsync(id);
        if (agent is null || !CanSeeAgent(agent, principal, tenantContext))
        {
            return Results.NotFound();
        }
        if (!CanWriteAgent(agent, principal, tenantContext))
        {
            return Results.Json(
                new { error = "forbidden", detail = "not permitted to roll back this agent." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var version = await agents.SetActiveVersionAsync(id, req.Version, principal.GetUserId());
        if (version is null)
        {
            // Agent exists (checked above) ⇒ the target version doesn't.
            return Results.NotFound(new
            {
                error = "version_not_found",
                detail = $"agent {id} has no version {req.Version}.",
            });
        }
        return Results.Ok(new PublishVersionResponse(version.Id, version.Version, version.CreatedAt));
    }

    // -----------------------------------------------------------------------
    // Story 32-1 — visibility / RBAC helpers
    // -----------------------------------------------------------------------

    private static AgentSummary ToSummary(Agent a) => new(
        a.Id, a.Name, a.Role, VisibilityWire(a.Visibility), StatusWire(a.Status),
        a.OwnerTenantId, a.OwnerUserId, a.CurrentVersionId);

    private static string VisibilityWire(AgentVisibility v)
        => v == AgentVisibility.Public ? "public" : "private";

    private static string StatusWire(AgentStatus s)
        => s == AgentStatus.Archived ? "archived" : "active";

    private static bool TryParseVisibility(string? raw, out AgentVisibility visibility)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "public": visibility = AgentVisibility.Public; return true;
            case "private": visibility = AgentVisibility.Private; return true;
            default: visibility = default; return false;
        }
    }

    private static bool TryParseStatus(string? raw, out AgentStatus status)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "active": status = AgentStatus.Active; return true;
            case "archived": status = AgentStatus.Archived; return true;
            default: status = default; return false;
        }
    }

    private static bool IsPlatformAdmin(ClaimsPrincipal principal)
        => string.Equals(
            principal.FindFirst("platformRole")?.Value, "platform_admin", StringComparison.Ordinal);

    /// <summary>
    /// Story 32-18 — true if the caller is a tenant owner/admin (or platform
    /// admin / service key), i.e. holds the <c>agents:manage</c> permission. Used
    /// to gate the <c>?includeDisabled=true</c> full-catalog list view (members
    /// never see disabled public personas). Mirrors <see cref="PermissionHandler"/>:
    /// the per-tenant <c>role</c> claim (resolved via <c>IsInRole</c> so both the
    /// bare-<c>"role"</c> bearer-JWT shape and <c>ClaimTypes.Role</c> identities
    /// match — see <c>.dev/bugs/2026-07-29-permission-handler-role-claim-mismatch.md</c>)
    /// against the <see cref="Permissions"/> matrix, an API-key
    /// <c>permission</c> claim, or the platform-admin claim.
    /// </summary>
    private static bool IsTenantAdminOrOwner(ClaimsPrincipal principal)
    {
        if (Permissions.HasPermission(principal, "agents:manage"))
        {
            return true;
        }
        var perms = principal.FindAll("permission").Select(c => c.Value).ToList();
        if (perms.Contains("agents:manage") || perms.Contains("*"))
        {
            return true;
        }
        return IsPlatformAdmin(principal);
    }

    /// <summary>
    /// Resolve the caller's private-agent principal scope from the process
    /// mode. SaaS → (tenantId, null); single-user → (null, userId).
    /// </summary>
    private static (Guid? TenantId, Guid? UserId) ResolvePrincipalScope(
        ClaimsPrincipal principal, ITenantContext tenantContext)
        => (tenantContext.TenantId, (Guid?)null);

    /// <summary>
    /// Visibility check for reads: any public agent, or a private agent owned
    /// by the caller's scope. Mirrors <c>IAgentRepository.ListVisibleAsync</c>.
    /// </summary>
    private static bool CanSeeAgent(
        Agent agent, ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        if (agent.Visibility == AgentVisibility.Public)
        {
            return true;
        }
        var (tenantId, userId) = ResolvePrincipalScope(principal, tenantContext);
        return (tenantId is not null && agent.OwnerTenantId == tenantId) ||
               (userId is not null && agent.OwnerUserId == userId);
    }

    /// <summary>
    /// Write check: public agents require platform admin; private agents
    /// require the caller to own the agent in the current scope. (Member-role
    /// callers are already 403'd by the AgentManage route policy.)
    /// </summary>
    private static bool CanWriteAgent(
        Agent agent, ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        if (agent.Visibility == AgentVisibility.Public)
        {
            return IsPlatformAdmin(principal);
        }
        var (tenantId, userId) = ResolvePrincipalScope(principal, tenantContext);
        return (tenantId is not null && agent.OwnerTenantId == tenantId) ||
               (userId is not null && agent.OwnerUserId == userId);
    }

    private static bool IsUniqueViolation(Microsoft.EntityFrameworkCore.DbUpdateException ex)
        => ex.InnerException is Npgsql.PostgresException pg &&
           pg.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation;

    // -----------------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Schema- AND semantic-level validation. Returns (valid, errors).
    /// Tolerant of empty configs (valid — fall through to platform defaults).
    ///
    /// <para>Story 32-1 — the rules were extracted into the shared
    /// <see cref="AgentConfigValidator"/> so the legacy <c>config</c> surface
    /// and the new Epic 32 agent-version surface validate identically (Finding
    /// 014 provider regex / budget range / ReDoS / prototype-pollution guards
    /// apply to both). This thin shim preserves the existing call sites.</para>
    /// </summary>
    private static (bool Valid, string[] Errors) ValidateConfigShape(string configJson)
        => AgentConfigValidator.Validate(configJson);
}
