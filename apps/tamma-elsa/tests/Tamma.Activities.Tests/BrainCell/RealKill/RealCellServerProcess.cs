using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Collects sanitized Warning/Error/Fatal log lines from every <see cref="RealCellServerProcess"/>
/// started during a test and prints them only when the test fails.
/// </summary>
internal static class RealCellFailureLogScope
{
    private static readonly ConcurrentQueue<(string Label, List<string> Lines)> s_entries = new();

    public static void BeginTest()
    {
        while (s_entries.TryDequeue(out _)) { }
    }

    public static void Record(string label, List<string> lines)
    {
        if (lines.Count > 0)
            s_entries.Enqueue((label, lines));
    }

    public static void DumpIfFailed()
    {
        var entries = new List<(string Label, List<string> Lines)>();
        while (s_entries.TryDequeue(out var entry))
            entries.Add(entry);

        if (TestContext.CurrentContext.Result.Outcome.Status != TestStatus.Failed || entries.Count == 0)
            return;

        TestContext.Progress.WriteLine("── Cell server Warning+ logs (sanitized) ──");
        foreach (var (label, lines) in entries)
        {
            TestContext.Progress.WriteLine($"[{label}]");
            foreach (var line in lines)
                TestContext.Progress.WriteLine($"  {line}");
        }
    }
}

internal sealed record FlowStoreRelayConfig(
    string ServerDllPath,
    string RelayUrl,
    string RelayKeyId,
    byte[] RelayKey,
    int RefreshMinutes = 1);

/// <summary>
/// Manages an actual <c>Tamma.ElsaServer</c> OS process configured as a Brain cell against a real
/// PostgreSQL database. Never logs secrets, connection strings, or run content.
/// </summary>
internal sealed class RealCellServerProcess : IAsyncDisposable
{
    public const string ServerDllEnvVar = "TAMMA_CELL_SERVER_DLL";
    public const string TestStoreServerDllEnvVar = "TAMMA_CELL_TEST_STORE_SERVER_DLL";
    public const string TestStoreKeySeedEnvVar = "TAMMA_CELL_TEST_STORE_KEY_SEED";

    private static readonly Regex SerilogHeaderPattern = new(
        @"^\[(?<ts>\d{2}:\d{2}:\d{2})\s+(?<lvl>WRN|ERR|FTL)\]",
        RegexOptions.Compiled);

    private static readonly Regex ExceptionTypePattern = new(
        @"\b(?<ex>(?:[A-Za-z_][A-Za-z0-9_]*\.)*[A-Z][A-Za-z0-9_]*Exception)\b",
        RegexOptions.Compiled);

    private static readonly Regex HttpErrorStatusPattern = new(
        @"\b(?<status>[45]\d{2})\b",
        RegexOptions.Compiled);

    private static readonly Regex ClosedErrorCodePattern = new(
        @"\b(?<code>instance_unavailable|subflow_unavailable|flow_unavailable|claim_fence_failed|seeding_failed|bookmark_claimed|stale_bookmark|needs_newer_cell|run_unreadable|fan_out_failed|start_without_step|payload_too_large|instance_finished|awaiting_human|not_awaiting_human|client_update_required|invalid_body|unauthenticated)\b",
        RegexOptions.Compiled);

    private static readonly Regex WarningOrAbovePattern = new(
        @"^\[(?:\d{2}:\d{2}:\d{2})\s+(?:WRN|ERR|FTL)\]|^\s*(?:warn|fail|crit|error|Unhandled exception)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ListeningPortPattern = new(
        @"Now listening on:\s*http://127\.0\.0\.1:(?<port>\d+)\b",
        RegexOptions.Compiled);

    private static readonly Regex RetentionSweepSummaryPattern = new(
        @"Desktop run retention deleted (?<deleted>\d+) workflow instance\(s\); (?<busy>\d+) expired run\(s\) were busy and (?<failed>\d+) failed, left for the next sweep\.",
        RegexOptions.Compiled);

    private static readonly Regex ParkedSweepSummaryPattern = new(
        @"Brain cell cancel-recovery sweep finished (?<closed>\d+) interrupted cancel\(s\); (?<failed>\d+) failed, left for the next sweep\.",
        RegexOptions.Compiled);

    private readonly Process _process;
    private readonly string _workDir;
    private readonly List<string> _sanitizedLogs = new();
    private readonly object _logLock = new();
    private readonly TaskCompletionSource<int> _boundPortTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(long Deleted, long Busy, long Failed)> _retentionSweepTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(int Closed, int Failed)> _parkedSweepTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _port;
    private bool _disposed;

    public int Port => Volatile.Read(ref _port) is > 0 and var p
        ? p
        : throw new InvalidOperationException("Cell server has not reported its bound port yet; call WaitReadyAsync or WaitBasicHealthAsync first.");
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string CellId { get; }
    public string ApplicationName { get; }
    public string LockApplicationName => $"{ApplicationName}-locks";
    public CellPool Pool { get; }
    public byte[] CellKey { get; }
    public int Pid => _process.Id;
    public bool HasExited => _process.HasExited;

    private RealCellServerProcess(Process process, string workDir, string cellId, string applicationName, CellPool pool, byte[] cellKey)
    {
        _process = process;
        _workDir = workDir;
        CellId = cellId;
        ApplicationName = applicationName;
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

    public static string ResolveTestStoreServerDllPath()
    {
        var configured = Environment.GetEnvironmentVariable(TestStoreServerDllEnvVar);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var full = Path.GetFullPath(configured);
            if (!File.Exists(full))
                throw new FileNotFoundException($"{TestStoreServerDllEnvVar} points to a missing file.", full);
            return full;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "out", "server-test-store", "Tamma.ElsaServer.dll");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not find test-store Tamma.ElsaServer.dll. Publish src/Tamma.ElsaServer with BrainFlowsTestStoreKey or set {TestStoreServerDllEnvVar}.");
    }

    public static RealCellServerProcess Start(
        string connectionString,
        byte[] cellKey,
        bool resumeUnclaimed = true,
        string cellId = "real-kill-cell-1",
        CellPool pool = CellPool.Desktop,
        bool enableFullV3 = true,
        bool captureSweepSummaries = false,
        FlowStoreRelayConfig? flowStore = null)
    {
        var serverDll = flowStore?.ServerDllPath ?? ResolveServerDllPath();
        var workDir = Path.Combine(Path.GetTempPath(), $"tamma-cell-proc-{Guid.NewGuid():N}");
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
        psi.ArgumentList.Add("--Serilog:MinimumLevel:Override:Microsoft.Hosting.Lifetime=Information");
        if (captureSweepSummaries)
        {
            psi.ArgumentList.Add("--Serilog:MinimumLevel:Override:Tamma.ElsaServer.BrainCell.DesktopCellRetentionService=Information");
            psi.ArgumentList.Add("--Serilog:MinimumLevel:Override:Tamma.ElsaServer.BrainCell.BrainCellParkedRunService=Information");
        }

        var safeId = Regex.Replace(cellId, "[^A-Za-z0-9_-]", "");
        if (safeId.Length > 24) safeId = safeId[..24];
        var appName = $"tamma-rk-{safeId}-{Guid.NewGuid():N}"[..Math.Min(48, $"tamma-rk-{safeId}-".Length + 12)];
        var connBuilder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = appName,
        };

        // Bind ephemeral port 0 so the OS assigns an unused loopback port directly with no TOCTOU window.
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["ConnectionStrings__DefaultConnection"] = connBuilder.ConnectionString;
        psi.Environment["OpenSearch__Enabled"] = "false";
        psi.Environment["Elsa__Server__BaseUrl"] = "http://127.0.0.1";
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
        if (flowStore is not null)
        {
            psi.Environment["TAMMA_BRAIN_FLOWS_RELAY_URL"] = flowStore.RelayUrl;
            psi.Environment["TAMMA_BRAIN_FLOWS_RELAY_KEY_ID"] = flowStore.RelayKeyId;
            psi.Environment["TAMMA_BRAIN_FLOWS_RELAY_KEY"] = EncodeBase64Url(flowStore.RelayKey);
            psi.Environment["TAMMA_BRAIN_FLOWS_REFRESH_MINUTES"] = flowStore.RefreshMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        psi.Environment["TAMMA_LOCK_QUERY_COMMENTS"] = "true";
        // Warning and above only (plus Kestrel lifetime banner to learn the bound port); never prints request/run bodies.
        psi.Environment["Serilog__MinimumLevel__Default"] = "Warning";
        psi.Environment["Serilog__MinimumLevel__Override__Microsoft"] = "Warning";
        psi.Environment["Serilog__MinimumLevel__Override__Microsoft.Hosting.Lifetime"] = "Information";
        psi.Environment["Serilog__MinimumLevel__Override__Elsa"] = "Warning";
        if (captureSweepSummaries)
        {
            psi.Environment["Serilog__MinimumLevel__Override__Tamma.ElsaServer.BrainCell.DesktopCellRetentionService"] = "Information";
            psi.Environment["Serilog__MinimumLevel__Override__Tamma.ElsaServer.BrainCell.BrainCellParkedRunService"] = "Information";
        }
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch Tamma.ElsaServer process.");
        var instance = new RealCellServerProcess(process, workDir, cellId, appName, pool, cellKey);

        process.OutputDataReceived += (_, e) => instance.CaptureLine(e.Data, fromStderr: false);
        process.ErrorDataReceived += (_, e) => instance.CaptureLine(e.Data, fromStderr: true);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return instance;
    }

    internal static bool TryParseBoundPort(string line, out int port)
    {
        var match = ListeningPortPattern.Match(line);
        if (match.Success && int.TryParse(match.Groups["port"].Value, out port) && port is > 0 and <= 65535)
            return true;
        port = 0;
        return false;
    }

    internal static bool TryParseRetentionSweepSummary(string line, out long deleted, out long busy, out long failed)
    {
        var match = RetentionSweepSummaryPattern.Match(line);
        if (match.Success
            && long.TryParse(match.Groups["deleted"].Value, out deleted)
            && long.TryParse(match.Groups["busy"].Value, out busy)
            && long.TryParse(match.Groups["failed"].Value, out failed))
            return true;
        deleted = busy = failed = 0;
        return false;
    }

    internal static bool TryParseParkedSweepSummary(string line, out int closed, out int failed)
    {
        var match = ParkedSweepSummaryPattern.Match(line);
        if (match.Success
            && int.TryParse(match.Groups["closed"].Value, out closed)
            && int.TryParse(match.Groups["failed"].Value, out failed))
            return true;
        closed = failed = 0;
        return false;
    }

    /// <summary>Waits for the Desktop retention sweep summary log line (requires <c>captureSweepSummaries: true</c>).</summary>
    public Task<(long Deleted, long Busy, long Failed)> WaitForRetentionSweepSummaryAsync(TimeSpan? timeout = null)
        => WaitForSummaryAsync(_retentionSweepTcs.Task, "Desktop retention sweep summary", timeout ?? TimeSpan.FromSeconds(30));

    /// <summary>Waits for the parked-run sweep summary log line (requires <c>captureSweepSummaries: true</c>).</summary>
    public Task<(int Closed, int Failed)> WaitForParkedSweepSummaryAsync(TimeSpan? timeout = null)
        => WaitForSummaryAsync(_parkedSweepTcs.Task, "parked-run sweep summary", timeout ?? TimeSpan.FromSeconds(30));

    private Task<T> WaitForSummaryAsync<T>(Task<T> summaryTask, string label, TimeSpan timeout)
        => WaitForSummaryCoreAsync(summaryTask, label, timeout, () => _process.HasExited ? _process.ExitCode : (int?)null, GetSafeDiagnostics);

    internal static async Task<T> WaitForSummaryCoreAsync<T>(
        Task<T> summaryTask,
        string label,
        TimeSpan timeout,
        Func<int?> getExitCode,
        Func<string> getDiagnostics)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!summaryTask.IsCompleted)
        {
            if (getExitCode() is { } exitCode)
                throw new InvalidOperationException(
                    $"Cell server exited early with code {exitCode} before emitting {label}. Diagnostics: {getDiagnostics()}");
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException(
                    $"Cell server did not emit {label} within {timeout.TotalSeconds:F0}s. Diagnostics: {getDiagnostics()}");
            var step = remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100);
            await Task.WhenAny(summaryTask, Task.Delay(step)).ConfigureAwait(false);
        }
        return await summaryTask.ConfigureAwait(false);
    }

    private void CaptureLine(string? data, bool fromStderr)
    {
        if (string.IsNullOrWhiteSpace(data)) return;
        if (!fromStderr && TryParseBoundPort(data, out var parsedPort))
        {
            Interlocked.CompareExchange(ref _port, parsedPort, 0);
            _boundPortTcs.TrySetResult(parsedPort);
            return;
        }
        if (!fromStderr && TryParseRetentionSweepSummary(data, out var deleted, out var busy, out var retFailed))
        {
            _retentionSweepTcs.TrySetResult((deleted, busy, retFailed));
            return;
        }
        if (!fromStderr && TryParseParkedSweepSummary(data, out var closed, out var parkedFailed))
        {
            _parkedSweepTcs.TrySetResult((closed, parkedFailed));
            return;
        }
        if (!fromStderr && !WarningOrAbovePattern.IsMatch(data)) return;
        var safe = FormatAllowedFields(data, fromStderr);
        if (safe is null) return;
        lock (_logLock)
        {
            if (_sanitizedLogs.Count >= 60)
                _sanitizedLogs.RemoveAt(0);
            _sanitizedLogs.Add(safe);
        }
    }

    /// <summary>Waits until <c>GET /internal/brain/v1/health</c> answers 200 OK.</summary>
    public Task WaitReadyAsync(TimeSpan? timeout = null)
        => WaitForEndpointAsync("/internal/brain/v1/health", timeout ?? TimeSpan.FromSeconds(45));

    /// <summary>Waits until <c>GET /health</c> answers 200 OK (migrations + claim fence ready, before kept flows).</summary>
    public Task WaitBasicHealthAsync(TimeSpan? timeout = null)
        => WaitForEndpointAsync("/health", timeout ?? TimeSpan.FromSeconds(60));

    private async Task WaitForEndpointAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (Volatile.Read(ref _port) == 0)
        {
            if (_process.HasExited)
                throw new InvalidOperationException(
                    $"Cell server exited early with code {_process.ExitCode} before reporting its bound port. Diagnostics: {GetSafeDiagnostics()}");
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException(
                    $"Cell server did not report its bound port within {timeout.TotalSeconds:F0}s. Diagnostics: {GetSafeDiagnostics()}");

            var waitStep = remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100);
            var completed = await Task.WhenAny(_boundPortTcs.Task, Task.Delay(waitStep)).ConfigureAwait(false);
            if (completed == _boundPortTcs.Task)
                break;
        }

        using var http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(2) };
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

    /// <summary>Sends a real OS <c>SIGKILL</c> to a live server process and verifies signal termination.</summary>
    public async Task SigKillAsync()
    {
        if (_process.HasExited)
            throw new InvalidOperationException(
                $"Expected live cell server before SIGKILL, but process already exited with code {_process.ExitCode}. Diagnostics: {GetSafeDiagnostics()}");

        _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows() && _process.ExitCode is not (137 or -9))
            throw new InvalidOperationException(
                $"Expected SIGKILL exit code (137 or -9), got {_process.ExitCode}. Diagnostics: {GetSafeDiagnostics()}");
    }

    /// <summary>Sends a real OS <c>SIGTERM</c> (normal deploy stop) to a live server and waits for graceful shutdown.</summary>
    public async Task<int> SigTermAsync(TimeSpan? timeout = null)
    {
        if (_process.HasExited)
            throw new InvalidOperationException(
                $"Expected live cell server before SIGTERM, but process already exited with code {_process.ExitCode}. Diagnostics: {GetSafeDiagnostics()}");

        using var killer = Process.Start(new ProcessStartInfo("/bin/kill")
        {
            ArgumentList = { "-TERM", _process.Id.ToString() },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });
        if (killer is not null)
            await killer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await _process.WaitForExitAsync().WaitAsync(timeout ?? TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return _process.ExitCode;
    }

    public string GetSafeDiagnostics()
    {
        lock (_logLock)
            return _sanitizedLogs.Count == 0 ? "(no warning/error logs)" : string.Join(" | ", _sanitizedLogs.TakeLast(12));
    }

    /// <summary>
    /// Extracts ONLY explicitly allowlisted structured fields (timestamp, severity level, exception
    /// type name, 4xx/5xx HTTP status, and closed bridge error codes). Never retains arbitrary raw
    /// log messages, headers, connection strings, or run content.
    /// </summary>
    internal static string? FormatAllowedFields(string line, bool fromStderr)
    {
        var header = SerilogHeaderPattern.Match(line);
        var ts = header.Success ? header.Groups["ts"].Value : null;
        var level = header.Success ? header.Groups["lvl"].Value : (fromStderr ? "STDERR" : "WRN");
        var exType = ExceptionTypePattern.Match(line) is { Success: true } exm ? exm.Groups["ex"].Value : null;
        var status = HttpErrorStatusPattern.Match(line) is { Success: true } sm ? sm.Groups["status"].Value : null;
        var code = ClosedErrorCodePattern.Match(line) is { Success: true } cm ? cm.Groups["code"].Value : null;

        if (!header.Success && exType is null && status is null && code is null)
            return null;

        var parts = new List<string>(5);
        if (ts is not null) parts.Add($"ts={ts}");
        parts.Add($"level={level}");
        if (exType is not null) parts.Add($"exception={exType}");
        if (status is not null) parts.Add($"status={status}");
        if (code is not null) parts.Add($"code={code}");
        return string.Join(' ', parts);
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
            List<string> snapshot;
            lock (_logLock)
                snapshot = _sanitizedLogs.ToList();
            RealCellFailureLogScope.Record($"{CellId} (pid {Pid})", snapshot);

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
