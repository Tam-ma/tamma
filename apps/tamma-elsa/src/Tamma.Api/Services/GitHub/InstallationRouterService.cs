using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Auth;
using Tamma.Api.Services.Access;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.GitHub;

namespace Tamma.Api.Services.GitHub;

/// <summary>
/// Concrete <see cref="IInstallationRouterService"/> implementation.
///
/// Ported from the deleted TypeScript <c>installation-router</c> + webhook
/// handler under <c>packages/api</c> (removed in Epic 19 Phase 3).
/// </summary>
public sealed class InstallationRouterService : IInstallationRouterService
{
    /// <summary>
    /// Audit finding 029 — TS maintained a 60s TTL cache keyed by installation
    /// id. Webhook dispatch hit the cache on the steady-state path; only one
    /// DB lookup per minute per installation. The C# port dropped this and
    /// took a DB roundtrip per webhook (~30-50ms with the
    /// <c>.Include(i => i.Repos)</c> fan-out), regressing p99 dispatch
    /// latency under load.
    /// </summary>
    private static readonly TimeSpan InstallationCacheTtl = TimeSpan.FromSeconds(60);

    private const string InstallationApiKeyScope = "installation";
    private const string InstallationApiKeyLabel = "installation-key";

    private readonly IInstallationRepository _installations;
    private readonly IEventRepository _events;
    private readonly ITenantRepository _tenants;
    private readonly IUserRepository _users;
    private readonly IMemoryCache _cache;
    private readonly IGitHubAppInstallationReader _gitHubApp;
    private readonly IInstallationSecretsPusher _secretsPusher;
    private readonly IApiKeyRepository _apiKeys;
    private readonly IWebhookSignalRegistry? _webhookSignals;
    private readonly Tamma.Api.Services.AgentDispatch.IAgentRunResumer? _agentRunResumer;
    private readonly Tamma.Api.Services.Platforms.IGitHubInstallationBridge? _installationBridge;
    private readonly RepoAccessService? _repoAccess;
    private readonly ILogger<InstallationRouterService> _logger;
    private readonly TimeSpan _webhookWait;
    private static readonly TimeSpan WebhookPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Epic 31 P4 M2 — the Story 28-1 deferred-task write (push / issues /
    /// pull_request → <c>github.*</c> queue rows) was DELETED: no
    /// <c>ITaskHandler</c> / platform-task handler ever consumed those task
    /// types, and the plan (§6) chose the webhook-handler route for the
    /// merged-PR resume — keeping the dead enqueue would double-resume the
    /// moment someone implemented it. The <c>taskQueue</c> /
    /// <c>platformTasks</c> constructor seams went with it.
    /// </summary>
    public InstallationRouterService(
        IInstallationRepository installations,
        IEventRepository events,
        ITenantRepository tenants,
        IUserRepository users,
        IMemoryCache cache,
        IGitHubAppInstallationReader gitHubApp,
        IInstallationSecretsPusher secretsPusher,
        IApiKeyRepository apiKeys,
        ILogger<InstallationRouterService> logger,
        IWebhookSignalRegistry? webhookSignals = null,
        Tamma.Api.Services.Platforms.IGitHubInstallationBridge? installationBridge = null,
        Tamma.Api.Services.AgentDispatch.IAgentRunResumer? agentRunResumer = null,
        RepoAccessService? repoAccess = null,
        TimeSpan? webhookWait = null)
    {
        _webhookWait = webhookWait ?? TimeSpan.FromSeconds(5);
        _repoAccess = repoAccess;
        _agentRunResumer = agentRunResumer;
        _installationBridge = installationBridge;
        _installations = installations;
        _events = events;
        _tenants = tenants;
        _users = users;
        _cache = cache;
        _gitHubApp = gitHubApp;
        _secretsPusher = secretsPusher;
        _apiKeys = apiKeys;
        _webhookSignals = webhookSignals;
        _logger = logger;
    }

    private static string CacheKeyForInstallation(long installationId) =>
        $"install:{installationId}";

    private void InvalidateInstallationCache(long installationId)
    {
        _cache.Remove(CacheKeyForInstallation(installationId));
    }

    // ─── OAuth callback ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<CallbackResult> HandleCallbackAsync(
        long installationId, int? setupActionId, Guid callingUserId, Guid tenantId, CancellationToken ct = default)
    {
        var user = await _users.GetByIdAsync(callingUserId);
        if (user is null)
        {
            _logger.LogWarning(
                "Install callback rejected: unknown user {UserId} for installation {InstallationId}",
                callingUserId, installationId);
            return new CallbackResult(false, null, installationId, null, "unknown_user");
        }

        var tenant = await _tenants.GetByIdAsync(tenantId);
        if (tenant is null)
        {
            _logger.LogWarning(
                "Install callback rejected: tenant {TenantId} not found for user {UserId}",
                tenantId, callingUserId);
            return new CallbackResult(false, null, installationId, null, "tenant_not_found");
        }

        // Without App credentials GitHub can't be asked: the signed webhook then has to be enough.
        var installFetch = await _gitHubApp.GetInstallationAsync(installationId, ct);
        var details = installFetch.ServiceUnavailable ? null : installFetch.Result;

        if (installFetch.ErrorReason == "installation_not_found") return await RefuseAsync("not_confirmed");

        var linkedHere = (await _installations.GetByInstallationIdAsync(installationId))?.TenantId == tenantId;
        if (!await IsInstallerAsync(installationId, user.GitHubId, details, linkedHere ? TimeSpan.Zero : _webhookWait, ct))
            // Another admin of the organization, or a link from before the installer was stored: it stays as it is.
            return linkedHere
                ? new CallbackResult(true, null, installationId, tenantId, null)
                : await RefuseAsync("not_confirmed");

        var existing = await _installations.GetByInstallationIdAsync(installationId);
        // Moving an installation means uninstalling it and installing it again.
        if (existing?.TenantId is Guid linkedTo && linkedTo != tenantId)
            return await RefuseAsync("linked_elsewhere");

        GitHubInstallation stored;
        if (existing is null)
        {
            // A personal account, confirmed by GitHub's answer before the webhook arrived.
            stored = await _installations.CreateAsync(new GitHubInstallation
            {
                InstallationId = installationId,
                AccountLogin = details!.AccountLogin,
                AccountType = details.AccountType,
                AppId = details.AppId,
                Permissions = details.PermissionsJson,
                SuspendedAt = details.SuspendedAt,
                InstalledByGitHubId = user.GitHubId,
                TenantId = tenantId,
            });
        }
        else
        {
            existing.TenantId = tenantId;
            if (details is not null)
            {
                existing.AccountLogin = details.AccountLogin;
                existing.AccountType = details.AccountType;
                existing.AppId = details.AppId;
                existing.Permissions = details.PermissionsJson;
                existing.SuspendedAt = details.SuspendedAt;
            }
            stored = await _installations.UpsertAsync(existing);
        }
        InvalidateInstallationCache(installationId);

        // Audit finding 007 — fetch authoritative repo list when the client is
        // wired. The webhook also seeds repos from `payload.repositories` so
        // there's redundancy on both legs; in TS the callback was the
        // authoritative source.
        List<(long Id, string FullName)> listed = [];
        if (!installFetch.ServiceUnavailable)
        {
            var repoFetch = await _gitHubApp.ListInstallationReposAsync(installationId);
            if (!repoFetch.ServiceUnavailable && repoFetch.Result is not null)
                listed = repoFetch.Result.Select(r => (r.RepoId, r.FullName)).ToList();
        }
        // A webhook may have listed repositories before the installation had an organization: register those too.
        var known = await _installations.ListReposAsync(stored.Id);
        var registered = await RegisterAsync(stored, known, listed, source: RepoNameSource.Current);
        await RegisterAsync(stored, known, known
            .Where(k => k.IsActive && listed.All(l => l.Id != k.RepoId)).Select(k => (k.RepoId, k.RepoFullName)).ToList());
        foreach (var (repoId, fullName) in registered)
            await _installations.AddRepoAsync(stored.Id, repoId, fullName);

        // Epic 31 P2 (seam 14) — registry unification: an App-linked tenant
        // ALSO gets a tenant_platform_installations row so the driver plane
        // (IPlatformResolver) and the BYOK tier can see it. Idempotent;
        // failure degrades to a logged no-op (never blocks linking).
        //
        // Epic 31 review (F-high) — the bridge must run BEFORE the key
        // issuance: IssueInstallationKeyAsync pushes TAMMA_API_KEY via
        // DriverInstallationSecretsPusher, which resolves the GitHub
        // driver from exactly the row this bridge creates.
        if (_installationBridge is not null)
            await _installationBridge.EnsureBridgedAsync(tenantId, installationId);

        var keyResult = await IssueInstallationKeyAsync(stored, tenantId);

        await EmitEventAsync(
            "INSTALLATION.LINKED.SUCCESS",
            tenantId,
            new Dictionary<string, object?>
            {
                ["installationId"] = installationId,
                ["tenantId"] = tenantId,
                ["userId"] = callingUserId,
                ["setupAction"] = setupActionId,
                ["apiKeyIssued"] = keyResult.Issued,
                ["apiKeyId"] = keyResult.KeyId,
                ["reposProvisioned"] = keyResult.ReposProvisioned,
                ["reposFailed"] = keyResult.ReposFailed
            });

        _logger.LogInformation(
            "Linked GitHub installation {InstallationId} to tenant {TenantId} (user {UserId}); apiKeyIssued={Issued} reposProvisioned={Ok} reposFailed={Failed}",
            installationId, tenantId, callingUserId, keyResult.Issued, keyResult.ReposProvisioned, keyResult.ReposFailed);

        return new CallbackResult(true, stored.Id, installationId, tenantId, null);

        async Task<CallbackResult> RefuseAsync(string reason)
        {
            _logger.LogWarning(
                "GitHub installation {InstallationId} was not linked to tenant {TenantId} (user {UserId}): {Reason}",
                installationId, tenantId, callingUserId, reason);
            await EmitEventAsync("INSTALLATION.LINKED.FAILED", tenantId, new Dictionary<string, object?>
            {
                ["installationId"] = installationId,
                ["userId"] = callingUserId,
                ["reason"] = reason,
            });
            return new CallbackResult(false, null, installationId, null, reason);
        }
    }

    /// <summary>
    /// Whether GitHub says this person may manage the installation, always by GitHub's id: it is on their own
    /// account, or they are the one who installed it. The webhook that names the installer usually arrives
    /// together with the person, so it gets a few seconds.
    /// </summary>
    private async Task<bool> IsInstallerAsync(
        long installationId, long? gitHubId, GitHubAppInstallationDetails? details, TimeSpan webhookWait, CancellationToken ct)
    {
        if (gitHubId is null) return false;
        if (details is { AccountType: "User" } && details.AccountId == gitHubId) return true;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (await _installations.GetInstalledByAsync(installationId, ct) is long installer) return installer == gitHubId;
            var left = webhookWait - Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) return false;
            await Task.Delay(left < WebhookPoll ? left : WebhookPoll, ct);
        }
    }

    /// <summary>
    /// Generate a new <c>installation</c>-scope API key for the install,
    /// persist its hash/prefix on the <c>api_keys</c> table, and push the
    /// plaintext to every active repo as <c>TAMMA_API_KEY</c>. Returns a
    /// summary describing what got issued; the plaintext itself is never
    /// logged.
    /// </summary>
    private async Task<KeyIssueOutcome> IssueInstallationKeyAsync(
        GitHubInstallation install, Guid tenantId)
    {
        // Skip when a key already exists — the callback is rerunnable (the
        // user can revisit the install URL) and we don't want to mint a new
        // key on every re-link.
        var existing = (await _apiKeys.ListByOwnerAsync(install.Id.ToString()))
            .FirstOrDefault(k => string.Equals(
                k.Scope, InstallationApiKeyScope, StringComparison.OrdinalIgnoreCase)
                && k.RevokedAt is null);
        if (existing is not null)
        {
            return new KeyIssueOutcome(false, existing.Id, 0, 0);
        }

        var plaintext = GenerateInstallationKey();
        var keyHash = HashKey(plaintext);
        // 2026-08-18 — api_keys.KeyPrefix MUST be ApiKeyHasher.Prefix (12
        // chars). ApiKeyAuthHandler.ResolveByVerify filters candidates on
        // KeyPrefix EQUALITY against that 12-char value, so the 16-char slice
        // this used to store matched nothing. The key still authed on its
        // first request (the SHA-256 KeyHash lookup runs first), that success
        // rehashed the row to per-key-salted Argon2, and from the second
        // request on the only path left was the prefix filter — which could
        // never match. An installation key worked exactly once, then 401'd
        // forever.
        var keyPrefix = ApiKeyHasher.Prefix(plaintext);

        var stored = await _apiKeys.CreateAsync(new ApiKey
        {
            Scope = InstallationApiKeyScope,
            OwnerId = install.Id.ToString(),
            KeyHash = keyHash,
            KeyPrefix = keyPrefix,
            Label = InstallationApiKeyLabel,
            Permissions = Array.Empty<string>(),
            TenantId = tenantId
        });

        // Provision to every active repo; the summary is recorded in the
        // linked event either way.
        var repos = await _installations.ListReposAsync(install.Id);
        var repoTuples = (IReadOnlyList<(string Owner, string Repo)>)repos
            .Where(r => r.IsActive
                && !string.IsNullOrEmpty(r.Owner)
                && !string.IsNullOrEmpty(r.Name))
            .Select(r => (r.Owner, r.Name))
            .ToList();

        // Epic 31 P4 M4 — provisioning rides the driver plane now:
        // the tenant's resolved GitHub driver exposes ICiSecretsProvisioner
        // (per-installation credential, App token or BYOK PAT). No driver /
        // secrets surface degrades to per-repo github_client_not_configured
        // entries — the retired seam's exact degraded mode.
        var provisionResults = await _secretsPusher.PushAsync(
            tenantId, repoTuples, "TAMMA_API_KEY", plaintext);

        var ok = provisionResults.Count(r => r.Success);
        var failed = provisionResults.Count - ok;

        return new KeyIssueOutcome(true, stored.Id, ok, failed);
    }

    private sealed record KeyIssueOutcome(
        bool Issued, Guid? KeyId, int ReposProvisioned, int ReposFailed);

    // 2026-08-18 — the wire format and its SHA-256 storage form have exactly
    // one owner (ApiKeyHasher). The hand-rolled copies these replaced were
    // byte-identical, but a local copy is how the KeyPrefix above drifted.
    private static string GenerateInstallationKey() => ApiKeyHasher.NewKey();

    private static string HashKey(string plaintext) => ApiKeyHasher.Hash(plaintext);

    // ─── Webhook dispatch ───────────────────────────────────────────────────

    public async Task<WebhookResult> HandleWebhookAsync(string eventType, JsonElement payload)
    {
        var action = TryGetString(payload, "action");

        switch (eventType)
        {
            case "installation":
                return await HandleInstallationEventAsync(payload, action);

            case "installation_repositories":
                return await HandleInstallationRepositoriesEventAsync(payload, action);

            case "repository" when action is "renamed" or "transferred":
                return await HandleRepositoryRenamedAsync(payload, action);

            case "installation_target" when action is "renamed":
                return await HandleAccountRenamedAsync(payload, action);

            // Story 40-3 — durable resume of a suspended WaitForAgentRunActivity
            // from the agent_run_waits row (any pod, no ambient tenant), plus the
            // Story 19-3 AC-7 in-process fast path. Non-matching workflow_runs
            // (not Tamma-dispatched) fall through to Skipped.
            case "workflow_run":
                return await HandleWorkflowRunEventAsync(payload, action);

            // Epic 31 P4 M2 — push / issues / pull_request are NO LONGER
            // deferred to the task queue: the enqueue was a dead write (no
            // handler ever consumed github.* task types) and the merged-PR
            // resume now rides the 31-7 webhook-handler route
            // (PrMergedWebhookHandler → PrMergedResumeEndpoint). Deleting the
            // enqueue — rather than implementing it — prevents a future
            // double-resume (plan §6). These events now fall through to
            // Skipped like every other unhandled type.
            default:
                _logger.LogDebug(
                    "Webhook event {Event} (action={Action}) skipped (not handled)",
                    LogSanitizer.Clean(eventType), LogSanitizer.Clean(action));
                return new WebhookResult(eventType, action, Skipped: true);
        }
    }

    /// <summary>
    /// Story 40-3 (AC2) / Story 19-3 AC-7 — act on an incoming <c>workflow_run.completed</c>.
    /// <list type="number">
    ///   <item><b>Durable path (correctness).</b> <see cref="Tamma.Api.Services.AgentDispatch.IAgentRunResumer"/>
    ///     matches the pending <c>agent_run_waits</c> row by (installation, repo, head_branch) under
    ///     the principal it resolves FROM THE INSTALLATION — this path is tenant-free, no ambient
    ///     tenant is bound — and resumes the persisted engine bookmark.</item>
    ///   <item><b>Fast path (optional).</b> The in-process <see cref="IWebhookSignalRegistry"/> wakes a
    ///     co-hosted legacy <c>AgentMonitorService</c> waiter, if one is parked here.</item>
    /// </list>
    /// Skipped when the action is not <c>completed</c>, the payload is unreadable, or neither
    /// path matched (not every workflow_run is Tamma-dispatched).
    /// </summary>
    private async Task<WebhookResult> HandleWorkflowRunEventAsync(JsonElement payload, string? action)
    {
        if (_webhookSignals is null && _agentRunResumer is null)
        {
            _logger.LogDebug(
                "workflow_run event received but neither the agent-run resumer nor the signal registry is registered — skipping");
            return new WebhookResult("workflow_run", action, Skipped: true);
        }

        // Only terminal transitions matter. GitHub fires this event on every
        // status change (requested / in_progress / completed); the monitor
        // only cares when the run is done.
        if (!string.Equals(action, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookResult("workflow_run", action, Skipped: true);
        }

        if (!payload.TryGetProperty("workflow_run", out var runEl) ||
            runEl.ValueKind != JsonValueKind.Object)
        {
            _logger.LogWarning("workflow_run.completed payload missing 'workflow_run' object");
            return new WebhookResult("workflow_run", action, Skipped: true);
        }

        var runId = TryGetLong(runEl, "id");
        if (runId is null)
        {
            _logger.LogWarning("workflow_run.completed payload missing run id");
            return new WebhookResult("workflow_run", action, Skipped: true);
        }

        // Repo slug. GitHub puts it on both `repository.full_name` (outer) and
        // `workflow_run.repository.full_name` — prefer the outer as it's the
        // canonical delivery-context repo.
        string? repoFullName = null;
        if (payload.TryGetProperty("repository", out var repoEl) &&
            repoEl.ValueKind == JsonValueKind.Object)
        {
            repoFullName = TryGetString(repoEl, "full_name");
        }
        if (string.IsNullOrEmpty(repoFullName) &&
            runEl.TryGetProperty("repository", out var nestedRepo) &&
            nestedRepo.ValueKind == JsonValueKind.Object)
        {
            repoFullName = TryGetString(nestedRepo, "full_name");
        }
        if (string.IsNullOrEmpty(repoFullName))
        {
            _logger.LogWarning("workflow_run.completed payload missing repository.full_name");
            return new WebhookResult("workflow_run", action, Skipped: true);
        }

        var status = TryGetString(runEl, "status") ?? "completed";
        var conclusion = TryGetString(runEl, "conclusion") ?? string.Empty;
        var htmlUrl = TryGetString(runEl, "html_url") ?? string.Empty;
        var artifactsUrl = TryGetString(runEl, "artifacts_url") ?? string.Empty;
        var headBranch = TryGetString(runEl, "head_branch");
        // Which workflow ran and what started it. "" (never null) when absent, so the durable
        // resume fails closed instead of treating the run as already identified.
        var workflowPath = TryGetString(runEl, "path") ?? string.Empty;
        var runEvent = TryGetString(runEl, "event") ?? string.Empty;
        var displayTitle = TryGetString(runEl, "display_title");
        var createdAt = TryGetDateTime(runEl, "created_at") ?? DateTime.UtcNow;
        var updatedAt = TryGetDateTime(runEl, "updated_at") ?? DateTime.UtcNow;

        // Extract installation.id from the outer payload so the publish key
        // is tenant-scoped (review-session 2026-04-20 finding 5). Without
        // this, two tenants with Tamma installed on the same owner/repo can
        // cross-wake each other's AgentMonitorService via the branch-
        // fallback alias.
        long? installationId = null;
        if (payload.TryGetProperty("installation", out var installEl) &&
            installEl.ValueKind == JsonValueKind.Object)
        {
            installationId = GetInstallationId(installEl);
        }
        if (installationId is null)
        {
            _logger.LogWarning(
                "workflow_run.completed payload missing installation.id — " +
                "publishing unscoped key (back-compat path, cross-tenant risk)");
        }

        var signal = new AgentWebhookSignal(
            WorkflowRunId: runId.Value,
            Status: status,
            Conclusion: conclusion,
            WorkflowRunUrl: htmlUrl,
            CreatedAt: createdAt,
            UpdatedAt: updatedAt,
            ArtifactsUrl: artifactsUrl);

        // We don't know the session id on the webhook side, so we publish
        // under the run-id key. The registry also tries a branch-fallback
        // lookup, which lets a webhook that beats discovery match the
        // (repo, branch, *) waiter. The installation id scopes all aliases
        // to the specific GitHub App installation so two tenants sharing
        // an owner/repo + branch cannot cross-wake each other.
        var publishKey = new AgentWebhookSignalKey(
            Repository: repoFullName,
            HeadBranch: headBranch,
            SessionId: null,
            WorkflowRunId: runId.Value,
            InstallationId: installationId);

        var matched = _webhookSignals?.PublishSignal(publishKey, signal) ?? false;

        if (_agentRunResumer is not null)
        {
            var outcome = await _agentRunResumer.ResumeFromWorkflowRunAsync(
                new Tamma.Api.Services.AgentDispatch.AgentRunCompletion(
                    InstallationId: installationId,
                    Repository: repoFullName,
                    HeadBranch: headBranch,
                    WorkflowRunId: runId.Value,
                    Status: status,
                    Conclusion: conclusion,
                    WorkflowRunUrl: htmlUrl,
                    CreatedAt: createdAt,
                    UpdatedAt: updatedAt,
                    ArtifactsUrl: artifactsUrl,
                    WorkflowPath: workflowPath,
                    Event: runEvent,
                    Title: displayTitle)).ConfigureAwait(false);
            _logger.LogInformation(
                "workflow_run.completed durable agent-run resume: repo={Repo} run={RunId} outcome={Outcome}",
                LogSanitizer.Clean(repoFullName), runId, outcome);
            matched |= outcome is Tamma.Api.Services.AgentDispatch.AgentRunResumeOutcome.Resumed
                or Tamma.Api.Services.AgentDispatch.AgentRunResumeOutcome.Buffered
                or Tamma.Api.Services.AgentDispatch.AgentRunResumeOutcome.AlreadyResumed;
        }

        if (matched)
        {
            _logger.LogInformation(
                "workflow_run.completed webhook matched waiter: repo={Repo} run={RunId} conclusion={Conclusion}",
                LogSanitizer.Clean(repoFullName), runId, LogSanitizer.Clean(conclusion));
        }
        else
        {
            _logger.LogDebug(
                "workflow_run.completed webhook with no matching waiter (not a Tamma-dispatched run)");
        }

        return new WebhookResult("workflow_run", action, Skipped: !matched);
    }

    private static DateTime? TryGetDateTime(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind != JsonValueKind.String) return null;
        if (DateTime.TryParse(prop.GetString(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal |
            System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var dt))
        {
            return dt;
        }
        return null;
    }

    private async Task<WebhookResult> HandleInstallationEventAsync(
        JsonElement payload, string? action)
    {
        if (!payload.TryGetProperty("installation", out var installationEl))
        {
            _logger.LogWarning("installation event missing installation object");
            return new WebhookResult("installation", action, Skipped: true);
        }

        var installationId = GetInstallationId(installationEl);
        if (installationId is null)
        {
            _logger.LogWarning("installation event missing installation.id");
            return new WebhookResult("installation", action, Skipped: true);
        }

        switch (action)
        {
            case "created":
            {
                var accountLogin = "unknown";
                var accountType = "User";
                if (installationEl.TryGetProperty("account", out var account))
                {
                    accountLogin = TryGetString(account, "login") ?? accountLogin;
                    accountType = TryGetString(account, "type") ?? accountType;
                }

                var appId = 0;
                if (installationEl.TryGetProperty("app_id", out var appIdEl) &&
                    appIdEl.ValueKind == JsonValueKind.Number)
                {
                    appId = appIdEl.GetInt32();
                }

                string permissions = "{}";
                if (installationEl.TryGetProperty("permissions", out var permsEl))
                {
                    permissions = permsEl.GetRawText();
                }

                var stored = await _installations.UpsertAsync(new GitHubInstallation
                {
                    InstallationId = installationId.Value,
                    AccountLogin = accountLogin,
                    AccountType = accountType,
                    AppId = appId,
                    Permissions = permissions,
                    InstalledByGitHubId = payload.TryGetProperty("sender", out var sender) ? TryGetLong(sender, "id") : null,
                });

                // Audit finding 029 — invalidate cache so the next webhook
                // observes the new installation immediately.
                InvalidateInstallationCache(installationId.Value);

                // Seed initial repositories (if the payload carries them).
                await AddReposAsync(stored, ReadRepos(payload, "repositories"));

                await EmitEventAsync(
                    "INSTALLATION.CREATED.SUCCESS",
                    stored.TenantId,
                    new Dictionary<string, object?>
                    {
                        ["installationId"] = installationId,
                        ["accountLogin"] = accountLogin,
                        ["accountType"] = accountType
                    });

                return new WebhookResult("installation", action, Skipped: false);
            }

            case "deleted":
            {
                // Audit finding 030 — Option A (match TS hard-delete). Audit
                // is preserved by the INSTALLATION.DELETED.SUCCESS event below
                // (the event carries the installation id and survives the row
                // deletion). Reusing SuspendedAt as a soft-delete marker
                // collided with the suspend/unsuspend lifecycle and let an
                // unsuspend webhook resurrect a deleted record.
                await _installations.DeleteAsync(installationId.Value);
                InvalidateInstallationCache(installationId.Value);
                await EmitEventAsync(
                    "INSTALLATION.DELETED.SUCCESS",
                    null,
                    new Dictionary<string, object?>
                    {
                        ["installationId"] = installationId
                    });
                return new WebhookResult("installation", action, Skipped: false);
            }

            case "suspend":
                await _installations.SetSuspendedAsync(installationId.Value, true);
                InvalidateInstallationCache(installationId.Value);
                await EmitEventAsync(
                    "INSTALLATION.SUSPENDED.SUCCESS",
                    null,
                    new Dictionary<string, object?> { ["installationId"] = installationId });
                return new WebhookResult("installation", action, Skipped: false);

            case "unsuspend":
                await _installations.SetSuspendedAsync(installationId.Value, false);
                InvalidateInstallationCache(installationId.Value);
                await EmitEventAsync(
                    "INSTALLATION.UNSUSPENDED.SUCCESS",
                    null,
                    new Dictionary<string, object?> { ["installationId"] = installationId });
                return new WebhookResult("installation", action, Skipped: false);

            default:
                _logger.LogDebug(
                    "installation action {Action} not handled — skipping", action);
                return new WebhookResult("installation", action, Skipped: true);
        }
    }

    private async Task<WebhookResult> HandleInstallationRepositoriesEventAsync(
        JsonElement payload, string? action)
    {
        if (!payload.TryGetProperty("installation", out var installationEl))
        {
            return new WebhookResult("installation_repositories", action, Skipped: true);
        }

        var installationId = GetInstallationId(installationEl);
        if (installationId is null)
        {
            return new WebhookResult("installation_repositories", action, Skipped: true);
        }

        var install = await _installations.GetByInstallationIdAsync(installationId.Value);
        if (install is null)
        {
            _logger.LogWarning(
                "installation_repositories event for unknown installation {InstallationId} — skipping",
                installationId);
            return new WebhookResult("installation_repositories", action, Skipped: true);
        }

        await AddReposAsync(install, ReadRepos(payload, "repositories_added"));

        if (payload.TryGetProperty("repositories_removed", out var removed) &&
            removed.ValueKind == JsonValueKind.Array)
        {
            foreach (var repo in removed.EnumerateArray())
            {
                var repoId = TryGetLong(repo, "id");
                if (repoId is not null)
                {
                    await _installations.RemoveRepoAsync(install.Id, repoId.Value);
                }
            }
        }

        await EmitEventAsync(
            action == "removed"
                ? "INSTALLATION_REPOSITORIES.REMOVED.SUCCESS"
                : "INSTALLATION_REPOSITORIES.ADDED.SUCCESS",
            install.TenantId,
            new Dictionary<string, object?>
            {
                ["installationId"] = installationId,
                ["action"] = action
            });

        return new WebhookResult("installation_repositories", action, Skipped: false);
    }

    // ─── Repository names ───────────────────────────────────────────────────

    /// <summary>
    /// A repository has a new name or a new owner. GitHub's id of it stays, so its row, visibility and
    /// grants stay too.
    /// </summary>
    private async Task<WebhookResult> HandleRepositoryRenamedAsync(JsonElement payload, string? action)
    {
        var install = await FindInstallationAsync(payload);
        if (install is null
            || !payload.TryGetProperty("repository", out var repo)
            || TryGetLong(repo, "id") is not long repoId
            || TryGetString(repo, "full_name") is not { } fullName || string.IsNullOrWhiteSpace(fullName))
        {
            return new WebhookResult("repository", action, Skipped: true);
        }

        await FollowNamesAsync(install, [(repoId, fullName)], RepoNameSource.Rename, FormerName(payload, fullName));
        return new WebhookResult("repository", action, Skipped: false);
    }

    /// <summary>The account the app is installed on has a new login: the owner in all its repositories' names.</summary>
    private async Task<WebhookResult> HandleAccountRenamedAsync(JsonElement payload, string? action)
    {
        var install = await FindInstallationAsync(payload);
        var login = payload.TryGetProperty("account", out var account) ? TryGetString(account, "login") : null;
        if (install is null || string.IsNullOrWhiteSpace(login))
            return new WebhookResult("installation_target", action, Skipped: true);

        var renamed = install.Repos
            .Select(r => (r.RepoId, FullName: $"{login}/{r.RepoFullName[(r.RepoFullName.IndexOf('/') + 1)..]}")).ToList();
        await FollowNamesAsync(install, renamed, RepoNameSource.Rename);
        return new WebhookResult("installation_target", action, Skipped: false);
    }

    /// <inheritdoc />
    public async Task FollowRepositoriesAsync(string eventType, JsonElement payload, Guid? verifiedTenantId = null)
    {
        try
        {
            var action = TryGetString(payload, "action");
            var named = (eventType, action) switch
            {
                ("installation", "created") => ReadRepos(payload, "repositories"),
                ("installation_repositories", "added") => ReadRepos(payload, "repositories_added"),
                ("installation" or "installation_repositories" or "installation_target", _) or ("repository", "deleted") => [],
                _ => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("repository", out var repo)
                    && TryGetLong(repo, "id") is long id && TryGetString(repo, "full_name") is { } name && !string.IsNullOrWhiteSpace(name)
                    ? [(id, name)] : [],
            };
            if (named.Count == 0 || _repoAccess is null) return;
            var install = await FindInstallationAsync(payload);
            // The secret that verified the webhook belongs to one organization: only that one's repositories.
            if (install?.TenantId is not Guid tenantId || (verifiedTenantId is Guid verified && verified != tenantId)) return;
            await FollowNamesAsync(install, named, RepoNameSource.Webhook);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The webhook itself still has to be handled, and the next one tries this again.
            _logger.LogError(ex, "Could not follow the repository names in a {Event} webhook", LogSanitizer.Clean(eventType));
        }
    }

    /// <summary>Registers the repositories under these names, then gives the names to the installation's own list.</summary>
    private async Task FollowNamesAsync(
        GitHubInstallation install, List<(long Id, string FullName)> repos, RepoNameSource source, string? formerName = null)
    {
        var listed = install.Repos.GroupBy(r => r.RepoId).ToDictionary(g => g.Key, g => g.First().RepoFullName);
        var changed = false;
        foreach (var (repoId, fullName) in await RegisterAsync(install, install.Repos, repos, formerName, source))
        {
            if (!listed.TryGetValue(repoId, out var before) || before == fullName) continue;
            await _installations.RenameRepoAsync(install.Id, repoId, fullName);
            changed = true;
        }
        if (changed) InvalidateInstallationCache(install.InstallationId);
    }

    private async Task<GitHubInstallation?> FindInstallationAsync(JsonElement payload) =>
        payload.TryGetProperty("installation", out var el) && GetInstallationId(el) is long id
            ? await _installations.GetByInstallationIdAsync(id)
            : null;

    /// <summary>The name before a rename or a transfer, from what the payload says changed.</summary>
    private static string? FormerName(JsonElement payload, string fullName)
    {
        if (!payload.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Object) return null;
        var slash = fullName.IndexOf('/');
        if (slash <= 0) return null;
        if (changes.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object
            && repo.TryGetProperty("name", out var name) && TryGetString(name, "from") is { Length: > 0 } oldName)
            return $"{fullName[..slash]}/{oldName}";
        if (changes.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object
            && owner.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object)
        {
            foreach (var kind in new[] { "organization", "user" })
                if (from.TryGetProperty(kind, out var account) && TryGetString(account, "login") is { Length: > 0 } login)
                    return $"{login}/{fullName[(slash + 1)..]}";
        }
        return null;
    }

    private static List<(long Id, string FullName)> ReadRepos(JsonElement payload, string property)
    {
        List<(long, string)> repos = [];
        if (payload.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var repo in list.EnumerateArray())
                if (TryGetLong(repo, "id") is long id && TryGetString(repo, "full_name") is { } name && !string.IsNullOrWhiteSpace(name))
                    repos.Add((id, name));
        return repos;
    }

    private async Task AddReposAsync(GitHubInstallation install, List<(long Id, string FullName)> repos)
    {
        if (repos.Count == 0) return;
        foreach (var (repoId, fullName) in await RegisterAsync(install, await _installations.ListReposAsync(install.Id), repos))
            await _installations.AddRepoAsync(install.Id, repoId, fullName);
    }

    /// <summary>
    /// Registers the repositories for the installation's organization, before the installation's own list
    /// changes: that list still has the name a row without GitHub's id is found by. An installation without
    /// an organization registers when the callback links one.
    /// </summary>
    /// <returns>The repositories with the name the installation's list should have. That is the one it had
    /// when the given one was not taken, so a registration that failed is tried again from the same name.</returns>
    private async Task<List<(long Id, string FullName)>> RegisterAsync(
        GitHubInstallation install, IEnumerable<GitHubInstallationRepo> known,
        List<(long Id, string FullName)> repos, string? formerName = null, RepoNameSource source = RepoNameSource.Webhook)
    {
        if (repos.Count == 0 || _repoAccess is null || install.TenantId is not Guid tenantId) return repos;
        var names = known.GroupBy(r => r.RepoId).ToDictionary(g => g.Key, g => g.First().RepoFullName);
        var notTaken = await _repoAccess.ConnectReposAsync(tenantId, "github", repos.Select(r => new ConnectedRepo(
            IdOf(r.Id), r.FullName, formerName ?? names.GetValueOrDefault(r.Id), source)).ToList());
        return repos.Select(r => notTaken.Contains(IdOf(r.Id)) && names.TryGetValue(r.Id, out var had) ? (r.Id, had) : r).ToList();

        static string IdOf(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private Task EmitEventAsync(string type, Guid? tenantId, Dictionary<string, object?> data)
    {
        return _events.AppendAsync(new DomainEvent
        {
            Type = type,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["eventSource"] = "system"
            }),
            Metadata = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["eventSource"] = "system",
                ["workflowVersion"] = "1.0.0"
            }),
            Data = JsonSerializer.Serialize(data)
        });
    }

    private static long? GetInstallationId(JsonElement installationEl)
    {
        if (!installationEl.TryGetProperty("id", out var idEl)) return null;
        return idEl.ValueKind switch
        {
            JsonValueKind.Number => idEl.TryGetInt64(out var n) ? n : null,
            JsonValueKind.String when long.TryParse(idEl.GetString(), out var s) => s,
            _ => null
        };
    }

    private static string? TryGetString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static long? TryGetLong(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.TryGetInt64(out var n) ? n : null,
            JsonValueKind.String when long.TryParse(prop.GetString(), out var s) => s,
            _ => null
        };
    }
}
