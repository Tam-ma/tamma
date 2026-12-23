using Microsoft.AspNetCore.Http;

namespace Tamma.Api.Services.AgentDispatch;

// ============================================================
// Story 38-2 (AC4/AC6) — the normalized, KEY-FREE result records the
// agent-dispatch endpoints return. Only CredentialSource (the constant label
// "installation") is ever present; the minted installation token NEVER appears
// here (nor in any log or DCB event). The mirroring engine-side wire types live
// in Tamma.Activities/LlmCall/Models/TammaApiModels.cs.
//
// The HTTP-status decision (ToHttpResult) is shared across all three run
// operations:
//   success                       -> 200
//   expected platform failure     -> 200 success:false (preserved platformStatusCode)
//   REPO_NOT_AUTHORIZED (guard)   -> 403 (fail-closed; platform never called)
// There is NO 503 token path: the installation token is minted internally, so a
// missing/unresolvable installation is an expected platform failure
// (ACTIONS_NOT_CONFIGURED) that rides inside 200 success:false. A raw 5xx is
// NEVER produced.
// ============================================================

/// <summary>Common shape shared by the three run-operation results so the HTTP
/// mapper can project any of them uniformly.</summary>
public interface IAgentDispatchResult
{
    bool Success { get; }
    string? FailureCode { get; }
}

/// <summary>Result of <c>POST .../runs</c> — a triggered <c>workflow_dispatch</c>.</summary>
public sealed record AgentDispatchRunResult : IAgentDispatchResult
{
    public bool Success { get; init; }
    public string? CredentialSource { get; init; }
    public string? WorkflowRunUrl { get; init; }
    public DateTime DispatchedAt { get; init; }
    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
    public int? PlatformStatusCode { get; init; }
    public string? CorrelationId { get; init; }
}

/// <summary>Result of <c>GET .../runs</c> (discover) and <c>GET .../runs/{id}</c>
/// (poll). <see cref="Found"/> is false when the platform is reachable but the run
/// isn't visible yet (discovery still searching / run disappeared) — that is a
/// SUCCESSFUL poll (200) the monitor treats as "keep waiting", NOT a failure.</summary>
public sealed record AgentRunStatusResult : IAgentDispatchResult
{
    public bool Success { get; init; }
    public string? CredentialSource { get; init; }

    /// <summary>Whether a matching run was returned. False ⇒ no run yet (still 200/success).</summary>
    public bool Found { get; init; }

    public long? RunId { get; init; }
    public string? Status { get; init; }
    public string? Conclusion { get; init; }
    public string? WorkflowRunUrl { get; init; }
    public string? HeadBranch { get; init; }
    public DateTime? CreatedAt { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public string? ArtifactsUrl { get; init; }

    /// <summary>The run's workflow file path, as the platform reports it (GitHub: <c>.github/workflows/x.yml</c>).</summary>
    public string? WorkflowPath { get; init; }

    /// <summary>What started the run (GitHub: <c>workflow_dispatch</c>, <c>push</c>, …).</summary>
    public string? Event { get; init; }

    /// <summary>The run's display title (carries the Tamma session id on runner 1.2.0+).</summary>
    public string? Title { get; init; }

    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
    public int? PlatformStatusCode { get; init; }
    public string? CorrelationId { get; init; }
}

/// <summary>Result of <c>GET .../runs/{id}/results</c> — the aggregated outputs of
/// a completed run. <see cref="Success"/> is the MEDIATION success (guard passed +
/// aggregation ran without throwing); <see cref="AgentSuccess"/> is the agent's
/// own task success (an agent can fail while collection succeeds).</summary>
public sealed record AgentRunResultsResult : IAgentDispatchResult
{
    public bool Success { get; init; }
    public string? CredentialSource { get; init; }

    public bool AgentSuccess { get; init; }
    public int? PrNumber { get; init; }
    public string? PrUrl { get; init; }
    public string CommitSha { get; init; } = string.Empty;

    /// <summary>True when <see cref="CommitSha"/> is the one this run's own result names; false when
    /// it is the live branch head read in its place, which anyone may have pushed.</summary>
    public bool CommitShaFromResult { get; init; }

    public IReadOnlyList<string> FilesChanged { get; init; } = Array.Empty<string>();
    public int CommitsCount { get; init; }
    public bool? ChecksPassed { get; init; }
    public int TokensUsed { get; init; }
    public int DurationSeconds { get; init; }
    public string? ErrorMessage { get; init; }
    public string? AgentLogSummary { get; init; }
    public string? AgentProvider { get; init; }
    public string? AgentVersion { get; init; }

    /// <summary>task=review only: approve | request_changes (null = no verdict).</summary>
    public string? ReviewDecision { get; init; }
    public string? ReviewSummary { get; init; }
    public IReadOnlyList<Tamma.Activities.AgentDispatch.Models.ReviewVerdictComment>? ReviewComments { get; init; }

    /// <summary>task=security-scan only: the scan report as JSON (null = the run produced none).</summary>
    public string? SecurityScanJson { get; init; }

    /// <summary>The structured report the plan asked the agent to write, as JSON (null = none).</summary>
    public string? ReportJson { get; init; }

    /// <summary>Why the agent stopped (AgentFailureKinds), for a failed run; null otherwise.</summary>
    public string? FailureKind { get; init; }

    /// <summary>How long each runner phase took, in order (runner 1.11.0+); null when not reported.</summary>
    public IReadOnlyList<Tamma.Activities.AgentDispatch.Models.AgentRunPhase>? Phases { get; init; }

    /// <summary>The model that did the work (runner 1.12.0+); null when unknown.</summary>
    public string? AgentModel { get; init; }

    /// <summary>The tests the runner measured after red and after green (runner 1.14.0+); null when not reported.</summary>
    public IReadOnlyList<Tamma.Activities.AgentDispatch.Models.AgentTestMeasurement>? Tests { get; init; }

    /// <summary>The runner's red and green checks (runner 1.15.0+); null when not reported.</summary>
    public Tamma.Activities.AgentDispatch.Models.AgentTestCheck? TestCheck { get; init; }

    /// <summary>What the agent's job could not run for want of Docker or sudo (runner 1.27.0+); null when nothing.</summary>
    public IReadOnlyList<Tamma.Activities.AgentDispatch.Models.AgentUnavailable>? Unavailable { get; init; }

    /// <summary>Addresses the agent's job was not allowed to reach (runner 1.28.0+), name:port; null when none.</summary>
    public IReadOnlyList<string>? RefusedAddresses { get; init; }

    /// <summary>Whether each exact string was shown at runtime (runner 1.16.0+); null when not reported.</summary>
    public IReadOnlyList<Tamma.Activities.AgentDispatch.Models.AgentExactCheck>? ExactCheck { get; init; }

    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
    public int? PlatformStatusCode { get; init; }
    public string? CorrelationId { get; init; }
}

/// <summary>Result of <c>GET .../installation</c> — resolves the GitHub App
/// installation id owning the repo, used ONLY to scope the inbound webhook-signal
/// wait key (finding 5). The id is not a secret; the guard still runs first.</summary>
public sealed record AgentInstallationResult : IAgentDispatchResult
{
    public bool Success { get; init; }
    public long? InstallationId { get; init; }
    public string? FailureCode { get; init; }
    public string? FailureReason { get; init; }
    public string? CorrelationId { get; init; }
}

/// <summary>
/// Story 38-2 (AC6) — the shared HTTP-status decision. A raw 5xx is NEVER
/// produced; expected platform failures ride inside 200 success:false so the
/// dispatch workflow branches on the outcome. Only the cross-tenant guard denial
/// (<c>REPO_NOT_AUTHORIZED</c>) maps to a non-200 (403, fail-closed).
/// </summary>
public static class AgentDispatchResultExtensions
{
    public static IResult ToHttpResult<T>(this T result) where T : IAgentDispatchResult
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Success)
        {
            return Results.Ok(result);
        }

        return result.FailureCode switch
        {
            AgentDispatchFailureCodes.RepoNotAuthorized =>
                Results.Json(result, statusCode: StatusCodes.Status403Forbidden),
            // Expected platform failures (workflow/run not found, dispatch rejected,
            // actions-not-configured, platform error) ride inside 200 success:false so
            // the dispatch workflow can branch on the outcome (preserved platformStatusCode).
            _ => Results.Ok(result),
        };
    }
}
