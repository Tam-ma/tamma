using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Tamma.Core;
using Tamma.Core.StatusAnswer;

namespace Tamma.Activities.StatusAnswer;

/// <summary>Body of <c>POST /api/engine/status-answer/gather</c>.</summary>
public sealed record StatusAnswerGatherRequestBody(
    Guid RunId,
    Guid ActingUserId,
    StatusClassification Classification,
    IReadOnlyList<StatusSourceKind>? AdditionalSources,
    int Attempt);

/// <summary>Answer of <c>POST /api/engine/status-answer/gather</c>.</summary>
public sealed record StatusAnswerGatherResponseBody(
    IReadOnlyList<StatusSourceRecord> Sources,
    IReadOnlyList<StatusSourceKind> CheckedKinds);

/// <summary>Body of <c>POST /api/engine/status-answer/fix-stale</c>.</summary>
public sealed record StatusAnswerFixStaleRequestBody(
    Guid RunId,
    Guid ActingUserId,
    Guid ConversationId,
    IReadOnlyList<StaleArtifact> StaleArtifacts);

/// <summary>
/// Story D15-26 — the engine host has no database, so <c>StatusAnswerWorkflow</c> reads live sources
/// and fixes stale artifacts through the API (<c>/api/engine/status-answer/*</c>), over the same
/// internal hop as the other engine reads (bearer service token + <c>X-Tenant-Id</c>). The API runs the
/// same gatherer and stale fixer the chat path uses. Any failure throws: a failed read is never
/// reported as "nothing found".
/// </summary>
public sealed class HttpStatusAnswerPorts : IStatusAnswerGatherPort, IStatusAnswerStaleFixPort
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
        var body = new StatusAnswerGatherRequestBody(
            runId, ParseGuid(actingUserId), classification, additionalSources?.ToList(), attempt);
        var answer = await PostAsync<StatusAnswerGatherResponseBody>("gather", tenantId, body, ct).ConfigureAwait(false);
        return (answer.Sources ?? Array.Empty<StatusSourceRecord>(), answer.CheckedKinds ?? Array.Empty<StatusSourceKind>());
    }

    public async Task<IReadOnlyList<StaleFixRecord>> FixStaleAsync(
        Guid runId,
        string tenantId,
        string actingUserId,
        string conversationId,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        CancellationToken ct = default)
    {
        var body = new StatusAnswerFixStaleRequestBody(
            runId, ParseGuid(actingUserId), ParseGuid(conversationId), staleArtifacts);
        return await PostAsync<List<StaleFixRecord>>("fix-stale", tenantId, body, ct).ConfigureAwait(false);
    }

    private async Task<T> PostAsync<T>(string step, string tenantId, object body, CancellationToken ct)
    {
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty)
            throw new TammaError("STATUS_ANSWER_NO_TENANT", $"status-answer {step}: the workflow has no tenant id.");

        var client = _httpClientFactory.CreateClient(nameof(HttpStatusAnswerPorts));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/engine/status-answer/{step}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, StatusAnswerJson.Options), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenant.ToString("D"));

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new TammaError("STATUS_ANSWER_API_FAILED",
                $"status-answer {step}: the API answered {(int)response.StatusCode}.", retryable: true);
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(json, StatusAnswerJson.Options)
            ?? throw new TammaError("STATUS_ANSWER_API_EMPTY", $"status-answer {step}: the API answered with no body.");
    }

    private static Guid ParseGuid(string? value) =>
        Guid.TryParse(value, out var g) ? g : Guid.Empty;
}
