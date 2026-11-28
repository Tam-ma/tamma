using System.Diagnostics;
using System.Net.Sockets;

namespace Tamma.Platforms.IntegrationTests.Fixtures;

/// <summary>Runs a real Elsa server against the SaaS API and the fixture's tenant-backed Gitea installation.</summary>
public sealed class EngineFullStackFixture : IAsyncDisposable
{
    /// <summary>The Elsa admin API key — UseAdminApiKey()'s AdminApiKeyProvider
    /// accepts only the all-zero GUID (see docker/.env.example).</summary>
    public const string ElsaAdminApiKey = "00000000-0000-0000-0000-000000000000";

    public GiteaFullStackFixture Stack { get; } = new(autonomyLevel: 10);

    public GiteaContainerFixture Gitea => Stack.Gitea;
    public string ApiBaseUrl => Stack.ApiBaseUrl;

    /// <summary>Host-side base URL of the running Tamma.ElsaServer.</summary>
    public string EngineBaseUrl { get; private set; } = string.Empty;

    public bool IsReady { get; private set; }
    public string NotReadyReason { get; private set; } = "StartAsync has not run";

    private Process? _engine;
    private StreamWriter? _log;
    private string _engineLogPath = string.Empty;

    public async Task StartAsync(CancellationToken ct = default)
    {
        try
        {
            // ── ports first: the API needs the engine URL (webhook→resume
            //    hop) and the engine needs the API URL (mediation planes) ──
            var enginePort = FreeTcpPort();
            EngineBaseUrl = $"http://localhost:{enginePort}";

            Stack.ExtraApiEnvironment["Elsa__ServerUrl"] = EngineBaseUrl;
            Stack.ExtraApiEnvironment["Elsa__ApiKey"] = ElsaAdminApiKey;

            await Stack.StartAsync(ct).ConfigureAwait(false);
            if (!Stack.IsReady)
            {
                NotReadyReason = $"API stack not ready: {Stack.NotReadyReason}";
                return;
            }

            // ── the engine SHARES the control-plane database (the deployed
            //    compose shape: elsa-server's DefaultConnection is the same
            //    "tamma" database the API migrates) — the Elsa stores migrate
            //    their own tables alongside, and the engine's CP-polling
            //    triggers (TenantCleanup/TenantDelete) find platform_events
            //    instead of erroring every tick against a bare Elsa DB. The
            //    API has already migrated this database (it started first). ──
            var engineDb = Stack.ControlPlaneDb.GetConnectionString();

            // ── launch the real engine binary ──
            var engineDll = LocateDll("Tamma.ElsaServer");
            _engineLogPath = Path.Combine(Path.GetTempPath(), $"tamma-e2e-engine-{enginePort}.log");

            var psi = new ProcessStartInfo("dotnet", $"\"{engineDll}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(engineDll)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };

            // Zero GitHub configuration on the ENGINE too (agent executor configuration
            // auto-detects GitHubActions off GitHub:AppId — scrub it away).
            foreach (var key in psi.Environment.Keys
                         .Where(k => k.StartsWith("GITHUB", StringComparison.OrdinalIgnoreCase)
                                     || k.StartsWith("GitHub__", StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                psi.Environment.Remove(key);
            }

            // Production, DELIBERATELY: it is what the deployed engine runs.
            // (2026-08-18 — the reason this line USED to be load-bearing is
            // gone: no hosted service consumes a scoped Elsa service from its
            // constructor any more, so Development's ValidateOnBuild no longer
            // refuses those registrations. Note this was briefly untrue on the
            // same day: the claim was written for HourlyAnalyticsRollupScheduler
            // alone, and AdlLoopWatchdogService reintroduced the same captive
            // dispatcher hours later. It is now held by a sweep over every
            // hosted service rather than by one class's good behaviour —
            // HostedServiceCaptiveDependencySweepTests. Production stays because
            // the suite exists to exercise the deployed shape, not to prove
            // Development boots.)
            //
            // Documents:ReEntryDisabled is deliberately NOT set: the engine now
            // defaults to HttpLifecycleReEntryService (latest-accepted read over
            // the API), which the plan-review shim REQUIRES — with the Null seam
            // the shim can never see the accepted plan and every cycle terminates
            // needs-human (run 29's root cause).
            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            psi.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{enginePort}";
            psi.Environment["ConnectionStrings__DefaultConnection"] = engineDb;
            psi.Environment["Elsa__Identity__SigningKey"] =
                "sufficiently-long-secret-signing-key-for-the-e2e-engine";
            psi.Environment["Elsa__Server__BaseUrl"] = EngineBaseUrl;
            psi.Environment["OpenSearch__Enabled"] = "false";

            // Engine → API planes (LLM mediation, issues/git callbacks, events drain).
            psi.Environment["Tamma__ApiUrl"] = Stack.ApiBaseUrl;
            psi.Environment["Tamma__ApiToken"] = Stack.EngineApiKey;
            psi.Environment["Engine__CallbackUrl"] = Stack.ApiBaseUrl;

            _engine = FixtureHost.Start(psi, _log = new StreamWriter(_engineLogPath) { AutoFlush = true });

            await WaitForEngineHealthyAsync(TimeSpan.FromMinutes(4), ct).ConfigureAwait(false);

            // /health goes green BEFORE Elsa's workflow registry has
            // materialized the CLR workflow definitions — a dispatch in that
            // window is queued and then fails "Workflow graph not found"
            // (observed on the first run of this fixture). Wait until the
            // definition the test dispatches actually resolves.
            await WaitForWorkflowDefinitionAsync(
                "deployment-pipeline", TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);

            IsReady = true;
            NotReadyReason = string.Empty;
        }
        catch (Exception ex)
        {
            NotReadyReason = $"{ex.GetType().Name}: {ex.Message}";
            IsReady = false;
        }
    }

    public string EngineLogTail(int maxChars = 4000)
    {
        try
        {
            if (!File.Exists(_engineLogPath)) return "(no engine log)";
            var text = File.ReadAllText(_engineLogPath);
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
        catch (Exception ex)
        {
            return $"(engine log unreadable: {ex.Message})";
        }
    }

    public string ApiLogTail(int maxChars = 4000) => Stack.ApiLogTail(maxChars);

    public async Task RestoreAtBookmarkAsync()
    {
        _engine!.Kill(entireProcessTree: true);
        await _engine.WaitForExitAsync();
        await Stack.RestoreFixtureDatabasesAsync();
        var info = _engine.StartInfo;
        _engine.Dispose();
        _engine = FixtureHost.Start(info, _log!);
        await WaitForEngineHealthyAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        await WaitForWorkflowDefinitionAsync("deployment-pipeline", TimeSpan.FromMinutes(1), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_engine is { HasExited: false })
            {
                _engine.Kill(entireProcessTree: true);
                _engine.WaitForExit(10_000);
            }
            _engine?.Dispose();
            _log?.Dispose();
        }
        catch { /* best effort */ }

        await Stack.DisposeAsync().ConfigureAwait(false);
    }

    // ── internals ─────────────────────────────────────────────────────

    private async Task WaitForEngineHealthyAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_engine is { HasExited: true })
            {
                throw new InvalidOperationException(
                    $"Tamma.ElsaServer exited during startup (code {_engine.ExitCode}). Log tail:\n{EngineLogTail()}");
            }
            try
            {
                using var resp = await http.GetAsync($"{EngineBaseUrl}/health", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return;
                last = new Exception($"/health answered HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                last = ex;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Tamma.ElsaServer did not become healthy within {timeout.TotalSeconds}s. Log tail:\n{EngineLogTail()}",
            last);
    }

    private async Task WaitForWorkflowDefinitionAsync(
        string definitionId, TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add("Authorization", $"ApiKey {ElsaAdminApiKey}");
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        var url = $"{EngineBaseUrl}/elsa/api/workflow-definitions/by-definition-id/{definitionId}";
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return;
                last = new Exception($"{url} answered HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                last = ex;
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Workflow definition '{definitionId}' did not materialize within {timeout.TotalSeconds}s. "
            + $"Engine log tail:\n{EngineLogTail()}", last);
    }

    private static int FreeTcpPort()
    {
        var listener = TcpListener.Create(0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Locate a built src project dll next to this repo checkout —
    /// same pattern as <see cref="GiteaFullStackFixture"/>.</summary>
    private static string LocateDll(string project)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
        {
            dir = dir.Parent;
        }
        if (dir is null)
        {
            throw new InvalidOperationException(
                "could not locate Tamma.sln above the test bin directory");
        }

        var configs = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}")
            ? new[] { "Release", "Debug" }
            : new[] { "Debug", "Release" };
        foreach (var config in configs)
        {
            var candidate = Path.Combine(
                dir.FullName, "src", project, "bin", config, "net8.0", $"{project}.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException(
            $"{project}.dll not found under {dir.FullName}/src/{project}/bin — build the solution first "
            + "(the E2E vehicle runs the real binaries)");
    }
}
