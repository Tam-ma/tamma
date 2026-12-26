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
    /// <summary>Stage id that has already used its single automatic retry across temporary-retry/account-limit waits; cleared only by a person's answer or a succeeded step.</summary>
    public const string RetryAutoRoundStageProperty = "Tamma:BrainCell:TempRetryAutoRoundStage";

    // Activity-scoped timer markers
    public const string RetryStepJsonProperty = "Tamma:BrainCell:TempRetryStepJson";
    public const string RetryTimerIdProperty = "Tamma:BrainCell:TempRetryTimerId";
    public const string RetryClaimedTimerIdProperty = "Tamma:BrainCell:TempRetryClaimedTimerId";

    // Answer markers (mirrors AutomaticAnswers.{Round,PersonOnly,HandedOver}Property so one call clears all)
    public const string WaitAutomaticRoundProperty = "Tamma:BrainCell:WaitAutomaticRound";
    public const string WaitPersonOnlyProperty = "Tamma:BrainCell:WaitPersonOnly";
    public const string WaitHandedOverProperty = "Tamma:BrainCell:WaitHandedOver";
    /// <summary>Real underlying cause of the open wait (stored separately from the displayed reason_code, e.g. when a catalog ask overrides reason or a coded flow displays same_result_after_answer).</summary>
    public const string WaitRealCauseProperty = "Tamma:BrainCell:WaitRealCause";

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
        WaitRealCauseProperty,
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

    /// <summary>True when <paramref name="stageId"/> already used its single automatic retry across temporary-retry/account-limit failures.</summary>
    public static bool HasUsedTempRetryAutoRound(ActivityExecutionContext context, string? stageId)
        => !string.IsNullOrWhiteSpace(stageId)
           && context.WorkflowExecutionContext.Properties.TryGetValue(RetryAutoRoundStageProperty, out var raw)
           && string.Equals(DesktopStepMailbox.ExtractString(raw), stageId, StringComparison.Ordinal);

    /// <summary>Marks <paramref name="stageId"/> as having used its single automatic retry across temporary-retry/account-limit failures.</summary>
    public static void MarkTempRetryAutoRoundUsed(IDictionary<string, object> properties, string stageId)
    {
        if (!string.IsNullOrWhiteSpace(stageId))
            properties[RetryAutoRoundStageProperty] = stageId;
    }

    /// <summary>Resets the per-step automatic retry budget (called only on a person's answer or a succeeded step).</summary>
    public static void ClearTempRetryAutoRound(IDictionary<string, object> properties)
        => properties.Remove(RetryAutoRoundStageProperty);

    /// <summary>Records or clears the real underlying cause of the open wait separately from the displayed <c>reason_code</c>.</summary>
    public static void SetWaitRealCause(ActivityExecutionContext context, string? cause)
    {
        if (!string.IsNullOrWhiteSpace(cause))
            context.WorkflowExecutionContext.Properties[WaitRealCauseProperty] = cause;
        else
            context.WorkflowExecutionContext.Properties.Remove(WaitRealCauseProperty);
    }

    /// <summary>True for real wait causes that share the single automatic retry budget per unresolved reading step (never ordinary <c>same_result_after_answer</c>).</summary>
    public static bool IsTempRetryWaitReason(string? reasonCode)
        => reasonCode is StepErrorClassifier.TemporaryErrorExhausted
            or StepErrorClassifier.RetryAfterExceedsWindow
            or StepErrorClassifier.AccountLimit;
}
