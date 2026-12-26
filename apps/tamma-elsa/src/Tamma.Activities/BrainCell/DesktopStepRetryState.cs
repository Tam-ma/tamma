using Elsa.Workflows;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Central registry of all durable retry, backoff deadline, effect-check, and wait-answer markers stored on a run
/// or activity context. Kept in one place so a requested change (e.g. PR #909) or stage reset can clear
/// every retry marker, <c>ForceEffectCheck</c>, counter, and answer marker with a single call.
/// </summary>
public static class DesktopStepRetryState
{
    // Workflow-scoped retry markers (persisted across check_effect, check_again, and restarts for the active stage)
    public const string RetryStageIdProperty = "Tamma:BrainCell:TempRetryStageId";
    public const string RetryCountProperty = "Tamma:BrainCell:TempRetryCount";
    public const string RetryDeadlineMsProperty = "Tamma:BrainCell:TempRetryDeadlineMs";
    public const string RetryFirstReceiptProperty = "Tamma:BrainCell:TempRetryFirstReceipt";
    public const string RetryLastReceiptProperty = "Tamma:BrainCell:TempRetryLastReceipt";

    // Activity-scoped timer & pending effect-check markers
    public const string RetryStepJsonProperty = "Tamma:BrainCell:TempRetryStepJson";
    public const string RetryTimerIdProperty = "Tamma:BrainCell:TempRetryTimerId";
    public const string RetryClaimedTimerIdProperty = "Tamma:BrainCell:TempRetryClaimedTimerId";
    public const string PendingEffectReceiptProperty = "Tamma:BrainCell:PendingEffectReceipt";
    public const string PendingEffectOutcomeProperty = "Tamma:BrainCell:PendingEffectOutcome";
    public const string PendingEffectActionsProperty = "Tamma:BrainCell:PendingEffectActions";
    public const string PendingEffectFromCheckAgainProperty = "Tamma:BrainCell:PendingEffectFromCheckAgain";

    // Answer markers (mirrors AutomaticAnswers.{Round,PersonOnly,HandedOver}Property so one call clears all)
    public const string WaitAutomaticRoundProperty = "Tamma:BrainCell:WaitAutomaticRound";
    public const string WaitPersonOnlyProperty = "Tamma:BrainCell:WaitPersonOnly";
    public const string WaitHandedOverProperty = "Tamma:BrainCell:WaitHandedOver";

    /// <summary>All workflow-level retry, backoff, force-check, and counter markers.</summary>
    public static readonly IReadOnlyList<string> WorkflowPropertyKeys = new[]
    {
        DesktopStepMailbox.LastingErrorReasonProperty,
        DesktopStepMailbox.ForceEffectCheckProperty,
        RetryStageIdProperty,
        RetryCountProperty,
        RetryDeadlineMsProperty,
        RetryFirstReceiptProperty,
        RetryLastReceiptProperty,
    };

    /// <summary>All workflow-level wait answer markers.</summary>
    public static readonly IReadOnlyList<string> AnswerMarkerPropertyKeys = new[]
    {
        WaitAutomaticRoundProperty,
        WaitPersonOnlyProperty,
        WaitHandedOverProperty,
    };

    /// <summary>Clears all workflow-level retry markers, ForceEffectCheck, and counters (e.g. when PR #909 resets the run).</summary>
    public static void ClearWorkflowMarkers(IDictionary<string, object> properties)
    {
        foreach (var key in WorkflowPropertyKeys)
            properties.Remove(key);
    }

    /// <summary>Clears all workflow-level retry markers, ForceEffectCheck, counters, AND wait answer markers in one call.</summary>
    public static void ClearAllRetryAndAnswerMarkers(IDictionary<string, object> properties)
    {
        ClearWorkflowMarkers(properties);
        foreach (var key in AnswerMarkerPropertyKeys)
            properties.Remove(key);
    }

    /// <summary>
    /// Prepares retry/effect-check markers for a step visit. When <paramref name="preserveForCheckAgain"/> is true
    /// (and the stage matches), preserves the first failure's wall-clock deadline, retry counter, and first receipt
    /// through <c>check_again</c> (Round-4 Point 7).
    /// </summary>
    public static void ClearStepMarkers(
        ActivityExecutionContext context,
        string stageId,
        string? stepJson = null,
        bool preserveForCheckAgain = false)
    {
        var props = context.WorkflowExecutionContext.Properties;
        var sameStage = props.TryGetValue(RetryStageIdProperty, out var rawStage)
            && string.Equals(DesktopStepMailbox.ExtractString(rawStage), stageId, StringComparison.Ordinal);

        props.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
        props.Remove(DesktopStepMailbox.ForceEffectCheckProperty);

        if (!preserveForCheckAgain || !sameStage)
        {
            props.Remove(RetryStageIdProperty);
            props.Remove(RetryCountProperty);
            props.Remove(RetryDeadlineMsProperty);
            props.Remove(RetryFirstReceiptProperty);
            props.Remove(RetryLastReceiptProperty);
        }

        context.SetProperty(RetryStepJsonProperty, stepJson ?? string.Empty);
        context.SetProperty(RetryTimerIdProperty, string.Empty);
        context.SetProperty(RetryClaimedTimerIdProperty, string.Empty);
        context.SetProperty(PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(PendingEffectOutcomeProperty, string.Empty);
        context.SetProperty(PendingEffectActionsProperty, string.Empty);
        context.SetProperty(PendingEffectFromCheckAgainProperty, string.Empty);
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
            props.Remove(RetryFirstReceiptProperty);
            props.Remove(RetryLastReceiptProperty);
        }

        if (GetRetryDeadlineMs(context) <= 0)
            props[RetryDeadlineMsProperty] = (nowMs + timeLimitMs).ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(receiptJson))
        {
            if (!props.ContainsKey(RetryFirstReceiptProperty))
                props[RetryFirstReceiptProperty] = receiptJson;
            props[RetryLastReceiptProperty] = receiptJson;
        }
    }

    public static string? GetFirstReceipt(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(RetryFirstReceiptProperty, out var raw)
            ? DesktopStepMailbox.ExtractString(raw) : null;

    public static string? GetLastReceipt(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(RetryLastReceiptProperty, out var raw)
            ? DesktopStepMailbox.ExtractString(raw) : null;
}
