using Tamma.Api.Services.Access;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Tracker;

/// <summary>
/// Who may see a work item, for every tracker read and write:
/// <list type="bullet">
///   <item>its creator and its assignee, always;</item>
///   <item>whoever may read the repository its project is linked to;</item>
///   <item>the whole organization, when its project has no repository;</item>
///   <item>the engine (no viewer), always.</item>
/// </list>
/// A repository that is not in the organization's catalogue, or an access check that fails, leaves
/// only the creator and the assignee. Scoped: each project is decided once per request.
/// </summary>
public sealed class WorkItemVisibility(
    IProjectRepository projects,
    IRepoAccessRepository repositories,
    ITaskAudienceResolver audience,
    ITenantContext tenantContext,
    ILogger<WorkItemVisibility>? logger = null)
{
    private readonly Dictionary<(Guid Viewer, Guid Project), bool> _decided = [];
    private HashSet<Guid>? _catalogue;

    /// <summary>
    /// The items <paramref name="viewerUserId"/> may see in one project, or in all of them when
    /// <paramref name="projectId"/> is null. A null result means no limit.
    /// </summary>
    public async Task<WorkItemVisibleTo?> ForAsync(Guid? viewerUserId, Guid? projectId)
    {
#pragma warning disable CS0618 // The retired stub is registered by old tests only and means "no per-person rule".
        if (viewerUserId is not Guid viewer || audience is InitiatorOnlyTaskAudienceResolver)
            return null;
#pragma warning restore CS0618

        var open = new List<Guid>();
        if (projectId is Guid id)
        {
            if (await CanSeeProjectAsync(viewer, id, null))
                open.Add(id);
        }
        else
        {
            foreach (var project in await projects.ListAsync(includeArchived: true))
            {
                if (await CanSeeProjectAsync(viewer, project.Id, project))
                    open.Add(project.Id);
            }
        }
        return new WorkItemVisibleTo(viewer, open);
    }

    public async Task<bool> CanSeeAsync(WorkItemEntity item, Guid? viewerUserId) =>
        // The creator and the assignee need no lookup, so a failing one can't lock them out.
        viewerUserId is not Guid viewer
        || item.CreatedByUserId == viewer
        || item.AssigneeUserId == viewer
        || (await ForAsync(viewer, item.ProjectId))?.Allows(item) != false;

    private async Task<bool> CanSeeProjectAsync(Guid viewer, Guid projectId, ProjectEntity? project)
    {
        if (_decided.TryGetValue((viewer, projectId), out var known))
            return known;
        return _decided[(viewer, projectId)] = await DecideAsync(viewer, projectId, project);
    }

    private async Task<bool> DecideAsync(Guid viewer, Guid projectId, ProjectEntity? project)
    {
        try
        {
            project ??= await projects.GetAsync(projectId);
            if (project is null || tenantContext.TenantId is not Guid tenantId)
                return false;
            if (project.RepositoryId is Guid repositoryId)
            {
                // The resolver treats an unknown repository as open to the organization, so ask first.
                _catalogue ??= (await repositories.ListReposByTenantAsync(tenantId)).Select(r => r.Id).ToHashSet();
                if (!_catalogue.Contains(repositoryId))
                {
                    logger?.LogWarning(
                        "Project {ProjectId} is linked to repository {RepositoryId}, which is not in the catalogue; its work items are hidden from everyone but their creator and assignee",
                        projectId, repositoryId);
                    return false;
                }
            }
            return await audience.CanSeeAsync(viewer, new TaskRef(tenantId, null, null, null, RepositoryId: project.RepositoryId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The access check for project {ProjectId} failed; its work items are hidden from everyone but their creator and assignee", projectId);
            return false;
        }
    }
}
