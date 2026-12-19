using System.Text.Json;
using Tamma.Api.Services.Chat;
using Tamma.Core.Status;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Status;

/// <summary>
/// Gather: the tenant's DCB event store (Desktop's <c>gather_events</c>). Reads the newest
/// <see cref="EventRows"/> events of ONE tenant through
/// <see cref="IEventRepository.QueryRecentExcludingTypePrefixesAsync"/> (physically scoped to the
/// tenant's schema; an empty tenant id has no read path). Chat, status, task, approval and channel
/// traffic is excluded IN THE QUERY, so a long chat cannot push the real events out of the window
/// (the task board reads decisions and approvals; the status job's own events must not fill it).
///
/// <para>Rows are grouped into entities (a run is its correlation id; a work item, decision, issue
/// or PR is its own id) and the subject match runs per ENTITY: an entity is kept, with ALL of its
/// events, when any one of its events names the subject. So a run whose start event names "D15"
/// and whose completion event only carries the correlation id is reported by its newest event, as
/// completed, not as still running. The newest event of an entity then wins in reconcile.</para>
///
/// <para>What this reader is, honestly: it reads <b>recorded events</b>, never the run, PR or issue
/// records themselves. Run-family events with a correlation id are reported as "workflow run
/// events", <c>CI.*</c>/<c>MERGE*</c>/<c>PR.*</c>/<c>REVIEW.*</c> as "PR and CI events",
/// <c>WORKITEM.*</c> and friends as "tracker issue events"; the rest is the "event store". The
/// answer never claims that run records were read.</para>
/// </summary>
public sealed class EventStoreStatusReader : IStatusSourceReader
{
    /// <summary>Rows read per question, newest first. The subject match runs afterwards.</summary>
    public const int EventRows = 500;

    /// <summary>Event families left out by the query itself (never read, never counted against the window).</summary>
    internal static readonly string[] SkippedPrefixes = ["CHAT.", "STATUS.", "TASK.", "APPROVAL.", "CHANNEL."];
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

        var rows = await _events.QueryRecentExcludingTypePrefixesAsync(
            ctx.TenantId, SkippedPrefixes, EventRows).ConfigureAwait(false);

        var candidates = new List<Candidate>();
        var foreign = 0;
        foreach (var evt in rows)
        {
            ct.ThrowIfCancellationRequested();

            // Defence in depth: the store is already tenant-scoped; a row stamped for any other
            // tenant is dropped, never shown. Excluded families are dropped again here so a
            // repository that cannot filter in its query still never feeds them in.
            if (evt.TenantId != ctx.TenantId)
            {
                foreign++;
                continue;
            }
            if (SkippedPrefixes.Any(p => evt.Type.StartsWith(p, StringComparison.Ordinal)))
                continue;

            if (Map(evt, ctx) is { } candidate)
                candidates.Add(candidate);
        }

        // Subject match per ENTITY, as whole words ("pr" never matches "project"): keep every
        // event of an entity when any one of its events names the subject.
        var matching = candidates
            .GroupBy(c => c.Source.EntityKey, StringComparer.Ordinal)
            .Where(g => g.Any(c => StatusClassifier.MatchesSubject(ctx.SubjectTokens, c.SearchText)))
            .ToList();

        var sources = new List<GatheredSource>();
        foreach (var entity in matching)
        {
            // A completion event often carries no title; the entity's newest explicit title names it.
            var title = entity.Select(c => c.ExplicitTitle).FirstOrDefault(t => t is not null);
            sources.AddRange(entity.Select(c => title is null || c.ExplicitTitle is not null
                ? c.Source
                : c.Source with { Title = title }));
        }

        if (foreign > 0)
            _logger.LogWarning(
                "status-answer event reader dropped {Count} row(s) not belonging to tenant {TenantId}", foreign, ctx.TenantId);

        return new StatusSourceRead(
            sources,
            rows.Count >= EventRows ? $"Searched the newest {EventRows} events only." : null);
    }

    private sealed record Candidate(GatheredSource Source, string SearchText, string? ExplicitTitle);

    private static Candidate? Map(DomainEvent evt, StatusSourceContext ctx)
    {
        var tags = ChatHistoryProjection.ParseObject(evt.Tags);
        var data = ChatHistoryProjection.ParseObject(evt.Data);

        var correlationId = Str(tags, "correlationId") ?? Str(data, "correlationId");
        var issueId = Str(tags, "issueId") ?? Str(data, "issueId");
        var workItemId = Str(data, "workItemId") ?? Str(tags, "workItemId");
        var decisionId = Str(data, "decisionId") ?? Str(tags, "decisionId");
        var prNumber = Str(data, "prNumber") ?? Str(tags, "prNumber");

        var kind = KindFor(evt.Type, correlationId);

        // A run is ONE entity whatever ids its events also carry: its start event may name a work
        // item while its completion event has only the correlation id.
        string entityKey;
        if (kind == LiveSourceKind.WorkflowRuns && correlationId is not null) entityKey = $"run:{correlationId}";
        else if (workItemId is not null) entityKey = $"workitem:{workItemId}";
        else if (decisionId is not null) entityKey = $"decision:{decisionId}";
        else if (issueId is not null) entityKey = $"event-entity:{issueId}";
        else if (prNumber is not null) entityKey = $"event-entity:pr:{prNumber}";
        else if (correlationId is not null) entityKey = $"run:{correlationId}";
        else return null;

        var searchText = $"{evt.Type} {entityKey} {evt.Tags} {evt.Data}";

        var state = Str(data, "status") ?? Str(data, "state") ?? Str(data, "to") ?? EventState(evt.Type);
        var explicitTitle = Str(data, "title") ?? Str(data, "key");
        var title = explicitTitle ?? issueId ?? correlationId ?? entityKey[(entityKey.IndexOf(':') + 1)..];
        var summary = Str(data, "summary") ?? Str(data, "reason") ?? evt.Type;
        var recordedAt = new DateTimeOffset(DateTime.SpecifyKind(evt.CreatedAt, DateTimeKind.Utc));

        // Every event claim links to the event page (a member can open it and sees the event). A
        // run has no page of its own, so it links to the newest event the claim rests on.
        var link = ctx.Links.Event(evt.SequenceNumber);

        var source = new GatheredSource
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
        return new Candidate(source, searchText, explicitTitle);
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
    /// The state an event's type implies when its payload carries none, from the LAST segment of
    /// the type (<c>AGGREGATE.ACTION.STATUS</c>, or <c>AGGREGATE.ACTION</c> for the older names).
    /// <list type="bullet">
    ///   <item>failed — <c>FAILED</c>, <c>ERROR</c>, <c>REJECTED</c>, <c>DENIED</c>, <c>REFUSED</c>,
    ///     <c>EXCEEDED</c>, <c>TIMED_OUT</c>, <c>EXHAUSTED</c>, <c>ABORTED</c> and any <c>*_FAILED</c> /
    ///     <c>*_EXCEEDED</c> / <c>*_DENIED</c> / <c>*_REFUSED</c> / <c>*_TIMED_OUT</c>
    ///     (<c>WORKFLOW.RETRY_EXCEEDED</c>, <c>AGENT.CREDENTIAL.DENIED</c>, <c>BILLING.QUOTA.EXCEEDED</c>);</item>
    ///   <item>waiting — <c>BLOCKED</c>, <c>NEEDS_HUMAN</c>, <c>ESCALATED</c>, <c>REQUESTED</c>,
    ///     <c>APPROVAL_REQUESTED</c>, <c>WAIT_SUSPENDED</c>, <c>HELD</c>, <c>GATED</c>;</item>
    ///   <item>completed — <c>COMPLETED</c>, <c>DECIDED</c>, <c>RESOLVED</c>, <c>MERGED</c>, <c>APPROVED</c>,
    ///     and a bare <c>SUCCESS</c> / <c>SUCCEEDED</c> on a unit of work
    ///     (<c>AGENT.RUN.SUCCESS</c>, <c>AGENT.TASK.SUCCESS</c>, <c>AGENT.DISPATCH.SUCCESS</c>);</item>
    ///   <item>succeeded — any other <c>SUCCESS</c> / <c>PASSED</c>: one operation succeeded
    ///     (<c>AUTH.LOGIN.SUCCESS</c>, <c>AGENT.TOOL_CALL.SUCCESS</c>), which says nothing about the
    ///     work being done, so it is filed under Other, never Done;</item>
    ///   <item>running — <c>STARTED</c>, <c>RESUMED</c>, <c>RETRIED</c>, <c>DISPATCHED</c>, <c>TRIGGERED</c>,
    ///     <c>STEP_STARTED</c>, <c>STEP_COMPLETED</c> (a step finishing is not the run finishing);</item>
    ///   <item>cancelled — <c>CANCELLED</c>; anything else is "recorded", under Other, never guessed.</item>
    /// </list>
    /// </summary>
    internal static string EventState(string eventType)
    {
        var segments = eventType.Split('.');
        var last = segments[^1];
        var parent = segments.Length > 1 ? segments[^2] : string.Empty;

        if (last is "FAILED" or "ERROR" or "REJECTED" or "DENIED" or "REFUSED" or "EXCEEDED"
                or "TIMED_OUT" or "EXHAUSTED" or "ABORTED" or "STEP_FAILED"
            || last.EndsWith("_FAILED", StringComparison.Ordinal)
            || last.EndsWith("_EXCEEDED", StringComparison.Ordinal)
            || last.EndsWith("_DENIED", StringComparison.Ordinal)
            || last.EndsWith("_REFUSED", StringComparison.Ordinal)
            || last.EndsWith("_TIMED_OUT", StringComparison.Ordinal))
            return "failed";

        if (last is "BLOCKED" or "NEEDS_HUMAN" or "ESCALATED" or "REQUESTED" or "APPROVAL_REQUESTED"
                or "APPROVAL_REQUIRED" or "WAIT_SUSPENDED" or "WAITING" or "HELD" or "GATED")
            return "waiting";

        if (last is "COMPLETED" or "DECIDED" or "RESOLVED" or "MERGED" or "APPROVED")
            return "completed";

        if (last is "SUCCESS" or "SUCCEEDED")
            return parent is "RUN" or "TASK" or "DISPATCH" or "CYCLE" or "WORKFLOW" or "PIPELINE"
                ? "completed"
                : "succeeded";
        if (last is "PASSED")
            return "succeeded";

        if (last is "CANCELLED" or "CANCELED")
            return "cancelled";

        if (last is "STARTED" or "RESUMED" or "RETRIED" or "DISPATCHED" or "TRIGGERED"
                or "STEP_STARTED" or "STEP_COMPLETED")
            return "running";

        return "recorded";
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
