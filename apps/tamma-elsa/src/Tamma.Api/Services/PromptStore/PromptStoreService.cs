using System.Text.RegularExpressions;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Core;
using Tamma.Core.Text;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.PromptStore;

/// <summary>
/// Source layer from which a resolved prompt was produced.
///
/// <para>Story 27-18 — the generic <c>action-default</c> tier is GONE.
/// Resolution is exactly <c>override → system default → TammaError</c>; there is
/// no <c>UserActionDefault</c> / <c>SystemActionDefault</c> / <c>TenantActionDefault</c>
/// source any more.</para>
/// </summary>
public enum PromptSource
{
    /// <summary>User's <c>role-action</c> override (single-user mode).</summary>
    UserOverride,
    /// <summary>System default for a specific role+action pair.</summary>
    SystemRoleAction,
    /// <summary>Tenant's <c>role-action</c> override (SaaS mode, Story 27-2).</summary>
    TenantOverride,
}

/// <summary>
/// A resolved prompt template bundled with its source layer.
/// </summary>
/// <param name="Version">The override's version, or the published prompt's.</param>
/// <param name="SystemPromptSha256">The hash of the published role system prompt, when <paramref name="SystemPrompt"/>
/// is that text. A second request of the same LLM call passes it back to get the same text
/// (<see cref="PromptStoreService.UseSystemPrompt"/>).</param>
public sealed record ResolvedPrompt(
    string Role,
    string Action,
    string Template,
    string SystemPrompt,
    IReadOnlyList<string> Variables,
    bool EnableTools,
    int MaxTokens,
    PromptSource Source,
    int Version = 1,
    string? SystemPromptSha256 = null);

/// <summary>
/// Rendering result for a template — the substituted text and any variables
/// that could not be resolved (either missing from the map or over size limit).
/// </summary>
public sealed record RenderResult(string Rendered, IReadOnlyList<string> Unresolved);

/// <summary>
/// Rendering result combining system and user prompt halves.
/// </summary>
public sealed record RenderedPromptPair(
    string SystemPrompt,
    string UserPrompt,
    IReadOnlyList<string> Unresolved);

/// <summary>
/// Input record for upsert operations.
/// </summary>
public sealed record UpsertPromptInput(
    string Template,
    string? SystemPrompt = null,
    IReadOnlyList<string>? Variables = null,
    bool? EnableTools = null,
    int? MaxTokens = null);

/// <summary>
/// Prompt resolution service implementing the fail-loud role+action resolution
/// and 2-layer role-system fallback defined in <c>CLAUDE.md</c> /
/// SPEC §3, §7 (<c>docs/superpowers/specs/2026-05-18-role-action-taxonomy-and-resolution-design.md</c>).
/// <para>
/// <b>Story 27-18.</b> Resolution order for <c>(userId, role, action)</c> follows
/// EXACTLY one chain — there is NO generic action-default tier and NO empty/plain
/// terminal fallback:
/// </para>
/// <list type="number">
///   <item>User's role+action override → if exists, use it.</item>
///   <item>System default role+action template → if exists, use it.</item>
///   <item>Otherwise → throw <see cref="TammaError"/>. A taxonomy-valid
///         <c>(role, action)</c> with no override and no system default is a hard
///         error, never a silent empty/degraded prompt (SPEC §7).</item>
/// </list>
/// <para>
/// Resolution order for system prompt <c>(userId, role)</c>:
/// </para>
/// <list type="number">
///   <item>User's role system prompt override → if exists, use it.</item>
///   <item>System default role system prompt.</item>
/// </list>
/// </summary>
public sealed class PromptStoreService
{
    /// <summary>
    /// Maximum size of a single variable value (100,000 characters). A longer value is
    /// cut to this length and ends with a <see cref="TruncationMarker"/> line, so the
    /// model sees the start of the input and knows the rest is missing.
    /// </summary>
    public const int MaxVariableValueLength = 100_000;

    /// <summary>
    /// The line appended to a variable value cut at <see cref="MaxVariableValueLength"/>.
    /// <c>{0}</c> is the original length, <c>{1}</c> the number of characters kept.
    /// </summary>
    public const string TruncationMarker = "\n[truncated: this input was {0} characters long; only the first {1} are shown]";

    /// <summary>Maximum size of the rendered template (1 MB).</summary>
    public const int MaxTemplateLength = 1_000_000;

    private static readonly Regex VariablePattern = new(
        @"\{\{([^}]{1,64})\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The published prompts cannot be used now: none were read yet, or the file of this one is missing or bad.</summary>
    public const string UnavailableCode = "PROMPT.STORE.UNAVAILABLE";

    private readonly IPromptRepository _repository;
    private readonly PromptEventsService? _events;
    private readonly PublishedPromptState _published;
    private readonly IKeptPrompts? _kept;
    private PublishedPromptSet? _set;
    private (string Role, string Sha256)? _systemPrompt;

    /// <summary>
    /// All DCB audit events are emitted from here, not from the endpoint handlers, so a caller
    /// that is not HTTP gets the same audit trail.
    /// </summary>
    public PromptStoreService(IPromptRepository repository, PromptEventsService events, PublishedPromptState published, IKeptPrompts kept)
        : this(repository, published, events, kept) { }

    /// <summary>For unit tests without an event repository.</summary>
    internal PromptStoreService(IPromptRepository repository, PublishedPromptState published, PromptEventsService? events = null, IKeptPrompts? kept = null)
    {
        _repository = repository;
        _published = published;
        _events = events;
        _kept = kept;
    }

    // -----------------------------------------------------------------------
    // The published prompts
    // -----------------------------------------------------------------------

    /// <summary>The set this request uses: the one that was active when it first needed it. A refresh does not change it.</summary>
    private PublishedPromptSet PublishedSet => _set ??= _published.Active ?? throw Unavailable("No prompts were read from the prompt store yet.", null);

    /// <summary>
    /// This request belongs to an LLM call that already uses this role system prompt. When a refresh came in
    /// between, the earlier text is read from the kept prompts.
    /// </summary>
    public void UseSystemPrompt(string role, string sha256) => _systemPrompt = (role, sha256);

    /// <summary>Null when the store has no such prompt.</summary>
    private PublishedPrompt? FindPublished(string role, string action)
        => PublishedSet.Find(role, action)
           ?? (PublishedSet.Lists(role, action) ? throw Unavailable("The prompt's file in the prompt store is missing or bad.", $"{role}/{action}") : null);

    /// <summary>For a prompt that needs one: a role without a system prompt is an error, never an empty text.</summary>
    private async Task<PublishedPrompt> PublishedSystemAsync(string role)
        => await FindPublishedSystemAsync(role) ?? throw Unavailable("The prompt store has no system prompt for this role.", $"{role}/{PublishedPrompt.SystemName}");

    /// <summary>Null when the store lists none for this role.</summary>
    private async Task<PublishedPrompt?> FindPublishedSystemAsync(string role)
    {
        var name = $"{role}/{PublishedPrompt.SystemName}";
        if (_systemPrompt is not { } earlier || earlier.Role != role || PublishedSet.FindSystem(role)?.Sha256 == earlier.Sha256)
            return FindPublished(role, PublishedPrompt.SystemName);
        var bytes = _kept is null ? null : await _kept.FindSystemPromptAsync(PublishedSet.Store, role, earlier.Sha256, CancellationToken.None);
        return bytes is not null && Tamma.FlowStore.StoreText.Sha256Of(bytes) == earlier.Sha256
               && PublishedPrompt.Read(name, earlier.Sha256, bytes) is { } prompt
            ? prompt
            : throw Unavailable("The role system prompt this call started with is not kept.", name);
    }

    private static TammaError Unavailable(string message, string? prompt) => new(
        UnavailableCode, prompt is null ? message : $"{message} ({prompt})",
        new Dictionary<string, object?> { ["prompt"] = prompt }, retryable: true, severity: TammaErrorSeverity.High);

    /// <summary>The published prompt with its role's system prompt, or the hard error when the store has none.</summary>
    private async Task<ResolvedPrompt> ResolvePublishedAsync(string role, string action, Guid? userId, Guid? tenantId, string? systemOverride)
    {
        // No fallback tier: fail loud (Story 27-18 / SPEC §7).
        var prompt = FindPublished(role, action) ?? throw NoPromptError(role, action, userId, tenantId);
        var system = string.IsNullOrWhiteSpace(systemOverride) ? await PublishedSystemAsync(role) : null;
        return new ResolvedPrompt(
            Role: role,
            Action: action,
            Template: prompt.Body,
            SystemPrompt: system?.Body ?? systemOverride!,
            Variables: prompt.Variables,
            EnableTools: prompt.EnableTools,
            MaxTokens: prompt.MaxTokens,
            Source: PromptSource.SystemRoleAction,
            Version: prompt.Version,
            SystemPromptSha256: system?.Sha256);
    }

    // -----------------------------------------------------------------------
    // Resolution
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolve the prompt for a (<paramref name="userId"/>, <paramref name="role"/>, <paramref name="action"/>)
    /// tuple following the fail-loud chain: user override → system default →
    /// <see cref="TammaError"/>. There is no action-default tier and no
    /// empty/plain terminal — a <c>(role, action)</c> with neither an override
    /// nor a system default is a hard error (SPEC §7, Story 27-18).
    /// </summary>
    /// <exception cref="TammaError">
    /// No user override and no system default for <c>(role, action)</c>.
    /// </exception>
    public async Task<ResolvedPrompt> ResolveRoleActionAsync(Guid? userId, string role, string action)
    {
        // Layer 1: user's role+action override
        if (userId is not null)
        {
            var userOverride = await _repository.GetAsync(userId, "role-action", role, action);
            if (userOverride is not null)
            {
                return ToResolved(role, action, userOverride, PromptSource.UserOverride);
            }
        }

        // Layer 2: the published prompt
        return await ResolvePublishedAsync(role, action, userId, tenantId: null, systemOverride: null);
    }

    /// <summary>
    /// Resolve the role system prompt (role identity preamble) for a user.
    /// Falls through to the shipped system default if the user has no override.
    /// </summary>
    public async Task<string?> ResolveRoleSystemAsync(Guid? userId, string role)
    {
        if (userId is not null)
        {
            var userOverride = await _repository.GetAsync(userId, "role-system", role, null);
            if (userOverride is not null)
            {
                return userOverride.Template;
            }
        }

        return (await FindPublishedSystemAsync(role))?.Body;
    }

    // -----------------------------------------------------------------------
    // Mutations (scope = role-action)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Upsert a user role+action override. Returns the persisted entity and
    /// a <c>wasCreated</c> flag. DCB audit events (<c>PROMPT.CREATED.SUCCESS</c> /
    /// <c>PROMPT.UPDATED.SUCCESS</c>) are emitted from within this method (IMP-2).
    /// </summary>
    public async Task<(PromptOverride Entity, bool WasCreated)> UpsertRoleActionAsync(
        Guid? userId,
        Guid? tenantId,
        string role,
        string action,
        UpsertPromptInput input)
    {
        var (saved, wasCreated) = await _repository.UpsertAsync(new PromptOverride
        {
            UserId = userId,
            TenantId = tenantId,
            Scope = "role-action",
            Role = role,
            Action = action,
            Template = input.Template,
            SystemPrompt = input.SystemPrompt,
            Variables = input.Variables?.ToArray() ?? Array.Empty<string>(),
            EnableTools = input.EnableTools ?? false,
            MaxTokens = input.MaxTokens ?? 4096,
        });

        // IMP-2: emit DCB event from the service layer so any future non-HTTP
        // caller (CLI tool, Elsa activity, admin script) gets a full audit trail.
        if (_events is not null)
        {
            var emitData = new Dictionary<string, object?>
            {
                ["templateLength"] = saved.Template.Length,
                ["enableTools"]    = saved.EnableTools,
                ["maxTokens"]      = saved.MaxTokens,
            };
            if (wasCreated)
                await _events.EmitCreatedAsync(tenantId, userId, role, action, emitData);
            else
                await _events.EmitUpdatedAsync(tenantId, userId, role, action, emitData);
        }

        return (saved, wasCreated);
    }

    /// <summary>
    /// Delete a user role+action override. Emits <c>PROMPT.RESET.SUCCESS</c>
    /// on success (IMP-2 — audit trail from the service layer).
    /// </summary>
    public async Task<bool> DeleteRoleActionAsync(Guid? userId, string role, string action)
    {
        var deleted = await _repository.DeleteAsync(userId, "role-action", role, action);

        if (deleted && _events is not null)
            await _events.EmitResetAsync(null, userId, role, action);

        return deleted;
    }

    // -----------------------------------------------------------------------
    // Mutations (scope = role-system)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Upsert a user role-system (identity preamble) override. Emits
    /// <c>PROMPT.CREATED.SUCCESS</c> or <c>PROMPT.UPDATED.SUCCESS</c> from
    /// within this method (IMP-2).
    /// </summary>
    public async Task<(PromptOverride Entity, bool WasCreated)> UpsertRoleSystemAsync(
        Guid? userId,
        Guid? tenantId,
        string role,
        UpsertPromptInput input)
    {
        var (saved, wasCreated) = await _repository.UpsertAsync(new PromptOverride
        {
            UserId = userId,
            TenantId = tenantId,
            Scope = "role-system",
            Role = role,
            Action = null,
            Template = input.Template,
            SystemPrompt = input.SystemPrompt,
            Variables = input.Variables?.ToArray() ?? Array.Empty<string>(),
            EnableTools = input.EnableTools ?? false,
            MaxTokens = input.MaxTokens ?? 4096,
        });

        // IMP-2: emit DCB event from the service layer (action = "" matches the
        // pre-refactor endpoint convention for role-system scope).
        if (_events is not null)
        {
            var emitData = new Dictionary<string, object?>
            {
                ["scope"]          = "role-system",
                ["templateLength"] = saved.Template.Length,
            };
            if (wasCreated)
                await _events.EmitCreatedAsync(tenantId, userId, role, string.Empty, emitData);
            else
                await _events.EmitUpdatedAsync(tenantId, userId, role, string.Empty, emitData);
        }

        return (saved, wasCreated);
    }

    /// <summary>
    /// Delete a user role-system override. Emits <c>PROMPT.RESET.SUCCESS</c>
    /// on success (IMP-2 — audit trail from the service layer).
    /// </summary>
    public async Task<bool> DeleteRoleSystemAsync(Guid? userId, string role)
    {
        var deleted = await _repository.DeleteAsync(userId, "role-system", role, null);

        if (deleted && _events is not null)
            await _events.EmitResetAsync(null, userId, role, string.Empty);

        return deleted;
    }

    // -----------------------------------------------------------------------
    // Listing
    // -----------------------------------------------------------------------

    public Task<List<PromptOverride>> ListUserOverridesAsync(Guid? userId)
        => _repository.ListAsync(userId);

    // =======================================================================
    // SaaS-mode resolution (Story 27-2)
    //
    // The single-user methods above are keyed on <c>userId</c>. SaaS-mode
    // methods are keyed on <c>tenantId</c> — tenant_admin owns the team's
    // overrides, member users read them without edit access. There is
    // intentionally NO per-user override layer on top of tenant overrides
    // (CLAUDE.md "Prompt Store Architecture / Resolution Order — SaaS mode").
    // The two surfaces are PARALLEL, not layered.
    //
    // =======================================================================

    /// <summary>
    /// Resolve the prompt for a (<paramref name="tenantId"/>, <paramref name="role"/>, <paramref name="action"/>)
    /// tuple following the SaaS-mode fail-loud chain (Story 27-18 / SPEC §7):
    /// <list type="number">
    ///   <item>Tenant's role+action override → if exists, use it.</item>
    ///   <item>System default role+action → if exists, use it.</item>
    ///   <item>Otherwise → throw <see cref="TammaError"/>. No action-default tier,
    ///         no empty/plain terminal.</item>
    /// </list>
    /// <para>Method name carries the <c>ForTenant</c> suffix instead of
    /// overloading on parameter type — the user-scoped variant takes
    /// <c>Guid? userId</c>, and a non-null <c>Guid</c> binds to BOTH the
    /// nullable overload and a same-named <c>Guid</c> overload (the latter
    /// always wins by C# overload-resolution rules), which would route
    /// every existing single-user-mode call site to the SaaS path.
    /// Distinct names keep the two surfaces unambiguous.</para>
    /// </summary>
    /// <exception cref="TammaError">
    /// No tenant override and no system default for <c>(role, action)</c>.
    /// </exception>
    public async Task<ResolvedPrompt> ResolveRoleActionForTenantAsync(Guid tenantId, string role, string action)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));

        // Layer 1: tenant's role+action override
        var tenantOverride = await _repository.GetByTenantAsync(tenantId, "role-action", role, action);
        if (tenantOverride is not null)
        {
            // An override that sets no system prompt keeps the role's system prompt
            // (the tenant's own, else the shipped one). The shared input and output
            // rules live there, so an override of the task text must not drop them.
            var resolved = ToResolved(role, action, tenantOverride, PromptSource.TenantOverride);
            if (!string.IsNullOrWhiteSpace(resolved.SystemPrompt)) return resolved;
            var tenantRole = await _repository.GetByTenantAsync(tenantId, "role-system", role, null);
            if (tenantRole is not null) return resolved with { SystemPrompt = tenantRole.Template };
            var published = await PublishedSystemAsync(role);
            return resolved with { SystemPrompt = published.Body, SystemPromptSha256 = published.Sha256 };
        }

        // Layer 2: system default role+action. The system prompt follows its own
        // resolution order: the tenant's role system prompt override, else the shipped one.
        var tenantSystem = await _repository.GetByTenantAsync(tenantId, "role-system", role, null);
        return await ResolvePublishedAsync(role, action, userId: null, tenantId, tenantSystem?.Template);
    }

    /// <summary>
    /// Resolve the role system prompt (role identity preamble) for a tenant.
    /// SaaS-mode 2-layer fallback:
    /// <list type="number">
    ///   <item>Tenant's role-system override → if exists, use it.</item>
    ///   <item>System default role system prompt.</item>
    /// </list>
    /// </summary>
    public async Task<string?> ResolveRoleSystemForTenantAsync(Guid tenantId, string role)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));

        var tenantOverride = await _repository.GetByTenantAsync(tenantId, "role-system", role, null);
        if (tenantOverride is not null)
        {
            return tenantOverride.Template;
        }

        return (await FindPublishedSystemAsync(role))?.Body;
    }

    /// <summary>
    /// The role's system prompt for a caller that cannot go on without one: the tenant's own, else the published
    /// <c>role/_system</c>. An old role name is read as the role it stands for (<see cref="RolePhaseMap.NormalizeRole"/>).
    /// </summary>
    /// <exception cref="TammaError">
    /// The store has none for this role (<c>PROMPT.RESOLVE.NO_DEFAULT</c>) or cannot be used now
    /// (<see cref="UnavailableCode"/>). The message names the role.
    /// </exception>
    public async Task<string> RequireRoleSystemAsync(Guid? tenantId, string role)
    {
        role = RolePhaseMap.NormalizeRole(role);
        string? text;
        try
        {
            text = tenantId is { } tenant
                ? await ResolveRoleSystemForTenantAsync(tenant, role)
                : (await FindPublishedSystemAsync(role))?.Body;
        }
        catch (TammaError ex) when (ex.Code == UnavailableCode)
        {
            throw Unavailable($"No system prompt for role '{role}': {ex.Message}", null);
        }
        return string.IsNullOrWhiteSpace(text) ? throw NoPromptError(role, PublishedPrompt.SystemName, userId: null, tenantId) : text;
    }

    /// <summary>
    /// Upsert a tenant role+action override. Emits <c>PROMPT.CREATED.SUCCESS</c> /
    /// <c>PROMPT.UPDATED.SUCCESS</c> from within this method (IMP-2).
    /// <para><c>actingUserId</c> records WHO inside the tenant performed the
    /// edit (audit trail) — only tenant_owner / tenant_admin should reach
    /// here; the API layer enforces RBAC via the <c>settings:manage</c>
    /// permission (members get 403).</para>
    /// </summary>
    public async Task<(PromptOverride Entity, bool WasCreated)> UpsertRoleActionForTenantAsync(
        Guid tenantId,
        Guid? actingUserId,
        string role,
        string action,
        UpsertPromptInput input)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));

        var (saved, wasCreated) = await _repository.UpsertAsync(new PromptOverride
        {
            UserId = null,           // SaaS-mode row: principal_xor → tenant_id only
            TenantId = tenantId,
            Scope = "role-action",
            Role = role,
            Action = action,
            Template = input.Template,
            SystemPrompt = input.SystemPrompt,
            Variables = input.Variables?.ToArray() ?? Array.Empty<string>(),
            EnableTools = input.EnableTools ?? false,
            MaxTokens = input.MaxTokens ?? 4096,
        }, actingUserId);

        // IMP-2: emit DCB event from the service layer.
        if (_events is not null)
        {
            var emitData = new Dictionary<string, object?>
            {
                ["templateLength"] = saved.Template.Length,
                ["enableTools"]    = saved.EnableTools,
                ["maxTokens"]      = saved.MaxTokens,
            };
            if (wasCreated)
                await _events.EmitCreatedAsync(tenantId, actingUserId, role, action, emitData);
            else
                await _events.EmitUpdatedAsync(tenantId, actingUserId, role, action, emitData);
        }

        return (saved, wasCreated);
    }

    /// <summary>
    /// Delete a tenant role+action override. Emits <c>PROMPT.RESET.SUCCESS</c>
    /// on success (IMP-2).
    /// </summary>
    public async Task<bool> DeleteRoleActionForTenantAsync(Guid tenantId, string role, string action, Guid? actingUserId = null)
    {
        var deleted = await _repository.DeleteByTenantAsync(tenantId, "role-action", role, action);

        if (deleted && _events is not null)
            await _events.EmitResetAsync(tenantId, actingUserId, role, action);

        return deleted;
    }

    /// <summary>
    /// Upsert a tenant role-system override. Emits <c>PROMPT.CREATED.SUCCESS</c> /
    /// <c>PROMPT.UPDATED.SUCCESS</c> from within this method (IMP-2).
    /// </summary>
    public async Task<(PromptOverride Entity, bool WasCreated)> UpsertRoleSystemForTenantAsync(
        Guid tenantId,
        Guid? actingUserId,
        string role,
        UpsertPromptInput input)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));

        var (saved, wasCreated) = await _repository.UpsertAsync(new PromptOverride
        {
            UserId = null,
            TenantId = tenantId,
            Scope = "role-system",
            Role = role,
            Action = null,
            Template = input.Template,
            SystemPrompt = input.SystemPrompt,
            Variables = input.Variables?.ToArray() ?? Array.Empty<string>(),
            EnableTools = input.EnableTools ?? false,
            MaxTokens = input.MaxTokens ?? 4096,
        }, actingUserId);

        // IMP-2: emit DCB event from the service layer (action = "" mirrors the
        // pre-refactor endpoint convention for role-system scope).
        if (_events is not null)
        {
            var emitData = new Dictionary<string, object?>
            {
                ["scope"]          = "role-system",
                ["templateLength"] = saved.Template.Length,
            };
            if (wasCreated)
                await _events.EmitCreatedAsync(tenantId, actingUserId, role, string.Empty, emitData);
            else
                await _events.EmitUpdatedAsync(tenantId, actingUserId, role, string.Empty, emitData);
        }

        return (saved, wasCreated);
    }

    /// <summary>
    /// Delete a tenant role-system override. Emits <c>PROMPT.RESET.SUCCESS</c>
    /// on success (IMP-2).
    /// </summary>
    public async Task<bool> DeleteRoleSystemForTenantAsync(Guid tenantId, string role, Guid? actingUserId = null)
    {
        var deleted = await _repository.DeleteByTenantAsync(tenantId, "role-system", role, null);

        if (deleted && _events is not null)
            await _events.EmitResetAsync(tenantId, actingUserId, role, string.Empty);

        return deleted;
    }

    /// <summary>
    /// List every tenant-scoped override row for <paramref name="tenantId"/>.
    /// Equivalent of <see cref="ListUserOverridesAsync"/> for SaaS mode —
    /// member users hit this through GET /api/prompts to see what their
    /// tenant_admin has customised.
    /// </summary>
    public Task<List<PromptOverride>> ListTenantOverridesAsync(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Tenant id required.", nameof(tenantId));
        return _repository.ListByTenantAsync(tenantId);
    }

    // -----------------------------------------------------------------------
    // Rendering (static — pure functions)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Render a single template by single-pass {{variable}} substitution.
    /// A value longer than <see cref="MaxVariableValueLength"/> is cut to that length
    /// and ends with a <see cref="TruncationMarker"/> line (see <see cref="TruncateValue"/>);
    /// it is never left as a literal placeholder. A line in a value that reads as the
    /// retry-feedback heading is kept only when the builder wrote it (see
    /// <see cref="PromptFeedbackHeading"/>); any other copy is marked as text from the input.
    /// The resulting text is truncated at <see cref="MaxTemplateLength"/>.
    /// </summary>
    public static RenderResult Render(string template, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(template))
        {
            return new RenderResult(string.Empty, Array.Empty<string>());
        }

        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var trustedFeedbackIds = PromptFeedbackHeading.ParseTrustedIds(
            variables.TryGetValue(PromptFeedbackHeading.TrustedIdsVariable, out var ids) ? ids : null);

        var replaced = VariablePattern.Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            // The builder's feedback ids are proof, not text: they never reach the model.
            if (key == PromptFeedbackHeading.TrustedIdsVariable) return string.Empty;
            if (!variables.TryGetValue(key, out var value))
            {
                unresolved.Add(key);
                return match.Value;
            }
            return EscapeBlockClosers(TruncateValue(PromptFeedbackHeading.Neutralise(value, trustedFeedbackIds)));
        });

        if (replaced.Length > MaxTemplateLength)
        {
            replaced = replaced[..MaxTemplateLength];
        }

        return new RenderResult(replaced, unresolved.ToArray());
    }

    /// <summary>
    /// A block's closing line in any spacing or case (<c>[/work_item]</c>, <c>[ / WORK_ITEM ]</c>).
    /// </summary>
    private static readonly Regex BlockCloser = new(
        @"\[\s*/\s*([A-Za-z_]+)\s*\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Port of tamma-desktop #637: prompts put each input in a named block
    /// (<c>[work_item]</c> … <c>[/work_item]</c>) whose contents the role prompts call data. A
    /// value that carried a closing line ended its block early, and the text after it read as
    /// the task's own words. Every closing line in a value becomes <c>[\/name]</c>, so the
    /// template's own closing lines are the only ones; the value is otherwise kept. Pure.
    /// </summary>
    public static string EscapeBlockClosers(string value) =>
        value.IndexOf('[') < 0 ? value : BlockCloser.Replace(value, m => $"[\\/{m.Groups[1].Value}]");

    /// <summary>
    /// A variable value as it goes into a prompt: unchanged up to
    /// <see cref="MaxVariableValueLength"/> characters; past that, the first
    /// <see cref="MaxVariableValueLength"/> characters (one fewer when the cut would split
    /// a surrogate pair) followed by the <see cref="TruncationMarker"/> line. Pure.
    /// </summary>
    public static string TruncateValue(string value)
    {
        if (value.Length <= MaxVariableValueLength) return value;
        var keep = MaxVariableValueLength;
        if (char.IsHighSurrogate(value[keep - 1])) keep--;
        return value[..keep] + string.Format(
            System.Globalization.CultureInfo.InvariantCulture, TruncationMarker, value.Length, keep);
    }

    /// <summary>
    /// Render the combined system + user template halves, merging the unresolved
    /// variable sets without duplication.
    /// </summary>
    public static RenderedPromptPair RenderFull(
        string systemTemplate,
        string userTemplate,
        IReadOnlyDictionary<string, string> variables)
    {
        var system = Render(systemTemplate, variables);
        var user = Render(userTemplate, variables);

        var combined = new HashSet<string>(system.Unresolved, StringComparer.Ordinal);
        foreach (var v in user.Unresolved)
        {
            combined.Add(v);
        }

        return new RenderedPromptPair(system.Rendered, user.Rendered, combined.ToArray());
    }

    /// <summary>For the prompts the server itself calls: the value each must show, or the model would answer without seeing it.</summary>
    private static readonly Dictionary<(string Role, string Action), string> RequiredVariables = new()
    {
        [("orchestrator", "decide-acceptance")] = "request",
        [("orchestrator", "decide-escalation")] = "lineage",
        [("orchestrator", "summarize-conversation")] = "messages",
    };

    /// <summary>Why a template cannot be used: it is blank, or leaves out a value it must show. Null when it can be.</summary>
    public static string? WhyUnusable(string role, string? action, string? template)
        => string.IsNullOrWhiteSpace(template) ? "The template is blank."
            : action is not null && RequiredVariables.TryGetValue((role, action), out var name) && !template.Contains($"{{{{{name}}}}}", StringComparison.Ordinal)
                ? $"The template must contain {{{{{name}}}}}."
                : null;

    // -----------------------------------------------------------------------
    // Render + emit (IMP-2)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolve, render, and emit <c>PROMPT.RENDERED.SUCCESS</c> in one call.
    /// The endpoint delegates here so the DCB audit event for a render is emitted
    /// from the service layer rather than the handler body (IMP-2 pattern).
    /// </summary>
    /// <param name="systemPrompt">The system prompt that is sent in place of the resolved one (the
    /// tenant's chosen agent has its own). It is rendered and checked the same way.</param>
    /// <exception cref="TammaError">
    /// No override and no system default for <c>(role, action)</c> — same as
    /// <see cref="ResolveRoleActionAsync"/> — or a prompt that cannot be used (<see cref="WhyUnusable"/>, or blank once rendered).
    /// </exception>
    public async Task<(ResolvedPrompt Resolved, RenderedPromptPair Rendered)> RenderRoleActionAsync(
        Guid? userId,
        Guid? tenantId,
        string role,
        string action,
        IReadOnlyDictionary<string, string> variables,
        string? systemPrompt = null)
    {
        if (tenantId is not Guid tid || tid == Guid.Empty)
            throw new InvalidOperationException("Rendering a prompt requires a tenant.");
        var resolved = await ResolveRoleActionForTenantAsync(tid, role, action);
        if (!string.IsNullOrWhiteSpace(systemPrompt)) resolved = resolved with { SystemPrompt = systemPrompt };

        // A required variable without a value fails here, before any model call. The published
        // prompt names them, also when the tenant replaced its text; the server's own prompts
        // are in RequiredVariables.
        var required = _published.Active?.Find(role, action)?.Required ?? Array.Empty<string>();
        if (RequiredVariables.TryGetValue((role, action), out var own)) required = required.Append(own).ToArray();
        var unfilled = required.Where(name => !variables.TryGetValue(name, out var v) || string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal).ToList();
        if (unfilled.Count > 0) throw MissingVariables(role, action, tenantId, unfilled);

        // An optional variable the template declares but this caller did not send renders as
        // an empty string: one prompt can have several callers and not every caller has every
        // input. It still counts as unresolved, so the audit event and the response report it.
        var missing = resolved.Variables.Where(name => !variables.ContainsKey(name)).ToList();
        var effective = variables;
        if (missing.Count > 0)
        {
            var filled = new Dictionary<string, string>(variables);
            foreach (var name in missing) filled[name] = string.Empty;
            effective = filled;
        }

        var rendered = RenderFull(
            systemTemplate: resolved.SystemPrompt,
            userTemplate:   resolved.Template,
            variables:      effective);
        // A placeholder nobody declared or filled would reach the model as a literal {{name}}.
        if (rendered.Unresolved.Count > 0) throw MissingVariables(role, action, tenantId, rendered.Unresolved);
        var problem = WhyUnusable(role, action, resolved.Template)
            ?? (string.IsNullOrWhiteSpace(rendered.UserPrompt) || string.IsNullOrWhiteSpace(rendered.SystemPrompt) ? "The rendered prompt is blank." : null);
        if (problem is not null) throw NoPromptError(role, action, userId, tenantId, problem);
        if (missing.Count > 0)
        {
            rendered = rendered with
            {
                Unresolved = rendered.Unresolved.Concat(missing).Distinct(StringComparer.Ordinal).ToArray(),
            };
        }

        // IMP-2: emit the render audit event from the service layer.
        if (_events is not null)
        {
            await _events.EmitRenderedAsync(
                tenantId,
                userId,
                role,
                action,
                variableCount:    variables.Count,
                unresolvedCount:  rendered.Unresolved.Count);
        }

        return (resolved, rendered);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Build the fail-loud <see cref="TammaError"/> for a <c>(role, action)</c>
    /// that resolved past every override layer with no system default. Carries
    /// the scope keys in <see cref="TammaError.Context"/> for diagnostics. The
    /// prompt store does not list the pair.
    /// </summary>
    private static TammaError NoPromptError(string role, string action, Guid? userId, Guid? tenantId, string? problem = null)
        => new(
            "PROMPT.RESOLVE.NO_DEFAULT",
            problem is not null ? $"The prompt for (role='{role}', action='{action}') cannot be used: {problem}" :
            $"No prompt available for (role='{role}', action='{action}'): no override and no system default. " +
            "Resolution is override → system default → error; there is no generic action-default fallback (Story 27-18 / SPEC §7).",
            new Dictionary<string, object?>
            {
                ["role"] = role,
                ["action"] = action,
                ["userId"] = userId,
                ["tenantId"] = tenantId,
            },
            retryable: false,
            severity: TammaErrorSeverity.High);

    /// <summary>The error code of a prompt that was called without a value it needs.</summary>
    public const string MissingVariableCode = "PROMPT.RENDER.MISSING_VARIABLE";

    /// <summary>The context key that carries the names of the missing variables.</summary>
    public const string MissingVariablesKey = "missing";

    // Names only: never a value or the prompt's text.
    private static TammaError MissingVariables(string role, string action, Guid? tenantId, IReadOnlyList<string> names)
        => new(
            MissingVariableCode,
            $"The prompt for (role='{role}', action='{action}') was called without: {string.Join(", ", names)}.",
            new Dictionary<string, object?> { ["role"] = role, ["action"] = action, ["tenantId"] = tenantId, [MissingVariablesKey] = names },
            retryable: false,
            severity: TammaErrorSeverity.High);

    private static ResolvedPrompt ToResolved(
        string role,
        string action,
        PromptOverride o,
        PromptSource source) => new(
            Role: role,
            Action: action,
            Template: o.Template,
            SystemPrompt: o.SystemPrompt ?? string.Empty,
            Variables: o.Variables,
            EnableTools: o.EnableTools,
            MaxTokens: o.MaxTokens,
            Source: source,
            Version: o.Version);
}
