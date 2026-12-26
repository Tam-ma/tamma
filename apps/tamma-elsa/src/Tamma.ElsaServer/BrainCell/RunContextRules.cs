using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Validation and storage of a run's <see cref="RunContext"/> (device, thread, project, request,
/// origin). Fails closed: a bad value refuses the request. Ids are opaque: letters, digits and a
/// few separators. <c>project_id</c> must never look like a local path.
/// </summary>
public static partial class RunContextRules
{
    public const string InvalidCode = "invalid_run_context";

    /// <summary>device_id, thread_id and project_id: 1–128 chars, starts with a letter or digit.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$")]
    private static partial Regex IdPattern();

    /// <summary>request_id may name an issue (<c>owner/repo#42</c>): 1–256 chars, a few more separators.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:#/@+-]{0,255}$")]
    private static partial Regex RequestIdPattern();

    public static bool IsValid(RunContext? ctx)
        => ctx is not null
           && Enum.IsDefined(ctx.Origin)
           && IsValidId(ctx.DeviceId)
           && IsValidId(ctx.ThreadId)
           && (ctx.ProjectId is null || IsValidProjectId(ctx.ProjectId))
           && (ctx.RequestId is null || RequestIdPattern().IsMatch(ctx.RequestId));

    public static bool IsValidId(string? value) => value is not null && IdPattern().IsMatch(value);

    /// <summary>An opaque project id. Anything that reads as a path, a drive or a URL is refused.</summary>
    public static bool IsValidProjectId(string? value)
        => IsValidId(value) && !LooksLikePath(value!);

    public static bool LooksLikePath(string value)
        => value.Contains('/') || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal)
           || value.StartsWith('~') || value.StartsWith('.') || value.Contains(':');

    public static string Serialize(RunContext ctx) => BrainCellWire.Serialize(ctx);

    /// <summary>Reads a stored context; null when absent or unreadable.</summary>
    public static RunContext? Read(object? stored) => TryRead(stored).Context;

    /// <summary>
    /// Reads a stored context property from <paramref name="properties"/>, distinguishing absence
    /// (the property is not present at all) from any stored value that is null, blank, malformed,
    /// or fails <see cref="IsValid"/> so filtered listings mark the response incomplete (<c>more: true</c>).
    /// </summary>
    public static (RunContext? Context, bool Unreadable) TryReadProperty(
        IDictionary<string, object>? properties, string key)
    {
        if (properties is null || !properties.TryGetValue(key, out var stored))
            return (null, false);
        return stored is null ? (null, true) : TryRead(stored);
    }

    /// <summary>
    /// Reads a stored context value. A missing value (<c>null</c>) is treated as absent; any
    /// present value that is blank, non-string, invalid JSON, or fails <see cref="IsValid"/>
    /// counts as unreadable.
    /// </summary>
    public static (RunContext? Context, bool Unreadable) TryRead(object? stored)
    {
        if (stored is null) return (null, false);
        var json = DesktopStepMailbox.ExtractString(stored);
        if (string.IsNullOrWhiteSpace(json)) return (null, true);
        try
        {
            var ctx = BrainCellWire.Deserialize<RunContext>(json);
            return ctx is not null && IsValid(ctx) ? (ctx, false) : (null, true);
        }
        catch (JsonException)
        {
            return (null, true);
        }
    }

    public static string OriginWire(RunOrigin origin) => origin switch
    {
        RunOrigin.Issue => "issue",
        RunOrigin.Connector => "connector",
        _ => "chat",
    };

    /// <summary>
    /// Records <c>run.started</c> and, when the start named a run context, <c>run.context_bound</c>.
    /// The bound event carries the origin only; the ids are returned on every directive.
    /// </summary>
    public static void RecordStart(ActivityExecutionContext context, string stageId)
    {
        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunStarted, stageId: stageId);
        RecordBound(context);
    }

    /// <summary>Records <c>run.context_bound</c> when the workflow input carries a run context.</summary>
    public static void RecordBound(ActivityExecutionContext context)
    {
        if (!context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputRunContext, out var json)) return;
        if (Read(json) is { } ctx)
            DesktopEventLedger.Append(context, DesktopRunEventKinds.ContextBound, origin: OriginWire(ctx.Origin));
    }
}
