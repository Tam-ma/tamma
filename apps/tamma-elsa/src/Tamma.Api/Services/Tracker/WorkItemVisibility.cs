using Tamma.Api.Authorization;
using Tamma.Api.Services.Access;
using Tamma.Core;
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
    ITaskAudienceResolver audience,
    IUserRepoScopeCache scopes,
    ITenantContext tenantContext,
    ILogger<WorkItemVisibility>? logger = null)
{
    private readonly Dictionary<(Guid Viewer, Guid Project), bool> _decided = [];
    private bool _refreshed;
    private bool _failed;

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
            foreach (var project in await AllProjectsAsync())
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

    /// <summary>
    /// <see cref="CanSeeAsync"/> for a request about the assignee. It throws when access could not be
    /// checked, so that is not reported as a missing item.
    /// </summary>
    public async Task<bool> CanSeeOrFailAsync(WorkItemEntity item, Guid? viewerUserId)
    {
        if (await CanSeeAsync(item, viewerUserId))
            return true;
        return _failed ? throw AccessCheckFailed() : false;
    }

    /// <summary>
    /// The people who may be given work in a project: the members who can read its repository, or every
    /// member when it has none. Null means no limit. The assignee picker and every write that sets an
    /// assignee use this one list. It throws when access cannot be checked.
    /// </summary>
    public async Task<AssignablePeople?> AssignableAsync(Guid projectId)
    {
#pragma warning disable CS0618 // As in ForAsync: old tests only.
        if (audience is InitiatorOnlyTaskAudienceResolver)
            return null;
#pragma warning restore CS0618
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || await projects.GetAsync(projectId) is not { } project)
                return new AssignablePeople(new HashSet<Guid>());
            var people = project.RepositoryId is Guid repositoryId
                ? await audience.RepositoryReadersAsync(tenantId, repositoryId)
                : await audience.EligibleAudienceAsync(new TaskRef(tenantId, null, null, null), TenantRoleHierarchy.Member);
            return new AssignablePeople(
                (people ?? []).Select(p => p.UserId).ToHashSet(), RepositoryNotRegistered: people is null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Could not check who can be assigned in project {ProjectId}", projectId);
            throw AccessCheckFailed();
        }
    }

    /// <summary>The one error for access that could not be checked, as opposed to access that was refused.</summary>
    internal static TammaError AccessCheckFailed() => new(
        "TRACKER.ACCESS_CHECK_FAILED", "Could not check who has access. Try again.", retryable: true);

    private async Task<bool> CanSeeProjectAsync(Guid viewer, Guid projectId, ProjectEntity? project)
    {
        if (_decided.TryGetValue((viewer, projectId), out var known))
            return known;
        return _decided[(viewer, projectId)] = await DecideAsync(viewer, projectId, project);
    }

    private async Task<IReadOnlyList<ProjectEntity>> AllProjectsAsync()
    {
        try
        {
            return await projects.ListAsync(includeArchived: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex);
            return [];
        }
    }

    private async Task<bool> DecideAsync(Guid viewer, Guid projectId, ProjectEntity? project)
    {
        // One failure decides for the rest of the request; it is not tried again per project.
        if (_failed)
            return false;
        try
        {
            project ??= await projects.GetAsync(projectId);
            if (project is null || tenantContext.TenantId is not Guid tenantId)
                return false;
            var task = new TaskRef(tenantId, null, null, null, RepositoryId: project.RepositoryId);
            if (project.RepositoryId is not Guid repositoryId)
                return await audience.CanSeeAsync(viewer, task);

            // The resolver answers "open" for a repository its cached copy does not hold. So decide on
            // that copy: refresh it once when the repository is missing, and hide when it still is.
            if (!await audience.CanSeeAsync(viewer, task))
                return false;
            if (scopes.TryGet(tenantId, viewer) is not { } scope || !scope.VisibilityByRepoId.ContainsKey(repositoryId))
            {
                if (!_refreshed)
                {
                    _refreshed = true;
                    scopes.InvalidateUser(tenantId, viewer);
                    await audience.CanSeeAsync(viewer, task);
                }
                scope = scopes.TryGet(tenantId, viewer);
            }
            if (scope?.VisibilityByRepoId.ContainsKey(repositoryId) == true)
                return scope.GetEffectiveLevel(repositoryId, null) is not null;

            logger?.LogWarning(
                "Project {ProjectId} is linked to repository {RepositoryId}, which is not in the catalogue; its work items are hidden from everyone but their creator and assignee",
                projectId, repositoryId);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex);
            return false;
        }
    }

    private void Fail(Exception ex)
    {
        _failed = true;
        logger?.LogWarning(ex, "An access check for work items failed; for this request they are hidden from everyone but their creator and assignee");
    }
}

/// <summary>The people who may be given work in a project. Nobody, when its repository is not registered.</summary>
public sealed record AssignablePeople(IReadOnlySet<Guid> UserIds, bool RepositoryNotRegistered = false);
