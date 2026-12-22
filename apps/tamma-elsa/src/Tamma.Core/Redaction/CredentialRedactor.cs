using System.Text.RegularExpressions;

namespace Tamma.Core.Redaction;

/// <summary>
/// Wave C.4 — scrubs common credential patterns from error strings
/// before they land in the DCB event store. Complements
/// <c>Tamma.Core.Logging.LogSanitizer</c> (which only guards against
/// log-injection CRLF/tab control characters) with a proper
/// secret-stripping pass for Bearer tokens, API keys, Basic-auth in URLs,
/// and Postgres-style connection strings.
///
/// <para>The emitted event's <c>data.lastError</c> / <c>data.finalError</c>
/// field goes through here before being serialised. A lost stack trace
/// is strictly preferable to a leaked production credential.</para>
///
/// <para>Non-goals: full DLP. We cover the credential patterns commonly
/// surfaced by <see cref="System.Net.Http.HttpRequestException"/> and
/// <c>Npgsql.NpgsqlException</c> message text. Tenant-configurable
/// redaction rules (Story 28-X sanitisation pipeline) remain
/// orthogonal.</para>
/// </summary>
public static class CredentialRedactor
{
    /// <summary>Cap on emitted string length. Keeps JSON payloads tidy.</summary>
    public const int MaxLength = 1024;

    /// <summary>Placeholder token replacing matched credentials.</summary>
    public const string Placeholder = "[REDACTED]";

    // Bearer / bearer <value> — GitHub App tokens, OAuth access tokens,
    // API-key header bodies. The value is any 8+ char blob of non-space
    // non-quote characters.
    private static readonly Regex BearerToken = new(
        @"(?<prefix>[Bb]earer\s+)(?<value>[A-Za-z0-9\-_\.=+/~]{8,})",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    // key=value / KEY=VALUE assignments where the key looks credential-ish.
    // Covers api_key, apikey, password, pwd, secret, token,
    // x-api-key, authorization. Accepts quoted + unquoted values AND
    // accepts quoted keys (JSON form like "password":"…").
    private static readonly Regex KeyValuePairAssignment = new(
        @"(?<key>[""']?(?i:api[_-]?key|apikey|password|passwd|pwd|secret|token|x[_-]?api[_-]?key)[""']?\s*[=:]\s*)" +
        // Not a value that is redacted already, so checking a text twice does not change it.
        @"(?<q>[""']?)(?!\[REDACTED\])(?<value>[^""'\s,;)\]}]+)\k<q>",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    // The end of a field name, without separators and in lower case. "tokens" is a count, not a credential.
    private static readonly Regex CredentialName = new(
        @"(?:(?:apikey|password|passwd|pwd|passphrase|secret|connectionstring|privatekey|secretkey|accesskey|signingkey|encryptionkey|authorization|credential)s?|token)(?:value|hash)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Whether a field's name says its value is a credential: <c>apiKey</c>, <c>x-api-key</c>,
    /// <c>DB_PASSWORD</c>. A plain word as its value matches no pattern above, so the name decides.
    /// </summary>
    public static bool NamesCredential(string? name) =>
        name is not null && CredentialName.IsMatch(new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant());

    // Tamma + provider API-key prefix tokens — these ship with a recognisable
    // prefix so we can redact them even when the surrounding key name doesn't
    // match the credential heuristic. Covers Tamma/Stripe (tamma_sk_ / sk_live_ /
    // sk_test_), Anthropic (sk-ant-), OpenAI project keys (sk-proj-), GitHub
    // (ghp_ / gho_ / ghu_ / ghs_ / ghr_ / github_pat_), Slack (xoxb- / xoxp-) and AWS access keys (AKIA).
    private static readonly Regex TammaSecretPrefix = new(
        @"\b(?:tamma_sk_|sk_live_|sk_test_|sk-ant-|sk-proj-|ghp_|gho_|ghu_|ghs_|ghr_|github_pat_|xoxb-|xoxp-|AKIA)[A-Za-z0-9_\-]{6,}",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    // Basic-auth userinfo inside URL: scheme://user:pass@host
    private static readonly Regex UrlBasicAuth = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+\-\.]*://)(?<userinfo>[^/\s@]+:[^/\s@]+)@",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    // Control characters (CR/LF/TAB) — log-injection vector. Replace
    // with single-char escapes so the payload stays single-line.
    private static readonly Regex ControlChars = new(
        @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Redact credential-shaped substrings and return a JSON-safe,
    /// length-bounded string using <see cref="MaxLength"/>. Null/empty inputs
    /// return the empty string.
    /// </summary>
    public static string Clean(string? value) => Clean(value, MaxLength);

    /// <summary>What <see cref="RedactKeepLines"/> returns when it cannot finish checking the text.</summary>
    public const string Withheld = "[withheld: this text could not be checked for credentials]";

    /// <summary>
    /// Redacts the same credential shapes as <see cref="Clean(string?, int)"/> but keeps the
    /// text's lines and does not cut it: for multi-line text that people read, such as an agent
    /// run's log tail. Null stays null. A regex timeout withholds the whole text (fail closed).
    /// </summary>
    public static string? RedactKeepLines(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        try
        {
            var s = UrlBasicAuth.Replace(value, m => $"{m.Groups["scheme"].Value}{Placeholder}@");
            s = BearerToken.Replace(s, m => $"{m.Groups["prefix"].Value}{Placeholder}");
            s = KeyValuePairAssignment.Replace(s, m =>
            {
                var q = m.Groups["q"].Value;
                return $"{m.Groups["key"].Value}{q}{Placeholder}{q}";
            });
            return TammaSecretPrefix.Replace(s, Placeholder);
        }
        catch (RegexMatchTimeoutException)
        {
            return Withheld;
        }
    }

    /// <summary>
    /// <see cref="RedactKeepLines"/> on every string value of a JSON document; keys, numbers
    /// and the shape stay as they are. Null stays null; anything that cannot be walked (not
    /// JSON, duplicate keys, too deep) is withheld whole (fail closed).
    /// </summary>
    public static string? RedactJsonStrings(string? json)
    {
        if (string.IsNullOrEmpty(json)) return json;
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (root is null) return json;
            return RedactNode(root)?.ToJsonString(KeepCharacters) ?? "null";
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return System.Text.Json.JsonSerializer.Serialize(Withheld);
        }
    }

    // Keeps quotes, '<', '&' and non-ASCII as they were written, so the text does not grow.
    private static readonly System.Text.Json.JsonSerializerOptions KeepCharacters = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static System.Text.Json.Nodes.JsonNode? RedactNode(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                    obj[key] = RedactNode(obj[key]?.DeepClone());
                return obj;
            case System.Text.Json.Nodes.JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                    arr[i] = RedactNode(arr[i]?.DeepClone());
                return arr;
            case System.Text.Json.Nodes.JsonValue value when value.TryGetValue<string>(out var s):
                return System.Text.Json.Nodes.JsonValue.Create(RedactKeepLines(s));
            default:
                return node;
        }
    }

    /// <summary>
    /// True when the text holds a credential-shaped substring: a bearer token, a known
    /// provider key prefix, or user:password in a URL. Used by the debug flows' leak
    /// check (<c>Tamma.Core.Debugging.RedactionCheck</c>). A regex timeout counts as a hit.
    /// </summary>
    public static bool ContainsCredential(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        try
        {
            return BearerToken.IsMatch(value) || TammaSecretPrefix.IsMatch(value) || UrlBasicAuth.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>
    /// Redact credential-shaped substrings and return a JSON-safe string
    /// bounded to <paramref name="maxLength"/> characters (Story 39-19 D3 —
    /// allows longer chat transcripts while keeping the single-arg overload's
    /// 1024-char error-string budget byte-identical).
    /// </summary>
    public static string Clean(string? value, int maxLength)
    {
        if (maxLength < 0)
            throw new ArgumentOutOfRangeException(nameof(maxLength), "maxLength must be non-negative.");

        if (string.IsNullOrEmpty(value)) return string.Empty;

        var s = value;

        // Order matters: URL userinfo first (before KV-assignment patterns
        // could eat the :pass@ fragment), then Bearer, then generic KV.
        s = UrlBasicAuth.Replace(s, m => $"{m.Groups["scheme"].Value}{Placeholder}@");
        s = BearerToken.Replace(s, m => $"{m.Groups["prefix"].Value}{Placeholder}");
        s = KeyValuePairAssignment.Replace(s, m =>
        {
            var q = m.Groups["q"].Value;
            return $"{m.Groups["key"].Value}{q}{Placeholder}{q}";
        });
        // Last pass: redact any known-shape secret prefix the KV pattern
        // missed (e.g. when the token appears bare in a message body).
        s = TammaSecretPrefix.Replace(s, Placeholder);

        // Strip control chars last so we don't break regex anchors above.
        s = ControlChars.Replace(s, " ");

        // Collapse CR/LF explicitly — they survive the control-char regex
        // as \r(\x0D)/\n(\x0A) are the exact values we want removed from
        // JSON-embedded strings.
        s = s.Replace("\r", " ").Replace("\n", " ");

        if (s.Length > maxLength)
        {
            s = s[..maxLength];
        }

        return s;
    }
}
