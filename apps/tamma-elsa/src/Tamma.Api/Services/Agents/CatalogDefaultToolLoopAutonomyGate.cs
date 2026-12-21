using Tamma.Api.Services.Actions;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// The v1 Seam B gate: catalog-shipped defaults, v1 dial semantics —
/// <b>automated iff <c>dial &gt;= MinAutonomy</c>; <see cref="AutonomyDial.AlwaysHuman"/>
/// blocks at every valid dial position</b> (epic decision D1: v1 ENFORCES, with
/// defaults that reproduce today's behaviour exactly).
///
/// <para><b>Behaviour-preserving by construction:</b> every shipped
/// <c>tool:*</c> descriptor carries <c>DefaultMinAutonomy = AutonomyDial.Min</c>
/// (43-3 D4), which is at or below the shipped dial
/// (<see cref="AcceptanceDefaults.DefaultAutonomyLevel"/> = 70, whereas
/// <see cref="AutonomyDial.Min"/> = 1 — these are NOT the same number; an earlier
/// version of this comment equated them, which is false and misled a later reader
/// into reasoning about the whole catalog as if it shipped at the floor),
/// so on day one every tool call this gate sees is <c>Allowed</c> — the gate is
/// live, and it bites the moment policy makes a threshold exceed the dial.
/// Story 43-5 replaces the threshold/dial legs with the resolver ladder
/// (platform ceiling → legacy always-escalate floor → principal ladder) behind
/// the same <see cref="IToolLoopAutonomyGate"/> contract; the internal seams
/// here are its rehearsal hooks and the tests' red path.</para>
///
/// <para>A tool name with no catalog member is <c>Denied</c> at every dial with
/// <see cref="ReasonUnknownTool"/> and level 101 (owner rule, 2026-12-06: every
/// command maps to an action, no fallback). It was <c>Allowed</c> at runtime under
/// epic decision D2 until then. Registered executors are kept in the catalog by the
/// 43-4 startup validator, so only a name nothing registered reaches this. A
/// descriptor with <c>Enforceable = false</c> is never denied.
/// <b>The one named exception is the <c>mcp__*</c> family</b>, which is no longer
/// uncatalogued: <c>ToolNameAliases</c> resolves it to
/// <c>effect:mcp.tool.invoke</c>, which ships
/// <see cref="AutonomyDial.AlwaysHuman"/>. D2's bargain is "allowed at runtime
/// BECAUSE unmergeable in CI", and for MCP the CI half cannot exist — no harness
/// can enumerate a remote server's tools — so the runtime half is not owed
/// either. Nothing regresses: no MCP executor is registered, so such a call was
/// already going to come back "Unknown tool".</para>
///
/// <para><b>Break-glass (43-5 F11).</b> With
/// <see cref="Actions.IGovernanceBreakGlass"/> engaged, a never-loaded snapshot
/// resolves on shipped defaults instead of denying. It is not an allow: the
/// shipped threshold is then applied normally, so an <c>AlwaysHuman</c> default
/// still blocks. Every bypassed call logs at ERROR here and is audited by
/// <see cref="InlineToolLoopRunner"/> (this gate is sync by design, so the
/// durable append rides the runner's async path).</para>
/// </summary>
public sealed class CatalogDefaultToolLoopAutonomyGate : IToolLoopAutonomyGate
{
    private readonly int _dial;
    private readonly Func<ActionDescriptor, int>? _minAutonomyOverride;
    private readonly Func<ActionDescriptor, bool>? _enforceableOverride;
    private readonly Actions.IGovernancePolicySnapshotProvider? _snapshots;
    private readonly Tamma.Data.ITenantContext? _tenantContext;
    private readonly Actions.IGovernanceBreakGlass? _breakGlass;
    private readonly ILogger<CatalogDefaultToolLoopAutonomyGate>? _logger;
    // Story 42-10 (AC6, D7) — the configured secret-bearing paths the shell
    // secret-read screen grades against; defaults to ShellSecretReadScreen's.
    private readonly IReadOnlyList<string>? _shellSecretPaths;

    /// <summary>Production constructor — shipped dial default, shipped catalog thresholds.</summary>
    public CatalogDefaultToolLoopAutonomyGate(
        ILogger<CatalogDefaultToolLoopAutonomyGate>? logger = null)
        : this(AcceptanceDefaults.DefaultAutonomyLevel, minAutonomyOverride: null, logger)
    {
    }

    /// <summary>
    /// Story 43-5 — the RESOLVER-BACKED production constructor (the data-source
    /// seam the 43-4 doc promised): thresholds come from the 43-5 assignment
    /// ladder (platform ceiling → principal action row → group row → shipped
    /// default) via the sync <see cref="Actions.IGovernancePolicySnapshotProvider"/>
    /// snapshot, projected for the ambient principal
    /// (<see cref="Tamma.Data.ITenantContext"/> in SaaS; the collapsed sole-user
    /// rows in single-user mode). With ZERO assignment rows the ladder returns
    /// every descriptor's <c>DefaultMinAutonomy</c> — byte-identical to the
    /// 43-4 catalog-default behaviour, pinned by
    /// <c>ResolverBackedToolLoopGateTests</c>.
    ///
    /// <para>The two-argument <c>Evaluate</c> keeps the DIAL at
    /// <see cref="AcceptanceDefaults.DefaultAutonomyLevel"/>: the per-principal
    /// base-row dial is an async tenant-DB read that has no place on a sync
    /// per-tool-call path. Async callers read it once through
    /// <see cref="IToolLoopDialSource"/> and pass it to the three-argument
    /// <c>Evaluate</c> (port of Tamma Desktop #595: <see cref="InlineToolLoopRunner"/>
    /// once per loop, the runner channel once per ask). The legacy
    /// always-escalate floor is structurally irrelevant here (it exists only on
    /// the agent-action/document-type planes; this seam gates <c>tool:*</c>).</para>
    /// </summary>
    public CatalogDefaultToolLoopAutonomyGate(
        Actions.IGovernancePolicySnapshotProvider snapshots,
        Tamma.Data.ITenantContext tenantContext,
        ILogger<CatalogDefaultToolLoopAutonomyGate>? logger = null,
        Actions.IGovernanceBreakGlass? breakGlass = null,
        IReadOnlyList<string>? shellSecretPaths = null)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(tenantContext);
        _dial = AcceptanceDefaults.DefaultAutonomyLevel;
        _snapshots = snapshots;
        _tenantContext = tenantContext;
        _breakGlass = breakGlass;
        _logger = logger;
        _shellSecretPaths = shellSecretPaths;
    }

    /// <summary>
    /// Test/rehearsal seam (InternalsVisibleTo): pins the decision semantics for
    /// dial positions and thresholds the shipped defaults cannot reach (the
    /// shipped tool table is all-<see cref="AutonomyDial.Min"/> by design).
    /// <paramref name="enforceableOverride"/> likewise pins the
    /// <c>Enforceable = false</c> short-circuit, which no shipped TOOL
    /// descriptor can reach naturally (43-4 review, 2026-07-29). 43-5's
    /// resolver-backed gate supersedes this seam.
    /// </summary>
    internal CatalogDefaultToolLoopAutonomyGate(
        int dial,
        Func<ActionDescriptor, int>? minAutonomyOverride = null,
        ILogger<CatalogDefaultToolLoopAutonomyGate>? logger = null,
        Func<ActionDescriptor, bool>? enforceableOverride = null)
    {
        _dial = dial;
        _minAutonomyOverride = minAutonomyOverride;
        _logger = logger;
        _enforceableOverride = enforceableOverride;
    }

    /// <summary>
    /// A tool name with no catalog action (owner rule, 2026-12-06: every command maps to an
    /// action, with no fallback). Denied to a person at every dial, like Tamma Desktop's
    /// unknown tool (always-ask).
    /// </summary>
    public const string ReasonUnknownTool = "unknown-tool";

    /// <summary>
    /// A denial nothing can turn into an allow: an unknown tool, an action the policy turned
    /// off, or one limited to roles. No grant covers it, no remembered answer answers it and
    /// no person is asked.
    /// </summary>
    public static bool IsRefusedOutright(string? reason) =>
        reason is ReasonUnknownTool or ReasonSecretFile
            or AutonomyGateEvaluator.ReasonDisabled or AutonomyGateEvaluator.ReasonRoleNotAllowed;

    /// <summary>
    /// A file write that names a secret file (port of tamma-desktop #1021): an <c>.env</c>
    /// file, a credential, a key, anything on the shared secret list, including a path a
    /// multi-path edit or a patch names. One floor before any classification, policy or dial:
    /// refused outright, so no grant, remembered answer or person lets it run.
    /// </summary>
    public const string ReasonSecretFile = "secret-file";

    /// <inheritdoc />
    public ToolLoopGateDecision Evaluate(string toolName, string? argumentsJson)
        => Evaluate(toolName, argumentsJson, _dial);

    /// <inheritdoc />
    public ToolLoopGateDecision Evaluate(string toolName, string? argumentsJson, int dial)
    {
        // The secret-file floor (port of tamma-desktop #1021) comes first: it does not
        // depend on the catalog, the policy, break-glass or the dial.
        if (Actions.FilePathScreen.WritesSecretFile(toolName, argumentsJson))
        {
            _logger?.LogWarning(
                "Autonomy gate REFUSED tool '{ToolName}': it writes a secret file", toolName?.Trim());
            return new ToolLoopGateDecision(
                ToolLoopGateOutcome.Denied, new ActionKey(ActionNamespace.Tool, ToolAction.FileWrite.ToWire()),
                AutonomyDial.AlwaysHuman, dial, ReasonSecretFile);
        }


        // Owner rule (2026-12-06): every command maps to an action, with no fallback.
        // A name with no catalog action is never allowed silently (it was, under epic
        // D2): it is denied to a person at every dial, as Tamma Desktop's unknown tool
        // is always-ask. The boot validator keeps every registered executor in the
        // catalog, so only a name nothing registered reaches this.
        if (!TryResolveKey(toolName, argumentsJson, out var key)
            || !ActionCatalog.TryGet(key, out var descriptor) || descriptor is null)
        {
            var name = string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName.Trim();
            _logger?.LogWarning(
                "Autonomy gate DENIED tool '{ToolName}': it maps to no catalog action, so a person decides",
                name);
            return new ToolLoopGateDecision(
                ToolLoopGateOutcome.Denied, new ActionKey(ActionNamespace.Tool, name),
                AutonomyDial.AlwaysHuman, dial, ReasonUnknownTool);
        }

        return EvaluateResolved(key, descriptor, dial);
    }

    /// <inheritdoc />
    public ToolLoopGateDecision EvaluateAction(ActionKey key, int dial)
    {
        if (!ActionCatalog.TryGet(key, out var descriptor) || descriptor is null)
        {
            _logger?.LogWarning("Autonomy gate DENIED action '{ActionKey}': it is not in the catalog, so a person decides", key.ToWire());
            return new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, key, AutonomyDial.AlwaysHuman, dial, ReasonUnknownTool);
        }
        return EvaluateResolved(key, descriptor, dial);
    }

    private ToolLoopGateDecision EvaluateResolved(ActionKey key, ActionDescriptor descriptor, int dial)
    {
        if (!(_enforceableOverride?.Invoke(descriptor) ?? descriptor.Enforceable))
        {
            return new ToolLoopGateDecision(
                ToolLoopGateOutcome.Allowed, key, null, dial, "not-enforceable");
        }

        var (minAutonomy, source) = ResolveMinAutonomy(descriptor, out var breakGlass, out var snapshot);
        if (source == ActionAssignmentSource.BreakGlass)
        {
            // 43-5 F11 — the operator's break-glass override suspended the F6
            // fail-closed substitution for this call. NOT a pass: the shipped
            // threshold below still applies (effect:mcp.tool.invoke and the three
            // human-acceptor document types still block), and only the SUBSTITUTED
            // AlwaysHuman was skipped. Loud at ERROR on every bypassed call; the
            // durable audit row is emitted by InlineToolLoopRunner, which is on
            // an async path (this gate is sync by design — 43-5 AC12).
            _logger?.LogError(
                "GOVERNANCE BREAK-GLASS BYPASS (tool loop): the governance policy snapshot has "
                + "never loaded, and the break-glass override (engaged until {ExpiresAt:O}, "
                + "reason: {Reason}) let this call resolve on shipped defaults instead of failing "
                + "closed: Action={ActionKey}, MinAutonomy={MinAutonomy}, Dial={Dial}",
                breakGlass?.ExpiresAtUtc, breakGlass?.ReasonOrUnspecified,
                key.ToWire(), minAutonomy, dial);

            return new ToolLoopGateDecision(
                IsAutomated(minAutonomy, dial)
                    ? ToolLoopGateOutcome.Allowed
                    : ToolLoopGateOutcome.Denied,
                key, minAutonomy, dial,
                IsAutomated(minAutonomy, dial)
                    ? AutonomyGateEvaluator.ReasonBreakGlassBypass
                    : minAutonomy == AutonomyDial.AlwaysHuman
                        ? AutonomyGateEvaluator.ReasonAlwaysHuman : AutonomyGateEvaluator.ReasonBelowMinAutonomy,
                breakGlass);
        }

        if (source == ActionAssignmentSource.Unavailable)
        {
            // 43-5 F6 — the governance snapshot has never loaded, so "no ceiling
            // row" is ignorance, not policy. Fail CLOSED and say so distinctly:
            // this is NOT the same event as "policy says this needs a person".
            _logger?.LogError(
                "Autonomy gate DENIED tool call because the governance policy snapshot has "
                + "never loaded (fail-closed, 43-5 F6): Action={ActionKey}, Dial={Dial}",
                key.ToWire(), dial);
            return new ToolLoopGateDecision(
                ToolLoopGateOutcome.Denied, key, minAutonomy, dial,
                AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable);
        }

        // A tenant or platform row that turns the action off, or limits it to roles, holds
        // here too (the HTTP seam always honoured it). This seam carries no role, so any role
        // restriction refuses. Neither is a dial setting: no grant, memory or person allows it.
        if (snapshot is not null && AutonomyGateEvaluator.ResolveDenyControl(descriptor, snapshot) is { } control)
        {
            _logger?.LogWarning(
                "Autonomy gate DENIED tool call: Action={ActionKey} is {Control} by policy", key.ToWire(), control);
            return new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, key, minAutonomy, dial, control);
        }

        if (IsAutomated(minAutonomy, dial))
        {
            return new ToolLoopGateDecision(
                ToolLoopGateOutcome.Allowed, key, minAutonomy, dial, AutonomyGateEvaluator.ReasonAutomated);
        }

        // A denial under enforcement is never swallowed silently (epic audit
        // rule) — the full 43-9 audit event family lands with the seams story;
        // until then the structured warning is the trail.
        _logger?.LogWarning(
            "Autonomy gate DENIED tool call: Action={ActionKey}, MinAutonomy={MinAutonomy}, Dial={Dial}",
            key.ToWire(), minAutonomy, dial);
        return new ToolLoopGateDecision(
            ToolLoopGateOutcome.Denied, key, minAutonomy, dial,
            minAutonomy == AutonomyDial.AlwaysHuman
                        ? AutonomyGateEvaluator.ReasonAlwaysHuman : AutonomyGateEvaluator.ReasonBelowMinAutonomy);
    }

    /// <summary>
    /// The threshold's data source (Story 43-5): the assignment ladder when the
    /// snapshot provider is wired (production DI), else the internal rehearsal
    /// seam, else the shipped catalog default — the 43-4 shape, unchanged. The
    /// returned provenance is <see cref="ActionAssignmentSource.Unavailable"/>
    /// when the snapshot has never loaded (43-5 F6).
    /// </summary>
    private (int MinAutonomy, ActionAssignmentSource Source) ResolveMinAutonomy(
        ActionDescriptor descriptor, out BreakGlassState? breakGlass, out GovernancePolicySnapshot? snapshot)
    {
        breakGlass = null;
        snapshot = null;
        if (_minAutonomyOverride is not null)
        {
            return (_minAutonomyOverride(descriptor), ActionAssignmentSource.SystemDefault);
        }
        if (_snapshots is not null)
        {
            snapshot = _snapshots.GetSnapshotForAmbient(_tenantContext?.TenantId);
            var state = _breakGlass?.Current();
            var resolved = AutonomyGateEvaluator.ResolveEffectiveMinAutonomy(
                descriptor, snapshot, state, _snapshots as IShippedLevelResolver);
            if (resolved.Source == ActionAssignmentSource.BreakGlass)
            {
                breakGlass = state;
            }
            return resolved;
        }
        return (CatalogDefaultShippedLevelResolver.Instance.EffectiveShippedLevel(descriptor.Key),
            ActionAssignmentSource.SystemDefault);
    }

    /// <summary>
    /// THE v1 dial semantics, in one place: automated iff
    /// <c>dial &gt;= minAutonomy</c>. <see cref="AutonomyDial.AlwaysHuman"/> is
    /// strictly above <see cref="AutonomyDial.Max"/>, so it blocks at every
    /// valid dial position with no special case.
    /// </summary>
    internal static bool IsAutomated(int minAutonomy, int dial) => dial >= minAutonomy;

    private bool TryResolveKey(string toolName, string? argumentsJson, out ActionKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(toolName)) return false;

        // TRIM before resolving (review LOW-6, 2026-07-31). The name comes off a
        // model's tool call, and both resolution routes are exact-prefix/exact-key
        // matches: `" mcp__server__tool"` missed `IsMcpToolName`'s StartsWith and
        // came back UNCATALOGUED — i.e. Allowed — where `"mcp__server__tool"` is
        // Denied. No capability exists behind an MCP name today (no executor is
        // registered), so nothing was reachable through the gap, but a governance
        // pin a leading space evades is not a pin. The whitespace guard above
        // already treats blank as unresolvable; this makes the rest of the string
        // agree with it.
        toolName = toolName.Trim();

        // git_operations is the one argument-bound split (43-2 AC8): grade by
        // the call's subcommand; bare/unparseable grades as .write (fail-safe).
        if (string.Equals(toolName, "git_operations", StringComparison.OrdinalIgnoreCase))
        {
            return ToolNameAliases.TryResolveGit(TryReadSubcommand(argumentsJson), out key);
        }

        if (!ToolNameAliases.TryResolve(toolName, out key))
        {
            return false;
        }

        // Story 42-10 (AC6, D7) — a shell command that READS a secret value is
        // reclassified from tool:shell_execute to effect:secret.read (level 90),
        // the same resolution-time split as git_operations above. Best-effort (the
        // sandbox is the control); named gaps documented on ShellSecretReadScreen.
        if (key.Ns == ActionNamespace.Tool
            && string.Equals(key.Key, ToolAction.ShellExecute.ToWire(), StringComparison.Ordinal)
            && Actions.ShellSecretReadScreen.Matches(TryReadCommand(argumentsJson), _shellSecretPaths))
        {
            key = new ActionKey(ActionNamespace.Effect, ExternalEffect.SecretRead.ToWire());
        }

        // Graded by the path, as Tamma Desktop: a file read or search of secret material is
        // effect:secret.read, and a file write to an agent's permissions or config (hooks,
        // subagents, skills, the test command) is effect:fs.write.agent-permissions.
        if (key.Ns == ActionNamespace.Tool
            && (key.Key == ToolAction.FileRead.ToWire() || key.Key == ToolAction.SearchCode.ToWire())
            && Actions.FilePathScreen.ReadsSecret(argumentsJson))
        {
            key = new ActionKey(ActionNamespace.Effect, ExternalEffect.SecretRead.ToWire());
        }
        else if (key.Ns == ActionNamespace.Tool && key.Key == ToolAction.FileWrite.ToWire()
            && Actions.FilePathScreen.WritesAgentPermissions(argumentsJson))
        {
            key = new ActionKey(ActionNamespace.Effect, ExternalEffect.AgentPermissionsWrite.ToWire());
        }

        return true;
    }

    /// <summary>Read the shell tool's <c>command</c> argument (null when absent/unparseable).</summary>
    private static string? TryReadCommand(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("command", out var cmd)
                   && cmd.ValueKind == System.Text.Json.JsonValueKind.String
                ? cmd.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static string? TryReadSubcommand(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("subcommand", out var sub)
                   && sub.ValueKind == System.Text.Json.JsonValueKind.String
                ? sub.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // unparseable arguments grade as .write via TryResolveGit's fail-safe
        }
    }
}
