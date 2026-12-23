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
    /// Handle the OAuth redirect after a user installs the Tamma GitHub App.
    /// Binds the installation to the calling user's active tenant when one is
    /// signed in. Audit finding 020 — when <paramref name="callingUserId"/>
    /// is null (Marketplace install with no Tamma session), the row is
    /// persisted as an orphan (TenantId = null) so the user can claim it
    /// later via the dashboard.
    /// </summary>
    /// <param name="installationId">GitHub App installation ID from the query string.</param>
    /// <param name="setupActionId">Optional GitHub <c>setup_action</c> identifier.</param>
    /// <param name="callingUserId">Authenticated user ID (from JWT claim) or null
    /// if no Tamma session was present.</param>
    Task<CallbackResult> HandleCallbackAsync(
        long installationId,
        int? setupActionId,
        Guid? callingUserId);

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
