using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Suspends a Desktop Brain workflow on a durable Elsa bookmark when human input is needed
/// (a question, a plan decision, per-action approval, or escalation), paired with a durable
/// Elsa expiry timer (<c>DelayFor</c>).
///
/// <para>The bridge returns a non-terminal <c>await_human</c> directive carrying the question,
/// options and <c>expires_at_ms</c>. Resuming via <c>POST /internal/brain/v1/workflows/respond</c>
/// routes <see cref="OutcomeResponded"/> (or <see cref="OutcomeExpired"/> if the deadline passed).
/// If the durable timer fires first, the activity routes <see cref="OutcomeExpired"/> so waits
/// never hang indefinitely.</para>
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Wait For Human Response",
    "Suspend on a durable bookmark for a user decision or approval, with an automatic expiry timer")]
[FlowNode(OutcomeResponded, OutcomeExpired)]
public class WaitForHumanResponseActivity : Activity
{
    public const string OutcomeResponded = "Responded";
    public const string OutcomeExpired = "Expired";

    public const string HumanWaitBookmarkName = "tamma-brain-human-wait";
    public const int DefaultTimeoutSeconds = 3600;
    public const int MaxTimeoutSeconds = 86400;

    /// <summary>Wait with no deadline (used by Desktop triage questions; the user answers when ready).</summary>
    public const int NoTimeout = -1;

    private const string ExpiresAtMsProperty = "Tamma:BrainCell:WaitExpiresAtMs";
    private const string WaitIdProperty = "Tamma:BrainCell:WaitId";
    private const string WaitStartedAtMsProperty = "Tamma:BrainCell:WaitStartedAtMs";
    private const string ResolvedWaitIdProperty = "Tamma:BrainCell:ResolvedWaitId";

    private readonly ILogger<WaitForHumanResponseActivity>? _logger;

    [Input(Description = "Stage id currently paused for human input")]
    public Input<string> StageId { get; set; } = new(string.Empty);

    [Input(Description = "Unique identifier for this wait prompt")]
    public Input<string> WaitId { get; set; } = new(string.Empty);

    [Input(Description = "Kind of human wait: question | plan_decision | action_approval | escalation")]
    public Input<string> WaitKind { get; set; } = new("question");

    [Input(Description = "Optional machine-readable reason code explaining why the run paused")]
    public Input<string?> ReasonCode { get; set; } = new((string?)null);

    [Input(Description = "Prompt shown to the user")]
    public Input<string> Question { get; set; } = new(string.Empty);

    [Input(Description = "JSON array of allowed choice objects ([{\"id\":\"approve\",\"label\":\"Approve\"}])")]
    public Input<string?> OptionsJson { get; set; } = new((string?)null);

    [Input(Description = "Optional JSON array of open questions ([{\"id\":\"q1\",\"text\":\"...\",\"options\":[\"...\"]}])")]
    public Input<string?> QuestionsJson { get; set; } = new((string?)null);

    [Input(Description = "Optional action key when pausing for per-action approval")]
    public Input<string?> ActionKey { get; set; } = new((string?)null);

    [Input(Description = "Optional flag indicating the document went ahead on stated assumptions")]
    public Input<bool?> Assumed { get; set; } = new((bool?)null);

    [Input(Description = "Optional reason why the document went ahead on stated assumptions")]
    public Input<string?> AssumptionReason { get; set; } = new((string?)null);

    [Input(Description = "Wait timeout in seconds before automatic expiry (default 3600)")]
    public Input<int> TimeoutSeconds { get; set; } = new(DefaultTimeoutSeconds);

    [Output(Description = "Choice selected by the user (null if expired)")]
    public Output<string?> Choice { get; set; } = default!;

    [Output(Description = "Optional short user answer or guidance")]
    public Output<string?> Answer { get; set; } = default!;

    [Output(Description = "True when the wait expired without a timely response")]
    public Output<bool> TimedOut { get; set; } = default!;

    [JsonConstructor]
    public WaitForHumanResponseActivity() { }

    public WaitForHumanResponseActivity(ILogger<WaitForHumanResponseActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (string.IsNullOrWhiteSpace(stage))
            throw new InvalidOperationException("WaitForHumanResponseActivity requires a StageId.");

        // Capture the pre-turn saved bookmark anchor before writing the new directive so an
        // empty waitId (e.g. git-commit-push / repo-hygiene) and every event id in this turn
        // stay identical across a pre-save kill/replay while differing between two honest waits.
        var turnAnchor = DesktopEventLedger.AnchorTurn(context);

        var waitId = WaitId.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(waitId))
            waitId = DeterministicWaitId(context.WorkflowExecutionContext.Id, turnAnchor, stage);

        var waitKind = WaitKind.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(waitKind))
            waitKind = "question";

        var question = Question.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(question))
            question = $"Input required for stage '{stage}'.";

        var reasonCode = ReasonCode.GetOrDefault(context);
        var options = ParseOptions(OptionsJson.GetOrDefault(context));
        var actionKey = ActionKey.GetOrDefault(context);
        var assumed = Assumed.GetOrDefault(context);
        var assumptionReason = AssumptionReason.GetOrDefault(context);
        var questions = ParseQuestions(QuestionsJson.GetOrDefault(context));

        var timeoutSeconds = TimeoutSeconds.GetOrDefault(context);
        var noTimeout = timeoutSeconds == NoTimeout;
        if (timeoutSeconds <= 0) timeoutSeconds = DefaultTimeoutSeconds;
        timeoutSeconds = Math.Clamp(timeoutSeconds, 1, MaxTimeoutSeconds);

        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var expiresAtMs = noTimeout ? 0L : time.GetUtcNow().AddSeconds(timeoutSeconds).ToUnixTimeMilliseconds();

        // The same wait can open again after an answer that changed nothing. That answer's claim is not this opening's, and the
        // deadline stays what it was: no number of such answers keeps a wait open.
        if (IsResolved(context, waitId))
        {
            context.WorkflowExecutionContext.Properties.Remove(ResolvedWaitIdProperty);
            if (!noTimeout && context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var stored)
                && DesktopStepMailbox.Read(stored) is { ExpiresAtMs: > 0 } before && before.WaitId == waitId)
                expiresAtMs = before.ExpiresAtMs.Value;
        }

        context.SetProperty(ExpiresAtMsProperty, expiresAtMs);
        context.SetProperty(WaitIdProperty, waitId);
        context.SetProperty(WaitStartedAtMsProperty, time.GetUtcNow().ToUnixTimeMilliseconds());
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.RanOutProperty);

        var bookmark = context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = HumanWaitBookmarkName,
            Callback = OnResponseAsync,
            AutoBurn = true,
        });

        // Durable Elsa timeout bookmark; completes this activity with OutcomeExpired if
        // no human response arrives before the deadline.
        if (!noTimeout)
            context.DelayFor(TimeSpan.FromMilliseconds(Math.Max(1, expiresAtMs - time.GetUtcNow().ToUnixTimeMilliseconds())), OnExpiredAsync);

        var directive = new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman,
            StageId = stage,
            BookmarkId = bookmark.Id,
            WaitId = waitId,
            WaitKind = waitKind,
            WaitReasonCode = string.IsNullOrWhiteSpace(reasonCode) ? null : reasonCode,
            Question = question,
            Options = options,
            ActionKey = string.IsNullOrWhiteSpace(actionKey) ? null : actionKey,
            Assumed = assumed == true ? true : null,
            AssumptionReason = assumed == true && !string.IsNullOrWhiteSpace(assumptionReason) ? assumptionReason : null,
            ExpiresAtMs = noTimeout ? null : expiresAtMs,
            Questions = questions.Count > 0 ? questions : null,
        };
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(directive);

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.AwaitingHuman,
            stageId: stage,
            actionKey: directive.ActionKey,
            waitId: waitId);

        _logger?.LogInformation(
            "Brain human wait {WaitId} at stage {Stage} ({Kind}): suspended for up to {TimeoutSeconds}s",
            waitId, stage, waitKind, noTimeout ? "unlimited" : timeoutSeconds);
        await ValueTask.CompletedTask;
    }

    private async ValueTask OnResponseAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        var waitId = context.GetProperty<string>(WaitIdProperty) ?? WaitId.GetOrDefault(context);
        if (!TryClaimWaitResolution(context, waitId))
        {
            _logger?.LogDebug("Brain human wait {WaitId} at stage {Stage}: already resolved by competing timer/respond — ignoring duplicate callback", waitId, stage);
            return;
        }

        var expiresAtMs = context.GetProperty<long>(ExpiresAtMsProperty);
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var acceptedAtMs = long.TryParse(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanAcceptedAtMs),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAcceptedAt)
            ? parsedAcceptedAt
            : nowMs;

        if (expiresAtMs > 0 && acceptedAtMs >= expiresAtMs)
        {
            await CompleteExpiredCoreAsync(context, stage, waitId).ConfigureAwait(false);
            return;
        }

        // Retention left the run alone while it waited; its age counts again from now.
        if (expiresAtMs == 0)
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.AnsweredAtProperty] = nowMs.ToString(CultureInfo.InvariantCulture);

        var choice = ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanChoice);
        var answer = ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanAnswer);
        var answeredBy = ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanAnsweredBy);

        var props = context.WorkflowExecutionContext.Properties;
        var waitCause = props.Remove(DesktopStepRetryState.WaitRealCauseProperty, out var rawCause)
            ? DesktopStepMailbox.ExtractString(rawCause)
            : ReasonCode.GetOrDefault(context);

        if (string.Equals(answeredBy, "user", StringComparison.OrdinalIgnoreCase))
            DesktopStepRetryState.ClearTempRetryAutoRound(props);
        else if (!string.IsNullOrWhiteSpace(choice)
                 && !string.Equals(choice.Trim(), "abort", StringComparison.OrdinalIgnoreCase)
                 && !string.Equals(choice.Trim(), "escalate", StringComparison.OrdinalIgnoreCase)
                 && DesktopStepRetryState.IsTempRetryWaitReason(waitCause))
            DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, stage);

        Choice.Set(context, choice);
        Answer.Set(context, answer);
        TimedOut.Set(context, false);

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.Resumed,
            stageId: stage,
            waitId: waitId,
            choice: choice,
            answeredBy: string.IsNullOrWhiteSpace(answeredBy) ? null : answeredBy,
            waitedMs: DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(WaitStartedAtMsProperty)));

        _logger?.LogInformation("Brain human wait {WaitId} at stage {Stage}: resumed with choice {Choice} (answered_by={AnsweredBy})",
            waitId, stage, choice, answeredBy ?? "unknown");
        await context.CompleteActivityWithOutcomesAsync(OutcomeResponded);
    }

    private async ValueTask OnExpiredAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        var waitId = context.GetProperty<string>(WaitIdProperty) ?? WaitId.GetOrDefault(context);
        if (!TryClaimWaitResolution(context, waitId))
        {
            _logger?.LogDebug("Brain human wait {WaitId} at stage {Stage}: already resolved before timer callback — ignoring duplicate expiry", waitId, stage);
            return;
        }

        await CompleteExpiredCoreAsync(context, stage, waitId).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomic single-winner guard stored in persisted <c>WorkflowExecutionContext.Properties</c>:
    /// under Elsa's distributed workflow lock, only the first of <c>OnResponseAsync</c> vs
    /// <c>OnExpiredAsync</c> claims resolution for <paramref name="waitId"/>; any competing
    /// callback becomes a clean no-op with zero duplicate events or lost updates.
    /// </summary>
    private static bool TryClaimWaitResolution(ActivityExecutionContext context, string? waitId)
    {
        if (string.IsNullOrWhiteSpace(waitId)) return true;
        if (IsResolved(context, waitId)) return false;
        context.WorkflowExecutionContext.Properties[ResolvedWaitIdProperty] = waitId;
        return true;
    }

    private static bool IsResolved(ActivityExecutionContext context, string waitId)
        => context.WorkflowExecutionContext.Properties.TryGetValue(ResolvedWaitIdProperty, out var existing)
           && string.Equals(DesktopStepMailbox.ExtractString(existing), waitId, StringComparison.Ordinal);

    private async ValueTask CompleteExpiredCoreAsync(ActivityExecutionContext context, string stage, string? waitId)
    {
        Choice.Set(context, (string?)null);
        Answer.Set(context, (string?)null);
        TimedOut.Set(context, true);
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepRetryState.WaitRealCauseProperty);
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.RanOutProperty] = "true";

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.HumanWaitExpired,
            stageId: stage,
            waitId: waitId,
            reasonCode: "human_wait_expired",
            waitedMs: DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(WaitStartedAtMsProperty)));

        _logger?.LogInformation("Brain human wait {WaitId} at stage {Stage}: expired", waitId, stage);
        await context.CompleteActivityWithOutcomesAsync(OutcomeExpired);
    }

    private static List<DesktopWaitQuestion> ParseQuestions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<DesktopWaitQuestion>>(json, DesktopStepMailbox.Json)?
                .Where(q => q is not null && !string.IsNullOrWhiteSpace(q.Id) && !string.IsNullOrWhiteSpace(q.Text))
                .Select(q => q with { Options = q.Options ?? Array.Empty<string>() })
                .ToList() ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static List<DesktopWaitOption> ParseOptions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new();
            var list = new List<DesktopWaitOption>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString()
                        : null;
                    var label = item.TryGetProperty("label", out var labelProp) && labelProp.ValueKind == JsonValueKind.String
                        ? labelProp.GetString()
                        : id;
                    if (!string.IsNullOrWhiteSpace(id))
                        list.Add(new DesktopWaitOption(id, string.IsNullOrWhiteSpace(label) ? id : label,
                            item.TryGetProperty("orchestrator", out var may) && may.ValueKind == JsonValueKind.True,
                            item.TryGetProperty("approves", out var approves) && approves.ValueKind == JsonValueKind.True,
                            item.TryGetProperty("action_key", out var action) && action.ValueKind == JsonValueKind.String ? action.GetString() : null));
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        list.Add(new DesktopWaitOption(s, s));
                }
            }
            return list;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static string DeterministicWaitId(string instanceId, string turnAnchor, string stage)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"wait|{instanceId}|{turnAnchor}|{stage}"));
        return $"wait-{Convert.ToHexString(hash)[..11].ToLowerInvariant()}";
    }

    private static string? ReadString(IDictionary<string, object>? input, string key)
        => input is not null && input.TryGetValue(key, out var v)
            ? DesktopStepMailbox.ExtractString(v)
            : null;
}
