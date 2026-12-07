namespace Tamma.Activities.Core;

/// <summary>
/// Run timing (port of Desktop #552): when each stage of a workflow run starts and ends.
/// A stage is a step that hands work to something else and waits for it: a sub-workflow
/// started with <c>DispatchWorkflow</c> (waiting for it to finish) or an agent run
/// (<c>WaitForAgentRunActivity</c>). Written by <see cref="StageTimingMiddleware"/>.
/// </summary>
public static class StageTimingEvents
{
    /// <summary>
    /// A stage started: <c>stageId</c> (the activity id), <c>attempt</c> (1 the first time this
    /// stage runs in this instance), <c>after</c> (the stage that ended just before, with its
    /// outcome: for a stage run again, this is what sent it back), <c>parentStageId</c> (the
    /// stage of the outer run that started this workflow), <c>kind</c>, and when known
    /// <c>childWorkflow</c>, <c>role</c>, <c>action</c> and <c>taskIndex</c>.
    /// </summary>
    public const string Started = "WORKFLOW.STAGE.STARTED";

    /// <summary>
    /// A stage ended: <c>stageId</c>, <c>attempt</c>, <c>outcome</c> (<c>completed</c> or
    /// <c>faulted</c>) and <c>durationMs</c> from its start, waits included.
    /// </summary>
    public const string Ended = "WORKFLOW.STAGE.ENDED";
}
