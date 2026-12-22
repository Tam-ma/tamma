using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Tracker;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Tracker;

/// <summary>Who may see a work item. No Docker: the repositories are mocks.</summary>
[TestFixture]
public class WorkItemVisibilityTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Viewer = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task An_assignee_sees_an_item_someone_else_created(bool assigned, bool seen)
    {
        var item = new WorkItemEntity
        {
            Id = Guid.NewGuid(), Key = "TAM-1", Kind = "task", Status = "in_progress", Title = "Fix it", Rank = "a",
            CreatedByUserId = Other, AssigneeUserId = assigned ? Viewer : Other,
        };
        var items = new Mock<IWorkItemRepository>();
        items.Setup(r => r.GetAsync(item.Id)).ReturnsAsync(item);
        items.Setup(r => r.GetByKeyAsync(item.Key)).ReturnsAsync(item);
        items.Setup(r => r.ListWithRollupsAsync(It.IsAny<WorkItemQuery>()))
            .ReturnsAsync([new WorkItemWithRollup(item, 0, new Dictionary<string, int>())]);
        items.Setup(r => r.GetTimelineAsync(item.Key, null, 50, It.IsAny<IReadOnlyList<string>>()))
            .ReturnsAsync((Array.Empty<DomainEvent>(), false));
        var resolver = new Mock<ITaskAudienceResolver>();
        resolver.Setup(r => r.CanSeeAsync(It.IsAny<Guid>(), It.IsAny<TaskRef>()))
            .ReturnsAsync((Guid user, TaskRef task) => task.InitiatorUserId == user);
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        var tracker = new TrackerService(
            Mock.Of<IProjectRepository>(), items.Object, Mock.Of<ITrackerPreferenceRepository>(), resolver.Object, tenant.Object);

        (await tracker.ListWorkItemsAsync(new WorkItemListQuery(), Viewer)).Items.Any().Should().Be(seen, "list");
        (await tracker.GetWorkItemAsync(item.Id, Viewer) is not null).Should().Be(seen, "by id");
        (await tracker.GetWorkItemByKeyAsync(item.Key, Viewer) is not null).Should().Be(seen, "by key");
        (await tracker.GetWorkItemTimelineAsync(item.Id, Viewer, null, 50) is not null).Should().Be(seen, "timeline");

        // The resolver is never told that an assignee started the work.
        resolver.Verify(r => r.CanSeeAsync(
            It.IsAny<Guid>(), It.Is<TaskRef>(t => t.InitiatorUserId != Other)), Times.Never);
    }
}
