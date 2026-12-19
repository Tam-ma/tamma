using System.Text.Json;
using Microsoft.Extensions.Options;
using Tamma.Core.Documents;
using Tamma.Core.Redaction;
using Tamma.Core.Status;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Status;

/// <summary>Configuration for the status-answer job.</summary>
public sealed class StatusAnswerOptions
{
    /// <summary>
    /// Config key of the customer dashboard's own base URL, the key every emailed customer link already
    /// uses (see <c>DashboardUrls</c>). It is NOT <c>Tamma:PublicBaseUrl</c>, the webhook ingress base,
    /// which serves no dashboard pages. Only this key counts here: the pre-split <c>Dashboard:Url</c>
    /// ships as the admin app's dev port.
    /// </summary>
    public const string DashboardBaseUrlConfigKey = "Dashboard:CustomerUrl";

    /// <summary>
    /// Base for the full links in an answer: the user dashboard's origin. When no dashboard URL is
    /// configured the links are rooted dashboard paths (<c>/events/42</c>), which the dashboard chat
    /// resolves on its own origin, so they work without any setting.
    /// </summary>
    public string? DashboardBaseUrl { get; set; }
}

/// <summary>The outcome of one status-answer run.</summary>
public sealed record StatusAnswerResult(
    string RunId,
    string Reply,
    IReadOnlyList<string> StageTrace,
    int Claims,
    int StaleFlagged,
    bool ComputedCheckOk);

/// <summary>
/// D15-26 Part A: the <c>status-answer</c> job (SaaS port of Desktop's flow). A person's
/// status-shaped chat question is answered from live records read in this turn, never from a
/// stale doc, PR body or memory.
/// </summary>
public interface IStatusAnswerJob
{
    Task<StatusAnswerResult> RunAsync(
        Guid tenantId, Guid userId, Guid conversationId, string question, CancellationToken ct);
}

/// <summary>
/// The five steps, in order (Desktop stage → SaaS step):
/// <list type="number">
///   <item><b>classify</b> — <see cref="StatusClassifier"/>: subject tokens, sources to read, focus.</item>
///   <item><b>gather</b> — read-only (level 0): every <see cref="IStatusSourceReader"/> that covers a
///     wanted source reads ONE tenant's records. A reader that fails is reported as unread; gather
///     never fails the run.</item>
///   <item><b>reconcile</b> — <see cref="StatusReconciler"/>: live beats docs / PR bodies, the newest
///     event wins, every stale doc is listed.</item>
///   <item><b>answer</b> — <see cref="StatusAnswerRenderer"/> with a COMPUTED claim-source check
///     (<see cref="StatusReconciler.VerifyClaims"/>, never model-judged). A claim with no source read
///     in this run, or with no link, is dropped and said ("Left out N statement(s)…"), never guessed.
///     Emits <c>STATUS.ANSWER.COMPLETED</c>.</item>
///   <item><b>fix-stale</b> — emits <c>STATUS.STALE.FLAGGED</c> for each stale doc (flag only; it
///     edits nothing).</item>
/// </list>
/// There is no gather retry loop: Desktop retries because a MODEL writes its draft and may state a
/// claim no source supports. Here every claim is computed from a gathered record, so the only way
/// to get an unsourced claim is a reader returning a record with no link; that claim is dropped by
/// the check, and re-reading the same records would not change it.
/// The job never asks the person (it creates no task, approval or question) and never calls a
/// model. It is scoped to one tenant: it passes the tenant id to every reader, writes events for
/// that tenant only, and logs user and tenant ids only (never the question, an email or a token).
/// </summary>
public sealed class StatusAnswerJob : IStatusAnswerJob
{
    private const string RecordedEventsNote =
        "Workflow runs, PRs, CI checks and tracker issues were read from this workspace's recorded events only, not from run records or fetched live.";

    private readonly IReadOnlyList<IStatusSourceReader> _readers;
    private readonly IEventRepository _events;
    private readonly StatusAnswerOptions _options;
    private readonly ILogger<StatusAnswerJob> _logger;

    public StatusAnswerJob(
        IEnumerable<IStatusSourceReader> readers,
        IEventRepository events,
        IOptions<StatusAnswerOptions> options,
        ILogger<StatusAnswerJob> logger)
    {
        _readers = (readers ?? throw new ArgumentNullException(nameof(readers))).ToList();
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _options = options?.Value ?? new StatusAnswerOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<StatusAnswerResult> RunAsync(
        Guid tenantId, Guid userId, Guid conversationId, string question, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant id is required: status is never read across tenants.", nameof(tenantId));
        if (userId == Guid.Empty)
            throw new ArgumentException("A user id is required.", nameof(userId));
        ct.ThrowIfCancellationRequested();

        question ??= string.Empty;
        var runId = UuidV7.NewGuid().ToString("D");
        var links = new StatusLinkBuilder(_options.DashboardBaseUrl);
        var trace = new List<string>();

        // 1. classify
        trace.Add("classify");
        var classification = StatusClassifier.Classify(question);

        // 2. gather (read-only)
        trace.Add("gather");
        var gathered = await GatherAsync(tenantId, userId, conversationId, runId, classification, links, ct).ConfigureAwait(false);

        // 3. reconcile
        trace.Add("reconcile");
        var reconciled = Reconcile(gathered, classification);

        // 4. answer, behind the COMPUTED claim-source check.
        trace.Add("answer");
        var check = StatusReconciler.VerifyClaims(runId, reconciled.Claims, gathered.Sources);
        if (!check.Ok)
        {
            // Drop what no source read in this run supports, and say so; never guess.
            var valid = gathered.Sources.Where(g => g.ReadInRunId == runId).Select(g => g.SourceId).ToHashSet(StringComparer.Ordinal);
            reconciled = reconciled with
            {
                Claims = reconciled.Claims
                    .Where(c => valid.Contains(c.SourceId) && !string.IsNullOrWhiteSpace(c.SourceLink))
                    .ToList(),
                Notes = reconciled.Notes
                    .Append($"Left out {check.UnsourcedClaimIds.Count} statement(s) with no source read in this turn.")
                    .ToList(),
            };
        }

        var reply = StatusAnswerRenderer.Render(reconciled, question);
        var finalCheck = StatusReconciler.VerifyClaims(runId, reconciled.Claims, gathered.Sources);

        await TryAppendAsync(
            StatusEvents.AnswerCompleted, tenantId, userId, conversationId, runId,
            new Dictionary<string, object?>
            {
                ["claims"] = reconciled.Claims.Count,
                ["staleCount"] = reconciled.StaleItems.Count,
                ["computedCheckOk"] = finalCheck.Ok,
                ["sourcesChecked"] = reconciled.SourcesChecked.Count,
                ["sourcesUnread"] = reconciled.SourcesUnread.Count,
            }).ConfigureAwait(false);

        // 5. fix-stale: flag each stale doc (it edits nothing).
        trace.Add("fix-stale");
        foreach (var item in reconciled.StaleItems)
        {
            await TryAppendAsync(
                StatusEvents.StaleFlagged, tenantId, userId, conversationId, runId,
                new Dictionary<string, object?>
                {
                    ["entityKey"] = CredentialRedactor.Clean(item.EntityKey),
                    ["staleSourceId"] = CredentialRedactor.Clean(item.StaleSourceId),
                    ["staleLink"] = CredentialRedactor.Clean(item.StaleLink),
                    ["liveSourceId"] = CredentialRedactor.Clean(item.LiveSourceId),
                    ["liveLink"] = CredentialRedactor.Clean(item.LiveLink),
                    ["liveState"] = CredentialRedactor.Clean(item.LiveState),
                    ["suggestedAction"] = CredentialRedactor.Clean(item.SuggestedAction),
                }).ConfigureAwait(false);
        }

        _logger.LogInformation(
            "status-answer run {RunId} for tenant {TenantId} user {UserId}: claims={Claims} stale={Stale} checkOk={CheckOk} unread={Unread}",
            runId, tenantId, userId, reconciled.Claims.Count, reconciled.StaleItems.Count, finalCheck.Ok, reconciled.SourcesUnread.Count);

        return new StatusAnswerResult(
            runId, reply, trace, reconciled.Claims.Count, reconciled.StaleItems.Count, finalCheck.Ok);
    }

    // ── gather ───────────────────────────────────────────────────────────

    private sealed record GatherOutput(
        IReadOnlyList<GatheredSource> Sources,
        IReadOnlyList<string> Checked,
        IReadOnlyList<string> Unread,
        IReadOnlyList<string> Notes);

    private async Task<GatherOutput> GatherAsync(
        Guid tenantId, Guid userId, Guid conversationId, string runId,
        StatusClassification classification, StatusLinkBuilder links, CancellationToken ct)
    {
        var wanted = classification.SourcesToRead.ToHashSet();
        var ctx = new StatusSourceContext(tenantId, userId, runId, conversationId, classification.SubjectTokens, links);

        var sources = new List<GatheredSource>();
        var checkedLabels = new SortedSet<string>(StringComparer.Ordinal);
        var unread = new SortedSet<string>(StringComparer.Ordinal);
        var notes = new List<string>();

        foreach (var reader in _readers)
        {
            var covered = reader.Kinds.Where(wanted.Contains).Select(k => k.Label()).ToList();
            if (covered.Count == 0)
                continue;

            try
            {
                ct.ThrowIfCancellationRequested();
                var read = await reader.ReadAsync(ctx, ct).ConfigureAwait(false);
                foreach (var label in covered)
                    checkedLabels.Add(label);
                if (read.TruncationNote is not null)
                    notes.Add(read.TruncationNote);
                if (read.Notes is not null)
                    notes.AddRange(read.Notes);
                // Every record is stamped with this run: "read in this run" is what the computed
                // check verifies, and only the job decides it.
                sources.AddRange(read.Sources.Select(s => s with { ReadInRunId = runId }));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Never the exception text (it can carry connection strings or tokens).
                _logger.LogWarning(
                    "status-answer source {Source} could not be read for tenant {TenantId} user {UserId}: {ExceptionType}",
                    reader.Name, tenantId, userId, ex.GetType().Name);
                foreach (var label in covered)
                    unread.Add(label);
            }
        }

        // Say plainly what was not read live: PRs, checks and tracker issues come from recorded events.
        if (wanted.Contains(LiveSourceKind.PullRequests) || wanted.Contains(LiveSourceKind.TrackerIssues))
            notes.Add(RecordedEventsNote);

        // A label that was read by another reader is not unread.
        unread.ExceptWith(checkedLabels);
        return new GatherOutput(sources, checkedLabels.ToList(), unread.ToList(), notes);
    }

    // ── reconcile ────────────────────────────────────────────────────────

    private static ReconciledStatus Reconcile(GatherOutput gathered, StatusClassification classification) =>
        StatusReconciler.Reconcile(gathered.Sources, gathered.Checked) with
        {
            SourcesUnread = gathered.Unread,
            Notes = gathered.Notes,
            Focus = classification.Focus,
            FailedOnly = classification.FailedOnly,
        };

    // ── events ───────────────────────────────────────────────────────────

    private async Task TryAppendAsync(
        string type, Guid tenantId, Guid userId, Guid conversationId, string runId,
        Dictionary<string, object?> data)
    {
        try
        {
            await _events.AppendAsync(new DomainEvent
            {
                Id = UuidV7.NewGuid(),
                Type = type,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["userId"] = userId.ToString("D"),
                    ["tenantId"] = tenantId.ToString("D"),
                    ["workflowId"] = runId,
                    ["correlationId"] = conversationId.ToString("D"),
                }),
                Metadata = """{"workflowVersion":"1.0.0","eventSource":"status-answer"}""",
                Data = JsonSerializer.Serialize(data),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                "status-answer could not record {EventType} for run {RunId} tenant {TenantId} user {UserId}: {ExceptionType}",
                type, runId, tenantId, userId, ex.GetType().Name);
        }
    }
}
