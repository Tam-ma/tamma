using Tamma.Data;

namespace Tamma.Api.Services.PromptStore;

/// <summary>A stored prompt of a role and action with the values filled in.</summary>
public sealed record StoredPromptCall(string SystemPrompt, string UserPrompt, int MaxTokens);

/// <summary>
/// Reads stored prompts for services that live longer than one request. Every call sees the current published set and the
/// tenant's current overrides, so a change is used by the next call.
/// </summary>
public interface IStoredPromptReader
{
    /// <summary>
    /// The prompt of the role and action, resolved for the tenant. Without a tenant it is the published one. Values are only
    /// put in the places the prompt names; a <c>{{name}}</c> inside a value stays as it is.
    /// </summary>
    /// <exception cref="Tamma.Core.TammaError">No prompt could be resolved.</exception>
    Task<StoredPromptCall> RenderAsync(Guid? tenantId, string role, string action, IReadOnlyDictionary<string, string> variables);

    /// <summary>The role's own system prompt, resolved for the tenant.</summary>
    /// <exception cref="Tamma.Core.TammaError">No prompt could be resolved.</exception>
    Task<string> RoleSystemAsync(Guid? tenantId, string role);
}

/// <summary>
/// <see cref="PromptStoreService"/> keeps one published set for its whole life, so each call gets its own scope, bound to
/// the call's tenant.
/// </summary>
public sealed class StoredPromptReader(IServiceScopeFactory scopes) : IStoredPromptReader
{
    public async Task<StoredPromptCall> RenderAsync(Guid? tenantId, string role, string action, IReadOnlyDictionary<string, string> variables)
    {
        await using var scope = Scope(tenantId);
        var prompts = scope.ServiceProvider.GetRequiredService<PromptStoreService>();
        if (tenantId is not null)
        {
            var (resolved, rendered) = await prompts.RenderRoleActionAsync(userId: null, tenantId, role, action, variables).ConfigureAwait(false);
            return new StoredPromptCall(rendered.SystemPrompt, rendered.UserPrompt, resolved.MaxTokens);
        }
        var published = await prompts.ResolveRoleActionAsync(userId: null, role, action).ConfigureAwait(false);
        var text = PromptStoreService.RenderFull(published.SystemPrompt, published.Template, variables);
        return new StoredPromptCall(text.SystemPrompt, text.UserPrompt, published.MaxTokens);
    }

    public async Task<string> RoleSystemAsync(Guid? tenantId, string role)
    {
        await using var scope = Scope(tenantId);
        return await scope.ServiceProvider.GetRequiredService<PromptStoreService>().RequireRoleSystemAsync(tenantId, role).ConfigureAwait(false);
    }

    private AsyncServiceScope Scope(Guid? tenantId)
    {
        var scope = scopes.CreateAsyncScope();
        if (tenantId is { } tenant) scope.ServiceProvider.GetService<ITenantContext>()?.SetTenantId(tenant);
        return scope;
    }
}
