using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Data;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// <c>tool.approval</c> → <c>decision</c>: the runner's agent (Claude Code, through its
/// PreToolUse hook) asks before each tool call, and the tenant's Orchestrator answers with the
/// same steps a server-side agent's tool call goes through (<see cref="InlineToolLoopRunner"/>):
/// <list type="number">
///   <item><description>the tenant's own dial (its base acceptance rules, read per ask; port of
///   Tamma Desktop #595) against the action's level from the policy snapshot, by rule (no model
///   call, no database write before the answer);</description></item>
///   <item><description>above the dial: a grant that covers this run (<c>correlationId</c> = the
///   Tamma session id, so one "this run may use the shell" covers every later call);</description></item>
///   <item><description>then a person's remembered answer for the same request shape;</description></item>
///   <item><description>otherwise the call is refused and one pending ask is minted for the run
///   (idempotent), which reaches a person through the Orchestrator's approval flow.</description></item>
/// </list>
/// A shell call is read first by Desktop's shell reader when one is pinned
/// (<see cref="IShellCommandReader"/>, port of Desktop #584): a reading above the shell's own
/// level grades the call as the reading's action (<see cref="ShellReadingGate"/>), and a reader
/// that fails makes it <c>shell.opaque</c>, a person's at every dial. The received event records
/// the reading by names only (actions, levels, programs, causes), never the command. A call the
/// reader marks <c>unclear</c>, raised only by its reading, goes to <see cref="ShellJudge"/>
/// (port of Desktop #587): the Orchestrator's model names its actions and the reader's engine
/// decides by their levels; an allow is <c>llm_judged</c> and is never remembered.
/// A tool with no catalog action is refused with no ask: nothing a person allows could let it
/// run. A dial that cannot be read decides nothing automatically (the answer is <c>failed</c>).
/// The answer is <c>{decision: allow|deny, decidedBy, reason?, authorizationId?}</c>. A
/// failure answers <c>deny</c> (fail closed). A clear allow (by rule, or a grant for the run) is
/// sent before its records are written (<see cref="RunnerHandled.RecordAfterReply"/>): it waits
/// on no write. A refusal and an ask are recorded first; a remembered answer, a break-glass
/// allow and a judged allow run only once recorded (<see cref="RunnerHandled.RequiresRecord"/>).
/// While the tenant's records cannot be saved (<see cref="RunnerRecordHealth"/>), nothing is
/// allowed automatically: what the rules, a remembered answer, break glass or the judge would
/// allow is asked of a person instead (Desktop #860), and refused when that ask cannot be saved.
/// A grant still allows: it is a person's own answer, already saved.
/// The received event records the tool, the action,
/// the decision, who decided and how long it took; never the tool's input, which can hold
/// secrets. A failed decision is not kept, so a resend of the same ask is decided again.
/// </summary>
public sealed class RunnerToolApprovalHandler(IServiceScopeFactory scopes, ILogger<RunnerToolApprovalHandler> logger)
    : IRunnerMessageHandler
{
    public const string MessageType = "tool.approval";

    private const string AskUserQuestionTool = "AskUserQuestion";
    private static readonly ActionKey AskPersonKey = new(ActionNamespace.Effect, ExternalEffect.AgentAskPerson.ToWire());

    /// <summary>The <c>seam</c> tag on this handler's gate events.</summary>
    public const string Seam = "runner-channel";

    /// <summary>The gate reason of an ask made because the tenant's records cannot be saved.</summary>
    public const string StorageTroubleReason = "storage_trouble";

    private const string StorageTroubleAsked =
        "Tool call refused for now: Tamma cannot save its records, so it allows nothing by itself until it can.";

    private const string StorageTroubleNotAsked =
        StorageTroubleAsked + " The ask for a person could not be saved either. Continue without it.";

    private const int MaxRoleLength = 64;

    // One APPROVAL.REQUESTED event per pending ask, however many calls of a run join it.
    private readonly HashSet<Guid> _recordedAsks = new();
    private readonly object _recordedGate = new();

    private bool FirstRecord(Guid id)
    {
        lock (_recordedGate)
        {
            if (_recordedAsks.Count > 10_000) _recordedAsks.Clear();
            return _recordedAsks.Add(id);
        }
    }

    public string Type => MessageType;

    public async Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var tool = message.Data["tool"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? t.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(tool) || tool.Length > 200)
            return new RunnerHandled(RunnerMessage.Error(message, "bad_request", "tool is required."));
        var input = message.Data["input"] is JsonObject o ? o.ToJsonString() : "{}";
        var turn = message.Data["turn"] is JsonValue tv && tv.TryGetValue<int>(out var n) ? n : 0;
        var role = message.Data["role"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.String ? rv.GetValue<string>().Trim() : null;
        if (role is { Length: > MaxRoleLength }) role = role[..MaxRoleLength];
        if (string.IsNullOrEmpty(role)) role = null;
        var context = ShellReadContext.From(message.Data["context"]);

        Answer answer;
        try
        {
            answer = await DecideAsync(session, tool, input, role, turn, context, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A runner tool approval could not be decided (tenant {TenantId}, session {SessionId}); refused.",
                session.TenantId, session.SessionId);
            answer = new Answer("deny", "failed", null,
                $"Tool call refused: Tamma could not decide on '{tool}' just now. Continue without it.", null, null);
        }

        var ms = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
        return new RunnerHandled(
            RunnerMessage.Reply(message, "decision", new
            {
                decision = answer.Decision,
                decidedBy = answer.DecidedBy,
                reason = answer.Reason,
                authorizationId = answer.AuthorizationId,
            }),
            new
            {
                tool, actionKey = answer.ActionKey, decision = answer.Decision, decidedBy = answer.DecidedBy, dial = answer.Dial, decisionMs = ms,
                reading = RecordOf(answer.Reading),
                judge = RecordOf(answer.Judgement),
            })
        {
            // Not kept: the runner's resend of this ask is decided again.
            Failed = answer.DecidedBy == "failed",
            RecordAfterReply = answer.ClearAllow,
            // Any other allow runs only once its record is saved.
            RequiresRecord = answer.Decision == "allow" && !answer.ClearAllow,
            AfterReply = answer.AfterReply,
        };
    }

    private async Task<Answer> DecideAsync(
        RunnerChannelSession session, string tool, string input, string? role, int turn, ShellReadContext context, CancellationToken ct)
    {
        if (session.TenantId == Guid.Empty)
            throw new InvalidOperationException("A runner session without a tenant cannot be decided for.");
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<ITenantContext>().SetTenantId(session.TenantId);
        var gate = services.GetRequiredService<IToolLoopAutonomyGate>();

        // The tenant's own dial (port of Desktop #595). Unreadable: nothing is decided
        // automatically, and the failed answer is not kept, so a resend is decided again.
        var dial = await services.GetRequiredService<IToolLoopDialSource>().ResolveAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The tenant's dial could not be read.");
        var decision = gate.Evaluate(tool, input, dial);

        // Read again after the reader and the judge, which take time: a record that failed meanwhile counts.
        var health = services.GetService<RunnerRecordHealth>();
        bool Trouble() => health?.IsFailing(session.TenantId) == true;

        // Desktop's shell reader (when pinned) reads the command; a reading only raises the call.
        ShellReading? reading = null;
        ShellJudgement? judgement = null;
        var reader = services.GetService<IShellCommandReader>();
        if (reader is { IsConfigured: true } && ShellCommandOf(tool, input) is { } command)
        {
            var shell = decision;
            reading = await reader.ReadAsync(command, context, dial, ct).ConfigureAwait(false);
            decision = ShellReadingGate.Apply(gate, shell, reading, dial);

            // #587: a call the reader could not read clearly (routing kind "unclear") that the
            // reading alone raised, refused by the dial only, goes to the Orchestrator's model, which
            // names its actions; the engine decides by their levels and the tenant's policy is
            // applied to each named action. An allow restores the shell's own decision, never more.
            // Never while records fail: its allow would be automatic, so the person is asked.
            if (!Trouble() && reading.RoutingKind == UnclearKind && decision.IsDenied && !shell.IsDenied && IsJudgeable(decision)
                && services.GetService<ShellJudge>() is { } judge && services.GetService<IShellJudgeModel>() is { } model)
            {
                judgement = ShellJudge.UnderPolicy(
                    await judge.JudgeAsync(session.TenantId, command, context, dial, model, ct).ConfigureAwait(false),
                    gate, shell, dial);
                if (judgement.Allowed)
                    return new Answer("allow", "llm_judged", shell.ActionKey?.ToWire(), null, null, dial) { Reading = reading, Judgement = judgement };
            }
        }
        return await AnswerAsync(session, tool, input, role, turn, decision, dial, Trouble(), services, ct).ConfigureAwait(false)
            with { Reading = reading, Judgement = judgement };
    }

    private const string UnclearKind = "unclear";

    /// <summary>
    /// A refusal the judge may look at: one by the dial, on a policy that was read. A refusal by
    /// policy (turned off, limited to roles, an unreadable policy) never reaches the model.
    /// </summary>
    private static bool IsJudgeable(ToolLoopGateDecision decision) =>
        decision.BreakGlass is null
        && decision.Reason is AutonomyGateEvaluator.ReasonBelowMinAutonomy or AutonomyGateEvaluator.ReasonAlwaysHuman;

    private async Task<Answer> AnswerAsync(
        RunnerChannelSession session, string tool, string input, string? role, int turn,
        ToolLoopGateDecision decision, int dial, bool trouble, IServiceProvider services, CancellationToken ct)
    {
        var broker = services.GetService<ToolLoopAuthorizationBroker>();
        var gateEvents = services.GetService<ActionGateEventsService>();
        var correlation = session.SessionId;
        var actionKey = decision.ActionKey?.ToWire();
        if (decision.BreakGlass is { } breakGlass && gateEvents is not null)
        {
            try
            {
                await gateEvents.EmitBreakGlassBypassAsync(
                    actionKey ?? tool, actionGroupWire: null, breakGlass, seam: Seam,
                    outcome: decision.IsDenied || trouble ? "denied" : "automated", autonomyLevel: decision.Dial,
                    effectiveMinAutonomy: decision.MinAutonomy, tenantId: session.TenantId, correlationId: correlation,
                    degradedReason: AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable).ConfigureAwait(false);
            }
            catch (Exception ex) when (trouble && ex is not OperationCanceledException)
            {
                // Break glass allows nothing while records fail, so its record must not stop a
                // person's grant or the ask.
                logger.LogError(ex, "A break-glass record could not be saved (tenant {TenantId}, session {SessionId}).",
                    session.TenantId, session.SessionId);
            }
        }
        // The agent's question goes to a person as agent.question (RunnerAgentQuestionHandler).
        // As a tool approval an allow would let the agent answer itself, so it is refused at any dial.
        if (decision.ActionKey == AskPersonKey || string.Equals(tool, AskUserQuestionTool, StringComparison.OrdinalIgnoreCase))
            return new Answer("deny", "refused", actionKey,
                "Question refused: it goes to the person through Tamma, not as a tool call.", null, dial);
        if (!decision.IsDenied && !trouble)
            return new Answer("allow", decision.BreakGlass is null ? "rules" : "break_glass", actionKey, null, null, dial)
            {
                // Break glass (an unreadable policy) is recorded before the call runs.
                ClearAllow = decision.BreakGlass is null,
            };

        // Would be allowed, but the tenant's records cannot be saved: a person is asked instead.
        var storageAsk = !decision.IsDenied;
        var reason = storageAsk ? StorageTroubleAsked : InlineToolLoopRunner.ComposeDenialMessage(tool, decision);

        // A tool with no catalog action, or one the policy turned off or limited to roles:
        // nothing a grant, a memory or a person could allow, so no ask is minted and none is promised.
        if (actionKey is null || CatalogDefaultToolLoopAutonomyGate.IsRefusedOutright(decision.Reason))
            return new Answer("deny", "refused", actionKey, reason, null, dial);

        if (broker is not null)
        {
            // Consuming a grant is its durable record, before the answer; the authorized event is
            // written after the reply, in a scope of its own (this one is gone by then).
            var grant = await broker.TryCoverAsync(actionKey, correlation, ct).ConfigureAwait(false);
            if (grant is not null)
            {
                var (grantTenant, grantUser, grantId) = (grant.TenantId, grant.UserId, grant.Id);
                string grantKey = actionKey;
                return new Answer("allow", "grant", actionKey, null, grant.Id, dial)
                {
                    ClearAllow = true,
                    AfterReply = gateEvents is null ? null : () => EmitAuthorizedAsync(session.TenantId, grantTenant, grantUser, grantKey, correlation, grantId),
                };
            }
        }

        // A remembered answer, only where it can be recorded and the tenant's policy was read.
        // An ask made only because records fail is never remembered: it says nothing about the call.
        var shape = decision.BreakGlass is null && !storageAsk ? ApprovalShape.For(actionKey, tool, input, decision.Reason) : null;
        if (broker is not null && gateEvents is not null && shape?.Key is { } shapeKey)
        {
            var remembered = await broker.RecallAsync(shapeKey, ct).ConfigureAwait(false);
            // A remembered allow is automatic, so while records fail the person is asked; a
            // remembered refusal still refuses.
            if (remembered is not null && trouble && remembered.Decision == "allow")
            {
                storageAsk = true;
                reason = StorageTroubleAsked;
            }
            else if (remembered is not null)
            {
                await gateEvents.EmitAnsweredFromMemoryAsync(remembered, actionKey, correlation, tool, role, turn, Seam).ConfigureAwait(false);
                return remembered.Decision == "allow"
                    ? new Answer("allow", "memory", actionKey, null, null, dial)
                    : new Answer("deny", "memory", actionKey,
                        $"Tool call refused: a person chose to always refuse '{remembered.ShapeDisplay}' for this team. Continue without it.", null, dial);
            }
        }

        if (broker is null)
            return new Answer("deny", "refused", actionKey, storageAsk ? StorageTroubleNotAsked : reason, null, dial);

        var ask = new ToolApprovalAsk(actionKey, correlation, decision.Dial, decision.MinAutonomy,
            storageAsk ? StorageTroubleReason : decision.Reason, tool,
            ToolApprovalAsk.ShownCommand(tool, input), role, turn)
        {
            ShapeKey = shape?.Key,
            ShapeDisplay = shape?.Display,
        };
        var pending = await broker.EnsurePendingAsync(ask, ct).ConfigureAwait(false);
        // The ask cannot be saved either: refused, and not kept, so a resend is decided again.
        if (pending is null && trouble)
            return new Answer("deny", "failed", actionKey, StorageTroubleNotAsked, null, dial);
        if (gateEvents is not null && (pending is null || FirstRecord(pending.Id)))
            await gateEvents.EmitApprovalRequestedAsync(pending?.TenantId ?? session.TenantId, pending?.UserId, pending?.Id, ask, Seam).ConfigureAwait(false);
        return new Answer("deny", "asked", actionKey,
            reason + (pending is null ? string.Empty : " A person has been asked; once they allow it, the same call will go through."),
            pending?.Id, dial);
    }

    // Throws when it cannot be saved, so the host queues it and retries.
    private async Task EmitAuthorizedAsync(Guid sessionTenant, Guid? tenantId, Guid? userId, string actionKey, string correlation, Guid grantId)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenantId(sessionTenant);
        await scope.ServiceProvider.GetRequiredService<ActionGateEventsService>()
            .EmitAuthorizedAsync(tenantId, userId, actionKey, correlation, grantId, mustNotSwallow: true).ConfigureAwait(false);
    }

    private sealed record Answer(string Decision, string DecidedBy, string? ActionKey, string? Reason, Guid? AuthorizationId, int? Dial)
    {
        /// <summary>Answered before its records are written (<see cref="RunnerHandled.RecordAfterReply"/>).</summary>
        public bool ClearAllow { get; init; }

        /// <summary>This answer's own records, written after the reply.</summary>
        public Func<Task>? AfterReply { get; init; }

        public ShellReading? Reading { get; init; }

        public ShellJudgement? Judgement { get; init; }
    }

    /// <summary>
    /// The shell command of a call the reader reads: a tool graded as the shell
    /// (<c>tool:shell_execute</c>) whose input has a <c>command</c> string. Null for any other call
    /// (a background shell's output or stop has no command).
    /// </summary>
    internal static string? ShellCommandOf(string tool, string input)
    {
        if (!ToolNameAliases.TryResolve(tool.Trim(), out var key)
            || key != new ActionKey(ActionNamespace.Tool, ToolAction.ShellExecute.ToWire()))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The judgement as recorded: outcome, model, named actions and levels; never the command, prompt or reply.</summary>
    private static object? RecordOf(ShellJudgement? j) => j is null ? null : new
    {
        outcome = j.Outcome,
        modelCalled = j.ModelCalled,
        model = j.Model,
        actionId = j.ActionId,
        level = j.Level,
        delayMs = j.DelayMs,
        inputTokens = j.InputTokens,
        outputTokens = j.OutputTokens,
        costUsd = j.CostUsd,
        actions = j.Actions.Select(a => new { part = a.Part, action = a.ActionId, level = a.Level }),
    };

    /// <summary>The reading as recorded: names, levels and codes only, never the command.</summary>
    private static object? RecordOf(ShellReading? r) => r is null ? null : new
    {
        actionId = r.ActionId,
        level = r.Level,
        routingKind = r.RoutingKind,
        failure = r.Failure,
        // The reason is kept only when the reader gave a plain name (ProcessShellCommandReader).
        parts = r.Parts.Select(p => new { command = p.Command, subcommand = p.Subcommand, actionId = p.ActionId, level = p.Level, reason = p.Reason, raisedBy = p.RaisedBy, opaqueCause = p.OpaqueCause }),
    };
}
