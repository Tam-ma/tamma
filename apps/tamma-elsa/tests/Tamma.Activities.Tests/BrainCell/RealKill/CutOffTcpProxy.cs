using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Test-only loopback TCP proxy used to deterministically sever the HTTP reply path AFTER PostgreSQL
/// commits a workflow save and BEFORE any response byte reaches the HTTP client (zero product hooks,
/// zero sleep-based synchronization).
/// </summary>
internal sealed class CutOffTcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<TcpClient> _sockets = new();
    private readonly Task _acceptLoop;
    private volatile bool _holdResponses;
    private volatile TaskCompletionSource _releaseResponses = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int ListenPort { get; }
    public string BaseUrl => $"http://127.0.0.1:{ListenPort}";

    public CutOffTcpProxy(int targetPort)
    {
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>
    /// When enabled, client-to-server request bytes are forwarded normally, while server-to-client
    /// response bytes are withheld until either <see cref="DropActiveConnections"/> tears the TCP
    /// connection down or <see cref="ReleaseResponses"/> lets them pass.
    /// </summary>
    public void HoldServerReplies()
    {
        _releaseResponses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdResponses = true;
    }

    public void ReleaseResponses()
    {
        _holdResponses = false;
        _releaseResponses.TrySetResult();
    }

    /// <summary>Immediately resets all active TCP sockets so the client sees a dropped connection.</summary>
    public void DropActiveConnections()
    {
        while (_sockets.TryTake(out var sock))
        {
            try
            {
                sock.Client.LingerState = new LingerOption(true, 0);
            }
            catch { }
            try { sock.Close(); } catch { }
            try { sock.Dispose(); } catch { }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => ProxyConnectionAsync(client));
        }
    }

    private async Task ProxyConnectionAsync(TcpClient client)
    {
        var upstream = new TcpClient();
        _sockets.Add(client);
        _sockets.Add(upstream);
        try
        {
            await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token).ConfigureAwait(false);
            var clientStream = client.GetStream();
            var upstreamStream = upstream.GetStream();

            var c2s = ForwardAsync(clientStream, upstreamStream, hold: false);
            var s2c = ForwardAsync(upstreamStream, clientStream, hold: true);
            await Task.WhenAll(c2s, s2c).ConfigureAwait(false);
        }
        catch
        {
            // Expected on DropActiveConnections or server SIGKILL.
        }
        finally
        {
            try { client.Close(); } catch { }
            try { upstream.Close(); } catch { }
        }
    }

    private async Task ForwardAsync(NetworkStream from, NetworkStream to, bool hold)
    {
        var buf = new byte[16 * 1024];
        while (!_cts.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await from.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (read <= 0) break;

            if (hold && _holdResponses)
            {
                try
                {
                    await _releaseResponses.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }

            try
            {
                await to.WriteAsync(buf.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                await to.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _releaseResponses.TrySetCanceled();
        try { _listener.Stop(); } catch { }
        DropActiveConnections();
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
