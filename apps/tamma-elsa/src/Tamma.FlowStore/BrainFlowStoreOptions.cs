using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Tamma.FlowStore;

/// <summary>
/// The signed store a Brain cell gets its flows from, and <c>Tamma.Api</c> its prompts, set in the <c>BrainFlows</c> config section or the env vars
/// below (an env var wins):
/// <list type="table">
///   <item><term><c>TAMMA_BRAIN_FLOWS_CHANNEL</c></term><description>The store's folder: <c>production</c> (default) | <c>staging</c>.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_RELAY_URL</c></term><description>The gateway's read-only relay of the store. Needed.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_RELAY_KEY_ID</c>, <c>TAMMA_BRAIN_FLOWS_RELAY_KEY</c></term><description>The key that signs requests to the relay (32 bytes, base64url) and its id. Needed.</description></item>
///   <item><term><c>TAMMA_BRAIN_FLOWS_REFRESH_MINUTES</c></term><description>Minutes between index checks (default 5, 1–1440).</description></item>
/// </list>
/// The public keys are built in, never configured: a test build has one of its own (<see cref="TestStoreKey"/>). When the relay's address or key is missing, the
/// cell runs on its last good flows. With none, it starts, is not ready, and refuses every run.
/// </summary>
public sealed class BrainFlowStoreOptions
{
    public const string SectionName = "BrainFlows";
    public const string DefaultChannel = "production";
    public const int DefaultRefreshMinutes = 5;

    /// <summary>The flow store's public keys, current and next (<c>keys.json</c> in the flows repo), by key id.</summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltInKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["flows-2026-12-a"] = "TQg9y1XYHoBiKWKuxum9g3ovFEMS80cTDcwdbcf9MSs",
        ["flows-2026-12-b"] = "7-QwBtdhQY_d6PTLmHY9NhNA62BAFLf7vkT6wJKbD7U",
    };

    /// <summary>The key id a test build expects in the index.</summary>
    public const string TestKeyId = "test-store";

    /// <summary>
    /// The public key a test build was compiled with (the <c>BrainFlowsTestStoreKey</c> build property), else null.
    /// Such a build trusts this key instead of <see cref="BuiltInKeys"/>, and its relay may be plain http.
    /// </summary>
    public static readonly string? TestStoreKey = typeof(BrainFlowStoreOptions).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BrainFlowsTestStoreKey")?.Value;

    public string Channel { get; init; } = DefaultChannel;
    public Uri? RelayUrl { get; init; }
    public string RelayKeyId { get; init; } = string.Empty;
    /// <summary>Never logged; never serialized.</summary>
    public byte[] RelayKey { get; init; } = Array.Empty<byte>();
    public TimeSpan Refresh { get; init; } = TimeSpan.FromMinutes(DefaultRefreshMinutes);
    /// <summary>Set in code only (tests use a key made at run time).</summary>
    public IReadOnlyDictionary<string, string> PublicKeys { get; init; } = BuiltInKeys;
    /// <summary>The needed settings that are not set, by env var name; with any, the store is never read.</summary>
    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();

    /// <summary>Hides the key from accidental logging.</summary>
    public override string ToString() => $"BrainFlowStoreOptions(Channel={Channel}, RelayKeyId={RelayKeyId})";

    /// <summary>Throws <see cref="InvalidOperationException"/> naming a setting whose value is not valid.</summary>
    public static BrainFlowStoreOptions FromConfiguration(IConfiguration configuration) => FromConfiguration(configuration, TestStoreKey);

    internal static BrainFlowStoreOptions FromConfiguration(IConfiguration configuration, string? testStoreKey)
    {
        if (testStoreKey is not null && StoreText.DecodeBase64Url(testStoreKey) is not { Length: 32 })
            throw new InvalidOperationException("This test build's store key is not 32 bytes in base64url.");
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

        var channel = Pick("TAMMA_BRAIN_FLOWS_CHANNEL", "Channel")?.ToLowerInvariant() ?? DefaultChannel;
        if (channel is not ("production" or "staging"))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_CHANNEL must be 'production' or 'staging'.");
        Uri? relay = null;
        if (Need("TAMMA_BRAIN_FLOWS_RELAY_URL", "RelayUrl") is { } url
            && (!Uri.TryCreate(url, UriKind.Absolute, out relay) || relay.Query.Length > 0 || relay.Fragment.Length > 0 || relay.UserInfo.Length > 0
                || !(relay.Scheme == Uri.UriSchemeHttps || (relay.Scheme == Uri.UriSchemeHttp && (relay.IsLoopback || testStoreKey is not null)))))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_RELAY_URL must be an https URL without a query.");
        var keyId = Need("TAMMA_BRAIN_FLOWS_RELAY_KEY_ID", "RelayKeyId");
        if (keyId is not null && !Regex.IsMatch(keyId, @"\A[a-z0-9-]{1,32}\z"))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_RELAY_KEY_ID must be 1 to 32 lowercase letters, digits or '-'.");
        byte[]? key = null;
        if (Need("TAMMA_BRAIN_FLOWS_RELAY_KEY", "RelayKey") is { } secret
            && (key = StoreText.DecodeBase64Url(secret)) is not { Length: 32 })
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_RELAY_KEY must be 32 bytes in base64url.");
        var minutes = DefaultRefreshMinutes;
        if (Pick("TAMMA_BRAIN_FLOWS_REFRESH_MINUTES", "RefreshMinutes") is { } raw
            && (!int.TryParse(raw, out minutes) || minutes is < 1 or > 1440))
            throw new InvalidOperationException("TAMMA_BRAIN_FLOWS_REFRESH_MINUTES must be an integer in [1, 1440].");

        return new BrainFlowStoreOptions
        {
            Channel = channel,
            RelayUrl = relay,
            RelayKeyId = keyId ?? string.Empty,
            RelayKey = key ?? Array.Empty<byte>(),
            Refresh = TimeSpan.FromMinutes(minutes),
            Missing = missing,
            PublicKeys = testStoreKey is null ? BuiltInKeys : new Dictionary<string, string>(StringComparer.Ordinal) { [TestKeyId] = testStoreKey },
        };
    }
}
