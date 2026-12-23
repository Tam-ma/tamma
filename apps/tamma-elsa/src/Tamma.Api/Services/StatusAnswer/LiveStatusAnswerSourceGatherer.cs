using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Tasks;
using Tamma.Api.Services.Tracker;
using Tamma.Core.Redaction;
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
    [GeneratedRegex(
        @"\b(awaiting\s+approval|waiting\s+(?:for|on)\s+(?:approval|answers?|review|decision)|pending\s+(?:approval|decision|review)|status\s*:\s*(?:pending|blocked|waiting|awaiting\s+approval))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex StalePrBodyClaimRegex();

    private readonly IEventRepository _events;
    private readonly IElsaWorkflowService _elsa;
    private readonly IDocumentInstanceRepository _documents;
    private readonly IPlatformResolver _platforms;
    private readonly IRepoAccessEvaluator? _repoAccess;
    private readonly ITaskAudienceResolver? _audience;
    private readonly DocumentAccess? _documentAccess;
    private readonly EventAccess? _eventAccess;
    private readonly TaskInboxProjection? _taskInbox;
    private readonly ChatHistoryProjection? _chatHistory;
    private readonly ITrackerService? _tracker;
    private readonly IDecisionBoardReader? _decisionBoard;
    private readonly ILogger<LiveStatusAnswerSourceGatherer> _logger;
    private readonly string _dashboardBase;

    // Per gather: the text each event-made record came from (to match the question's subject), and
    // the person's access per repository (one check each). This service is scoped to one request.
    private readonly Dictionary<string, string> _recordText = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _readableRepos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _answerableRepos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _agentRunWorkflows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _runIssues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _decisionReasons = new(StringComparer.Ordinal);
    private readonly IChannelOutboxRepository? _outbox;
    // The engine may ask without a person: nobody's access is checked then, so no reason is given.
    private bool _forAPerson;
    private bool _arabic;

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
        IConfiguration? configuration = null,
        IChannelOutboxRepository? outbox = null)
    {
        _outbox = outbox;
        _dashboardBase = configuration is null ? DashboardUrls.DefaultCustomerUrl : DashboardUrls.CustomerBase(configuration);
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _elsa = elsa ?? throw new ArgumentNullException(nameof(elsa));
        _documents = documents ?? throw new ArgumentNullException(nameof(documents));
        _platforms = platforms ?? throw new ArgumentNullException(nameof(platforms));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _repoAccess = repoAccess;
        _audience = audience;
        _documentAccess = audience is null ? null : new DocumentAccess(audience, _events);
        _eventAccess = repoAccess is null ? null : new EventAccess(repoAccess, _events);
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
        _recordText.Clear();
        _readableRepos.Clear();
        _answerableRepos.Clear();
        _agentRunWorkflows.Clear();
        _runIssues.Clear();
        _decisionReasons.Clear();
        _arabic = classification.Arabic;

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

        await DropWaitsOfEndedRunsAsync(runId, sources, ct).ConfigureAwait(false);

        // Only what the question is about: "is D15 done?" never lists the rest of the workspace.
        return (StatusSubjectMatcher.Filter(sources, classification, r => _recordText.GetValueOrDefault(r.SourceId)), checkedKinds);
    }

    private async Task<bool> GatherEventStoreAsync(
        Guid runId,
        StatusAnswerRequest request,
        StatusClassification classification,
        List<StatusSourceRecord> sink,
        CancellationToken ct)
    {
        try
        {
            // One read of the newest events, whatever their kind, without chat and the like.
            var rows = (await _events.QueryRecentExcludingTypePrefixesAsync(
                request.TenantId, StatusAnswerPolicy.SkippedEventPrefixes, StatusAnswerPolicy.EventRows).ConfigureAwait(false)
                ?? Array.Empty<DomainEvent>()).ToList();

            // What the question names is read by name too, so it is found however old it is.
            if (classification.WorkflowInstanceId is { Length: > 0 } workflowId)
            {
                var (byRun, _) = await _events.QueryEventsAsync(
                    request.TenantId, type: null, typeIsPrefix: false, correlationId: workflowId, actor: null, from: null,
                    to: null, cursor: null, limit: StatusAnswerPolicy.TargetedEventRows, includeTotal: false).ConfigureAwait(false);
                rows.AddRange(byRun ?? Array.Empty<DomainEvent>());
            }
            var number = classification.PullRequestNumber
                ?? (classification.IssueId is { } issue ? StatusSubjectMatcher.NumberOf(issue) : null);
            if (number is { } n)
                rows.AddRange(await _events.QueryAsync(request.TenantId, null, n, StatusAnswerPolicy.TargetedEventRows).ConfigureAwait(false)
                    ?? new List<DomainEvent>());

            await AddEventsAsync(runId, request, rows, sink, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: event store query failed");
            return false;
        }
    }

    /// <summary>The events the person may read, as records. Each event once.</summary>
    private async Task AddEventsAsync(
        Guid runId, StatusAnswerRequest request, IReadOnlyCollection<DomainEvent> rows, List<StatusSourceRecord> sink, CancellationToken ct)
    {
        // The saved reasons of the Orchestrator's decisions among them. A person sees one only with its event.
        _forAPerson = request.ActingUserId != Guid.Empty;
        var decisions = rows.Select(r => DecisionOf(ChatHistoryProjection.ParseObject(r.Data))).OfType<string>()
            .Distinct().Where(d => !_decisionReasons.ContainsKey(d)).ToArray();
        if (_forAPerson && _outbox is not null && decisions.Length > 0)
            foreach (var (decision, reason) in await _outbox.GetDecisionReasonsAsync(request.TenantId, decisions, ct).ConfigureAwait(false))
                _decisionReasons[decision] = reason;

        foreach (var evt in rows)
        {
            ct.ThrowIfCancellationRequested();
            var sourceId = $"event:{evt.Id:D}";
            if (_recordText.ContainsKey(sourceId)) continue;
            if (StatusAnswerPolicy.SkippedEventPrefixes.Any(p => evt.Type.StartsWith(p, StringComparison.Ordinal))) continue;

            var tags = ChatHistoryProjection.ParseObject(evt.Tags);
            var data = ChatHistoryProjection.ParseObject(evt.Data);
            if (IsChatReply(evt, tags, data)) continue;
            if (!await CanUserReadEventAsync(request, tags, data, ct).ConfigureAwait(false)) continue;

            var repo = RepositoryOf(tags, data);
            if ((evt.Type.StartsWith("AGENT_RUN.QUESTION.", StringComparison.Ordinal) || evt.Type.StartsWith("AGENT_RUN.MISSING_TOOL.", StringComparison.Ordinal))
                && !await MayAnswerQuestionsAsync(request, repo).ConfigureAwait(false)) continue;
            if (evt.Type.StartsWith("AGENT_RUN.", StringComparison.Ordinal)
                && (Str(data, "workflowInstanceId") ?? Str(tags, "workflowInstanceId")) is { } ofWorkflow)
                _agentRunWorkflows[sourceId] = ofWorkflow;
            var issueId = Str(tags, "issueId") ?? Str(data, "issueId") ?? Str(tags, "issueNumber") ?? Str(data, "issueNumber");
            var prNumber = Str(tags, "prNumber") ?? Str(data, "prNumber");
            var subjectKey = BuildEventSubjectKey(evt, tags, data, repo, issueId, prNumber);
            var kind = evt.Type.StartsWith("DECISION.", StringComparison.OrdinalIgnoreCase)
                       || evt.Type.StartsWith("LAWH.", StringComparison.OrdinalIgnoreCase)
                ? StatusSourceKind.DecisionBoard
                : evt.Type.StartsWith("APPROVAL.", StringComparison.OrdinalIgnoreCase)
                    ? StatusSourceKind.ApprovalHistory
                    : StatusSourceKind.EventStore;
            var state = InferEventState(evt.Type, data);

            _recordText[sourceId] = $"{evt.Type} {evt.Tags} {evt.Data}";
            sink.Add(new StatusSourceRecord(
                SourceId: sourceId,
                Kind: kind,
                Title: EventTitle(Str(data, "title"), subjectKey),
                Link: SourceLink(StatusSourcePage.Event, evt.Id.ToString("D")),
                SubjectKey: subjectKey,
                State: state,
                Summary: EventText(data)?.Text ?? StatusAnswerWords.EventName(evt.Type, _arabic),
                ObservedAt: ToUtc(evt.CreatedAt),
                ChangedAt: ToUtc(evt.CreatedAt),
                ReadInRunId: runId,
                SequenceNumber: evt.SequenceNumber > 0 ? evt.SequenceNumber : null,
                WaitingOn: InferWaitingOn(state, data),
                Repository: repo,
                PullRequestNumber: int.TryParse(prNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var pr) ? pr : null,
                IssueId: issueId));
        }
    }

    /// <summary>An orchestrator decision that only says how a chat message was answered.</summary>
    private static bool IsChatReply(DomainEvent evt, Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data) =>
        evt.Type.StartsWith("ORCHESTRATOR.", StringComparison.Ordinal)
        && ((Str(tags, "kind") ?? Str(data, "kind")) == "chat" || Str(data, "routing") == StatusAnswerPolicy.WorkflowDefinitionId);

    /// <summary>A text or number field.</summary>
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

    /// <summary>The id of the Orchestrator's decision an event is about, or null.</summary>
    private static string? DecisionOf(Dictionary<string, JsonElement> data) => DecisionReason.IdIn(name => Str(data, name));

    private static string? RepositoryOf(Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data) =>
        Str(tags, "repository") ?? Str(tags, "repo") ?? Str(data, "repository") ?? Str(data, "repo");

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

                var readable = _documentAccess is not null ? await _documentAccess.ReadableAsync(Viewer(request), docs).ConfigureAwait(false)
                    : Viewer(request) is null ? docs ?? [] : [];
                foreach (var doc in readable)
                    sink.Add(DocumentRecord(runId, doc, RepositoryNames.Scope(doc.Repository, doc.IssueId).First ?? classification.Repository));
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
        if (!string.IsNullOrWhiteSpace(classification.WorkflowInstanceId)
            && await CanReadWorkflowAsync(request, classification.WorkflowInstanceId!, ct).ConfigureAwait(false))
        {
            workflowIds.Add(classification.WorkflowInstanceId!);
        }

        try
        {
            foreach (var (wfId, evt) in await DispatchedRunsAsync(request, ct).ConfigureAwait(false))
            {
                workflowIds.Add(wfId);
                // What the run was started for, so "is D15 done?" finds it.
                _recordText.TryAdd($"workflow:{wfId}", $"{evt.Tags} {evt.Data}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: failed to enumerate dispatched workflows");
        }

        // Live engine reads side by side: the answer waits for the slowest, not for their sum.
        var reads = workflowIds.Take(StatusAnswerPolicy.MaxWorkflowsInspected)
            .Select(id => ReadWorkflowAsync(runId, id, ct)).ToList();
        foreach (var (record, read) in await Task.WhenAll(reads).ConfigureAwait(false))
        {
            ok &= read;
            if (record is not null) sink.Add(record);
        }

        // An agent's question, its answer and the run's later events are one subject, so a question
        // that was answered is not reported as waiting.
        try
        {
            foreach (var type in new[] { AgentQuestionEventTypes.Asked, AgentQuestionEventTypes.Answered, AgentQuestionEventTypes.Escalated })
            {
                var rows = await _events.QueryAsync(request.TenantId, type, null, StatusAnswerPolicy.TargetedEventRows).ConfigureAwait(false);
                await AddEventsAsync(runId, request, rows ?? new List<DomainEvent>(), sink, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            _logger.LogWarning(ex, "status-answer gather: agent question scan failed");
        }
        return ok;
    }

    private async Task<(StatusSourceRecord? Record, bool Read)> ReadWorkflowAsync(Guid runId, string wfId, CancellationToken ct)
    {
        try
        {
            var status = await _elsa.GetWorkflowStatusAsync(wfId).WaitAsync(ct).ConfigureAwait(false);
            if (status is null) return (null, true);

            // Elsa says Running/Suspended and Finished/Cancelled: the finer state is the true one.
            var said = status.SubStatus?.Trim().ToLowerInvariant() is "suspended" or "cancelled" or "faulted" ? status.SubStatus : status.Status;
            var state = string.IsNullOrWhiteSpace(said) ? "unknown" : said.Trim().ToLowerInvariant();
            var name = status.WorkflowName is null or "" or "unknown" ? (_arabic ? "تشغيل" : "Workflow run") : StatusAnswerWords.Name(status.WorkflowName);
            string? issue;
            lock (_runIssues) issue = _runIssues.GetValueOrDefault(wfId);
            var step = StatusAnswerWords.Name(status.CurrentActivity);
            return (new StatusSourceRecord(
                SourceId: $"workflow:{wfId}",
                Kind: StatusSourceKind.WorkflowRun,
                Title: issue is null ? name : _arabic ? $"{name}، {issue}" : $"{name} for {issue}",
                Link: SourceLink(StatusSourcePage.Run, wfId),
                SubjectKey: $"workflow:{wfId}",
                State: state,
                Summary: step.Length == 0 ? string.Empty : _arabic ? $"في خطوة «{step}»" : $"at the step \"{step}\"",
                // A run that has not ended is in this state now; one that has, since it ended.
                ObservedAt: status.CompletedAt is { } c ? ToUtc(c) : DateTimeOffset.UtcNow,
                ChangedAt: (status.CompletedAt ?? status.UpdatedAt) is { } changed ? ToUtc(changed) : null,
                ReadInRunId: runId,
                WaitingOn: state is "suspended" or "waiting" or "paused" ? StatusAnswerWords.OutsideStep : null), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: Elsa status lookup failed for workflow {WorkflowId}", wfId);
            return (null, false);
        }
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
                request.TenantId, request.ActingUserId, limit: StatusAnswerPolicy.MaxThreads, ct).ConfigureAwait(false);

            // The conversation this question is in says nothing about the work.
            foreach (var conv in conversations.Where(c => c.ConversationId != request.ConversationId))
            {
                sink.Add(new StatusSourceRecord(
                    SourceId: $"thread:{conv.ConversationId:D}",
                    Kind: StatusSourceKind.ThreadHistory,
                    Title: _arabic ? "محادثة" : "Chat",
                    Link: $"{_dashboardBase}/chat?conversation={conv.ConversationId:D}",
                    SubjectKey: $"thread:{conv.ConversationId:D}",
                    State: "active",
                    Summary: _arabic ? $"{conv.MessageCount} رسالة، آخرها: {conv.LastSnippet}" : $"{conv.MessageCount} messages, the latest: {conv.LastSnippet}",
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

        if (_repoAccess is not null && request.ActingUserId != Guid.Empty
            && !await CanReadRepositoryAsync(request, repoFullName, ct).ConfigureAwait(false))
            return false;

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
            // "Is acme/shop#12 merged?" may mean a PR: the number is looked up as one.
            var named = classification.PullRequestNumber
                ?? (classification.IssueId is { } issue ? StatusSubjectMatcher.NumberOf(issue) : null);
            if (named is { } prNum)
            {
                var prRes = await driver.Client.GetPullRequestAsync(
                    owner, repo, prNum.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                if (prRes is PlatformResult<PullRequest>.Ok(var pr))
                    prsToInspect.Add(pr);
                else
                    // Read, and there is no such PR; any other failure means it was not read.
                    return prRes is PlatformResult<PullRequest>.Failed(PlatformError.NotFound);
            }
            else
            {
                var baseBranch = await driver.Client.GetRepoAsync(owner, repo, ct).ConfigureAwait(false) is PlatformResult<Repo>.Ok(var repoInfo)
                    && !string.IsNullOrWhiteSpace(repoInfo.DefaultBranch)
                    ? repoInfo.DefaultBranch
                    : "main";
                var listRes = await driver.Client.ListOpenPullRequestsAsync(owner, repo, baseBranch, ct).ConfigureAwait(false);
                if (listRes is PlatformResult<IReadOnlyList<PullRequest>>.Ok(var openPrs))
                    prsToInspect.AddRange(openPrs.Take(StatusAnswerPolicy.MaxOpenPullRequests));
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
                Summary: prState is "open" or "draft" ? MergeWords(pr.MergeableState) : string.Empty,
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
                        Title: _arabic ? $"وصف طلب الدمج #{pr.Number}" : $"The description of PR #{pr.Number}",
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
                var item = await _tracker.GetWorkItemByKeyAsync(classification.IssueId, Viewer(request)).ConfigureAwait(false);
                if (item is not null)
                {
                    sink.Add(WorkItemRecord(runId, item));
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

            foreach (var task in items.Take(StatusAnswerPolicy.MaxApprovals))
            {
                var state = string.Equals(task.Status, "completed", StringComparison.OrdinalIgnoreCase)
                    ? "decided"
                    : "awaiting_approval";

                sink.Add(new StatusSourceRecord(
                    SourceId: $"approval:{task.SessionId:D}",
                    Kind: StatusSourceKind.ApprovalHistory,
                    Title: ApprovalTitle(task.TaskType, task.DocumentType, task.IssueId),
                    // The inbox page: a member can open it (the API path needs a token).
                    Link: $"{_dashboardBase}/tasks?session={task.SessionId:D}",
                    // Two tasks on one issue are two facts.
                    SubjectKey: $"approval:{task.SessionId:D}",
                    State: state,
                    Summary: task.OrchestratorReason is null ? string.Empty
                        : _arabic && task.OrchestratorReason == DecisionReason.NotSaved ? "لم يُحفظ سبب لهذا القرار."
                        : task.OrchestratorReason,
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

    /// <summary>The dashboard page of one source. A member can open it: it reads the source again
    /// through <see cref="ReadSourceAsync"/>, with the checks made here.</summary>
    private string SourceLink(string kind, string id) => $"{_dashboardBase}/sources/{kind}/{Uri.EscapeDataString(id)}";

    /// <inheritdoc />
    public async Task<StatusSourceDetails?> ReadSourceAsync(
        Guid tenantId, Guid actingUserId, string kind, string id, CancellationToken ct = default)
    {
        // The engine may gather without a person. A page is always opened by one.
        if (tenantId == Guid.Empty || actingUserId == Guid.Empty || string.IsNullOrWhiteSpace(id)) return null;
        _recordText.Clear();
        _readableRepos.Clear();
        _answerableRepos.Clear();
        _agentRunWorkflows.Clear();
        _runIssues.Clear();
        _decisionReasons.Clear();
        _arabic = false; // The dashboard is in English.

        var request = new StatusAnswerRequest(tenantId, actingUserId, Guid.Empty, string.Empty);
        var runId = Guid.NewGuid();
        switch (kind)
        {
            case StatusSourcePage.Event when Guid.TryParse(id, out var eventId):
                if (await _events.GetByIdAsync(eventId).ConfigureAwait(false) is not { } evt || evt.TenantId != tenantId) return null;
                var events = new List<StatusSourceRecord>();
                await AddEventsAsync(runId, request, [evt], events, ct).ConfigureAwait(false);
                if (events.SingleOrDefault() is not { } record) return null;
                var data = ChatHistoryProjection.ParseObject(evt.Data);
                var workflow = Str(data, "workflowInstanceId") ?? Str(ChatHistoryProjection.ParseObject(evt.Tags), "workflowInstanceId");
                return new StatusSourceDetails(
                    record,
                    StatusSourceText.Fields(data.Where(f => EventTextFields.Contains(f.Key) && f.Key != EventText(data)?.Field)
                        .Select(f => (f.Key, f.Value))),
                    [],
                    await LinksAsync(request, record, workflow, ct).ConfigureAwait(false));

            case StatusSourcePage.Document when Guid.TryParse(id, out var documentId):
                if (await _documents.GetByIdAsync(tenantId, documentId, ct).ConfigureAwait(false) is not { } doc || doc.TenantId != tenantId) return null;
                if (_documentAccess is null || !await _documentAccess.CanReadAsync(actingUserId, doc).ConfigureAwait(false)) return null;
                var document = DocumentRecord(runId, doc, RepositoryNames.Scope(doc.Repository, doc.IssueId).First);
                return new StatusSourceDetails(
                    document, StatusSourceText.Document(doc.BodyJson), [], await LinksAsync(request, document, null, ct).ConfigureAwait(false));

            case StatusSourcePage.Run:
                if (!await CanReadWorkflowAsync(request, id, ct).ConfigureAwait(false)) return null;
                if ((await ReadWorkflowAsync(runId, id, ct).ConfigureAwait(false)).Record is not { } run) return null;
                run = run with { IssueId = _runIssues.GetValueOrDefault(id) };
                run = run with { Repository = RepositoryNames.InIssue(run.IssueId) };
                return new StatusSourceDetails(
                    run, [], await RunHistoryAsync(runId, request, id, ct).ConfigureAwait(false),
                    await LinksAsync(request, run, null, ct).ConfigureAwait(false));

            case StatusSourcePage.WorkItem when _tracker is not null && Guid.TryParse(id, out var workItemId):
                if (await _tracker.GetWorkItemAsync(workItemId, actingUserId).ConfigureAwait(false) is not { } item) return null;
                return new StatusSourceDetails(
                    WorkItemRecord(runId, item),
                    StatusSourceText.Plain("Description", item.Description),
                    [],
                    ExternalUrl(item) is { } url ? [new StatusSourceLink("Open the issue", url)] : []);

            default:
                return null;
        }
    }

    /// <summary>The fields of an event that hold text for people. Other fields are codes and ids.</summary>
    private static readonly HashSet<string> EventTextFields = new(StringComparer.Ordinal)
    {
        "question", "answer", "comment", "deciderComment", "reason", "detail", "summary", "note", "message", "error",
    };

    /// <summary>What happened in a run, newest first: only the events the person may read.</summary>
    private async Task<IReadOnlyList<StatusSourceStep>> RunHistoryAsync(Guid runId, StatusAnswerRequest request, string workflowId, CancellationToken ct)
    {
        try
        {
            var (rows, _) = await _events.QueryEventsAsync(
                request.TenantId, type: null, typeIsPrefix: false, correlationId: workflowId, actor: null, from: null,
                to: null, cursor: null, limit: StatusAnswerPolicy.TargetedEventRows, includeTotal: false).ConfigureAwait(false);
            var history = new List<StatusSourceRecord>();
            await AddEventsAsync(runId, request, rows ?? Array.Empty<DomainEvent>(), history, ct).ConfigureAwait(false);
            var names = (rows ?? Array.Empty<DomainEvent>()).DistinctBy(r => r.Id).ToDictionary(r => $"event:{r.Id:D}", r => StatusAnswerWords.EventName(r.Type));
            return history.OrderByDescending(h => h.ObservedAt).ThenByDescending(h => h.SequenceNumber).Take(StatusAnswerPolicy.MaxRunSteps)
                .Select(h => new StatusSourceStep(h.ObservedAt,
                    names[h.SourceId] is var name && (h.Summary.Length == 0 || h.Summary == name) ? name : $"{name}: {StatusAnswerFormatter.Clean(h.Summary)}"))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "source page: history read failed for workflow {WorkflowId}", workflowId);
            return [];
        }
    }

    /// <summary>
    /// The real thing behind a source: its pull request or issue, its work item, its run. A link
    /// is left out when it cannot be read, or not soon: the page does not wait for the platform.
    /// </summary>
    private async Task<IReadOnlyList<StatusSourceLink>> LinksAsync(
        StatusAnswerRequest request, StatusSourceRecord record, string? workflowId, CancellationToken ct)
    {
        var links = new List<StatusSourceLink>();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(StatusAnswerPolicy.LinkReadLimit);
            links.AddRange(await PlatformLinksAsync(request, record, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "source page: no link to the issue or pull request of {SourceId}", record.SourceId);
        }
        if (_tracker is not null && record.IssueId is { Length: > 0 } key && StatusSubjectMatcher.NumberOf(key) is null
            && await _tracker.GetWorkItemByKeyAsync(key, Viewer(request)).ConfigureAwait(false) is { } item)
            links.Add(new StatusSourceLink($"Open {item.Key}", SourceLink(StatusSourcePage.WorkItem, item.Id.ToString("D"))));
        if (workflowId is not null && await CanReadWorkflowAsync(request, workflowId, ct).ConfigureAwait(false))
            links.Add(new StatusSourceLink("Open the run", SourceLink(StatusSourcePage.Run, workflowId)));
        return links;
    }

    private async Task<IReadOnlyList<StatusSourceLink>> PlatformLinksAsync(StatusAnswerRequest request, StatusSourceRecord record, CancellationToken ct)
    {
        var number = record.IssueId is { } issue ? StatusSubjectMatcher.NumberOf(issue) : null;
        if ((record.Repository ?? RepositoryNames.InIssue(record.IssueId))?.Split('/') is not [{ Length: > 0 } owner, { Length: > 0 } repo]
            || (record.PullRequestNumber ?? number) is null
            || !await CanReadRepositoryAsync(request, $"{owner}/{repo}", ct).ConfigureAwait(false)
            || await _platforms.ResolveForTenantAsync(request.TenantId, ct).ConfigureAwait(false) is not { } driver)
            return [];

        var links = new List<StatusSourceLink>();
        if (record.PullRequestNumber is { } pr
            && await driver.Client.GetPullRequestAsync(owner, repo, pr.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false)
                is PlatformResult<PullRequest>.Ok(var found) && WebUrl(found.HtmlUrl) is { } prUrl)
            links.Add(new StatusSourceLink($"Open pull request #{pr}", prUrl));
        if (number is { } n && n != record.PullRequestNumber
            && await driver.Client.GetIssueAsync(owner, repo, n.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false)
                is PlatformResult<Issue>.Ok(var opened) && WebUrl(opened.HtmlUrl) is { } issueUrl)
            links.Add(new StatusSourceLink($"Open issue #{n}", issueUrl));
        return links;
    }

    /// <summary>The person asking; null when the engine gathers without one.</summary>
    private static Guid? Viewer(StatusAnswerRequest request) => request.ActingUserId == Guid.Empty ? null : request.ActingUserId;

    private static string? ExternalUrl(WorkItemEntity item) =>
        item.ExternalRefJson is { } json ? WebUrl(Str(ChatHistoryProjection.ParseObject(json), "url")) : null;

    private static string? WebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.UserInfo.Length == 0 ? u.AbsoluteUri : null;

    /// <summary>The runs Tamma started for this tenant that the person may read, newest first.</summary>
    private async Task<List<(string Id, DomainEvent Event)>> DispatchedRunsAsync(StatusAnswerRequest request, CancellationToken ct)
    {
        var (dispatched, _) = await _events.QueryEventsAsync(
            request.TenantId, type: OrchestratorEvents.WorkflowDispatched, typeIsPrefix: false, correlationId: null, actor: null,
            from: null, to: null, cursor: null, limit: StatusAnswerPolicy.DispatchedWorkflowRows, includeTotal: false).ConfigureAwait(false);
        var runs = new List<(string, DomainEvent)>();
        foreach (var evt in dispatched ?? Array.Empty<DomainEvent>())
        {
            var data = ChatHistoryProjection.ParseObject(evt.Data);
            var tags = ChatHistoryProjection.ParseObject(evt.Tags);
            if (!await CanUserReadEventAsync(request, tags, data, ct).ConfigureAwait(false)) continue;
            var id = ChatHistoryProjection.TryGetString(data, "workflowInstanceId")
                ?? ChatHistoryProjection.TryGetString(tags, "workflowInstanceId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            runs.Add((id, evt));
            NoteRunIssue(id, tags, data);
        }
        return runs;
    }

    private StatusSourceRecord DocumentRecord(Guid runId, DocumentInstance doc, string? repository)
    {
        var state = doc.Status?.Trim().ToLowerInvariant() switch
        {
            "accepted" => "accepted",
            "rejected" => "rejected",
            "escalated" => "escalated",
            "in_review" => "awaiting_review",
            _ => doc.Status ?? "draft",
        };
        return new StatusSourceRecord(
            SourceId: $"document:{doc.Id:D}",
            Kind: StatusSourceKind.DecisionBoard,
            Title: _arabic
                ? $"{StatusAnswerWords.Document(doc.DocumentType, true)}، أعدّها {StatusAnswerWords.Who(doc.ProducedByRole, true)} ({doc.IssueId}، النسخة {doc.Revision})"
                : $"{StatusAnswerWords.Document(doc.DocumentType, false)}, written by {StatusAnswerWords.Who(doc.ProducedByRole, false)} ({doc.IssueId}, version {doc.Revision})",
            Link: SourceLink(StatusSourcePage.Document, doc.Id.ToString("D")),
            SubjectKey: $"document:{doc.IssueId}:{doc.DocumentType}",
            State: state,
            Summary: string.Empty,
            ObservedAt: ToUtc(doc.UpdatedAt != default ? doc.UpdatedAt : doc.CreatedAt),
            ChangedAt: Known(doc.UpdatedAt) ?? Known(doc.CreatedAt),
            ReadInRunId: runId,
            WaitingOn: state == "awaiting_review" ? "reviewer" : null,
            Repository: repository,
            IssueId: doc.IssueId);
    }

    private StatusSourceRecord WorkItemRecord(Guid runId, WorkItemEntity item) => new(
        SourceId: $"tracker:{item.Key}",
        Kind: StatusSourceKind.TrackerIssue,
        Title: $"{item.Key}: {item.Title}",
        Link: SourceLink(StatusSourcePage.WorkItem, item.Id.ToString("D")),
        SubjectKey: $"issue:{item.Key}",
        State: item.Status,
        Summary: string.Join(_arabic ? "، " : ", ", new[] { item.Kind, item.Priority }
            .Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => StatusAnswerWords.Kind(k, _arabic))),
        ObservedAt: DateTimeOffset.UtcNow,
        ChangedAt: Known(item.UpdatedAt) ?? Known(item.CreatedAt),
        ReadInRunId: runId,
        IssueId: item.Key);

    private static DateTimeOffset? Known(DateTime at) => at == default ? null : ToUtc(at);

    /// <summary>
    /// Whether the person may read the run (<see cref="EventAccess.CanReadRunAsync"/>, the check chat uses
    /// too). For the engine, which has no person: whether this tenant's events carry its id.
    /// </summary>
    private async Task<bool> CanReadWorkflowAsync(StatusAnswerRequest request, string workflowInstanceId, CancellationToken ct)
    {
        try
        {
            if (Viewer(request) is { } person
                && (_eventAccess is null || !await _eventAccess.CanReadRunAsync(person, request.TenantId, workflowInstanceId, ct).ConfigureAwait(false)))
                return false;

            var (rows, _) = await _events.QueryEventsAsync(
                request.TenantId, type: null, typeIsPrefix: false, correlationId: workflowInstanceId, actor: null, from: null,
                to: null, cursor: null, limit: StatusAnswerPolicy.TargetedEventRows, includeTotal: false).ConfigureAwait(false);
            // A person who may read the run got that from its own records above.
            var named = Viewer(request) is not null;
            foreach (var evt in (rows ?? []).Concat(await EventAccess.StartsOfAsync(_events, request.TenantId, workflowInstanceId, ct).ConfigureAwait(false)))
            {
                named = true;
                var (tags, data) = (ChatHistoryProjection.ParseObject(evt.Tags), ChatHistoryProjection.ParseObject(evt.Data));
                if (!await CanUserReadEventAsync(request, tags, data, ct).ConfigureAwait(false)) continue;
                NoteRunIssue(workflowInstanceId, tags, data);
                if (_runIssues.ContainsKey(workflowInstanceId)) break;
            }
            return named;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: access check failed for workflow {WorkflowId}", workflowInstanceId);
        }
        return false;
    }

    /// <summary>An agent's question is for the admins and owners who may answer it, as in chat.</summary>
    private async Task<bool> MayAnswerQuestionsAsync(StatusAnswerRequest request, string? repo)
    {
        if (request.ActingUserId == Guid.Empty) return true;
        if (repo is null || _audience is null) return false;
        if (_answerableRepos.TryGetValue(repo, out var known)) return known;
        return _answerableRepos[repo] = await AgentQuestionAudience.CanAnswerAsync(
            _audience, request.TenantId, repo, request.ActingUserId).ConfigureAwait(false);
    }

    /// <summary>
    /// A run that was cancelled or failed waits for nobody: what its agent still "waits" for is
    /// left out. A run whose state cannot be read counts as waiting.
    /// </summary>
    private async Task DropWaitsOfEndedRunsAsync(Guid runId, List<StatusSourceRecord> sources, CancellationToken ct)
    {
        var waits = sources
            .Where(s => _agentRunWorkflows.ContainsKey(s.SourceId) && StatusAnswerReconciler.ClassifySection(s) == "waiting")
            .ToList();
        var ids = waits.Select(s => _agentRunWorkflows[s.SourceId]).Distinct(StringComparer.Ordinal)
            .Take(StatusAnswerPolicy.MaxWorkflowsInspected).ToList();
        if (ids.Count == 0) return;
        var read = await Task.WhenAll(ids.Select(async id => (Id: id, (await ReadWorkflowAsync(runId, id, ct).ConfigureAwait(false)).Record)))
            .ConfigureAwait(false);
        var ended = read.Where(r => r.Record is { } w && StatusAnswerReconciler.IsFinal(w.State)).Select(r => r.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var wait in waits.Where(w => ended.Contains(_agentRunWorkflows[w.SourceId])))
            sources.Remove(wait);
    }

    private async Task<bool> CanUserReadEventAsync(
        StatusAnswerRequest request, Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data, CancellationToken ct)
    {
        if (request.ActingUserId == Guid.Empty)
            return true;

        // An event that belongs to one person (a chat turn, an orchestrator reply) is theirs alone:
        // another member never sees it, whatever repository it names (39-17). It stays theirs unless it names
        // a registered repository they may not read (EventAccess, the rule chat uses too).
        var ownerTag = Str(tags, "userId") ?? Str(tags, "actingUserId") ?? Str(data, "initiatedBy");
        if (ownerTag is not null)
            return Guid.TryParse(ownerTag, out var owner) && owner == request.ActingUserId && await OwnStaysReadableAsync().ConfigureAwait(false);

        // Otherwise the event must name a repository the person can read; with neither, deny.
        return RepositoryOf(tags, data) is { } repo && await CanReadRepositoryAsync(request, repo, ct).ConfigureAwait(false);

        async Task<bool> OwnStaysReadableAsync()
        {
            var repositories = EventAccess.RepositoriesOf(tags, data);
            if (repositories.Count == 0) return true;
            try
            {
                return _eventAccess is not null
                    && await _eventAccess.CanReadOwnAsync(request.ActingUserId, request.TenantId, repositories, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "status-answer gather: access check failed for an event of the person's own; left out");
                return false;
            }
        }
    }

    /// <summary>Whether the person can read the repository, asked once per gather. No access check, or one that fails: no.</summary>
    private async Task<bool> CanReadRepositoryAsync(StatusAnswerRequest request, string repo, CancellationToken ct)
    {
        if (_repoAccess is null) return false;
        if (_readableRepos.TryGetValue(repo, out var known)) return known;
        var readable = false;
        try
        {
            var level = await _repoAccess.GetEffectiveAccessLevelAsync(
                request.ActingUserId, request.TenantId, null, repo, ct).ConfigureAwait(false);
            readable = !string.IsNullOrEmpty(level);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer gather: access check failed for {Repo}; left out", repo);
        }
        return _readableRepos[repo] = readable;
    }

    /// <summary>What an event is about: a decision, a PR, an agent's run, a workflow run, or an issue.</summary>
    private static string BuildEventSubjectKey(
        DomainEvent evt,
        Dictionary<string, JsonElement> tags,
        Dictionary<string, JsonElement> data,
        string? repo,
        string? issueId,
        string? prNumber)
    {
        if ((Str(tags, "decisionKey") ?? Str(data, "decisionKey") ?? Str(tags, "subjectKey") ?? Str(data, "subjectKey")) is { } decisionKey)
            return decisionKey;

        if (repo is not null && prNumber is not null)
            return $"pr:{repo}#{prNumber}";

        // A run is one subject whatever its events also name: its start may carry the issue while its
        // end carries only the run id.
        var correlationId = Str(tags, "correlationId") ?? Str(data, "correlationId");
        if (correlationId is not null && evt.Type.StartsWith("AGENT_RUN.", StringComparison.Ordinal))
            return $"agent-run:{(repo is null ? string.Empty : repo + ":")}{correlationId}";

        var runEvent = RunEventPrefixes.Any(p => evt.Type.StartsWith(p, StringComparison.Ordinal));
        var workflowId = Str(tags, "workflowInstanceId") ?? Str(data, "workflowInstanceId");
        if (runEvent && (workflowId ?? correlationId) is { } run)
            return RunKey(run, repo);

        if ((Str(data, "workItemId") ?? Str(tags, "workItemId") ?? issueId) is { } issue)
            // Issue 12 of one repository is not issue 12 of another.
            return repo is not null && StatusSubjectMatcher.NumberOf(issue) is { } number ? $"issue:{repo}#{number}" : $"issue:{issue}";

        return (workflowId ?? correlationId) is { } id ? RunKey(id, repo) : $"event:{evt.Id:D}";
    }

    /// <summary>An id that is not unique by itself (an issue number, a short name) is one repository's.</summary>
    private static string RunKey(string id, string? repo) =>
        repo is null || Guid.TryParse(id, out _) || id.StartsWith("wf-", StringComparison.Ordinal) || id.Length >= 16 && !id.Contains('#')
            ? $"workflow:{id}" : $"workflow:{repo}:{id}";

    private static readonly string[] RunEventPrefixes = ["WORKFLOW.", "CYCLE.", "AGENT.", "ADL.", "ENGINE."];

    private static string InferEventState(string eventType, Dictionary<string, JsonElement> data)
    {
        var said = Str(data, "status") ?? Str(data, "state") ?? Str(data, "decisionKind") ?? Str(data, "outcome");
        return said?.Trim().ToLowerInvariant() switch
        {
            // The outcome of one operation, not the state of the work.
            null or "success" or "succeeded" or "ok" => StateOfType(eventType),
            "failure" or "error" => "failed",
            var state => state,
        };
    }

    /// <summary>
    /// The state an event's type says when its data says none, from the type's last part
    /// (<c>AGGREGATE.ACTION.STATUS</c>). One operation that succeeded (a login, a tool call, a check)
    /// does not make work done, and a step that ended does not end the run. Anything not known is
    /// "recorded", never a guess.
    /// </summary>
    internal static string StateOfType(string eventType)
    {
        var parts = eventType.ToUpperInvariant().Split('.');
        var last = parts[^1];
        var parent = parts.Length > 1 ? parts[^2] : string.Empty;
        bool Ends(params string[] words) => words.Any(w => last == w || last.EndsWith("_" + w, StringComparison.Ordinal));

        if (last is "STEP_STARTED" or "STEP_COMPLETED" or "REDISPATCHED") return "running";
        if (last is "RECEIVED" && parent is "AGENT_RUN") return "completed";
        if (Ends("FAILED", "ERROR", "REJECTED", "DENIED", "REFUSED", "EXCEEDED", "TIMED_OUT", "EXHAUSTED", "ABORTED", "FAULTED"))
            return "failed";
        if (Ends("STOPPED")) return "stopped";
        if (Ends("BLOCKED", "NEEDS_HUMAN", "HUMAN_REQUIRED", "ESCALATED", "REQUESTED", "ASKED", "APPROVAL_REQUIRED", "SUSPENDED", "WAITING", "HELD", "GATED"))
            return "waiting";
        if (last is "DECIDED" or "PROVIDED" or "ACCEPTED" or "APPROVED" or "ANSWERED") return "decided";
        if (last is "MERGED") return "merged";
        if (last is "COMPLETED" or "RESOLVED") return "completed";
        if (last is "SUCCESS" or "SUCCEEDED")
            return parent is "RUN" or "TASK" or "DISPATCH" or "CYCLE" or "WORKFLOW" or "PIPELINE" ? "completed" : "succeeded";
        if (last is "PASSED") return "succeeded";
        if (last is "CANCELLED" or "CANCELED") return "cancelled";
        if (last is "STARTED" or "RESUMED" or "RETRIED" or "DISPATCHED" or "TRIGGERED") return "running";
        return "recorded";
    }

    /// <summary>Who a waiting event waits on: the role it names, else "a person". Null when it does not wait.</summary>
    private static string? InferWaitingOn(string state, Dictionary<string, JsonElement> data)
    {
        if (Str(data, "waitingOn") is { } named) return named;
        if (state is not ("waiting" or "pending" or "escalated" or "awaiting_approval" or "awaiting_answer" or "awaiting_review"))
            return null;
        return Str(data, "assignedRole") ?? Str(data, "roleWire") ?? "a person";
    }

    /// <summary>What an event says in words, or null when it holds only codes.</summary>
    private (string Field, string Text)? EventText(Dictionary<string, JsonElement> data)
    {
        // The Orchestrator's decision: the event has its id, and the reason is saved with the request it decided.
        if (DecisionOf(data) is not null && !_forAPerson)
            return ("reason", _arabic ? "قرار المنسّق." : "Decided by the Orchestrator.");
        if (DecisionOf(data) is { } decision)
            return ("reason", _decisionReasons.TryGetValue(decision, out var reason)
                ? (_arabic ? $"قرار المنسّق: {reason}" : $"Decided by the Orchestrator: {reason}")
                : (_arabic ? "قرار المنسّق. لم يُحفظ سبب لهذا القرار." : $"Decided by the Orchestrator. {DecisionReason.NotSaved}"));
        foreach (var field in new[] { "question", "comment", "deciderComment", "reason", "detail", "summary", "note" })
            if (Str(data, field) is { } said)
                // Only a reason can be a code (max-iterations-reached). The rest is what someone wrote.
                return (field, (field == "reason" ? StatusAnswerWords.Text(CredentialRedactor.RedactKeepLines(said)!) : CredentialRedactor.RedactKeepLines(said))!);
        return null;
    }

    private string EventTitle(string? title, string subjectKey)
    {
        var subject = StatusAnswerWords.Subject(subjectKey, _arabic);
        return title is null ? subject : subjectKey.StartsWith("event:", StringComparison.Ordinal) ? title : $"{title} ({subject})";
    }

    private string ApprovalTitle(string taskType, string? documentType, string? issueId)
    {
        var title = StatusAnswerWords.Kind(taskType, _arabic);
        if (documentType is not null) title += $": {StatusAnswerWords.Document(documentType, _arabic)}";
        return issueId is null ? title : $"{title} ({issueId})";
    }

    /// <summary>The platform's merge state in words; nothing for one that says nothing new.</summary>
    private string MergeWords(string? state) => (state?.ToLowerInvariant(), _arabic) switch
    {
        ("clean", false) => "ready to merge",
        ("clean", true) => "جاهز للدمج",
        ("dirty", false) => "has merge conflicts",
        ("dirty", true) => "فيه تعارضات",
        ("blocked", false) => "cannot be merged yet",
        ("blocked", true) => "لا يمكن دمجه بعد",
        ("behind", false) => "behind its base branch",
        ("behind", true) => "متأخر عن الفرع الأساسي",
        ("unstable", false) => "some checks have not passed",
        ("unstable", true) => "بعض الفحوص لم تنجح",
        _ => string.Empty,
    };

    /// <summary>Remembers what a run is for, so two runs of one workflow can be told apart.</summary>
    private void NoteRunIssue(string runId, Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data)
    {
        if ((Str(tags, "issueId") ?? Str(data, "issueId") ?? Str(tags, "issueNumber") ?? Str(data, "issueNumber")) is not { } issue) return;
        var named = RepositoryOf(tags, data) is { } repo && StatusSubjectMatcher.NumberOf(issue) is { } n && !issue.Contains('/') ? $"{repo}#{n}" : issue;
        lock (_runIssues) _runIssues.TryAdd(runId, named);
    }

    private static DateTimeOffset ToUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(dt, TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero);
}
