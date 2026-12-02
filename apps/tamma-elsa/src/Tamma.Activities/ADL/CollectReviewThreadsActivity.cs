using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.ADL;

/// <summary>
/// Reads the pull request's review threads that need an answer from Tamma (through the API:
/// unresolved, not outdated, last comment from someone with write access or a known review
/// bot) and the people whose latest review requested changes.
/// </summary>
[Activity("Tamma.ADL", "Collect Review Threads",
    "Read the pull request review threads that need an answer",
    Kind = ActivityKind.Task)]
[FlowNode("Done", "Error")]
public class CollectReviewThreadsActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "JSON array of review threads (ReviewThreadDto)")]
    public Output<string> ThreadsJson { get; set; } = default!;

    [Output(Description = "Number of threads that need an answer")]
    public Output<int> ThreadCount { get; set; } = default!;

    [Output(Description = "JSON array of logins whose latest review requested changes")]
    public Output<string> ChangesRequestedByJson { get; set; } = default!;

    [Output(Description = "Why the read failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public CollectReviewThreadsActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<CollectReviewThreadsActivity>>();
        var repository = Repository.Get(context);
        var prNumber = PrNumber.Get(context);
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var api = context.GetRequiredService<TammaApiClient>();

        var response = await api.GetReviewThreadsAsync(
            repository, prNumber, context.WorkflowExecutionContext.Id, tenantId, context.CancellationToken).ConfigureAwait(false);
        if (response is not { Success: true })
        {
            var why = response?.FailureReason ?? response?.FailureCode ?? "the git mediation endpoint did not answer";
            logger?.LogError("Could not read review threads on {Repository}#{Pr}: {Why}", repository, prNumber, why);
            ThreadsJson.Set(context, "[]");
            ThreadCount.Set(context, 0);
            ChangesRequestedByJson.Set(context, "[]");
            Error.Set(context, why);
            await context.CompleteActivityWithOutcomesAsync("Error");
            return;
        }

        var threads = response.ReviewThreads ?? Array.Empty<LlmCall.Models.ReviewThreadDto>();
        ThreadsJson.Set(context, JsonSerializer.Serialize(threads));
        ThreadCount.Set(context, threads.Count);
        ChangesRequestedByJson.Set(context, JsonSerializer.Serialize(response.ChangesRequestedBy ?? Array.Empty<string>()));
        Error.Set(context, (string?)null);
        await context.CompleteActivityWithOutcomesAsync("Done");
    }
}
