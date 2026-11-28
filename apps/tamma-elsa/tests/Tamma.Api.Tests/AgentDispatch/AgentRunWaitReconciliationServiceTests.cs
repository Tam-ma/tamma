using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.AgentDispatch;

[TestFixture]
public class AgentRunWaitReconciliationServiceTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Supported_tenant_wait_with_exact_bookmark_is_ready_for_normal_resume()
    {
        var wait = Wait(Tenant);
        var report = Build(wait, Bookmark(wait), Workflow(wait, "Running", "Suspended"));

        report.ReadyForCutover.Should().BeTrue();
        report.Waits.Single().Disposition.Should().Be("ready_for_tenant_resume");
        report.Waits.Single().WorkflowVersion.Should().Be(7);
        report.UnmatchedBookmarks.Should().BeEmpty();
    }

    [Test]
    public void Legacy_live_wait_blocks_cutover_even_when_bookmark_matches()
    {
        var wait = Wait(null, Guid.NewGuid());
        var report = Build(wait, Bookmark(wait), Workflow(wait, "Running", "Suspended"));

        report.ReadyForCutover.Should().BeFalse();
        report.PendingLegacyWaitCount.Should().Be(1);
        report.UnresolvedCount.Should().Be(1);
        report.Waits.Single().Disposition.Should().Be("legacy_requires_operator_resolution");
    }

    [Test]
    public void Missing_bookmark_on_active_workflow_is_a_stop_condition()
    {
        var wait = Wait(Tenant);
        var report = Build(wait, workflow: Workflow(wait, "Running", "Suspended"));

        report.ReadyForCutover.Should().BeFalse();
        report.Waits.Single().Disposition.Should().Be("unresolved_missing_bookmark");
        report.Waits.Single().RequiresOperatorResolution.Should().BeTrue();
    }

    [Test]
    public void Terminal_legacy_wait_has_documented_outcome_but_still_requires_row_closure()
    {
        var wait = Wait(null, Guid.NewGuid());
        var report = Build(wait, workflow: Workflow(wait, "Finished", "Finished"));

        report.ReadyForCutover.Should().BeFalse();
        report.PendingLegacyWaitCount.Should().Be(1);
        report.Waits.Single().Disposition.Should().Be("legacy_terminal_requires_row_resolution");
    }

    [Test]
    public void Duplicate_bookmarks_and_unmatched_active_bookmarks_are_unresolved()
    {
        var wait = Wait(Tenant);
        var first = Bookmark(wait);
        var duplicate = first with { BookmarkId = Guid.NewGuid().ToString() };
        var orphan = new AgentRunBookmarkInventoryItem(
            Guid.NewGuid().ToString(), "agent-run-other", "other-instance");
        var report = AgentRunWaitReconciliationService.Build(
            [wait],
            new AgentRunEngineInventory(
                [first, duplicate, orphan],
                [
                    Workflow(wait, "Running", "Suspended"),
                    new AgentRunWorkflowInventoryItem("other-instance", "single-issue-cycle", 1, "Running", "Suspended"),
                ]),
            Now);

        report.ReadyForCutover.Should().BeFalse();
        report.Waits.Single().Disposition.Should().Be("unresolved_ambiguous_bookmark");
        report.UnmatchedBookmarks.Single().Disposition.Should().Be("unresolved_unmatched_bookmark");
        report.UnresolvedCount.Should().Be(2);
    }

    private static AgentRunWaitReconciliationReport Build(
        AgentRunWait wait,
        AgentRunBookmarkInventoryItem? bookmark = null,
        AgentRunWorkflowInventoryItem? workflow = null,
        AgentRunBookmarkInventoryItem[]? bookmarks = null,
        AgentRunWorkflowInventoryItem[]? workflows = null)
    {
        var allBookmarks = bookmarks ?? (bookmark is null ? [] : [bookmark]);
        var allWorkflows = workflows ?? (workflow is null ? [] : [workflow]);
        return AgentRunWaitReconciliationService.Build(
            [wait], new AgentRunEngineInventory(allBookmarks, allWorkflows), Now);
    }

    private static AgentRunWait Wait(Guid? tenant, Guid? user = null)
    {
        var bookmarkName = $"agent-run-{tenant?.ToString() ?? "none"}-acme-widgets-tamma-issue-42-adl-42-task-0";
        return new AgentRunWait
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            UserId = user,
            BookmarkTenantId = tenant,
            Repository = "acme/widgets",
            BranchName = "tamma/issue-42",
            SessionId = "adl-42-task-0",
            BookmarkName = bookmarkName,
            WorkflowInstanceId = "wf-1",
            WorkflowFile = "tamma-agent.yml",
            Status = AgentRunWaitStatus.Pending,
            DispatchedAt = Now.AddMinutes(-5).UtcDateTime,
        };
    }

    private static AgentRunBookmarkInventoryItem Bookmark(AgentRunWait wait) =>
        new(Guid.NewGuid().ToString(), wait.BookmarkName, wait.WorkflowInstanceId);

    private static AgentRunWorkflowInventoryItem Workflow(AgentRunWait wait, string status, string subStatus) =>
        new(wait.WorkflowInstanceId, "single-issue-cycle", 7, status, subStatus);
}
