using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Tamma.Api.Auth;
using Tamma.Api.Dtos.Prompts;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Core;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Minimal-API handlers for <c>/api/prompts</c>. These are the single-line
/// delegates wired in <c>Program.cs</c>; the heavy lifting lives in
/// <see cref="PromptStoreService"/>. DCB audit events are emitted from within
/// <see cref="PromptStoreService"/>'s mutation methods (IMP-2 refactor), not
/// from the handlers here.
/// </summary>
public static class PromptEndpoints
{
    // =======================================================================
    // List
    // =======================================================================

    public static async Task<IResult> ListAll(
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        ILoggerFactory loggerFactory)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        var tenantOverrides = await store.ListTenantOverridesAsync(tenantId);
        var tenantResponse = tenantOverrides.Select(p => new PromptResponse(
            p.Role,
            p.Action,
            p.Template,
            p.SystemPrompt,
            p.Variables,
            p.EnableTools,
            p.MaxTokens,
            "tenant")).ToList();
        return Results.Ok(tenantResponse);
    }

    // =======================================================================
    // System defaults (read-only)
    // =======================================================================

    public static IResult ListSystemDefaults(PublishedPromptState published)
    {
        if (published.Active is not { } set) return Unavailable();
        return Results.Ok(new SystemDefaultsResponse(
            RoleActionTemplates: set.Prompts.Where(p => !IsSystem(p)).OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => Default(set, p)).ToList(),
            SystemPrompts: set.Prompts.Where(IsSystem).ToDictionary(p => p.Name.Split('/')[0], p => p.Body)));
    }

    public static IResult GetSystemDefault(string role, string action, PublishedPromptState published)
    {
        if (!RoleActionParsing.TryParsePrompt(role, action, published, out var parseError))
        {
            return parseError;
        }

        if (published.Active is not { } set) return Unavailable();
        if (set.Find(role, action) is { } prompt) return Results.Ok(Default(set, prompt));
        return set.Lists(role, action) ? Unavailable() : Results.NotFound(new { error = "No system default for this role/action" });
    }

    private static bool IsSystem(PublishedPrompt prompt) => prompt.Name.EndsWith("/" + PublishedPrompt.SystemName, StringComparison.Ordinal);

    private static PromptResponse Default(PublishedPromptSet set, PublishedPrompt prompt)
    {
        var name = prompt.Name.Split('/');
        return new PromptResponse(name[0], name[1], prompt.Body, set.FindSystem(name[0])?.Body, prompt.Variables.ToArray(), prompt.EnableTools, prompt.MaxTokens, "system");
    }

    /// <summary>503: the published prompts, or this one, cannot be used now. The engine tries again.</summary>
    private static IResult Unavailable() => Results.Json(
        new { error = "The prompt store's prompts are not available", code = PromptStoreService.UnavailableCode }, statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>503 while the prompts cannot be used, 404 when there is none for the role.</summary>
    internal static int StatusOf(TammaError error) => error.Code == PromptStoreService.UnavailableCode
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status404NotFound;

    private static IResult NotResolved(TammaError error) => error.Code == PromptStoreService.UnavailableCode
        ? Unavailable()
        : error.Code == PromptStoreService.MissingVariableCode
        ? Results.UnprocessableEntity(new { error = error.Message, code = error.Code })
        : Results.NotFound(new { error = "No prompt available for this role/action" });

    // =======================================================================
    // User role+action overrides
    // =======================================================================

    public static async Task<IResult> GetPrompt(
        string role,
        string action,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        PublishedPromptState published)
    {
        if (!RoleActionParsing.TryParsePrompt(role, action, published, out var parseError))
        {
            return parseError;
        }

        // Story 27-18 — resolution now throws TammaError (no override + no
        // system default) instead of returning null. At this HTTP boundary we
        // translate that into the existing 404 contract; the service still fails
        // loud internally (no silent empty/plain fallback).
        ResolvedPrompt resolved;
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            resolved = await store.ResolveRoleActionForTenantAsync(tenantId, role, action);
        }
        catch (TammaError ex)
        {
            return NotResolved(ex);
        }

        var sourceLabel = resolved.Source switch
        {
            PromptSource.UserOverride => "user",
            PromptSource.TenantOverride => "tenant",
            _ => "system",
        };

        return Results.Ok(new PromptResponse(
            resolved.Role,
            resolved.Action,
            resolved.Template,
            resolved.SystemPrompt,
            resolved.Variables.ToArray(),
            resolved.EnableTools,
            resolved.MaxTokens,
            sourceLabel));
    }

    public static async Task<IResult> UpsertPrompt(
        string role,
        string action,
        UpsertPromptRequest req,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        PublishedPromptState published)
    {
        if (!RoleActionParsing.TryCanonicalRole(role, out var roleError)) return roleError;

        if (!RoleActionParsing.TryParsePrompt(role, action, published, out var parseError))
        {
            return parseError;
        }
        if (PromptStoreService.WhyUnusable(role, action, req.Template) is { } problem)
            return Results.BadRequest(new { error = problem });

        var userId = TryGetUserId(principal);
        var input = new UpsertPromptInput(
            Template: req.Template,
            SystemPrompt: req.SystemPrompt,
            Variables: req.Variables,
            EnableTools: req.EnableTools,
            MaxTokens: req.MaxTokens);

        // IMP-2: DCB audit events are now emitted inside the store methods.
        PromptOverride saved;
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            (saved, _) = await store.UpsertRoleActionForTenantAsync(
                tenantId, userId, role, action, input);
        }
        catch (DbUpdateException dbEx) when (IsUniqueViolation(dbEx))
        {
            // Two concurrent same-key upserts race past the repository's
            // check-then-insert window → Postgres 23505. Surface as 409 so
            // the caller can retry; pre-fix this leaked as a 500.
            return Conflict();
        }

        var sourceLabel = "tenant";
        return Results.Ok(new PromptResponse(
            saved.Role,
            saved.Action,
            saved.Template,
            saved.SystemPrompt,
            saved.Variables,
            saved.EnableTools,
            saved.MaxTokens,
            sourceLabel));
    }

    /// <summary>
    /// Delete a user's role+action override. Per CLAUDE.md ("delete user
    /// override — falls back to system default"), this is semantically a
    /// reset-to-default operation; <c>PROMPT.RESET.SUCCESS</c> is emitted
    /// from within the store method (IMP-2).
    /// </summary>
    public static async Task<IResult> DeletePrompt(
        string role,
        string action,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        PublishedPromptState published)
    {
        if (!RoleActionParsing.TryCanonicalRole(role, out var roleError)) return roleError;

        if (!RoleActionParsing.TryParsePrompt(role, action, published, out var parseError))
        {
            return parseError;
        }

        var userId = TryGetUserId(principal);
        // IMP-2: DCB RESET event is emitted inside the store method.
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        var deleted = await store.DeleteRoleActionForTenantAsync(tenantId, role, action, userId);

        if (!deleted)
        {
            return Results.NotFound(new { error = "Prompt override not found" });
        }

        return Results.Ok(new { message = "Prompt override deleted" });
    }

    // =======================================================================
    // System prompt overrides (scope = role-system)
    // CLAUDE.md "Prompt Store Architecture" defines role-system overrides as
    // keyed by (userId, role) only — there is no action axis. The earlier port
    // accepted an {action} URL segment but silently ignored it (audit prompts/
    // 005); the route is now {role}-only to match the data model.
    // =======================================================================

    // IMP-2: DCB audit events for role-system upserts/deletes are emitted from
    // within the PromptStoreService methods; no events parameter here.
    public static async Task<IResult> UpsertSystemPrompt(
        string role,
        UpsertPromptRequest req,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        if (!RoleActionParsing.TryCanonicalRole(role, out var roleError)) return roleError;
        if (PromptStoreService.WhyUnusable(role, action: null, req.Template) is { } problem)
            return Results.BadRequest(new { error = problem });

        var userId = TryGetUserId(principal);
        var input = new UpsertPromptInput(
            Template: req.Template,
            SystemPrompt: req.SystemPrompt,
            Variables: req.Variables,
            EnableTools: req.EnableTools,
            MaxTokens: req.MaxTokens);

        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            await store.UpsertRoleSystemForTenantAsync(tenantId, userId, role, input);
        }
        catch (DbUpdateException dbEx) when (IsUniqueViolation(dbEx))
        {
            // Same concurrent-upsert race on the system-prompt path. 409.
            return Conflict();
        }

        return Results.Ok(new { message = "System prompt updated", scope = "role-system", role });
    }

    public static async Task<IResult> DeleteSystemPrompt(
        string role,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext)
    {
        if (!RoleActionParsing.TryCanonicalRole(role, out var roleError)) return roleError;

        var userId = TryGetUserId(principal);
        // IMP-2: DCB RESET event is emitted inside the store method.
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        var deleted = await store.DeleteRoleSystemForTenantAsync(tenantId, role, userId);

        if (!deleted)
        {
            return Results.NotFound(new { error = "System prompt override not found" });
        }

        return Results.Ok(new { message = "System prompt deleted" });
    }

    // =======================================================================
    // Render
    // =======================================================================

    // IMP-2: PROMPT.RENDERED.SUCCESS is emitted from within store.RenderRoleActionAsync;
    // the endpoint no longer injects PromptEventsService.
    public static async Task<IResult> RenderPrompt(
        string role,
        string action,
        RenderPromptRequest req,
        PromptStoreService store,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        PublishedPromptState published)
    {
        if (!RoleActionParsing.TryParsePrompt(role, action, published, out var parseError))
        {
            return parseError;
        }

        var userId = TryGetUserId(principal);

        // Ensure the role variable is always available if missing from the request.
        // 2026-08-13: variables are arbitrary JSON values on the wire (the
        // engine's produce path sends numbers) — stringify per value: strings
        // verbatim, everything else as raw JSON text.
        var variables = new Dictionary<string, string>();
        foreach (var (key, value) in req.Variables ?? new Dictionary<string, System.Text.Json.JsonElement>())
        {
            // null is no value: the variable counts as not sent.
            if (value.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined) continue;
            variables[key] = value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : value.GetRawText();
        }
        variables.TryAdd("role", role);

        // Story 27-18 — resolution fails loud; translate TammaError into the
        // existing 404 contract at this HTTP boundary.
        // IMP-2: RenderRoleActionAsync resolves, renders, and emits the audit
        // event from the service layer in one call.
        ResolvedPrompt resolved;
        RenderedPromptPair rendered;
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            (resolved, rendered) = await store.RenderRoleActionAsync(
                userId, tenantId, role, action, variables);
        }
        catch (TammaError ex)
        {
            return NotResolved(ex);
        }

        // Version is the override row's, else the published prompt's.
        // Field names match the TS RenderedPrompt contract (audit prompts/003).
        return Results.Ok(new RenderedPromptResponse(
            Role: resolved.Role,
            Action: resolved.Action,
            Version: resolved.Version,
            RenderedTemplate: rendered.UserPrompt,
            RenderedSystemPrompt: rendered.SystemPrompt,
            EnableTools: resolved.EnableTools,
            MaxTokens: resolved.MaxTokens,
            UnresolvedVariables: rendered.Unresolved.ToArray(),
            SystemPromptSha256: resolved.SystemPromptSha256));
    }

    // =======================================================================
    // Helpers
    // =======================================================================

    private static Guid? TryGetUserId(ClaimsPrincipal principal)
        => principal.GetUserId();

    /// <summary>
    /// Detects the Postgres 23505 unique-violation that surfaces when two
    /// concurrent same-key upserts race past the check-then-insert window
    /// in the repository. EF wraps the underlying Npgsql exception in a
    /// <see cref="DbUpdateException"/>. Same shape + intent as
    /// <c>ConventionStoreEndpoints.IsUniqueViolation</c>.
    /// </summary>
    internal static bool IsUniqueViolation(DbUpdateException dbEx)
        => dbEx.InnerException is Npgsql.PostgresException pgEx
           && string.Equals(pgEx.SqlState, "23505", StringComparison.Ordinal);

    /// <summary>
    /// Canonical 409 Conflict payload for the prompt-store concurrent
    /// upsert race. Mirrors the convention-store endpoint so callers see
    /// one shape across both stores.
    /// </summary>
    internal static IResult Conflict() => Results.Conflict(new
    {
        error = "Conflict — concurrent same-key upsert race; retry.",
        code = "CONCURRENT_UPSERT_CONFLICT",
    });
}
