using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Manages an actual <c>Tamma.ElsaServer</c> OS process configured as a Brain cell against a real
/// PostgreSQL database. Never logs secrets, connection strings, or run content.
/// </summary>
internal sealed class RealCellServerProcess : IAsyncDisposable
{
    public const string ServerDllEnvVar = "TAMMA_CELL_SERVER_DLL";

    private static readonly Regex RedactSecretPattern = new(
        @"(Password|Pwd|Key|Secret|Token|Authorization|Sig)\s*[=:]\s*[^\s;,""]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Process _process;
    private readonly string _workDir;
    private readonly List<string> _sanitizedErrors = new();
    private readonly object _errLock = new();
    private bool _disposed;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string CellId { get; }
    public CellPool Pool { get; }
    public byte[] CellKey { get; }
    public int Pid => _process.Id;
    public bool HasExited => _process.HasExited;

    private RealCellServerProcess(Process process, string workDir, int port, string cellId, CellPool pool, byte[] cellKey)
    {
        _process = process;
        _workDir = workDir;
        Port = port;
        CellId = cellId;
        Pool = pool;
        CellKey = cellKey;
    }

    public static byte[] CreateTestCellKey() => RandomNumberGenerator.GetBytes(32);

    public static string EncodeBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string ResolveServerDllPath()
    {
        var configured = Environment.GetEnvironmentVariable(ServerDllEnvVar);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var full = Path.GetFullPath(configured);
            if (!File.Exists(full))
                throw new FileNotFoundException($"{ServerDllEnvVar} points to a missing file.", full);
            return full;
        }

        // Local fallback: locate apps/tamma-elsa/src/Tamma.ElsaServer/bin/{Release|Debug}/net8.0/Tamma.ElsaServer.dll
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                var candidate = Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "bin", cfg, "net8.0", "Tamma.ElsaServer.dll");
                if (File.Exists(candidate))
                    return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not find Tamma.ElsaServer.dll. Build src/Tamma.ElsaServer or set {ServerDllEnvVar}.");
    }

    public static RealCellServerProcess Start(
        string connectionString,
        byte[] cellKey,
        bool resumeUnclaimed = true,
        string cellId = "real-kill-cell-1",
        CellPool pool = CellPool.Desktop,
        bool enableFullV3 = true)
    {
        var serverDll = ResolveServerDllPath();
        var port = AllocateFreeLoopbackPort();
        var scratchBase = Directory.Exists("/Volumes/Big/tmp")
            ? "/Volumes/Big/tmp"
            : Path.GetTempPath();
        var workDir = Path.Combine(scratchBase, $"tamma-cell-proc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        var signingKey = "rk-signing-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var adminPass = "rk-pass-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var adminApiKey = "rk-apikey-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(serverDll);

        var url = $"http://127.0.0.1:{port}";
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["ConnectionStrings__DefaultConnection"] = connectionString;
        psi.Environment["OpenSearch__Enabled"] = "false";
        psi.Environment["Elsa__Server__BaseUrl"] = url;
        psi.Environment["Elsa__Identity__SigningKey"] = signingKey;
        psi.Environment["Elsa__Identity__AdminPassword"] = adminPass;
        psi.Environment["Elsa__Identity__AdminApiKey"] = adminApiKey;
        psi.Environment["CELL_POOL"] = pool.ToWire();
        psi.Environment["CELL_ID"] = cellId;
        psi.Environment["TAMMA_BRAIN_CELL_ENABLED"] = "true";
        psi.Environment["TAMMA_BRAIN_CELL_KEY"] = EncodeBase64Url(cellKey);
        psi.Environment["TAMMA_BRAIN_CELL_ENABLE_FULL_V3"] = enableFullV3 ? "true" : "false";
        psi.Environment["TAMMA_BRAIN_CELL_RESUME_UNCLAIMED"] = resumeUnclaimed ? "true" : "false";
        psi.Environment["TAMMA_BRAIN_PACK_VERSION"] = "tamma-elsa@real-kill";
        // Keep server output minimal and avoid printing run content in logs.
        psi.Environment["Serilog__MinimumLevel__Default"] = "Error";
        psi.Environment["Serilog__MinimumLevel__Override__Microsoft"] = "Error";
        psi.Environment["Serilog__MinimumLevel__Override__Elsa"] = "Error";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch Tamma.ElsaServer process.");
        var instance = new RealCellServerProcess(process, workDir, port, cellId, pool, cellKey);

        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            var safe = SanitizeLine(e.Data);
            lock (instance._errLock)
            {
                if (instance._sanitizedErrors.Count < 40)
                    instance._sanitizedErrors.Add(safe);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return instance;
    }

    /// <summary>Waits until <c>GET /internal/brain/v1/health</c> answers 200 OK.</summary>
    public Task WaitReadyAsync(TimeSpan? timeout = null)
        => WaitForEndpointAsync("/internal/brain/v1/health", timeout ?? TimeSpan.FromSeconds(45));

    /// <summary>Waits until <c>GET /health</c> answers 200 OK (migrations + claim fence ready, before kept flows).</summary>
    public Task WaitBasicHealthAsync(TimeSpan? timeout = null)
        => WaitForEndpointAsync("/health", timeout ?? TimeSpan.FromSeconds(60));

    private async Task WaitForEndpointAsync(string path, TimeSpan timeout)
    {
        using var http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTimeOffset.UtcNow + timeout;
        int? lastStatus = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_process.HasExited)
                throw new InvalidOperationException(
                    $"Cell server exited early with code {_process.ExitCode} before {path} became ready. Diagnostics: {GetSafeDiagnostics()}");

            try
            {
                using var resp = await http.GetAsync(path).ConfigureAwait(false);
                lastStatus = (int)resp.StatusCode;
                if (resp.StatusCode == HttpStatusCode.OK)
                    return;
            }
            catch
            {
                // Server is still binding the port.
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Cell server did not become ready on {path} within {timeout.TotalSeconds:F0}s (last HTTP status: {lastStatus?.ToString() ?? "none"}). Diagnostics: {GetSafeDiagnostics()}");
    }

    /// <summary>Sends a real OS <c>SIGKILL</c> and waits until the process has exited.</summary>
    public async Task SigKillAsync()
    {
        if (!_process.HasExited)
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    /// <summary>Sends a real OS <c>SIGTERM</c> (normal deploy stop) and waits for graceful shutdown.</summary>
    public async Task<int> SigTermAsync(TimeSpan? timeout = null)
    {
        if (!_process.HasExited)
        {
            using var killer = Process.Start(new ProcessStartInfo("/bin/kill")
            {
                ArgumentList = { "-TERM", _process.Id.ToString() },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (killer is not null)
                await killer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        await _process.WaitForExitAsync().WaitAsync(timeout ?? TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return _process.ExitCode;
    }

    public string GetSafeDiagnostics()
    {
        lock (_errLock)
            return _sanitizedErrors.Count == 0 ? "(no stderr)" : string.Join(" | ", _sanitizedErrors.Take(10));
    }

    private static string SanitizeLine(string line)
    {
        var redacted = RedactSecretPattern.Replace(line, "$1=[REDACTED]");
        return redacted.Length > 200 ? redacted[..200] : redacted;
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
        finally
        {
            _process.Dispose();
            try
            {
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
            }
            catch
            {
                // Ignore transient file cleanup errors on teardown.
            }
        }
    }
}
