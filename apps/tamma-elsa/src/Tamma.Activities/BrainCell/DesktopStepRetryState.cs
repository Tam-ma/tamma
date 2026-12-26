using System.Text.Json;
using Elsa.Workflows;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Central registry of all durable retry, backoff deadline, and wait-answer markers stored on a run
/// or activity context. Kept in one place so a requested change (e.g. PR #909) or stage reset can clear
/// every retry marker, counter, and answer marker with a single call.
/// </summary>
public static class DesktopStepRetryState
{
    // Workflow-scoped retry markers (persisted across backoff pauses and restarts for the active stage)
    public const string RetryStageIdProperty = "Tamma:BrainCell:TempRetryStageId";
    public const string RetryCountProperty = "Tamma:BrainCell:TempRetryCount";
    public const string RetryDeadlineMsProperty = "Tamma:BrainCell:TempRetryDeadlineMs";
    public const string RetryLastReceiptProperty = "Tamma:BrainCell:TempRetryLastReceipt";
    /// <summary>Set of unresolved stage ids (JSON array, or legacy single stage id string) that have already used their single automatic retry across temporary-retry/account-limit waits; a stage is removed when it succeeds, and the set is cleared on a person's answer.</summary>
    public const string RetryAutoRoundStageProperty = "Tamma:BrainCell:TempRetryAutoRoundStage";

    // Activity-scoped timer markers
    public const string RetryStepJsonProperty = "Tamma:BrainCell:TempRetryStepJson";
    public const string RetryTimerIdProperty = "Tamma:BrainCell:TempRetryTimerId";
    public const string RetryClaimedTimerIdProperty = "Tamma:BrainCell:TempRetryClaimedTimerId";

    // Answer markers (mirrors AutomaticAnswers.{Round,PersonOnly,HandedOver}Property so one call clears all)
    public const string WaitAutomaticRoundProperty = "Tamma:BrainCell:WaitAutomaticRound";
    public const string WaitPersonOnlyProperty = "Tamma:BrainCell:WaitPersonOnly";
    public const string WaitHandedOverProperty = "Tamma:BrainCell:WaitHandedOver";

    /// <summary>All workflow-level retry, backoff, and counter markers.</summary>
    public static readonly IReadOnlyList<string> WorkflowPropertyKeys = new[]
    {
        DesktopStepMailbox.LastingErrorReasonProperty,
        DesktopStepMailbox.StepSafeToRepeatProperty,
        DesktopStepMailbox.StepAbortedByPersonProperty,
        RetryStageIdProperty,
        RetryCountProperty,
        RetryDeadlineMsProperty,
        RetryLastReceiptProperty,
        RetryAutoRoundStageProperty,
    };

    /// <summary>All workflow-level wait answer markers.</summary>
    public static readonly IReadOnlyList<string> AnswerMarkerPropertyKeys = new[]
    {
        WaitAutomaticRoundProperty,
        WaitPersonOnlyProperty,
        WaitHandedOverProperty,
    };

    /// <summary>Clears only the per-step retry counters/deadlines/receipt markers, keeping <see cref="DesktopStepMailbox.LastingErrorReasonProperty"/> intact for the Advance activity.</summary>
    public static void ClearStepRetryCounters(IDictionary<string, object> properties)
    {
        properties.Remove(DesktopStepMailbox.StepSafeToRepeatProperty);
        properties.Remove(RetryStageIdProperty);
        properties.Remove(RetryCountProperty);
        properties.Remove(RetryDeadlineMsProperty);
        properties.Remove(RetryLastReceiptProperty);
    }

    /// <summary>Clears all workflow-level retry markers and counters (e.g. when PR #909 resets the run).</summary>
    public static void ClearWorkflowMarkers(IDictionary<string, object> properties)
    {
        foreach (var key in WorkflowPropertyKeys)
            properties.Remove(key);
    }

    /// <summary>Clears all workflow-level retry markers, counters, AND wait answer markers in one call.</summary>
    public static void ClearAllRetryAndAnswerMarkers(IDictionary<string, object> properties)
    {
        ClearWorkflowMarkers(properties);
        foreach (var key in AnswerMarkerPropertyKeys)
            properties.Remove(key);
    }

    /// <summary>Resets per-step retry markers when entering a step.</summary>
    public static void ClearStepMarkers(
        ActivityExecutionContext context,
        string stageId,
        string? stepJson = null)
    {
        var props = context.WorkflowExecutionContext.Properties;
        props.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
        props.Remove(RetryStageIdProperty);
        props.Remove(RetryCountProperty);
        props.Remove(RetryDeadlineMsProperty);
        props.Remove(RetryLastReceiptProperty);

        context.SetProperty(RetryStepJsonProperty, stepJson ?? string.Empty);
        context.SetProperty(RetryTimerIdProperty, string.Empty);
        context.SetProperty(RetryClaimedTimerIdProperty, string.Empty);
    }

    public static int GetRetryCount(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(RetryCountProperty, out var raw)
           && int.TryParse(DesktopStepMailbox.ExtractString(raw), out var n) ? n : 0;

    public static void SetRetryCount(ActivityExecutionContext context, string stageId, int count)
    {
        context.WorkflowExecutionContext.Properties[RetryStageIdProperty] = stageId;
        context.WorkflowExecutionContext.Properties[RetryCountProperty] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static long GetRetryDeadlineMs(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(RetryDeadlineMsProperty, out var raw)
           && long.TryParse(DesktopStepMailbox.ExtractString(raw), out var ms) ? ms : 0L;

    public static void EnsureFirstFailureRecorded(
        ActivityExecutionContext context,
        string stageId,
        long nowMs,
        long timeLimitMs,
        string? receiptJson)
    {
        var props = context.WorkflowExecutionContext.Properties;
        var sameStage = props.TryGetValue(RetryStageIdProperty, out var rawStage)
            && string.Equals(DesktopStepMailbox.ExtractString(rawStage), stageId, StringComparison.Ordinal);
        if (!sameStage)
        {
            props[RetryStageIdProperty] = stageId;
            props.Remove(RetryCountProperty);
            props.Remove(RetryDeadlineMsProperty);
            props.Remove(RetryLastReceiptProperty);
        }

        if (GetRetryDeadlineMs(context) <= 0)
            props[RetryDeadlineMsProperty] = (nowMs + timeLimitMs).ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(receiptJson))
            props[RetryLastReceiptProperty] = receiptJson;
    }

    public static string? GetLastReceipt(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(RetryLastReceiptProperty, out var raw)
            ? DesktopStepMailbox.ExtractString(raw) : null;

    /// <summary>Reads the set of unresolved stages that have used their automatic retry; legacy single-string state is treated as a set of one.</summary>
    public static HashSet<string> ReadTempRetryAutoRoundStages(IDictionary<string, object> properties)
    {
        var stages = new HashSet<string>(StringComparer.Ordinal);
        if (!properties.TryGetValue(RetryAutoRoundStageProperty, out var raw))
            return stages;
        var text = DesktopStepMailbox.ExtractString(raw)?.Trim();
        if (string.IsNullOrEmpty(text))
            return stages;

        if (text.StartsWith('['))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(text);
                if (parsed is not null)
                {
                    foreach (var entry in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(entry))
                            stages.Add(entry.Trim());
                    }
                    return stages;
                }
            }
            catch (JsonException)
            {
                // Fall back to treating as a single legacy stage id.
            }
        }

        stages.Add(text);
        return stages;
    }

    private static void WriteTempRetryAutoRoundStages(IDictionary<string, object> properties, HashSet<string> stages)
    {
        if (stages.Count == 0)
        {
            properties.Remove(RetryAutoRoundStageProperty);
            return;
        }
        var sorted = stages.OrderBy(s => s, StringComparer.Ordinal).ToList();
        properties[RetryAutoRoundStageProperty] = JsonSerializer.Serialize(sorted);
    }

    /// <summary>True when <paramref name="stageId"/> is in the set of unresolved stages that already used their single automatic retry.</summary>
    public static bool HasUsedTempRetryAutoRound(ActivityExecutionContext context, string? stageId)
        => HasUsedTempRetryAutoRound(context.WorkflowExecutionContext.Properties, stageId);

    /// <summary>True when <paramref name="stageId"/> is in the set of unresolved stages that already used their single automatic retry.</summary>
    public static bool HasUsedTempRetryAutoRound(IDictionary<string, object> properties, string? stageId)
        => !string.IsNullOrWhiteSpace(stageId) && ReadTempRetryAutoRoundStages(properties).Contains(stageId);

    /// <summary>Adds <paramref name="stageId"/> to the deduplicated set of unresolved stages (bounded by the flow's own stages).</summary>
    public static void MarkTempRetryAutoRoundUsed(IDictionary<string, object> properties, string stageId)
    {
        if (string.IsNullOrWhiteSpace(stageId))
            return;
        var stages = ReadTempRetryAutoRoundStages(properties);
        stages.Add(stageId);
        WriteTempRetryAutoRoundStages(properties, stages);
    }

    /// <summary>Removes <paramref name="stageId"/> from the unresolved set when that stage succeeds, leaving other unresolved stages intact.</summary>
    public static void ClearTempRetryAutoRoundForStage(IDictionary<string, object> properties, string? stageId)
    {
        if (string.IsNullOrWhiteSpace(stageId))
            return;
        var stages = ReadTempRetryAutoRoundStages(properties);
        if (stages.Remove(stageId))
            WriteTempRetryAutoRoundStages(properties, stages);
    }

    /// <summary>Clears the entire unresolved-stage set (called on a person's answer, matching today's rule across flows).</summary>
    public static void ClearTempRetryAutoRound(IDictionary<string, object> properties)
        => properties.Remove(RetryAutoRoundStageProperty);

    /// <summary>True for real wait causes that share the single automatic retry budget per unresolved reading step (never ordinary <c>same_result_after_answer</c>).</summary>
    public static bool IsTempRetryWaitReason(string? reasonCode)
        => reasonCode is StepErrorClassifier.TemporaryErrorExhausted
            or StepErrorClassifier.RetryAfterExceedsWindow
            or StepErrorClassifier.AccountLimit;
}
