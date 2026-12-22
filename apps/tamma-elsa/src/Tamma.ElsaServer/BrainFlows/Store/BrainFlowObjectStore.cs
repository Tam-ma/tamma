using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>Reads objects from the flow store. Tests use a fake.</summary>
public interface IBrainFlowObjectStore
{
    /// <summary>
    /// The object's bytes, or null when there is no such object. Throws <see cref="BrainFlowRefusedException"/>
    /// when the store cannot be read or the object is larger than <paramref name="maxBytes"/>.
    /// </summary>
    Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct);
}

/// <summary>
/// The store, through the read-only relay on the Lite gateway. Each request is signed with a key made
/// for this one purpose; the key itself is never sent. What comes back is checked by
/// <see cref="BrainFlowStoreReader"/>, so the relay is not trusted either.
/// </summary>
public sealed class RelayBrainFlowObjectStore : IBrainFlowObjectStore, IDisposable
{
    public const string KeyIdHeader = "x-tamma-flow-relay-kid";
    public const string TimestampHeader = "x-tamma-flow-relay-ts";
    public const string SignatureHeader = "x-tamma-flow-relay-sig";
    private const int Attempts = 3;

    private readonly HttpClient _http;
    private readonly BrainFlowStoreOptions _options;
    private readonly TimeProvider _time;
    private readonly TimeSpan _deadline;

    /// <param name="deadline">The longest one object may take, its body and the retries included (default 45 seconds).</param>
    public RelayBrainFlowObjectStore(BrainFlowStoreOptions options, TimeProvider? time = null, TimeSpan? deadline = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _deadline = deadline ?? TimeSpan.FromSeconds(45);
        // No redirects: a signed request goes only to the configured address.
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = Timeout.InfiniteTimeSpan, // The deadline covers the whole read.
        };
    }

    public async Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct)
    {
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(_deadline);
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ReadAsync(key, maxBytes, timed.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < Attempts && !timed.IsCancellationRequested)
            {
                // The relay may say how long to wait. A wait that would pass the deadline is not started.
                var wait = (ex as RelayBusyException)?.RetryAfter ?? TimeSpan.FromMilliseconds(500 * attempt);
                if (wait >= _deadline - Stopwatch.GetElapsedTime(started)) throw Unreachable(ex);
                try { await Task.Delay(wait, timed.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unreachable(ex); }
            }
            catch (Exception ex) when (ex is not BrainFlowRefusedException && !ct.IsCancellationRequested)
            {
                throw Unreachable(ex);
            }
        }
    }

    private static BrainFlowRefusedException Unreachable(Exception ex) => new(BrainFlowReasons.Unreachable,
        ex is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString(CultureInfo.InvariantCulture) : ex.GetType().Name);

    private async Task<byte[]?> ReadAsync(string key, int maxBytes, CancellationToken ct)
    {
        var uri = new Uri($"{_options.RelayUrl!.AbsoluteUri.TrimEnd('/')}/{key}");
        var timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add(KeyIdHeader, _options.RelayKeyId);
        request.Headers.Add(TimestampHeader, timestamp);
        request.Headers.Add(SignatureHeader, Sign(_options.RelayKey, uri.AbsolutePath, timestamp, _options.RelayKeyId));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                break;
            case HttpStatusCode.NotFound:
                return null;
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new BrainFlowRefusedException(BrainFlowReasons.AccessDenied, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            case HttpStatusCode.BadGateway: // Asking again can't help. Only the relay's own answer for an object over its limit has this code.
                if (await IsTooLargeAsync(response, ct).ConfigureAwait(false)) throw new BrainFlowRefusedException(BrainFlowReasons.WrongHash, "too large for the relay");
                goto default;
            case >= HttpStatusCode.InternalServerError:
                throw new RelayBusyException(response.StatusCode, RetryAfter(response));
            default:
                throw new BrainFlowRefusedException(BrainFlowReasons.Unreachable, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }

        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new BrainFlowRefusedException(BrainFlowReasons.WrongHash, "larger than expected");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>The relay answers <c>{"code":"TOO_LARGE"}</c>; a 502 from anything in between does not.</summary>
    private static async Task<bool> IsTooLargeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var start = new byte[256];
        var length = await body.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(start, 0, length).Trim() == """{"code":"TOO_LARGE"}""";
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } at ? at - _time.GetUtcNow() : null);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private sealed class RelayBusyException(HttpStatusCode status, TimeSpan? retryAfter) : HttpRequestException(null, null, status)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    /// <summary>Lowercase hex HMAC-SHA256 over the method, the path as sent, the time and the key id.</summary>
    public static string Sign(byte[] key, string path, string timestamp, string keyId)
        => Convert.ToHexString(HMACSHA256.HashData(key,
            Encoding.UTF8.GetBytes($"tamma-flow-relay:v1\nGET\n{path}\n{timestamp}\n{keyId}\n"))).ToLowerInvariant();

    public void Dispose() => _http.Dispose();
}
