using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Core;
using Tamma.Core.Deploy;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 41-31 — reads one repository's deploy history (production deploy successes, rollback
/// successes, pipeline successes) back from the DCB stream. Throws on any failure: the caller
/// turns that into <see cref="RollbackTarget.OutcomeQueryFailed"/>, never into "nothing found".
/// A read that stopped before the start of the stream says so with
/// <see cref="DeployHistory.Horizon"/>.
/// </summary>
public interface IDeployHistoryReader
{
    Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct);

    /// <summary>Story 41-22 — every <c>DEPLOY.ROLLBACK.*</c> event of the repository (requested,
    /// approved, rejected, failed, …), so a caller can find a rollback it already asked for in
    /// any state. Same paging, window and failure rules as <see cref="ReadAsync"/>.</summary>
    Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct);
}

/// <summary>
/// The engine-host <see cref="IDeployHistoryReader"/>: pages through the API's tenant-scoped
/// event query (<c>GET /api/engine/events/query?type=…</c>). The engine host has no database
/// connection of its own, so it reads over the same internal hop as
/// <c>HttpLifecycleReEntryService</c> (bearer service token + <c>X-Tenant-Id</c>). A plain read
/// of Tamma's own API, not an external effect, so it does not extend <c>TammaApiClient</c>.
///
/// <para>The query filters by type only (it has no repository filter); the repository is matched
/// here. Each type is read at most <see cref="MaxPagesPerType"/> pages of <see cref="PageSize"/>,
/// newest first, across the whole tenant. When a type still has pages left, the read is cut
/// short: <see cref="DeployHistory.Horizon"/> is set to the oldest sequence that every such type
/// was read back to, and the caller trusts only events from there on
/// (<see cref="RollbackTarget.ResolveWithin"/>), so a busy tenant never reads as "no known-good
/// release".</para>
/// </summary>
public sealed class HttpDeployHistoryReader : IDeployHistoryReader
{
    public const int PageSize = 200;
    public const int MaxPagesPerType = 5;

    internal static readonly string[] Types =
    {
        RollbackTarget.StageSuccessType,
        RollbackTarget.RollbackSuccessType,
        RollbackTarget.PipelineSuccessType,
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HttpDeployHistoryReader> _logger;
    private readonly string _baseUrl;
    private readonly string? _token;

    public HttpDeployHistoryReader(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<HttpDeployHistoryReader> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _baseUrl = (configuration?["Tamma:ApiUrl"]
                    ?? Environment.GetEnvironmentVariable("TAMMA_API_URL")
                    ?? "http://localhost:3000").TrimEnd('/');
        _token = configuration?["Tamma:ApiToken"]
                 ?? Environment.GetEnvironmentVariable("TAMMA_API_TOKEN");
    }

    public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
        => ReadTypesAsync(Types.Select(t => (t, false)), tenantId, repository, ct);

    public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct)
        => ReadTypesAsync(new[] { (Tamma.Core.Incidents.IncidentResponse.RollbackEventPrefix, true) }, tenantId, repository, ct);

    private async Task<DeployHistory> ReadTypesAsync(
        IEnumerable<(string Type, bool Prefix)> types, Guid? tenantId, string repository, CancellationToken ct)
    {
        var all = new List<DeployHistoryEvent>();
        long? horizon = null;
        foreach (var (type, prefix) in types)
        {
            long? cursor = null;
            long? oldest = null;
            var cutShort = false;
            for (var page = 0; page < MaxPagesPerType; page++)
            {
                var url = $"{_baseUrl}/api/engine/events/query?type={Uri.EscapeDataString(type)}&limit={PageSize}"
                          + (prefix ? "&prefix=true" : "")
                          + (cursor is { } c ? $"&cursor={c}" : "");
                using var response = await SendAsync(url, tenantId, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Deploy history read returned {Status}", (int)response.StatusCode);
                    throw ReadFailed($"HTTP {(int)response.StatusCode}");
                }
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var (events, next) = ParsePage(body);
                foreach (var e in events)
                    if (e.Sequence > 0 && (oldest is null || e.Sequence < oldest)) oldest = e.Sequence;
                all.AddRange(events.Where(e => string.Equals(
                    e.Tags.TryGetValue("repository", out var r) ? r : "", repository, StringComparison.OrdinalIgnoreCase)));
                if (next is null) break;
                cursor = next;
                cutShort = page == MaxPagesPerType - 1;
            }
            if (cutShort)
            {
                // Everything older than this type's oldest event read is unknown for this type.
                var typeHorizon = oldest ?? long.MaxValue;
                horizon = horizon is null ? typeHorizon : Math.Max(horizon.Value, typeHorizon);
                _logger.LogWarning("Deploy history for {Type} cut short at sequence {Horizon}", type, typeHorizon);
            }
        }
        return new DeployHistory(all, horizon);
    }

    /// <summary>Parses one <c>/api/engine/events/query</c> page. Throws a <see cref="TammaError"/>
    /// on a body that is not the expected shape (an unreadable page is a failed read).</summary>
    public static (IReadOnlyList<DeployHistoryEvent> Events, long? NextCursor) ParsePage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("events", out var events)
                || events.ValueKind != JsonValueKind.Array)
                throw ReadFailed("response has no events array");

            var list = new List<DeployHistoryEvent>();
            foreach (var e in events.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                list.Add(new DeployHistoryEvent(
                    Sequence: e.TryGetProperty("sequenceNumber", out var s) && s.TryGetInt64(out var n) ? n : 0,
                    EventId: e.TryGetProperty("id", out var id) ? Flatten(id) : "",
                    Type: e.TryGetProperty("type", out var t) ? Flatten(t) : "",
                    Tags: FlattenObject(e, "tags"),
                    Data: FlattenObject(e, "data")));
            }
            long? next = root.TryGetProperty("nextCursor", out var nc) && nc.ValueKind == JsonValueKind.Number
                         && nc.TryGetInt64(out var cursor) ? cursor : null;
            return (list, next);
        }
        catch (JsonException ex)
        {
            throw ReadFailed("response is not JSON: " + ex.Message);
        }
    }

    private static IReadOnlyDictionary<string, string> FlattenObject(JsonElement e, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (e.TryGetProperty(name, out var obj) && obj.ValueKind == JsonValueKind.Object)
            foreach (var p in obj.EnumerateObject())
                map[p.Name] = Flatten(p.Value);
        return map;
    }

    private static string Flatten(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => v.GetRawText(),
    };

    private async Task<HttpResponseMessage> SendAsync(string url, Guid? tenantId, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(nameof(HttpDeployHistoryReader));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(_token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            if (tenantId is Guid t && t != Guid.Empty)
                request.Headers.TryAddWithoutValidation("X-Tenant-Id", t.ToString());
            return await client.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Deploy history read transport failure");
            throw ReadFailed(ex.GetType().Name);
        }
    }

    private static TammaError ReadFailed(string detail) => new(
        "DEPLOY.HISTORY.READ_FAILED",
        "Deploy history read failed: " + detail,
        retryable: true,
        severity: TammaErrorSeverity.High);
}
