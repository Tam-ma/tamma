using Tamma.Api.Services.Tasks;
using Tamma.Core.Status;

namespace Tamma.Api.Services.Status;

/// <summary>
/// Gather: the decision board and approvals (Desktop's <c>gather_tasks</c>) through the Task View
/// projection, which is tenant-scoped and ALSO filtered to what the asking user may see (the
/// 39-20 audience resolver): a person's status answer never lists a task they could not open in
/// the Task View. Pending items wait on the people eligible for the assigned role; completed ones
/// are decided.
/// </summary>
public sealed class TaskBoardStatusReader : IStatusSourceReader
{
    private readonly TaskInboxProjection _tasks;

    public TaskBoardStatusReader(TaskInboxProjection tasks)
    {
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
    }

    public string Name => "task-board";

    public IReadOnlyList<LiveSourceKind> Kinds { get; } = [LiveSourceKind.DecisionBoard, LiveSourceKind.Approvals];

    public async Task<StatusSourceRead> ReadAsync(StatusSourceContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.TenantId == Guid.Empty || ctx.UserId == Guid.Empty)
            return new StatusSourceRead(Array.Empty<GatheredSource>());

        var items = await _tasks.ListForUserAsync(ctx.TenantId, ctx.UserId, includeCompleted: true, ct).ConfigureAwait(false);

        var sources = new List<GatheredSource>();
        foreach (var item in items)
        {
            var title = $"{item.TaskType}{(string.IsNullOrWhiteSpace(item.DocumentType) ? "" : $" {item.DocumentType}")}"
                + (string.IsNullOrWhiteSpace(item.IssueId) ? "" : $" for {item.IssueId}");
            var combined = $"{item.SessionId} {item.IssueId} {item.DocumentType} {item.TaskType} {item.CorrelationId}";
            if (!StatusClassifier.MatchesSubject(ctx.SubjectTokens, combined))
                continue;

            var pending = string.Equals(item.Status, "pending", StringComparison.OrdinalIgnoreCase);
            sources.Add(new GatheredSource
            {
                SourceId = $"task:{item.SessionId:D}",
                ReadInRunId = ctx.RunId,
                // One claim per task: two tasks on one issue are two things to show, never one.
                EntityKey = $"task:{item.SessionId:D}",
                Kind = string.Equals(item.TaskType, TaskTypes.Approval, StringComparison.Ordinal)
                    ? LiveSourceKind.Approvals
                    : LiveSourceKind.DecisionBoard,
                Tier = SourceTier.Live,
                Seq = item.AssignedAt.UtcTicks,
                RecordedAt = item.AssignedAt,
                State = pending ? "pending" : "completed",
                Title = title,
                Summary = item.AutonomyContext ?? string.Empty,
                // The projection already limited this list to tasks the asking user is eligible
                // for, so the wait is on them (or on the role they hold), which the record names.
                WaitingOn = pending ? $"a {item.AssignedRole} (you are eligible)" : null,
                Link = ctx.Links.Task(item.SessionId),
            });
        }
        return new StatusSourceRead(sources);
    }
}
