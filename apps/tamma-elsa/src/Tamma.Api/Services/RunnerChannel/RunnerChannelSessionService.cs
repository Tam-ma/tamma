using Tamma.Data.Repositories;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>What a session request gets: a single-use ticket, or a typed refusal.</summary>
public abstract record RunnerSessionResult
{
    public sealed record Opened(string Ticket, DateTime ExpiresAt, RunnerChannelSession Session) : RunnerSessionResult;

    /// <param name="Code">
    /// <c>channel_disabled</c>, <c>bad_request</c>, <c>invalid_identity</c>, <c>unknown_session</c>
    /// (the runner retries: Tamma records the run's wait just after dispatch),
    /// <c>repository_mismatch</c>, <c>workflow_mismatch</c> (another workflow file, or the file from
    /// another branch than the one dispatched), <c>event_mismatch</c>, <c>run_mismatch</c>.
    /// </param>
    public sealed record Refused(string Code, int Status, string Detail) : RunnerSessionResult;
}

/// <summary>
/// Opens a run's channel session. The runner sends its tenant id and session id (both are in the
/// dispatch inputs, neither is secret) and its job's GitHub OIDC token. The session is opened only
/// when the token is valid and its repository, workflow (file and branch: <c>workflow_ref</c> and
/// <c>ref</c>) and event match the pending run Tamma dispatched for that session; that dispatch
/// then binds to that Actions run for good. The answer is a single-use ticket the agent's job
/// spends on its socket's <c>auth</c>.
/// </summary>
public sealed class RunnerChannelSessionService(
    RunnerChannelOptions options,
    IRunnerIdentityValidator identities,
    IAgentRunWaitRepository waits,
    RunnerChannelSessions sessions,
    RunnerChannelEvents events,
    ILogger<RunnerChannelSessionService> logger)
{
    public async Task<RunnerSessionResult> OpenAsync(string? tenantId, string? sessionId, string? idToken, CancellationToken ct)
    {
        if (!options.Enabled)
            return await RefuseAsync(tenantId, sessionId, "channel_disabled", 503, "The runner channel is off on this server.").ConfigureAwait(false);
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty
            || string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 128 || string.IsNullOrWhiteSpace(idToken))
            return await RefuseAsync(tenantId, sessionId, "bad_request", 400, "tenantId, sessionId and idToken are required.").ConfigureAwait(false);

        var identity = await identities.ValidateAsync(idToken, ct).ConfigureAwait(false);
        if (identity is null)
            return await RefuseAsync(tenantId, sessionId, "invalid_identity", 401, "The OIDC token is not a valid GitHub Actions token for this channel.").ConfigureAwait(false);

        Data.Entities.AgentRunWait? wait;
        try
        {
            wait = await waits.FindPendingBySessionByTenantAsync(tenant, sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "No pending run could be read for the session (tenant {TenantId}).", tenant);
            wait = null;
        }
        if (wait is null)
            return await RefuseAsync(tenantId, sessionId, "unknown_session", 404, "No pending run for this session; Tamma may not have recorded it yet.").ConfigureAwait(false);
        if (!string.Equals(wait.Repository, identity.Repository, StringComparison.OrdinalIgnoreCase))
            return await RefuseAsync(tenantId, sessionId, "repository_mismatch", 403, "The token's repository is not the run's repository.").ConfigureAwait(false);
        var workflowFile = FileName(string.IsNullOrWhiteSpace(wait.WorkflowFile)
            ? AgentDispatch.AgentDispatchMediationService.DefaultWorkflowFile : wait.WorkflowFile);
        var dispatchedRef = DispatchedRef(wait.BranchName);
        if (!string.Equals(identity.WorkflowRef, $"{identity.Repository}/.github/workflows/{workflowFile}@{dispatchedRef}", StringComparison.Ordinal)
            || !string.Equals(identity.Ref, dispatchedRef, StringComparison.Ordinal))
            return await RefuseAsync(tenantId, sessionId, "workflow_mismatch", 403, "The token's workflow is not the dispatched workflow on the dispatched branch.").ConfigureAwait(false);
        if (!string.Equals(identity.EventName, "workflow_dispatch", StringComparison.Ordinal))
            return await RefuseAsync(tenantId, sessionId, "event_mismatch", 403, "Only a dispatched run opens a channel.").ConfigureAwait(false);
        if (!sessions.TryBind(tenant, sessionId, wait.DispatchedAt, identity.RunId))
            return await RefuseAsync(tenantId, sessionId, "run_mismatch", 409, "This session belongs to another run.").ConfigureAwait(false);

        var session = new RunnerChannelSession(tenant, sessionId, wait.Repository, identity.RunId, sessions.Now + options.TicketLifetime);
        var ticket = sessions.Issue(session, RunnerTokenKind.Ticket);
        await events.SessionAsync(RunnerChannelEventTypes.SessionOpened, session,
            new { ticketExpiresAt = session.ExpiresAt, workflowFile }).ConfigureAwait(false);
        return new RunnerSessionResult.Opened(ticket, session.ExpiresAt, session);
    }

    private async Task<RunnerSessionResult> RefuseAsync(string? tenantId, string? sessionId, string code, int status, string detail)
    {
        await events.RefusedAsync(tenantId, sessionId, code).ConfigureAwait(false);
        return new RunnerSessionResult.Refused(code, status, detail);
    }

    /// <summary>The full ref a dispatch on <paramref name="branch"/> runs on.</summary>
    private static string DispatchedRef(string branch)
        => branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;

    private static string FileName(string path)
    {
        var slash = path.Replace('\\', '/').LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }
}
