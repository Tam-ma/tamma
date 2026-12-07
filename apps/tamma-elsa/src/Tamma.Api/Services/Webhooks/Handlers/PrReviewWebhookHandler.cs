using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Activities.ADL;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Webhooks.Handlers;

/// <summary>
/// A submitted pull request review starts <c>pr-review-feedback</c> for that PR
/// (GitHub <c>pull_request_review.submitted</c>). Every review comment on GitHub belongs to a
/// submitted review, so one binding covers reviews, single comments and replies.
///
/// <para>Only Tamma's own open PRs (head branch <c>tamma/…</c>). A PR that has
/// already had <see cref="ReviewFeedbackEvents.MaxRounds"/> rounds (counted from
/// <see cref="ReviewFeedbackEvents.RoundCompleted"/> events) is skipped with an event. The
/// engine keeps one run per PR; a review that arrives during a run is picked up by that run's
/// next round.</para>
///
/// <para>Only the receiver-resolved tenant is forwarded, never anything from the payload.</para>
/// </summary>
public sealed class PrReviewWebhookHandler : IWebhookHandler
{
    internal const string ElsaClientName = Ci.CiCompletionPollerService.ElsaClientName;
    internal const string StartPath = "/elsa/api/adl/review-feedback/start";

    private static readonly Regex TammaBranch = new(@"^tamma/(?<issue>\d+)?", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PrReviewWebhookHandler> _logger;

    public PrReviewWebhookHandler(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        PlatformKind kind,
        string eventTypePattern,
        ILogger<PrReviewWebhookHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventTypePattern);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _scopeFactory = scopeFactory;
        Kind = kind;
        EventTypePattern = eventTypePattern;
        _logger = logger;
    }

    public PlatformKind Kind { get; }

    public string EventTypePattern { get; }

    /// <summary>The PR a review was submitted on.</summary>
    internal sealed record ReviewedPr(int PrNumber, string HeadBranch, string BaseBranch, string? PrUrl, int IssueNumber);

    public async Task HandleAsync(PlatformWebhookEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.TenantId is null || string.IsNullOrWhiteSpace(evt.RepoFullName)) return;
        if (!TryExtract(evt, out var pr)) return;

        var repo = evt.RepoFullName;
        var rounds = await CountRoundsAsync(evt.TenantId.Value, repo, pr.PrNumber).ConfigureAwait(false);
        if (rounds >= ReviewFeedbackEvents.MaxRounds)
        {
            _logger.LogInformation("Review on {Repo}#{Pr} skipped: {Rounds} review rounds already ran",
                LogSanitizer.Clean(repo), pr.PrNumber, rounds);
            await AppendSkippedAsync(evt.TenantId.Value, repo, pr, "round_cap_reached", rounds).ConfigureAwait(false);
            return;
        }

        var engine = _httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(StartPath, new
        {
            tenantId = evt.TenantId.Value.ToString(),
            repository = repo,
            prNumber = pr.PrNumber,
            branchName = pr.HeadBranch,
            baseBranch = pr.BaseBranch,
            prUrl = pr.PrUrl,
            issueNumber = pr.IssueNumber,
            priorRounds = rounds,
        }, Json, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Starting pr-review-feedback for {Repo}#{Pr} returned {Status}",
                LogSanitizer.Clean(repo), pr.PrNumber, (int)response.StatusCode);
            return;
        }
        _logger.LogInformation("pr-review-feedback requested for {Repo}#{Pr}", LogSanitizer.Clean(repo), pr.PrNumber);
    }

    /// <summary>Read a submitted review on an open Tamma PR. False for anything else.</summary>
    internal static bool TryExtract(PlatformWebhookEvent evt, out ReviewedPr pr)
    {
        pr = default!;
        if (evt.Kind != PlatformKind.GitHub) return false;
        var root = evt.ParsedJson;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!string.Equals(ReadString(root, "action"), "submitted", StringComparison.OrdinalIgnoreCase)) return false;
        if (!root.TryGetProperty("pull_request", out var p) || p.ValueKind != JsonValueKind.Object) return false;
        if (!string.Equals(ReadString(p, "state"), "open", StringComparison.OrdinalIgnoreCase)) return false;

        var number = p.TryGetProperty("number", out var n) && n.TryGetInt32(out var v) ? v : 0;
        var head = p.TryGetProperty("head", out var h) ? ReadString(h, "ref") : null;
        var baseRef = p.TryGetProperty("base", out var b) ? ReadString(b, "ref") : null;
        if (string.IsNullOrWhiteSpace(evt.RepoFullName) || h.ValueKind != JsonValueKind.Object || !h.TryGetProperty("repo", out var headRepo)
            || !string.Equals(ReadString(headRepo, "full_name"), evt.RepoFullName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (number <= 0 || string.IsNullOrWhiteSpace(head)) return false;

        var match = TammaBranch.Match(head);
        if (!match.Success) return false;
        var issue = match.Groups["issue"].Success && int.TryParse(match.Groups["issue"].Value, out var i) ? i : 0;

        pr = new ReviewedPr(number, head, baseRef ?? "", ReadString(p, "html_url"), issue);
        return true;
    }

    private async Task<int> CountRoundsAsync(Guid tenantId, string repo, int prNumber)
    {
        using var scope = _scopeFactory.CreateScope();
        var events = scope.ServiceProvider.GetRequiredService<IEventRepository>();
        const int pageSize = 200;
        var rounds = 0;
        int total;
        var offset = 0;
        do
        {
            var page = await events.QueryWithPaginationAsync(
                tenantId, ReviewFeedbackEvents.RoundCompleted, null, pageSize, offset).ConfigureAwait(false);
            rounds += page.Events.Count(e => IsFor(e.Tags, repo, prNumber));
            if (page.Events.Count == 0) break;
            offset += page.Events.Count;
            total = page.Total;
        } while (rounds < ReviewFeedbackEvents.MaxRounds && offset < total);
        return rounds;
    }

    internal static bool IsFor(string? tagsJson, string repo, int prNumber)
    {
        if (string.IsNullOrWhiteSpace(tagsJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(tagsJson);
            var tags = doc.RootElement;
            return string.Equals(ReadString(tags, "repository"), repo, StringComparison.OrdinalIgnoreCase)
                && ReadString(tags, "prNumber") == prNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task AppendSkippedAsync(Guid tenantId, string repo, ReviewedPr pr, string reason, int rounds)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var events = scope.ServiceProvider.GetRequiredService<IEventRepository>();
            await events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = ReviewFeedbackEvents.RunSkipped,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(new
                {
                    tenantId = tenantId.ToString(),
                    repository = repo,
                    prNumber = pr.PrNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(new { reason, rounds }),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "REVIEW_FEEDBACK.RUN.SKIPPED append failed");
        }
    }

    private static string? ReadString(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
