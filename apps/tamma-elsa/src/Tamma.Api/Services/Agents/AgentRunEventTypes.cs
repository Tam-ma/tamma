namespace Tamma.Api.Services.Agents;

/// <summary>
/// Story 32-5 (AC8) — DCB event-type constants for a managed run, emitted from
/// <c>Tamma.Api</c> (where the tenant store + cabinet live) via the tenant
/// <c>IEventRepository</c>. Pattern <c>AGGREGATE.ACTION.STATUS</c> (per CLAUDE.md
/// "Event Types"), matching the neighbouring <see cref="AgentEventTypes"/> /
/// <see cref="AgentEnablementEventTypes"/> convention. Kept here as the single
/// source so composition/endpoint code never hand-types a literal that could
/// drift from the audit/projector expectations.
///
/// <para><see cref="Started"/> fires once before the loop; exactly one terminal
/// <see cref="Success"/> or <see cref="Failed"/> fires after. All are tagged
/// <c>{ agentId, version, provider, model, role, correlationId, credentialSource,
/// tenantId }</c>; <see cref="Failed"/> additionally tags <c>failureCode</c>.</para>
/// </summary>
public static class AgentRunEventTypes
{
    /// <summary>A managed run began (emitted before the tool loop).</summary>
    public const string Started = "AGENT.RUN.STARTED";

    /// <summary>A managed run produced a usable response (terminal).</summary>
    public const string Success = "AGENT.RUN.SUCCESS";

    /// <summary>A managed run failed (terminal); additionally tags
    /// <c>failureCode</c>.</summary>
    public const string Failed = "AGENT.RUN.FAILED";

    /// <summary>Port of tamma-desktop #598 — a failed run whose tool loop ran a tool that may
    /// change something is held: the engine does not run the call again on any provider.
    /// <c>data</c>: <c>failureCode</c>, <c>changedTools</c>, <c>reason</c>. Same tags as
    /// <see cref="Failed"/>; emitted just before it.</summary>
    public const string FailoverHeld = "AGENT.FAILOVER.HELD";

    /// <summary>A tool the agent or the call named was refused before the run: a host-local
    /// tool (the API host's files, shell, git or tests) for a tenant's agent, or with no safe
    /// workspace. <c>data</c>: <c>tool</c>, <c>runsAs</c>, <c>reason</c>. Same tags as
    /// <see cref="Started"/>; the run goes on without the tool.</summary>
    public const string ToolRefused = "AGENT.TOOL.REFUSED";

    /// <summary>Port of tamma-desktop #621 — a failed run whose tools changed only the
    /// workspace, stopped by a used-up limit or an unavailable model, is handed to the next
    /// provider with a record of its steps. <c>data</c>: <c>failureCode</c>,
    /// <c>changedTools</c>, <c>changedFiles</c>, <c>steps</c>, <c>reason</c>. Same tags as
    /// <see cref="Failed"/>; emitted just before it.</summary>
    public const string FailoverHandedOver = "AGENT.FAILOVER.HANDED_OVER";
}
