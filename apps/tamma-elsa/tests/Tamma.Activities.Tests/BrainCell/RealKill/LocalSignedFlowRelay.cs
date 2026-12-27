using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Loopback HTTP relay serving Ed25519-signed flow indexes and definition files to a real
/// <c>Tamma.ElsaServer</c> process configured with <see cref="BrainFlowStoreOptions.TestKeyId"/>.
/// Verifies every request's HMAC-SHA256 signature using <see cref="RelayBrainFlowObjectStore.Sign"/>.
/// </summary>
internal sealed class LocalSignedFlowRelay : IAsyncDisposable
{
    private static readonly byte[] s_signedPrefix = Encoding.ASCII.GetBytes("tamma-flow-index.v1\n");

    private readonly WebApplication _app;
    private readonly Ed25519PrivateKeyParameters _signingKey;
    private readonly string _relayKeyId;
    private readonly byte[] _relayKey;
    private volatile IReadOnlyDictionary<string, byte[]> _objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    private volatile IndexFetchGate? _nextIndexGate;
    private int _verifiedRequests;
    private int _verifiedIndexRequests;
    private bool _disposed;

    public string RelayUrl { get; }
    public string RelayKeyId => _relayKeyId;
    public byte[] RelayKey => _relayKey;
    public string PublicKeyBase64Url { get; }
    public int VerifiedRequests => Volatile.Read(ref _verifiedRequests);
    public int VerifiedIndexRequests => Volatile.Read(ref _verifiedIndexRequests);

    private LocalSignedFlowRelay(
        WebApplication app,
        string relayUrl,
        Ed25519PrivateKeyParameters signingKey,
        string relayKeyId,
        byte[] relayKey)
    {
        _app = app;
        RelayUrl = relayUrl;
        _signingKey = signingKey;
        _relayKeyId = relayKeyId;
        _relayKey = relayKey;
        PublicKeyBase64Url = RealCellServerProcess.EncodeBase64Url(signingKey.GeneratePublicKey().GetEncoded());
    }

    public static async Task<LocalSignedFlowRelay> StartAsync(
        Ed25519PrivateKeyParameters signingKey,
        string relayKeyId = "rk-relay",
        byte[]? relayKey = null)
    {
        relayKey ??= RandomNumberGenerator.GetBytes(32);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        LocalSignedFlowRelay? relay = null;

        app.MapGet("/flow-store/{*key}", async (HttpContext http, string key) =>
        {
            var self = relay!;
            if (!self.VerifyRequest(http.Request))
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            Interlocked.Increment(ref self._verifiedRequests);

            IndexFetchGate? gate = null;
            if (key.EndsWith("/index.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref self._verifiedIndexRequests);
                gate = Interlocked.Exchange(ref self._nextIndexGate, null);
                if (gate is not null)
                {
                    gate.MarkArrived();
                    try
                    {
                        await gate.WaitReleasedAsync(http.RequestAborted).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        gate.MarkAborted();
                        return;
                    }
                }
            }

            if (!self._objects.TryGetValue(key, out var bytes))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                gate?.MarkServed();
                return;
            }

            try
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentType = "application/json";
                http.Response.ContentLength = bytes.Length;
                await http.Response.Body.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
                await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
                gate?.MarkServed();
            }
            catch (OperationCanceledException)
            {
                gate?.MarkAborted();
            }
        });

        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        var relayUrl = $"{address.TrimEnd('/')}/flow-store";
        relay = new LocalSignedFlowRelay(app, relayUrl, signingKey, relayKeyId, relayKey);
        return relay;
    }

    /// <summary>Loads the 32-byte Ed25519 signing seed matching a test-store server build.</summary>
    public static Ed25519PrivateKeyParameters LoadSigningKey(string serverDllPath)
    {
        var raw = Environment.GetEnvironmentVariable(RealCellServerProcess.TestStoreKeySeedEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            var seedFile = Path.Combine(Path.GetDirectoryName(serverDllPath)!, "test-store-seed.txt");
            if (!File.Exists(seedFile))
                throw new FileNotFoundException(
                    $"Could not find test-store signing seed. Set {RealCellServerProcess.TestStoreKeySeedEnvVar} or place test-store-seed.txt alongside {serverDllPath}.",
                    seedFile);
            raw = File.ReadAllText(seedFile).Trim();
        }

        var seed = StoreText.DecodeBase64Url(raw.Trim());
        if (seed is not { Length: 32 })
            throw new InvalidOperationException("Test-store signing seed must decode to 32 bytes (base64url).");
        return new Ed25519PrivateKeyParameters(seed, 0);
    }

    public FlowStoreRelayConfig CreateConfig(string serverDllPath, int refreshMinutes = 1)
        => new(serverDllPath, RelayUrl, _relayKeyId, _relayKey, refreshMinutes);

    /// <summary>Publishes a signed flow list and its flow definition files to the relay.</summary>
    public void PublishList(
        long seq,
        IReadOnlyList<BrainFlowFile> files,
        IReadOnlySet<string>? disabledFlowIds = null,
        string channel = BrainFlowStoreOptions.DefaultChannel)
    {
        var nextObjects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var flowsObj = new JsonObject();

        foreach (var group in files.GroupBy(f => f.FlowId, StringComparer.Ordinal))
        {
            var versionsObj = new JsonObject();
            FlowSemVer? active = null;
            foreach (var file in group.OrderBy(f => f.Version))
            {
                active = file.Version;
                var bytes = Encoding.UTF8.GetBytes(file.Json);
                var sha = StoreText.Sha256Of(bytes);
                var relPath = $"flows/{file.FlowId}/{file.Version}.json";
                nextObjects[$"{channel}/{relPath}"] = bytes;

                var entryObj = new JsonObject
                {
                    ["path"] = relPath,
                    ["sha256"] = sha,
                    ["size"] = bytes.Length,
                    ["requires"] = new JsonObject { ["engine"] = $">={file.RequiresEngine}" },
                };
                if (file.Calls.Count > 0)
                {
                    var callsObj = new JsonObject();
                    foreach (var (cid, cver) in file.Calls)
                        callsObj[cid] = cver.ToString();
                    entryObj["calls"] = callsObj;
                }
                versionsObj[file.Version.ToString()] = entryObj;
            }

            var flowObj = new JsonObject
            {
                ["source"] = "brain",
                ["active"] = active!.Value.ToString(),
                ["versions"] = versionsObj,
            };
            if (disabledFlowIds is not null && disabledFlowIds.Contains(group.Key))
                flowObj["enabled"] = false;
            flowsObj[group.Key] = flowObj;
        }

        var payloadObj = new JsonObject
        {
            ["schema"] = BrainFlowIndex.PayloadSchema,
            ["target"] = BrainFlowIndex.Target,
            ["channel"] = channel,
            ["seq"] = seq,
            ["commit"] = $"flow-list-{seq}",
            ["flows"] = flowsObj,
        };
        var payloadBytes = Encoding.UTF8.GetBytes(payloadObj.ToJsonString());
        var sig = SignPayload(payloadBytes);

        var envelopeObj = new JsonObject
        {
            ["schema"] = BrainFlowIndex.EnvelopeSchema,
            ["payload"] = RealCellServerProcess.EncodeBase64Url(payloadBytes),
            ["signatures"] = new JsonArray(new JsonObject
            {
                ["key_id"] = BrainFlowStoreOptions.TestKeyId,
                ["sig"] = sig,
            }),
        };
        nextObjects[$"{channel}/index.json"] = Encoding.UTF8.GetBytes(envelopeObj.ToJsonString());
        _objects = nextObjects;
    }

    /// <summary>Holds the next <c>index.json</c> request until <see cref="IndexFetchGate.Release"/> is called.</summary>
    public IndexFetchGate HoldNextIndexFetch()
    {
        var gate = new IndexFetchGate();
        var prev = Interlocked.Exchange(ref _nextIndexGate, gate);
        prev?.Release();
        return gate;
    }

    private bool VerifyRequest(HttpRequest request)
    {
        var kid = request.Headers[RelayBrainFlowObjectStore.KeyIdHeader].ToString();
        var ts = request.Headers[RelayBrainFlowObjectStore.TimestampHeader].ToString();
        var sig = request.Headers[RelayBrainFlowObjectStore.SignatureHeader].ToString();
        if (!string.Equals(kid, _relayKeyId, StringComparison.Ordinal) || string.IsNullOrEmpty(ts) || string.IsNullOrEmpty(sig))
            return false;

        var path = request.Path.Value ?? string.Empty;
        var expected = RelayBrainFlowObjectStore.Sign(_relayKey, path, ts, kid);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(sig));
    }

    private string SignPayload(byte[] payload)
    {
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, _signingKey);
        signer.BlockUpdate(s_signedPrefix, 0, s_signedPrefix.Length);
        signer.BlockUpdate(payload, 0, payload.Length);
        return RealCellServerProcess.EncodeBase64Url(signer.GenerateSignature());
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Exchange(ref _nextIndexGate, null)?.Release();
        try { await _app.StopAsync().ConfigureAwait(false); } catch { }
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    internal sealed class IndexFetchGate : IDisposable
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _arrivedAtTicks;
        private long _abortedAtTicks;

        internal void MarkArrived()
        {
            Interlocked.CompareExchange(ref _arrivedAtTicks, DateTimeOffset.UtcNow.UtcTicks, 0);
            _arrived.TrySetResult();
        }

        internal void MarkServed() => _outcome.TrySetResult(true);

        internal void MarkAborted()
        {
            Interlocked.CompareExchange(ref _abortedAtTicks, DateTimeOffset.UtcNow.UtcTicks, 0);
            _outcome.TrySetResult(false);
        }

        public Task WaitForServerFetchAsync(TimeSpan? timeout = null)
            => _arrived.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(30));

        public async Task WaitForAbortedAsync(TimeSpan? timeout = null)
        {
            var served = await _outcome.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (served)
                throw new InvalidOperationException("Expected held index.json request to abort, but it was served.");
        }

        internal Task WaitReleasedAsync(CancellationToken ct)
            => _released.Task.WaitAsync(ct);

        public void Release() => _released.TrySetResult();

        /// <summary>
        /// Releases the held <c>index.json</c> request and verifies it was actually served before the
        /// client's per-object deadline cancelled it (45 s in <see cref="RelayBrainFlowObjectStore"/>).
        /// </summary>
        public async Task ReleaseAndWaitServedAsync(TimeSpan? timeout = null)
        {
            Release();
            var served = await _outcome.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (!served)
            {
                var arrivedTicks = Volatile.Read(ref _arrivedAtTicks);
                var abortedTicks = Volatile.Read(ref _abortedAtTicks);
                var heldFor = arrivedTicks > 0 && abortedTicks >= arrivedTicks
                    ? TimeSpan.FromTicks(abortedTicks - arrivedTicks)
                    : TimeSpan.Zero;
                throw new TimeoutException(
                    $"Held flow-relay index.json request timed out and was aborted by the client after {heldFor.TotalSeconds:F1}s before the response could be served (RelayBrainFlowObjectStore per-object deadline is 45s).");
            }
        }

        public void Dispose() => Release();
    }
}
