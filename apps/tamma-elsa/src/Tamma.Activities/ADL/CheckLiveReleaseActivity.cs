using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Core.Deploy;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 41-31 (review M2) — after the approval wait, reads the deploy history again and checks
/// that the release being rolled back is still the one running in production. The wait can last
/// two hours; a deploy or another rollback in that time makes the approved rollback wrong.
///
/// <para>Total: it never throws and has one way out (<c>Done</c>). <see cref="Outcome"/> is
/// <c>unchanged</c>, <c>superseded</c> or <c>query_failed</c>; only <c>unchanged</c> may roll back.</para>
/// </summary>
[Activity("Tamma.ADL", "Check Live Release",
    "Check the release being rolled back is still the one running in production", Kind = ActivityKind.Task)]
[FlowNode(OutcomeDone)]
public class CheckLiveReleaseActivity : Activity
{
    public const string OutcomeDone = "Done";

    private readonly ILogger<CheckLiveReleaseActivity>? _logger;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Verified tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "The release that was live when the target was chosen")]
    public Input<string?> ExpectedLiveRef { get; set; } = new((string?)null);

    [Output(Description = "unchanged | superseded | query_failed")]
    public Output<string> Outcome { get; set; } = default!;

    [Output(Description = "The release running in production now (empty when unknown)")]
    public Output<string> LiveRef { get; set; } = default!;

    [JsonConstructor]
    public CheckLiveReleaseActivity() { }

    public CheckLiveReleaseActivity(ILogger<CheckLiveReleaseActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.GetOrDefault(context) ?? "";
        var expected = ExpectedLiveRef.GetOrDefault(context) ?? "";
        var (outcome, live) = await CheckAsync(
            context.GetService<IDeployHistoryReader>(), DeployEvents.ParseTenantId(TenantId.GetOrDefault(context)),
            repository, expected, context.CancellationToken).ConfigureAwait(false);

        context.Set(Outcome, outcome);
        context.Set(LiveRef, live);
        if (outcome != RollbackTarget.LiveUnchanged)
            _logger?.LogWarning("Live release of {Repo} is {Outcome} (expected {Expected}, now {Live})",
                repository, outcome, expected, live);

        await context.CompleteActivityWithOutcomesAsync(OutcomeDone);
    }

    /// <summary>Total: a missing reader or a failed read is <c>query_failed</c>.</summary>
    public static async Task<(string Outcome, string LiveRef)> CheckAsync(
        IDeployHistoryReader? reader, Guid? tenantId, string repository, string? expectedLive, CancellationToken ct)
    {
        if (reader is null || string.IsNullOrWhiteSpace(repository))
            return (RollbackTarget.OutcomeQueryFailed, "");
        try
        {
            var history = await reader.ReadAsync(tenantId, repository.Trim(), ct).ConfigureAwait(false);
            return (RollbackTarget.CheckStillLive(history, repository, expectedLive),
                RollbackTarget.LiveRelease(history.Window, repository));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (RollbackTarget.OutcomeQueryFailed, "");
        }
    }
}
