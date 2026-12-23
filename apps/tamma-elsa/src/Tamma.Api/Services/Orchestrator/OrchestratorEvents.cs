namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Story 39-17 (AC2 / AC5 / Step 3) — canonical DCB event-type constants emitted
/// by the Orchestrator Agent host, session lifecycle, audited toolset, and config
/// endpoints.
///
/// <para>Every constant conforms to the 3–4 segment <c>AGGREGATE.ACTION.STATUS</c>
/// naming discipline enforced by <c>EventTypeNamingRatchetTests</c>.</para>
///
/// <para>Events owned by sibling stories are NOT duplicated here:
/// <c>APPROVAL.PROVIDED</c> / <c>ESCALATION.RESOLVED</c> (Story 39-8),
/// <c>TASK.ASSIGNED.SUCCESS</c> (Story 39-20),
/// <c>GUIDANCE.REQUESTED</c> / <c>GUIDANCE.PROVIDED</c> (Story 39-18),
/// and <c>CHAT.*</c> (Story 39-19).</para>
/// </summary>
public static class OrchestratorEvents
{
    /// <summary>Emitted by <c>AuditedToolRegistry</c> around every orchestrator tool execution (with SHA-256 args digest, never raw args).</summary>
    public const string ToolInvoked = "ORCHESTRATOR.TOOL.INVOKED";

    /// <summary>Emitted after every orchestrator decision, role assignment, escalation disposition, or conversation reply.</summary>
    public const string DecisionMade = "ORCHESTRATOR.DECISION.MADE";

    /// <summary>Emitted when a per-tenant orchestrator agent instance starts fresh.</summary>
    public const string SessionStarted = "ORCHESTRATOR.SESSION.STARTED";

    /// <summary>Emitted when an orchestrator agent instance re-hydrates its bootstrap context from the DCB stream after restart.</summary>
    public const string SessionRehydrated = "ORCHESTRATOR.SESSION.REHYDRATED";

    /// <summary>Emitted when an idle or explicitly stopped orchestrator agent instance is evicted from the registry.</summary>
    public const string SessionEvicted = "ORCHESTRATOR.SESSION.EVICTED";

    /// <summary>Emitted on a successful <c>PUT /api/orchestrator/config</c> mutation.</summary>
    public const string ConfigUpdated = "ORCHESTRATOR.CONFIG.UPDATED.SUCCESS";

    /// <summary>Emitted on a successful <c>DELETE /api/orchestrator/config</c> reset-to-defaults mutation.</summary>
    public const string ConfigDeleted = "ORCHESTRATOR.CONFIG.DELETED.SUCCESS";

    /// <summary>
    /// The Orchestrator started a workflow (<c>workflow_control</c> dispatch). Tagged with
    /// <c>workflowInstanceId</c>; data carries <c>workflowName</c> and <c>initialTask</c> (the input it was
    /// started with, bounded), so a model that takes over can find each open workflow and what it was for.
    /// </summary>
    public const string WorkflowDispatched = "ORCHESTRATOR.WORKFLOW.DISPATCHED";

    /// <summary>
    /// The Orchestrator's model changed (config update or fallback) and the new model was handed the
    /// context, a fresh event snapshot and each open dispatched workflow and assignment before its next turn.
    /// </summary>
    public const string SessionHandedOff = "ORCHESTRATOR.SESSION.HANDED_OFF";

    /// <summary>
    /// The model changed but the handoff could not be built (an event or status read failed); the turn ran
    /// without it, and the next turn tries again.
    /// </summary>
    public const string SessionHandoffFailed = "ORCHESTRATOR.SESSION.HANDOFF_FAILED";
}

/// <summary>
/// The <c>reason</c> of an <see cref="OrchestratorEvents.DecisionMade"/> event: a closed set of codes. What the model
/// wrote is never in the event: its short reason is saved with the request it decided (<see cref="DecisionReason"/>), whose id
/// the event has in <c>decisionId</c>. <c>transcript</c> is the id of the turn's transcript, when the tenant keeps those. A decision
/// the server took by a rule has that rule's own code (<see cref="Tamma.Core.Documents.Policy.AcceptanceEscalationReason"/>).
/// </summary>
public static class OrchestratorDecisionReasons
{
    /// <summary>The model decided, in a complete reply.</summary>
    public const string ModelDecision = "model-decision";

    /// <summary>The model's reply was not in the published shape, so it was not used.</summary>
    public const string ReplyRefused = "reply-refused";

    /// <summary>The model's turn failed or was not allowed to run.</summary>
    public const string TurnFailed = "turn-failed";

    /// <summary>Nobody could take the task under any role the model named.</summary>
    public const string AssignmentRefused = "assignment-refused";

    /// <summary>The tenant's daily spend cap was reached, so the model was not asked.</summary>
    public const string SpendCapReached = "spend-cap-reached";

    /// <summary>The model answered a person's chat message.</summary>
    public const string ChatReply = "chat-reply";

    /// <summary>Tamma answered a status question from its live sources.</summary>
    public const string StatusAnswer = "status-answer";

    /// <summary>True when the model's own words led to it, so a transcript of the turn can exist.</summary>
    public static bool HasTranscript(string reason) => reason is ModelDecision or ReplyRefused or AssignmentRefused or ChatReply;
}
