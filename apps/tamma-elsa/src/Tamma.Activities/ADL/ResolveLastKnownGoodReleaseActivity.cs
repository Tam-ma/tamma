using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Deploy;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 41-31 — finds the production release to roll back to, from the deploy history in the
/// DCB stream (<see cref="RollbackTarget"/>), and records the answer as
/// <c>DEPLOY.ROLLBACK.TARGET_RESOLVED</c> or the loud <c>DEPLOY.ROLLBACK.TARGET_UNRESOLVED</c>.
///
/// <para>Total: it never throws and has one way out (<c>Done</c>). The caller branches on
/// <see cref="Outcome"/>: <c>resolved</c>, <c>no_known_good_release</c>, or <c>query_failed</c>
/// (an unreadable history is never reported as "nothing found"). <c>emergency-rollback</c> stops
/// on anything but <c>resolved</c>; <c>deployment-pipeline</c> rolls back anyway, without a
/// target, as it always has.</para>
/// </summary>
[Activity("Tamma.ADL", "Resolve Last Known-Good Release",
    "Find the production release to roll back to from the deploy history", Kind = ActivityKind.Task)]
[FlowNode(OutcomeDone)]
public class ResolveLastKnownGoodReleaseActivity : Activity
{
    public const string OutcomeDone = "Done";

    /// <summary><see cref="RollbackTarget.Mode.LeaveLiveRelease"/>: the live release is bad.</summary>
    public const string ModeLeaveLive = "leave-live";

    /// <summary><see cref="RollbackTarget.Mode.ReturnToLiveRelease"/>: a new deploy failed.</summary>
    public const string ModeReturnToLive = "return-to-live";

    private readonly ILogger<ResolveLastKnownGoodReleaseActivity>? _logger;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Verified tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "The release being rolled back (empty = the one running in production)")]
    public Input<string?> BadRef { get; set; } = new((string?)null);

    [Input(Description = "A target the caller named (empty = find one). It is still checked against the history, which also names the release rolled away from")]
    public Input<string?> RequestedTargetRef { get; set; } = new((string?)null);

    [Input(Description = "leave-live (the live release is bad) or return-to-live (a new deploy failed)")]
    public Input<string> Mode { get; set; } = new(ModeLeaveLive);

    [Input(Description = "Correlation id recorded on the event (lets a caller find this run's rollback events)")]
    public Input<string?> CorrelationId { get; set; } = new((string?)null);

    [Input(Description = "Which path is rolling back: pipeline or standalone (recorded on the event)")]
    public Input<string> Source { get; set; } = new(RollbackTarget.SourceStandalone);

    [Output(Description = "resolved | no_known_good_release | query_failed")]
    public Output<string> Outcome { get; set; } = default!;

    [Output(Description = "The commit to roll back to (empty unless resolved)")]
    public Output<string> TargetRef { get; set; } = default!;

    [Output(Description = "The release tag of the target, when the pipeline recorded one")]
    public Output<string> TargetTag { get; set; } = default!;

    [Output(Description = "The release being rolled back")]
    public Output<string> FromRef { get; set; } = default!;

    [Output(Description = "Why nothing was resolved")]
    public Output<string> Reason { get; set; } = default!;

    [JsonConstructor]
    public ResolveLastKnownGoodReleaseActivity() { }

    public ResolveLastKnownGoodReleaseActivity(ILogger<ResolveLastKnownGoodReleaseActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.GetOrDefault(context) ?? "";
        var tenantRaw = TenantId.GetOrDefault(context);
        var source = Source.GetOrDefault(context) ?? RollbackTarget.SourceStandalone;
        var mode = ParseMode(Mode.GetOrDefault(context));

        var requested = RequestedTargetRef.GetOrDefault(context);
        var resolution = await ResolveAsync(
            context.GetService<IDeployHistoryReader>(), DeployEvents.ParseTenantId(tenantRaw),
            repository, BadRef.GetOrDefault(context), mode, context.CancellationToken, requested).ConfigureAwait(false);

        context.Set(Outcome, resolution.Outcome);
        context.Set(TargetRef, resolution.TargetRef);
        context.Set(TargetTag, resolution.TargetTag);
        context.Set(FromRef, resolution.FromRef);
        context.Set(Reason, resolution.Reason);

        TammaEventEmitter.Emit(context, this, _logger,
            BuildEvent(resolution, repository, tenantRaw, source, explicitTarget: !string.IsNullOrWhiteSpace(requested),
                correlationId: CorrelationId.GetOrDefault(context)));
        if (resolution.IsResolved)
            _logger?.LogInformation("Rollback target for {Repo} resolved to {Target}", repository, resolution.TargetRef);
        else
            _logger?.LogWarning("Rollback target for {Repo} not resolved: {Outcome} ({Reason})",
                repository, resolution.Outcome, resolution.Reason);

        await context.CompleteActivityWithOutcomesAsync(OutcomeDone);
    }

    /// <summary>Reads the history and resolves. Total: a missing reader or a failed read is
    /// <see cref="RollbackTarget.OutcomeQueryFailed"/>, never an exception.</summary>
    public static async Task<RollbackTargetResolution> ResolveAsync(
        IDeployHistoryReader? reader, Guid? tenantId, string repository, string? badRef,
        RollbackTarget.Mode mode, CancellationToken ct, string? requestedTarget = null)
    {
        if (string.IsNullOrWhiteSpace(repository))
            return RollbackTarget.QueryFailed("no repository given");
        if (reader is null)
            return RollbackTarget.QueryFailed("no deploy history reader is registered");
        try
        {
            var history = await reader.ReadAsync(tenantId, repository.Trim(), ct).ConfigureAwait(false);
            return RollbackTarget.ResolveWithin(history, repository, badRef, mode, requestedTarget);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return RollbackTarget.QueryFailed(ex.Message);
        }
    }

    public static RollbackTarget.Mode ParseMode(string? mode)
        => string.Equals(mode?.Trim(), ModeReturnToLive, StringComparison.OrdinalIgnoreCase)
            ? RollbackTarget.Mode.ReturnToLiveRelease
            : RollbackTarget.Mode.LeaveLiveRelease;

    /// <summary>The TARGET_RESOLVED / TARGET_UNRESOLVED event. Tags follow the other
    /// <c>DEPLOY.*</c> events (<c>mergeSha</c> is the release being rolled back).</summary>
    public static TammaEvent BuildEvent(
        RollbackTargetResolution resolution, string repository, string? tenantId, string source, bool explicitTarget = false,
        string? correlationId = null)
    {
        var type = resolution.IsResolved ? DeployEvents.RollbackTargetResolved : DeployEvents.RollbackTargetUnresolved;
        var tags = new Dictionary<string, object?> { ["stage"] = RollbackTarget.ProductionStage };
        if (!string.IsNullOrWhiteSpace(repository)) tags["repository"] = repository;
        if (!string.IsNullOrWhiteSpace(resolution.FromRef)) tags["mergeSha"] = resolution.FromRef;
        if (DeployEvents.ParseTenantId(tenantId) is Guid t) tags["tenantId"] = t.ToString("D");

        var data = new Dictionary<string, object?>
        {
            ["outcome"] = resolution.Outcome,
            ["source"] = source,
            ["fromRef"] = resolution.FromRef,
            ["targetRef"] = resolution.TargetRef,
            ["targetTag"] = resolution.TargetTag,
            ["resolvedFromEventId"] = resolution.ResolvedFromEventId,
            ["explicit"] = explicitTarget,
        };
        if (!string.IsNullOrEmpty(resolution.Reason)) data["reason"] = resolution.Reason;
        if (!string.IsNullOrWhiteSpace(correlationId)) data["correlationId"] = correlationId;

        return new TammaEvent
        {
            EventType = type,
            Status = DeployEvents.IsFailureType(type) ? "error" : "success",
            Error = resolution.IsResolved ? null : resolution.Reason,
            Tags = tags,
            Data = data,
        };
    }
}
