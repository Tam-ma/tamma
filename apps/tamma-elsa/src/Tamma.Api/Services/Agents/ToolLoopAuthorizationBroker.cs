using Tamma.Api.Services.Actions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Story 43-14 (Amendment 2-A, D6) — the DENIAL-path ledger consult for Seam B
/// (the tool-loop gate). The sync <see cref="IToolLoopAutonomyGate"/> is untouched
/// (43-9's "the per-tool-call gate must never block on a database" holds for the
/// ALLOW path); this broker is consulted ONLY when that sync gate says
/// <c>Denied</c>, so the hot path never touches the DB.
///
/// <para>It is what makes a high-frequency action (shell per tool-call, tens per
/// run) coverable by ONE correlation-standing ask per run instead of one ask per
/// call:
/// <list type="bullet">
///   <item><description><see cref="TryCoverAsync"/> — a live grant covering the
///   action for this run? A correlation-standing grant covers every call without
///   being consumed; the denied call then proceeds instead of being rejected.</description></item>
///   <item><description><see cref="EnsurePendingAsync"/> — no cover: mint the
///   pending ask, idempotent per (principal, correlation, target) via the open-row
///   unique index, so a loop of N denied shell calls raises exactly ONE pending
///   row (AC5).</description></item>
/// </list></para>
///
/// <para>The principal is resolved the same way the gate service consults grants
/// (<c>IGovernancePrincipalResolver.ResolveAsync(caller: null)</c>), so the row is
/// keyed to the principal the run resolves as.</para>
/// </summary>
public sealed class ToolLoopAuthorizationBroker
{
    private readonly IActionAuthorizationLedger _ledger;
    private readonly IGovernancePrincipalResolver _principals;
    private readonly ILogger<ToolLoopAuthorizationBroker>? _logger;
    private readonly IApprovalMemoryStore? _memory;

    public ToolLoopAuthorizationBroker(
        IActionAuthorizationLedger ledger,
        IGovernancePrincipalResolver principals,
        ILogger<ToolLoopAuthorizationBroker>? logger = null,
        IApprovalMemoryStore? memory = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(principals);
        _ledger = ledger;
        _principals = principals;
        _logger = logger;
        _memory = memory;
    }

    /// <summary>
    /// The person's remembered answer for this request shape, for this principal, or null
    /// (port of tamma-desktop #581). A store failure answers null, so the ask goes to a
    /// person as it would with no memory: memory can only skip an ask, never allow one
    /// that would not otherwise have been asked.
    /// </summary>
    public async Task<ApprovalMemoryEntry?> RecallAsync(string shapeKey, CancellationToken ct = default)
    {
        if (_memory is null || string.IsNullOrWhiteSpace(shapeKey)) return null;
        try
        {
            var principal = await _principals.ResolveAsync(caller: null, ct).ConfigureAwait(false);
            return await _memory.RecallAsync(principal.TenantId, principal.UserId, shapeKey, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "ToolLoopAuthorizationBroker: could not read approval memory; asking a person.");
            return null;
        }
    }

    /// <summary>
    /// The live grant covering <paramref name="actionKeyWire"/> for this run, or
    /// null if nothing covers (the caller then mints the pending ask). A
    /// correlation-standing grant covers every call (never consumed); a single-use
    /// grant covers once. Returning the grant (not a bool) lets the caller record a
    /// durable ACTION.GATE.AUTHORIZED row tying the executed call to the grant that
    /// let it through (review 5a) — a covered denial must not proceed on a
    /// transient log alone.
    /// </summary>
    public async Task<ActionAuthorization?> TryCoverAsync(
        string actionKeyWire, string correlationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actionKeyWire) || string.IsNullOrWhiteSpace(correlationId))
        {
            return null;
        }

        var principal = await _principals.ResolveAsync(caller: null, ct).ConfigureAwait(false);
        return await _ledger.TryConsumeAsync(
            principal.TenantId, principal.UserId, correlationId, actionKeyWire, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Idempotently mint the PENDING authorization row a person decides on. Returns
    /// the row (its id goes in the denial message), or null when the ledger is unavailable.
    /// The open-row unique index makes N calls in one run converge on ONE row.
    /// </summary>
    public async Task<Data.Entities.ActionAuthorization?> EnsurePendingAsync(
        ToolApprovalAsk ask, CancellationToken ct = default)
    {
        var row = await RequestPendingAsync(ask, ct).ConfigureAwait(false);
        // The shape a person can remember an answer for: the FIRST ask's, kept on the row.
        // An ask with no shape records an empty marker, so a later ask joining the same row
        // can never put its own shape under the command the person is shown.
        if (row is not null && _memory is not null)
        {
            try
            {
                await _memory.SetShapeIfUnsetAsync(
                    row.Id, ask.ShapeKey ?? string.Empty, ask.ShapeDisplay ?? string.Empty, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // The ask still stands; it just cannot be remembered.
                _logger?.LogWarning(ex, "ToolLoopAuthorizationBroker: could not record the shape of authorization {Id}.", row.Id);
            }
        }
        return row;
    }

    /// <summary>
    /// A tool-plane action (a file, search or shell call) gets a grant for the run; any
    /// other action a grant for one call.
    /// </summary>
    internal static string StandingScopeFor(string actionKeyWire) =>
        actionKeyWire.StartsWith("tool:", StringComparison.Ordinal) ? "correlation-standing" : "single-use";

    private async Task<Data.Entities.ActionAuthorization?> RequestPendingAsync(
        ToolApprovalAsk ask, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ask);
        if (string.IsNullOrWhiteSpace(ask.ActionKey) || string.IsNullOrWhiteSpace(ask.CorrelationId))
        {
            return null;
        }

        try
        {
            var principal = await _principals.ResolveAsync(caller: null, ct).ConfigureAwait(false);
            // The row carries the real reason (what was asked, by whom, why the gate said no)
            // and the dial at request time, which is what AutonomyLevelAtRequest means.
            return await _ledger.RequestAsync(
                principal.TenantId, principal.UserId, ask.CorrelationId,
                targetKind: "action", targetKey: ask.ActionKey,
                reason: ask.Reason,
                autonomyLevelAtRequest: ask.Dial, ttl: null,
                // Review 5c — the tool-loop ask is inherently "cover this run":
                // shell fires tens of times per run, so a single-use grant would
                // force one human ask per call. Minting the pending row STANDING
                // means the human's one "yes" (via DecideAsync, which preserves
                // scope) covers every subsequent call — the broker's whole reason
                // to exist. Non-tool-loop asks (Seam C) keep the single-use default.
                // The runner agent's effect actions (a web read, a subagent, a plan-mode
                // switch, a skill) are single-use: each call has its own target, so a yes
                // for one is not a yes for the next.
                scope: StandingScopeFor(ask.ActionKey), ct: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A ledger blip must not break the tool loop — the denial still stands
            // (the call was rejected), just without an actionable authorization id.
            _logger?.LogWarning(ex,
                "ToolLoopAuthorizationBroker: could not mint the pending authorization for {Action}.",
                ask.ActionKey);
            return null;
        }
    }
}
