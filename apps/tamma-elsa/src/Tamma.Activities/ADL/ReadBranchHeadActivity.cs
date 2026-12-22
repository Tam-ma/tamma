using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.ADL;

/// <summary>
/// Reads the commit a branch is at from the git platform, through the API. Empty when it could
/// not be read; the workflow must not treat that as "unchanged" or "pushed".
/// </summary>
[Activity("Tamma.ADL", "Read Branch Head", "Read the commit a branch is at", Kind = ActivityKind.Task)]
public class ReadBranchHeadActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "The branch")]
    public Input<string> BranchName { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The head commit, or empty when it could not be read")]
    public Output<string> Sha { get; set; } = default!;

    [JsonConstructor]
    public ReadBranchHeadActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.GetOrDefault(context) ?? "";
        var branch = BranchName.GetOrDefault(context) ?? "";
        string? head = null;
        try
        {
            var response = await context.GetRequiredService<TammaApiClient>().GetCommitsAsync(
                repository, branch, since: null, correlationId: context.WorkflowExecutionContext.Id,
                tenantId: CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
                ct: context.CancellationToken).ConfigureAwait(false);
            // Commits come newest first: the first one is the head of the branch.
            if (response is { Success: true }) head = response.Commits?.FirstOrDefault()?.Sha;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.GetService<ILogger<ReadBranchHeadActivity>>()?.LogWarning(
                "Could not read the head of {Repository}@{Branch} ({ErrorType})", repository, branch, ex.GetType().Name);
        }
        Sha.Set(context, head?.Trim() ?? "");
        await context.CompleteActivityAsync();
    }
}
