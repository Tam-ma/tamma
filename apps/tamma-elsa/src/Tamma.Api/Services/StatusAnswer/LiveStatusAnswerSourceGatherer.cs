using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Tasks;
using Tamma.Api.Services.Tracker;
using Tamma.Core.StatusAnswer;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.StatusAnswer;

/// <summary>
/// Step 2 (<c>gather</c>, <c>researcher</c>, read-only level 0) — reads every relevant
/// live source in the current turn, strictly scoped to <c>(tenantId, actingUserId)</c>:
/// <list type="number">
///   <item>DCB event store (<see cref="IEventRepository"/>)</item>
///   <item>Decision board (Lawh / Tamma decisions, answered decisions, decider comments)</item>
///   <item>Workflow &amp; run status (Elsa instances, bookmarks, waits, agent questions)</item>
///   <item>Thread &amp; sub-thread history (acting user's own chat &amp; workflow-initiation threads)</item>
///   <item>PRs, reviews, &amp; CI checks (plus PR body as <see cref="StatusSourceKind.DocOrPrBody"/>)</item>
///   <item>Tracker issues / work items</item>
///   <item>Approvals &amp; their history (<see cref="TaskInboxProjection"/> + <c>APPROVAL.*</c>)</item>
/// </list>
/// </summary>
public sealed partial class LiveStatusAnswerSourceGatherer : IStatusAnswerSourceGatherer
{
    private const int DefaultEventLimit = 40;

    /// <summary>Public API base used to turn API paths into full links (<c>Tamma:PublicApiUrl</c>,
    /// else <c>Tamma:ControlPlaneUrl</c>, else <see cref="DefaultPublicApiUrl"/>).</summary>
    public const string DefaultPublicApiUrl = "https://api.tamma.dev";

    [GeneratedRegex(
        @"\b(awaiting\s+approval|waiting\s+(?:for|on)\s+(?:approval|answers?|review|decision)|pending\s+(?:approval|decision|review)|status\s*:\s*(?:pending|blocked|waiting|awaiting\s+approval))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StalePrBodyClaimRegex();

    private readonly IEventRepository _events;
    private readonly IElsaWorkflowService _elsa;
    private readonly IDocumentInstanceRepository _documents;
    private readonly IPlatformResolver _platforms;
    private readonly IRepoAccessEvaluator? _repoAccess;
    private readonly ITaskAudienceResolver? _audience;
    private readonly TaskInboxProjection? _taskInbox;
    private readonly ChatHistoryProjection? _chatHistory;
    private readonly ITrackerService? _tracker;
    private readonly IDecisionBoardReader? _decisionBoard;
    private readonly ILogger<LiveStatusAnswerSourceGatherer> _logger;
    private readonly string _linkBase;

    public LiveStatusAnswerSourceGatherer(
        IEventRepository events,
        IElsaWorkflowService elsa,
        IDocumentInstanceRepository documents,
        IPlatformResolver platforms,
        ILogger<LiveStatusAnswerSourceGatherer> logger,
        IRepoAccessEvaluator? repoAccess = null,
        ITaskAudienceResolver? audience = null,
        TaskInboxProjection? taskInbox = null,
        ChatHistoryProjection? chatHistory = null,
        ITrackerService? tracker = null,
        IDecisionBoardReader? decisionBoard = null,
        IConfiguration? configuration = null)
    {
        _linkBase = (configuration?["Tamma:PublicApiUrl"]
                     ?? configuration?["Tamma:ControlPlaneUrl"]
                     ?? DefaultPublicApiUrl).TrimEnd('/');
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _elsa = elsa ?? throw new ArgumentNullException(nameof(elsa));
        _documents = documents ?? throw new ArgumentNullException(nameof(documents));
        _platforms = platforms ?? throw new ArgumentNullException(nameof(platforms));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _repoAccess = repoAccess;
        _audience = audience;
        _taskInbox = taskInbox;
        _chatHistory = chatHistory;
        _tracker = tracker;
        _decisionBoard = decisionBoard;
    }

    public async Task<(IReadOnlyList<StatusSourceRecord> Sources, IReadOnlyList<StatusSourceKind> CheckedKinds)> GatherAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        IReadOnlyCollection<StatusSourceKind>? additionalSources,
        int attempt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(classification);

        var targetSet = new HashSet<StatusSourceKind>(classification.TargetSources);
        if (additionalSources is not null)
        {
            foreach (var extra in additionalSources)
                targetSet.Add(extra);
        }

        // On retry loops (attempt > 1), broaden to all 7 live sources so missing claims can be grounded.
        if (attempt > 1)
        {
            targetSet.Add(StatusSourceKind.EventStore);
            targetSet.Add(StatusSourceKind.DecisionBoard);
            targetSet.Add(StatusSourceKind.WorkflowRun);
            targetSet.Add(StatusSourceKind.ThreadHistory);
            targetSet.Add(StatusSourceKind.PullRequest);
            targetSet.Add(StatusSourceKind.TrackerIssue);
            targetSet.Add(StatusSourceKind.ApprovalHistory);
        }

        var sources = new List<StatusSourceRecord>();
        var checkedKinds = new List<StatusSourceKind>();

        if (targetSet.Contains(StatusSourceKind.EventStore))
        {
            StatusAnswerPolicy.EnsureActionAllowed("event_store.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherEventStoreAsync(runId, request, classification, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.EventStore);
        }

        if (targetSet.Contains(StatusSourceKind.DecisionBoard))
        {
            StatusAnswerPolicy.EnsureActionAllowed("decision_board.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherDecisionBoardAsync(runId, request, classification, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.DecisionBoard);
        }

        if (targetSet.Contains(StatusSourceKind.WorkflowRun))
        {
            StatusAnswerPolicy.EnsureActionAllowed("workflow.inspect", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherWorkflowRunsAsync(runId, request, classification, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.WorkflowRun);
        }

        if (targetSet.Contains(StatusSourceKind.ThreadHistory))
        {
            StatusAnswerPolicy.EnsureActionAllowed("thread.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherThreadHistoryAsync(runId, request, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.ThreadHistory);
        }

        if (targetSet.Contains(StatusSourceKind.PullRequest))
        {
            StatusAnswerPolicy.EnsureActionAllowed("forge.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherPullRequestsAsync(runId, request, classification, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.PullRequest);
        }

        if (targetSet.Contains(StatusSourceKind.TrackerIssue))
        {
            StatusAnswerPolicy.EnsureActionAllowed("tracker.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherTrackerIssuesAsync(runId, request, classification, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.TrackerIssue);
        }

        if (targetSet.Contains(StatusSourceKind.ApprovalHistory))
        {
            StatusAnswerPolicy.EnsureActionAllowed("approval.read", "gather");
            // Only a source that was actually read counts as checked ("not found in X" must be true).
            if (await GatherApprovalsAsync(runId, request, sources, ct).ConfigureAwait(false))
                checkedKinds.Add(StatusSourceKind.ApprovalHistory);
        }

        return (sources, checkedKinds);
    }

    private async Task<bool> GatherEventStoreAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        var prefixes = new[] { "DECISION.", "LAWH.", "APPROVAL.", "ESCALATION.", "DOCUMENT.", "AGENT_RUN.", "WORKFLOW.", "ORCHESTRATOR." };
        foreach (var prefix in prefixes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (rows, _) = await _events.QueryEventsAsync(
                    request.TenantId,
                    type: prefix,
                    typeIsPrefix: true,
                    correlationId: classification.WorkflowInstanceId,
                    actor: null,
                    from: null,
                    to: null,
                    cursor: null,
                    limit: DefaultEventLimit,
                    includeTotal: false).ConfigureAwait(false);

                foreach (var evt in rows ?? Array.Empty<DomainEvent>())
                {
                    if (!await CanUserReadEventAsync(request, evt, ct).ConfigureAwait(false))
                        continue;

                    var tags = ChatHistoryProjection.ParseObject(evt.Tags);
                    var data = ChatHistoryProjection.ParseObject(evt.Data);
                    var repo = ChatHistoryProjection.TryGetString(tags, "repository")
                        ?? ChatHistoryProjection.TryGetString(tags, "repo")
                        ?? ChatHistoryProjection.TryGetString(data, "repository")
                        ?? ChatHistoryProjection.TryGetString(data, "repo");
                    var issueId = ChatHistoryProjection.TryGetString(tags, "issueId")
                        ?? ChatHistoryProjection.TryGetString(data, "issueId");
                    if (!MatchesSubject(classification, repo, issueId))
                        continue;

                    var subjectKey = BuildEventSubjectKey(evt, tags, data, repo, issueId);

                    var kind = evt.Type.StartsWith("DECISION.", StringComparison.OrdinalIgnoreCase)
                               || evt.Type.StartsWith("LAWH.", StringComparison.OrdinalIgnoreCase)
                        ? StatusSourceKind.DecisionBoard
                        : evt.Type.StartsWith("APPROVAL.", StringComparison.OrdinalIgnoreCase)
                            ? StatusSourceKind.ApprovalHistory
                            : StatusSourceKind.EventStore;

                    var state = InferEventState(evt.Type, data);
                    var waitingOn = InferWaitingOn(evt.Type, data);
                    var summary = BuildEventSummary(evt.Type, data);
                    var link = EventLink(evt);

                    sink.Add(new StatusSourceRecord(
                        SourceId: $"event:{evt.Id:D}",
                        Kind: kind,
                        Title: $"{evt.Type} ({subjectKey})",
                        Link: link,
                        SubjectKey: subjectKey,
                        State: state,
                        Summary: summary,
                        ObservedAt: ToUtc(evt.CreatedAt),
                        ReadInRunId: runId,
                        SequenceNumber: evt.SequenceNumber > 0 ? evt.SequenceNumber : null,
                        WaitingOn: waitingOn,
                        Repository: repo,
                        IssueId: issueId));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                _logger.LogWarning(ex, "status-answer gather: event store query failed for prefix {Prefix}", prefix);
            }
        }
        return ok;
    }

    private async Task<bool> GatherDecisionBoardAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        var readAny = false;
        if (_decisionBoard is not null)
        {
            readAny = true;
            try
            {
                var liveDecisions = await _decisionBoard.ReadLiveDecisionsAsync(
                    runId, request.TenantId, request.ActingUserId, classification, ct).ConfigureAwait(false);
                sink.AddRange(liveDecisions.Where(d => d.ReadInRunId == runId));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                _logger.LogWarning(ex, "status-answer gather: decision board read failed for tenant {TenantId}", request.TenantId);
            }
        }

        if (!string.IsNullOrWhiteSpace(classification.IssueId))
        {
            readAny = true;
            try
            {
                var docs = await _documents.ListByIssueAsync(
                    request.TenantId, classification.IssueId, audience: null, ct).ConfigureAwait(false);

                foreach (var doc in docs ?? Array.Empty<DocumentInstance>())
                {
                    if (_audience is not null)
                    {
                        var taskRef = new TaskRef(request.TenantId, null, classification.Repository, doc.IssueId, DocumentId: doc.Id);
                        if (!await _audience.CanSeeAsync(request.ActingUserId, taskRef).ConfigureAwait(false))
                            continue;
                    }

                    var mappedState = doc.Status?.Trim().ToLowerInvariant() switch
                    {
                        "accepted" => "decided",
                        "rejected" => "rejected",
                        "escalated" => "escalated",
                        "in_review" => "awaiting_review",
                        _ => doc.Status ?? "draft",
                    };

                    sink.Add(new StatusSourceRecord(
                        SourceId: $"document:{doc.Id:D}",
                        Kind: StatusSourceKind.DecisionBoard,
                        Title: $"Document {doc.DocumentType} rev {doc.Revision} ({doc.IssueId})",
                        Link: $"{_linkBase}/api/documents/{doc.Id:D}",
                        SubjectKey: $"document:{doc.IssueId}:{doc.DocumentType}",
                        State: mappedState,
                        Summary: $"Status={doc.Status} (produced by {doc.ProducedByRole}/{doc.ProducedByAction})",
                        ObservedAt: ToUtc(doc.UpdatedAt != default ? doc.UpdatedAt : doc.CreatedAt),
                        ReadInRunId: runId,
                        WaitingOn: mappedState == "awaiting_review" ? "reviewer" : null,
                        Repository: classification.Repository,
                        IssueId: doc.IssueId));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                _logger.LogWarning(ex, "status-answer gather: document lineage read failed for issue {IssueId}", classification.IssueId);
            }
        }
        return ok && readAny;
    }

    private async Task<bool> GatherWorkflowRunsAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        var workflowIds = new HashSet<string>(StringComparer.Ordinal);
        // A workflow id named in the question is read only when this tenant's own events carry it:
        // Elsa's instance read is not tenant-scoped, so an id from another tenant is never inspected.
        if (!string.IsNullOrWhiteSpace(classification.WorkflowInstanceId)
            && await TenantOwnsWorkflowAsync(request.TenantId, classification.WorkflowInstanceId!).ConfigureAwait(false))
        {
            workflowIds.Add(classification.WorkflowInstanceId!);
        }

        try
        {
            var (dispatched, _) = await _events.QueryEventsAsync(
                request.TenantId,
                type: OrchestratorEvents.WorkflowDispatched,
                typeIsPrefix: false,
                correlationId: null,
                actor: null,
                from: null,
                to: null,
                cursor: null,
                limit: 15,
                includeTotal: false).ConfigureAwait(false);

            foreach (var evt in dispatched ?? Array.Empty<DomainEvent>())
            {
                if (!await CanUserReadEventAsync(request, evt, ct).ConfigureAwait(false))
                    continue;
                var data = ChatHistoryProjection.ParseObject(evt.Data);
                var tags = ChatHistoryProjection.ParseObject(evt.Tags);
                var wfId = ChatHistoryProjection.TryGetString(data, "workflowInstanceId")
                    ?? ChatHistoryProjection.TryGetString(tags, "workflowInstanceId");
                if (!string.IsNullOrWhiteSpace(wfId))
                    workflowIds.Add(wfId!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: failed to enumerate dispatched workflows");
        }

        foreach (var wfId in workflowIds.Take(10))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var status = await _elsa.GetWorkflowStatusAsync(wfId).ConfigureAwait(false);
                if (status is null) continue;

                var state = string.IsNullOrWhiteSpace(status.Status) ? "unknown" : status.Status.Trim().ToLowerInvariant();
                var waitingOn = state is "suspended" or "waiting" or "paused" ? "pending bookmark/gate" : null;
                var summary = string.IsNullOrWhiteSpace(status.CurrentActivity)
                    ? $"Workflow {status.WorkflowName} status={status.Status}"
                    : $"Workflow {status.WorkflowName} status={status.Status}, activity={status.CurrentActivity}";

                sink.Add(new StatusSourceRecord(
                    SourceId: $"workflow:{wfId}",
                    Kind: StatusSourceKind.WorkflowRun,
                    Title: string.IsNullOrWhiteSpace(status.WorkflowName) ? $"Workflow {wfId}" : $"{status.WorkflowName} ({wfId})",
                    Link: $"{_linkBase}/api/workflows/instances/{Uri.EscapeDataString(wfId)}",
                    SubjectKey: $"workflow:{wfId}",
                    State: state,
                    Summary: summary,
                    ObservedAt: status.CompletedAt is { } c ? ToUtc(c) : status.StartedAt is { } s ? ToUtc(s) : DateTimeOffset.UtcNow,
                    ReadInRunId: runId,
                    WaitingOn: waitingOn));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                _logger.LogWarning(ex, "status-answer gather: Elsa status lookup failed for workflow {WorkflowId}", wfId);
            }
        }

        // Also check open AGENT_RUN.QUESTION.ASKED waits for this user.
        try
        {
            var asked = await _events.QueryAsync(request.TenantId, AgentQuestionEventTypes.Asked, null, 20).ConfigureAwait(false);
            foreach (var evt in asked ?? new List<DomainEvent>())
            {
                if (!await CanUserReadEventAsync(request, evt, ct).ConfigureAwait(false))
                    continue;
                var tags = ChatHistoryProjection.ParseObject(evt.Tags);
                var data = ChatHistoryProjection.ParseObject(evt.Data);
                var session = ChatHistoryProjection.TryGetString(tags, "correlationId") ?? evt.Id.ToString("D");
                var repo = ChatHistoryProjection.TryGetString(tags, "repository");
                var question = ChatHistoryProjection.TryGetString(data, "question") ?? "agent question waiting for answer";

                sink.Add(new StatusSourceRecord(
                    SourceId: $"agent-question:{evt.Id:D}",
                    Kind: StatusSourceKind.WorkflowRun,
                    Title: $"Agent run wait ({session})",
                    Link: EventLink(evt),
                    SubjectKey: $"agent-run:{session}",
                    State: "waiting",
                    Summary: question,
                    ObservedAt: ToUtc(evt.CreatedAt),
                    ReadInRunId: runId,
                    SequenceNumber: evt.SequenceNumber > 0 ? evt.SequenceNumber : null,
                    WaitingOn: "admin/owner",
                    Repository: repo));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: agent question scan failed");
        }
        return ok;
    }

    private async Task<bool> GatherThreadHistoryAsync(
        Guid runId,
        StatusAnswerRequest request,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        if (_chatHistory is null || request.ActingUserId == Guid.Empty)
            return false;

        try
        {
            var conversations = await _chatHistory.ListConversationsAsync(
                request.TenantId, request.ActingUserId, limit: 10, ct).ConfigureAwait(false);

            foreach (var conv in conversations)
            {
                sink.Add(new StatusSourceRecord(
                    SourceId: $"thread:{conv.ConversationId:D}",
                    Kind: StatusSourceKind.ThreadHistory,
                    Title: $"Chat thread {conv.ConversationId:D}",
                    Link: $"{_linkBase}/api/chat/conversations/{conv.ConversationId:D}",
                    SubjectKey: $"thread:{conv.ConversationId:D}",
                    State: "active",
                    Summary: $"{conv.MessageCount} messages; latest: {conv.LastSnippet}",
                    ObservedAt: conv.LastActivityAt,
                    ReadInRunId: runId));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: thread history read failed");
        }
        return ok;
    }

    private async Task<bool> GatherPullRequestsAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        var repoFullName = classification.Repository ?? request.Repository;
        if (string.IsNullOrWhiteSpace(repoFullName))
            return false;

        var parts = repoFullName.Trim().Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            return false;

        if (_repoAccess is not null && request.ActingUserId != Guid.Empty)
        {
            try
            {
                var level = await _repoAccess.GetEffectiveAccessLevelAsync(
                    request.ActingUserId, request.TenantId, null, repoFullName, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(level))
                    return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "status-answer gather: access check failed for {Repo}", repoFullName);
                return false;
            }
        }

        IGitPlatformDriver? driver;
        try
        {
            driver = await _platforms.ResolveForTenantAsync(request.TenantId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: platform resolve failed for tenant {TenantId}", request.TenantId);
            return false;
        }
        if (driver is null)
            return false;

        var owner = parts[0].Trim();
        var repo = parts[1].Trim();
        var prsToInspect = new List<PullRequest>();

        try
        {
            if (classification.PullRequestNumber is { } prNum && prNum > 0)
            {
                var prRes = await driver.Client.GetPullRequestAsync(
                    owner, repo, prNum.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                if (prRes is PlatformResult<PullRequest>.Ok(var pr))
                    prsToInspect.Add(pr);
                else
                    return false;
            }
            else
            {
                var baseBranch = await driver.Client.GetRepoAsync(owner, repo, ct).ConfigureAwait(false) is PlatformResult<Repo>.Ok(var repoInfo)
                    && !string.IsNullOrWhiteSpace(repoInfo.DefaultBranch)
                    ? repoInfo.DefaultBranch
                    : "main";
                var listRes = await driver.Client.ListOpenPullRequestsAsync(owner, repo, baseBranch, ct).ConfigureAwait(false);
                if (listRes is PlatformResult<IReadOnlyList<PullRequest>>.Ok(var openPrs))
                    prsToInspect.AddRange(openPrs.Take(10));
                else
                    return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: PR read failed for {Repo}", repoFullName);
            return false;
        }

        foreach (var pr in prsToInspect)
        {
            int.TryParse(pr.Number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedNum);
            var subjectKey = $"pr:{repoFullName}#{pr.Number}";
            var prState = pr.State switch
            {
                PullRequestState.Merged => "merged",
                PullRequestState.Closed => "closed",
                _ => pr.IsDraft ? "draft" : "open",
            };
            var prLink = !string.IsNullOrWhiteSpace(pr.HtmlUrl)
                ? pr.HtmlUrl
                : $"https://github.com/{repoFullName}/pull/{pr.Number}";

            sink.Add(new StatusSourceRecord(
                SourceId: $"pr:{repoFullName}#{pr.Number}",
                Kind: StatusSourceKind.PullRequest,
                Title: $"PR #{pr.Number}: {pr.Title}",
                Link: prLink,
                SubjectKey: subjectKey,
                State: prState,
                Summary: $"State={prState}, draft={pr.IsDraft}, mergeable={pr.MergeableState ?? "unknown"}",
                ObservedAt: pr.UpdatedAt != default ? pr.UpdatedAt : pr.CreatedAt,
                ReadInRunId: runId,
                WaitingOn: prState == "open" ? "reviewer" : null,
                Repository: repoFullName,
                PullRequestNumber: parsedNum > 0 ? parsedNum : null));

            // If the PR body contains status claims (e.g., "awaiting approval"), capture it as a
            // non-authoritative DocOrPrBody artifact so reconcile can compare it against live decisions!
            if (!string.IsNullOrWhiteSpace(pr.Body))
            {
                var bodyMatch = StalePrBodyClaimRegex().Match(pr.Body);
                if (bodyMatch.Success)
                {
                    sink.Add(new StatusSourceRecord(
                        SourceId: $"pr-body:{repoFullName}#{pr.Number}",
                        Kind: StatusSourceKind.DocOrPrBody,
                        Title: $"PR #{pr.Number} body ({repoFullName})",
                        Link: prLink,
                        SubjectKey: subjectKey,
                        State: "awaiting_approval",
                        Summary: bodyMatch.Value,
                        ObservedAt: pr.CreatedAt,
                        ReadInRunId: runId,
                        Repository: repoFullName,
                        PullRequestNumber: parsedNum > 0 ? parsedNum : null,
                        ArtifactKind: "pr-body"));
                }
            }
        }
        return ok;
    }

    private async Task<bool> GatherTrackerIssuesAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        if (_tracker is null)
            return false;

        try
        {
            // Only a tracker key (e.g. ABC-12) is looked up; anything else means no tracker read happened.
            ok = !string.IsNullOrWhiteSpace(classification.IssueId)
                 && !classification.IssueId.Contains('#', StringComparison.Ordinal);
            if (ok)
            {
                var item = await _tracker.GetWorkItemByKeyAsync(classification.IssueId).ConfigureAwait(false);
                if (item is not null)
                {
                    sink.Add(new StatusSourceRecord(
                        SourceId: $"tracker:{item.Key}",
                        Kind: StatusSourceKind.TrackerIssue,
                        Title: $"{item.Key}: {item.Title}",
                        Link: $"{_linkBase}/api/work-items/{item.Id:D}",
                        SubjectKey: $"issue:{item.Key}",
                        State: item.Status,
                        Summary: $"Kind={item.Kind}, status={item.Status}, priority={item.Priority ?? "unset"}",
                        ObservedAt: DateTimeOffset.UtcNow,
                        ReadInRunId: runId,
                        IssueId: item.Key));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: tracker lookup failed for {IssueId}", classification.IssueId);
        }
        return ok;
    }

    private async Task<bool> GatherApprovalsAsync(
        Guid runId,
        StatusAnswerRequest request,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        var ok = true;
        if (_taskInbox is null || request.ActingUserId == Guid.Empty)
            return false;

        try
        {
            var items = await _taskInbox.ListForUserAsync(
                request.TenantId, request.ActingUserId, includeCompleted: true, ct).ConfigureAwait(false);

            foreach (var task in items.Take(20))
            {
                var subjectKey = !string.IsNullOrWhiteSpace(task.IssueId)
                    ? $"approval:{task.IssueId}"
                    : $"approval:{task.SessionId:D}";
                var state = string.Equals(task.Status, "completed", StringComparison.OrdinalIgnoreCase)
                    ? "decided"
                    : "awaiting_approval";
                var link = !string.IsNullOrWhiteSpace(task.LineageUrl)
                    ? Absolute(task.LineageUrl!)
                    : $"{_linkBase}/api/tasks/{task.SessionId:D}";

                sink.Add(new StatusSourceRecord(
                    SourceId: $"approval:{task.SessionId:D}",
                    Kind: StatusSourceKind.ApprovalHistory,
                    Title: $"Approval task ({task.DocumentType ?? task.TaskType}, {task.IssueId ?? task.SessionId.ToString("D")})",
                    Link: link,
                    SubjectKey: subjectKey,
                    State: state,
                    Summary: $"Status={task.Status}, assignedRole={task.AssignedRole}",
                    ObservedAt: task.AssignedAt,
                    ReadInRunId: runId,
                    WaitingOn: state == "awaiting_approval" ? task.AssignedRole : null,
                    Repository: task.RepoKey,
                    IssueId: task.IssueId));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: approval inbox projection failed");
        }
        return ok;
    }

    /// <summary>A full link that returns this event: the tenant-scoped event query narrowed to its
    /// type and exact time.</summary>
    private string EventLink(DomainEvent evt)
    {
        var at = Uri.EscapeDataString(ToUtc(evt.CreatedAt).ToString("O", CultureInfo.InvariantCulture));
        return $"{_linkBase}/api/engine/events/query?type={Uri.EscapeDataString(evt.Type)}&from={at}&to={at}";
    }

    /// <summary>When the question names a repository or issue, an event about a different one is
    /// not about this question. Events that do not say are kept.</summary>
    private static bool MatchesSubject(StatusClassification classification, string? repo, string? issueId)
    {
        if (!string.IsNullOrWhiteSpace(classification.Repository) && !string.IsNullOrWhiteSpace(repo)
            && !string.Equals(classification.Repository, repo, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(classification.IssueId) && !string.IsNullOrWhiteSpace(issueId)
            && !classification.IssueId.EndsWith(issueId.TrimStart('#'), StringComparison.OrdinalIgnoreCase)
            && !issueId.EndsWith(classification.IssueId.TrimStart('#'), StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private string Absolute(string link) =>
        link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? link
            : $"{_linkBase}/{link.TrimStart('/')}";

    private async Task<bool> TenantOwnsWorkflowAsync(Guid tenantId, string workflowInstanceId)
    {
        try
        {
            var (rows, _) = await _events.QueryEventsAsync(
                tenantId,
                type: null,
                typeIsPrefix: false,
                correlationId: workflowInstanceId,
                actor: null,
                from: null,
                to: null,
                cursor: null,
                limit: 1,
                includeTotal: false).ConfigureAwait(false);
            return rows is { Count: > 0 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: tenant ownership check failed for workflow {WorkflowId}", workflowInstanceId);
            return false;
        }
    }

    private async Task<bool> CanUserReadEventAsync(StatusAnswerRequest request, DomainEvent evt, CancellationToken ct)
    {
        if (request.ActingUserId == Guid.Empty)
            return true;

        var tags = ChatHistoryProjection.ParseObject(evt.Tags);
        var data = ChatHistoryProjection.ParseObject(evt.Data);
        var repo = ChatHistoryProjection.TryGetString(tags, "repository")
            ?? ChatHistoryProjection.TryGetString(tags, "repo")
            ?? ChatHistoryProjection.TryGetString(data, "repository")
            ?? ChatHistoryProjection.TryGetString(data, "repo");

        // An event that belongs to one person (a chat turn, an orchestrator reply) is theirs alone:
        // another member never sees it, whatever repository it names (39-17).
        var ownerTag = ChatHistoryProjection.TryGetString(tags, "userId")
            ?? ChatHistoryProjection.TryGetString(tags, "actingUserId")
            ?? ChatHistoryProjection.TryGetString(data, "initiatedBy");
        if (!string.IsNullOrWhiteSpace(ownerTag))
            return Guid.TryParse(ownerTag, out var owner) && owner == request.ActingUserId;

        // Otherwise the event must name a repository the person can read; with neither, deny.
        if (string.IsNullOrWhiteSpace(repo) || _repoAccess is null)
            return false;

        try
        {
            var level = await _repoAccess.GetEffectiveAccessLevelAsync(
                request.ActingUserId, request.TenantId, null, repo!, ct).ConfigureAwait(false);
            return !string.IsNullOrEmpty(level);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: access check failed for {Repo}; event skipped", repo);
            return false;
        }
    }

    private static string BuildEventSubjectKey(
        DomainEvent evt,
        Dictionary<string, JsonElement> tags,
        Dictionary<string, JsonElement> data,
        string? repo,
        string? issueId)
    {
        var decisionKey = ChatHistoryProjection.TryGetString(tags, "decisionKey")
            ?? ChatHistoryProjection.TryGetString(data, "decisionKey")
            ?? ChatHistoryProjection.TryGetString(tags, "subjectKey")
            ?? ChatHistoryProjection.TryGetString(data, "subjectKey");
        if (!string.IsNullOrWhiteSpace(decisionKey))
            return decisionKey!;

        var prNumber = ChatHistoryProjection.TryGetString(tags, "prNumber")
            ?? ChatHistoryProjection.TryGetString(data, "prNumber");
        if (!string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(prNumber))
            return $"pr:{repo}#{prNumber}";

        if (!string.IsNullOrWhiteSpace(issueId))
            return $"issue:{issueId}";

        var wfId = ChatHistoryProjection.TryGetString(tags, "workflowInstanceId")
            ?? ChatHistoryProjection.TryGetString(data, "workflowInstanceId");
        if (!string.IsNullOrWhiteSpace(wfId))
            return $"workflow:{wfId}";

        return $"event:{evt.Id:D}";
    }

    private static string InferEventState(string eventType, Dictionary<string, JsonElement> data)
    {
        var explicitStatus = ChatHistoryProjection.TryGetString(data, "status")
            ?? ChatHistoryProjection.TryGetString(data, "state")
            ?? ChatHistoryProjection.TryGetString(data, "decisionKind")
            ?? ChatHistoryProjection.TryGetString(data, "outcome");
        if (!string.IsNullOrWhiteSpace(explicitStatus))
            return explicitStatus!.Trim().ToLowerInvariant();

        var upper = eventType.ToUpperInvariant();
        if (upper.Contains("DECIDED") || upper.Contains("PROVIDED") || upper.Contains("ACCEPTED") || upper.Contains("APPROVED"))
            return "decided";
        if (upper.Contains("COMPLETED") || upper.Contains("RESOLVED") || upper.Contains("MERGED"))
            return "completed";
        if (upper.Contains("STOPPED") || upper.Contains("CANCELLED") || upper.Contains("FAILED") || upper.Contains("FAULTED"))
            return "stopped";
        if (upper.Contains("REQUESTED") || upper.Contains("ASKED") || upper.Contains("ESCALATED") || upper.Contains("HUMAN_REQUIRED"))
            return "waiting";
        return "active";
    }

    private static string? InferWaitingOn(string eventType, Dictionary<string, JsonElement> data)
    {
        var assignedRole = ChatHistoryProjection.TryGetString(data, "assignedRole")
            ?? ChatHistoryProjection.TryGetString(data, "roleWire")
            ?? ChatHistoryProjection.TryGetString(data, "waitingOn");
        if (!string.IsNullOrWhiteSpace(assignedRole))
            return assignedRole;

        var upper = eventType.ToUpperInvariant();
        if (upper.Contains("HUMAN_REQUIRED") || upper.Contains("REQUESTED") || upper.Contains("ASKED") || upper.Contains("ESCALATED"))
            return "person";
        return null;
    }

    private static string BuildEventSummary(string eventType, Dictionary<string, JsonElement> data)
    {
        var summary = ChatHistoryProjection.TryGetString(data, "comment")
            ?? ChatHistoryProjection.TryGetString(data, "deciderComment")
            ?? ChatHistoryProjection.TryGetString(data, "reason")
            ?? ChatHistoryProjection.TryGetString(data, "detail")
            ?? ChatHistoryProjection.TryGetString(data, "reasoningSummary")
            ?? ChatHistoryProjection.TryGetString(data, "summary")
            ?? ChatHistoryProjection.TryGetString(data, "note");
        return string.IsNullOrWhiteSpace(summary) ? eventType : summary!;
    }

    private static DateTimeOffset ToUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(dt, TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero);
}
