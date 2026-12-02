using System.Text;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Clarify;

/// <summary>
/// Reads the answers to Tamma's clarifying questions that are already on the issue: people's
/// replies after Tamma's latest clarification comment (the questions or the hand-off), screened
/// server-side for who may answer (issue author, or write access and up) and for substance.
///
/// <para>Used when a clarification resumes after a re-queue. Answers posted while no wait was
/// listening (after a timeout or a hand-off) must count, and nothing may wait on questions
/// nobody can see: when nothing is found, or the issue cannot be read, the caller posts the
/// questions again before it waits.</para>
///
/// <para>Never throws. A failed read is <c>Found=false</c> (logged), so the caller asks again
/// visibly instead of continuing on guesses.</para>
/// </summary>
[Activity(
    "Tamma.Clarify",
    "Collect Issue Answers",
    "Read people's answers to the clarifying questions already posted on the issue",
    Kind = ActivityKind.Task
)]
public class CollectIssueAnswersActivity : CodeActivity
{
    private readonly ILogger<CollectIssueAnswersActivity>? _logger;
    private readonly TammaApiClient? _apiClient;

    [Input(Description = "Repository slug (owner/repo); empty → nothing to read")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Issue number; <= 0 → nothing to read")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Whether at least one answer was found")]
    public Output<bool> Found { get; set; } = default!;

    [Output(Description = "The answers, one block per comment, oldest first")]
    public Output<string?> AnswersText { get; set; } = default!;

    [JsonConstructor]
    public CollectIssueAnswersActivity() { }

    public CollectIssueAnswersActivity(ILogger<CollectIssueAnswersActivity> logger, TammaApiClient apiClient)
    {
        _logger = logger;
        _apiClient = apiClient;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.GetOrDefault(context);
        var issueNumber = IssueNumber.GetOrDefault(context);
        string? answers = null;

        if (!string.IsNullOrWhiteSpace(repository) && issueNumber > 0)
        {
            try
            {
                var api = _apiClient ?? context.GetRequiredService<TammaApiClient>();
                var response = await api.GetClarificationAnswersAsync(
                    repository!, issueNumber, context.WorkflowExecutionContext.Id,
                    CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
                    context.CancellationToken).ConfigureAwait(false);
                if (response is { Success: true })
                    answers = FormatAnswers(response.Comments);
                else
                    _logger?.LogWarning("Could not read answers on {Repo}#{Issue}; the questions will be asked again", repository, issueNumber);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Could not read answers on {Repo}#{Issue}; the questions will be asked again", repository, issueNumber);
            }
        }

        context.Set(Found, !string.IsNullOrWhiteSpace(answers));
        context.Set(AnswersText, answers);
    }

    /// <summary>One block per answer, attributed. Empty / no comments → null.</summary>
    public static string? FormatAnswers(IReadOnlyList<GitCommentDto>? comments)
    {
        if (comments is null || comments.Count == 0) return null;
        var sb = new StringBuilder();
        foreach (var c in comments.Where(c => !string.IsNullOrWhiteSpace(c.Body)))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append($"Answer posted on the issue by @{c.Author}:\n\n{c.Body}");
        }
        return sb.Length == 0 ? null : sb.ToString();
    }
}
