using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using Tamma.Core.CodeReview;

namespace Tamma.Activities.ADL;

/// <summary>
/// Posts findings on a pull request: one summary comment that lists every finding, and a
/// line-anchored review comment for each finding that has a file and a line.
///
/// <para>The summary is the record. <c>Posted</c> means the platform confirmed it;
/// anything else is <c>Failed</c>, so a hand-off never points at comments that are not
/// there. Line-anchored comments are an extra: one that the platform refuses (the line is
/// not in the diff, or the platform has no such comments) is counted and skipped, because
/// the summary already carries that finding.</para>
/// </summary>
[Activity("Tamma.ADL", "Post Pull Request Findings",
    "Post review or scan findings on the pull request and confirm they landed",
    Kind = ActivityKind.Task)]
[FlowNode("Posted", "Failed")]
public class PostPullRequestFindingsActivity : Activity
{
    /// <summary>GitHub rejects a comment body over 65,536 characters.</summary>
    public const int MaxBodyChars = 60_000;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = default!;

    [Input(Description = "Summary comment body (markdown)")]
    public Input<string?> Body { get; set; } = new((string?)null);

    [Input(Description = "JSON array of {path,line,body} line-anchored comments (optional)")]
    public Input<string?> InlineCommentsJson { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (GUID string); empty = single-user/platform")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Comments the platform confirmed (the summary plus anchored comments)")]
    public Output<int> PostedCount { get; set; } = default!;

    [Output(Description = "Line-anchored comments the platform refused")]
    public Output<int> InlineSkipped { get; set; } = default!;

    [Output(Description = "Why the summary was not posted (Failed outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public PostPullRequestFindingsActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<PostPullRequestFindingsActivity>>();
        var repository = Repository.GetOrDefault(context) ?? "";
        var prNumber = PrNumber.GetOrDefault(context);
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var body = Cap(Body.GetOrDefault(context));
        var correlation = context.WorkflowExecutionContext.Id;

        async Task Fail(string why)
        {
            logger?.LogError("Findings were not posted on {Repository}#{Pr}: {Why}", repository, prNumber, why);
            PostedCount.Set(context, 0);
            InlineSkipped.Set(context, 0);
            Error.Set(context, why);
            await context.CompleteActivityWithOutcomesAsync("Failed");
        }

        if (string.IsNullOrWhiteSpace(repository) || prNumber <= 0)
        {
            await Fail("there is no pull request to post on");
            return;
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            await Fail("there is nothing to post");
            return;
        }

        var api = context.GetRequiredService<TammaApiClient>();
        GitCallResponse? summary;
        try
        {
            summary = await api.CommentOnPullRequestAsync(repository, prNumber,
                new GitPrCommentRequest { Body = body, CorrelationId = $"{correlation}:{Id}:summary" },
                tenantId, context.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await Fail($"the pull request comment call failed: {ex.Message}");
            return;
        }
        if (summary is not { Success: true })
        {
            await Fail($"the platform did not accept the pull request comment ({summary?.Outcome ?? "no response"})");
            return;
        }

        var posted = 1;
        var skipped = 0;
        var index = 0;
        foreach (var comment in CodeReviewPanel.ParseInlineComments(InlineCommentsJson.GetOrDefault(context)))
        {
            index++;
            try
            {
                var response = await api.ReviewCommentOnPullRequestAsync(repository, prNumber,
                    new GitPrReviewCommentRequest
                    {
                        Body = Cap(comment.Body), Path = comment.Path, Line = comment.Line,
                        CorrelationId = $"{correlation}:{Id}:line-{index}",
                    },
                    tenantId, context.CancellationToken).ConfigureAwait(false);
                if (response is { Success: true }) posted++;
                else skipped++;
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                skipped++;
                logger?.LogWarning(ex, "Line comment {Index} was not posted on {Repository}#{Pr}; the summary lists it", index, repository, prNumber);
            }
        }

        PostedCount.Set(context, posted);
        InlineSkipped.Set(context, skipped);
        Error.Set(context, (string?)null);
        await context.CompleteActivityWithOutcomesAsync("Posted");
    }

    internal static string Cap(string? text)
        => string.IsNullOrEmpty(text) || text.Length <= MaxBodyChars
            ? text ?? ""
            : text[..MaxBodyChars] + "\n\n[cut: the comment was too long]";
}
