using System.Text.Json;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Builds <see cref="GitReadTool"/> for one tenant's call: read-only access through the tenant's
/// own platform connection, pinned to the run's repository. It never touches the API host.
/// A read of any other repository is refused, logged as an error and recorded as
/// <see cref="AgentRunEventTypes.ToolRefused"/>; without a repository there is no tool.
/// </summary>
public sealed class GitReadToolFactory : IRepoReadToolFactory
{
    private readonly IPlatformResolver _platforms;
    private readonly IEventRepository _events;
    private readonly ILogger<GitReadToolFactory> _logger;

    public GitReadToolFactory(IPlatformResolver platforms, IEventRepository events, ILogger<GitReadToolFactory> logger)
    {
        _platforms = platforms ?? throw new ArgumentNullException(nameof(platforms));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IToolExecutor? Create(Guid tenantId, string? repository, string correlationId, string? issueId)
    {
        var pin = GitReadTool.RepositoryPin.Parse(repository,
            (asked, ct) => RecordRefusalAsync(tenantId, repository!, asked, correlationId, issueId, ct));
        if (pin is null)
        {
            return null;
        }

        return new GitReadTool(
            new OrchestratorToolContext(
                TenantId: tenantId, UserId: null, ActingUserId: null, DecisionSessionId: null,
                CorrelationId: correlationId, IssueId: issueId, AllowWriteVerbs: false),
            _platforms,
            repoAccess: null,
            pin: pin);
    }

    private async Task RecordRefusalAsync(
        Guid tenantId, string pinned, string asked, string correlationId, string? issueId, CancellationToken ct)
    {
        _logger.LogError(
            "Refused git_read of '{Asked}': this run may read only '{Pinned}'. tenantId={TenantId}, correlationId={CorrelationId}",
            asked, pinned, tenantId, correlationId);
        try
        {
            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = AgentRunEventTypes.ToolRefused,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["tenantId"] = tenantId.ToString(),
                    ["correlationId"] = correlationId,
                    ["issueId"] = issueId,
                }),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(new
                {
                    tool = ToolExecutionNames.RepoRead,
                    runsAs = ToolExecutionNames.RepoRead,
                    reason = HostToolAccess.OtherRepository,
                    repository = pinned,
                    asked,
                }),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The read is refused either way; a lost record is logged, not hidden.
            _logger.LogError(ex, "AGENT.TOOL.REFUSED append failed for git_read; the read was still refused.");
        }
    }
}
