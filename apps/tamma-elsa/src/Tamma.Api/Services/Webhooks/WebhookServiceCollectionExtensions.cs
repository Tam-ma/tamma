using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Webhooks.Handlers;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Webhooks;

namespace Tamma.Api.Services.Webhooks;

/// <summary>
/// Story 31-7 — DI registration helpers for the webhook receiver.
/// Wires:
/// <list type="bullet">
///   <item>Per-platform <see cref="IWebhookSignatureVerifier"/> under
///         keyed-DI keys.</item>
///   <item><see cref="IWebhookEventDispatcher"/> as a singleton.</item>
///   <item><see cref="IPlatformWebhookDeliveryRepository"/> as a scoped
///         service over the control-plane DbContext.</item>
///   <item><see cref="IWebhookEventCategoryMapper"/> +
///         <see cref="IWebhookSecretResolver"/>.</item>
/// </list>
///
/// <para>Call from <c>Program.cs</c>: <c>builder.Services.AddTammaWebhookReceiver();</c></para>
/// </summary>
public static class WebhookServiceCollectionExtensions
{
    public static IServiceCollection AddTammaWebhookReceiver(
        this IServiceCollection services)
    {
        // ── Verifiers (keyed by PlatformKind) ──
        // Each verifier targets a single PlatformKind. Production
        // bindings: GitHub + Gitea + Forgejo use HMAC-SHA256 with
        // platform-specific header names; GitLab uses static-token.
        services.AddKeyedSingleton<IWebhookSignatureVerifier>(
            PlatformKind.GitHub,
            (sp, _) => new HmacWebhookSignatureVerifier(
                PlatformKind.GitHub,
                primaryHeader: "X-Hub-Signature-256",
                fallbackHeader: null,
                logger: sp.GetService<ILogger<HmacWebhookSignatureVerifier>>()));

        services.AddKeyedSingleton<IWebhookSignatureVerifier>(
            PlatformKind.Gitea,
            (sp, _) => new HmacWebhookSignatureVerifier(
                PlatformKind.Gitea,
                primaryHeader: "X-Gitea-Signature",
                fallbackHeader: null,
                logger: sp.GetService<ILogger<HmacWebhookSignatureVerifier>>()));

        services.AddKeyedSingleton<IWebhookSignatureVerifier>(
            PlatformKind.Forgejo,
            (sp, _) => new HmacWebhookSignatureVerifier(
                PlatformKind.Forgejo,
                primaryHeader: "X-Forgejo-Signature",
                fallbackHeader: "X-Gitea-Signature", // Forgejo derives from Gitea
                logger: sp.GetService<ILogger<HmacWebhookSignatureVerifier>>()));

        services.AddKeyedSingleton<IWebhookSignatureVerifier>(
            PlatformKind.GitLab,
            (_, _) => new StaticTokenWebhookSignatureVerifier(
                PlatformKind.GitLab,
                headerName: "X-Gitlab-Token"));

        // ── Production handlers (Epic 31 P4 M1) ──
        // The 31-7 dispatcher shipped with ZERO registered handlers — verified
        // deliveries were dropped on the floor. These are the first production
        // registrations. Handlers are singletons that open their own DI scope
        // per dispatch (the IWebhookHandler lifetime contract).
        //
        // (a) GitHub installation / install-linking — ports the legacy
        //     /api/github/webhooks installation handling (created/deleted/
        //     suspend/unsuspend + repo add/remove) onto the neutral receiver.
        //     A repository's or its owner's new name goes the same way.
        foreach (var pattern in new[]
                 {
                     "installation.*", "installation_repositories.*",
                     "repository.renamed", "repository.transferred", "installation_target.renamed",
                 })
        {
            services.AddSingleton<IWebhookHandler>(sp => new GitHubInstallationWebhookHandler(
                sp.GetRequiredService<IServiceScopeFactory>(),
                pattern,
                sp.GetRequiredService<ILogger<GitHubInstallationWebhookHandler>>()));
        }

        // (b) CI-run completion → wake the suspended CI wait early (DG-5
        //     accelerator; the P3 poller stays as the fallback). One instance
        //     per (platform, event vocabulary):
        //     GitHub fires workflow_run with action=completed; Gitea/Forgejo
        //     mirror the payload but action vocabularies vary across versions,
        //     so they bind the bare event type and filter on a terminal
        //     conclusion; GitLab's Pipeline Hook has no action field at all.
        //     On GitHub the same event also feeds ci-health (default-branch runs:
        //     rerun once, flake record, main_red, diagnosis), so both share one
        //     composite handler — the dispatcher keeps one handler per pattern.
        services.AddSingleton<IWebhookHandler>(sp => new CompositeWebhookHandler(
            PlatformKind.GitHub, "workflow_run.completed",
            [
                BuildCiWakeHandler(sp, PlatformKind.GitHub, "workflow_run.completed"),
                new CiHealthWebhookHandler(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    "workflow_run.completed",
                    sp.GetRequiredService<ILogger<CiHealthWebhookHandler>>()),
            ]));
        services.AddSingleton<IWebhookHandler>(sp => BuildCiWakeHandler(
            sp, PlatformKind.Gitea, "workflow_run"));
        services.AddSingleton<IWebhookHandler>(sp => BuildCiWakeHandler(
            sp, PlatformKind.Forgejo, "workflow_run"));
        services.AddSingleton<IWebhookHandler>(sp => BuildCiWakeHandler(
            sp, PlatformKind.GitLab, "pipeline"));

        // (c) Epic 31 P4 M2 (DG-6) — merged-PR → WaitForPRMerged resume.
        //     Webhook resume is now the PRIMARY merge-confirmation source;
        //     the 12h TimedOut SLA stays as the exception path. GitHub and
        //     Gitea/Forgejo signal a merge as pull_request.closed with
        //     pull_request.merged=true (the handler filters); GitLab ships a
        //     first-class merge_request action=merge.
        services.AddSingleton<IWebhookHandler>(sp => BuildPrMergedHandler(
            sp, PlatformKind.GitHub, "pull_request.closed"));
        services.AddSingleton<IWebhookHandler>(sp => BuildPrMergedHandler(
            sp, PlatformKind.Gitea, "pull_request.closed"));
        services.AddSingleton<IWebhookHandler>(sp => BuildPrMergedHandler(
            sp, PlatformKind.Forgejo, "pull_request.closed"));
        services.AddSingleton<IWebhookHandler>(sp => BuildPrMergedHandler(
            sp, PlatformKind.GitLab, "merge_request.merge"));

        // (d) Issue reply → resume the clarification wait. When the cycle asks clarifying
        //     questions it posts them on the issue; a person's reply there resumes the wait.
        //     GitHub/Gitea/Forgejo fire issue_comment action=created; GitLab a Note Hook
        //     (the handler keeps only notes on issues). Tamma's own comments and bots are
        //     ignored by the handler.
        services.AddSingleton<IWebhookHandler>(sp => BuildIssueReplyHandler(
            sp, PlatformKind.GitHub, "issue_comment.created"));
        services.AddSingleton<IWebhookHandler>(sp => BuildIssueReplyHandler(
            sp, PlatformKind.Gitea, "issue_comment.created"));
        services.AddSingleton<IWebhookHandler>(sp => BuildIssueReplyHandler(
            sp, PlatformKind.Forgejo, "issue_comment.created"));
        services.AddSingleton<IWebhookHandler>(sp => BuildIssueReplyHandler(
            sp, PlatformKind.GitLab, "note"));

        // (e) branch-sync — a push to a base branch starts branch-sync (conflicts only)
        //     for each open, non-draft Tamma pull request on it. GitHub only: the one
        //     platform with the update-branch call.
        services.AddSingleton<IWebhookHandler>(sp => new BasePushBranchSyncWebhookHandler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<BasePushBranchSyncWebhookHandler>>()));
        // (e) A submitted review on one of Tamma's PRs → pr-review-feedback. GitHub only for
        //     now; every review comment belongs to a submitted review, so this one binding
        //     covers reviews, single comments and thread replies.
        services.AddSingleton<IWebhookHandler>(sp => new PrReviewWebhookHandler(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            PlatformKind.GitHub,
            "pull_request_review.submitted",
            sp.GetRequiredService<ILogger<PrReviewWebhookHandler>>()));

        // ── Dispatcher + handler registry ──
        // Built as a factory so every registered IWebhookHandler lands in the
        // dispatcher's registry at first resolve — no hosted service needed
        // (and none wanted: registration is pure in-memory wiring, not a
        // background actor).
        services.AddSingleton<IWebhookEventDispatcher>(sp =>
        {
            var dispatcher = new WebhookEventDispatcher(
                sp.GetRequiredService<ILogger<WebhookEventDispatcher>>());
            foreach (var handler in sp.GetServices<IWebhookHandler>())
            {
                dispatcher.RegisterHandler(handler);
            }
            return dispatcher;
        });

        // ── ci-health (rerun once, flake ledger, main_red, diagnosis start) ──
        services.AddScoped<Tamma.Api.Services.CiHealth.CiHealthStore>();
        services.AddScoped<Tamma.Api.Services.CiHealth.ICiHealthStore>(sp =>
            sp.GetRequiredService<Tamma.Api.Services.CiHealth.CiHealthStore>());
        services.AddScoped<Tamma.Api.Services.CiHealth.ICiMergeHold>(sp =>
            sp.GetRequiredService<Tamma.Api.Services.CiHealth.CiHealthStore>());
        services.AddScoped<Tamma.Api.Services.CiHealth.ICiHealthWorkflowStarter,
            Tamma.Api.Services.CiHealth.ElsaCiHealthWorkflowStarter>();
        services.AddScoped<Tamma.Api.Services.CiHealth.CiHealthService>();

        // ── Idempotency repo ──
        services.AddScoped<IPlatformWebhookDeliveryRepository, PlatformWebhookDeliveryRepository>();

        // ── Mappers / resolvers ──
        services.AddSingleton<IWebhookEventCategoryMapper, DefaultWebhookEventCategoryMapper>();
        services.AddScoped<IWebhookSecretResolver, WebhookSecretResolver>();

        // ── Registration caller (Epic 31 P4 M3 — git.webhook.register LIVE) ──
        // Factory shape (the PlatformConnectService convention) so hosts
        // without the secret cabinet still boot: ISecretRevealService is
        // optional and its absence degrades to the skip-with-audit path.
        services.AddScoped<Registration.IWebhookRegistrationService>(sp =>
            new Registration.WebhookRegistrationService(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<ITenantPlatformInstallationRepository>(),
                sp.GetRequiredService<IEventRepository>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<Registration.WebhookRegistrationService>>(),
                sp.GetService<Tamma.Api.Services.Secrets.Reveal.ISecretRevealService>()));

        return services;
    }

    private static CiRunCompletionWebhookHandler BuildCiWakeHandler(
        IServiceProvider sp, PlatformKind kind, string pattern) =>
        new(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            kind,
            pattern,
            sp.GetRequiredService<ILogger<CiRunCompletionWebhookHandler>>());

    private static IssueReplyWebhookHandler BuildIssueReplyHandler(
        IServiceProvider sp, PlatformKind kind, string pattern) =>
        new(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            kind,
            pattern,
            sp.GetRequiredService<ILogger<IssueReplyWebhookHandler>>());

    private static PrMergedWebhookHandler BuildPrMergedHandler(
        IServiceProvider sp, PlatformKind kind, string pattern) =>
        new(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            kind,
            pattern,
            sp.GetRequiredService<ILogger<PrMergedWebhookHandler>>());
}
