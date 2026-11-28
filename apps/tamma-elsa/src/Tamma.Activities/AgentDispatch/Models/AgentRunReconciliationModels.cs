namespace Tamma.Activities.AgentDispatch.Models;

public sealed record AgentRunBookmarkInventoryItem(
    string BookmarkId,
    string BookmarkName,
    string WorkflowInstanceId);

public sealed record AgentRunWorkflowInventoryItem(
    string WorkflowInstanceId,
    string DefinitionId,
    int Version,
    string Status,
    string SubStatus);

public sealed record AgentRunEngineInventory(
    IReadOnlyList<AgentRunBookmarkInventoryItem> Bookmarks,
    IReadOnlyList<AgentRunWorkflowInventoryItem> WorkflowInstances);

public sealed record AgentRunWaitReconciliationEntry(
    Guid WaitId,
    Guid? TenantId,
    Guid? UserId,
    string Repository,
    string BranchName,
    string SessionId,
    string BookmarkName,
    string WorkflowInstanceId,
    string? WorkflowFile,
    bool IsLegacy,
    string Disposition,
    bool RequiresOperatorResolution,
    string? DefinitionId = null,
    int? WorkflowVersion = null,
    string? WorkflowStatus = null,
    string? WorkflowSubStatus = null);

public sealed record AgentRunBookmarkReconciliationEntry(
    string BookmarkId,
    string BookmarkName,
    string WorkflowInstanceId,
    string Disposition,
    bool RequiresOperatorResolution,
    string? DefinitionId = null,
    int? WorkflowVersion = null,
    string? WorkflowStatus = null,
    string? WorkflowSubStatus = null);

public sealed record AgentRunWaitReconciliationReport(
    DateTimeOffset GeneratedAtUtc,
    bool ReadyForCutover,
    int PendingWaitCount,
    int PendingLegacyWaitCount,
    int UnresolvedCount,
    IReadOnlyList<AgentRunWaitReconciliationEntry> Waits,
    IReadOnlyList<AgentRunBookmarkReconciliationEntry> UnmatchedBookmarks);
