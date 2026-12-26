using Elsa.Workflows;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Central registry of all durable retry, backoff deadline, and effect-check state keys stored on a run
/// or activity context. Kept in one place so a requested change (e.g. PR #909) or stage reset can clear
/// every retry marker with a single call.
/// </summary>
public static class DesktopStepRetryState
{
    // Activity-scoped retry & effect-check markers
    public const string RetryCountProperty = "Tamma:BrainCell:TempRetryCount";
    public const string RetryDeadlineMsProperty = "Tamma:BrainCell:TempRetryDeadlineMs";
    public const string RetryStepJsonProperty = "Tamma:BrainCell:TempRetryStepJson";
    public const string RetryLastReceiptProperty = "Tamma:BrainCell:TempRetryLastReceipt";
    public const string RetryTimerIdProperty = "Tamma:BrainCell:TempRetryTimerId";
    public const string RetryClaimedTimerIdProperty = "Tamma:BrainCell:TempRetryClaimedTimerId";
    public const string PendingEffectReceiptProperty = "Tamma:BrainCell:PendingEffectReceipt";
    public const string PendingEffectOutcomeProperty = "Tamma:BrainCell:PendingEffectOutcome";
    public const string PendingEffectActionsProperty = "Tamma:BrainCell:PendingEffectActions";
    public const string PendingEffectFromCheckAgainProperty = "Tamma:BrainCell:PendingEffectFromCheckAgain";

    // Workflow-scoped retry markers
    public static readonly IReadOnlyList<string> WorkflowPropertyKeys = new[]
    {
        DesktopStepMailbox.LastingErrorReasonProperty,
        DesktopStepMailbox.ForceEffectCheckProperty,
    };

    /// <summary>Clears all workflow-level retry markers (e.g. when a requested change resets the run).</summary>
    public static void ClearWorkflowMarkers(IDictionary<string, object> properties)
    {
        foreach (var key in WorkflowPropertyKeys)
            properties.Remove(key);
    }

    /// <summary>Clears all activity-level and workflow-level retry/effect-check markers for a fresh step execution.</summary>
    public static void ClearStepMarkers(ActivityExecutionContext context, string? stepJson = null)
    {
        ClearWorkflowMarkers(context.WorkflowExecutionContext.Properties);
        context.SetProperty(RetryStepJsonProperty, stepJson ?? string.Empty);
        context.SetProperty(RetryLastReceiptProperty, string.Empty);
        context.SetProperty(RetryCountProperty, 0);
        context.SetProperty(RetryDeadlineMsProperty, 0L);
        context.SetProperty(RetryTimerIdProperty, string.Empty);
        context.SetProperty(RetryClaimedTimerIdProperty, string.Empty);
        context.SetProperty(PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(PendingEffectOutcomeProperty, string.Empty);
        context.SetProperty(PendingEffectActionsProperty, string.Empty);
        context.SetProperty(PendingEffectFromCheckAgainProperty, string.Empty);
    }
}
