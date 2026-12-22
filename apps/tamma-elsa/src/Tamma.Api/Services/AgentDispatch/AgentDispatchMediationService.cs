using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.AgentDispatch;

/// <summary>
/// Story 38-2 / Epic 31 P3 (seam 6) — composes the agent-dispatch mediation
/// sequence entirely inside <c>Tamma.Api</c>: cross-tenant guard (reused from
/// Story 38-1, UNCHANGED) → per-tenant DRIVER resolution
/// (<see cref="IPlatformResolver.ResolveForMediationAsync"/>: the verified
/// tenant's persisted installation) → the platform call through the
/// resolved driver's <see cref="IGitPlatformActionsClient"/> → the collect
/// aggregation (<see cref="IActionsResultAggregator"/>, handed the SAME
/// resolved driver) → exactly-one terminal DCB event.
///
/// <para><b>P3 swap.</b> The ops used to ride the GitHub-only
/// <c>IGitHubActionsClient</c> (Octokit App tokens, real only when the
/// process-level App was configured). They now speak only the platform
/// abstraction; the driver owns credentials, base URL and dialect. The
/// mediation CONTRACT is unchanged: one terminal event, no-throw, the same
/// typed key-free failure taxonomy (<c>ACTIONS_NOT_CONFIGURED</c> now means
/// "no platform driver / no Actions surface resolved"), the same
/// only-429-retries dispatch posture, and the same found=false "keep waiting"
/// poll semantics. The credential lives only inside the driver; only the
/// <c>credentialSource</c> LABEL (<c>installation</c>) is surfaced.</para>
/// </summary>
public sealed class AgentDispatchMediationService : IAgentDispatchMediationService
{
    private readonly Tamma.Api.Services.RunnerChannel.RunnerChannelOptions? _runnerChannel;
    private readonly IGitRepoAuthorizer _authorizer;
    private readonly IPlatformResolver _platformResolver;
    private readonly IInstallationRepository _installations;
    private readonly IActionsResultAggregator _aggregator;
    private readonly IEventRepository _events;
    private readonly ILogger<AgentDispatchMediationService> _logger;
    private readonly IAgentRunWaitRecorder? _waitRecorder;
    private readonly IAgentRunPromptRenderer? _promptRenderer;

    // Retry budget for rate-limited dispatch — aggregate wait ≤ 7s (1s, 2s, 4s),
    // ported verbatim from the former engine-side AgentDispatchService so the
    // dispatch semantics are unchanged after the cutover. ONLY a rate-limit
    // retries (a 5xx may mask an already-queued dispatch — review finding 4).
    private const int MaxRetries = 3;
    private static readonly int[] RetryDelaysMs = { 1000, 2000, 4000 };
    internal const string DefaultWorkflowFile = "tamma-agent.yml";

    /// <summary>The only event that starts an agent run: Tamma dispatches the runner.</summary>
    internal const string WorkflowDispatchEvent = "workflow_dispatch";

    /// <summary>The Actions driver's typed "dispatch accepted but the run
    /// could not be correlated" message prefix — the dispatch itself
    /// SUCCEEDED, so it maps to a successful trigger with no run URL (the
    /// monitor discovers it), exactly like the pre-swap 204 path. Epic 31
    /// review (F-medium): now the SHARED abstraction constant so the CI
    /// mediation plane applies the same interpretation instead of
    /// coarsening the miss into a hard trigger failure.</summary>
    internal const string DispatchAcceptedPrefix = PlatformErrorText.DispatchAcceptedPrefix;

    private readonly Tamma.Api.Services.PromptStore.Published.PublishedPromptState? _prompts;

    public AgentDispatchMediationService(
        IGitRepoAuthorizer authorizer,
        IPlatformResolver platformResolver,
        IInstallationRepository installations,
        IActionsResultAggregator aggregator,
        IEventRepository events,
        ILogger<AgentDispatchMediationService> logger,
        IAgentRunWaitRecorder? waitRecorder = null,
        IAgentRunPromptRenderer? promptRenderer = null,
        Tamma.Api.Services.RunnerChannel.RunnerChannelOptions? runnerChannel = null,
        Tamma.Api.Services.PromptStore.Published.PublishedPromptState? prompts = null)
    {
        _prompts = prompts;
        // Optional: without it (or with no public URL) runs are dispatched with no channel.
        _runnerChannel = runnerChannel;
        // Optional: without it, a dispatch that names a role and action fails closed.
        _promptRenderer = promptRenderer;
        // Story 40-3 — optional so non-suspending deployments/tests compose unchanged;
        // when present, a successful dispatch writes the durable agent_run_waits row.
        _waitRecorder = waitRecorder;
        _authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        _platformResolver = platformResolver ?? throw new ArgumentNullException(nameof(platformResolver));
        _installations = installations ?? throw new ArgumentNullException(nameof(installations));
        _aggregator = aggregator ?? throw new ArgumentNullException(nameof(aggregator));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ===================================================================
    // Driver resolution
    // ===================================================================

    /// <summary>
    /// Epic 31 review (F-high) — PER-REPO installation resolution first
    /// (repo → App-plane installation row → that installation's driver,
    /// tenant-scoped), tenant-primary mediation resolution second. The
    /// pre-swap <c>OctokitGitHubActionsClient</c> resolved per repo; riding
    /// the tenant-primary driver 404s for repos of a sibling installation
    /// (a GitHub App installation token cannot see them).
    /// </summary>
    private async Task<IGitPlatformDriver?> ResolveDriverAsync(Guid? tenantId, string repo, CancellationToken ct)
    {
        if (tenantId is { } tid && tid != Guid.Empty)
        {
            try
            {
                var install = await _installations.GetByRepoFullNameAsync(repo).ConfigureAwait(false);
                if (install?.TenantId == tid)
                {
                    var perRepo = await _platformResolver.ResolveForRepoInstallationAsync(
                        tid, PlatformKind.GitHub,
                        install.InstallationId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ct).ConfigureAwait(false);
                    if (perRepo is not null) return perRepo;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Per-repo installation resolution failed for {Repo}; "
                    + "falling back to tenant-primary resolution", LogSanitizer.Clean(repo));
            }
        }

        var resolution = await _platformResolver.ResolveForMediationAsync(tenantId, ct).ConfigureAwait(false);
        return resolution?.Driver;
    }

    /// <summary>
    /// Story 40-3 (AC1) — persist the durable <c>agent_run_waits</c> row for a suspending
    /// caller. The recorder never throws; a missing row degrades to the wait's Timeout edge.
    /// </summary>
    private Task RecordWaitAsync(Guid? tenantId, string repo, DispatchAgentRunRequest body, DateTime dispatchedAt, CancellationToken ct)
        => _waitRecorder is null || string.IsNullOrWhiteSpace(body.BookmarkName)
            ? Task.CompletedTask
            : _waitRecorder.RecordAsync(tenantId, repo, body, dispatchedAt, ct);

    // ===================================================================
    // Trigger run (the WRITE — triggers Actions code execution)
    // ===================================================================

    public Task<AgentDispatchRunResult> TriggerRunAsync(
        Guid? tenantId, string repo, DispatchAgentRunRequest body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        return ExecuteGuardedAsync(
            () => TriggerRunCoreAsync(tenantId, repo, body, ct),
            tenantId, repo, AgentDispatchEventTypes.RunTriggerOperation, AgentDispatchEventTypes.RunTriggeredFailed,
            body.CorrelationId, runId: null,
            fail: (code, reason) => new AgentDispatchRunResult
            {
                Success = false,
                FailureCode = code, FailureReason = reason, CorrelationId = body.CorrelationId,
                DispatchedAt = DateTime.UtcNow,
            }, ct);
    }

    private async Task<AgentDispatchRunResult> TriggerRunCoreAsync(
        Guid? tenantId, string repo, DispatchAgentRunRequest body, CancellationToken ct)
    {
        const string op = AgentDispatchEventTypes.RunTriggerOperation;
        var (owner, name, parsed) = ParseRepo(repo);
        var dispatchedAt = DateTime.UtcNow;

        var gate = await GuardOrDenyRunAsync(tenantId, repo, op, AgentDispatchEventTypes.RunTriggeredFailed,
            body.CorrelationId, null,
            reason => new AgentDispatchRunResult
            {
                Success = false, DispatchedAt = dispatchedAt,
                FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized, FailureReason = reason, CorrelationId = body.CorrelationId,
            }, ct).ConfigureAwait(false);
        if (gate is not null) return gate;

        if (!parsed)
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.PlatformError, $"Invalid repository format '{repo}' (expected 'owner/repo')", null, ct)
                .ConfigureAwait(false);

        var hasRole = AgentRunRolePrompt.IsRequested(body.Role, body.Action);
        if (hasRole && (RequiredRunnerVersion(body.Inputs) is not null || IsResolveConflictsTask(body.Inputs)))
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.DispatchRejected,
                "Review, security scan and conflict resolution runs use their own runner instructions.", null, ct).ConfigureAwait(false);

        if (body.Inputs?.TryGetValue("plan_json", out var suppliedPlan) == true
            && AgentRunRolePrompt.HasRoleMetadata(suppliedPlan))
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.DispatchRejected,
                "Role prompt fields in plan_json are reserved for the dispatch API.", null, ct).ConfigureAwait(false);

        // Final acceptance's exact strings: each gets its last verdict on this issue, which the
        // runner keeps while the files holding the string are unchanged (no mutation runs again).
        if (IsReviewTask(body.Inputs) && body.Inputs is { } exactInputs && exactInputs.TryGetValue("plan_json", out var exactPlan)
            && Tamma.Core.Acceptance.ExactStrings.HasExactStrings(exactPlan))
            body = body with
            {
                Inputs = new Dictionary<string, string>(exactInputs, StringComparer.Ordinal)
                {
                    ["plan_json"] = await WithLastExactVerdictsAsync(tenantId, repo, exactInputs, exactPlan, ct).ConfigureAwait(false),
                },
            };

        if (hasRole)
        {
            var (withPrompt, promptError) = await AddRolePromptAsync(tenantId, body, ct).ConfigureAwait(false);
            if (withPrompt is null)
                return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                    AgentDispatchFailureCodes.DispatchRejected, promptError!, null, ct).ConfigureAwait(false);
            body = withPrompt;
        }

        var driver = await ResolveDriverAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (driver?.Actions is null)
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.ActionsNotConfigured,
                "No platform driver with a CI/Actions surface resolved for this deployment/tenant — cannot dispatch agent workflow.", null, ct)
                .ConfigureAwait(false);

        var workflowFile = string.IsNullOrWhiteSpace(body.WorkflowFileName) ? DefaultWorkflowFile : body.WorkflowFileName;

        if (hasRole && driver.Kind == PlatformKind.GitLab)
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.CapabilityUnsupported,
                "This platform's runner does not support role prompts.", null, ct).ConfigureAwait(false);

        // A review or a security scan judges a branch, so that branch must not supply the
        // workflow that does the judging. The run is dispatched on another ref (the PR's
        // base branch) and gets the branch only as the `branch_name` input. The runner
        // version below is then read from that trusted ref too. Fail closed otherwise.
        // One exception: a review of the repository's default branch itself (final acceptance
        // on a split parent, whose children are already merged). There the judged code IS the
        // trusted ref. Only allowed when the platform confirms the ref is the default branch.
        var inspectsDefaultBranch = false;
        if (RequiredRunnerVersion(body.Inputs) is not null && IsDispatchedOnTheBranchItJudges(body))
            inspectsDefaultBranch = IsReviewTask(body.Inputs)
                && await IsDefaultBranchAsync(driver.Client, owner, name, body.Ref, ct).ConfigureAwait(false);
        if (RequiredRunnerVersion(body.Inputs) is not null && IsDispatchedOnTheBranchItJudges(body) && !inspectsDefaultBranch)
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.DispatchRejected,
                $"A {ReadOnlyTaskName(body.Inputs)} must run the base branch's copy of the Tamma runner, not the copy on " +
                $"'{body.Ref}', the branch it judges. It was not dispatched.",
                null, ct).ConfigureAwait(false);

        // db flow: the database tasks and the migration review need the GitHub runner (its
        // read-only job and the TAMMA_DB_CREDENTIAL hand-off). Fail closed elsewhere.
        if (IsDbFlowTask(body.Inputs) && driver.Kind != PlatformKind.GitHub)
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.CapabilityUnsupported,
                "Database tasks need the GitHub runner; this platform's runner has no database mode.",
                null, ct).ConfigureAwait(false);

        if (IsResolveConflictsTask(body.Inputs) && (driver.Kind != PlatformKind.GitHub || IsDispatchedOnTheBranchItJudges(body)))
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.DispatchRejected,
                "Conflict resolution requires the GitHub runner on the pull request's base branch.",
                null, ct).ConfigureAwait(false);

        // AC-8 — workflow-file pre-check, expressed through the abstraction:
        // for platforms that dispatch BY FILE (everything but GitLab's
        // pipeline-per-ref model) probe the file on the dispatched ref. Only a
        // POSITIVE not-found blocks with the operator-actionable message; any
        // other probe failure defers to the dispatch itself.
        if (driver.Kind != PlatformKind.GitLab)
        {
            var probe = await driver.Client.GetFileContentAsync(
                new PModels.GetFileContentRequest(owner, name, $".github/workflows/{workflowFile}", body.Ref),
                ct).ConfigureAwait(false);
            if (probe is PlatformResult<byte[]>.Failed { Error: PlatformError.NotFound })
                return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                    AgentDispatchFailureCodes.WorkflowNotFound,
                    // Story 40-1 AC7 — point at the server-side install action (the
                    // self-serve script stays the fallback for non-App installs).
                    $"Workflow file '{workflowFile}' not found in {owner}/{name}. Install the Tamma agent runner: " +
                    $"POST /api/v1/repos/{owner}/{name}/runner/install (opens a pull request; merge it to activate). " +
                    "Without the GitHub App, run apps/tamma-elsa/runner/github-actions/install-runner.sh instead.",
                    404, ct)
                    .ConfigureAwait(false);

            if (hasRole && (probe is not PlatformResult<byte[]>.Ok verified
                || !RunnerSupports(Tamma.Api.Services.Runner.RunnerVersionMarker.Parse(verified.Value), RolePromptRunnerVersion)))
                return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                    AgentDispatchFailureCodes.RunnerOutdated,
                    $"The dispatch ref '{body.Ref}' needs Tamma runner {RolePromptRunnerVersion} or later to use a role prompt. " +
                    $"Upgrade to runner {ShippedRunnerVersion}: POST /api/v1/repos/{owner}/{name}/runner/install with upgrade=true, or install-runner.sh --upgrade.",
                    null, ct).ConfigureAwait(false);

            // A runner older than the version that added a read-only task treats that task
            // as "implement the plan slice" with write access and pushes. A review or a
            // security scan dispatched to it must never run, so an old, unmarked or
            // unreadable runner refuses here (fail closed — an unverifiable runner is not
            // a review runner).
            if (RequiredRunnerVersion(body.Inputs) is { } readOnlyFloor)
            {
                // Only 1.7.0+ reviews a branch with no diff against its base (default-branch inspection).
                var required = inspectsDefaultBranch ? DefaultBranchReviewRunnerVersion : readOnlyFloor;
                var what = ReadOnlyTaskName(body.Inputs);
                var installed = probe is PlatformResult<byte[]>.Ok read
                    ? Tamma.Api.Services.Runner.RunnerVersionMarker.Parse(read.Value)
                    : null;
                if (!RunnerSupports(installed, required))
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.RunnerOutdated,
                        probe is PlatformResult<byte[]>.Ok
                            ? $"The Tamma runner in {owner}/{name} is version '{installed?.Trim() ?? "unmarked"}'; a {what} needs " +
                              $"{required} or later. Older runners implement instead, so the {what} was not dispatched. " +
                              $"Upgrade to runner {ShippedRunnerVersion}: POST /api/v1/repos/{owner}/{name}/runner/install with upgrade=true, or install-runner.sh --upgrade."
                            : $"Could not read '{workflowFile}' on '{body.Ref}' to confirm the runner supports a {what} " +
                              $"({required} or later), so the {what} was not dispatched.",
                        null, ct)
                        .ConfigureAwait(false);
            }

            // db flow: a runner older than 1.9.0 treats a db-* or review-migration task as
            // "implement the plan" with write access and no database credential. Fail closed.
            if (IsDbFlowTask(body.Inputs))
            {
                var installed = probe is PlatformResult<byte[]>.Ok read
                    ? Tamma.Api.Services.Runner.RunnerVersionMarker.Parse(read.Value)
                    : null;
                if (!RunnerSupports(installed, DbFlowRunnerVersion))
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.RunnerOutdated,
                        $"The Tamma runner on '{body.Ref}' in {owner}/{name} is version '{installed?.Trim() ?? "unmarked or unreadable"}'; " +
                        $"database tasks need {DbFlowRunnerVersion} or later, so it was not dispatched. " +
                        $"Upgrade to runner {ShippedRunnerVersion}: POST /api/v1/repos/{owner}/{name}/runner/install with upgrade=true, or install-runner.sh --upgrade.",
                        null, ct)
                        .ConfigureAwait(false);
            }

            // branch-sync: a runner older than 1.4.0 does not start the merge or check the
            // agent's unsure files, so it would push a half-done resolution. Fail closed.
            if (IsResolveConflictsTask(body.Inputs))
            {
                var installed = probe is PlatformResult<byte[]>.Ok read
                    ? Tamma.Api.Services.Runner.RunnerVersionMarker.Parse(read.Value)
                    : null;
                if (!RunnerSupports(installed, ResolveConflictsRunnerVersion))
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.RunnerOutdated,
                        $"The Tamma runner on '{body.Ref}' in {owner}/{name} is version '{installed?.Trim() ?? "unmarked or unreadable"}'; " +
                        $"resolving conflicts needs {ResolveConflictsRunnerVersion} or later, so it was not dispatched. " +
                        $"Upgrade to runner {ShippedRunnerVersion}: POST /api/v1/repos/{owner}/{name}/runner/install with upgrade=true, or install-runner.sh --upgrade.",
                        null, ct)
                        .ConfigureAwait(false);
            }

            // debug flows: a runner older than 1.8.0 treats task=investigate as "implement the
            // plan slice" with a stored git token and pushes. The task is read-only, so an old,
            // unmarked or unreadable runner refuses here. Fail closed.
            if (IsInvestigateTask(body.Inputs))
            {
                var installed = probe is PlatformResult<byte[]>.Ok read
                    ? Tamma.Api.Services.Runner.RunnerVersionMarker.Parse(read.Value)
                    : null;
                if (!RunnerSupports(installed, InvestigateRunnerVersion))
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.RunnerOutdated,
                        $"The Tamma runner on '{body.Ref}' in {owner}/{name} is version '{installed?.Trim() ?? "unmarked or unreadable"}'; " +
                        $"a read-only investigation needs {InvestigateRunnerVersion} or later, so it was not dispatched. " +
                        $"Upgrade to runner {ShippedRunnerVersion}: POST /api/v1/repos/{owner}/{name}/runner/install with upgrade=true, or install-runner.sh --upgrade.",
                        null, ct)
                        .ConfigureAwait(false);
            }
        }
        else if (RequiredRunnerVersion(body.Inputs) is not null || IsInvestigateTask(body.Inputs))
        {
            // Not RUNNER_OUTDATED: there is no runner to upgrade on this platform, and the
            // engine tells people to upgrade when it sees that code.
            return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                AgentDispatchFailureCodes.CapabilityUnsupported,
                $"This platform's runner has no read-only {ReadOnlyTaskName(body.Inputs)} mode, so the {ReadOnlyTaskName(body.Inputs)} was not dispatched.",
                null, ct).ConfigureAwait(false);
        }

        var dispatchInputs = WithRunnerChannel(body.Inputs, tenantId, _runnerChannel);
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var api = await driver.Actions.DispatchWorkflowAsync(
                owner, name,
                new PModels.WorkflowDispatchRequest(body.Ref, workflowFile, dispatchInputs),
                ct).ConfigureAwait(false);

            switch (api)
            {
                case PlatformResult<PModels.WorkflowRun>.Ok ok:
                {
                    var success = new AgentDispatchRunResult
                    {
                        Success = true,
                        CredentialSource = AgentDispatchCredentialSources.Installation,
                        // P1 made dispatch return a POLLABLE run — surface its URL
                        // (the pre-swap path always answered null and left the
                        // monitor to discover the run).
                        WorkflowRunUrl = string.IsNullOrWhiteSpace(ok.Value.HtmlUrl) ? null : ok.Value.HtmlUrl,
                        DispatchedAt = dispatchedAt,
                        CorrelationId = body.CorrelationId,
                    };
                    await EmitAsync(AgentDispatchEventTypes.RunTriggeredSuccess, op, tenantId, repo, body.CorrelationId,
                        AgentDispatchCredentialSources.Installation, runId: null, failureCode: null,
                        new { workflowFile, @ref = body.Ref }, ct).ConfigureAwait(false);
                    await RecordWaitAsync(tenantId, repo, body, dispatchedAt, ct).ConfigureAwait(false);
                    return success;
                }

                case PlatformResult<PModels.WorkflowRun>.Failed { Error: PlatformError.Unknown u }
                    when u.Reason.StartsWith(DispatchAcceptedPrefix, StringComparison.OrdinalIgnoreCase):
                {
                    // Dispatch WAS accepted; only the run correlation failed —
                    // success with no run URL, monitor discovers (pre-swap 204 parity).
                    var accepted = new AgentDispatchRunResult
                    {
                        Success = true,
                        CredentialSource = AgentDispatchCredentialSources.Installation,
                        WorkflowRunUrl = null,
                        DispatchedAt = dispatchedAt,
                        CorrelationId = body.CorrelationId,
                    };
                    await EmitAsync(AgentDispatchEventTypes.RunTriggeredSuccess, op, tenantId, repo, body.CorrelationId,
                        AgentDispatchCredentialSources.Installation, runId: null, failureCode: null,
                        new { workflowFile, @ref = body.Ref }, ct).ConfigureAwait(false);
                    await RecordWaitAsync(tenantId, repo, body, dispatchedAt, ct).ConfigureAwait(false);
                    return accepted;
                }

                case PlatformResult<PModels.WorkflowRun>.Failed { Error: PlatformError.NotFound }:
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.DispatchRejected,
                        $"The platform returned 404 for dispatch — branch '{body.Ref}' or workflow '{workflowFile}' may not exist.", 404, ct)
                        .ConfigureAwait(false);

                case PlatformResult<PModels.WorkflowRun>.Failed { Error: PlatformError.PermissionDenied }:
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.DispatchRejected,
                        "The platform returned 403 for dispatch — the installation/credential may be missing the workflow-dispatch (actions: write) permission.", 403, ct)
                        .ConfigureAwait(false);

                case PlatformResult<PModels.WorkflowRun>.Failed f
                    when PlatformErrorText.IsCapabilityUnsupported(f.Error):
                    // Typed capability refusal — surfaced EXACT (plan §4), so the
                    // workflow's safety-net outcome can branch on it.
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.CapabilityUnsupported,
                        PlatformErrorText.ToLegacyString(f.Error), null, ct)
                        .ConfigureAwait(false);

                case PlatformResult<PModels.WorkflowRun>.Failed { Error: PlatformError.RateLimited }
                    when attempt < MaxRetries:
                    _logger.LogWarning(
                        "Dispatch attempt {Attempt} was rate-limited; retrying in {DelayMs}ms",
                        attempt + 1, RetryDelaysMs[attempt]);
                    await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false);
                    continue;

                case PlatformResult<PModels.WorkflowRun>.Failed f:
                {
                    var reason = PlatformErrorText.ToLegacyString(f.Error);
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.PlatformError,
                        $"Workflow dispatch failed: {reason}", ParsePlatformStatus(reason), ct)
                        .ConfigureAwait(false);
                }

                default: // ServiceUnavailable
                    return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
                        AgentDispatchFailureCodes.PlatformError,
                        "Workflow dispatch failed: 503: platform unavailable", 503, ct)
                        .ConfigureAwait(false);
            }
        }

        return await DispatchFailAsync(tenantId, repo, body.CorrelationId, dispatchedAt,
            AgentDispatchFailureCodes.PlatformError, "Dispatch failed after retries (rate-limited)", 429, ct).ConfigureAwait(false);
    }

    /// <summary>Runs listed per discovery. Reviews and scans share the base branch with other
    /// issues' runs, so the page is wider than the single run a work branch has.</summary>
    internal const int DiscoverPageSize = 30;

    /// <summary>
    /// The run a wait is looking for, from a newest-first listing. A run that names this
    /// session in its title wins. A run that names another session is never taken. A run
    /// with no session in its title (an older runner) is taken by dispatch time, as before.
    /// </summary>
    internal static PModels.WorkflowRun? PickDiscoveredRun(
        IReadOnlyList<PModels.WorkflowRun> newestFirst, DateTime floorUtc, string sessionId)
    {
        var inWindow = newestFirst.Where(r => r.StartedAt.UtcDateTime >= floorUtc).ToList();
        var named = inWindow.FirstOrDefault(r =>
            string.Equals(AgentRunTitle.SessionOf(r.DisplayTitle), sessionId, StringComparison.Ordinal));
        return named ?? inWindow.FirstOrDefault(r => AgentRunTitle.SessionOf(r.DisplayTitle) is null);
    }

    /// <summary>
    /// The runner version a review needs. 1.1.0 added the read-only review mode, but it runs
    /// the scripts of the branch under review. 1.2.0 is the first that takes them from the
    /// ref the run was dispatched on, so that is the floor.
    /// </summary>
    internal const string ReviewRunnerVersion = "1.2.0";

    /// <summary>The first runner version with the security scan (task=security-scan).</summary>
    internal const string SecurityScanRunnerVersion = "1.2.0";

    internal const string ShippedRunnerVersion = "1.25.0";

    /// <summary>The first runner version with the db flow tasks (db-*, write-migration, review-migration).</summary>
    internal const string DbFlowRunnerVersion = "1.9.0";

    /// <summary>The db flow's runner tasks.</summary>
    internal static bool IsDbFlowTask(IReadOnlyDictionary<string, string>? inputs) =>
        TaskOf(inputs) is { } task
        && (task.StartsWith("db-", StringComparison.OrdinalIgnoreCase)
            || string.Equals(task, "write-migration", StringComparison.OrdinalIgnoreCase)
            || string.Equals(task, "review-migration", StringComparison.OrdinalIgnoreCase));

    /// <summary>The first runner version that reviews the default branch itself (no diff against its base).</summary>
    internal const string DefaultBranchReviewRunnerVersion = "1.7.0";
    internal const string RolePromptRunnerVersion = "1.5.0";

    /// <summary>Most recent exact-string verdicts read for reuse.</summary>
    internal const int MaxExactVerdictsRead = 200;

    /// <summary>
    /// The plan with each exact string's last verdict on this repository and issue
    /// (<c>AGENT_RUN.EXACT_STRING.CHECKED</c>, this tenant only) added as <c>previous</c>. Any
    /// <c>previous</c> already in the plan is dropped, so only a recorded verdict can be kept.
    /// A failed read keeps nothing: the runner measures every string again. So does a plan that
    /// would no longer fit GitHub's dispatch input limit with the verdicts in it.
    /// </summary>
    private async Task<string> WithLastExactVerdictsAsync(
        Guid? tenantId, string repo, IReadOnlyDictionary<string, string> inputs, string plan, CancellationToken ct)
    {
        var none = Array.Empty<Tamma.Core.Acceptance.ExactVerdict>();
        var bare = Tamma.Core.Acceptance.ExactStrings.WithPrevious(plan, none);
        if (tenantId is not Guid tid || tid == Guid.Empty
            || !inputs.TryGetValue("issue_number", out var issue)
            || !int.TryParse(issue.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var issueNumber))
            return bare;
        try
        {
            ct.ThrowIfCancellationRequested();
            // This issue's verdicts only, so other issues' runs cannot push them out of the window.
            var rows = await _events.QueryAsync(tid, Tamma.Activities.AgentDispatch.Models.AgentRunTestEventTypes.ExactStringChecked,
                issueNumber, MaxExactVerdictsRead).ConfigureAwait(false);
            var verdicts = rows
                .Where(e => TagIs(e.Tags, "repository", repo) && TagIs(e.Tags, "issueNumber", issue.Trim()))
                .OrderByDescending(e => e.SequenceNumber)
                .Select(e => Tamma.Core.Acceptance.ExactStrings.ReadVerdict(e.Data))
                .OfType<Tamma.Core.Acceptance.ExactVerdict>()
                .ToList();
            var withPrevious = Tamma.Core.Acceptance.ExactStrings.WithPrevious(plan, verdicts);
            var sized = new Dictionary<string, string>(inputs, StringComparer.Ordinal) { ["plan_json"] = withPrevious };
            if (JsonSerializer.SerializeToUtf8Bytes(sized).Length > AgentRunRolePrompt.MaxInputsPayloadLength)
            {
                _logger.LogWarning("The exact-string verdicts for {Repository} do not fit the dispatch inputs; every string is measured again", repo);
                return bare;
            }
            return withPrevious;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not read the last exact-string verdicts for {Repository}; every string is measured again ({ErrorType})",
                repo, ex.GetType().Name);
            return bare;
        }

        static bool TagIs(string? tagsJson, string name, string value)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(tagsJson) ? "{}" : tagsJson);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && string.Equals(v.GetString(), value, StringComparison.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Validates the request's role and action and returns a copy whose <c>plan_json</c>
    /// carries them and the tenant's rendered prompt. Fails closed: an invalid pair, no
    /// tenant, no prompt or an oversized plan returns the reason and nothing is dispatched.
    /// </summary>
    private async Task<(DispatchAgentRunRequest? Body, string? Error)> AddRolePromptAsync(
        Guid? tenantId, DispatchAgentRunRequest body, CancellationToken ct)
    {
        if (AgentRunRolePrompt.Validate(body.Role, body.Action, _prompts) is { } invalid)
            return (null, invalid);
        var role = body.Role!.Trim();
        var action = body.Action!.Trim();
        if (tenantId is not Guid tid || tid == Guid.Empty)
            return (null, $"The {role}/{action} prompt needs a tenant; the agent run was not dispatched.");
        if (_promptRenderer is null)
            return (null, $"No prompt store is configured, so the {role}/{action} prompt cannot be resolved.");

        if (body.WorkItemJson is { } workItem && AgentRunRolePrompt.ContextContainsSecret(workItem))
            return (null, "The agent run's work item contains a possible credential.");

        string prompt;
        try
        {
            prompt = await _promptRenderer.RenderAsync(
                tid, role, action, AgentRunRolePrompt.Variables(role, body.WorkItemJson, body.Inputs), ct)
                .ConfigureAwait(false);
        }
        catch (TammaError ex) when (ex.Code == PromptStoreService.MissingVariableCode)
        {
            _logger.LogWarning("The {Role}/{Action} prompt of an agent run lacks a value it needs", role, action);
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Could not resolve the {Role}/{Action} prompt for an agent run ({ErrorType})",
                role, action, ex.GetType().Name);
            return (null, $"The {role}/{action} prompt could not be resolved.");
        }
        if (string.IsNullOrWhiteSpace(prompt))
            return (null, $"The {role}/{action} prompt is empty; the agent run was not dispatched.");

        if (AgentRunRolePrompt.ContainsSecret(prompt))
            return (null, $"The {role}/{action} prompt contains a possible credential.");

        string? planJson = null;
        body.Inputs?.TryGetValue("plan_json", out planJson);
        var (plan, planError) = AgentRunRolePrompt.AddToPlan(planJson, role, action, prompt);
        if (plan is null) return (null, planError);

        var inputs = new Dictionary<string, string>(body.Inputs ?? new(), StringComparer.Ordinal) { ["plan_json"] = plan };
        if (inputs.TryGetValue("agent_config_json", out var config) && AgentRunRolePrompt.ContextContainsSecret(config))
            return (null, "The agent run's configuration contains a possible credential.");
        var length = JsonSerializer.SerializeToUtf8Bytes(inputs).Length;
        if (length > AgentRunRolePrompt.MaxInputsPayloadLength)
            return (null, $"The serialized dispatch inputs are {length} bytes. The limit is {AgentRunRolePrompt.MaxInputsPayloadLength}.");
        return (body with { Inputs = inputs }, null);
    }

    /// <summary>The first runner version with task=resolve-conflicts (branch-sync).</summary>
    internal const string ResolveConflictsRunnerVersion = "1.4.0";

    internal const string ResolveConflictsTask = "resolve-conflicts";

    /// <summary>The first runner version with the read-only task=investigate (debug flows).</summary>
    internal const string InvestigateRunnerVersion = "1.8.0";

    internal const string InvestigateTask = "investigate";

    internal static bool IsInvestigateTask(IReadOnlyDictionary<string, string>? inputs) =>
        string.Equals(TaskOf(inputs), InvestigateTask, StringComparison.OrdinalIgnoreCase);

    internal static bool IsResolveConflictsTask(IReadOnlyDictionary<string, string>? inputs) =>
        string.Equals(TaskOf(inputs), ResolveConflictsTask, StringComparison.OrdinalIgnoreCase);

    internal const string ReviewTask = "review";
    internal const string SecurityScanTask = "security-scan";

    private static string? TaskOf(IReadOnlyDictionary<string, string>? inputs) =>
        inputs is not null && inputs.TryGetValue("task", out var task) ? task?.Trim() : null;

    internal static bool IsReviewTask(IReadOnlyDictionary<string, string>? inputs) =>
        string.Equals(TaskOf(inputs), ReviewTask, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSecurityScanTask(IReadOnlyDictionary<string, string>? inputs) =>
        string.Equals(TaskOf(inputs), SecurityScanTask, StringComparison.OrdinalIgnoreCase);

    /// <summary>The runner version a read-only task needs, or null for a task every runner runs.</summary>
    internal static string? RequiredRunnerVersion(IReadOnlyDictionary<string, string>? inputs) =>
        IsReviewTask(inputs) ? ReviewRunnerVersion
        : IsSecurityScanTask(inputs) ? SecurityScanRunnerVersion
        : null;

    /// <summary>True only when the platform confirms <paramref name="branch"/> is the repository's default branch.</summary>
    private static async Task<bool> IsDefaultBranchAsync(
        IGitPlatformClient client, string owner, string name, string? branch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch)) return false;
        try
        {
            var repo = await client.GetRepoAsync(owner, name, ct).ConfigureAwait(false);
            return repo is PlatformResult<PModels.Repo>.Ok ok
                && string.Equals(ok.Value.DefaultBranch, branch.Trim(), StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false; // fail closed
        }
    }

    /// <summary>True when the dispatch ref is the work branch named in the inputs (or there is none to compare).</summary>
    internal static bool IsDispatchedOnTheBranchItJudges(DispatchAgentRunRequest body)
    {
        var workBranch = body.Inputs is not null && body.Inputs.TryGetValue("branch_name", out var b) ? b?.Trim() : null;
        return string.IsNullOrWhiteSpace(workBranch)
            || string.IsNullOrWhiteSpace(body.Ref)
            || string.Equals(workBranch, body.Ref.Trim(), StringComparison.Ordinal);
    }

    private static string ReadOnlyTaskName(IReadOnlyDictionary<string, string>? inputs) =>
        IsSecurityScanTask(inputs) ? "security scan" : IsInvestigateTask(inputs) ? "investigation" : "review";

    /// <summary>True only for a parseable marker at or above <paramref name="requiredVersion"/>.
    /// A missing or malformed marker supports nothing.</summary>
    internal static bool RunnerSupports(string? installedVersion, string requiredVersion) =>
        Version.TryParse(installedVersion?.Trim(), out var installed)
        && installed >= Version.Parse(requiredVersion);

    /// <summary>True only for a parseable marker at or above <see cref="ReviewRunnerVersion"/>.
    /// A missing or malformed marker is not a review runner.</summary>
    internal static bool SupportsReview(string? installedVersion) =>
        RunnerSupports(installedVersion, ReviewRunnerVersion);

    private async Task<AgentDispatchRunResult> DispatchFailAsync(
        Guid? tenantId, string repo, string correlationId, DateTime dispatchedAt,
        string failureCode, string reason, int? platformStatusCode, CancellationToken ct)
    {
        var fail = new AgentDispatchRunResult
        {
            Success = false,
            CredentialSource = AgentDispatchCredentialSources.Installation,
            DispatchedAt = dispatchedAt,
            FailureCode = failureCode,
            FailureReason = reason,
            PlatformStatusCode = platformStatusCode,
            CorrelationId = correlationId,
        };
        await EmitAsync(AgentDispatchEventTypes.RunTriggeredFailed, AgentDispatchEventTypes.RunTriggerOperation,
            tenantId, repo, correlationId, AgentDispatchCredentialSources.Installation, runId: null, failureCode,
            new { }, ct).ConfigureAwait(false);
        return fail;
    }

    // ===================================================================
    // Discover / poll run status
    // ===================================================================

    public Task<AgentRunStatusResult> DiscoverRunAsync(
        Guid? tenantId, string repo, string branch, DateTime createdAfter, string? correlationId, string? workflowFile,
        CancellationToken ct = default)
    {
        var corr = correlationId ?? string.Empty;
        var file = string.IsNullOrWhiteSpace(workflowFile) ? DefaultWorkflowFile : workflowFile;
        return ExecuteGuardedAsync(
            () => DiscoverRunCoreAsync(tenantId, repo, branch, createdAfter, corr, file, ct),
            tenantId, repo, AgentDispatchEventTypes.RunDiscoverOperation, AgentDispatchEventTypes.RunPolledFailed,
            corr, runId: null,
            fail: (code, reason) => new AgentRunStatusResult
            { Success = false, Found = false, FailureCode = code, FailureReason = reason, CorrelationId = corr }, ct);
    }

    private async Task<AgentRunStatusResult> DiscoverRunCoreAsync(
        Guid? tenantId, string repo, string branch, DateTime createdAfter, string correlationId, string workflowFile,
        CancellationToken ct)
    {
        const string op = AgentDispatchEventTypes.RunDiscoverOperation;
        var (owner, name, parsed) = ParseRepo(repo);

        var gate = await GuardOrDenyRunAsync(tenantId, repo, op, AgentDispatchEventTypes.RunPolledFailed,
            correlationId, null,
            reason => new AgentRunStatusResult
            {
                Success = false, Found = false,
                FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized, FailureReason = reason, CorrelationId = correlationId,
            }, ct).ConfigureAwait(false);
        if (gate is not null) return gate;

        if (!parsed)
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, null, ct).ConfigureAwait(false);

        var driver = await ResolveDriverAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (driver?.Actions is null)
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, null, ct).ConfigureAwait(false);

        // Only the agent's run: dispatches of the runner file. The repo's own CI on the same
        // branch (e.g. triggered by the agent's push) is never a candidate.
        var runsRes = await driver.Actions.ListRunsAsync(
            owner, name,
            new PModels.ListWorkflowRunsRequest(branch, PerPage: DiscoverPageSize, WorkflowFileName: workflowFile, Event: WorkflowDispatchEvent),
            ct).ConfigureAwait(false);
        if (runsRes is PlatformResult<IReadOnlyList<PModels.WorkflowRun>>.Failed { Error: var listError }
            && PlatformErrorText.IsCapabilityUnsupported(listError))
        {
            // The platform cannot tell the agent's run from any other — an explicit failure,
            // never "not found yet" and never an unfiltered guess.
            const string reason = "This platform cannot list runs by workflow file and event, so the agent's run cannot be identified.";
            await EmitAsync(AgentDispatchEventTypes.RunPolledFailed, op, tenantId, repo, correlationId,
                AgentDispatchCredentialSources.Installation, runId: null, AgentDispatchFailureCodes.CapabilityUnsupported,
                new { reason }, ct).ConfigureAwait(false);
            return new AgentRunStatusResult
            {
                Success = false, Found = false, CredentialSource = AgentDispatchCredentialSources.Installation,
                FailureCode = AgentDispatchFailureCodes.CapabilityUnsupported, FailureReason = reason,
                CorrelationId = correlationId,
            };
        }
        if (runsRes is not PlatformResult<IReadOnlyList<PModels.WorkflowRun>>.Ok runsOk)
        {
            // Poll posture parity: a transient platform failure during discovery
            // is "not visible yet" — the monitor keeps waiting inside its own
            // bounded SLA (never an abort on a blip).
            _logger.LogDebug("Run discovery listing failed for {Repo}@{Branch}; treating as not-found", repo, branch);
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, null, ct).ConfigureAwait(false);
        }

        // Runs are newest-first; take the newest at-or-after the dispatch
        // window (60s clock-skew allowance, mirroring the driver's own
        // dispatch correlation).
        var floor = createdAfter.ToUniversalTime().AddSeconds(-60);
        var run = PickDiscoveredRun(runsOk.Value, floor, correlationId);
        return await PollResultAsync(tenantId, repo, op, correlationId, run, branch, ct).ConfigureAwait(false);
    }

    public Task<AgentRunStatusResult> GetRunAsync(
        Guid? tenantId, string repo, long runId, string? correlationId, CancellationToken ct = default)
    {
        var corr = correlationId ?? string.Empty;
        return ExecuteGuardedAsync(
            () => GetRunCoreAsync(tenantId, repo, runId, corr, ct),
            tenantId, repo, AgentDispatchEventTypes.RunPollOperation, AgentDispatchEventTypes.RunPolledFailed,
            corr, runId,
            fail: (code, reason) => new AgentRunStatusResult
            { Success = false, Found = false, RunId = runId, FailureCode = code, FailureReason = reason, CorrelationId = corr }, ct);
    }

    private async Task<AgentRunStatusResult> GetRunCoreAsync(
        Guid? tenantId, string repo, long runId, string correlationId, CancellationToken ct)
    {
        const string op = AgentDispatchEventTypes.RunPollOperation;
        var (owner, name, parsed) = ParseRepo(repo);

        var gate = await GuardOrDenyRunAsync(tenantId, repo, op, AgentDispatchEventTypes.RunPolledFailed,
            correlationId, runId,
            reason => new AgentRunStatusResult
            {
                Success = false, Found = false, RunId = runId,
                FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized, FailureReason = reason, CorrelationId = correlationId,
            }, ct).ConfigureAwait(false);
        if (gate is not null) return gate;

        if (!parsed)
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, runId, ct).ConfigureAwait(false);

        var driver = await ResolveDriverAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (driver?.Actions is null)
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, runId, ct).ConfigureAwait(false);

        var runRes = await driver.Actions.GetRunStatusAsync(
            owner, name, runId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        if (runRes is not PlatformResult<PModels.WorkflowRun>.Ok runOk)
        {
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, runId, ct).ConfigureAwait(false);
        }
        return await PollResultAsync(tenantId, repo, op, correlationId, runOk.Value, headBranch: null, ct).ConfigureAwait(false);
    }

    /// <summary>Map a discovered/polled run (or null) into a SUCCESSFUL status
    /// result — a null run means "not visible yet" (Found=false), still a
    /// successful poll (200) the monitor treats as keep-waiting.
    ///
    /// <para>AC7 — only a TERMINAL poll emits an audit event (the monitor polls
    /// every tick for ~35 minutes; per-poll events bloat the store).</para></summary>
    private async Task<AgentRunStatusResult> PollResultAsync(
        Guid? tenantId, string repo, string op, string correlationId, PModels.WorkflowRun? run,
        string? headBranch, CancellationToken ct)
    {
        if (run is null)
            return await PollNotFoundAsync(tenantId, repo, op, correlationId, null, ct).ConfigureAwait(false);

        var runId = long.TryParse(run.RunId, out var id) ? id : (long?)null;
        var result = new AgentRunStatusResult
        {
            Success = true,
            CredentialSource = AgentDispatchCredentialSources.Installation,
            Found = true,
            RunId = runId,
            Status = run.Status,
            Conclusion = run.Conclusion,
            WorkflowRunUrl = run.HtmlUrl,
            HeadBranch = headBranch,
            CreatedAt = run.StartedAt.UtcDateTime,
            UpdatedAt = (run.CompletedAt ?? run.StartedAt).UtcDateTime,
            ArtifactsUrl = null, // platform-neutral runs carry no artifacts URL; collect lists artifacts directly.
            WorkflowPath = run.WorkflowPath,
            Event = run.Event,
            Title = run.DisplayTitle,
            CorrelationId = correlationId,
        };

        if (IsTerminalStatus(run.Status) || run.Conclusion is not null)
        {
            await EmitAsync(AgentDispatchEventTypes.RunPolledSuccess, op, tenantId, repo, correlationId,
                AgentDispatchCredentialSources.Installation, runId, failureCode: null,
                new { runId, status = run.Status, found = true }, ct).ConfigureAwait(false);
        }
        return result;
    }

    private Task<AgentRunStatusResult> PollNotFoundAsync(
        Guid? tenantId, string repo, string op, string correlationId, long? runId, CancellationToken ct)
    {
        // AC7 — a not-yet-visible run is a non-terminal poll: emit NO audit event.
        var result = new AgentRunStatusResult
        {
            Success = true,
            CredentialSource = AgentDispatchCredentialSources.Installation,
            Found = false,
            RunId = runId,
            CorrelationId = correlationId,
        };
        return Task.FromResult(result);
    }

    // ===================================================================
    // Collect results
    // ===================================================================

    public Task<AgentRunResultsResult> CollectResultsAsync(
        Guid? tenantId, string repo, long runId, CollectAgentRunRequest body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        return ExecuteGuardedAsync(
            () => CollectResultsCoreAsync(tenantId, repo, runId, body, ct),
            tenantId, repo, AgentDispatchEventTypes.ResultsCollectOperation, AgentDispatchEventTypes.ResultsCollectedFailed,
            body.CorrelationId, runId,
            fail: (code, reason) => new AgentRunResultsResult
            { Success = false, FailureCode = code, FailureReason = reason, CorrelationId = body.CorrelationId }, ct);
    }

    private async Task<AgentRunResultsResult> CollectResultsCoreAsync(
        Guid? tenantId, string repo, long runId, CollectAgentRunRequest body, CancellationToken ct)
    {
        const string op = AgentDispatchEventTypes.ResultsCollectOperation;
        var (owner, name, parsed) = ParseRepo(repo);

        var gate = await GuardOrDenyRunAsync(tenantId, repo, op, AgentDispatchEventTypes.ResultsCollectedFailed,
            body.CorrelationId, runId,
            reason => new AgentRunResultsResult
            {
                Success = false,
                FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized, FailureReason = reason, CorrelationId = body.CorrelationId,
            }, ct).ConfigureAwait(false);
        if (gate is not null) return gate;

        if (!parsed)
        {
            var badRepo = new AgentRunResultsResult
            {
                Success = false,
                FailureCode = AgentDispatchFailureCodes.PlatformError,
                FailureReason = $"Invalid repository format '{repo}' (expected 'owner/repo')",
                CorrelationId = body.CorrelationId,
            };
            await EmitAsync(AgentDispatchEventTypes.ResultsCollectedFailed, op, tenantId, repo, body.CorrelationId,
                credentialSource: null, runId, AgentDispatchFailureCodes.PlatformError, new { }, ct).ConfigureAwait(false);
            return badRepo;
        }

        var driver = await ResolveDriverAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (driver is null)
        {
            var noDriver = new AgentRunResultsResult
            {
                Success = false,
                FailureCode = AgentDispatchFailureCodes.ActionsNotConfigured,
                FailureReason = "No platform driver resolved for this deployment/tenant.",
                CorrelationId = body.CorrelationId,
            };
            await EmitAsync(AgentDispatchEventTypes.ResultsCollectedFailed, op, tenantId, repo, body.CorrelationId,
                credentialSource: null, runId, AgentDispatchFailureCodes.ActionsNotConfigured, new { }, ct).ConfigureAwait(false);
            return noDriver;
        }

        var result = await _aggregator.AggregateAsync(driver, tenantId, owner, name, runId, body, ct).ConfigureAwait(false);
        await EmitAsync(AgentDispatchEventTypes.ResultsCollectedSuccess, op, tenantId, repo, body.CorrelationId,
            AgentDispatchCredentialSources.Installation, runId, failureCode: null,
            new { runId, agentSuccess = result.AgentSuccess, prNumber = result.PrNumber }, ct).ConfigureAwait(false);
        return result;
    }

    // ===================================================================
    // Resolve installation id (webhook wait-key scoping — NO DCB event)
    // ===================================================================

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> ListBranchChangedFilesAsync(
        Guid? tenantId, string repo, string branch, CancellationToken ct = default)
    {
        var (owner, name, parsed) = ParseRepo(repo);
        if (!parsed || string.IsNullOrWhiteSpace(branch)) return null;
        try
        {
            var authz = await _authorizer.AuthorizeAsync(tenantId, repo, ct).ConfigureAwait(false);
            if (!authz.Allowed) return null;

            var driver = await ResolveDriverAsync(tenantId, repo, ct).ConfigureAwait(false);
            if (driver is null) return null;

            var res = await driver.Client.ListBranchFileChangesAsync(
                new Tamma.Platforms.Abstractions.Models.ListBranchFileChangesRequest(owner, name, branch), ct).ConfigureAwait(false);
            return res is Tamma.Platforms.Abstractions.PlatformResult<IReadOnlyList<Tamma.Platforms.Abstractions.Models.PrFile>>.Ok ok
                ? ok.Value.Select(f => f.Path).ToList()
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Branch file-change read failed for {Repo}@{Branch}",
                LogSanitizer.Clean(repo), LogSanitizer.Clean(branch));
            return null;
        }
    }

    public async Task<AgentInstallationResult> ResolveInstallationAsync(
        Guid? tenantId, string repo, string? correlationId, CancellationToken ct = default)
    {
        var corr = correlationId ?? string.Empty;
        try
        {
            var authz = await _authorizer.AuthorizeAsync(tenantId, repo, ct).ConfigureAwait(false);
            if (!authz.Allowed)
                return new AgentInstallationResult
                { Success = false, FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized, FailureReason = authz.Reason, CorrelationId = corr };

            var (owner, name, parsed) = ParseRepo(repo);
            if (!parsed)
                return new AgentInstallationResult
                { Success = false, FailureCode = AgentDispatchFailureCodes.PlatformError, FailureReason = "invalid repo", CorrelationId = corr };

            var installation = await _installations
                .GetByRepoFullNameAsync($"{owner}/{name}").ConfigureAwait(false);
            if (installation?.TenantId is null || installation.TenantId != tenantId)
                return new AgentInstallationResult
                {
                    Success = false,
                    FailureCode = AgentDispatchFailureCodes.RepoNotAuthorized,
                    FailureReason = "no persisted installation for the verified tenant grants access to this repository",
                    CorrelationId = corr,
                };
            return new AgentInstallationResult { Success = true, InstallationId = installation.InstallationId, CorrelationId = corr };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "installation resolution threw for repo {Repo}", LogSanitizer.Clean(repo));
            return new AgentInstallationResult
            { Success = false, FailureCode = AgentDispatchFailureCodes.PlatformError, FailureReason = "installation resolution failed", CorrelationId = corr };
        }
    }

    // ===================================================================
    // Guard / guarded-envelope shared paths
    // ===================================================================

    /// <summary>Run the cross-tenant guard. On deny, emit the terminal FAILED event
    /// and return the 403 result (built by <paramref name="makeDenied"/> from the
    /// deny reason); the platform is NEVER called and no driver is resolved.
    /// On allow, returns null so the caller proceeds.</summary>
    private async Task<T?> GuardOrDenyRunAsync<T>(
        Guid? tenantId, string repo, string operation, string failedEventType, string correlationId, long? runId,
        Func<string?, T> makeDenied, CancellationToken ct) where T : class, IAgentDispatchResult
    {
        var authz = await _authorizer.AuthorizeAsync(tenantId, repo, ct).ConfigureAwait(false);
        if (authz.Allowed) return null;

        // credentialSource is null — no driver/credential was resolved (fail-closed).
        await EmitAsync(failedEventType, operation, tenantId, repo, correlationId, credentialSource: null,
            runId, AgentDispatchFailureCodes.RepoNotAuthorized, new { }, ct).ConfigureAwait(false);
        return makeDenied(authz.Reason);
    }

    /// <summary>Run one mediation op body; convert any unexpected exception (DB read,
    /// driver compose, transport) into a typed key-free PLATFORM_ERROR result plus
    /// exactly one terminal FAILED event. A cancellation is not a platform failure
    /// and propagates. Mirrors Story 38-1's ExecuteGuardedAsync.</summary>
    private async Task<T> ExecuteGuardedAsync<T>(
        Func<Task<T>> body, Guid? tenantId, string repo, string operation, string failedEventType,
        string correlationId, long? runId, Func<string, string, T> fail, CancellationToken ct)
        where T : IAgentDispatchResult
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "agent-dispatch op {Operation} threw; returning typed PLATFORM_ERROR (never a raw 5xx) with one FAILED event. correlationId={CorrelationId}, repo={Repo}, tenantId={TenantId}",
                operation, LogSanitizer.Clean(correlationId), LogSanitizer.Clean(repo), tenantId);

            await EmitAsync(failedEventType, operation, tenantId, repo, correlationId, credentialSource: null,
                runId, AgentDispatchFailureCodes.PlatformError, new { }, ct).ConfigureAwait(false);

            return fail(AgentDispatchFailureCodes.PlatformError, "an unexpected error occurred processing the agent-dispatch operation");
        }
    }

    // ===================================================================
    // DCB audit (exactly one terminal AGENT_DISPATCH.* event per call)
    // ===================================================================

    /// <summary>
    /// Adds the runner channel to the run's <c>agent_config_json</c>: the API's public URL, the
    /// tenant id and the OIDC audience. None of it is secret (public repositories show the
    /// inputs); the runner proves its run with its job's own GitHub OIDC token. Unchanged when
    /// the channel is off, the run has no tenant, or the existing config is not a JSON object.
    /// </summary>
    internal static Dictionary<string, string> WithRunnerChannel(
        Dictionary<string, string>? inputs, Guid? tenantId, Tamma.Api.Services.RunnerChannel.RunnerChannelOptions? channel)
    {
        var result = new Dictionary<string, string>(inputs ?? new(), StringComparer.Ordinal);
        if (channel is not { Enabled: true } || tenantId is not { } tenant || tenant == Guid.Empty) return result;

        System.Text.Json.Nodes.JsonObject? config;
        try
        {
            config = result.TryGetValue("agent_config_json", out var raw) && !string.IsNullOrWhiteSpace(raw)
                ? System.Text.Json.Nodes.JsonNode.Parse(raw) as System.Text.Json.Nodes.JsonObject
                : new System.Text.Json.Nodes.JsonObject();
        }
        catch (JsonException)
        {
            config = null;
        }
        if (config is null) return result;

        config["channel"] = new System.Text.Json.Nodes.JsonObject
        {
            ["url"] = channel.PublicUrl!.TrimEnd('/'),
            ["tenantId"] = tenant.ToString(),
            ["audience"] = channel.Audience,
        };
        result["agent_config_json"] = config.ToJsonString();
        return result;
    }

    private async Task EmitAsync(
        string eventType, string operation, Guid? tenantId, string repo, string correlationId,
        string? credentialSource, long? runId, string? failureCode, object data, CancellationToken ct)
    {
        try
        {
            object tagsObj = (runId, failureCode) switch
            {
                (null, null) => new { tenantId = tenantId?.ToString(), repo, operation, credentialSource, correlationId },
                (not null, null) => new { tenantId = tenantId?.ToString(), repo, operation, credentialSource, correlationId, runId = runId!.Value.ToString() },
                (null, not null) => new { tenantId = tenantId?.ToString(), repo, operation, credentialSource, correlationId, failureCode },
                _ => new { tenantId = tenantId?.ToString(), repo, operation, credentialSource, correlationId, runId = runId!.Value.ToString(), failureCode },
            };

            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = eventType,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(tagsObj),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(data),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "AGENT_DISPATCH.* event append failed (type={Type}); the mediation result still returns. correlationId={CorrelationId}, repo={Repo}, tenantId={TenantId}",
                eventType, LogSanitizer.Clean(correlationId), LogSanitizer.Clean(repo), tenantId);
        }
    }

    // ===================================================================
    // Helpers
    // ===================================================================

    private static (string Owner, string Name, bool Parsed) ParseRepo(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo)) return (string.Empty, string.Empty, false);
        var parts = repo.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return (string.Empty, string.Empty, false);
        return (parts[0], parts[1], true);
    }

    private static bool IsTerminalStatus(string? status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);

    private static int? ParsePlatformStatus(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var colon = reason.IndexOf(':');
        var head = colon > 0 ? reason[..colon] : reason;
        return int.TryParse(head.Trim(), out var status) && status is >= 100 and < 600 ? status : null;
    }
}
