using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>
/// Why a model provider refused a call. A provider's error body can repeat the prompt, so the
/// body is read once, here, where the response arrives, and only the values below leave: never
/// any of its text. <see cref="Message"/> is Tamma's own sentence built from them.
///
/// <para>The engine and the provider-problem reporter still read a failure's message with
/// <see cref="AccountRefusal"/> and <see cref="ProviderWire"/>. The sentence uses wording those
/// readers know, so they answer the same as they did for the provider's own text
/// (<c>ProviderCallErrorTests</c> checks it).</para>
/// </summary>
public sealed record ProviderCallError
{
    /// <summary>How much of a body the text rules read (Gemini puts its retry time past 500).</summary>
    private const int MaxTextRead = 2000;

    /// <summary>The provider's key in Tamma's catalog, e.g. <c>anthropic</c>.</summary>
    public required string Provider { get; init; }

    /// <summary>The provider's HTTP status.</summary>
    public required int Status { get; init; }

    /// <summary>The provider's own machine code, only when it is one of <see cref="KnownCodes"/>.</summary>
    public string? Code { get; init; }

    /// <summary>The provider's request id, from the response headers.</summary>
    public string? RequestId { get; init; }

    /// <summary>What kind of limit was hit. Read only for a 429, 400, 402 or 403.</summary>
    public ProviderLimitKind Limit { get; init; }

    /// <summary>Whether the provider refused the account, and why.</summary>
    public AccountRefusalKind Refusal { get; init; }

    /// <summary>The provider refused the key: a 401, or a 403 that says so.</summary>
    public bool KeyRefused { get; init; }

    /// <summary>When the provider said to try again, if it did.</summary>
    public DateTimeOffset? ResetsAt { get; init; }

    /// <summary>Tamma's sentence for logs, events and results.</summary>
    public string Message
    {
        get
        {
            var why = new List<string>();
            if (Limit == ProviderLimitKind.UsedUp) why.Add("the usage limit is used up");
            if (Limit == ProviderLimitKind.RateLimited) why.Add("the rate limit was hit");
            switch (Refusal)
            {
                case AccountRefusalKind.BillingPastDue: why.Add("a payment is past due"); break;
                case AccountRefusalKind.SubscriptionUnusable: why.Add("the subscription is inactive"); break;
                case AccountRefusalKind.SignInExpired: why.Add("the sign-in has expired"); break;
                case AccountRefusalKind.NotSignedIn: why.Add("the account is not signed in"); break;
            }
            if (KeyRefused) why.Add("the API key was refused");
            // ProviderWire reads a 403 as a refused key when it names one and no model or policy.
            if (Status == 403 && why.Count == 0) why.Add("the account may not use this model or request");

            var text = $"Provider {Provider} answered HTTP {Status}";
            if (why.Count > 0) text += ": " + string.Join(", ", why);
            var details = new List<string>();
            if (Code is not null) details.Add($"code {Code}");
            if (RequestId is not null) details.Add($"request {RequestId}");
            if (ResetsAt is { } at)
                details.Add("resets at " + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            return details.Count == 0 ? text + "." : $"{text} ({string.Join("; ", details)}).";
        }
    }

    /// <summary>
    /// The machine codes that may be passed on, from the providers' own error references. Any
    /// other value is dropped: it could be free text.
    /// </summary>
    private static readonly HashSet<string> KnownCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Anthropic
        "invalid_request_error", "authentication_error", "billing_error", "permission_error", "not_found_error",
        "request_too_large", "rate_limit_error", "timeout_error", "api_error", "overloaded_error",
        // OpenAI and compatible
        "insufficient_quota", "rate_limit_exceeded", "invalid_api_key", "model_not_found", "context_length_exceeded",
        "billing_hard_limit_reached", "billing_not_active", "server_error", "tokens", "requests",
        "content_filter", "content_policy_violation", "unsupported_parameter", "invalid_value",
        "unsupported_country_region_territory",
        // Google
        "INVALID_ARGUMENT", "FAILED_PRECONDITION", "PERMISSION_DENIED", "UNAUTHENTICATED", "NOT_FOUND",
        "RESOURCE_EXHAUSTED", "INTERNAL", "UNAVAILABLE", "DEADLINE_EXCEEDED",
    };

    /// <summary>Read a failed response and drop its body.</summary>
    public static async Task<ProviderCallError> ReadAsync(
        HttpResponseMessage response, string provider, CancellationToken ct = default)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Read(provider, (int)response.StatusCode, body, name => Header(response, name), DateTimeOffset.UtcNow);
    }

    /// <summary>Read an error body. <paramref name="header"/> gives a response header or null.</summary>
    public static ProviderCallError Read(
        string provider, int status, string? body, Func<string, string?>? header = null, DateTimeOffset? now = null)
    {
        var text = body is { Length: > MaxTextRead } ? body[..MaxTextRead] : body ?? string.Empty;
        // For a 400 or 403 only the strong rule counts (credits, a plan window): there, "quota"
        // or "limit reached" can name a schema field or a context limit.
        var limit = status is 429 or 400 or 402 or 403
            ? ProviderLimit.Classify(text, strongOnly: status is 400 or 403)
            : ProviderLimitKind.None;
        var refusal = AccountRefusal.Classify(text);
        var (code, retryDelay) = ReadJson(body);
        var at = now ?? DateTimeOffset.UtcNow;

        return new ProviderCallError
        {
            Provider = provider,
            Status = status,
            Code = code,
            RequestId = RequestIdOf(header),
            Limit = limit,
            Refusal = refusal,
            KeyRefused = refusal == AccountRefusalKind.None
                && limit != ProviderLimitKind.UsedUp
                // The prefix keeps a body that starts with one of Tamma's own codes the provider's.
                && ProviderWire.RefusesAccount("Provider error: " + text, status),
            ResetsAt = HeaderReset(header, at)
                ?? After(at, retryDelay)
                ?? After(at, ProviderLimit.RetryWait(text)?.TotalSeconds),
        };
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static readonly Regex IdShape = new(
        @"\A[A-Za-z0-9_-]{1,100}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static string? RequestIdOf(Func<string, string?>? header)
    {
        var id = header?.Invoke("request-id") ?? header?.Invoke("x-request-id");
        return id is not null && IdShape.IsMatch(id) ? id : null;
    }

    private static DateTimeOffset? HeaderReset(Func<string, string?>? header, DateTimeOffset now)
    {
        var value = header?.Invoke("retry-after");
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return After(now, seconds);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            && date > now ? date : null;
    }

    /// <summary>A wait of up to a year; anything else is not a wait.</summary>
    private static DateTimeOffset? After(DateTimeOffset now, double? seconds) =>
        seconds is > 0 and <= 366 * 86400d ? now.AddSeconds(seconds.Value) : null;

    /// <summary>The known machine code and Google's <c>retryDelay</c> of a JSON error body:
    /// <c>{"error":{...}}</c>, the same in an array (Gemini), or the fields at the root.</summary>
    private static (string? Code, double? RetryDelaySeconds) ReadJson(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return default;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
            if (root.ValueKind != JsonValueKind.Object) return default;
            var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : root;

            string? code = null;
            foreach (var name in new[] { "code", "type", "status" })
                code ??= Text(error, name) is { } value && KnownCodes.TryGetValue(value, out var known) ? known : null;

            double? delay = null;
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var detail in details.EnumerateArray())
                    if (Text(detail, "retryDelay") is { } wait && wait.EndsWith('s')
                        && double.TryParse(wait[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                        delay ??= seconds;
            return (code, delay);
        }
        catch (JsonException)
        {
            return default; // not JSON (a proxy's page, a stream): the status and text rules still apply
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Reads a provider's successful reply without letting its text out in an exception.</summary>
public static class ProviderReply
{
    /// <summary>
    /// The reply as JSON. A reply that is not JSON throws an <see cref="InvalidDataException"/>
    /// with the status only: the JSON reader's own exception quotes the text it stopped at, so it
    /// is neither passed on nor kept as the inner exception.
    /// </summary>
    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement? json = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            json = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Thrown below, outside the catch, without this exception.
        }
        return json ?? throw new InvalidDataException(
            $"The provider answered HTTP {(int)response.StatusCode} with a reply that is not JSON.");
    }
}
