using System.Text.Json;
using Tamma.Core.Actions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Actions;

/// <summary>
/// Story 43-5 (AC13, D11) — the ONE audit event family for the autonomy gate,
/// on the <c>AcceptanceRulesEventsService</c> template (const type strings,
/// tags, <c>{workflowVersion, eventSource}</c> metadata, swallowing try/catch)
/// with TWO deliberate deviations:
///
/// <list type="bullet">
/// <item><b>Denials under enforcement are NOT swallowed</b> — a block with no
/// audit row is a compliance hole, so <c>.DENIED</c> / <c>.REQUIRES_HUMAN</c>
/// emission failures rethrow when the decision was enforced.</item>
/// <item><b><c>.ALLOWED</c> is volume-gated</b>: emitted only when the
/// resolution's provenance is NOT <c>system-default</c> — otherwise a 40-call
/// tool loop writes 40 rows saying "nothing happened". (The plan's "or
/// Enforced" arm is dropped: under epic D1 enforce DEFAULTS to true, so that
/// arm would have defeated the volume gate entirely.)</item>
/// </list>
///
/// <para>The C# type is named <c>ActionGateEventsService</c> — the one
/// deliberate exception to the <c>AutonomyGate*</c> naming rule — because the
/// <c>ACTION.GATE.*</c> strings are wire values consumed by dashboards, and
/// <c>AUTONOMY.GATE.*</c> would be a second name for the same thing. Appends
/// go DIRECTLY through <see cref="IEventRepository"/>: <c>TammaEventEmitter</c>
/// structurally requires an <c>ActivityExecutionContext</c> and the tool loop
/// runs inside a blocking HTTP request.</para>
/// </summary>
public sealed class ActionGateEventsService
{
    public const string AllowedType = "ACTION.GATE.ALLOWED";
    public const string RequiresHumanType = "ACTION.GATE.REQUIRES_HUMAN";
    public const string DeniedType = "ACTION.GATE.DENIED";
    public const string AuthorizedType = "ACTION.GATE.AUTHORIZED";
    public const string AuthorizationDeniedType = "ACTION.GATE.AUTHORIZATION_DENIED";
    public const string PrincipalUnresolvedType = "ACTION.GATE.PRINCIPAL_UNRESOLVED";
    public const string EvaluationFailedType = "ACTION.GATE.EVALUATION_FAILED";
    public const string AssignmentChangedType = "ACTION.GATE.ASSIGNMENT_CHANGED";

    /// <summary>Story 43-14 (AC8, D9) — a workflow approval MINTED a
    /// correlation-standing grant. Carries actor, workflow instance, chain, scope,
    /// correlation and the target set, so a human's "yes" and the grants it
    /// produced are one auditable fact.</summary>
    public const string GrantMintedType = "ACTION.GATE.GRANT_MINTED";

    /// <summary>
    /// F11 — ONE row per decision that the break-glass override let through a
    /// degraded read instead of failing closed. Distinct type, not a tag on
    /// <see cref="AllowedType"/>: "an operator suspended the fail-closed posture
    /// and this specific action proceeded because of it" is the fact a reviewer
    /// after the outage needs to select on, and it must not be lost inside the
    /// allow stream or filtered out by the volume gate.
    /// </summary>
    public const string BreakGlassBypassType = "ACTION.GATE.BREAK_GLASS_BYPASS";

    /// <summary>
    /// A denied tool call asked a person for approval (ported from Tamma Desktop's approval
    /// record, tamma-desktop #552). Carries what was asked (the command with secrets hidden),
    /// the step, the role, the dial, the level the action needs and the gate's reason, tagged
    /// with the authorization id so the answer joins it.
    /// </summary>
    public const string ApprovalRequestedType = "ACTION.GATE.APPROVAL_REQUESTED";

    /// <summary>
    /// A person answered an approval request, granted or denied. Carries who answered and
    /// how long the ask waited (request to answer, in milliseconds).
    /// </summary>
    public const string AuthorizationDecidedType = "ACTION.GATE.AUTHORIZATION_DECIDED";

    /// <summary>An above-the-dial tool call was answered from a person's remembered answer, with no ask.</summary>
    public const string AnsweredFromMemoryType = "ACTION.GATE.ANSWERED_FROM_MEMORY";

    /// <summary>
    /// How long each tool-call answer of one model turn took and who gave it: <c>rules</c>
    /// (the dial allows it), <c>break_glass</c> (allowed on shipped defaults), <c>grant</c>,
    /// <c>memory</c>, <c>asked</c> (refused to the model and a person was asked) or
    /// <c>refused</c> (refused with no ask). One row per turn with at least one gated call and
    /// a known tenant; written after the tools ran, so it can be later than the tool rows.
    /// </summary>
    public const string DecisionsTimedType = "ACTION.GATE.DECISIONS_TIMED";

    /// <summary>A person's answer was remembered for a request shape.</summary>
    public const string MemoryRememberedType = "APPROVAL.MEMORY.REMEMBERED";

    /// <summary>A remembered answer was removed and stops answering.</summary>
    public const string MemoryRemovedType = "APPROVAL.MEMORY.REMOVED";

    private readonly IEventRepository _events;
    private readonly ILogger<ActionGateEventsService>? _logger;

    public ActionGateEventsService(
        IEventRepository events, ILogger<ActionGateEventsService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        _events = events;
        _logger = logger;
    }

    /// <summary>
    /// Emit the decision event for one gate evaluation. Suppresses
    /// <c>.ALLOWED</c> for pure shipped-default resolutions (volume gate);
    /// rethrows an append failure ONLY for an enforced denial/escalation.
    /// </summary>
    public async Task EmitDecisionAsync(
        AutonomyDecision decision, AutonomyQuery query, string? issueId = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(query);

        var type = decision.Outcome switch
        {
            AutonomyOutcome.Automated => AllowedType,
            AutonomyOutcome.RequiresHuman => RequiresHumanType,
            AutonomyOutcome.Denied => DeniedType,
            _ => AllowedType,
        };

        if (type == AllowedType
            && decision.Source == ActionAssignmentSource.SystemDefault
            // Story 43-13 (D9) — ONE carve-out: an allow whose reason is "the
            // caller is a person" is precisely the caller-kind predicate's work
            // product and must reach the audit stream even at SystemDefault
            // source ("passed because human" must be distinguishable from
            // "automated at level"). Volume risk is bounded: human traffic on
            // enforced routes is zero today (all 16 are EngineServiceOnly).
            // Machinery short-circuit allows deliberately keep SystemDefault
            // source and STAY suppressed — Seam D would otherwise emit one row
            // per actor per tick.
            && decision.Reason != AutonomyGateEvaluator.ReasonCallerHuman)
        {
            return; // volume gate — "nothing happened" rows are noise
        }

        // The 13-tag set (AC13).
        var tags = new Dictionary<string, string?>
        {
            ["actionKey"] = decision.Action.ToWire(),
            ["actionGroup"] = decision.Group.ToWire(),
            ["risk"] = decision.Risk.ToWire(),
            ["autonomyLevel"] = decision.AutonomyLevel.ToString(),
            ["effectiveMinAutonomy"] = decision.EffectiveMinAutonomy.ToString(),
            ["assignmentSource"] = SourceWire(decision.Source),
            ["outcome"] = decision.Outcome.ToString().ToLowerInvariant(),
            ["enforced"] = decision.Enforced ? "true" : "false",
            // F6 — a queryable "this decision was made over an unreadable policy
            // input" tag, so a degraded window is one tag filter away rather
            // than an inference from provenance. F11 — a break-glass bypass is
            // ALSO a decision made over an unreadable input (it can only occur
            // under degradation), so it sets the same tag; `assignmentSource`
            // and the dedicated BREAK_GLASS_BYPASS row are what tell the two
            // apart.
            ["degraded"] = decision.Source
                is ActionAssignmentSource.Unavailable or ActionAssignmentSource.BreakGlass
                ? "true" : "false",
            ["breakGlass"] =
                decision.Source == ActionAssignmentSource.BreakGlass ? "true" : "false",
            // Story 43-13 AC8 — WHO the decision was taken for, so the trail
            // distinguishes "passed because human" from "automated at level"
            // from "machinery, not dial-governed".
            ["callerKind"] = query.Caller.ToWire(),
        };
        if (query.Role is not null) tags["role"] = query.Role;
        if (query.CorrelationId is not null) tags["correlationId"] = query.CorrelationId;
        if (issueId is not null) tags["issueId"] = issueId;
        if (query.Principal.TenantId is Guid tid) tags["tenantId"] = tid.ToString();
        if (query.Principal.UserId is Guid uid) tags["userId"] = uid.ToString();

        var data = new Dictionary<string, object?>
        {
            ["reason"] = decision.Reason,
            ["operation"] = query.Operation,
            ["target"] = query.Target,
            ["enabled"] = decision.Enabled,
            ["allowedRoles"] = decision.AllowedRoles,
        };

        var mustNotSwallow =
            decision.Enforced && type is DeniedType or RequiresHumanType;
        await AppendAsync(type, query.Principal.TenantId, tags, data, mustNotSwallow)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// F11 — record ONE bypassed decision. <b>Deliberately on the NON-SWALLOWING
    /// append path</b>, unlike every other allow-shaped emission here.
    ///
    /// <para>The F6 close reasoned that rethrowing on a failed audit append for an
    /// ALLOW would turn an event-store blip into a second outage on a surface that
    /// is deliberately staying open, and that reasoning still governs
    /// <c>.ALLOWED</c>. Break-glass is the one exception, because the audit row is
    /// not commentary on the decision — it IS the justification for having a
    /// bypass at all. An unrecorded bypass is indistinguishable from an
    /// unauthorised one, and "loud and audited" is the entire condition on which
    /// this lever exists. So a bypass that cannot be recorded does not happen
    /// quietly; the append failure propagates.</para>
    /// </summary>
    /// <param name="seam">Which enforcement surface bypassed (<c>tool-loop</c>,
    /// <c>autonomy-gate</c>) — a bypass at Seam B and one at a 43-9 seam have very
    /// different blast radii and a reviewer must be able to tell them apart.</param>
    public Task EmitBreakGlassBypassAsync(
        string actionKeyWire,
        string? actionGroupWire,
        BreakGlassState breakGlass,
        string seam,
        string outcome,
        int autonomyLevel,
        int? effectiveMinAutonomy,
        Guid? tenantId = null,
        Guid? userId = null,
        string? correlationId = null,
        string? degradedReason = null)
    {
        ArgumentNullException.ThrowIfNull(breakGlass);

        var tags = new Dictionary<string, string?>
        {
            ["actionKey"] = actionKeyWire,
            ["outcome"] = outcome,
            ["seam"] = seam,
            ["breakGlass"] = "true",
            ["degraded"] = "true",
            ["assignmentSource"] = SourceWire(ActionAssignmentSource.BreakGlass),
            ["autonomyLevel"] = autonomyLevel.ToString(),
            ["expiresAtUtc"] = breakGlass.ExpiresAtUtc?.ToString("O"),
        };
        if (actionGroupWire is not null) tags["actionGroup"] = actionGroupWire;
        if (effectiveMinAutonomy is int m) tags["effectiveMinAutonomy"] = m.ToString();
        if (correlationId is not null) tags["correlationId"] = correlationId;
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();

        return AppendAsync(
            BreakGlassBypassType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["reason"] = breakGlass.ReasonOrUnspecified,
                ["expiresAtUtc"] = breakGlass.ExpiresAtUtc?.ToString("O"),
                ["degradedReason"] = degradedReason,
            },
            mustNotSwallow: true);
    }

    /// <summary>SaaS request with no resolvable tenant — resolved against the
    /// platform scope only (AC7).</summary>
    public Task EmitPrincipalUnresolvedAsync(string? detail = null)
        => AppendAsync(PrincipalUnresolvedType, tenantId: null,
            new Dictionary<string, string?>(),
            new Dictionary<string, object?> { ["detail"] = detail },
            mustNotSwallow: false);

    /// <summary>An evaluation blew up before producing a decision.</summary>
    public Task EmitEvaluationFailedAsync(string actionKeyWire, string error, Guid? tenantId, Guid? userId)
    {
        var tags = new Dictionary<string, string?> { ["actionKey"] = actionKeyWire };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(EvaluationFailedType, tenantId, tags,
            new Dictionary<string, object?> { ["error"] = error },
            mustNotSwallow: false);
    }

    /// <summary>An admin changed an assignment (43-6's write path; the change
    /// itself is the durable fact — this event is best-effort).</summary>
    /// <param name="dialAtMint">Story 43-15 (Amendment 2-E) — the dial position
    /// when a per-action TOGGLE was minted. The toggle row itself always stores
    /// <c>AutonomyDial.Min</c> ("automated, period"), a constant function of the
    /// dial; the mint-time dial is provenance and lives HERE, in the audit event,
    /// never in the arithmetic. Null for every non-toggle assignment change.</param>
    public Task EmitAssignmentChangedAsync(
        Guid? tenantId, Guid? userId, Guid? actorUserId,
        string scope, string targetKind, string targetKey,
        string field, object? oldValue, object? newValue,
        int? dialAtMint = null)
    {
        var tags = new Dictionary<string, string?>
        {
            ["targetKind"] = targetKind,
            ["targetKey"] = targetKey,
            ["scope"] = scope,
            ["field"] = field,
        };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        if (actorUserId is Guid a) tags["actorUserId"] = a.ToString();
        if (dialAtMint is int d) tags["dialAtMint"] = d.ToString();
        return AppendAsync(AssignmentChangedType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["field"] = field,
                ["oldValue"] = oldValue,
                ["newValue"] = newValue,
                ["dialAtMint"] = dialAtMint,
            },
            mustNotSwallow: false);
    }

    /// <summary>
    /// Story 43-15 (D7) — SERVER-authored record that lowering the base dial left
    /// one or more per-action toggles standing above the new dial. Emitted from
    /// the acceptance-rules base-row write when the dial DECREASES; the surviving
    /// toggle wires are the durable list an auditor reviews. "Declining the bulk
    /// revoke" is then structural: this event with its list, followed — or not —
    /// by the individual <see cref="AssignmentChangedType"/> deletions.
    /// Best-effort, like <see cref="AssignmentChangedType"/> — the assignment
    /// rows are the durable fact.
    /// </summary>
    public const string TogglesSurvivedDialLowerType =
        "ACTION.GATE.TOGGLES_SURVIVED_DIAL_LOWER";

    /// <summary>Emit the dial-lower survival record (D7).</summary>
    public Task EmitTogglesSurvivedDialLowerAsync(
        Guid? tenantId, Guid? userId, Guid? actorUserId,
        int fromDial, int toDial, IReadOnlyList<string> survivingToggleWires)
    {
        var tags = new Dictionary<string, string?>
        {
            ["fromDial"] = fromDial.ToString(),
            ["toDial"] = toDial.ToString(),
            ["survivingCount"] = survivingToggleWires.Count.ToString(),
        };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        if (actorUserId is Guid a) tags["actorUserId"] = a.ToString();
        return AppendAsync(TogglesSurvivedDialLowerType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["fromDial"] = fromDial,
                ["toDial"] = toDial,
                ["survivingToggles"] = survivingToggleWires,
            },
            mustNotSwallow: false);
    }

    /// <summary>A ledger grant was consumed (43-9 uses this at the seams).</summary>
    public Task EmitAuthorizedAsync(
        Guid? tenantId, Guid? userId, string actionKeyWire, string correlationId, Guid authorizationId,
        bool mustNotSwallow = false)
    {
        var tags = new Dictionary<string, string?>
        {
            ["actionKey"] = actionKeyWire,
            ["correlationId"] = correlationId,
            ["authorizationId"] = authorizationId.ToString(),
        };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(AuthorizedType, tenantId, tags,
            new Dictionary<string, object?>(), mustNotSwallow);
    }

    /// <summary>
    /// Story 43-14 (AC8, D9) — record that a workflow's human approval minted
    /// correlation-standing grants for a chain's gated targets. On the SWALLOWING
    /// path: the grant ROW is the durable record (the block-not-recorded rule of
    /// D12/43-9 protects denials, not grants), so a mint that cannot be audited
    /// still mints. Records actor (<paramref name="decidedByUserId"/> +
    /// <paramref name="approver"/>), the workflow instance, chain name, scope and
    /// the minted target set (AC8).
    /// </summary>
    public Task EmitGrantMintedAsync(
        Guid? tenantId, Guid? userId,
        string chainName, string correlationId, string? workflowInstanceId,
        Guid decidedByUserId, string? approver,
        IReadOnlyList<string> targetKeys)
    {
        var tags = new Dictionary<string, string?>
        {
            ["chain"] = chainName,
            ["correlationId"] = correlationId,
            ["scope"] = "correlation-standing",
            ["decidedByUserId"] = decidedByUserId.ToString(),
            ["targetCount"] = targetKeys.Count.ToString(),
        };
        if (workflowInstanceId is not null) tags["workflowInstanceId"] = workflowInstanceId;
        if (approver is not null) tags["approver"] = approver;
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(GrantMintedType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["chain"] = chainName,
                ["targets"] = targetKeys,
                ["approver"] = approver,
            },
            mustNotSwallow: false);
    }

    /// <summary>A pending authorization was denied by a person.</summary>
    public Task EmitAuthorizationDeniedAsync(
        Guid? tenantId, Guid? userId, string targetKey, string correlationId, Guid authorizationId)
    {
        var tags = new Dictionary<string, string?>
        {
            ["targetKey"] = targetKey,
            ["correlationId"] = correlationId,
            ["authorizationId"] = authorizationId.ToString(),
        };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(AuthorizationDeniedType, tenantId, tags,
            new Dictionary<string, object?>(), mustNotSwallow: false);
    }

    /// <summary>
    /// Record one approval request from the tool loop against the pending authorization it
    /// opened (<see cref="ApprovalRequestedType"/>), once per pending row in a run. Written
    /// without an authorization id when the ledger could not open the row. Swallowing: the
    /// denial itself is already rejected and logged.
    /// </summary>
    public Task EmitApprovalRequestedAsync(
        Guid? tenantId, Guid? userId, Guid? authorizationId, Agents.ToolApprovalAsk ask,
        string seam = "tool-loop")
    {
        ArgumentNullException.ThrowIfNull(ask);
        var tags = new Dictionary<string, string?>
        {
            ["actionKey"] = ask.ActionKey,
            ["correlationId"] = ask.CorrelationId,
            ["seam"] = seam,
        };
        // No id when the ledger could not open the pending row: the ask is still recorded.
        if (authorizationId is Guid id) tags["authorizationId"] = id.ToString();
        if (!string.IsNullOrWhiteSpace(ask.Role)) tags["role"] = ask.Role;
        tags["routedTo"] = ask.Routing.To;
        tags["rule"] = ask.Routing.Rule;
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(ApprovalRequestedType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["tool"] = ask.ToolName,
                ["command"] = ask.Shown,
                ["turn"] = ask.Turn,
                ["dial"] = ask.Dial,
                ["minAutonomy"] = ask.MinAutonomy,
                ["gateReason"] = ask.GateReason,
                ["reason"] = ask.Reason,
                ["routing"] = new Dictionary<string, object?>
                {
                    ["to"] = ask.Routing.To,
                    ["rule"] = ask.Routing.Rule,
                    ["decidedBy"] = ask.Routing.DecidedBy,
                },
            },
            mustNotSwallow: false);
    }

    /// <summary>
    /// Record a person's answer to an authorization, joined to the ask by its id, with who
    /// answered and the delay from request to answer (<see cref="AuthorizationDecidedType"/>).
    /// </summary>
    public Task EmitAuthorizationDecidedAsync(
        Guid? tenantId, Guid? userId, ActionAuthorization row, Guid decidedByUserId,
        string? decisionReason = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        var tags = new Dictionary<string, string?>
        {
            ["targetKey"] = row.TargetKey,
            ["correlationId"] = row.CorrelationId,
            ["authorizationId"] = row.Id.ToString(),
            ["decidedByUserId"] = decidedByUserId.ToString(),
            ["outcome"] = row.State,
        };
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        if (userId is Guid u) tags["userId"] = u.ToString();
        long? delayMs = row.DecidedAtUtc is DateTime decidedAt
            ? (long)Math.Max(0, (decidedAt - row.RequestedAtUtc).TotalMilliseconds)
            : null;
        return AppendAsync(AuthorizationDecidedType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["outcome"] = row.State,
                ["scope"] = row.Scope,
                ["requestedAtUtc"] = row.RequestedAtUtc,
                ["decidedAtUtc"] = row.DecidedAtUtc,
                ["delayMs"] = delayMs,
                ["autonomyLevelAtRequest"] = row.AutonomyLevelAtRequest,
                // The person's own words. The ledger writes them over the row's reason
                // (the ask), so the event is where both survive; the ask is on
                // ACTION.GATE.APPROVAL_REQUESTED with the same authorization id.
                ["decisionReason"] = string.IsNullOrWhiteSpace(decisionReason)
                    ? null
                    : Tamma.Core.Redaction.CredentialRedactor.Clean(decisionReason),
            },
            mustNotSwallow: false);
    }

    /// <summary>
    /// A tool call above the dial was answered from memory instead of asking
    /// (<see cref="AnsweredFromMemoryType"/>). Not swallowed when it allowed the call: an
    /// above-the-dial run with no record of why it ran is indistinguishable from a bypass.
    /// </summary>
    public Task EmitAnsweredFromMemoryAsync(
        ApprovalMemoryEntry entry, string actionKeyWire, string correlationId, string toolName,
        string? role, int turn, string seam = "tool-loop")
    {
        ArgumentNullException.ThrowIfNull(entry);
        var tags = new Dictionary<string, string?>
        {
            ["actionKey"] = actionKeyWire,
            ["correlationId"] = correlationId,
            ["memoryEntryId"] = entry.Id.ToString(),
            ["decision"] = entry.Decision,
            ["seam"] = seam,
        };
        if (!string.IsNullOrWhiteSpace(role)) tags["role"] = role;
        if (entry.TenantId is Guid t) tags["tenantId"] = t.ToString();
        if (entry.UserId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(AnsweredFromMemoryType, entry.TenantId, tags,
            new Dictionary<string, object?>
            {
                ["tool"] = toolName,
                ["turn"] = turn,
                ["shape"] = entry.ShapeDisplay,
                ["decision"] = entry.Decision,
                ["decidedByUserId"] = entry.DecidedByUserId,
                ["fromAuthorizationId"] = entry.FromAuthorizationId,
            },
            mustNotSwallow: entry.Decision == "allow");
    }

    /// <summary>One <see cref="DecisionsTimedType"/> row for a model turn. Swallowed on failure: timing only.</summary>
    public Task EmitDecisionsTimedAsync(
        Guid? tenantId, string correlationId, string? role, int turn, IReadOnlyList<Dictionary<string, object?>> decisions)
    {
        var tags = new Dictionary<string, string?>
        {
            ["correlationId"] = correlationId,
            ["seam"] = "tool-loop",
        };
        if (!string.IsNullOrWhiteSpace(role)) tags["role"] = role;
        if (tenantId is Guid t) tags["tenantId"] = t.ToString();
        return AppendAsync(DecisionsTimedType, tenantId, tags,
            new Dictionary<string, object?>
            {
                ["turn"] = turn,
                ["decisions"] = decisions,
                ["slowestMs"] = decisions.Select(d => d["decisionMs"] is double ms ? ms : 0).DefaultIfEmpty(0).Max(),
            },
            mustNotSwallow: false);
    }

    /// <summary>A person's answer was remembered, or a remembered answer was removed.</summary>
    public Task EmitMemoryChangedAsync(ApprovalMemoryEntry entry, bool removed, Guid actorUserId,
        Guid? replacedEntryId = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var tags = new Dictionary<string, string?>
        {
            ["memoryEntryId"] = entry.Id.ToString(),
            ["actionKey"] = entry.ActionKey,
            ["decision"] = entry.Decision,
            ["actorUserId"] = actorUserId.ToString(),
        };
        if (entry.TenantId is Guid t) tags["tenantId"] = t.ToString();
        if (entry.UserId is Guid u) tags["userId"] = u.ToString();
        return AppendAsync(removed ? MemoryRemovedType : MemoryRememberedType, entry.TenantId, tags,
            new Dictionary<string, object?>
            {
                ["shape"] = entry.ShapeDisplay,
                ["fromAuthorizationId"] = entry.FromAuthorizationId,
                ["replacedEntryId"] = replacedEntryId,
            },
            // A remembered allow is a standing permission: it is never left without its record.
            mustNotSwallow: !removed && entry.Decision == "allow");
    }

    private static string SourceWire(ActionAssignmentSource source) => source switch
    {
        ActionAssignmentSource.PlatformCeiling => "platform-ceiling",
        ActionAssignmentSource.AlwaysEscalateLegacy => "always-escalate-legacy",
        ActionAssignmentSource.ActionOverride => "action-override",
        ActionAssignmentSource.GroupOverride => "group-override",
        // F6 — a fail-closed decision made over an UNREADABLE policy input. It
        // must never share a wire value with system-default: "we applied the
        // shipped default" and "we could not read policy and refused to
        // automate" are opposite facts about the same audit stream.
        ActionAssignmentSource.Unavailable => "policy-unavailable",
        // F11 — a THIRD value. It must not share a wire with `policy-unavailable`
        // (that one means the gate REFUSED) nor with `system-default` (that one
        // means nothing was wrong).
        ActionAssignmentSource.BreakGlass => "break-glass",
        _ => "system-default",
    };

    private async Task AppendAsync(
        string type,
        Guid? tenantId,
        IReadOnlyDictionary<string, string?> tags,
        IReadOnlyDictionary<string, object?> data,
        bool mustNotSwallow)
    {
        try
        {
            var metadata = new Dictionary<string, object?>
            {
                ["workflowVersion"] = "1.0.0",
                ["eventSource"] = "system",
            };
            var evt = new DomainEvent
            {
                Type = type,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(tags),
                Metadata = JsonSerializer.Serialize(metadata),
                Data = JsonSerializer.Serialize(data),
            };
            await _events.AppendAsync(evt).ConfigureAwait(false);
        }
        catch (Exception ex) when (!mustNotSwallow)
        {
            _logger?.LogWarning(ex, "Failed to emit action-gate event {Type}", type);
        }
        // An enforced denial with no audit row is a compliance hole (AC13):
        // the exception propagates to the caller instead of being swallowed.
    }
}
