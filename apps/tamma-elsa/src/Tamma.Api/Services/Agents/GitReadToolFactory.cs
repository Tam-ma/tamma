using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Builds <see cref="GitReadTool"/> for one tenant's call: read-only repository access through
/// the tenant's own platform connection. It never touches the API host's filesystem.
/// </summary>
public sealed class GitReadToolFactory : IRepoReadToolFactory
{
    private readonly IPlatformResolver _platforms;
    private readonly IRepoAccessEvaluator? _repoAccess;

    public GitReadToolFactory(IPlatformResolver platforms, IRepoAccessEvaluator? repoAccess = null)
    {
        _platforms = platforms ?? throw new ArgumentNullException(nameof(platforms));
        _repoAccess = repoAccess;
    }

    public IToolExecutor Create(Guid tenantId, string correlationId, string? issueId) =>
        new GitReadTool(
            new OrchestratorToolContext(
                TenantId: tenantId, UserId: null, ActingUserId: null, DecisionSessionId: null,
                CorrelationId: correlationId, IssueId: issueId, AllowWriteVerbs: false),
            _platforms,
            _repoAccess);
}
