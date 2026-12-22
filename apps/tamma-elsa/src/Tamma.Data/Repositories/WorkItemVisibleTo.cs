using Npgsql;
using NpgsqlTypes;
using Tamma.Data.Entities;

namespace Tamma.Data.Repositories;

/// <summary>
/// What one person may see: the items they created or are assigned to, and every item of
/// <paramref name="ProjectIds"/>. The API decides the projects (<c>WorkItemVisibility</c>); this is
/// the same rule for one item, for EF and for SQL. No filter (null) means the engine: everything.
/// </summary>
public sealed record WorkItemVisibleTo(Guid ViewerUserId, IReadOnlyCollection<Guid> ProjectIds)
{
    public bool Allows(WorkItemEntity item) =>
        item.CreatedByUserId == ViewerUserId || item.AssigneeUserId == ViewerUserId || ProjectIds.Contains(item.ProjectId);
}

internal static class WorkItemVisibleToExtensions
{
    public static IQueryable<WorkItemEntity> VisibleTo(this IQueryable<WorkItemEntity> items, WorkItemVisibleTo? visibleTo)
    {
        if (visibleTo is null)
            return items;
        var viewer = visibleTo.ViewerUserId;
        var projects = visibleTo.ProjectIds.ToArray();
        return items.Where(w => w.CreatedByUserId == viewer || w.AssigneeUserId == viewer || projects.Contains(w.ProjectId));
    }

    /// <summary>The <c>AND …</c> condition for the <c>work_items</c> row <paramref name="alias"/>; empty when there is no filter.</summary>
    public static string Sql(this WorkItemVisibleTo? visibleTo, string alias) => visibleTo is null
        ? string.Empty
        : $""" AND ({alias}."CreatedByUserId" = @viewer OR {alias}."AssigneeUserId" = @viewer OR {alias}."ProjectId" = ANY(@viewerProjects))""";

    /// <summary>The parameters <see cref="Sql"/> names, once per statement.</summary>
    public static IEnumerable<NpgsqlParameter> Parameters(this WorkItemVisibleTo? visibleTo) => visibleTo is null
        ? []
        :
        [
            new NpgsqlParameter("viewer", visibleTo.ViewerUserId),
            new NpgsqlParameter("viewerProjects", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = visibleTo.ProjectIds.ToArray() },
        ];
}
