using System.Text.Json;

namespace Tamma.Api.Services.GitHub;

/// <summary>
/// Result of a GitHub App installation callback (OAuth return after install).
/// </summary>
public sealed record CallbackResult(
    bool Success,
    Guid? InstallationEntityId,
    long InstallationId,
    Guid? TenantId,
    string? ErrorReason);

/// <summary>
/// Result of dispatching a GitHub webhook payload to the appropriate handler.
/// <see cref="TaskId"/> is populated when the dispatcher deferred the event to
/// the task queue (push, issues, pull_request); null for inline-handled or
/// skipped events.
/// </summary>
public sealed record WebhookResult(
    string EventType,
    string? Action,
    bool Skipped,
    Guid? TaskId = null);

/// <summary>
/// Orchestrates GitHub App installation lifecycle:
///   • OAuth callback when a user completes the install flow
///   • Webhook events for installation + installation_repositories
///
/// Persists state via <see cref="Tamma.Data.Repositories.IInstallationRepository"/>
/// and emits audit events via <see cref="Tamma.Data.Repositories.IEventRepository"/>.
/// </summary>
public interface IInstallationRouterService
{
    /// <summary>
    /// Links an installation to the organization the caller proved they may manage (the endpoint checks the
    /// signed state and the role). It is linked only when GitHub confirms that this person installed it or
    /// owns its account, and never when it is linked to another organization. The installation's key and the
    /// repository secrets are issued after that.
    /// </summary>
    /// <returns>When refused, <c>ErrorReason</c> is <c>not_confirmed</c>, <c>linked_elsewhere</c>,
    /// <c>unknown_user</c> or <c>tenant_not_found</c>.</returns>
    Task<CallbackResult> HandleCallbackAsync(long installationId, int? setupActionId, Guid callingUserId, Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Dispatch a verified webhook payload to the appropriate handler.
    /// Unknown events return <c>skipped = true</c>.
    /// </summary>
    /// <param name="eventType">Value of the <c>X-GitHub-Event</c> header.</param>
    /// <param name="payload">Decoded JSON payload.</param>
    Task<WebhookResult> HandleWebhookAsync(string eventType, JsonElement payload);

    /// <summary>
    /// Every verified GitHub webhook names its repository by GitHub's id and its current name. This
    /// registers the repository when it has no row, and follows its new name. A name it had before is not
    /// taken, so an old, late or repeated webhook changes nothing; that is also why it runs for a delivery
    /// that was already handled. It never throws.
    /// </summary>
    /// <param name="verifiedTenantId">The organization whose own secret verified the webhook, if one did.</param>
    Task FollowRepositoriesAsync(string eventType, JsonElement payload, Guid? verifiedTenantId = null);
}
