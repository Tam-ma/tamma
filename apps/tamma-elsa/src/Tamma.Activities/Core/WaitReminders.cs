using Elsa.Workflows;

namespace Tamma.Activities.Core;

/// <summary>
/// The reminder schedule shared by the human waits that must not decide by timing out
/// (deployment approval, assessment response, document decision). A wait that passes its
/// window escalates ("needs you") and keeps waiting; reminders then back off: the window,
/// then twice it, four times it, … capped at seven days. The floor is an hour, so a
/// misconfigured window cannot turn into an event per minute.
/// </summary>
public static class WaitReminders
{
    public const int FloorMinutes = 60;
    public const int CapMinutes = 7 * 24 * 60;
    private const string CountKey = "tamma:wait:remindersSent";

    /// <summary>Minutes until reminder number <paramref name="sent"/> (0 = the first escalation).</summary>
    public static int NextDelayMinutes(int windowMinutes, int sent)
    {
        var baseMinutes = Math.Clamp(windowMinutes, FloorMinutes, CapMinutes);
        var factor = Math.Pow(2, Math.Clamp(sent, 0, 20));
        return (int)Math.Min(CapMinutes, baseMinutes * factor);
    }

    /// <summary>How many escalations / reminders this activity instance has sent (persisted with the activity).</summary>
    public static int Sent(ActivityExecutionContext context)
        => context.Properties.TryGetValue(CountKey, out var v) && int.TryParse(v?.ToString(), out var n) ? n : 0;

    /// <summary>Records one more reminder and returns the new count.</summary>
    public static int MarkSent(ActivityExecutionContext context)
    {
        var next = Sent(context) + 1;
        context.Properties[CountKey] = next;
        return next;
    }
}
