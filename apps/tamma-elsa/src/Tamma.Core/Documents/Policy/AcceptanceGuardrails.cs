using Tamma.Core.Documents.Types;

namespace Tamma.Core.Documents.Policy;

/// <summary>
/// The projection of 39-4's review the guardrails read (Design Decision D8). It
/// carries 39-4's <see cref="ReviewDecision"/> DIRECTLY (referenced from
/// <c>Tamma.Core/Documents/Types/Review.cs</c> — <c>Approve | RequestChanges |
/// NeedsDiscussion</c>), never a local shadow copy, plus whether any blocking
/// (critical-severity) issue exists.
/// </summary>
public sealed record ReviewFacts(ReviewDecision Decision, bool HasBlockingIssues);

/// <summary>
/// Everything the pure guardrails need to gate one acceptor decision. The
/// <see cref="DeciderChannel"/> is typed as <see cref="ApprovalChannel"/> — a
/// <c>[Wire]</c> enum OWNED BY 39-5 (39-8 maps its server-derived resume
/// transport onto it).
/// </summary>
public sealed record AcceptanceGateContext(
    DocumentTypeKey DocumentType,
    string? AgentActionWire,
    ReviewFacts Review,
    int RoundsUsed,
    AcceptanceRules Rules,
    ApprovalChannel DeciderChannel)
{
    /// <summary>
    /// The document type's person-required verdict for this body
    /// (<see cref="HumanAcceptance"/>), or null when the caller did not evaluate one. When it
    /// is required, <see cref="AcceptanceGuardrails.Clamp"/> refuses any accept that did not
    /// come from a person, whatever the autonomy dial says.
    /// </summary>
    public HumanAcceptanceVerdict? HumanRequirement { get; init; }
}

/// <summary>
/// The deterministic hard guardrails AROUND the acceptor's decision (Story 39-5
/// AC8). PURE — no I/O, no Elsa, no configuration read. It validates and clamps a
/// decision; it never makes one. <see cref="Clamp"/> can only pass a decision
/// through or convert it to <see cref="AcceptanceDecision.Escalate"/> — it
/// structurally cannot manufacture an <see cref="AcceptanceDecision.Accept"/>
/// from a non-Accept input.
/// </summary>
public static class AcceptanceGuardrails
{
    /// <summary>
    /// Pre-gate BEFORE any acceptor runs (AC8a): an always-escalate class match
    /// short-circuits to <c>Escalate(AlwaysEscalateClass)</c>; a rounds-exhausted
    /// state short-circuits to <c>Escalate(RoundsExhausted)</c>. Returns
    /// <c>true</c> (with <paramref name="escalation"/> set) when the request must
    /// escalate before an acceptor is even consulted.
    /// </summary>
    public static bool TryPreGate(AcceptanceGateContext ctx, out AcceptanceDecision.Escalate escalation)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        // Always-escalate class match (by document type or by agent action).
        foreach (var cls in ctx.Rules.AlwaysEscalate)
        {
            var matched = cls.Kind switch
            {
                EscalationClassKind.DocumentType =>
                    string.Equals(cls.Key, ctx.DocumentType.ToWire(), StringComparison.Ordinal),
                EscalationClassKind.AgentAction =>
                    ctx.AgentActionWire is not null &&
                    string.Equals(cls.Key, ctx.AgentActionWire, StringComparison.Ordinal),
                _ => false,
            };
            if (matched)
            {
                escalation = new AcceptanceDecision.Escalate(
                    AcceptanceEscalationReason.AlwaysEscalateClass,
                    $"Document/action class '{cls.Key}' ({cls.Kind.ToWire()}) is configured to always escalate.");
                return true;
            }
        }

        // Rounds exhausted.
        if (ctx.RoundsUsed >= ctx.Rules.MaxRevisionRounds)
        {
            escalation = new AcceptanceDecision.Escalate(
                AcceptanceEscalationReason.RoundsExhausted,
                $"Revision rounds exhausted: {ctx.RoundsUsed} used of a {ctx.Rules.MaxRevisionRounds}-round budget.");
            return true;
        }

        escalation = null!;
        return false;
    }

    /// <summary>
    /// Post-gate clamp AROUND the acceptor's <paramref name="proposed"/> decision
    /// (AC8b):
    /// <list type="bullet">
    /// <item><c>Accept</c> for a review that is not <c>Approve</c> OR carries a
    ///   blocking issue → <c>Escalate(BlockingReviewViolation)</c> (forged approval).</item>
    /// <item><c>Accept</c> not from a person (the <c>orchestrator</c> or <c>api</c> channel)
    ///   when <see cref="AcceptanceGateContext.HumanRequirement"/> is required →
    ///   <c>Escalate(HumanRequired)</c>: only a person may accept that document. The same holds
    ///   when the resolved rules carry <see cref="AcceptorRequirement.Human"/>
    ///   (<c>acceptor_requirement_human</c>).</item>
    /// <item><c>Reject</c> on the <c>orchestrator</c> channel →
    ///   <c>Escalate(RejectRequiresHuman)</c> (reject is human-only).</item>
    /// <item><c>RequestRevision</c> that would exceed the round budget →
    ///   <c>Escalate(RoundsExhausted)</c>.</item>
    /// <item>anything else → pass through unchanged.</item>
    /// </list>
    /// </summary>
    public static AcceptanceDecision Clamp(AcceptanceDecision proposed, AcceptanceGateContext ctx)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(ctx);

        switch (proposed)
        {
            case AcceptanceDecision.Accept:
                if (ctx.Review.Decision != ReviewDecision.Approve || ctx.Review.HasBlockingIssues)
                {
                    return new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.BlockingReviewViolation,
                        "Accept refused: the review is not a clean approval " +
                        $"(decision={ctx.Review.Decision.ToWire()}, hasBlockingIssues={ctx.Review.HasBlockingIssues}).");
                }
                if (ctx.DeciderChannel != ApprovalChannel.User)
                {
                    // Fail closed: a type with a person-required rule and no verdict from the
                    // caller is treated as required.
                    var human = ctx.HumanRequirement ?? (HumanAcceptance.HasRule(ctx.DocumentType)
                        ? HumanAcceptanceVerdict.Unreadable("", "the caller did not evaluate the rule")
                        : null);
                    if (human is { Required: true })
                    {
                        return new AcceptanceDecision.Escalate(
                            AcceptanceEscalationReason.HumanRequired,
                            $"Accept refused on the {ctx.DeciderChannel.ToWire()} channel: only a person may accept this " +
                            $"document. {human.Reason}");
                    }
                    if (ctx.Rules.AcceptorRequirement == AcceptorRequirement.Human)
                    {
                        // The resolved rules say a person accepts (the shipped floor below the
                        // type's catalog level, or an explicit setting). Stored is not enough.
                        return new AcceptanceDecision.Escalate(
                            AcceptanceEscalationReason.HumanRequired,
                            $"Accept refused on the {ctx.DeciderChannel.ToWire()} channel: the acceptance rules say a " +
                            $"person accepts this document ({HumanAcceptance.AcceptorRequirementHumanCode}; autonomy " +
                            $"level {ctx.Rules.AutonomyLevel}).");
                    }
                }
                return proposed;

            case AcceptanceDecision.Reject:
                if (ctx.DeciderChannel == ApprovalChannel.Orchestrator)
                {
                    return new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.RejectRequiresHuman,
                        "Reject refused on the orchestrator channel: rejection is human-only; escalate instead.");
                }
                return proposed;

            case AcceptanceDecision.RequestRevision:
                if (ctx.RoundsUsed + 1 > ctx.Rules.MaxRevisionRounds)
                {
                    return new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.RoundsExhausted,
                        $"RequestRevision refused: another round would exceed the {ctx.Rules.MaxRevisionRounds}-round budget " +
                        $"(rounds used={ctx.RoundsUsed}).");
                }
                return proposed;

            default:
                return proposed;
        }
    }
}
