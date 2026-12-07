using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.ADL;

/// <summary>
/// The pull request writes of <c>pr-review-feedback</c>, in one step: reply in each thread
/// (resolving the ones marked to resolve), ask reviewers to look again, add/remove labels and
/// post an optional summary comment. A write that fails is logged and counted, never fatal:
/// the round is already done, and the next review starts the flow again.
/// </summary>
[Activity("Tamma.ADL", "Post Review Replies",
    "Reply in review threads, re-request reviewers, update labels",
    Kind = ActivityKind.Task)]
public class PostReviewRepliesActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "JSON array of {threadId, body, resolve}")]
    public Input<string?> RepliesJson { get; set; } = new((string?)null);

    [Input(Description = "JSON array of logins to ask for another review")]
    public Input<string?> ReRequestJson { get; set; } = new((string?)null);

    [Input(Description = "Labels to add")]
    public Input<string[]?> AddLabels { get; set; } = new((string[]?)null);

    [Input(Description = "Labels to remove")]
    public Input<string[]?> RemoveLabels { get; set; } = new((string[]?)null);

    [Input(Description = "Summary comment on the pull request (optional)")]
    public Input<string?> Comment { get; set; } = new((string?)null);

    [Output(Description = "Replies the platform accepted")]
    public Output<int> RepliedCount { get; set; } = default!;

    [Output(Description = "Writes that failed (replies, reviewers, labels, comment)")]
    public Output<int> FailedCount { get; set; } = default!;

    [JsonConstructor]
    public PostReviewRepliesActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<PostReviewRepliesActivity>>();
        var repository = Repository.Get(context);
        var prNumber = PrNumber.Get(context);
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var api = context.GetRequiredService<TammaApiClient>();
        var ct = context.CancellationToken;
        var correlation = $"{context.WorkflowExecutionContext.Id}:{Id}";
        var replied = 0;
        var failed = 0;

        async Task Try(string what, Func<Task<GitCallResponse?>> call, Action? onOk = null)
        {
            try
            {
                var r = await call().ConfigureAwait(false);
                if (r is { Success: true }) { onOk?.Invoke(); return; }
                failed++;
                logger?.LogWarning("{What} on {Repository}#{Pr} failed: {Why}", what, repository, prNumber, r?.FailureReason ?? r?.FailureCode ?? "no response");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failed++;
                logger?.LogWarning(ex, "{What} on {Repository}#{Pr} failed", what, repository, prNumber);
            }
        }

        var index = 0;
        foreach (var reply in Read<List<ReviewFeedbackPlan.ThreadReply>>(RepliesJson.GetOrDefault(context)) ?? new())
        {
            index++;
            await Try("Thread reply", () => api.ReplyToReviewThreadAsync(repository, prNumber, new GitReviewThreadReplyRequest
            {
                ThreadId = reply.ThreadId,
                Body = PostPullRequestFindingsActivity.Cap(reply.Body),
                Resolve = reply.Resolve,
                CorrelationId = $"{correlation}:reply-{index}",
            }, tenantId, ct), () => replied++).ConfigureAwait(false);
        }

        var reviewers = Read<List<string>>(ReRequestJson.GetOrDefault(context)) ?? new();
        if (reviewers.Count > 0)
            await Try("Review re-request", () => api.RequestPullRequestReviewersAsync(repository, prNumber,
                new GitPrReviewersRequest { Reviewers = reviewers, CorrelationId = $"{correlation}:reviewers" }, tenantId, ct)).ConfigureAwait(false);

        var add = AddLabels.GetOrDefault(context) ?? Array.Empty<string>();
        var remove = RemoveLabels.GetOrDefault(context) ?? Array.Empty<string>();
        if (add.Length > 0 || remove.Length > 0)
            await Try("Label update", () => api.SetPullRequestLabelsAsync(repository, prNumber,
                new GitPrLabelsRequest { AddLabels = add, RemoveLabels = remove, CorrelationId = $"{correlation}:labels" }, tenantId, ct)).ConfigureAwait(false);

        var comment = Comment.GetOrDefault(context);
        if (!string.IsNullOrWhiteSpace(comment))
            await Try("Summary comment", () => api.CommentOnPullRequestAsync(repository, prNumber,
                new GitPrCommentRequest { Body = PostPullRequestFindingsActivity.Cap(comment), CorrelationId = $"{correlation}:comment" }, tenantId, ct)).ConfigureAwait(false);

        RepliedCount.Set(context, replied);
        FailedCount.Set(context, failed);
        await context.CompleteActivityAsync();
    }

    private static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return null; }
    }
}
