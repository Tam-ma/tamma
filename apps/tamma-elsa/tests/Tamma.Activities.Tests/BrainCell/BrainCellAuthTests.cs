using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Wave 15A — the four cell rules of tamma-brain's CELL-ARCHITECTURE.md, exercised on the
/// pure verifier, on the real <see cref="BrainCellAuthFilter"/> + handler pipeline, and on
/// the fail-closed configuration.
/// </summary>
[TestFixture]
public class BrainCellAuthTests
{
    private const long Now = 1_700_000_000_000;
    private const string CellId = "desktop-cell-1";
    private const string Tenant = "tenant-a";
    private const string StartPath = "/internal/brain/v1/workflows/start";

    /// <summary>Key bytes 0..31 — the vector below was produced by tamma-brain's Rust HMAC.</summary>
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    private static BrainCellOptions Options(CellPool pool = CellPool.Desktop) => new()
    {
        Enabled = true,
        Pool = pool,
        CellId = CellId,
        Key = Key,
        MaxSkewSeconds = 30,
    };

    private static BrainCellRequestVerifier Verifier(long nowMs = Now)
        => new(Options(), new FixedClock(nowMs));

    // ── signing vector ──────────────────────────────────────────────────

    [Test]
    public void SigningString_IsTheExactCanonicalFormat()
    {
        var body = "{\"a\":1}"u8.ToArray();
        var text = Encoding.UTF8.GetString(BrainCellSignature.SigningString(
            "POST", StartPath, 1_700_000_000_000, CellPool.Desktop, CellId, Tenant, body));

        text.Should().Be(
            "tamma-brain-cell:v1\n" +
            "POST\n" +
            "/internal/brain/v1/workflows/start\n" +
            "1700000000000\n" +
            "desktop\n" +
            "desktop-cell-1\n" +
            "tenant-a\n" +
            "015abd7f5cc57a2dd94b7590f04ad8084273905ee33ec5cebeae62276a97f862\n");
    }

    [Test]
    public void Signature_MatchesTheRustGatewayVector()
    {
        // Produced by the tamma-brain crates (hmac 0.12 / sha2 0.10, same parts as
        // CellServiceKey::mac_for) — see BrainCell/Fixtures/rust/GENERATOR.rs.txt.
        BrainCellSignature.Sign(Key, "POST", StartPath, 1_700_000_000_000, CellPool.Desktop, CellId, Tenant,
                "{\"a\":1}"u8)
            .Should().Be("1475bc40df5b3adbb11e673a0c038e40b05e6544220218beb5d53cfc0ae12efc");
    }

    // ── verifier rules ──────────────────────────────────────────────────

    [Test]
    public void ValidRequest_IsAccepted()
        => Verify(SignedHeaders()).Should().Be(BrainCellAuthResult.Accepted);

    [Test]
    public void WrongPool_Is403_BeforeAnySignatureWork()
        => Verify(SignedHeaders() with { Pool = "saas" }).StatusCode.Should().Be(403);

    [Test]
    public void WrongCellId_Is403()
        => Verify(SignedHeaders() with { CellId = "desktop-cell-2" }).StatusCode.Should().Be(403);

    [Test]
    public void MissingPoolHeader_Is403()
        => Verify(SignedHeaders() with { Pool = null }).StatusCode.Should().Be(403);

    [TestCase(-30_001)]
    [TestCase(30_001)]
    public void TimestampOutsideTheSkewWindow_Is401(long offsetMs)
    {
        var ts = Now + offsetMs;
        var h = SignedHeaders(ts: ts);
        Verify(h).Should().Be(new BrainCellAuthResult(401, "stale_timestamp"));
    }

    [TestCase(-30_000)]
    [TestCase(30_000)]
    public void TimestampAtTheSkewEdge_IsAccepted(long offsetMs)
        => Verify(SignedHeaders(ts: Now + offsetMs)).Ok.Should().BeTrue();

    [TestCase("")]
    [TestCase("-5")]
    [TestCase("12x")]
    [TestCase(null)]
    public void MalformedTimestamp_Is401(string? ts)
        => Verify(SignedHeaders() with { Ts = ts }).Should().Be(new BrainCellAuthResult(401, "bad_timestamp"));

    [Test]
    public void BadSignature_Is401()
    {
        var h = SignedHeaders();
        var flipped = (h.Sig![0] == 'a' ? 'b' : 'a') + h.Sig[1..];
        Verify(h with { Sig = flipped }).Should().Be(new BrainCellAuthResult(401, "bad_signature"));
    }

    [TestCase("zz")]
    [TestCase("")]
    [TestCase(null)]
    public void MalformedSignature_Is401(string? sig)
        => Verify(SignedHeaders() with { Sig = sig }).StatusCode.Should().Be(401);

    [Test]
    public void UppercaseHexSignature_IsAccepted_LikeRustHexDecode()
        => Verify(SignedHeaders() with { Sig = SignedHeaders().Sig!.ToUpperInvariant() }).Ok.Should().BeTrue();

    [Test]
    public void SignatureBindsEveryField()
    {
        var h = SignedHeaders();
        Verify(h with { Tenant = "tenant-b" }).StatusCode.Should().Be(401, "tenant is signed");
        Verify(h, path: "/internal/brain/v1/orc/decide").StatusCode.Should().Be(401, "path is signed");
        Verify(h, method: "PUT").StatusCode.Should().Be(401, "method is signed");
        Verify(h, body: "{}"u8.ToArray()).StatusCode.Should().Be(401, "body hash is signed");
        var otherPoolKey = Options();
        otherPoolKey.Key = Enumerable.Repeat((byte)7, 32).ToArray();
        new BrainCellRequestVerifier(otherPoolKey, new FixedClock(Now))
            .Verify("POST", StartPath, h.Pool, h.CellId, h.Ts, h.Tenant, h.Sig, Body)
            .StatusCode.Should().Be(401, "another pool's key must not verify");
    }

    // ── rule 3: body caller vs headers ──────────────────────────────────

    [Test]
    public void CallerTenantMismatch_Is400()
        => BrainCellCallerCheck.Check(Caller("tenant-b"), Tenant, CellPool.Desktop)
            .Should().Be(new BrainCellAuthResult(400, "caller_tenant_mismatch"));

    [Test]
    public void CallerPoolMismatch_Is400()
        => BrainCellCallerCheck.Check(Caller(Tenant, CellPool.Saas), Tenant, CellPool.Desktop)
            .Should().Be(new BrainCellAuthResult(400, "caller_pool_mismatch"));

    [Test]
    public void MatchingCaller_IsAccepted()
        => BrainCellCallerCheck.Check(Caller(Tenant), Tenant, CellPool.Desktop).Ok.Should().BeTrue();

    // ── the real filter + handler pipeline ──────────────────────────────

    [Test]
    public async Task Pipeline_SignedValidRequest_ReachesTheBridge()
    {
        var bridge = new RecordingBridge();
        var (status, _) = await RunPipelineAsync(StartBody(Tenant, "desktop"), SignedHeaders(StartBody(Tenant, "desktop")), bridge);
        status.Should().Be(200);
        bridge.Starts.Should().ContainSingle().Which.Caller.TenantId.Should().Be(Tenant);
    }

    [Test]
    public async Task Pipeline_RejectsEachRule_WithoutReachingTheBridge()
    {
        var body = StartBody(Tenant, "desktop");
        var bridge = new RecordingBridge();

        (await RunPipelineAsync(body, SignedHeaders(body) with { Pool = "saas" }, bridge)).Status.Should().Be(403);
        (await RunPipelineAsync(body, SignedHeaders(body) with { CellId = "x" }, bridge)).Status.Should().Be(403);
        (await RunPipelineAsync(body, SignedHeaders(body, ts: Now - 60_000), bridge)).Status.Should().Be(401);
        (await RunPipelineAsync(body, SignedHeaders(body) with { Sig = new string('0', 64) }, bridge)).Status.Should().Be(401);

        var wrongTenant = StartBody("tenant-b", "desktop");
        (await RunPipelineAsync(wrongTenant, SignedHeaders(wrongTenant), bridge)).Status.Should().Be(400);
        var wrongPool = StartBody(Tenant, "saas");
        (await RunPipelineAsync(wrongPool, SignedHeaders(wrongPool), bridge)).Status.Should().Be(400);
        var garbage = "{\"run_id\":1}"u8.ToArray();
        (await RunPipelineAsync(garbage, SignedHeaders(garbage), bridge)).Status.Should().Be(400);

        bridge.Starts.Should().BeEmpty();
    }

    [Test]
    public async Task Pipeline_OversizedBody_Is413()
    {
        var body = new byte[BrainCellWire.MaxBodyBytes + 1];
        Array.Fill(body, (byte)' ');
        (await RunPipelineAsync(body, SignedHeaders(body), new RecordingBridge())).Status.Should().Be(413);
    }

    // ── fail-closed configuration ───────────────────────────────────────

    [Test]
    public void Config_WithoutKey_IsDisabled_SoTheServerBootsAsBefore()
        => BrainCellOptions.FromConfiguration(Config()).Enabled.Should().BeFalse();

    [Test]
    public void Config_WithValidEnv_IsEnabled()
    {
        var o = BrainCellOptions.FromConfiguration(Config(
            ("CELL_POOL", "saas"), ("CELL_ID", "saas-cell-1"), ("TAMMA_BRAIN_CELL_KEY", Base64Url(Key)),
            ("TAMMA_BRAIN_PACK_VERSION", "tamma-elsa@7.0.0")));
        o.Enabled.Should().BeTrue();
        o.Pool.Should().Be(CellPool.Saas);
        o.CellId.Should().Be("saas-cell-1");
        o.Key.Should().Equal(Key);
        o.MaxSkewSeconds.Should().Be(30);
        o.PackVersion.Should().Be("tamma-elsa@7.0.0");
        o.ToString().Should().NotContain(Base64Url(Key));
    }

    [Test]
    public void LegacyCellEnvironment_UsesThePoolKeyAndConvertsMilliseconds()
    {
        var options = BrainCellOptions.FromConfiguration(Config(
            ("CELL_POOL", "desktop"), ("CELL_ID", "c1"), ("BRAIN_SERVICE_KEY", Base64Url(Key)),
            ("BRAIN_SIG_MAX_SKEW_MS", "45000")));
        options.Key.Should().Equal(Key);
        options.MaxSkewSeconds.Should().Be(45);
    }

    [TestCase(null)]
    [TestCase("false")]
    public void ConfiguredPool_CannotFallBackToStandalone(string? enabled)
    {
        var act = () => BrainCellOptions.FromConfiguration(Config(
            ("CELL_POOL", "desktop"), ("CELL_ID", "c1"), ("TAMMA_BRAIN_CELL_ENABLED", enabled ?? "")));
        act.Should().Throw<InvalidOperationException>();
    }

    [TestCase("bogus", "cell-1", true, TestName = "Config_EnabledWithBadPool_Throws")]
    [TestCase("desktop", "", true, TestName = "Config_EnabledWithoutCellId_Throws")]
    [TestCase("desktop", "cell 1", true, TestName = "Config_EnabledWithInvalidCellId_Throws")]
    [TestCase("desktop", "cell-1", false, TestName = "Config_EnabledWithShortKey_Throws")]
    public void Config_EnabledButInvalid_FailsClosed(string pool, string cellId, bool goodKey)
    {
        var key = goodKey ? Base64Url(Key) : Base64Url(new byte[16]);
        var act = () => BrainCellOptions.FromConfiguration(Config(
            ("CELL_POOL", pool), ("CELL_ID", cellId), ("TAMMA_BRAIN_CELL_KEY", key)));
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain(key);
    }

    [Test]
    public void Config_ExplicitlyEnabledWithoutKey_FailsClosed()
    {
        var act = () => BrainCellOptions.FromConfiguration(Config(
            ("TAMMA_BRAIN_CELL_ENABLED", "true"), ("CELL_POOL", "desktop"), ("CELL_ID", "c1")));
        act.Should().Throw<InvalidOperationException>();
    }

    [Test]
    public void Config_ExplicitlyDisabledWithKey_StaysOff()
        => BrainCellOptions.FromConfiguration(Config(("TAMMA_BRAIN_CELL_ENABLED", "false"),
            ("TAMMA_BRAIN_CELL_KEY", Base64Url(Key)))).Enabled.Should().BeFalse();

    // ── helpers ─────────────────────────────────────────────────────────

    private static readonly byte[] Body = "{\"a\":1}"u8.ToArray();

    private sealed record Headers(string? Pool, string? CellId, string? Ts, string? Tenant, string? Sig);

    private static Headers SignedHeaders(byte[]? body = null, long ts = Now, string method = "POST", string path = StartPath)
        => new("desktop", CellId, ts.ToString(System.Globalization.CultureInfo.InvariantCulture), Tenant,
            BrainCellSignature.Sign(Key, method, path, (ulong)ts, CellPool.Desktop, CellId, Tenant, body ?? Body));

    private static BrainCellAuthResult Verify(Headers h, string method = "POST", string path = StartPath, byte[]? body = null)
        => Verifier().Verify(method, path, h.Pool, h.CellId, h.Ts, h.Tenant, h.Sig, body ?? Body);

    private static InternalCaller Caller(string tenant, CellPool pool = CellPool.Desktop)
        => new() { TenantId = tenant, SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = pool };

    private static byte[] StartBody(string tenant, string pool) => Encoding.UTF8.GetBytes(
        "{\"run_id\":\"run-1\",\"caller\":{\"tenant_id\":\"" + tenant + "\",\"seat_id\":\"s\",\"seat_tier\":\"pro\",\"pool\":\"" + pool +
        "\"},\"workflow_id\":\"desktop-issue-cycle\",\"issue\":{\"title\":\"x\"}}");

    private static async Task<(int Status, string Body)> RunPipelineAsync(byte[] body, Headers h, RecordingBridge bridge)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = StartPath;
        http.Request.Body = new MemoryStream(body);
        http.Request.ContentLength = body.Length;
        if (h.Pool is not null) http.Request.Headers[BrainCellWire.HeaderPool] = h.Pool;
        if (h.CellId is not null) http.Request.Headers[BrainCellWire.HeaderCellId] = h.CellId;
        if (h.Ts is not null) http.Request.Headers[BrainCellWire.HeaderTs] = h.Ts;
        if (h.Tenant is not null) http.Request.Headers[BrainCellWire.HeaderTenantId] = h.Tenant;
        if (h.Sig is not null) http.Request.Headers[BrainCellWire.HeaderSig] = h.Sig;
        http.Response.Body = new MemoryStream();
        http.RequestServices = new ServiceCollection()
            .AddLogging().BuildServiceProvider();

        var filter = new BrainCellAuthFilter(Verifier(), NullLogger<BrainCellAuthFilter>.Instance);
        var options = Options();
        var result = await filter.InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            async _ => await BrainCellEndpoints.Start(http, bridge, options, CancellationToken.None));

        await ((IResult)result!).ExecuteAsync(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync());
    }

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal sealed class FixedClock(long nowMs) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(nowMs);
    }

    private sealed class RecordingBridge : IBrainCellBridgeService
    {
        public List<InternalCellStartRequest> Starts { get; } = new();

        public Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest request, CancellationToken ct)
        {
            Starts.Add(request);
            return Task.FromResult(BrainCellResult<InternalCellDirectiveResponse>.Success(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = "i", BookmarkToken = "b", WorkflowVersion = "w@1", PackVersion = "p@1",
                Decision = new InternalCellDecision.Complete(),
            }));
        }

        public Task<BrainCellResult<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<RunEventsResponse>> EventsAsync(InternalCellEventsRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<EvaluateResponse>> EvaluateAsync(InternalCellEvaluateRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<OrcDecideResponse>> OrcDecideAsync(InternalCellOrcRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<ActiveRunsResponse>> ActiveAsync(InternalCellActiveRequest r, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<BrainCellResult<InternalCellDirectiveResponse>> CancelAsync(InternalCellCancelRequest r, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
