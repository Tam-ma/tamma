using System.Text.Json;
using Tamma.Api.Services.Chat;
using Tamma.Core.Status;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Status;

/// <summary>
/// Gather: the tenant's DCB event store (Desktop's <c>gather_events</c>). Reads the newest
/// <see cref="EventRows"/> events of ONE tenant through
/// <see cref="IEventRepository.QueryEventsAsync"/> (physically scoped to the tenant's schema; an
/// empty tenant id has no read path) and maps them onto live sources:
/// run-family events with a correlation id are workflow runs, <c>WORKITEM.*</c> and friends are
/// tracker issues, <c>CI.*</c>/<c>MERGE*</c>/<c>PR.*</c>/<c>REVIEW.*</c> are PRs and checks, the
/// rest is the plain event store. Chat, status, task and approval traffic is left out (the task
/// board reads decisions and approvals; the status job's own events must not fill the window).
/// </summary>
public sealed class EventStoreStatusReader : IStatusSourceReader
{
    /// <summary>Rows read per question, newest first. The subject match runs afterwards.</summary>
    public const int EventRows = 500;

    private static readonly string[] SkippedPrefixes = ["CHAT.", "STATUS.", "TASK.", "APPROVAL.", "CHANNEL."];
    private static readonly string[] RunPrefixes = ["CYCLE.", "WORKFLOW.", "AGENT.", "ADL.", "ENGINE."];
    private static readonly string[] PullRequestPrefixes = ["CI.", "MERGE.", "MERGE_APPROVAL.", "PR.", "REVIEW.", "GIT."];
    private static readonly string[] TrackerPrefixes = ["WORKITEM.", "ITERATION.", "PROJECT.", "ISSUE_STATUS."];

    private readonly IEventRepository _events;
    private readonly ILogger<EventStoreStatusReader> _logger;

    public EventStoreStatusReader(IEventRepository events, ILogger<EventStoreStatusReader> logger)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "event-store";

    public IReadOnlyList<LiveSourceKind> Kinds { get; } =
    [
        LiveSourceKind.EventStore,
        LiveSourceKind.WorkflowRuns,
        LiveSourceKind.PullRequests,
        LiveSourceKind.TrackerIssues,
    ];

    public async Task<StatusSourceRead> ReadAsync(StatusSourceContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.TenantId == Guid.Empty)
            return new StatusSourceRead(Array.Empty<GatheredSource>());

        var (rows, _) = await _events.QueryEventsAsync(
            ctx.TenantId, type: null, typeIsPrefix: false, correlationId: null, actor: null,
            from: null, to: null, cursor: null, limit: EventRows, includeTotal: false).ConfigureAwait(false);

        var sources = new List<GatheredSource>();
        var foreign = 0;
        foreach (var evt in rows)
        {
            ct.ThrowIfCancellationRequested();

            // Defence in depth: the store is already tenant-scoped; a row stamped for any other
            // tenant is dropped, never shown.
            if (evt.TenantId != ctx.TenantId)
            {
                foreign++;
                continue;
            }
            if (SkippedPrefixes.Any(p => evt.Type.StartsWith(p, StringComparison.Ordinal)))
                continue;

            if (Map(evt, ctx) is { } source)
                sources.Add(source);
        }

        if (foreign > 0)
            _logger.LogWarning(
                "status-answer event reader dropped {Count} row(s) not belonging to tenant {TenantId}", foreign, ctx.TenantId);

        return new StatusSourceRead(
            sources,
            rows.Count >= EventRows ? $"Searched the newest {EventRows} events only." : null);
    }

    private static GatheredSource? Map(DomainEvent evt, StatusSourceContext ctx)
    {
        var tags = ChatHistoryProjection.ParseObject(evt.Tags);
        var data = ChatHistoryProjection.ParseObject(evt.Data);

        var correlationId = Str(tags, "correlationId") ?? Str(data, "correlationId");
        var issueId = Str(tags, "issueId") ?? Str(data, "issueId");
        var workItemId = Str(data, "workItemId") ?? Str(tags, "workItemId");
        var decisionId = Str(data, "decisionId") ?? Str(tags, "decisionId");
        var prNumber = Str(data, "prNumber") ?? Str(tags, "prNumber");

        var kind = KindFor(evt.Type, correlationId);

        string entityKey;
        if (workItemId is not null) entityKey = $"workitem:{workItemId}";
        else if (decisionId is not null) entityKey = $"decision:{decisionId}";
        else if (kind == LiveSourceKind.WorkflowRuns && correlationId is not null) entityKey = $"run:{correlationId}";
        else if (issueId is not null) entityKey = $"event-entity:{issueId}";
        else if (prNumber is not null) entityKey = $"event-entity:pr:{prNumber}";
        else if (correlationId is not null) entityKey = $"run:{correlationId}";
        else return null;

        // The subject match runs on the whole record, as whole words ("pr" never matches "project").
        var combined = $"{evt.Type} {entityKey} {evt.Tags} {evt.Data}";
        if (!StatusClassifier.MatchesSubject(ctx.SubjectTokens, combined))
            return null;

        var state = Str(data, "status") ?? Str(data, "state") ?? Str(data, "to") ?? EventState(evt.Type);
        var title = Str(data, "title") ?? Str(data, "key") ?? issueId ?? correlationId ?? entityKey[(entityKey.IndexOf(':') + 1)..];
        var summary = Str(data, "summary") ?? Str(data, "reason") ?? evt.Type;
        var recordedAt = new DateTimeOffset(DateTime.SpecifyKind(evt.CreatedAt, DateTimeKind.Utc));
        var link = entityKey.StartsWith("run:", StringComparison.Ordinal) && correlationId is not null
            ? ctx.Links.Run(correlationId)
            : ctx.Links.Event(evt.Type, evt.SequenceNumber);

        return new GatheredSource
        {
            SourceId = $"event:{evt.SequenceNumber}",
            ReadInRunId = ctx.RunId,
            EntityKey = entityKey,
            Kind = kind,
            Tier = SourceTier.Live,
            Seq = evt.SequenceNumber,
            RecordedAt = recordedAt,
            State = state,
            Title = title,
            Summary = summary,
            // An event does not say who a wait is on.
            WaitingOn = null,
            Link = link,
        };
    }

    private static LiveSourceKind KindFor(string type, string? correlationId)
    {
        if (PullRequestPrefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal)))
            return LiveSourceKind.PullRequests;
        if (TrackerPrefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal)))
            return LiveSourceKind.TrackerIssues;
        if (correlationId is not null && RunPrefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal)))
            return LiveSourceKind.WorkflowRuns;
        return LiveSourceKind.EventStore;
    }

    /// <summary>
    /// The state an event's type implies when its payload carries none. A bare <c>SUCCESS</c>
    /// says an operation was recorded, not that work is done; unknown types are shown as
    /// recorded, under Other, never guessed as running.
    /// </summary>
    internal static string EventState(string eventType)
    {
        var last = eventType[(eventType.LastIndexOf('.') + 1)..];
        return last switch
        {
            "COMPLETED" or "DECIDED" or "RESOLVED" or "MERGED" or "APPROVED" => "completed",
            "WAITING" or "ESCALATED" or "APPROVAL_REQUIRED" or "REQUESTED" => "waiting",
            "FAILED" or "REJECTED" or "ERROR" or "STEP_FAILED" => "failed",
            "CANCELLED" or "CANCELED" => "cancelled",
            "STARTED" or "RESUMED" or "RETRIED" => "running",
            _ => "recorded",
        };
    }

    private static string? Str(Dictionary<string, JsonElement> map, string key)
    {
        if (!map.TryGetValue(key, out var el)) return null;
        var s = el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }
}
