using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The gateway → cell service signature (<c>tamma_brain_core::cells::CellServiceKey</c>).
///
/// <code>
/// signing_string =
///   "tamma-brain-cell:v1\n" + METHOD + "\n" + PATH + "\n" + TS + "\n" + POOL + "\n" +
///   CELL_ID + "\n" + TENANT_ID + "\n" + hex(SHA-256(raw body)) + "\n"
/// sig = lowercase hex HMAC-SHA256(K_pool, signing_string)
/// </code>
/// </summary>
public static class BrainCellSignature
{
    public const string Domain = "tamma-brain-cell:v1";

    /// <summary>The exact UTF-8 signing string.</summary>
    public static byte[] SigningString(
        string method, string path, ulong tsMs, CellPool pool, string cellId, string tenantId, ReadOnlySpan<byte> body)
    {
        var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var sb = new StringBuilder(256);
        foreach (var part in new[]
                 {
                     Domain, method, path, tsMs.ToString(CultureInfo.InvariantCulture),
                     pool.ToWire(), cellId, tenantId, bodyHash,
                 })
        {
            sb.Append(part).Append('\n');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static byte[] Mac(
        ReadOnlySpan<byte> key, string method, string path, ulong tsMs, CellPool pool, string cellId,
        string tenantId, ReadOnlySpan<byte> body)
        => HMACSHA256.HashData(key, SigningString(method, path, tsMs, pool, cellId, tenantId, body));

    /// <summary>Lowercase hex signature (what the gateway sends in <c>X-Tamma-Brain-Sig</c>).</summary>
    public static string Sign(
        ReadOnlySpan<byte> key, string method, string path, ulong tsMs, CellPool pool, string cellId,
        string tenantId, ReadOnlySpan<byte> body)
        => Convert.ToHexString(Mac(key, method, path, tsMs, pool, cellId, tenantId, body)).ToLowerInvariant();

    /// <summary>
    /// Constant-time verification of a presented hex signature. Malformed hex, a wrong length
    /// and a wrong MAC all return <c>false</c> through the same path.
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> key, string method, string path, ulong tsMs, CellPool pool, string cellId,
        string tenantId, ReadOnlySpan<byte> body, string? presentedHex)
    {
        var expected = Mac(key, method, path, tsMs, pool, cellId, tenantId, body);
        byte[] presented;
        try
        {
            presented = string.IsNullOrEmpty(presentedHex) || presentedHex.Length != expected.Length * 2
                ? new byte[expected.Length + 1] // length mismatch still runs FixedTimeEquals
                : Convert.FromHexString(presentedHex);
        }
        catch (FormatException)
        {
            presented = new byte[expected.Length + 1];
        }
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}

/// <summary>Outcome of verifying one inbound cell request (status + a log-safe reason code).</summary>
public readonly record struct BrainCellAuthResult(int StatusCode, string Reason)
{
    public bool Ok => StatusCode == 200;
    public static BrainCellAuthResult Accepted { get; } = new(200, "ok");
}

/// <summary>
/// Rules 1–2 of the cell contract (CELL-ARCHITECTURE.md "A Tamma.ElsaServer cell must"),
/// in the same order as the reference cell: pool / cell id (403) → timestamp + HMAC (401).
/// Rule 3 (body <c>caller</c> vs headers, 400) needs the parsed body and lives in
/// <see cref="BrainCellCallerCheck"/>. Pure, so every vector is unit-testable.
/// </summary>
public sealed class BrainCellRequestVerifier
{
    private readonly BrainCellOptions _options;
    private readonly TimeProvider _clock;

    public BrainCellRequestVerifier(BrainCellOptions options, TimeProvider clock)
    {
        _options = options;
        _clock = clock;
    }

    public BrainCellAuthResult Verify(
        string method, string path, string? poolHeader, string? cellIdHeader, string? tsHeader,
        string? tenantHeader, string? sigHeader, ReadOnlySpan<byte> body)
    {
        // 1. A cell only ever serves its own pool and its own id.
        if (!string.Equals(poolHeader, _options.Pool.ToWire(), StringComparison.Ordinal))
            return new(403, "pool_mismatch");
        if (!string.Equals(cellIdHeader, _options.CellId, StringComparison.Ordinal))
            return new(403, "cell_id_mismatch");

        // 2. Freshness, then the constant-time MAC over the exact body bytes.
        if (!ulong.TryParse(tsHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var ts))
            return new(401, "bad_timestamp");
        var now = (ulong)_clock.GetUtcNow().ToUnixTimeMilliseconds();
        var skewMs = (ulong)_options.MaxSkewSeconds * 1000UL;
        var diff = now > ts ? now - ts : ts - now;
        if (diff > skewMs)
            return new(401, "stale_timestamp");

        if (!BrainCellSignature.Verify(
                _options.Key, method, path, ts, _options.Pool, _options.CellId, tenantHeader ?? string.Empty,
                body, sigHeader))
            return new(401, "bad_signature");

        return BrainCellAuthResult.Accepted;
    }
}

/// <summary>Rule 3: the verified headers and the body's <c>caller</c> must agree (else 400).</summary>
public static class BrainCellCallerCheck
{
    public static BrainCellAuthResult Check(InternalCaller? caller, string verifiedTenant, CellPool cellPool)
    {
        if (caller is null) return new(400, "missing_caller");
        if (caller.Pool != cellPool) return new(400, "caller_pool_mismatch");
        if (string.IsNullOrEmpty(verifiedTenant)
            || !string.Equals(caller.TenantId, verifiedTenant, StringComparison.Ordinal))
            return new(400, "caller_tenant_mismatch");
        return BrainCellAuthResult.Accepted;
    }
}
