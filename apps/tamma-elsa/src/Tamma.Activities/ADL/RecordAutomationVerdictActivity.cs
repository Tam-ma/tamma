using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.Policy;
using Tamma.Core.Requirements;

namespace Tamma.Activities.ADL;

/// <summary>
/// Records the up-front "can this run fully automatic?" verdict for a cycle as a
/// <c>CYCLE.AUTOMATION_VERDICT.RECORDED</c> event the orchestrator reads.
///
/// <para>It asks the governance gate (<c>POST /api/v1/governance/evaluate</c>, the same gate the
/// enforcing seams use) about every delivery action the cycle will request, then combines those
/// answers with the request's clarity in <see cref="AutomationVerdict.Decide"/>. The gate already
/// applies the autonomy dial and the action levels, so nothing here reads the dial number.</para>
///
/// <para><b>A preview, not a decision.</b> The requests carry no correlation id, so the gate
/// neither spends a single-use grant nor opens a pending approval; they are tagged
/// <see cref="PreviewOperation"/> in the gate's audit row. The verdict is advisory: the workflow
/// does not branch on it and the enforcing gates stay authoritative at each action.</para>
///
/// <para>Never throws: an unreachable gate becomes <c>unavailable</c>, which the verdict counts
/// as a checkpoint (fail toward "a person").</para>
/// </summary>
[Activity(
    "Tamma.ADL",
    "Record Automation Verdict",
    "Record whether the cycle can run fully automatic, from clarity plus the governance answer for each action",
    Kind = ActivityKind.Task
)]
public class RecordAutomationVerdictActivity : Activity
{
    /// <summary>The audit tag on the gate's preview evaluations.</summary>
    public const string PreviewOperation = "automation-preview";

    private readonly ILogger<RecordAutomationVerdictActivity>? _logger;
    private readonly TammaApiClient? _apiClient;

    [Input(Description = "When the verdict is taken: intake | after-clarification")]
    public Input<string> Stage { get; set; } = new("intake");

    [Input(Description = "clear | clarified | unclear")]
    public Input<string?> Clarity { get; set; } = new((string?)null);

    [Input(Description = "Ambiguity score from ambiguity-scoring (recorded only)")]
    public Input<double> AmbiguityScore { get; set; } = new(0d);

    [Input(Description = "Effective ambiguity threshold (recorded only)")]
    public Input<double> AmbiguityThreshold { get; set; } = new(0d);

    [Input(Description = "Stages that always wait for a person in this workflow, e.g. merge-approval")]
    public Input<string[]?> FixedCheckpoints { get; set; } = new((string[]?)null);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "fully-automatic | automatic-with-checkpoints | needs-you-first")]
    public Output<string?> Verdict { get; set; } = default!;

    [JsonConstructor]
    public RecordAutomationVerdictActivity() { }

    public RecordAutomationVerdictActivity(ILogger<RecordAutomationVerdictActivity>? logger, TammaApiClient? apiClient)
    {
        _logger = logger;
        _apiClient = apiClient;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.GetOrDefault(context) ?? "";
        var issueNumber = IssueNumber.GetOrDefault(context);
        var tenant = TenantId.GetOrDefault(context);
        var apiClient = _apiClient ?? context.GetService<TammaApiClient>();

        // One gate read per action, in parallel; the order of the result follows the action list.
        async Task<ActionPreview> PreviewAsync(string action)
        {
            GovernanceEvaluateResponse? response = null;
            try
            {
                if (apiClient is not null)
                    response = await apiClient.EvaluateGovernanceAsync(
                        PreviewRequest(action, repository, issueNumber), tenant, context.CancellationToken)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Governance preview failed for {Action}; recording it as unavailable", action);
            }
            return ToPreview(action, response);
        }
        var previews = await Task.WhenAll(AutomationVerdict.CycleDeliveryActions.Select(PreviewAsync)).ConfigureAwait(false);

        var result = AutomationVerdict.Decide(
            Clarity.GetOrDefault(context), previews, FixedCheckpoints.GetOrDefault(context));

        TammaEventEmitter.Emit(context, this, _logger, BuildEvent(
            result, previews, Stage.GetOrDefault(context) ?? "intake", repository, issueNumber,
            CycleEvents.ParseTenantId(tenant),
            AmbiguityScore.GetOrDefault(context), AmbiguityThreshold.GetOrDefault(context)));

        context.Set(Verdict, result.Verdict);
        _logger?.LogInformation(
            "Automation verdict for {Repo}#{Issue}: {Verdict} (clarity {Clarity}, {Checkpoints} checkpoint(s))",
            repository, issueNumber, result.Verdict, result.Clarity, result.Checkpoints.Count);

        await context.CompleteActivityAsync();
    }

    /// <summary>The gate request for one action. No correlation id: a preview opens no approval
    /// and spends no grant.</summary>
    public static GovernanceEvaluateRequest PreviewRequest(string action, string? repository, int issueNumber)
        => new(action, Role: null, Operation: PreviewOperation,
            Target: $"{repository}#{issueNumber}", CorrelationId: null);

    /// <summary>One gate answer as a preview row; no answer → <c>unavailable</c>.</summary>
    public static ActionPreview ToPreview(string action, GovernanceEvaluateResponse? response)
        => response is null || string.IsNullOrWhiteSpace(response.Outcome)
            ? new ActionPreview(action, ActionPreview.OutcomeUnavailable, false, 0, 0, null)
            : new ActionPreview(action, response.Outcome, response.Enforced, response.AutonomyLevel,
                response.EffectiveMinAutonomy, response.Reason);

    /// <summary>The audit event. Pure; exposed for tests.</summary>
    public static TammaEvent BuildEvent(
        AutomationVerdictResult result,
        IReadOnlyList<ActionPreview> actions,
        string stage,
        string? repository,
        int issueNumber,
        Guid? tenantId,
        double ambiguityScore,
        double ambiguityThreshold)
    {
        var evt = EmitCycleEventActivity.BuildTammaEvent(
            CycleEvents.AutomationVerdictRecorded, issueNumber, repository, tenantId, stepId: null, errorDetail: null);
        evt.Tags ??= new Dictionary<string, object?>();
        evt.Tags["verdict"] = result.Verdict;
        evt.Tags["stage"] = stage;
        evt.Data["stage"] = stage;
        evt.Data["verdict"] = result.Verdict;
        evt.Data["clarity"] = result.Clarity;
        evt.Data["advisory"] = true;
        evt.Data["checkpoints"] = result.Checkpoints;
        evt.Data["denied"] = result.Denied;
        evt.Data["reasons"] = result.Reasons;
        evt.Data["actions"] = actions;
        evt.Data["ambiguityScore"] = ambiguityScore;
        evt.Data["ambiguityThreshold"] = ambiguityThreshold;
        return evt;
    }
}
