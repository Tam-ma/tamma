using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Core;
using Tamma.Core.Git;

namespace Tamma.Activities.Standup;

/// <summary>One event of a standup window, reduced to what the digest needs.</summary>
public sealed record WindowEvent(
    long Sequence, string EventId, string Type, DateTimeOffset? CreatedAt, string? IssueId, string Detail);

/// <summary>A repository's events in a window, oldest first. <see cref="Truncated"/> is true when
/// the read stopped before reading every event of the window.</summary>
public sealed record EventWindow(IReadOnlyList<WindowEvent> Events, bool Truncated);

/// <summary>
/// Story 41-7 — reads one repository's team events (<see cref="StandupWindow.Families"/>) in a time
/// window from the DCB stream. Throws a <see cref="TammaError"/> on any failure: a failed read is
/// never an empty window.
/// </summary>
public interface IEventWindowReader
{
    Task<EventWindow> ReadAsync(Guid tenantId, string repository, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <summary>
/// The engine-host <see cref="IEventWindowReader"/>: pages through the API's tenant-scoped event
/// query (<c>GET /api/engine/events/query?type=…&amp;prefix=true&amp;from=…&amp;to=…</c>) over the same
/// internal hop as 41-31's <c>HttpDeployHistoryReader</c> (bearer service token +
/// <c>X-Tenant-Id</c>). The window bounds the query itself, so a busy day is never read from the
/// wrong end. The query has no repository filter; the repository is matched here
/// (<see cref="RepositoryName.Same"/>).
///
/// <para>Bounds: each family is read at most <see cref="MaxPagesPerFamily"/> pages of
/// <see cref="PageSize"/> (newest first), and the window keeps at most the newest
/// <c>maxEvents</c> of the repository's events. Hitting either bound sets
/// <see cref="EventWindow.Truncated"/>.</para>
/// </summary>
public sealed class HttpEventWindowReader : IEventWindowReader
{
    public const int PageSize = 200;
    public const int MaxPagesPerFamily = 3;
    public const int DefaultMaxEvents = 300;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HttpEventWindowReader> _logger;
    private readonly string _baseUrl;
    private readonly string? _token;
    private readonly int _maxEvents;

    public HttpEventWindowReader(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<HttpEventWindowReader> logger,
        int maxEvents = DefaultMaxEvents)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _baseUrl = (configuration?["Tamma:ApiUrl"]
                    ?? Environment.GetEnvironmentVariable("TAMMA_API_URL")
                    ?? "http://localhost:3000").TrimEnd('/');
        _token = configuration?["Tamma:ApiToken"]
                 ?? Environment.GetEnvironmentVariable("TAMMA_API_TOKEN");
        _maxEvents = maxEvents > 0 ? maxEvents : DefaultMaxEvents;
    }

    public async Task<EventWindow> ReadAsync(
        Guid tenantId, string repository, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        // The API answers an unresolved tenant with an empty page; that must not read as a quiet day.
        if (tenantId == Guid.Empty)
            throw new TammaError("STANDUP.WINDOW.NO_TENANT",
                "The standup window read needs a verified tenant; without one the event query returns nothing.",
                retryable: false, severity: TammaErrorSeverity.High);

        var all = new List<WindowEvent>();
        var truncated = false;
        foreach (var family in StandupWindow.Families)
        {
            long? cursor = null;
            for (var page = 0; page < MaxPagesPerFamily; page++)
            {
                var url = $"{_baseUrl}/api/engine/events/query?type={Uri.EscapeDataString(family)}&prefix=true"
                          + $"&from={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}"
                          + $"&to={Uri.EscapeDataString(to.ToString("O", CultureInfo.InvariantCulture))}"
                          + $"&limit={PageSize}"
                          + (cursor is { } c ? $"&cursor={c}" : "");
                using var response = await SendAsync(url, tenantId, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Standup window read returned {Status}", (int)response.StatusCode);
                    throw ReadFailed($"HTTP {(int)response.StatusCode}");
                }
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var (events, next) = ParsePage(body);
                all.AddRange(events.Where(e => RepositoryName.Same(e.Repository, repository)).Select(e => e.Event));
                if (next is null) break;
                cursor = next;
                if (page == MaxPagesPerFamily - 1)
                {
                    truncated = true;
                    _logger.LogWarning("Standup window read of {Family} cut short after {Pages} pages", family, MaxPagesPerFamily);
                }
            }
        }

        var ordered = all.GroupBy(e => e.EventId).Select(g => g.First()).OrderBy(e => e.Sequence).ToList();
        if (ordered.Count > _maxEvents)
        {
            truncated = true;
            ordered = ordered.Skip(ordered.Count - _maxEvents).ToList(); // keep the newest
        }
        return new EventWindow(ordered, truncated);
    }

    /// <summary>Parses one <c>/api/engine/events/query</c> page. Throws a <see cref="TammaError"/>
    /// on a body that is not the expected shape (an unreadable page is a failed read).</summary>
    internal static (IReadOnlyList<(WindowEvent Event, string Repository)> Events, long? NextCursor) ParsePage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("events", out var events)
                || events.ValueKind != JsonValueKind.Array)
                throw ReadFailed("response has no events array");

            var list = new List<(WindowEvent, string)>();
            foreach (var e in events.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var tags = e.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
                var data = e.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
                var created = e.TryGetProperty("createdAt", out var ca) && ca.ValueKind == JsonValueKind.String
                              && DateTimeOffset.TryParse(ca.GetString(), CultureInfo.InvariantCulture,
                                  DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
                var detail = data.ValueKind == JsonValueKind.Object
                    ? (Text(data, "detail") is { Length: > 0 } dt ? dt : data.GetRawText())
                    : "";
                list.Add((new WindowEvent(
                    Sequence: e.TryGetProperty("sequenceNumber", out var s) && s.TryGetInt64(out var n) ? n : 0,
                    EventId: Text(e, "id") ?? "",
                    Type: Text(e, "type") ?? "",
                    CreatedAt: created,
                    IssueId: tags.ValueKind == JsonValueKind.Object ? Text(tags, "issueId") : null,
                    Detail: detail),
                    tags.ValueKind == JsonValueKind.Object ? Text(tags, "repository") ?? "" : ""));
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

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.GetRawText(),
            }
            : null;

    private async Task<HttpResponseMessage> SendAsync(string url, Guid tenantId, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(nameof(HttpEventWindowReader));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(_token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantId.ToString());
            return await client.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Standup window read transport failure");
            throw ReadFailed(ex.GetType().Name);
        }
    }

    private static TammaError ReadFailed(string detail) => new(
        "STANDUP.WINDOW.READ_FAILED",
        "The standup window read failed: " + detail,
        retryable: true,
        severity: TammaErrorSeverity.High);
}
