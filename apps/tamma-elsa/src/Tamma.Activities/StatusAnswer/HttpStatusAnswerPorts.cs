using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Tamma.Core;
using Tamma.Core.StatusAnswer;

namespace Tamma.Activities.StatusAnswer;

/// <summary>Answer of <c>GET /api/engine/status-answer/gather</c>.</summary>
public sealed record StatusAnswerGatherResponseBody(
    IReadOnlyList<StatusSourceRecord> Sources,
    IReadOnlyList<StatusSourceKind> CheckedKinds);

/// <summary>
/// Story D15-26 — the engine host has no database, so <c>StatusAnswerWorkflow</c> reads live sources
/// through the API (<c>GET /api/engine/status-answer/gather</c>), over the same internal hop as the
/// other engine reads (bearer service token + <c>X-Tenant-Id</c>). The API runs the same gatherer the
/// chat path uses. Any failure throws: a failed read is never reported as "nothing found".
/// </summary>
public sealed class HttpStatusAnswerPorts : IStatusAnswerGatherPort
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _baseUrl;
    private readonly string? _token;

    public HttpStatusAnswerPorts(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _baseUrl = (configuration?["Tamma:ApiUrl"]
                    ?? Environment.GetEnvironmentVariable("TAMMA_API_URL")
                    ?? "http://localhost:3000").TrimEnd('/');
        _token = configuration?["Tamma:ApiToken"]
                 ?? Environment.GetEnvironmentVariable("TAMMA_API_TOKEN");
    }

    public async Task<(IReadOnlyList<StatusSourceRecord> Sources, IReadOnlyList<StatusSourceKind> CheckedKinds)> GatherAsync(
        Guid runId,
        string tenantId,
        string actingUserId,
        StatusClassification classification,
        IReadOnlyCollection<StatusSourceKind>? additionalSources,
        int attempt,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty)
            throw new TammaError("STATUS_ANSWER_NO_TENANT", "status-answer gather: the workflow has no tenant id.");

        var url = BuildGatherUrl(_baseUrl, runId, actingUserId, classification, additionalSources, attempt);
        var client = _httpClientFactory.CreateClient(nameof(HttpStatusAnswerPorts));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(_token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenant.ToString("D"));

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new TammaError("STATUS_ANSWER_API_FAILED",
                $"status-answer gather: the API answered {(int)response.StatusCode}.", retryable: true);
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var answer = JsonSerializer.Deserialize<StatusAnswerGatherResponseBody>(json, StatusAnswerJson.Options)
            ?? throw new TammaError("STATUS_ANSWER_API_EMPTY", "status-answer gather: the API answered with no body.");
        return (answer.Sources ?? Array.Empty<StatusSourceRecord>(), answer.CheckedKinds ?? Array.Empty<StatusSourceKind>());
    }

    internal static string BuildGatherUrl(
        string baseUrl,
        Guid runId,
        string actingUserId,
        StatusClassification classification,
        IReadOnlyCollection<StatusSourceKind>? additionalSources,
        int attempt)
    {
        var query = new List<string>
        {
            $"runId={runId:D}",
            $"question={Uri.EscapeDataString(classification.Question ?? string.Empty)}",
            $"attempt={attempt}",
        };
        if (Guid.TryParse(actingUserId, out var user) && user != Guid.Empty)
            query.Add($"actingUserId={user:D}");
        if (!string.IsNullOrWhiteSpace(classification.Repository))
            query.Add($"repository={Uri.EscapeDataString(classification.Repository)}");
        if (!string.IsNullOrWhiteSpace(classification.IssueId))
            query.Add($"issueId={Uri.EscapeDataString(classification.IssueId)}");
        if (classification.PullRequestNumber is { } pr)
            query.Add($"pullRequestNumber={pr}");
        if (!string.IsNullOrWhiteSpace(classification.WorkflowInstanceId))
            query.Add($"workflowInstanceId={Uri.EscapeDataString(classification.WorkflowInstanceId)}");
        if (additionalSources is { Count: > 0 })
            query.Add($"additionalSources={Uri.EscapeDataString(string.Join(',', additionalSources))}");
        return $"{baseUrl}/api/engine/status-answer/gather?{string.Join('&', query)}";
    }
}
