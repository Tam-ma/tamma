using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Release;

/// <summary>
/// The release flow's git writes, through the API (each one governed there): create the
/// release branch, open the release pull request, or close it after a rejection.
/// The issue-cycle activities name branches and PRs after an issue; a release has none.
/// </summary>
[Activity("Tamma.Release", "Release Git Step",
    "Create the release branch, open the release pull request, or close it",
    Kind = ActivityKind.Task)]
[FlowNode("Done", "Error")]
public class ReleaseGitStepActivity : Activity
{
    public const string CreateBranch = "create-branch";
    public const string OpenPullRequest = "open-pr";
    public const string ClosePullRequest = "close-pr";

    [Input(Description = "create-branch | open-pr | close-pr")]
    public Input<string> Operation { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Release branch (create-branch: the wanted name; open-pr: the head)")]
    public Input<string?> BranchName { get; set; } = new((string?)null);

    [Input(Description = "Branch releases are cut from")]
    public Input<string?> BaseBranch { get; set; } = new("main");

    [Input(Description = "Pull request title (open-pr)")]
    public Input<string?> Title { get; set; } = new((string?)null);

    [Input(Description = "Pull request body (open-pr)")]
    public Input<string?> Body { get; set; } = new((string?)null);

    [Input(Description = "Pull request number (close-pr)")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The branch actually created (create-branch)")]
    public Output<string?> CreatedBranch { get; set; } = default!;

    [Output(Description = "The pull request number (open-pr)")]
    public Output<int> OpenedPrNumber { get; set; } = default!;

    [Output(Description = "The pull request URL (open-pr)")]
    public Output<string?> PrUrl { get; set; } = default!;

    [Output(Description = "Why the step failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public ReleaseGitStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<ReleaseGitStepActivity>>();
        var api = context.GetRequiredService<TammaApiClient>();
        var operation = Operation.Get(context);
        var repository = Repository.Get(context);
        var branch = BranchName.GetOrDefault(context) ?? "";
        var baseBranch = string.IsNullOrWhiteSpace(BaseBranch.GetOrDefault(context)) ? "main" : BaseBranch.GetOrDefault(context)!;
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var correlationId = context.WorkflowExecutionContext.Id;
        var ct = context.CancellationToken;

        GitCallResponse? response = operation switch
        {
            CreateBranch => await api.CreateBranchAsync(repository, new GitCreateBranchRequest
            {
                BranchName = branch,
                BaseRef = baseBranch,
                ConflictStrategy = CreateBranchActivity.DefaultConflictStrategy,
                CorrelationId = correlationId,
            }, tenantId, ct).ConfigureAwait(false),
            OpenPullRequest => await api.CreatePullRequestAsync(repository, new GitCreatePrRequest
            {
                Title = Title.GetOrDefault(context) ?? "Release",
                Body = Body.GetOrDefault(context),
                HeadRef = branch,
                BaseRef = baseBranch,
                CorrelationId = correlationId,
            }, tenantId, ct).ConfigureAwait(false),
            ClosePullRequest => await api.ClosePullRequestAsync(repository, PrNumber.Get(context),
                new GitClosePrRequest { CorrelationId = correlationId }, tenantId, ct).ConfigureAwait(false),
            _ => null,
        };

        var error = Check(operation, response);
        if (error is not null)
        {
            logger?.LogError("Release git step {Operation} failed on {Repository}: {Why}", operation, repository, error);
            Error.Set(context, error);
            await context.CompleteActivityWithOutcomesAsync("Error");
            return;
        }

        CreatedBranch.Set(context, response!.BranchRef ?? branch);
        OpenedPrNumber.Set(context, response.PrNumber ?? 0);
        PrUrl.Set(context, response.PrUrl);
        Error.Set(context, (string?)null);
        await context.CompleteActivityWithOutcomesAsync("Done");
    }

    /// <summary>Null when the step worked; otherwise why not. Fails closed on no answer,
    /// an unknown operation, or a PR create that returned no number.</summary>
    public static string? Check(string? operation, GitCallResponse? response)
    {
        if (operation is not (CreateBranch or OpenPullRequest or ClosePullRequest))
            return $"unknown release git step '{operation}'";
        if (response is not { Success: true })
            return response?.FailureReason ?? response?.FailureCode ?? "the git mediation endpoint did not answer";
        if (operation == OpenPullRequest && (response.PrNumber ?? 0) <= 0)
            return "the pull request was not created";
        return null;
    }
}
