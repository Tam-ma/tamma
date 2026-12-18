using Elsa.KeyValues.Contracts;
using Medallion.Threading;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Mvc;
using Tamma.Activities.Documents;

namespace Tamma.ElsaServer.Endpoints;

/// <summary>
/// Story 39-8 (AC5) — the generic engine-side resume seam for the ONE document-decision
/// gate (<see cref="WaitForDocumentDecisionActivity"/>). Mirrors
/// <see cref="DesignResumeEndpoint"/> byte-for-byte in security posture; it generalizes the
/// convention the five existing <c>*ResumeEndpoint.cs</c> prove (which stay as-is — this is
/// EXTRACTION, not migration).
///
/// <para>The gate suspends on the tenant-folded bookmark
/// <c>document-decision-{tenant}-{session}</c> and, on resume, reads
/// <c>{DecisionJson, Feedback, DeciderId, DeciderDisplay, Channel, RulesReference}</c> from
/// the workflow input. This endpoint looks the bookmark up by name, then runs the owning
/// instance from that bookmark with the decision payload INJECTED as workflow input
/// (<c>IWorkflowClient.RunInstanceAsync</c> with <c>RunWorkflowInstanceRequest.Input</c>,
/// which lands in <c>ActivityExecutionContext.WorkflowInput</c> the gate reads). The gate
/// branches to its <c>Accept</c>/<c>RequestRevision</c>/<c>Reject</c>/<c>Escalate</c> outcome
/// off the mapped 39-5 <c>AcceptanceDecision</c>.</para>
///
/// <para>Self-decision (orchestrator) and assigned-human decision resume this SAME bookmark —
/// only the server-derived <c>DeciderId</c>/<c>Channel</c> vary; the gate is identical
/// (AC4).</para>
///
/// <para><b>SECURITY (mirrors the design/merge/deploy/clarify gate posture):</b>
/// <list type="bullet">
///   <item><description><b>No IDOR</b> — the bookmark name carries the tenant id the
///   (tenant-scoped) <c>Tamma.Api</c> caller supplies (derived server-side, never trusted
///   from the client). A caller scoped to tenant A computes a name with tenant A, so it can
///   NEVER resolve tenant B's gate: a cross-tenant attempt simply 404s. The session id is an
///   unguessable 128-bit Guid, so within a tenant the name is unguessable too.</description></item>
///   <item><description><b>Collision refusal</b> — the name is globally unique (tenant +
///   session); &gt;1 match is an integrity violation, so we REFUSE with 409 rather than
///   resume an arbitrary <c>bookmarks[0]</c>.</description></item>
///   <item><description><b>Engine-service-only</b> — the route is mapped with
///   <c>.RequireAuthorization()</c> in <c>Program.cs</c> so only the Tamma.Api→engine hop
///   reaches it; anonymous public callers get 401. It is also excluded from the public nginx
///   <c>/elsa/api/</c> block (internal hop only).</description></item>
/// </list></para>
/// </summary>
public static class DocumentDecisionResumeEndpoint
{
    public sealed record ResumeRequest(
        Guid SessionId,
        // Tenant scope — folded into the bookmark name so the lookup can only match a gate in
        // the caller's own tenant. Supplied by the tenant-scoped Tamma.Api caller.
        string? TenantId,
        // The serialized 39-5 AcceptanceDecision (validated + built server-side by Tamma.Api).
        string DecisionJson,
        // Decider feedback / notes (optional; captured on the audit trail either way).
        string? Feedback,
        // Non-repudiation — the acting identity, derived server-side by Tamma.Api from the
        // authenticated principal. Never trusted from a client.
        string? DeciderId,
        string? DeciderDisplay,
        // The server-derived transport channel (orchestrator|user|api) — D6, never body-trusted.
        string Channel,
        // The resolved-rules reference the decision was made under (server-stamped).
        string? RulesReference,
        // Review of #758 round 3 (finding 1): the revision round of the request this answers
        // (AcceptanceRequest.RoundsUsed). When given, an answer for a round the gate is not waiting
        // on is refused (404), so a repeated answer to an earlier round cannot decide a later one.
        // Callers that do not know the round leave it out and are not checked.
        int? Round = null);

    /// <summary>Bookmark name the gate registers — delegates to the SINGLE canonical builder
    /// shared with <see cref="WaitForDocumentDecisionActivity"/> so suspend-side and resume-side
    /// names match byte-for-byte.</summary>
    public static string BookmarkName(ResumeRequest request)
        => WaitForDocumentDecisionActivity.DecisionBookmarkName(request.TenantId, request.SessionId);

    /// <summary>How long a resume waits for a gate that is about to be stored before it answers 404.</summary>
    public static TimeSpan GateWait { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan GatePoll = TimeSpan.FromMilliseconds(50);

    // 2026-08-13 (engine-driven E2E, single-user mode-awareness): the API's
    // service-plane binding gives every caller the sole user's PERSONAL
    // tenant, but a single-user cycle dispatches its gates with an EMPTY
    // tenant — so the tenant-scoped name missed a gate that IS waiting. One
    // principal, two spellings: when the tenant-scoped lookup misses, try
    // the tenantless (platform-plane) name for the SAME session. SaaS gates
    // always carry their tenant, so the fallback name matches nothing
    // cross-tenant — and the session id itself is an unguessable per-gate uuidv7.
    private static async Task<(List<Elsa.Workflows.Runtime.Entities.StoredBookmark> Bookmarks, string Name)> FindGateAsync(
        IBookmarkStore bookmarkStore, ResumeRequest request, string name, CancellationToken ct)
    {
        var bookmarks = (await bookmarkStore
            .FindManyAsync(new BookmarkFilter { Name = name }, ct)
            .ConfigureAwait(false)).ToList();
        if (bookmarks.Count > 0 || string.IsNullOrWhiteSpace(request.TenantId))
            return (bookmarks, name);

        var tenantlessName = WaitForDocumentDecisionActivity.DecisionBookmarkName(null, request.SessionId);
        var tenantless = (await bookmarkStore
            .FindManyAsync(new BookmarkFilter { Name = tenantlessName }, ct)
            .ConfigureAwait(false)).ToList();
        return tenantless.Count > 0 ? (tenantless, tenantlessName) : (bookmarks, name);
    }

    public static async Task<IResult> Resume(
        [FromBody] ResumeRequest request,
        [FromServices] IBookmarkStore bookmarkStore,
        [FromServices] IWorkflowRuntime workflowRuntime,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] IKeyValueStore keyValues,
        CancellationToken ct,
        // The engine's distributed lock (PostgreSQL advisory locks in production); a lock in this
        // process when none is registered.
        [FromServices] IDistributedLockProvider? locks = null)
    {
        var logger = loggerFactory.CreateLogger("Tamma.ElsaServer.DocumentDecisionResume");

        if (request.SessionId == Guid.Empty)
            return Results.BadRequest(new { error = "sessionId is required" });

        // The name carries the caller's tenant + session. A caller in tenant A produces a name
        // keyed by tenant A and therefore can only ever resolve tenant A's gate.
        var name = BookmarkName(request);

        // The workflow publishes its acceptance request before it stores the gate's bookmark,
        // and the Orchestrator's rule-only answers (pre-gate escalation, spend cap) can arrive in
        // that gap. A 404 there reads as "already answered" and the decision is lost, so a gate
        // that is not there yet gets a short wait before the 404.
        var (bookmarks, foundName) = await FindGateAsync(bookmarkStore, request, name, ct).ConfigureAwait(false);
        var until = DateTime.UtcNow + GateWait;
        while (bookmarks.Count == 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(GatePoll, ct).ConfigureAwait(false);
            (bookmarks, foundName) = await FindGateAsync(bookmarkStore, request, name, ct).ConfigureAwait(false);
        }
        if (foundName != name)
        {
            logger.LogInformation(
                "Document-decision bookmark resolved via the tenantless fallback " +
                "({Tenantless}) — single-user gate dispatched without a tenant scope",
                foundName);
            name = foundName;
        }

        // Inject the payload using the EXACT keys the suspend-side callback reads
        // (WaitForDocumentDecisionActivity.ReadDecision).
        var input = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DecisionJson"] = request.DecisionJson ?? string.Empty,
            ["Feedback"] = request.Feedback ?? string.Empty,
            ["DeciderId"] = request.DeciderId ?? string.Empty,
            ["DeciderDisplay"] = request.DeciderDisplay ?? string.Empty,
            ["Channel"] = request.Channel ?? string.Empty,
            ["RulesReference"] = request.RulesReference ?? string.Empty,
        };

        // The name is unique per tenant+session; >1 match is an integrity violation, not a
        // "pick the first" situation. REFUSE rather than resume an arbitrary instance.
        if (bookmarks.Count > 1)
            return Ambiguous(logger, name, bookmarks.Count);

        // Review of #758 (rounds 2 and 3): the first answer for a gate is saved before anything resumes
        // it, under the gate's lock, and only that saved answer is delivered. A repeat of it is
        // acknowledged again; a different answer is refused (409). A gate that is not stored yet but is
        // expected (its request was just published) keeps the answer, and the gate takes it when it is
        // stored (ReconcileEarlyDocumentDecisionHandler, or EarlyDocumentDecisionSweep after a restart).
        var early = new EarlyDocumentDecisions(keyValues, locks);
        var gateName = bookmarks.Count == 1 ? name : await ExpectedNameAsync(early, request, name, ct).ConfigureAwait(false);
        if (gateName is null)
        {
            logger.LogWarning(
                "No suspended document-decision bookmark {Bookmark} — gate not waiting (already decided/advanced, wrong session, or wrong tenant)",
                name);
            return Results.NotFound(new
            {
                error = "bookmark_not_found",
                bookmark = name,
                detail = "No document decision is currently suspended for this session.",
            });
        }

        await using (await early.LockAsync(gateName, ct).ConfigureAwait(false))
        {
            if (request.Round is int answeredRound
                && await early.ExpectedRoundAsync(gateName, ct).ConfigureAwait(false) is int waitingRound
                && waitingRound != answeredRound)
            {
                logger.LogWarning(
                    "An answer for round {AnsweredRound} of document-decision gate {Bookmark} was refused: the gate is waiting on round {WaitingRound}",
                    answeredRound, gateName, waitingRound);
                return Results.NotFound(new
                {
                    error = "round_not_waiting",
                    bookmark = gateName,
                    detail = $"Round {answeredRound} of this decision is no longer waiting; the gate is waiting on round {waitingRound}.",
                });
            }

            switch (await early.SaveFirstAnswerAsync(gateName, input, ct).ConfigureAwait(false))
            {
                case EarlyDocumentDecisions.AnswerCheck.Same:
                    return Results.Accepted(value: new
                    {
                        resumed = false,
                        kept = true,
                        bookmark = gateName,
                        detail = "This answer was already received for this gate; it decides the gate once.",
                    });
                case EarlyDocumentDecisions.AnswerCheck.Different:
                    logger.LogWarning(
                        "A different answer for document-decision gate {Bookmark} was refused: the first answer received decides it",
                        gateName);
                    return Results.Conflict(new
                    {
                        error = "another_answer_received",
                        bookmark = gateName,
                        detail = "A different answer was already received for this gate; only the first answer decides it.",
                    });
            }

            if (bookmarks.Count == 0)
            {
                // The gate may have been stored while this answer was being saved; if the handler ran
                // before the answer was saved it found nothing, so resume here.
                (bookmarks, foundName) = await FindGateAsync(bookmarkStore, request, gateName, ct).ConfigureAwait(false);
                if (bookmarks.Count == 0)
                {
                    logger.LogInformation(
                        "Document-decision gate {Bookmark} is not stored yet; the decision is kept and delivered when it is",
                        gateName);
                    return Results.Accepted(value: new
                    {
                        resumed = false,
                        kept = true,
                        bookmark = gateName,
                        detail = "The gate is about to wait; the decision is kept and delivered when it does.",
                    });
                }
                if (bookmarks.Count > 1)
                    return Ambiguous(logger, foundName, bookmarks.Count);
            }
            name = gateName;
        }

        var bookmark = bookmarks[0];

        var client = await workflowRuntime
            .CreateClientAsync(bookmark.WorkflowInstanceId, ct)
            .ConfigureAwait(false);

        // See ResumeGuard: never resume before the stored state can continue the bookmark.
        if (!await ResumeGuard.WaitUntilResumableAsync(client, bookmark.Id, ct).ConfigureAwait(false))
            return ResumeGuard.NotReady(bookmark.Name ?? bookmark.Id);

        await client.RunInstanceAsync(
            new RunWorkflowInstanceRequest
            {
                BookmarkId = bookmark.Id,
                // This request's answer is the gate's saved first answer (checked above).
                Input = EarlyDocumentDecisions.AsInput(input),
            },
            ct).ConfigureAwait(false);

        logger.LogInformation(
            "Resumed document-decision gate {Bookmark} (instance {InstanceId}) channel={Channel} decider={Decider}",
            name, bookmark.WorkflowInstanceId, request.Channel, request.DeciderId ?? "unknown");

        return Results.Ok(new
        {
            resumed = true,
            bookmark = name,
            workflowInstanceId = bookmark.WorkflowInstanceId,
        });
    }

    private static async Task<string?> ExpectedNameAsync(
        EarlyDocumentDecisions early, ResumeRequest request, string name, CancellationToken ct)
    {
        if (await early.IsExpectedAsync(name, ct).ConfigureAwait(false))
            return name;
        if (string.IsNullOrWhiteSpace(request.TenantId))
            return null;
        var tenantless = WaitForDocumentDecisionActivity.DecisionBookmarkName(null, request.SessionId);
        return await early.IsExpectedAsync(tenantless, ct).ConfigureAwait(false) ? tenantless : null;
    }

    private static IResult Ambiguous(ILogger logger, string name, int count)
    {
        logger.LogError(
            "Ambiguous document-decision bookmark {Bookmark}: {Count} live instances — refusing to resume an arbitrary one",
            name, count);
        return Results.Conflict(new
        {
            error = "ambiguous_bookmark",
            bookmark = name,
            count,
            detail = "Multiple workflow instances are waiting on this decision bookmark; refusing to resume an arbitrary one.",
        });
    }
}
