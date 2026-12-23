using Elsa.KeyValues.Contracts;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Activities.Documents;

/// <summary>
/// Story 39-8 (AC4) — the ONE generic document-decision gate. Suspends any
/// lifecycle on a tenant-folded, unguessable bookmark until the orchestrator (or
/// the human the orchestrator assigned) supplies a decision, then surfaces that
/// decision — mapped onto 39-5's <see cref="AcceptanceDecision"/> — as a typed
/// outcome the flowchart branches on. It generalizes the five proven per-workflow
/// resume gates (<c>WaitForDesignApprovalActivity</c> et al.) into a single reuse:
/// the 39-6 ACCEPT stage registers THIS gate regardless of who the orchestrator
/// routes the decision to (self-decision and assigned-human decision resume it
/// identically — the decider varies, the gate does not).
///
/// <para><b>SECURITY (IDOR)</b> — the bookmark name folds in the tenant id (the
/// design/merge-gate posture, <see cref="DecisionBookmarkName"/> →
/// <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/>). A resume caller
/// scoped to tenant A computes a name keyed by tenant A, so it can NEVER resolve
/// tenant B's gate; a cross-tenant attempt simply 404s. The session id is itself an
/// unguessable 128-bit decision-session Guid (39-6 mints it at Init), so within a
/// tenant the name is unguessable too.</para>
///
/// <para><b>D8 — no SLA timer.</b> Unlike the design/escalation gates, NO
/// <c>DelayFor</c> timeout is armed: suspended-on-bookmark is a legal resumability
/// posture (39-10), the orchestrator/Task-View liveness policy belongs to
/// 39-17/39-19, and a silent timeout would be a decision nobody took. The
/// <c>DelayFor</c> pattern (see <c>WaitForDesignApprovalActivity</c>) is the
/// retrofit seam if that policy ever arrives.</para>
///
/// <para><b>Pending is explicit.</b> The wait is indefinite on purpose, so it is made
/// visible instead of silent: the instance output carries <c>status = "pending"</c> (plus
/// the decision session) while suspended; <c>APPROVAL.REQUESTED</c> advertises how to act on
/// it (resume through the document-decision endpoint; cancel by resuming with a
/// <c>reject</c> decision, which ends the lifecycle at its rejected terminal); and a durable
/// <c>DelayFor</c> reminder (<see cref="ReminderConfigKey"/>, default
/// <see cref="DefaultReminderMinutes"/>) emits <c>APPROVAL.REMINDER.SENT</c> and re-arms with
/// back-off (<see cref="WaitReminders"/>: at least an hour, doubling, at most a week). A
/// reminder never decides anything.</para>
///
/// <para><b>Events (D3).</b> The gate emits both <c>APPROVAL.*</c> events itself,
/// via <see cref="TammaEventEmitter"/> → the durable <c>EventDrain</c>:
/// <c>APPROVAL.REQUESTED</c> at <see cref="Execute"/> (request+suspend is one
/// atomic site), <c>APPROVAL.PROVIDED</c> at the resume callback. Emitting inside
/// the engine (not the endpoint) keeps the events on the durable drain with full
/// workflow tag context and keeps the endpoint a thin resume seam.</para>
/// </summary>
[Activity(
    "Tamma.Documents",
    "Wait For Document Decision",
    "Suspend any lifecycle until a document decision (accept/request-revision/reject/escalate) is injected on the tenant-folded bookmark",
    Kind = ActivityKind.Task
)]
[FlowNode("Accept", "RequestRevision", "Reject", "Escalate")]
public class WaitForDocumentDecisionActivity : Activity
{
    /// <summary>Config key: minutes between reminders for a pending decision.</summary>
    public const string ReminderConfigKey = "Documents:DecisionReminderMinutes";

    /// <summary>Default reminder interval (24h).</summary>
    public const int DefaultReminderMinutes = 1440;

    /// <summary>Instance output status while the decision is outstanding.</summary>
    public const string StatusPending = "pending";

    /// <summary>The decision kind that cancels a pending decision (ends at the rejected terminal).</summary>
    public const string CancelDecisionKind = "reject";

    private readonly ILogger<WaitForDocumentDecisionActivity>? _logger;

    /// <summary>Decision-session id (39-6 mints it at Init) — the unguessable bookmark scope.</summary>
    [Input(Description = "Decision-session id (bookmark scoping)")]
    public Input<Guid> SessionId { get; set; } = default!;

    /// <summary>Tenant id (GUID string or empty for single-user). Folded into the bookmark
    /// name so a cross-tenant resume can never resolve this gate.</summary>
    [Input(Description = "Tenant id (bookmark scoping — prevents cross-tenant resume/IDOR)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    /// <summary>D4 — ISO-8601 timestamp the accept stage stamped when it built the request;
    /// REQUIRED. The callback runs on a rehydrated activity (Execute-time locals are gone),
    /// so <c>durationMs</c> is computed off this re-read input, not activity-instance state.</summary>
    [Input(Description = "Minutes to wait for a decision before escalating as decision-expired (empty = wait with reminders, never expire)")]
    public Input<int?> ExpireAfterMinutes { get; set; } = new((int?)null);

    /// <summary>Whether the acceptance request reached the decider (the publish step's report).
    /// False ends the wait at once on the Escalate edge (<c>request-undelivered</c>).</summary>
    [Input(Description = "True when the acceptance request was delivered; false escalates at once")]
    public Input<bool> RequestDelivered { get; set; } = new(true);

    [Input(Description = "Why the acceptance request was not delivered")]
    public Input<string?> DeliveryError { get; set; } = new((string?)null);

    [Input(Description = "The kind of delivery failure (no-tenant, refused, unreachable, publisher-error)")]
    public Input<string?> DeliveryFailure { get; set; } = new((string?)null);

    [Input(Description = "ISO-8601 UTC time the acceptance request was published (durationMs basis)")]
    public Input<string> RequestedAtUtc { get; set; } = default!;

    /// <summary>D7 — the resolved-rules summary (source+version+autonomy) the decision is made
    /// under; stamped by the server into both REQUESTED and PROVIDED so orchestrator decisions
    /// are auditable without trusting the orchestrator's self-report.</summary>
    [Input(Description = "Resolved acceptance-rules reference (source+version+autonomy summary)")]
    public Input<string?> RulesReference { get; set; } = new((string?)null);

    [Input(Description = "Issue / requirement id (tag threading)")]
    public Input<string?> IssueId { get; set; } = new((string?)null);

    [Input(Description = "Full name of the repository the document is about (owner/repo), when there is one")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Document id under decision (tag threading)")]
    public Input<string?> DocumentId { get; set; } = new((string?)null);

    [Input(Description = "Document type key (tag threading)")]
    public Input<string?> DocumentType { get; set; } = new((string?)null);

    [Input(Description = "Correlation id (tag threading)")]
    public Input<string?> CorrelationId { get; set; } = new((string?)null);

    /// <summary>The serialized 39-5 <see cref="AcceptanceDecision"/> (canonical form).</summary>
    [Output(Description = "Serialized AcceptanceDecision (39-5)")]
    public Output<string> DecisionJson { get; set; } = default!;

    [Output(Description = "Decider feedback / notes")]
    public Output<string?> Feedback { get; set; } = default!;

    [Output(Description = "Server-derived decider identity")]
    public Output<string?> DeciderId { get; set; } = default!;

    [Output(Description = "Transport channel the decision arrived on (orchestrator|user|api)")]
    public Output<string> Channel { get; set; } = default!;

    [Output(Description = "Time-to-decision in milliseconds (denormalized)")]
    public Output<long> DurationMs { get; set; } = default!;

    [Input(Description = "The revision round the acceptance request asks about (AcceptanceRequest.RoundsUsed)")]
    public Input<int?> Round { get; set; } = new((int?)null);

    [JsonConstructor]
    public WaitForDocumentDecisionActivity() { }

    public WaitForDocumentDecisionActivity(ILogger<WaitForDocumentDecisionActivity> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// D2 — the SINGLE canonical decision-bookmark name
    /// (<c>document-decision-{tenant}-{session}</c>). Shared by the suspend side
    /// (<see cref="Execute"/>) and the resume side
    /// (<c>DocumentDecisionResumeEndpoint</c>) so the two match byte-for-byte. The
    /// tenant segment is normalised via the SAME
    /// <see cref="WaitForMergeApprovalActivity.NormalizeSegment"/> transform on both
    /// sides so the names always agree.
    /// </summary>
    public static string DecisionBookmarkName(string? tenantId, Guid sessionId)
        => LifecycleBookmarks.ForDecisionSession(tenantId, sessionId);

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var sessionId = SessionId.Get(context);
        var tenantId = TenantId.GetOrDefault(context);
        var requestedAtUtc = RequestedAtUtc.Get(context);

        // D4 — fail LOUD if the durationMs basis is missing/unparseable, rather than
        // silently emitting a meaningless duration on resume.
        if (string.IsNullOrWhiteSpace(requestedAtUtc) || !TryParseIso(requestedAtUtc, out _))
        {
            throw new TammaError(
                "DOCUMENT.DECISION.MISSING_REQUESTED_AT",
                $"WaitForDocumentDecisionActivity requires a valid ISO-8601 RequestedAtUtc; got '{requestedAtUtc}'.",
                new Dictionary<string, object?> { ["requestedAtUtc"] = requestedAtUtc, ["sessionId"] = sessionId },
                retryable: false,
                severity: TammaErrorSeverity.High);
        }

        // A request nobody received cannot be answered: escalate now, loudly, instead of waiting.
        if (!RequestDelivered.GetOrDefault(context))
        {
            await OnUndeliveredAsync(context, sessionId, tenantId, requestedAtUtc);
            return;
        }

        var bookmarkName = DecisionBookmarkName(tenantId, sessionId);

        // APPROVAL.REQUESTED — request+suspend is one atomic site (D3). channel is always
        // orchestrator (D6 — every request routes to the orchestrator).
        TammaEventEmitter.Emit(context, this, _logger, WithRepository(context, BuildRequestedEvent(
            sessionId, tenantId,
            IssueId.GetOrDefault(context), DocumentId.GetOrDefault(context), DocumentType.GetOrDefault(context),
            CorrelationId.GetOrDefault(context), RulesReference.GetOrDefault(context), requestedAtUtc)));

        _logger?.LogInformation(
            "Waiting for document decision: bookmark={BookmarkName} for session {SessionId}",
            bookmarkName, sessionId);

        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = bookmarkName,
            Callback = OnDecisionReceivedAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });

        MarkPending(context, sessionId);
        ArmReminder(context);
    }

    /// <summary>
    /// Minutes until reminder number <paramref name="sent"/>: the configured interval (default
    /// 24h), doubling per reminder, floored at an hour and capped at a week
    /// (<see cref="WaitReminders"/>). Pure; exposed for tests.
    /// </summary>
    public static int ReminderDelayMinutes(int? configured, int sent)
        => WaitReminders.NextDelayMinutes(configured ?? DefaultReminderMinutes, sent);

    private static void MarkPending(ActivityExecutionContext context, Guid sessionId)
    {
        var output = context.WorkflowExecutionContext.Output;
        output["status"] = StatusPending;
        output["pendingDecisionSessionId"] = sessionId.ToString();
    }

    private const string ExpiryWakeKey = "tamma:wait:expiryWake";

    private void ArmReminder(ActivityExecutionContext context)
    {
        var configuration = context.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        var raw = configuration?[ReminderConfigKey];
        var reminder = ReminderDelayMinutes(int.TryParse(raw, out var m) ? m : null, WaitReminders.Sent(context));
        var elapsed = TryParseIso(RequestedAtUtc.Get(context), out var requestedAt)
            ? Math.Max(0, (DateTimeOffset.UtcNow - requestedAt).TotalMinutes) : 0;
        var (minutes, isExpiry) = NextWake(reminder, ExpireAfterMinutes.GetOrDefault(context), elapsed);
        // The timer that fires next is either a reminder or the end of the window; record which,
        // so the end is not lost to clock skew between scheduling and firing.
        context.Properties[ExpiryWakeKey] = isExpiry;
        context.DelayFor(TimeSpan.FromMinutes(minutes), OnReminderAsync);
    }

    /// <summary>
    /// Story 41-22 (review M6) — minutes to the next timer and whether it is the end of the
    /// decision window: the next reminder, or the end of an <paramref name="expireAfterMinutes"/>
    /// window if that comes first (at least a minute). No window → always the reminder.
    /// </summary>
    public static (int Minutes, bool IsExpiry) NextWake(int reminderMinutes, int? expireAfterMinutes, double elapsedMinutes)
    {
        if (expireAfterMinutes is not int window || window <= 0)
            return (reminderMinutes, false);
        var remaining = (int)Math.Ceiling(window - elapsedMinutes);
        return remaining <= reminderMinutes ? (Math.Max(1, remaining), true) : (reminderMinutes, false);
    }

    /// <summary>The decision an expired window stands for: an escalation, never an accept or a
    /// reject (nobody decided).</summary>
    public static AcceptanceDecision.Escalate ExpiredDecision(int expireAfterMinutes)
        => new(AcceptanceEscalationReason.DecisionExpired,
            $"no decision within {expireAfterMinutes} minutes");

    /// <summary>Review of #758 (rounds 2 and 3): the gate is answered, expired or never waited, so no
    /// answer is expected any more and the saved first answer is cleared; a late duplicate then gets
    /// the usual 404.</summary>
    private async ValueTask ForgetEarlyDecisionAsync(ActivityExecutionContext context, string? tenantId, Guid sessionId)
    {
        var name = DecisionBookmarkName(tenantId, sessionId);
        try
        {
            await new EarlyDocumentDecisions(
                    context.GetRequiredService<IKeyValueStore>(), context.GetService<Medallion.Threading.IDistributedLockProvider>())
                .ForgetAsync(name, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Could not clear the expected-decision mark for gate {Bookmark}", name);
        }
    }

    /// <summary>The window ended: record it and leave on the Escalate edge (decision-expired).</summary>
    private async ValueTask OnExpiredAsync(ActivityExecutionContext context)
    {
        await ForgetEarlyDecisionAsync(context, TenantId.GetOrDefault(context), SessionId.Get(context));
        var window = ExpireAfterMinutes.GetOrDefault(context) ?? 0;
        var sessionId = SessionId.Get(context);
        TammaEventEmitter.Emit(context, this, _logger, WithRepository(context, BuildExpiredEvent(
            sessionId, TenantId.GetOrDefault(context),
            IssueId.GetOrDefault(context), DocumentId.GetOrDefault(context), DocumentType.GetOrDefault(context),
            CorrelationId.GetOrDefault(context), RequestedAtUtc.Get(context), window)));
        _logger?.LogWarning("Document decision for session {SessionId} expired after {Minutes} minutes", sessionId, window);

        var decision = ExpiredDecision(window);
        context.Set(DecisionJson, JsonSerializer.Serialize<AcceptanceDecision>(decision, SerializerOptions));
        context.Set(Feedback, decision.Detail);
        context.Set(DeciderId, (string?)null);
        context.Set(Channel, "orchestrator");
        context.Set(DurationMs, ComputeDurationMs(RequestedAtUtc.Get(context)));
        context.WorkflowExecutionContext.Output.Remove("pendingDecisionSessionId");
        await context.CompleteActivityWithOutcomesAsync("Escalate");
    }

    /// <summary>The decision an undelivered request stands for: an escalation (nobody was asked).</summary>
    public static AcceptanceDecision.Escalate UndeliveredDecision(string? detail)
        => new(AcceptanceEscalationReason.RequestUndelivered,
            string.IsNullOrWhiteSpace(detail) ? "the acceptance request was not delivered" : detail);

    /// <summary>The request was not delivered: record it and leave on the Escalate edge.</summary>
    private async ValueTask OnUndeliveredAsync(
        ActivityExecutionContext context, Guid sessionId, string? tenantId, string requestedAtUtc)
    {
        await ForgetEarlyDecisionAsync(context, tenantId, sessionId);
        var decision = UndeliveredDecision(DeliveryError.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, _logger, WithRepository(context, BuildRequestFailedEvent(
            sessionId, tenantId,
            IssueId.GetOrDefault(context), DocumentId.GetOrDefault(context), DocumentType.GetOrDefault(context),
            CorrelationId.GetOrDefault(context), requestedAtUtc, decision.Detail, DeliveryFailure.GetOrDefault(context))));
        _logger?.LogError("Acceptance request for session {SessionId} was not delivered; escalating: {Detail}",
            sessionId, decision.Detail);

        context.Set(DecisionJson, JsonSerializer.Serialize<AcceptanceDecision>(decision, SerializerOptions));
        context.Set(Feedback, decision.Detail);
        context.Set(DeciderId, (string?)null);
        context.Set(Channel, "orchestrator");
        context.Set(DurationMs, 0L);
        await context.CompleteActivityWithOutcomesAsync("Escalate");
    }

    /// <summary>
    /// Durable reminder: the decision is still pending. Re-announces it and re-arms the next
    /// reminder. Does not complete the activity — only a decision does.
    /// </summary>
    private ValueTask OnReminderAsync(ActivityExecutionContext context)
    {
        if (context.Properties.TryGetValue(ExpiryWakeKey, out var expiry) && expiry is true)
            return OnExpiredAsync(context);

        var sessionId = SessionId.Get(context);
        var tenantId = TenantId.GetOrDefault(context);
        WaitReminders.MarkSent(context);
        TammaEventEmitter.Emit(context, this, _logger, WithRepository(context, BuildReminderEvent(
            sessionId, tenantId,
            IssueId.GetOrDefault(context), DocumentId.GetOrDefault(context), DocumentType.GetOrDefault(context),
            CorrelationId.GetOrDefault(context), RequestedAtUtc.Get(context))));

        _logger?.LogInformation("Document decision still pending for session {SessionId}; reminder sent", sessionId);

        // The decision bookmark stays armed (a timer resume does not burn it); only the
        // next reminder needs scheduling.
        MarkPending(context, sessionId);
        ArmReminder(context);
        return ValueTask.CompletedTask;
    }

    /// <summary>External resume path: the decision was injected. Reads it (fail-closed on
    /// garbage, D5), computes <c>durationMs</c> off the re-read <see cref="RequestedAtUtc"/>,
    /// emits <c>APPROVAL.PROVIDED</c>, sets the outputs, and completes on the decision-kind
    /// outcome.</summary>
    private async ValueTask OnDecisionReceivedAsync(ActivityExecutionContext context)
    {
        await ForgetEarlyDecisionAsync(context, TenantId.GetOrDefault(context), SessionId.Get(context));
        var read = ReadDecision(context.WorkflowInput);

        var requestedAtUtc = RequestedAtUtc.Get(context);
        var durationMs = ComputeDurationMs(requestedAtUtc);

        // D7 — the authoritative rules reference is the server-stamped activity input, not the
        // resume echo, so orchestrator decisions stay auditable.
        var rulesReference = RulesReference.GetOrDefault(context);

        _logger?.LogInformation(
            "Document decision resumed: kind={Kind} channel={Channel} decider={Decider} durationMs={Duration}",
            read.DecisionKind, read.Channel, read.DeciderId ?? "<none>", durationMs);

        TammaEventEmitter.Emit(context, this, _logger, WithRepository(context, BuildProvidedEvent(
            SessionId.Get(context), TenantId.GetOrDefault(context),
            IssueId.GetOrDefault(context), DocumentId.GetOrDefault(context), DocumentType.GetOrDefault(context),
            CorrelationId.GetOrDefault(context), rulesReference, read, durationMs, Round.GetOrDefault(context))));

        context.Set(DecisionJson, read.DecisionJson);
        context.Set(Feedback, read.Feedback);
        context.Set(DeciderId, read.DeciderId);
        context.Set(Channel, read.Channel);
        context.Set(DurationMs, durationMs);

        await context.CompleteActivityWithOutcomesAsync(read.Outcome);
    }

    // -----------------------------------------------------------------------
    // Pure read-back + mapping (exposed for unit testing)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Pure read-back of the injected decision from the bookmark resume input (D5). The
    /// serialized 39-5 <see cref="AcceptanceDecision"/> is deserialized polymorphically;
    /// an unparseable / missing <c>DecisionJson</c> FAIL-CLOSES to
    /// <c>Escalate(AcceptorJudgment, "unreadable decision payload")</c> — the
    /// serializing-dispatcher lesson (#15/#437): never mis-branch on garbage while returning
    /// 200. Scalar fields are read via <c>.ToString()</c> (serialization-tolerant).
    /// </summary>
    public static DecisionReadResult ReadDecision(IDictionary<string, object> input)
    {
        var decisionJson = input.TryGetValue("DecisionJson", out var dj) ? dj?.ToString() : null;
        var feedback = input.TryGetValue("Feedback", out var f) ? f?.ToString() : null;
        var deciderId = input.TryGetValue("DeciderId", out var di) ? di?.ToString() : null;
        var deciderDisplay = input.TryGetValue("DeciderDisplay", out var dd) ? dd?.ToString() : null;
        var channel = input.TryGetValue("Channel", out var ch) ? ch?.ToString() : null;
        var rulesReference = input.TryGetValue("RulesReference", out var rr) ? rr?.ToString() : null;

        var decision = ParseDecisionFailClosed(decisionJson);
        var outcome = OutcomeFor(decision);
        var kind = KindWireFor(decision);

        // Re-serialize the (possibly fail-closed) decision to the canonical form so the
        // downstream 39-6 guardrail always reads a valid AcceptanceDecision, never the raw
        // client string.
        var canonicalJson = JsonSerializer.Serialize<AcceptanceDecision>(decision, SerializerOptions);

        return new DecisionReadResult(
            Decision: decision,
            DecisionJson: canonicalJson,
            Outcome: outcome,
            DecisionKind: kind,
            Feedback: feedback,
            DeciderId: deciderId,
            DeciderDisplay: deciderDisplay,
            Channel: string.IsNullOrWhiteSpace(channel) ? "orchestrator" : channel,
            RulesReference: rulesReference);
    }

    /// <summary>Deserialize the injected decision; ANY failure (null/empty/garbage/unknown
    /// kind) fail-closes to <c>Escalate(AcceptorJudgment)</c> (D5).</summary>
    private static AcceptanceDecision ParseDecisionFailClosed(string? decisionJson)
    {
        if (!string.IsNullOrWhiteSpace(decisionJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AcceptanceDecision>(decisionJson, SerializerOptions);
                // Only the wait itself may say the window expired or the request never arrived (it
                // also emits the matching event). A decider sending either reason on the resume
                // route is read as escalating on its own judgment, as on the decision routes.
                if (parsed is AcceptanceDecision.Escalate escalate
                    && AcceptanceEscalationReasonExtensions.FromDeciderWire(escalate.Reason.ToWire()) != escalate.Reason)
                    return escalate with { Reason = AcceptanceEscalationReason.AcceptorJudgment };
                if (parsed is not null) return parsed;
            }
            catch (JsonException)
            {
                // fall through to fail-closed escalation
            }
        }

        return new AcceptanceDecision.Escalate(
            AcceptanceEscalationReason.AcceptorJudgment,
            "unreadable decision payload");
    }

    /// <summary>Map an <see cref="AcceptanceDecision"/> onto its flowchart outcome edge.</summary>
    public static string OutcomeFor(AcceptanceDecision decision) => decision switch
    {
        AcceptanceDecision.Accept => "Accept",
        AcceptanceDecision.RequestRevision => "RequestRevision",
        AcceptanceDecision.Reject => "Reject",
        AcceptanceDecision.Escalate => "Escalate",
        _ => "Escalate",
    };

    /// <summary>The wire <c>kind</c> discriminator for an <see cref="AcceptanceDecision"/>.</summary>
    public static string KindWireFor(AcceptanceDecision decision) => decision switch
    {
        AcceptanceDecision.Accept => "accept",
        AcceptanceDecision.RequestRevision => "request-revision",
        AcceptanceDecision.Reject => "reject",
        AcceptanceDecision.Escalate => "escalate",
        _ => "escalate",
    };

    private long ComputeDurationMs(string? requestedAtUtc)
    {
        if (TryParseIso(requestedAtUtc, out var requestedAt))
        {
            var ms = (long)(DateTimeOffset.UtcNow - requestedAt).TotalMilliseconds;
            return ms < 0 ? 0 : ms;
        }
        return 0;
    }

    private static bool TryParseIso(string? value, out DateTimeOffset parsed)
        => DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed);

    // -----------------------------------------------------------------------
    // Pure event builders (exposed for unit testing the tag/data mapping)
    // -----------------------------------------------------------------------

    /// <summary>Who may read the request and decide on it follows this repository.</summary>
    private TammaEvent WithRepository(ActivityExecutionContext context, TammaEvent evt) =>
        DocumentEvents.TagRepository(evt, Repository.GetOrDefault(context));

    public static TammaEvent BuildRequestedEvent(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType,
        string? correlationId, string? rulesReference, string requestedAtUtc)
    {
        var tags = BuildApprovalTags(sessionId, tenantId, issueId, documentId, documentType, correlationId);

        var data = new Dictionary<string, object?>
        {
            ["channel"] = "orchestrator",
            ["requestedAtUtc"] = requestedAtUtc,
            // Explicit pending: the wait has no deadline, so say what can be done about it.
            ["status"] = StatusPending,
            ["resumeWith"] = "document-decision",
            ["cancelWithDecisionKind"] = CancelDecisionKind,
        };
        if (!string.IsNullOrWhiteSpace(rulesReference)) data["rulesReference"] = rulesReference;

        return new TammaEvent
        {
            EventType = ApprovalEvents.Requested,
            Status = ApprovalEvents.StatusForEvent(ApprovalEvents.Requested),
            Tags = tags,
            Data = data,
        };
    }

    public static TammaEvent BuildRequestFailedEvent(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType,
        string? correlationId, string requestedAtUtc, string? detail, string? failure = null)
    {
        var tags = BuildApprovalTags(sessionId, tenantId, issueId, documentId, documentType, correlationId);
        var data = new Dictionary<string, object?>
        {
            ["channel"] = "orchestrator",
            ["status"] = "undelivered",
            // no-tenant / refused / unreachable / publisher-error: kept apart for diagnosis.
            ["failure"] = string.IsNullOrWhiteSpace(failure) ? "unknown" : failure,
            ["requestedAtUtc"] = requestedAtUtc,
            ["outcome"] = DocumentLifecycleOutcome.RequestUndelivered.ToWire(),
            ["detail"] = detail ?? "",
        };
        return new TammaEvent
        {
            EventType = ApprovalEvents.RequestFailed,
            Status = ApprovalEvents.StatusForEvent(ApprovalEvents.RequestFailed),
            Tags = tags,
            Data = data,
        };
    }

    public static TammaEvent BuildReminderEvent(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType,
        string? correlationId, string requestedAtUtc)
    {
        var tags = BuildApprovalTags(sessionId, tenantId, issueId, documentId, documentType, correlationId);
        var data = new Dictionary<string, object?>
        {
            ["status"] = StatusPending,
            ["requestedAtUtc"] = requestedAtUtc,
            ["resumeWith"] = "document-decision",
            ["cancelWithDecisionKind"] = CancelDecisionKind,
        };
        return new TammaEvent
        {
            EventType = ApprovalEvents.ReminderSent,
            Status = ApprovalEvents.StatusForEvent(ApprovalEvents.ReminderSent),
            Tags = tags,
            Data = data,
        };
    }

    public static TammaEvent BuildExpiredEvent(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType,
        string? correlationId, string requestedAtUtc, int expireAfterMinutes)
    {
        var tags = BuildApprovalTags(sessionId, tenantId, issueId, documentId, documentType, correlationId);
        var data = new Dictionary<string, object?>
        {
            ["status"] = "expired",
            ["requestedAtUtc"] = requestedAtUtc,
            ["expireAfterMinutes"] = expireAfterMinutes,
            ["outcome"] = DocumentLifecycleOutcome.DecisionExpired.ToWire(),
        };
        return new TammaEvent
        {
            EventType = ApprovalEvents.DecisionExpired,
            Status = ApprovalEvents.StatusForEvent(ApprovalEvents.DecisionExpired),
            Tags = tags,
            Data = data,
        };
    }

    public static TammaEvent BuildProvidedEvent(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType,
        string? correlationId, string? rulesReference,
        DecisionReadResult read, long durationMs, int? round = null)
    {
        var tags = BuildApprovalTags(sessionId, tenantId, issueId, documentId, documentType, correlationId);

        var data = new Dictionary<string, object?>
        {
            ["channel"] = read.Channel,
            ["decisionKind"] = read.DecisionKind,
            ["durationMs"] = durationMs,
        };
        if (!string.IsNullOrWhiteSpace(read.DeciderId)) data["deciderId"] = read.DeciderId;
        if (!string.IsNullOrWhiteSpace(read.DeciderDisplay)) data["deciderDisplay"] = read.DeciderDisplay;
        // The Orchestrator's decision is named by the message that asked for it; its short reason is saved with that message.
        if (read.Channel == "orchestrator" && round is int answered && ApprovalEvents.ParseTenantId(tenantId) is Guid tenant)
            data["decisionId"] = EngineChannelPublisher.AcceptanceRequestMessageId(tenant, sessionId, answered).ToString("D");
        // A person's own words are kept. The Orchestrator's are the model's.
        if (!string.IsNullOrWhiteSpace(read.Feedback) && read.Channel != "orchestrator") data["feedback"] = read.Feedback;
        if (!string.IsNullOrWhiteSpace(rulesReference)) data["rulesReference"] = rulesReference;

        return new TammaEvent
        {
            EventType = ApprovalEvents.Provided,
            Status = ApprovalEvents.StatusForEvent(ApprovalEvents.Provided),
            Tags = tags,
            Data = data,
        };
    }

    private static Dictionary<string, object?> BuildApprovalTags(
        Guid sessionId, string? tenantId,
        string? issueId, string? documentId, string? documentType, string? correlationId)
    {
        var tags = new Dictionary<string, object?> { ["sessionId"] = sessionId.ToString() };
        if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId;
        if (!string.IsNullOrWhiteSpace(documentId)) tags["documentId"] = documentId;
        if (!string.IsNullOrWhiteSpace(documentType)) tags["documentType"] = documentType;
        if (!string.IsNullOrWhiteSpace(correlationId)) tags["correlationId"] = correlationId;
        if (ApprovalEvents.ParseTenantId(tenantId) is Guid t) tags["tenantId"] = t.ToString("D");
        return tags;
    }

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Pure result of <see cref="ReadDecision"/> — the parsed decision plus the
    /// server-derived passthrough fields the callback stamps into the audit trail.</summary>
    public sealed record DecisionReadResult(
        AcceptanceDecision Decision,
        string DecisionJson,
        string Outcome,
        string DecisionKind,
        string? Feedback,
        string? DeciderId,
        string? DeciderDisplay,
        string Channel,
        string? RulesReference);
}
