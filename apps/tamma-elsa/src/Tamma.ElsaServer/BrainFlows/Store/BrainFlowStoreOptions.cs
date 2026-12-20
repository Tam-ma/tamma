using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>
/// Where this cell gets its Brain flows, from the <c>BrainFlows</c> config section or the env vars
/// below (an env var wins):
/// <list type="table">
///   <item><term><c>TAMMA_BRAIN_FLOWS_SOURCE</c></term><description><c>embedded</c> (default: the files in the image) | <c>store</c> (the signed R2 store).</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_CHANNEL</c></term><description>The folder in the bucket: <c>production</c> (default) | <c>staging</c>.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_S3_ENDPOINT</c></term><description>The S3 API endpoint. Needed for <c>store</c>.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_S3_BUCKET</c></term><description>Default <c>tamma-flows-brain</c>.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_S3_ACCESS_KEY_ID</c>, <c>TAMMA_BRAIN_FLOWS_S3_SECRET_ACCESS_KEY</c></term><description>A read-only credential for that bucket. Needed for <c>store</c>.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_REFRESH_MINUTES</c></term><description>Minutes between index checks (default 5, 1–1440).</description></item>
/// </list>
/// The public keys are built in, never configured. When <c>store</c> is chosen but the endpoint or the
/// credential is missing, the cell runs on its last good flows, or on the embedded files when it has none.
/// </summary>
public sealed class BrainFlowStoreOptions
{
    public const string SectionName = "BrainFlows";
    public const string DefaultBucket = "tamma-flows-brain";
    public const string DefaultChannel = "production";
    public const int DefaultRefreshMinutes = 5;

    /// <summary>The flow store's public keys, current and next (<c>keys.json</c> in the flows repo), by key id.</summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltInKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["flows-2026-12-a"] = "TQg9y1XYHoBiKWKuxum9g3ovFEMS80cTDcwdbcf9MSs",
        ["flows-2026-12-b"] = "7-QwBtdhQY_d6PTLmHY9NhNA62BAFLf7vkT6wJKbD7U",
    };

    /// <summary>True when flows come from the store, false when they are the embedded files.</summary>
    public bool UseStore { get; init; }
    public string Channel { get; init; } = DefaultChannel;
    public Uri? Endpoint { get; init; }
    public string Bucket { get; init; } = DefaultBucket;
    public string AccessKeyId { get; init; } = string.Empty;
    /// <summary>Never logged; never serialized.</summary>
    public string SecretAccessKey { get; init; } = string.Empty;
    public TimeSpan Refresh { get; init; } = TimeSpan.FromMinutes(DefaultRefreshMinutes);
    /// <summary>Set in code only (tests use a key made at run time).</summary>
    public IReadOnlyDictionary<string, string> PublicKeys { get; init; } = BuiltInKeys;
    /// <summary>The settings <c>store</c> needs that are not set, by env var name; with any, the store is never read.</summary>
    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();

    /// <summary>Hides the credential from accidental logging.</summary>
    public override string ToString() => $"BrainFlowStoreOptions(UseStore={UseStore}, Channel={Channel}, Bucket={Bucket})";

    /// <summary>Throws <see cref="InvalidOperationException"/> naming a setting whose value is not valid.</summary>
    public static BrainFlowStoreOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        string? Pick(string env, string key)
        {
            var v = configuration[env];
            if (string.IsNullOrWhiteSpace(v)) v = section[key];
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        var missing = new List<string>();
        string? Need(string env, string key)
        {
            var v = Pick(env, key);
            if (v is null) missing.Add(env);
            return v;
        }

        var source = Pick("TAMMA_BRAIN_FLOWS_SOURCE", "Source")?.ToLowerInvariant() ?? "embedded";
        if (source == "embedded") return new BrainFlowStoreOptions();
        if (source != "store")
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_SOURCE must be 'embedded' or 'store'.");

        var channel = Pick("TAMMA_BRAIN_FLOWS_CHANNEL", "Channel")?.ToLowerInvariant() ?? DefaultChannel;
        if (channel is not ("production" or "staging"))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_CHANNEL must be 'production' or 'staging'.");
        Uri? endpoint = null;
        if (Need("TAMMA_BRAIN_FLOWS_S3_ENDPOINT", "S3Endpoint") is { } url
            && (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)
                || !(endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback))))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_S3_ENDPOINT must be an https URL.");
        var minutes = DefaultRefreshMinutes;
        if (Pick("TAMMA_BRAIN_FLOWS_REFRESH_MINUTES", "RefreshMinutes") is { } raw
            && (!int.TryParse(raw, out minutes) || minutes is < 1 or > 1440))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_REFRESH_MINUTES must be an integer in [1, 1440].");

        return new BrainFlowStoreOptions
        {
            UseStore = true,
            Channel = channel,
            Endpoint = endpoint,
            Bucket = Pick("TAMMA_BRAIN_FLOWS_S3_BUCKET", "S3Bucket") ?? DefaultBucket,
            AccessKeyId = Need("TAMMA_BRAIN_FLOWS_S3_ACCESS_KEY_ID", "S3AccessKeyId") ?? string.Empty,
            SecretAccessKey = Need("TAMMA_BRAIN_FLOWS_S3_SECRET_ACCESS_KEY", "S3SecretAccessKey") ?? string.Empty,
            Refresh = TimeSpan.FromMinutes(minutes),
            Missing = missing,
        };
    }
}
