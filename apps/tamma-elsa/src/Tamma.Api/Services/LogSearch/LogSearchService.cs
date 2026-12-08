using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Api.Services.Compliance;

namespace Tamma.Api.Services.LogSearch;

/// <summary>One search of the caller's tenant logs. Times are UTC.</summary>
public sealed record LogSearchQuery(
    string? Text,
    IReadOnlyList<string> Levels,
    DateTime From,
    DateTime To,
    string? Source,
    string? CorrelationId,
    LogCursor? After,
    int Size);

/// <summary>Where the previous page ended: its last line's timestamp (epoch ms) and index order.
/// Wire form <c>"{ms}:{doc}"</c>.</summary>
public sealed record LogCursor(long TimestampMs, long Doc)
{
    public override string ToString() => $"{TimestampMs}:{Doc}";

    public static bool TryParse(string? text, out LogCursor? cursor)
    {
        cursor = null;
        var parts = (text ?? "").Split(':');
        if (parts.Length != 2
            || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            || !long.TryParse(parts[1], System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var doc))
            return false;
        cursor = new LogCursor(ms, doc);
        return true;
    }
}

/// <summary>One log line as the explorer shows it. Text fields are redacted.</summary>
public sealed record LogEntry(
    DateTime Timestamp,
    string Level,
    string Message,
    string? Source,
    string? RequestPath,
    string? RequestId,
    string? CorrelationId,
    string? WorkflowInstanceId,
    string? ExceptionType,
    string? ExceptionMessage);

/// <param name="NextAfter">Pass as <c>after</c> for the next (older) page; null on the last page.</param>
public sealed record LogSearchResult(IReadOnlyList<LogEntry> Entries, string? NextAfter);

public interface ILogSearchService
{
    /// <summary>False when no OpenSearch is configured (<c>OpenSearch:Enabled=false</c>).</summary>
    bool IsAvailable { get; }

    /// <summary>Search <paramref name="tenantId"/>'s log lines. Null when OpenSearch cannot be reached.</summary>
    Task<LogSearchResult?> SearchAsync(Guid tenantId, LogSearchQuery query, CancellationToken ct = default);
}

/// <summary>
/// Issue #284 — the in-app log explorer's read of the existing OpenSearch log indexes.
/// <list type="bullet">
///   <item><b>Tenant-scoped on the server</b>: every query has a <c>term</c> filter on
///     <c>fields.tenantId</c> (stamped by <c>TenantContextMiddleware</c> on API lines and by
///     <c>RunTenant</c> on Elsa server lines while a tenant's workflow runs) set from the caller's
///     resolved tenant, never from the request. Lines with no tenant are never returned.</item>
///   <item><b>No secrets shown</b>: only a fixed set of fields is read (<c>_source</c> allowlist),
///     and every text field is masked by <see cref="TranscriptMasker"/> (the platform's fixed secret
///     and personal-data rules, whole PEM keys, the credential redactor; fail-closed).</item>
///   <item>The text is a plain <c>match</c> on the message (no query syntax), newest first, paged
///     with <c>search_after</c> on (timestamp, index order) so lines in the same millisecond are not lost.</item>
/// </list>
/// </summary>
public sealed class LogSearchService : ILogSearchService
{
    public const string HttpClientName = "opensearch-logs";
    public const int MaxSize = 200;
    public const int MaxTextLength = 200;
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

    /// <summary>Serilog level names, as stored.</summary>
    public static readonly IReadOnlyList<string> KnownLevels = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

    private static readonly string[] SourceFields =
    [
        "@timestamp", "level", "message",
        "fields.SourceContext", "fields.RequestPath", "fields.RequestId",
        "fields.correlationId", "fields.CorrelationId", "fields.workflowInstanceId", "fields.WorkflowInstanceId",
        "exceptions.ClassName", "exceptions.Message",
    ];

    private readonly IHttpClientFactory _http;
    private readonly ILogger<LogSearchService> _logger;
    private readonly string _baseUrl;
    private readonly string _indexPattern;

    public LogSearchService(IHttpClientFactory http, IConfiguration configuration, ILogger<LogSearchService> logger)
    {
        _http = http;
        _logger = logger;
        IsAvailable = configuration.GetValue("OpenSearch:Enabled", true);
        _baseUrl = (configuration["OpenSearch:Url"] ?? "http://opensearch:9200").TrimEnd('/');
        // The API's own lines and the Elsa server's (which carry the tenant while a tenant's workflow runs).
        _indexPattern = (configuration["OpenSearch:IndexPrefix"] ?? "tamma-api-dotnet") + "-*,"
                        + (configuration["OpenSearch:ElsaIndexPrefix"] ?? "tamma-elsa") + "-*";
    }

    public bool IsAvailable { get; }

    public async Task<LogSearchResult?> SearchAsync(Guid tenantId, LogSearchQuery query, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("A tenant is required.", nameof(tenantId));
        var body = BuildQuery(tenantId, query);
        try
        {
            using var client = _http.CreateClient(HttpClientName);
            using var response = await client.PostAsJsonAsync(
                $"{_baseUrl}/{_indexPattern}/_search?ignore_unavailable=true&allow_no_indices=true", body, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Log search returned {Status}", (int)response.StatusCode);
                return null;
            }
            var json = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false);
            return Parse(json, query.Size);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Log search failed");
            return null;
        }
    }

    /// <summary>The OpenSearch request body. Public for tests: the tenant filter is the guard.</summary>
    public static JsonObject BuildQuery(Guid tenantId, LogSearchQuery query)
    {
        var filters = new JsonArray
        {
            new JsonObject { ["term"] = new JsonObject { ["fields.tenantId"] = tenantId.ToString("D") } },
            new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["@timestamp"] = new JsonObject
                    {
                        ["gte"] = new DateTimeOffset(query.From).ToUnixTimeMilliseconds(),
                        ["lte"] = new DateTimeOffset(query.To).ToUnixTimeMilliseconds(),
                        ["format"] = "epoch_millis",
                    },
                },
            },
        };
        if (query.Levels.Count > 0)
            filters.Add(new JsonObject { ["terms"] = new JsonObject { ["level"] = new JsonArray(query.Levels.Select(l => (JsonNode)l).ToArray()) } });
        if (!string.IsNullOrWhiteSpace(query.Source))
            filters.Add(new JsonObject { ["prefix"] = new JsonObject { ["fields.SourceContext"] = query.Source.Trim() } });
        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
        {
            var id = query.CorrelationId.Trim();
            filters.Add(new JsonObject
            {
                ["bool"] = new JsonObject
                {
                    ["should"] = new JsonArray(
                        new JsonObject { ["term"] = new JsonObject { ["fields.correlationId"] = id } },
                        new JsonObject { ["term"] = new JsonObject { ["fields.CorrelationId"] = id } },
                        new JsonObject { ["term"] = new JsonObject { ["fields.RequestId"] = id } },
                        new JsonObject { ["term"] = new JsonObject { ["fields.workflowInstanceId"] = id } },
                        new JsonObject { ["term"] = new JsonObject { ["fields.WorkflowInstanceId"] = id } }),
                    ["minimum_should_match"] = 1,
                },
            });
        }

        var must = new JsonArray();
        if (!string.IsNullOrWhiteSpace(query.Text))
            must.Add(new JsonObject { ["match"] = new JsonObject { ["message"] = new JsonObject { ["query"] = query.Text.Trim(), ["operator"] = "and" } } });

        var body = new JsonObject
        {
            ["size"] = query.Size,
            ["track_total_hits"] = false,
            ["sort"] = new JsonArray(
                new JsonObject { ["@timestamp"] = new JsonObject { ["order"] = "desc" } },
                new JsonObject { ["_doc"] = new JsonObject { ["order"] = "desc" } }),
            ["_source"] = new JsonArray(SourceFields.Select(f => (JsonNode)f).ToArray()),
            ["query"] = new JsonObject { ["bool"] = new JsonObject { ["filter"] = filters, ["must"] = must } },
        };
        if (query.After is { } after)
            body["search_after"] = new JsonArray(after.TimestampMs, after.Doc);
        return body;
    }

    internal static LogSearchResult Parse(JsonObject? json, int size)
    {
        var hits = json?["hits"]?["hits"] as JsonArray ?? [];
        var entries = new List<LogEntry>(hits.Count);
        LogCursor? last = null;
        foreach (var hit in hits.OfType<JsonObject>())
        {
            var src = hit["_source"] as JsonObject;
            if (src is null) continue;
            var fields = src["fields"] as JsonObject;
            var exception = (src["exceptions"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            var ts = Str(src["@timestamp"]);
            var timestamp = DateTime.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                ? t : DateTime.MinValue;
            if (hit["sort"] is JsonArray { Count: 2 } sort
                && sort[0] is JsonValue a && a.TryGetValue<long>(out var sortMs)
                && sort[1] is JsonValue b && b.TryGetValue<long>(out var doc))
                last = new LogCursor(sortMs, doc);

            entries.Add(new LogEntry(
                timestamp,
                Str(src["level"]) ?? "",
                Redact(Str(src["message"])) ?? "",
                Str(fields?["SourceContext"]),
                Redact(Str(fields?["RequestPath"])),
                Str(fields?["RequestId"]),
                Str(fields?["correlationId"]) ?? Str(fields?["CorrelationId"]),
                Str(fields?["workflowInstanceId"]) ?? Str(fields?["WorkflowInstanceId"]),
                Str(exception?["ClassName"]),
                Redact(Str(exception?["Message"]))));
        }
        return new LogSearchResult(entries, entries.Count >= size ? last?.ToString() : null);
    }

    private static string? Redact(string? text) => TranscriptMasker.Mask(text);

    private static string? Str(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString();
}
