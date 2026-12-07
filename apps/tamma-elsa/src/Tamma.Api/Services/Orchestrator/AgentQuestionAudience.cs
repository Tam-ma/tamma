using Tamma.Api.Authorization;
using Tamma.Api.Services.Access;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Who an agent's question goes to and who may answer it (port of tamma-desktop #578): the
/// tenant's admins and owners who can see the repository. The same people
/// <c>POST /api/adl/agent-run/rerun</c> admits (<c>WorkflowsManage</c>), so chat never lets a
/// member or a read-only viewer answer or stop a run.
/// </summary>
public static class AgentQuestionAudience
{
    public static Task<IReadOnlyList<AudienceMember>> PeopleAsync(ITaskAudienceResolver audience, Guid tenantId, string repository, string? issueId = null) =>
        audience.EligibleAudienceAsync(new TaskRef(tenantId, InitiatorUserId: null, RepoKey: repository, IssueId: issueId), TenantRoleHierarchy.Admin);

    public static async Task<bool> CanAnswerAsync(ITaskAudienceResolver audience, Guid tenantId, string repository, Guid userId)
    {
        var people = await PeopleAsync(audience, tenantId, repository).ConfigureAwait(false);
        return people.Any(p => p.UserId == userId);
    }
}
